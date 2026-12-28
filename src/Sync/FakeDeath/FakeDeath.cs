using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using dc.en;
using dc.tool.atk;
using dc.tool.mainSkills;
using dc.ui;
using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using ModCore.Modules;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop
{
    public partial class WorldSync
    {
        private long _allDownedSince;
        private bool _fakeDeathFlowInProgress;
        private bool _localDownedGravityCaptured;
        private bool _localDownedOriginalHasGravity = true;
        private readonly HashSet<int> _scratchRemoteActiveIds = new();
        private readonly List<int> _scratchStaleRemoteIds = new();

        private void Hook_Hero_onHeroDie(Hook_Hero.orig_onHeroDie orig, Hero self)
        {
            var net = _net;
            var suppressBroadcast = GameDataSync.ConsumeSuppressDeathBroadcast();

            if (me != null &&
                SameRuntimeObject(self, me) &&
                (_localFakeDead || _localDeathConversionInProgress))
            {
                // Prevent second onHeroDie pass from falling into vanilla death while local player is already downed.
                return;
            }

            if (suppressBroadcast)
            {
                if (_netRole != NetRole.None &&
                    net != null &&
                    me != null &&
                    SameRuntimeObject(self, me) &&
                    !_localFakeDead)
                {
                    EnterLocalFakeDeath(self, net);
                }
                return;
            }

            if (_netRole != NetRole.None &&
                net != null &&
                me != null &&
                SameRuntimeObject(self, me) &&
                !_localFakeDead)
            {
                EnterLocalFakeDeath(self, net);
                return;
            }

            orig(self);
        }

        private bool Hook_Hero_checkContinueMode(Hook_Hero.orig_checkContinueMode orig, Hero self, AttackData attack)
        {
            // Assist Mode calls onHeroDie, then writes life=0, onDieDone and a long
            // death timer *after* our downed conversion. Its continue cinematic
            // never runs in co-op to undo those writes. Decline that one branch
            // before it starts so the hit follows the usual co-op kill path.
            // Native death-prevention perks are checked before this call.
            if (!_startingDefeatCine && CanConvertLocalHeroDeathToFakeDeath(self, _net))
                return false;
            return orig(self, attack);
        }

        private void Hook_Hero_kill(Hook_Hero.orig_kill orig, Hero self)
        {
            var net = _net;
            if (CanConvertLocalHeroDeathToFakeDeath(self, net))
            {
                // Cursed/environmental kills can call Hero.kill while life is still positive.
                // Waiting for life<=0 lets vanilla tear down Hero.cd before startDeathCine, then
                // the revived co-op body crashes later when vanilla reads the missing fastCheck.
                // Intercept every real local kill before any vanilla death teardown begins.
                if (_localFakeDead || _localDeathConversionInProgress)
                    return;

                EnterLocalFakeDeath(self, net!);
                return;
            }

            orig(self);
        }

        private void Hook_Hero_onDie(Hook_Hero.orig_onDie orig, Hero self)
        {
            var net = _net;
            if (CanConvertLocalHeroDeathToFakeDeath(self, net))
            {
                if (_localFakeDead || _localDeathConversionInProgress)
                    return;

                EnterLocalFakeDeath(self, net!);
                return;
            }

            orig(self);
        }

        private void Hook_Hero_onDamage(Hook_Hero.orig_onDamage orig, Hero self, AttackData disengageRatio)
        {
            if (_netRole != NetRole.None && SameRuntimeObject(self, me))
                RecordLocalDamageContext(disengageRatio);

            orig(self, disengageRatio);
        }

        private void Hook_Hero_checkCursedWeaponHit(Hook_Hero.orig_checkCursedWeaponHit orig, Hero self, AttackData a)
        {
            var net = _net;
            if (_netRole != NetRole.None &&
                net != null &&
                me != null &&
                SameRuntimeObject(self, me))
            {
                RecordLocalDamageContext(a);
                if (_localFakeDead)
                    return;

                // Hero.kill is intercepted before vanilla teardown, including cursed hits from
                // spikes and other environmental hazards. Do not mutate cooldown.fastCheck here:
                // checkCursedWeaponHit may run before the game has decided the hit is lethal.
                try
                {
                    orig(self, a);
                }
                catch (Exception ex)
                {
                    Logger.Warning("[NetMod][CurseGuard] vanilla cursed hit failed, entering fake death: {Message}", ex.Message);
                    EnterLocalFakeDeath(self, net);
                    return;
                }

                if (_localFakeDead)
                    return;

                if (ShouldEnterFakeDeathFromEarlyDeathHook(self, net) || IsVanillaHeroDeathCineActive())
                {
                    EnterLocalFakeDeath(self, net);
                }
                return;
            }

            orig(self, a);
        }

        private void AbortLocalDiveStateForFakeDeath(Hero? hero, string reason)
        {
            if (hero == null)
                return;

            try
            {
                var dive = hero.mainSkillsManager?.getMainSkill(DiveAttack.Class) as DiveAttack;
                if (dive != null)
                {
                    try { dive.cancel(); } catch { }
                    try { dive.end(); } catch { }
                }
            }
            catch
            {
            }

            // Never remove or manufacture entries in engine-owned cooldown.fastCheck maps.
            // A cursed environmental death can already be inside cooldown iteration; mutating the
            // map from a death hook risks a delayed HashLink null/type crash in the main loop.
        }

        private bool CanConvertLocalHeroDeathToFakeDeath(Hero? self, NetNode? net)
        {
            if (_netRole == NetRole.None || net == null || !net.IsAlive)
                return false;
            if (self == null)
                return false;

            try
            {
                if (self.destroyed || self._level == null)
                    return false;
                if (self.maxLife <= 0)
                    return false;
                // Native reloads can replace the wrapper or the whole hero
                // between hero ticks. Only accept the live game's own body.
                if (!SameRuntimeObject(self, me) || self.spr == null)
                {
                    var active = dc.pr.Game.Class.ME;
                    if (IsMainLevelTransitionActive || active == null ||
                        !SameRuntimeObject(active.hero, self) || !SameRuntimeObject(active.curLevel, self._level))
                        return false;
                    me = self;
                }
            }
            catch
            {
                return false;
            }

            return true;
        }

        private bool ShouldEnterFakeDeathFromEarlyDeathHook(Hero self, NetNode net)
        {
            if (self == null || net == null)
                return false;
            if (_localFakeDead)
                return false;
            if (!SameRuntimeObject(self, me))
                return false;

            // Guard against spawn/initialization lifecycle where kill/onDie may fire transiently.
            try
            {
                if (self._level == null || self.spr == null)
                    return false;
                if (self.maxLife <= 0)
                    return false;
                if (self.life > 0)
                    return false;
            }
            catch
            {
                return false;
            }

            return true;
        }

        private void Hook_Hero_startDeathCine(Hook_Hero.orig_startDeathCine orig, Hero self)
        {
            if (_startingDefeatCine && SameRuntimeObject(self, me))
            {
                orig(self);
                return;
            }
            var net = _net;
            if (CanConvertLocalHeroDeathToFakeDeath(self, net))
            {
                if (_localFakeDead || _localDeathConversionInProgress)
                    return;

                // Final fallback for unusual scripted deaths that bypass Hero.kill/onDie.
                EnterLocalFakeDeath(self, net!);
                return;
            }

            if (SameRuntimeObject(self, me) && _localFakeDead)
                return;

            orig(self);
        }

        private void TryRecoverMissedFakeDeathFromLife()
        {
            var net = _net;
            var hero = me;
            if (_netRole == NetRole.None || net == null || hero == null)
                return;
            if (_localFakeDead)
                return;

            try
            {
                if (hero.destroyed || hero._level == null || hero.spr == null)
                    return;
                if (hero.maxLife <= 0)
                    return;
                if (hero.life > 0)
                    return;
            }
            catch
            {
                return;
            }

            EnterLocalFakeDeath(hero, net);
        }

        private void UpdateFakeDeathFlow(double dt)
        {
            // Network/down-state callbacks can indirectly pump another frame while a death cine is
            // being created or a restart is queued. Never run this state machine recursively.
            if (_fakeDeathFlowInProgress)
                return;

            _fakeDeathFlowInProgress = true;
            try
            {
                var net = _net;
                if (_netRole == NetRole.None || net == null || me == null)
                {
                    if (_localFakeDead || _remoteDowned.Count > 0)
                        ResetFakeDeathState(unlockLocalHero: true, sendNetworkUpState: false);
                    ClearReviveHints();
                    return;
                }

                if (!_localFakeDead)
                    UpdateLocalSafeReviveAnchor(me);

                ConsumeRemoteDownedStates(net);
                ConsumeReviveRequests(net);
                PruneRemoteDownedStates(net);
                ApplyRemoteDownedGhostPositions(net);

                if (_localFakeDead)
                {
                    ClearReviveHints();
                    MaintainLocalFakeDeath(net);
                    return;
                }

                ProcessReviveHold(net);
            }
            finally
            {
                _fakeDeathFlowInProgress = false;
            }
        }

        private void ConsumeRemoteDownedStates(NetNode net)
        {
            if (!net.TryConsumePlayerDownStates(out var states))
                return;

            var combatStateChanged = false;
            try
            {
                var localId = net.id;
                if (localId <= 0)
                    return;
                for (int i = 0; i < states.Count; i++)
                {
                    var state = states[i];
                    if (state.UserId <= 0 || state.UserId == localId)
                        continue;

                    if (!state.IsDowned)
                    {
                        // Simultaneous rescuers can fill the bar. Only the one
                        // acknowledged by the revived player spends a charge.
                        if (_rescueHold.Complete(state.UserId, state.RevivedBy, localId) && me != null)
                        {
                            TryConsumeOneFlask(me);
                            RescueFeedback(me, Tr.Of("救援成功", "Teammate revived", "Напарник спасен"), 0x77F69B);
                        }
                        var revivedIdx = -1;
                        GhostKing? revivedClient = null;
                        if (TryGetClientIndex(localId, state.UserId, out revivedIdx))
                            revivedClient = clients[revivedIdx];

                        if (_remoteDowned.Remove(state.UserId))
                            combatStateChanged = true;
                        _downedAnnouncements.Remove(state.UserId);

                        // Dispose the corpse first: its onDispose restores the visibility state it
                        // captured at death time, which may already be false after a pit/lava fall.
                        // The explicit recovery below must therefore run after the cinematic is gone.
                        DisposeRemoteDownedCine(state.UserId);
                        BeginRemoteReviveVisibilityRecovery(
                            state.UserId,
                            revivedIdx,
                            revivedClient,
                            state.X,
                            state.Y);
                        continue;
                    }

                    _remoteReviveVisibilityGraceUntilTicks.Remove(state.UserId);

                    if (!_remoteDowned.TryGetValue(state.UserId, out var existing))
                    {
                        existing = new RemoteDownedState
                        {
                            UserId = state.UserId
                        };
                        _remoteDowned[state.UserId] = existing;
                        combatStateChanged = true;
                    }

                    if (_downedAnnouncements.Add(state.UserId))
                        NotifyRemotePlayerDowned(net, state.UserId);

                    existing.BodyRoom = state.BodyRoom;
                    existing.X = state.X;
                    existing.Y = state.Y;
                    existing.HasHeadPosition = state.HasHeadPosition;
                    existing.HeadX = state.HeadX;
                    existing.HeadY = state.HeadY;
                    existing.HasHeadAnim = state.HasHeadAnim;
                    existing.HeadAnim = state.HasHeadAnim ? (state.HeadAnim ?? string.Empty) : string.Empty;
                    var reportedAt = Stopwatch.GetTimestamp();
                    if (existing.FirstDownReportTicks == 0 || existing.LevelId != state.LevelId ||
                        Stopwatch.GetElapsedTime(existing.UpdatedAtTicks, reportedAt).TotalSeconds > 2)
                        existing.FirstDownReportTicks = reportedAt;
                    existing.LevelId = state.LevelId ?? string.Empty;
                    existing.UpdatedAtTicks = reportedAt;

                    if (TryGetClientIndex(localId, state.UserId, out var downedIdx))
                    {
                        var downedClient = clients[downedIdx];
                        if (downedClient != null)
                        {
                            try { GhostHero.SetCombatTarget(downedClient, false); } catch { }
                        }
                    }
                }

                if (combatStateChanged)
                    global::SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("remote-down-state");
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private void NotifyRemotePlayerDowned(NetNode net, int userId)
        {
            if (userId <= 0)
                return;

            try
            {
                var displayName = ResolveRemotePlayerDisplayName(net, userId);
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = $"Player {userId}";
                MultiplayerUI.PushSystemMessage(FormatLocalized("{0} fell!", displayName));
            }
            catch
            {
            }
        }

        private string ResolveRemotePlayerDisplayName(NetNode net, int userId)
        {
            if (net == null || userId <= 0)
                return string.Empty;

            if (net.TryGetRemoteUsername(userId, out var username) && !string.IsNullOrWhiteSpace(username))
                return username.Trim();

            if (TryGetClientIndex(net.id, userId, out var slot))
            {
                var label = GetClientLabel(slot);
                if (!string.IsNullOrWhiteSpace(label))
                    return label.Trim();
            }

            return string.Empty;
        }

        private void ConsumeReviveRequests(NetNode net)
        {
            if (!_localFakeDead)
            {
                if (net.TryConsumePlayerReviveRequests(out var ignoredRequests))
                    NetNode.ReleaseConsumedList(ignoredRequests);
                return;
            }

            if (!net.TryConsumePlayerReviveRequests(out var requests))
                return;

            try
            {
                var localId = net.id;
                for (int i = 0; i < requests.Count; i++)
                {
                    var req = requests[i];
                    if (req.TargetId != localId || _returnForRevive > 0)
                        continue;

                    if (_localDeadCine is { destroyed: false } cine &&
                        !cine.IsHomunculusNearCorpse(ReviveHomunculusBodyMaxDistancePx))
                        continue;

                    if (!IsReviverPositionValidForLocalCorpse(net, req.ReviverId))
                        continue;

                    if (IsRemotePlayerDowned(req.ReviverId)) continue;
                    if (_spectatorPause is { destroyed: false } pause) pause.shouldClose = true;
                    if (WatchingAnotherRoom)
                    {
                        _returnForRevive = req.ReviverId;
                        _returnRequestedAt = Stopwatch.GetTimestamp();
                    }
                    else
                        ReviveLocalPlayer(net, req.ReviverId);
                    return;
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(requests);
            }
        }

        private bool IsReviverPositionValidForLocalCorpse(NetNode net, int reviverId)
        {
            // One coherent snapshot. The spectator may be following someone in
            // a third room, so validate against the body, never the active camera.
            if (!net.TryGetRemotePose(reviverId, out var x, out var y, out var level, out var room) ||
                !PortableCore.RoomVisibility.Matches(_localDownedLevelId, _bodyRoom, level, room))
                return false;

            var dx = x - _localDownedX;
            var dy = y - _localDownedY;
            return dx * dx + dy * dy <=
                   ReviveRemotePositionValidationPx * ReviveRemotePositionValidationPx;
        }

        private void PruneRemoteDownedStates(NetNode net)
        {
            if (_remoteDowned.Count == 0)
                return;

            _scratchRemoteActiveIds.Clear();
            var localId = net.id;
            if (localId > 0)
                _scratchRemoteActiveIds.Add(localId);

            if (net.IsHost)
                net.CopyConnectedClientIdsTo(_scratchRemoteActiveIds);
            else
                net.CopyRemoteUserIdsTo(_scratchRemoteActiveIds);

            var now = Stopwatch.GetTimestamp();
            var staleAfterTicks = (long)(Stopwatch.Frequency * RemoteDownedStateStaleSeconds);
            var floor = GetCurrentLevelId();

            _scratchStaleRemoteIds.Clear();
            foreach (var pair in _remoteDowned)
            {
                var state = pair.Value;
                var timedOut = staleAfterTicks > 0 &&
                               state.UpdatedAtTicks > 0 &&
                               now - state.UpdatedAtTicks > staleAfterTicks;
                // Native cinematics and layer changes can suspend hero updates
                // for seconds. Silence from a connected teammate is not a revive.
                if (timedOut && (!_scratchRemoteActiveIds.Contains(pair.Key) || state.LevelId != floor))
                    _scratchStaleRemoteIds.Add(pair.Key);
            }

            var combatStateChanged = false;
            for (int i = 0; i < _scratchStaleRemoteIds.Count; i++)
            {
                var staleId = _scratchStaleRemoteIds[i];
                if (TryGetClientIndex(localId, staleId, out var staleIdx))
                {
                    var staleClient = clients[staleIdx];
                    if (staleClient != null)
                    {
                        try { GhostHero.SetCombatTarget(staleClient, true); } catch { }
                    }
                }

                DisposeRemoteDownedCine(staleId);
                _remoteReviveVisibilityGraceUntilTicks.Remove(staleId);
                if (_remoteDowned.Remove(staleId))
                    combatStateChanged = true;
                _downedAnnouncements.Remove(staleId);
            }

            if (combatStateChanged)
                global::SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("remote-down-pruned");
        }

        private static bool ConfirmedRiftDown(dc.pr.Level? level, RemoteDownedState state) =>
            state.FirstDownReportTicks != 0 && ChallengeRift.Confirmed(
                Stopwatch.GetElapsedTime(state.FirstDownReportTicks, state.UpdatedAtTicks).TotalMilliseconds,
                Stopwatch.GetElapsedTime(state.UpdatedAtTicks).TotalMilliseconds) &&
            ChallengeRift.OtherSide(level, state.LevelId) != null;

        internal static bool IsDownedForParty(int id) =>
            IsRemotePlayerDowned(id) || (Instance is { } sync &&
                sync._remoteDowned.TryGetValue(id, out var state) && ConfirmedRiftDown(me?._level, state));

        private bool HasAliveRemoteTeammate(NetNode net)
        {
            // A living teammate may be out of the current room and have no ghost.
            // In particular the first guest can be the only player still alive.
            _scratchRemoteActiveIds.Clear();
            if (net.IsHost)
                net.CopyConnectedClientIdsTo(_scratchRemoteActiveIds);
            else
                net.CopyRemoteUserIdsTo(_scratchRemoteActiveIds);
            _scratchRemoteActiveIds.Remove(net.id);

            if (_scratchRemoteActiveIds.Count == 0)
            {
                if (_remoteDowned.Count > 0)
                    return false;

                if (net.IsHost)
                    return NetNode.ConnectedClientCount > 0;
                return net.IsAlive;
            }

            // Spectating changes the displayed level without moving the body.
            var localLevelId = _localDownedLevelId;
            foreach (var id in _scratchRemoteActiveIds)
            {
                if (!_remoteDowned.TryGetValue(id, out var downed))
                    return true;

                if (!string.Equals(localLevelId, downed.LevelId, StringComparison.Ordinal) &&
                    !ConfirmedRiftDown(_bodyLevel, downed))
                    return true;
            }

            return false;
        }

        private void CaptureAndFreezeLocalHeroPhysics(Hero hero)
        {
            if (hero == null)
                return;

            if (!_localDownedGravityCaptured)
            {
                try { _localDownedOriginalHasGravity = hero.hasGravity || IsSuspendedByBoss(hero); }
                catch { _localDownedOriginalHasGravity = true; }
                _localDownedGravityCaptured = true;
            }

            try { hero.hasGravity = false; } catch { }
            try { hero.cancelVelocities(); } catch { }
            try { hero.dx = 0; } catch { }
            try { hero.dy = 0; } catch { }
            try { hero.bdx = 0; } catch { }
            try { hero.bdy = 0; } catch { }
        }

        // A hold disables gravity until its release. A downed spectator may
        // already be in another level by the time that callback runs.
        private static bool IsSuspendedByBoss(Hero hero)
        {
            if (hero._level?.entities is not { } actors) return false;
            for (int i = 0; i < actors.length; i++)
            {
                var actor = actors.getDyn(i);
                if (actor is dc.en.mob.boss.death.Death { destroyed: false, isChokingHero: true } ||
                    actor is dc.en.mob.boss.Queen { destroyed: false } queen && SameRuntimeObject(queen.grabbedHero, hero) ||
                    actor is dc.en.mob.boss.Dooku { destroyed: false } dracula && SameRuntimeObject(dracula.grabbedHero, hero))
                    return true;
            }
            return false;
        }

        private void RestoreLocalHeroAfterDown(Hero? hero)
        {
            if (hero != null && _localDownedGravityCaptured)
            {
                Ghost.FatalFallRecovery.LeaveDownedState(hero);
                try { hero.hasGravity = _localDownedOriginalHasGravity; } catch { }
                try { hero.cancelVelocities(); } catch { }
                // Dodge.prepare re-arms a buffered press while controls are locked.
                // Expire only that press. Native preUpdate removes it before checking
                // fresh input, leaving the real cooldown and hold-to-dodge intact.
                const int anticipateDodge = 355 << 21;
                if (!hero.destroyed && hero.mainSkillsManager?.getMainSkill(Dodge.Class) is Dodge dodge &&
                    dodge.cd?.fastCheck?.get(anticipateDodge) is dc.tool._Cooldown.CdInst pending)
                    pending.frames = 0;
            }

            _localDownedGravityCaptured = false;
            _localDownedOriginalHasGravity = true;
        }

        private void EnterLocalFakeDeath(Hero hero, NetNode net)
        {
            if (hero == null || net == null || _localFakeDead || _localDeathConversionInProgress)
                return;

            _localDeathConversionInProgress = true;
            // Set this before cancelling skills so any re-entrant kill/onDie/startDeathCine call is
            // stopped before it can enter vanilla death teardown.
            _localFakeDead = true;
            try
            {
                ResetPartyDefeat();
                _localFakeDeadStartedTicks = Stopwatch.GetTimestamp();
                _localDeadCineCreateAfterTicks = _localFakeDeadStartedTicks +
                    (long)(Stopwatch.Frequency * LocalDeadCineCreateDelaySeconds);
                double sprX, sprY;
                if (TryGetHeroLogicalPixelPosition(hero, out sprX, out sprY))
                {
                    // Logical hero coordinates are the feet/physics anchor. Corpse entities use the
                    // same coordinate model, so this avoids the old sprite-pivot mismatch that left
                    // a frozen body visibly hovering above the floor.
                }
                else if (hero.spr != null)
                {
                    sprX = hero.spr.x;
                    sprY = hero.spr.y;
                }
                else
                {
                    try
                    {
                        var cx = hero.cx;
                        var xr = hero.xr;
                        var cy = hero.cy;
                        var yr = hero.yr;
                        sprX = (cx + xr) * 24.0;
                        sprY = (cy + yr) * 24.0;
                    }
                    catch
                    {
                        sprX = 0;
                        sprY = 0;
                    }
                }
                ResolveLocalDownedAnchor(hero, sprX, sprY, out _localDownedX, out _localDownedY);
                // Read the actual lethal-hit position before a skill cancellation can move the hero.
                AbortLocalDiveStateForFakeDeath(hero, "enter-fake-death");
                _localHeldX = _localDownedX;
                _localHeldY = _localDownedY;
                _localDownedAnchorX = _localDownedX;
                _localDownedAnchorY = _localDownedY;
                _hasLocalDownedAnchor = true;
                _localDownedLevelId = GetCurrentLevelId();
                _bodyLevel = hero._level;
                _bodyRoom = ComputeLevelBranchToken(_bodyLevel, _localDownedLevelId);
                _nextDownedStateSendTicks = 0;
                _rescueHold = default;
                _postReviveLockUntilTicks = 0;

                try
                {
                    if (hero.life <= 0)
                        hero.life = 1;
                }
                catch { }

                try { hero._targetable = false; } catch { }
                CaptureAndFreezeLocalHeroPhysics(hero);
                global::SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("local-player-downed");
                try { hero.lockControlsS(10.0); } catch { }
                try { hero.cancelSkillControlLock(); } catch { }
                SnapHeroToDownedPosition(hero, _localDownedX, _localDownedY, clampToGround: true);
                // Do not construct DeadBase from inside Hero.kill/onDie/checkCursedWeaponHit. The
                // next normal frame creates it after the engine finishes the lethal hit stack.

                SendLocalDownedState(net, isDowned: true, force: true);
            }
            catch (Exception ex)
            {
                // Do not fall back into vanilla death after conversion started. Preserve a minimal
                // alive/non-targetable body and let the normal fake-death maintenance recover it.
                Logger.Warning("[NetMod][DeathGuard] fake-death conversion recovered from error: {Message}", ex.Message);
                try { if (hero.life <= 0) hero.life = 1; } catch { }
                try { hero._targetable = false; } catch { }
            }
            finally
            {
                _localDeathConversionInProgress = false;
            }
        }

        private void MaintainLocalFakeDeath(NetNode net)
        {
            if (!_localFakeDead || me == null)
                return;

            var now = Stopwatch.GetTimestamp();
            try
            {
                if (me.life <= 0)
                    me.life = 1;
            }
            catch
            {
            }

            // Decide the all-down state before constructing another GameCinematic. When one
            // player already has a downed-corpse cinematic, creating a second local/remote death
            // cinematic on the same frame can corrupt the HashLink cinematic scheduler and close
            // the client without a managed exception.
            if (!HasAliveRemoteTeammate(net))
            {
                // A revive can already be in flight. Only the host commits a wipe,
                // after all active seats have stayed down through a short grace period.
                SendLocalDownedState(net, isDowned: true, force: false);
                if (!net.IsHost || EndingSync.Started || IsMainLevelTransitionActive) return;
                if (_allDownedSince == 0) _allDownedSince = now;
                if (Stopwatch.GetElapsedTime(_allDownedSince, now).TotalMilliseconds >= 500)
                    BeginPartyDefeat(net);
                return;
            }

            if (WatchingAnotherRoom)
            {
                _allDownedSince = 0;
                HoldSpectator(me);
                SendLocalDownedState(net, isDowned: true, force: false);
                return;
            }

            if (_localDeadCine is { destroyed: true }) _localDeadCine = null;
            if (_localDeadCine == null &&
                (_localDeadCineCreateAfterTicks == 0 || now >= _localDeadCineCreateAfterTicks))
            {
                StartLocalDeadCine(me);
            }

            _allDownedSince = 0;

            CaptureAndFreezeLocalHeroPhysics(me);
            try { me.lockControlsS(0.25); } catch { }
            try { me.cancelSkillControlLock(); } catch { }
            try { me._targetable = false; } catch { }

            var cine = _localDeadCine;
            if (cine != null && cine.TryGetCorpsePixelPosition(out var corpseX, out var corpseY))
            {
                TryUpdateDownedPositionFromCorpse(corpseX, corpseY);
            }

            if (now >= _nextDownedStateSendTicks) CarryBodyToBeastArena(me);
            SnapHeroToDownedPosition(me, _localHeldX, _localHeldY, clampToGround: true);
            SendLocalDownedState(net, isDowned: true, force: false);
        }

        private void MaintainPostRevivePositionLock()
        {
            if (_localFakeDead || me == null)
                return;
            if (_postReviveLockUntilTicks == 0)
                return;

            var now = Stopwatch.GetTimestamp();
            if (now >= _postReviveLockUntilTicks)
            {
                _postReviveLockUntilTicks = 0;
                return;
            }

            SnapHeroToDownedPosition(me, _postReviveLockX, _postReviveLockY);
        }

        private static void SnapHeroToDownedPosition(Hero hero, double x, double y, bool clampToGround = true)
        {
            if (hero == null || !double.IsFinite(x) || !double.IsFinite(y))
                return;

            try
            {
                if (clampToGround)
                    DownedPlacement.Place(hero, x, y);
                else
                    hero.setPosPixel(x, y);
            }
            catch { }
        }

        private void ReviveLocalPlayer(NetNode net, int reviverId)
        {
            if (me == null)
                return;

            ResetPartyDefeat();
            var hero = me;
            _localFakeDead = false;
            _rescueHold = default;
            _localFakeDeadStartedTicks = 0;
            _localDeadCineCreateAfterTicks = 0;
            _nextDownedStateSendTicks = 0;
            ClearBodyRoom();
            _localDownedLevelId = string.Empty;
            _hasLocalDownedAnchor = false;
            _localDownedAnchorX = 0;
            _localDownedAnchorY = 0;
            StopLocalDeadCine();
            RestoreLocalHeroAfterDown(hero);

            var (reviveX, reviveY) = BeastRevivePoint(hero, _localDownedX) ??
                (_localDownedX, _localDownedY - LocalReviveBodyYOffsetPx);
            SnapHeroToDownedPosition(hero, reviveX, reviveY);
            try
            {
                _postReviveLockX = hero.get_targetSprPosX();
                _postReviveLockY = hero.get_targetSprPosY();
            }
            catch
            {
                _postReviveLockX = reviveX;
                _postReviveLockY = reviveY;
            }
            _postReviveLockUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * PostRevivePositionLockSeconds);
            _localHeldX = _postReviveLockX;
            _localHeldY = _postReviveLockY;

            try { hero.cancelVelocities(); } catch { }
            try { hero.cancelSkillControlLock(); } catch { }
            try { hero.unlockControls(); } catch { }
            try { hero._targetable = true; } catch { }
            global::SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("local-player-revived");

            RestoreReviveHealth(hero);
            GiveRecoveryShield(hero);
            SendLocalDownedState(net, isDowned: false, force: true, revivedBy: reviverId);
            RescueFeedback(hero, Tr.Of("得救了！", "You were revived!", "Вас спасли!"), 0x77F69B);
        }

        // Use only the native Ygdar Orus Li Ox shield. Invoking the mutation
        // itself would also consume it, change HP and clear status effects.
        internal static void GiveRecoveryShield(Hero hero)
        {
            const int shield = 28;
            const double seconds = 3;
            if (hero.destroyed || hero.life <= 0 || !SameRuntimeObject(hero, me) ||
                IsLocalPlayerDowned() || PartyDefeatActive) return;
            if (hero.hasAffect(shield) && hero.getHighestAffectDurationS(shield) >= seconds) return;
            hero.setAffectS(shield, seconds, Ref<double>.Null, null);
        }

        // On a level change while downed, vanilla assigns _team but skips
        // registration. Setting _targetable afterwards does not put the Hero
        // back in TeamIterator, so area attacks never see their victim.
        private static void EnsureHeroTeamMembership(Hero? hero)
        {
            if (IsLocalPlayerDowned() || hero is not { destroyed: false, life: > 0, _targetable: true } ||
                hero._level is not { teamHero: { members: { } members } team } level ||
                !SameRuntimeObject(hero._team, team) || !SameRuntimeObject(hero, level.game?.hero)) return;
            for (int i = 0; i < members.length; i++)
                if (members.getDyn(i) is dc.Entity member && SameRuntimeObject(member, hero)) return;
            team.addMember(hero);
        }

        private static void RestoreReviveHealth(Hero hero)
        {
            EnsureHeroTeamMembership(hero);
            // Returning from spectating can bring the body back on screen while
            // the hero is still hidden. Vanilla hides the tip then and won't
            // revisit it when only the hero's visibility changes. A cursed
            // hit may leave more than half HP, so restore it before the heal check.
            if (hero.curseCounter > 0 && hero.curseLabel is { destroyed: false, visible: false } label)
                label.show();

            int target = Math.Max(1, (hero.maxLife + 1) / 2);
            if (hero.life >= target) return;
            try { hero.heal(target - hero.life); } catch { }
            if (hero.life < target) hero.life = target;
        }

        private static void RescueFeedback(Hero hero, string message, int color)
        {
            PopText? feedback = null;
            try
            {
                feedback = hero.popText(message.AsHaxeString(), color);
                // When a nearby item has a card above the hero, start the
                // floating text in the space vacated by the rescue tip.
                if (feedback != null && hero.focused?.largeTip?.visible == true && hero.spr != null)
                {
                    feedback.isTracked = false;
                    feedback.startIGY = hero.spr.y + 34;
                }
            }
            catch { }
            if (feedback == null) MultiplayerUI.PushSystemMessage(message, 1.5, 0.5);
        }

        private void ProcessReviveHold(NetNode net)
        {
            var now = Stopwatch.GetTimestamp();
            var nearest = FindNearestReviveTarget();
            if (_rescueHold.Pending)
            {
                var target = _rescueHold.Target;
                if (!_rescueHold.Expire(now))
                {
                    if (nearest?.UserId == target) ShowReviveHintFor(target, true, _rescueHold.Progress);
                    else ClearReviveHints();
                    return;
                }
                if (nearest?.UserId == target && me != null)
                    RescueFeedback(me, Tr.Of("救援中断", "Revive interrupted", "Спасение прервано"), 0xFF8474);
            }

            if (me == null || nearest == null)
            {
                _rescueHold = default;
                ClearReviveHints();
                return;
            }

            bool available = HasReviveFlask(me);
            bool held = available && ReviveInput.IsReviveHoldInputDown(me);
            bool send = _rescueHold.Advance(nearest.UserId, held, available, now);
            if (!available && IsGearDrop(me.focused)) ClearReviveHints();
            else ShowReviveHintFor(nearest.UserId, available, _rescueHold.Progress);
            if (send) net.SendPlayerReviveRequest(nearest.UserId);
        }

        private static bool HasReviveFlask(Hero hero)
        {
            try { return hero.mainSkillsManager?.getMainSkill(Heal.Class) is Heal heal && heal.get_healings() > 0; }
            catch { return false; }
        }

        private RemoteDownedState? FindNearestReviveTarget()
        {
            if (me == null || _remoteDowned.Count == 0)
                return null;

            var localLevelId = GetCurrentLevelId();
            RemoteDownedState? nearest = null;
            var x = me.spr?.x ?? 0;
            var y = me.spr?.y ?? 0;
            var bestDistSq = double.MaxValue;

            foreach (var state in _remoteDowned.Values)
            {
                if (state == null || state.UserId <= 0)
                    continue;

                if (!string.IsNullOrEmpty(localLevelId) &&
                    !string.IsNullOrEmpty(state.LevelId) &&
                    !string.Equals(state.LevelId, localLevelId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!IsInLocalRoom(state.UserId)) continue;

                var dx = state.X - x;
                var dy = state.Y - y;
                var distSq = dx * dx + dy * dy;
                if (distSq > ReviveUseDistancePx * ReviveUseDistancePx)
                    continue;

                if (state.HasHeadPosition)
                {
                    var hdx = state.HeadX - state.X;
                    var hdy = state.HeadY - state.Y;
                    var headBodyDistSq = hdx * hdx + hdy * hdy;
                    var maxHeadBodySq = ReviveHomunculusBodyMaxDistancePx * ReviveHomunculusBodyMaxDistancePx * 16.0;
                    if (headBodyDistSq > maxHeadBodySq)
                        continue;
                }

                // Keep a completed bar on its own body until acknowledgement,
                // even if another downed teammate briefly becomes closer.
                if (_rescueHold.Pending && _rescueHold.Target == state.UserId) return state;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    nearest = state;
                }
            }

            return nearest;
        }

        private bool TryConsumeOneFlask(Hero hero)
        {
            if (hero == null)
                return false;

            try
            {
                var manager = hero.mainSkillsManager;
                if (manager == null)
                    return false;

                var heal = manager.getMainSkill(Heal.Class) as Heal;
                if (heal == null)
                    return false;

                var current = heal.get_healings();
                if (current <= 0)
                    return false;

                var next = current - 1;
                if (next < 0)
                    next = 0;
                heal.set_healings(next);
                heal.setFlaskGlow();

                try
                {
                    var max = heal.get_maxHealings();
                    var hud = dc.ui.HUD.Class.ME;
                    hud?.setHealings(heal.get_healings(), max);
                }
                catch { }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SendLocalDownedState(NetNode net, bool isDowned, bool force, int revivedBy = 0)
        {
            if (net == null || net.id <= 0)
                return;

            double? headX = null;
            double? headY = null;
            string? headAnim = null;
            if (isDowned && _localDeadCine != null && _localDeadCine.TryGetHomunculusPixelPosition(out var hx, out var hy))
            {
                headX = hx;
                headY = hy;
                _localDeadCine.TryGetHomunculusAnim(out headAnim);
            }

            var now = Stopwatch.GetTimestamp();
            var resend = (long)(Stopwatch.Frequency * DownedStateResendSeconds);
            if (isDowned && headX.HasValue && headY.HasValue)
            {
                var fastResend = (long)(Stopwatch.Frequency * DownedHeadStateResendSeconds);
                if (fastResend > 0 && (resend <= 0 || fastResend < resend))
                    resend = fastResend;
            }
            if (!force && _nextDownedStateSendTicks != 0 && now < _nextDownedStateSendTicks)
                return;

            var level = isDowned
                ? (!string.IsNullOrWhiteSpace(_localDownedLevelId) ? _localDownedLevelId : GetCurrentLevelId())
                : GetCurrentLevelId();
            var x = isDowned ? _localDownedX : (me?.spr?.x ?? _localDownedX);
            var y = isDowned ? _localDownedY : (me?.spr?.y ?? _localDownedY);

            if (isDowned && _bodyRoom < 0 && _bodyLevel != null)
                _bodyRoom = ComputeLevelBranchToken(_bodyLevel, level);
            net.SendPlayerDownState(isDowned, x, y, level, headX, headY, headAnim, revivedBy,
                isDowned ? _bodyRoom : ActiveRoomToken);
            _nextDownedStateSendTicks = now + resend;
        }

        private string GetCurrentLevelId()
        {
            // Reuses the map-reference-keyed cache from the position send path: this runs from
            // several per-frame consumers (revive anchors, downed state, hints) and each call used
            // to allocate map.id.ToString() + Trim().
            try
            {
                var currentLevelId = GetPositionLevelIdCached();
                if (!string.IsNullOrWhiteSpace(currentLevelId))
                    return currentLevelId;
            }
            catch
            {
            }

            if (!string.IsNullOrWhiteSpace(levelId))
                return levelId.Trim();

            return string.Empty;
        }

        private void ResetFakeDeathState(
            bool unlockLocalHero,
            bool sendNetworkUpState,
            bool clearRemoteDownedTracking = true,
            bool clearDownedAnnouncements = true)
        {
            ResetPartyDefeat();
            var wasFakeDead = _localFakeDead;
            var hadRemoteDowned = _remoteDowned.Count > 0;
            _localFakeDead = false;
            _localDeathConversionInProgress = false;
            _fakeDeathFlowInProgress = false;
            _rescueHold = default;
            _localFakeDeadStartedTicks = 0;
            _localDeadCineCreateAfterTicks = 0;
            StopLocalDeadCine();
            _localDownedX = 0;
            _localDownedY = 0;
            _localHeldX = 0;
            _localHeldY = 0;
            ClearBodyRoom();
            _localDownedLevelId = string.Empty;
            _nextDownedStateSendTicks = 0;
            _postReviveLockUntilTicks = 0;
            _postReviveLockX = 0;
            _postReviveLockY = 0;
            _hasLocalDownedAnchor = false;
            _localDownedAnchorX = 0;
            _localDownedAnchorY = 0;
            _lastLocalDamageWasEnvironmental = false;
            _lastLocalDamageContextTicks = 0;
            var hero = GetLiveLocalHero();
            RestoreLocalHeroAfterDown(hero);
            _rescueKeyHeld = false;
            ResetSafeReviveAnchorHistory(string.Empty);
            ClearReviveHints();
            if (clearRemoteDownedTracking)
                _remoteDowned.Clear();
            _remoteReviveVisibilityGraceUntilTicks.Clear();
            if (clearDownedAnnouncements)
                _downedAnnouncements.Clear();
            DisposeAllRemoteDownedCines();
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client != null)
                {
                    try { GhostHero.SetCombatTarget(client, true); } catch { }
                }
            }

            if (unlockLocalHero && hero != null)
            {
                try { hero.cancelSkillControlLock(); } catch { }
                try { hero.unlockControls(); } catch { }
                try { hero._targetable = true; } catch { }
            }

            if (sendNetworkUpState && wasFakeDead && hero != null && _net != null && _netRole != NetRole.None)
            {
                try { _net.SendPlayerDownState(false, hero.spr?.x ?? 0, hero.spr?.y ?? 0, GetCurrentLevelId()); } catch { }
            }

            if (wasFakeDead || hadRemoteDowned)
                global::SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.NotifyPlayerCombatStateChanged("fake-death-reset");
        }

        private static string Localize(string message)
        {
            return GetText.Instance.GetString(message);
        }

        private static string FormatLocalized(string format, params object[] args)
        {
            var localizedFormat = Localize(format);
            try
            {
                return string.Format(CultureInfo.InvariantCulture, localizedFormat, args);
            }
            catch
            {
                return string.Format(CultureInfo.InvariantCulture, format, args);
            }
        }

        private static void EnsureHeroVisibilityAfterRoomChange(Hero? hero)
        {
            if (hero == null)
                return;

            try
            {
                if (WorldSync.IsLocalPlayerDowned())
                    return;
            }
            catch
            {
            }

            SetCoopHeroVisibility(hero, true);
        }

        private static void SetCoopHeroVisibility(Hero hero, bool visible)
        {
            try
            {
                hero.visible = visible;
                if (hero.heroHead is not { } head) return;
                head.customHeadSpr?.set_visible(visible);
                head.customBackSpr?.set_visible(visible);
                head.headNormalSb?.set_visible(visible);
                head.headAddSb?.set_visible(visible);
                head.eye?.set_visible(visible);
            }
            catch { }
        }

        internal static void ResetDownedPlayersForRestart()
        {
            var instance = Instance;
            if (instance == null)
                return;

            try
            {
                // Broadcast the revived (not-downed) state on restart so the peer clears its stale
                // remote-downed tracking; otherwise the host keeps pinning this player as a corpse
                // and gates interactions (e.g. exit doors) as if still downed.
                instance.ResetFakeDeathState(unlockLocalHero: true, sendNetworkUpState: true);
            }
            catch
            {
            }
        }
    }
}


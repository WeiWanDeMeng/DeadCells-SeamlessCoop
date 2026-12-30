using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.Mobs.Levelinit;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {
        private static bool IsMobOnScreenForSync(Mob mob)
        {
            if (mob == null)
                return false;

            var hasVisibility = TryGetMobVisibilityState(mob, out var isOnScreen, out _, out _);
            if (hasVisibility && isOnScreen)
                return true;

            if (IsHost(LobbySession.NetRef) && TryGetMobSyncId(mob, out var mobSyncId) && mobSyncId >= 0 &&
                IsMobClientVisibleForSync(mobSyncId))
                return true;

            return false;
        }

        /// <summary>
        /// When a mob is off-screen we still must push state for HP changes and death (host → clients).
        /// </summary>
        private static bool IsMobClientVisibleForSync(int mobSyncId)
        {
            if (mobSyncId < 0)
                return false;

            lock (Sync)
            {
                return hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var users) &&
                       users != null &&
                       users.Count > 0;
            }
        }

        /// <summary>
        /// Client → host affect payloads must still send when HP/death matters while off-screen.
        /// </summary>
        private static void SetHostClientInterestLocked(int mobSyncId, int userId, bool isInterested)
        {
            if (mobSyncId < 0 || userId <= 0)
                return;

            if (!isInterested)
            {
                if (!hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var existing))
                    return;

                existing.Remove(userId);
                if (existing.Count <= 0)
                {
                    hostClientInterestUsersBySyncId.Remove(mobSyncId);

                    // Phase 16: the last interested client just left this mob, so it is now eligible
                    // for the relevance-before-observation fast-path skip. Drop the observed and
                    // last-sent caches carried over from the old interest window: their payload
                    // strings were built against a possibly-changed mob and would be reused as-is by
                    // TryBuildHostMobDeltaSnapshot on a later re-interest ForceState, which would
                    // send stale type/state/animation data. Removing them forces the next
                    // observation (or ForceState build) to reconstruct a fresh authoritative payload.
                    hostObservedMobStatesBySyncId.Remove(mobSyncId);
                    hostLastSentMobStatesBySyncId.Remove(mobSyncId);
                }
                return;
            }

            if (!hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var users) || users == null)
            {
                users = new HashSet<int>();
                hostClientInterestUsersBySyncId[mobSyncId] = users;
            }

            users.Add(userId);
        }

        private static void ClearHostClientInterestLocked()
        {
            foreach (var users in hostClientInterestUsersBySyncId.Values)
                users?.Clear();

            hostClientInterestUsersBySyncId.Clear();
        }

        private static readonly List<int> s_hostInterestPurgeSyncIdsScratch = new();

        /// <summary>
        /// Phase 17: purge every interest entry owned by a single client. Called from the host
        /// disconnect funnel (HandleNetworkDisconnectGhostCleanup) so a disconnected client can
        /// never keep mobs "interested" — stale userIds otherwise held the Phase 16 relevance gate
        /// open and kept the host observing/sending for mobs nobody is looking at, until the next
        /// level reset.
        /// </summary>
        internal static void RemoveHostClientInterestForUser(int userId)
        {
            if (userId <= 0)
                return;

            // UpdateRoomTargets retires the hidden encounter actor on the
            // next host tick even if this guest never sent a draw request.
            if (CoopParty.IsGuest(userId) && OffLayer[userId] is { } slot) slot.Seen = 0;
            lock (Sync)
            {
                if (hostClientInterestUsersBySyncId.Count == 0)
                    return;

                s_hostInterestPurgeSyncIdsScratch.Clear();
                foreach (var pair in hostClientInterestUsersBySyncId)
                {
                    var users = pair.Value;
                    if (users == null)
                        continue;
                    users.Remove(userId);
                    if (users.Count == 0)
                        s_hostInterestPurgeSyncIdsScratch.Add(pair.Key);
                }

                if (s_hostInterestPurgeSyncIdsScratch.Count == 0)
                    return;

                for (var i = 0; i < s_hostInterestPurgeSyncIdsScratch.Count; i++)
                {
                    var syncId = s_hostInterestPurgeSyncIdsScratch[i];
                    hostClientInterestUsersBySyncId.Remove(syncId);
                    // Phase 16 invariant: the last interested client left, so drop the observed and
                    // last-sent caches. A later re-interest ForceState then rebuilds a fresh
                    // authoritative payload instead of reusing one built for the old client.
                    hostObservedMobStatesBySyncId.Remove(syncId);
                    hostLastSentMobStatesBySyncId.Remove(syncId);
                }

                s_hostInterestPurgeSyncIdsScratch.Clear();
            }
        }

        private static void TryRecoverClientSyncMobLifeAfterLocalDamage(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net) || !IsSyncMob(mob))
                return;

            if (BossSyncHelpers.IsBossMob(mob))
            {
                // Client hits are damage intents. Let native onDamage produce local hit feedback,
                // then restore the last host-owned life immediately so client-only threshold and
                // phase transitions cannot start a second boss timeline before the host responds.
                var authoritativeLife = System.Math.Max(1, fallbackLife);
                lock (Sync)
                {
                    if (clientMobHealth.TryGetValue(mob, out var target) && target.Life > 0)
                        authoritativeLife = target.Life;
                }

                try
                {
                    if (!mob.destroyed)
                        mob.life = System.Math.Max(1, authoritativeLife);
                }
                catch
                {
                }
                return;
            }

            try
            {
                if (mob.life <= 0)
                {
                    // Was alive before this damage (fallbackLife > 0) and dead after — keep dead so lethal
                    // hit|0 can be sent and host can apply kill; do not resurrect here.
                    if (fallbackLife > 0)
                        return;

                    mob.life = System.Math.Max(1, fallbackLife);
                }
            }
            catch
            {
            }
        }

        private static void TryApplyHostClientVisibilityInterest(Mob mob)
        {
            if (mob == null)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                return;

            if (!IsMobClientVisibleForSync(syncId))
                return;

            // The guest can see this enemy before the rolling activation scan
            // reaches it. Keep the wake through the culling pass inside native
            // preUpdate. Waking again on each frame cancels all velocity.
            if (s_hostRemoteActivationPlayers.Count != 0)
            {
                mob = HostCombatActor(mob);
                if (!RemoteInterest.Contains(mob) && IsMobHostileToPlayers(mob) &&
                    IsMobNearAnyRemotePlayer(mob, s_hostRemoteActivationPlayers))
                    RemoteInterest.Add(mob);
            }
            PromoteMobToSyncVisibleState(mob);
        }

        private static void PromoteMobToSyncVisibleState(dc.Entity mob)
        {
            if (mob == null)
                return;

            try
            {
                var wasOutOfGame = mob.isOutOfGame;
                mob.isOnScreen = true;
                if (mob.onScreenRecent < 1.0)
                    mob.onScreenRecent = 1.0;
                mob.isOutOfGame = false;
                mob.lastOutOfGame = false;
                if (wasOutOfGame)
                    mob.onOutOfGameChange();
            }
            catch
            {
            }
        }

        private static bool TryBuildHostMobDeltaSnapshot(
            Mob mob,
            int mobSyncId,
            bool forceFullState,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot,
            HostMobSyncPriority? priorityHint = null,
            string? prebuiltAnimPayload = null)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null)
                return false;

            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var life = mob.life;
            var maxLife = mob.maxLife;
            var animPayload = string.Empty;
            var mobType = string.Empty;
            var statePayload = string.Empty;
            HostMobObservedState observed = default;
            var hasObserved = false;
            var payloadDirty = false;
            HostMobSentState previous;
            var hadPrevious = false;
            var ft = GetCurrentFrame(mob);
            double dx = 0.0, dy = 0.0;
            try { dx = mob.dx + mob.bdx; dy = mob.dy + mob.bdy; } catch { }

            lock (Sync)
            {
                hasObserved = hostObservedMobStatesBySyncId.TryGetValue(mobSyncId, out observed);
                payloadDirty = hostStatePayloadDirtySyncIds.Contains(mobSyncId);
                hadPrevious = hostLastSentMobStatesBySyncId.TryGetValue(mobSyncId, out previous);
            }

            if (hasObserved && !payloadDirty)
            {
                animPayload = prebuiltAnimPayload ?? observed.AnimPayload;
                mobType = observed.MobType;
                statePayload = observed.StatePayload;
            }
            else
            {
                animPayload = prebuiltAnimPayload ?? BuildAnimPayload(mob);
                mobType = BuildMobStateTypeSignature(mob);
                statePayload = BuildHostMobStatePayload(mob);
            }

            var current = new HostMobSentState(x, y, dir, life, maxLife, animPayload, mobType, statePayload);
            var resolvedPriority = priorityHint ?? GetHostMobSyncPriority(mob);
            var positionEpsilon = GetHostStatePositionEpsilon(resolvedPriority);
            var lifeChanged = !hadPrevious || previous.Life != life || previous.MaxLife != maxLife;
            var payloadChanged = !hadPrevious ||
                                 !string.Equals(previous.Type, mobType, StringComparison.Ordinal) ||
                                 !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal);
            var animChanged = !hadPrevious ||
                              !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);
            var positionChanged = !hadPrevious ||
                                  !IsApproximatelyEqual(previous.X, x, positionEpsilon) ||
                                  !IsApproximatelyEqual(previous.Y, y, positionEpsilon) ||
                                  previous.Dir != dir;
            var teleportDiscontinuity = hadPrevious &&
                                        ShouldTreatMobMoveAsTeleport(
                                            previous.X,
                                            previous.Y,
                                            x,
                                            y,
                                            animPayload);

            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged && !animChanged && !positionChanged)
            {
                return false;
            }

            var moveOnly = !forceFullState && hadPrevious && !lifeChanged && !payloadChanged &&
                           !teleportDiscontinuity && (positionChanged || animChanged);
            var moveInterval = moveOnly ? GetHostMobMoveInterval(resolvedPriority, mob) : 0;
            lock (Sync)
            {
                // Defer before updating the delta baseline. Otherwise a mob stopping
                // between send slots would compare equal to its unsent final position.
                if (moveOnly && !s_hostSendPacing.CanSendMovement(
                        mobSyncId, ft, moveInterval, previous.AnimPayload, animPayload))
                {
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.Move);
                    return false;
                }
                hostLastSentMobStatesBySyncId[mobSyncId] = current;
            }

            // Ordinary movement can use the droppable MOBMOVE stream. Teleports/warps must use a
            // reliable MOBSTATE keyframe so one lost realtime packet cannot leave the peer at the
            // pre-teleport position for the rest of the fight.
            if (moveOnly)
            {
                sendStateSnapshot = false;
                moveSnapshot = new NetNode.MobMoveSnapshot(
                    mobSyncId,
                    x,
                    y,
                    dir,
                    animChanged ? animPayload : string.Empty,
                    identityToken,
                    ft,
                    dx,
                    dy);
                return true;
            }

            // A teleport keyframe includes full identity/animation/state metadata. If the client
            // lost the sync-id binding at the same moment, the reliable packet can repair it instead
            // of arriving as an untyped position that cannot be matched safely.
            var sendFullMetadata = forceFullState || teleportDiscontinuity;
            var snapshotAnimPayload = sendFullMetadata
                ? animPayload
                : hadPrevious && !animChanged ? string.Empty : animPayload;
            var snapshotMobType = sendFullMetadata
                ? mobType
                : hadPrevious &&
                                  string.Equals(previous.Type, mobType, StringComparison.Ordinal)
                ? string.Empty
                : mobType;
            var snapshotStatePayload = sendFullMetadata
                ? EncodeStatePayloadForWire(statePayload)
                : hadPrevious &&
                                       string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal)
                ? string.Empty
                : EncodeStatePayloadForWire(statePayload);

            stateSnapshot = new NetNode.MobStateSnapshot(
                mobSyncId,
                x,
                y,
                dir,
                life,
                maxLife,
                snapshotAnimPayload,
                snapshotMobType,
                WithControlTimes(mob, snapshotStatePayload),
                identityToken,
                ft,
                dx,
                dy);
            return true;
        }

        private static bool TryGetMobVisibilityState(Mob mob, out bool isOnScreen, out bool isOutOfGame, out double onScreenRecent)
        {
            isOnScreen = false;
            isOutOfGame = true;
            onScreenRecent = 0.0;
            if (mob == null)
                return false;

            try
            {
                isOnScreen = mob.isOnScreen;
                isOutOfGame = mob.isOutOfGame;
                onScreenRecent = mob.onScreenRecent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static HostMobSyncPriority GetHostMobSyncPriority(Mob? mob)
        {
            if (mob == null)
                return HostMobSyncPriority.Dormant;
            if (BossSyncHelpers.IsBossMob(mob) || HasValidLivingPlayerCombatTarget(mob))
                return HostMobSyncPriority.Active;

            if (TryGetMobSyncId(mob, out var syncId) && syncId >= 0 && IsMobClientVisibleForSync(syncId))
                return HostMobSyncPriority.Active;

            TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent);

            if (isOnScreen)
                return HostMobSyncPriority.Active;
            if (onScreenRecent > 0.0 || !isOutOfGame)
                return HostMobSyncPriority.MidRange;

            return HostMobSyncPriority.Dormant;
        }

        private static double GetHostStatePositionEpsilon(HostMobSyncPriority priority) =>
            priority switch
            {
                HostMobSyncPriority.Active => MobStatePositionEpsilon,
                HostMobSyncPriority.MidRange => HostMobStateMidPositionEpsilon,
                _ => HostMobStateDormantPositionEpsilon
            };

        private static string BuildHostMobStatePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            var presencePayload = BuildMobAffectPresencePayload(mob);
            // Phase 2: stamp the stable boss identity (host-only; 0 for non-bosses) so the client can
            // rebind this boss across native phase/proxy rebuilds by identity instead of proximity.
            var bossEntityId = GetOrAssignHostBossEntityId(mob);
            var payload = AppendPylons(mob, AppendEnemyStage(mob,
                BossStateSync.AppendBossState(presencePayload, mob, bossEntityId)));
            return AppendAmbush(mob, payload);
        }

        private static bool IsApproximatelyEqual(double a, double b, double epsilon)
        {
            return System.Math.Abs(a - b) <= epsilon;
        }

        private static string BuildMobAffectPresencePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return string.Empty;

                StringBuilder? builder = null;
                for (int i = 0; i < affects.length; i++)
                {
                    if (IsPersonalAffect(i) || TryGetDynLength(affects.getDyn(i)) <= 0)
                        continue;

                    builder ??= new StringBuilder(affects.length * 3);
                    if (builder.Length > 0)
                        builder.Append('.');

                    builder.Append(i.ToString(CultureInfo.InvariantCulture));
                }

                return builder?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string EncodeStatePayloadForWire(string? payload)
        {
            var safePayload = payload ?? string.Empty;
            return safePayload.Length == 0 ? ExplicitEmptyStatePayloadMarker : safePayload;
        }

        private static bool TryDecodeStatePayloadFromWire(string? wirePayload, out string payload)
        {
            var safePayload = wirePayload ?? string.Empty;
            if (safePayload.Length == 0)
            {
                payload = string.Empty;
                return false;
            }

            if (string.Equals(safePayload, ExplicitEmptyStatePayloadMarker, StringComparison.Ordinal))
            {
                payload = string.Empty;
                return true;
            }

            payload = safePayload;
            return true;
        }

        private static string ExtractAffectPresenceSignature(string? payload)
        {
            var parsed = ParseAffectStatePayload(payload);
            if (parsed.Count == 0)
                return string.Empty;

            var ids = new List<int>(parsed.Count);
            foreach (var affectId in parsed)
                ids.Add(affectId);
            ids.Sort();
            return string.Join(".", ids);
        }

        private void Hook_Mob_contactAttack(Hook_Mob.orig_contactAttack orig, Mob self, Entity pow)
        {
            var net = LobbySession.NetRef;
            if (SkipHeroContact(pow)) return;
            if (IsClient(net) && IsPendingReplicaDeath(self)) return;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(pow))
                return;

            orig(self, pow);

            if (!IsHost(net) || !IsPreservablePlayerCombatTargetForMob(self, pow))
                return;

            if (ShouldSendHostContactPacket(self, pow))
                TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, pow);
        }

        private void Hook_Mob_onTouch(Hook_Mob.orig_onTouch orig, Mob self, Entity atk)
        {
            var net = LobbySession.NetRef;
            if (SkipHeroContact(atk)) return;
            if (IsClient(net) && IsPendingReplicaDeath(self)) return;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(atk))
                return;

            var previous = _collider;
            _collider = atk is Mob && IsHost(net) ? self : null;
            try { orig(self, atk); }
            finally { _collider = previous; }

            if (!IsHost(net) || !IsSyncMob(self) || !IsPreservablePlayerCombatTargetForMob(self, atk))
                return;

            EnsureMobTracked(self);
            if (ShouldSendHostContactPacket(self, atk))
                TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, atk);
        }

        private void Hook_OldMobSkill_execute(Hook_OldMobSkill.orig_execute orig, OldMobSkill self, double? a)
        {
            if (!CanUseAttack(self, self.owner)) return;
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ownerMob is dc.en.mob.Spinner or dc.en.mob.CastleKnight && self?.id?.ToString() == "spin" &&
                !CanStartSpin(ownerMob)) return;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            if (IsClient(net) && ownerMob != null && self?.id?.ToString() is { Length: > 0 } action &&
                WaitForHostRelease(ownerMob, action, self))
            {
                if (!WorldSync.SameRuntimeObject(self, _bossRelease))
                {
                    // Keep chargeArea for the host release. Calling orig here would
                    // also executeOnArea even if dynOnExecute were muted.
                    RegisterClientQueuedOldSkillMarker(ownerMob, action);
                    return;
                }
                _bossRelease = null;
            }

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob is dc.en.mob.boss.Queen queen && skillId == QueenCutSkill &&
                net is { IsHost: true, HasRemote: true } && self != null)
            {
                ExecuteQueenCut(orig, queen, self, a);
                return;
            }
            int? cast = IsHost(net) && ownerMob is dc.en.mob.boss.GardenerBoss gardener && self != null && IsGardenerCast(skillId)
                ? CaptureGardenerCast(gardener, self) : null;
            if (ownerMob is dc.en.mob.boss.KingsHand && IsThroneCast(skillId) && net is { IsHost: true, HasRemote: true })
                cast = ownerMob._level?.entities?.length;
            if (ownerMob is dc.en.mob.boss.Dooku step && skillId == "shadowStep" && WorldSession != null)
            {
                var prior = _landingStep;
                _landingStep = step;
                try
                {
                    orig(self, a);
                    // A cooldown may prevent resetAction from choosing another
                    // skill. In that case the normal release below is still due.
                    if (_landingStep == null && IsHost(net)) return;
                }
                finally { _landingStep = prior; }
            }
            else if (WorldSession != null && (ownerMob is dc.en.mob.boss.Queen && skillId == "grabHero" ||
                                        ownerMob is dc.en.mob.boss.Dooku && skillId == "grab"))
            {
                // Both callbacks test the current nemesis against the already
                // oriented hitbox. Each machine has exactly one real Hero.
                var aimed = ownerMob.nemesisTarget;
                var local = WorldSync.me;
                ownerMob.nemesisTarget = local is { destroyed: false, life: > 0 } &&
                    !WorldSync.IsLocalPlayerDowned() && WorldSync.SameRuntimeObject(local._level, ownerMob._level)
                    ? local : null;
                try { orig(self, a); }
                finally { if (!ownerMob.destroyed) ownerMob.nemesisTarget = aimed; }
            }
            else orig(self, a);

            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            if (IsClient(net))
            {
                RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                return;
            }

            if (!IsHost(net))
                return;

            // This instant skill only chooses a platform edge, randomly
            // for the boss. Movement covers the approach. EnemyStage carries
            // the actual emergence, crossing and retreat.
            if (ownerMob is dc.en.mob.SewerTtcl or dc.en.mob.boss.BeholderTtcl && skillId == "sweep") return;
            // Replayed at the start of the telegraph, with the host's laser
            // target. Replaying execute again would hit the same platform twice.
            if (ownerMob is dc.en.mob.boss.DookuBeast && IsBeastLaser(skillId)) return;
            TrySendHostMobAttack(ownerMob, OldSkillChargeCompletePacketPrefix + skillId, false, cast);
            // A charge that starts against a wall can also finish in this
            // physics step, before the first postUpdate observation.
            if (skillId == "shieldCharge") ObserveHostContact(ownerMob);
        }

        private bool Hook_OldSkill_prepare(Hook_OldSkill.orig_prepare orig, OldSkill self, int? data)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ownerMob != null && !CanUseAttack(self, ownerMob)) return false;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return false;

            if (IsLocalSatyrTurn(ownerMob, self)) return false;
            if (IsReplicaPlainCharge(ownerMob, self) && !IsClientNetworkAttackReplayAllowed(ownerMob))
                return false;

            if (self is not OldMobSkill && ownerMob != null && net is { HasRemote: true, IsAlive: true } &&
                self?.id?.ToString() is { } move && IsHostMovement(ownerMob, move) && IsSyncMob(ownerMob) &&
                (!net.IsHost || !CanPrepareMovement(ownerMob, move))) return false;

            if (ownerMob is dc.en.mob.boss.TimeKeeper keeper && net is { HasRemote: true } &&
                self?.id?.ToString() == "shuriken" && !HasShurikenTarget(keeper))
                return false;

            if (ownerMob is dc.en.mob.boss.Collector collector &&
                WorldSync.SameRuntimeObject(collector.throwBombSkill, self) && !HasBombTarget(collector))
                return false;
            if (WorldSession != null && ownerMob is dc.en.mob.Boss && self is not OldMobSkill &&
                IsContactSkill(ownerMob, self?.id?.ToString()) && IsClient(net) &&
                !IsClientNetworkAttackReplayAllowed(ownerMob)) return false;

            // Avoid starting an independent volley while the replica's
            // behaviour tree wakes up during the arena opening.
            if (IsClient(net) && ownerMob is dc.en.mob.boss.Beholder &&
                self?.id?.ToString() is "spikesShoot" or "dash" &&
                !IsClientNetworkAttackReplayAllowed(ownerMob)) return false;

            var prepared = false;
            try
            {
                prepared = self != null && ownerMob is dc.en.mob.boss.Beholder eye && WorldSession is { } party &&
                           WorldSync.SameRuntimeObject(self, eye.dashAtk)
                    ? PrepareEyeDash(orig, eye, self, data, party.IsHost)
                    : orig(self, data);
            }
            catch
            {
                return false;
            }

            if (!prepared || self is OldMobSkill || WorldSync.SameRuntimeObject(self, _shurikenChain))
                return prepared;

            // OldSkill.prepare still returns true if its on-start callback
            // interrupts the wind-up (a blocked automaton dash or a bat
            // losing its target). Don't send that cue or force its release
            // when a guest is reconstructing the missing wind-up.
            if (ownerMob != null && HasPlainCharge(ownerMob) && self is { chargeMaxF: > 0, chargeF: < 0 } &&
                net is { IsAlive: true, HasRemote: true } && IsPlainCharge(ownerMob, self.id?.ToString()))
                return false;

            if (!IsHost(net))
                return true;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return true;

            if (ownerMob is dc.en.mob.Medusa medusa && RemoteAim(medusa) is { } victim &&
                (WorldSync.SameRuntimeObject(self, medusa.frenzyAtk) ||
                 WorldSync.SameRuntimeObject(self, medusa.frenzyFollowUpAtk)))
            {
                medusa.lookAt(victim);
                medusa.frenzyDirToHero = GetWorldX(victim) < GetWorldX(medusa) ? -1 : 1;
            }

            Entity? explicitTarget = null;
            try { explicitTarget = ownerMob.aTarget; } catch { }
            TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + ContactName(ownerMob, self, skillId), false, data, explicitTarget);
            return true;
        }

        private void Hook_OldSkill_execute(Hook_OldSkill.orig_execute orig, OldSkill self, double? ratio)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ownerMob != null && !CanUseAttack(self, ownerMob)) return;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            if (IsLocalSatyrTurn(ownerMob, self)) return;
            if (IsReplicaPlainCharge(ownerMob, self) && !WorldSync.SameRuntimeObject(_bossRelease, self))
                return;

            // The smoke callback reads nemesisTarget.cx even when the
            // target has vanished during the wind-up.
            if (net is { IsAlive: true, HasRemote: true } && ownerMob is dc.en.mob.boss.TimeKeeper clock &&
                self?.id?.ToString() == "smokeBomb" && !HasShurikenTarget(clock)) return;

            if (WorldSession is { IsHost: false } && ownerMob is dc.en.mob.Boss && self is not OldMobSkill &&
                IsContactSkill(ownerMob, self?.id?.ToString()) && !WorldSync.SameRuntimeObject(self, _bossRelease))
                return;

            if (net is { IsAlive: true, HasRemote: true } && ownerMob is dc.en.mob.boss.TimeKeeper keeper &&
                self?.id?.ToString() == "shuriken")
            {
                if (!net.IsHost && !WorldSync.SameRuntimeObject(_bossRelease, self)) return;
                if (!HasShurikenTarget(keeper)) return;
                int remaining = keeper.curShurikenAttk;
                var previous = _shurikenChain;
                _shurikenChain = self;
                try { orig(self, ratio); }
                finally { _shurikenChain = previous; }
                if (net.IsHost && remaining is >= 1 and <= 7)
                    TrySendHostMobAttack(keeper, OldSkillExecutePacketPrefix + "shuriken", false, remaining);
                return;
            }

            if (net is { IsHost: false, IsAlive: true, HasRemote: true } &&
                self != null && IsSummonRelease(ownerMob, self))
            {
                // Keep the native wind-up, animation, cooldown and area processing.
                // Only the host's release callback creates the actual children.
                var release = self.dynOnExecute;
                try
                {
                    self.dynOnExecute = _ => PlaySummonEffects(self);
                    orig(self, ratio);
                }
                finally { self.dynOnExecute = release; }
            }
            else if (ownerMob is dc.en.mob.OrbLauncher caster && self?.id?.ToString() == "smokeBomb")
            {
                using var view = new CombatView(caster);
                orig(self, ratio);
            }
            else orig(self, ratio);

            if (self is OldMobSkill)
                return;

            var skillId = self?.id?.ToString() ?? string.Empty;

            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            if (ownerMob is dc.en.mob.boss.Collector collector && skillId == "switchRoom" &&
                net is { HasRemote: true })
                WorldSync.Instance?.OnCollectorRoomChanged(collector);

            if (IsClient(net))
            {
                RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                return;
            }

            if (!IsHost(net))
                return;

            // The bomb itself sends the frozen landing cell after the throw.
            if (ownerMob is dc.en.mob.boss.Collector bomber && WorldSync.SameRuntimeObject(bomber.throwBombSkill, self))
                return;
            TrySendHostMobAttack(ownerMob, OldSkillExecutePacketPrefix + ContactName(ownerMob, self, skillId), false, null);
        }

        private bool Hook_OldMobSkill_prepareOnOwnerTarget(Hook_OldMobSkill.orig_prepareOnOwnerTarget orig, OldMobSkill self, bool? data, int? e)
        {
            if (!CanUseAttack(self, self.owner)) return false;
            var net = LobbySession.NetRef;
            if (ReportQueenCounter(self, net)) return false;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return false;

            var prepared = false;
            try
            {
                if (IsHost(net) && ownerMob != null)
                    PrepareBossAim(ownerMob);
                prepared = orig(self, data, e);
            }
            catch
            {
                return false;
            }

            if (!prepared)
                return false;

            if (!IsHost(net))
                return true;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return true;

            if (ownerMob is dc.en.mob.Medusa medusa && RemoteAim(medusa) is { } victim &&
                (WorldSync.SameRuntimeObject(self, medusa.frenzyAtk) ||
                 WorldSync.SameRuntimeObject(self, medusa.frenzyFollowUpAtk)))
            {
                medusa.lookAt(victim);
                medusa.frenzyDirToHero = GetWorldX(victim) < GetWorldX(medusa) ? -1 : 1;
            }

            Entity? explicitTarget = null;
            try { explicitTarget = ownerMob.aTarget; } catch { }
            // Some AI calls prepare directly. Its inner hook already sent the cue.
            if (ownerMob is dc.en.mob.boss.GardenerBoss gardener && self != null && IsGardenerCast(skillId))
                e = CaptureGardenerCast(gardener, self);
            if (!SendsDirectCue(ownerMob, skillId))
                TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, e, explicitTarget);
            return true;
        }

        private void Hook_Mob_queueAttack(Hook_Mob.orig_queueAttack orig, Mob self, OldMobSkill a, bool requiresTargetInArea, int? data)
        {
            if (!CanUseAttack(a, a?.owner, self)) return;
            var net = LobbySession.NetRef;
            if (_frenzyReplay != null && self is dc.en.mob.Medusa snake &&
                WorldSync.SameRuntimeObject(_frenzyReplay, snake) &&
                WorldSync.SameRuntimeObject(a, snake.frenzyFollowUpAtk))
            {
                _frenzyLanded = true;
                return;
            }
            if (IsClient(net) && IsSyncMob(self) && !IsClientNetworkQueuedAttackAllowed(self))
                return;

            // A frenzied Medusa can chain indefinitely without an idle AI frame.
            if (IsHost(net) && self is dc.en.mob.Medusa medusa &&
                WorldSync.SameRuntimeObject(a, medusa.frenzyFollowUpAtk))
                TryAssignHostAttackTarget(medusa, nextStrike: true);
            orig(self, a, requiresTargetInArea, data);

            if (self == null || a == null)
                return;

            if (!IsHost(net))
                return;

            var skillId = a.id?.ToString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(skillId))
                return;

            EnsureMobTracked(self);
            TrySendHostMobAttack(self, skillId, requiresTargetInArea, data);
        }

        private static bool IsClientNetworkQueuedAttackAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkQueuedAttackDepth > 0 &&
                   clientNetworkQueuedAttackMob != null &&
                   WorldSync.SameRuntimeObject(clientNetworkQueuedAttackMob, mob);
        }

        private static void WithClientNetworkQueuedAttackContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkQueuedAttackMob;
            clientNetworkQueuedAttackMob = mob;
            clientNetworkQueuedAttackDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkQueuedAttackDepth--;
                clientNetworkQueuedAttackMob = previousMob;
            }
        }

        private static bool IsClientNetworkAttackReplayAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkAttackReplayDepth > 0 &&
                   clientNetworkAttackReplayMob != null &&
                   WorldSync.SameRuntimeObject(clientNetworkAttackReplayMob, mob);
        }

        private static void WithClientNetworkAttackReplayContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkAttackReplayMob;
            clientNetworkAttackReplayMob = mob;
            clientNetworkAttackReplayDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkAttackReplayDepth--;
                clientNetworkAttackReplayMob = previousMob;
            }
        }

        private static bool ShouldBlockAutonomousClientBossSkill(NetNode? net, Mob? ownerMob)
        {
            if (!IsClient(net) || ownerMob == null || !IsSyncMob(ownerMob) ||
                !BossSyncHelpers.IsBossMob(ownerMob))
            {
                return false;
            }

            // Network replay opens the attack directly.  A host-cued presentation lease then lets
            // delayed vanilla callbacks, projectiles, phase scripts and landing cleanup finish on
            // the client.  Outside either context the replica stays locked and cannot choose a new
            // boss attack independently.
            return !IsClientNetworkAttackReplayAllowed(ownerMob) &&
                   !IsClientBossSkillCallbackLeaseActive(ownerMob);
        }

        private void Hook_MobSkill_execute(Hook_MobSkill.orig_execute orig, MobSkill self, double? ratio)
        {
            if (!CanUseAttack(self, self.owner)) return;
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            orig(self, ratio);

            if (!IsHost(net))
                return;

            var skillId = self?.id?.ToString() ?? string.Empty;
            
            if (ownerMob != null && !string.IsNullOrWhiteSpace(skillId))
                TrySendHostMobAttack(ownerMob, NewSkillExecutePacketPrefix + skillId, false, null);
        }

    }
}

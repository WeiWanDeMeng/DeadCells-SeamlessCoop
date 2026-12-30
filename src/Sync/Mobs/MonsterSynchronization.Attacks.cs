using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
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
        private const string GolemPull = "@golemPull";

        private static void SetGolemTarget(dc.en.mob.Hook_Golem.orig_setAttackTarget orig,
            dc.en.mob.Golem golem, Entity target)
        {
            var prior = golem.nemesisTarget;
            orig(golem, target);
            if (target == null || golem.destroyed || WorldSession is not { IsHost: true } ||
                !IsSyncMob(golem)) return;
            // The subclass overwrites nemesisTarget with game.hero after
            // Mob.setAttackTarget. Its pull reads that slot throughout the cast.
            // An attack on a decoy must not introduce a new player to chase.
            golem.nemesisTarget = IsPreservablePlayerCombatTargetForMob(golem, target) ? target :
                prior != null && IsPreservablePlayerCombatTargetForMob(golem, prior) ? prior : null;
        }

        private static void InstallGolemPull(dc.en.mob.Hook_Golem.orig_initSkills orig, dc.en.mob.Golem golem)
        {
            orig(golem);
            var pull = golem.getOldSkill("teleport".AsHaxeString());
            if (pull?.dynOnChargeComplete is not { } complete) return;
            Entity? pursued = null;
            if (pull.dynOnChargeStart is { } start)
                pull.dynOnChargeStart = () =>
                {
                    pursued = golem.nemesisTarget;
                    start.Invoke();
                };
            bool StillPursuing() => pursued != null && !golem.destroyed && golem.life > 0 &&
                WorldSync.SameRuntimeObject(pursued, golem.nemesisTarget) &&
                IsPreservablePlayerCombatTargetForMob(golem, pursued);
            // The vanilla charging callback dereferences nemesisTarget.
            // A disconnect, room change or down can invalidate it mid-cast.
            if (pull.dynOnCharging is { } charging)
                pull.dynOnCharging = progress =>
                {
                    if (WorldSession is { IsHost: true } && !StillPursuing())
                    {
                        pull.interrupt();
                        return;
                    }
                    charging.Invoke(progress);
                };
            // The native charge callback moves the target and clears tcx
            // before OldMobSkill.execute. Interrupted casts never reach here.
            pull.dynOnChargeComplete = () =>
            {
                if (WorldSession is not { } net || !IsSyncMob(golem))
                {
                    complete.Invoke();
                    return;
                }
                if (!net.IsHost || !StillPursuing() || golem.tcx is not { } x ||
                    golem.nemesisTarget is not { } victim) return;
                int y = golem.cy;
                complete.Invoke();
                if (victim is KingSkin && !golem.destroyed && golem.tcx == null &&
                    x is >= 0 and <= 32767 && y is >= 0 and <= 65535)
                    TrySendHostMobAttack(golem, GolemPull, false, (x << 16) | y, victim);
            };
        }

        private static void ReceiveGolemPull(dc.en.mob.Golem golem, int seat, int? data)
        {
            if (WorldSession is not { IsHost: false } net || net.id != seat ||
                data is not > 0 || !IsInHeroRoom(golem) || golem._level?.map is not { } map ||
                !TryResolveClientDirectPlayerCombatTarget(golem, seat, out var target) ||
                target is not Hero hero) return;
            int x = data.Value >> 16, y = data.Value & 65535;
            if ((uint)x >= map.wid || (uint)y >= map.hei) return;
            hero.setPosCase(x, y, null, null);
        }

        private static void TrySendHostMobAttack(Mob mob, string skillId, bool requiresTargetInArea, int? data, Entity? explicitTarget = null)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            var net = LobbySession.NetRef;
            if (!IsHost(net))
                return;

            // The confirmed level already starts the Time Keeper's entire
            // radius attack. A second prepare/execute would restart the cast.
            if (mob is dc.en.mob.boss.TimeKeeper &&
                (OldSkillAction(skillId) == "levelUpRadius" || skillId == OldSkillExecutePacketPrefix + "levelUpRadius")) return;
            if (mob is dc.en.mob.boss.Queen && IsQueenThrow(skillId)) return;

            // A fleeing imp's teleport is movement. It has no victim and its
            // randomized landing point must come from the host snapshots.
            if (!IsSyncMob(mob) || mob is dc.en.mob.Imp)
                return;

            if (!TryGetMobSyncId(mob, out var mobSyncId))
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var targetEntity = skillId == GolemPull ? explicitTarget :
                mob is dc.en.mob.Golem && skillId == OldSkillPreparePacketPrefix + "teleport" ? mob.nemesisTarget :
                ResolveMobAttackTargetEntity(mob, explicitTarget);

            var targetUserId = ResolveHostTargetUserId(targetEntity, net!.id);

            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var reqTarget = requiresTargetInArea ? 1 : 0;
            var dataVal = data ?? 0;
            if (mob is dc.en.mob.Spiker spiker && skillId is SpikeStart or SpikeRelease)
                dataVal = new SpikeStrip(spiker.left, spiker.right, spiker.tcy).Encode();
            if (mob is dc.en.mob.U28_VacuumCleaner gorger && skillId is GorgerStart or GorgerRelease)
                dataVal = GorgerAim(gorger);
            if (mob is dc.en.mob.boss.death.Death { scythe.target: { } wall } &&
                skillId == OldSkillChargeCompletePacketPrefix + "scytheThrow")
                dataVal = SkillCell((int)System.Math.Round(wall.x), (int)System.Math.Round(wall.y));
            if (mob is dc.en.mob.AmazonSurvival { atkType: { } throwType } &&
                skillId is OldSkillPreparePacketPrefix + "wreckingBallThrow" or OldSkillChargeCompletePacketPrefix + "wreckingBallThrow")
                dataVal = 1 + (int)throwType.Index;
            if (mob is dc.en.mob.boss.Beholder eye &&
                skillId is OldSkillPreparePacketPrefix + "dash" or OldSkillExecutePacketPrefix + "dash" &&
                EyeDashes.TryGetValue(eye, out var dash))
                dataVal = dash.Cell;
            if (mob is dc.en.mob.TimeKeeperBot bot &&
                skillId is OldSkillPreparePacketPrefix + "smokeBomb" or OldSkillExecutePacketPrefix + "smokeBomb")
            {
                if (bot.smokebombDest is not { } point) return;
                dataVal = SkillCell(point.cx, point.cy);
            }
            if (mob is dc.en.mob.AnchorGuy sailor && skillId == AnchorRelease && !EncodeAnchor(sailor, ref dataVal)) return;
            if (!EncodeMovement(mob, skillId, ref dataVal)) return;
            if (mob is dc.en.mob.JavelinSnake snake && !EncodeJavelin(snake, skillId, ref dataVal)) return;
            if (mob is dc.en.mob.Pitcher pitcher &&
                skillId is OldSkillPreparePacketPrefix + "throwHardy" or MushroomRelease)
            {
                dataVal = EncodeMushroomThrow(pitcher, ref skillId);
                if (dataVal <= 0) return;
            }
            var encodedSkill = Uri.EscapeDataString(skillId);
            if (skillId is OldSkillPreparePacketPrefix + "rotor" or OldSkillChargeCompletePacketPrefix + "rotor" &&
                RotorAngle(mob.getOldSkill("rotor".AsHaxeString()))?.getDyn(0) is double angle &&
                angle is >= 0 and <= 6.283186)
                dataVal = 1 + (int)System.Math.Round(angle * 1000000);
            if (mob is dc.en.mob.boss.Dooku or dc.en.mob.boss.DookuBeast &&
                !EncodeDraculaState(mob, skillId, ref dataVal, ref dir)) return;
            if (mob is dc.en.mob.boss.TimeKeeper keeper && skillId == OldSkillPreparePacketPrefix + "shuriken")
                dataVal = keeper.curShurikenAttk;
            if (mob is dc.en.mob.boss.TimeKeeper smoke && skillId == KeeperSmoke &&
                smoke.cd?.fastCheck?.get(KeeperCircleTimer) is dc.tool._Cooldown.CdInst { frames: > 0 and <= 600 } ring)
                dataVal = (smoke.bossLevel << 20) | (int)System.Math.Round(ring.frames * 1000);
            if (mob is dc.en.mob.boss.giant.HandBase hand && IsGiantVolley(skillId))
            {
                dataVal = VolleyPatternId(hand.shootGrid);
                if (dataVal == 0) return;
            }
            if (mob is dc.en.mob.boss.giant.HandBase charging && skillId == OldSkillChargeCompletePacketPrefix + "chargeSuper")
                dataVal = GiantChargeHand(charging)?.superCharges ?? 0;
            if (mob is dc.en.mob.boss.Collector collector && skillId == OldSkillPreparePacketPrefix + "switchRoom")
                dataVal = new PortableCore.CollectorRoom(collector.phase, collector.drinkPhase).Encode();
            // A guest can stop only the specific javelin it collided with.
            var attackSeq = mob is dc.en.mob.JavelinSnake launcher && skillId == JavelinRelease
                ? JavelinFlights.GetOrCreateValue(launcher).Sequence
                : skillId is FocusEvent or SpikePulse ? 0 : NextCueSequence(mob, skillId);
            if (mob is dc.en.mob.boss.KingsHand king && data is int start &&
                skillId is OldSkillChargeCompletePacketPrefix + "castMegaBomb" or OldSkillChargeCompletePacketPrefix + "grenade")
                dataVal = SyncThroneCast(king, OldSkillAction(skillId), start, attackSeq, null);
            if (mob is dc.en.mob.boss.Collector && skillId == StompStart ||
                mob is dc.en.mob.Spiker && skillId == SpikeStart ||
                mob is dc.en.mob.U28_VacuumCleaner && skillId == GorgerStart)
            {
                lock (Sync) BeginSpikeWarning(ClientReplicaLocked(mob), attackSeq);
            }
            if (mob is dc.en.mob.boss.Queen queen) RecordQueenCue(queen, skillId, attackSeq);
            if (mob is dc.en.mob.Medusa medusa && skillId == OldSkillChargeCompletePacketPrefix + "gorgonLook")
                Gazes.GetOrCreateValue(medusa).Sequence = attackSeq;
            if (mob is dc.en.mob.Medusa snakeBoss &&
                skillId is OldSkillChargeCompletePacketPrefix + "frenzy" or OldSkillChargeCompletePacketPrefix + "frenzyFollowUp")
                TrackFrenzy(snakeBoss, attackSeq);
            if (mob is dc.en.mob.boss.Dooku dracula)
            {
                StampDraculaGrip(dracula, skillId, attackSeq, ref targetUserId);
                if (net.HasRemote && skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal) &&
                    DraculaDelay(OldSkillAction(skillId)) is { } delay)
                    TrackDraculaRows(dracula, delay, attackSeq);
            }
            if (net.HasRemote && mob is dc.en.mob.boss.DookuBeast swarm &&
                skillId == OldSkillChargeCompletePacketPrefix + "batVolley")
                TrackSwarm(swarm, attackSeq);
            if (net.HasRemote && mob is dc.en.mob.boss.Beholder firing &&
                skillId is OldSkillExecutePacketPrefix + Spikes or OldSkillExecutePacketPrefix + MegaSpikes)
                BeginEyeBurst(firing, attackSeq, skillId == OldSkillExecutePacketPrefix + MegaSpikes);
            if (mob is dc.en.mob.boss.TimeKeeper clock && skillId is KeeperHookStart or KeeperStrike)
            {
                int aimed = ResolveHostTargetUserId(clock.nemesisTarget, net.id);
                if (aimed > 0) targetUserId = aimed;
                if (skillId == KeeperHookStart) BeginKeeperHook(clock, attackSeq);
            }
            if (mob is dc.en.mob.AmazonSurvival sister && skillId == OldSkillChargeCompletePacketPrefix + "cc")
                attackSeq = RecordFlailSwing(sister, attackSeq);
            var attackEvent = $"attack|{encodedSkill}|0|0|{reqTarget}|{dataVal}|{targetUserId}|{dir}|{attackSeq}";
            var mobType = BuildMobStateTypeSignature(mob);
            var update = new NetNode.MobEventUpdate(mobSyncId, x, y, dir, SingleEvent(attackEvent), mobType, identityToken);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(update));
            net.SendMobEvents(SingleUpdate(update));
            Tools.GameTrace.Event("mob", "host sent attack syncId={SyncId} skill={Skill} targetUser={TargetUser} seq={Seq}",
                mobSyncId, skillId, targetUserId, attackSeq);
            
            // For bosses, force a state sync immediately after attack to sync spawned entities
            if (skillId != SpikePulse && BossSyncHelpers.IsBossMob(mob) &&
                !skillId.StartsWith(PortableCore.BeastShot.Prefix, StringComparison.Ordinal) &&
                !skillId.StartsWith(PortableCore.DraculaRow.Prefix, StringComparison.Ordinal))
            {
                lock (Sync)
                {
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                }
            }
        }

        private void Hook_Mob_setAttackTarget(Hook_Mob.orig_setAttackTarget orig, Mob self, Entity e)
        {
            if (ForeignMimicTarget(self, e)) return;
            // Never substitute another target from inside vanilla's target setter. Elite skills and
            // normal AI deliberately clear/swap targets while changing state; replacing null or an
            // invalid target here can leave the behavior tree waiting forever on the old phase.
            orig(self, e);
        }

        private void Hook_Mob_setNemesisTarget(Hook_Mob.orig_setNemesisTarget orig, Mob self, Entity e)
        {
            if (ForeignMimicTarget(self, e)) return;
            // Keep vanilla target-container transitions intact. Co-op may repair only the immediate
            // attack target later, after the mob's own update has completed.
            orig(self, e);
        }

        private static bool TryResolveFallbackPlayerCombatTarget(Mob? mob, Entity? currentTarget, out Entity fallbackTarget)
        {
            fallbackTarget = null!;
            if (mob == null)
                return false;
            if (!IsMobHostileToPlayers(mob))
                return false;
            if (currentTarget == null)
            {
                if (TryGetCurrentHostAttackTarget(mob, out _))
                    return false;

                if (TryGetCurrentHostNemesisTarget(mob, out var livingNemesisTarget))
                {
                    fallbackTarget = livingNemesisTarget;
                    return true;
                }

                return false;
            }
            else if (!IsInvalidPlayerTargetEntity(currentTarget))
                return false;

            if (TryGetAlternateCurrentHostCombatTarget(mob, currentTarget, out var existingTarget))
            {
                fallbackTarget = existingTarget;
                return true;
            }

            if (TryResolveDetectedHostCombatTarget(mob, out var detectedTarget))
            {
                fallbackTarget = detectedTarget;
                return true;
            }

            return false;
        }

        private static bool TrySplitStateTypeSignature(string? rawValue, out string typeId, out string runtimeClass)
        {
            typeId = string.Empty;
            runtimeClass = string.Empty;

            if (string.IsNullOrWhiteSpace(rawValue))
                return false;

            var value = rawValue.Trim();
            var pipeIndex = value.IndexOf('|');
            if (pipeIndex < 0)
                return false;

            if (pipeIndex > 0)
                typeId = NormalizeMobTypeKey(value[..pipeIndex]);

            if (pipeIndex + 1 < value.Length)
                runtimeClass = NormalizeMobTypeKey(value[(pipeIndex + 1)..]);

            return !string.IsNullOrWhiteSpace(typeId) || !string.IsNullOrWhiteSpace(runtimeClass);
        }

        private static string GetMobTypeIdSafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                // A swipe crosses the opposite hand's starting position.
                // Side, not proximity, identifies a hand on a late bind.
                if (mob is dc.en.mob.boss.giant.HandBase hand)
                    return hand.right ? "GiantHandRight" : "GiantHandLeft";
                return NormalizeMobTypeKey(mob.type?.ToString());
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetMobRuntimeClassKeySafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var runtimeType = mob.GetType();
                if (runtimeType == null)
                    return string.Empty;

                return NormalizeMobTypeKey(runtimeType.FullName ?? runtimeType.Name);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string NormalizeMobTypeKey(string? rawType)
        {
            if (string.IsNullOrWhiteSpace(rawType))
                return string.Empty;

            var value = rawType.Trim();

            var slash = value.LastIndexOf('/');
            var dot = value.LastIndexOf('.');
            var colon = value.LastIndexOf(':');
            var separator = System.Math.Max(System.Math.Max(slash, dot), colon);
            if (separator >= 0 && separator + 1 < value.Length)
                value = value[(separator + 1)..];

            return value.Trim();
        }

        private static bool IsClientNetworkAttackActive(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientActiveNetworkAttackMobs.Contains(mob) ||
                       mob is dc.en.mob.Boss && GetClientBossReplica(mob) is { } actor &&
                       clientActiveNetworkAttackMobs.Contains(actor);
            }
        }

        private static void MarkClientNetworkAttackActive(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                clientActiveNetworkAttackMobs.Add(mob);
                clientNetworkAttackStartFrame[mob] = GetCurrentFrame(mob);
                // A native skill changes the sprite outside ApplyAnimPayload.
                // If the host returns to the very same idle/walk after the
                // cast, we still owe the replica that transition. Keep the
                // wind-up cache so a delayed cue cannot restart the attack.
                if (clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var prior) &&
                    TryGetParsedAnimPayloadCached(prior, out var pose) && EnemyWindup.IsLocomotion(pose.Group))
                    clientLastAppliedAnimPayloadByMob.Remove(mob);
            }

            TryUnlockClientMobAiAuthority(mob);
        }

        private static void MarkClientBossSkillCallbackLease(Mob mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return;

            lock (Sync)
            {
                clientBossSkillCallbackLeaseMobs.Add(mob);
            }

            MarkClientNetworkAttackActive(mob);
        }

        private static bool IsClientBossSkillCallbackLeaseActive(Mob? mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                return clientBossSkillCallbackLeaseMobs.Contains(mob) ||
                       mob is dc.en.mob.Boss && GetClientBossReplica(mob) is { } actor &&
                       clientBossSkillCallbackLeaseMobs.Contains(actor);
            }
        }

        private static double GetCurrentFrame(Mob? mob)
        {
            try
            {
                var level = mob?._level ?? currentLevel;
                if (level != null)
                    // The parent Level clock stops inside a ZDoor. Pacing,
                    // interpolation and death retries share one running clock.
                    return level.game?.ftime ?? level.ftime;
            }
            catch
            {
            }

            return 0.0;
        }

        private static void RefreshClientNetworkAttackState(Mob mob)
        {
            if (mob == null || !IsClientNetworkAttackActive(mob))
                return;

            var queuedOrCharging = HasLocalQueuedOrChargingSkill(mob);
            var preserveMotion = ShouldPreserveClientAttackMotion(mob);
            var isBoss = BossSyncHelpers.IsBossMob(mob);
            var elapsed = 0.0;
            lock (Sync)
            {
                if (clientNetworkAttackStartFrame.TryGetValue(mob, out var startFrame))
                    elapsed = GetCurrentFrame(mob) - startFrame;
            }

            if (queuedOrCharging && (!isBoss || elapsed < ClientBossVisualAttackMaxActiveFrames))
                return;
            if (preserveMotion && (!isBoss || elapsed < ClientBossVisualAttackMaxActiveFrames))
                return;

            lock (Sync)
            {
                if (clientNetworkAttackStartFrame.TryGetValue(mob, out var startFrame))
                {
                    var lockedElapsed = GetCurrentFrame(mob) - startFrame;
                    if (lockedElapsed < ClientNetworkAttackMinActiveFrames)
                        return;
                }

                clientActiveNetworkAttackMobs.Remove(mob);
                clientBossSkillCallbackLeaseMobs.Remove(mob);
                clientNetworkAttackStartFrame.Remove(mob);
            }

            if (isBoss)
            {
                // Expiring the lease re-locks the brain but does NOT stop an already-running
                // looping action — Conjunctivius kept firing poison orbs long after the host had
                // moved on. Best-effort interrupt of the stale skill/action.
                // ONLY while the boss is alive: the final attack's lease expires seconds after
                // the killing blow, and interrupting then breaks the native death sequence the
                // victory cinematic is waiting on (Concierge froze in letterbox + paused timer).
                bool aliveForInterrupt;
                try { aliveForInterrupt = !mob.destroyed && mob.life > 0; }
                catch { aliveForInterrupt = false; }
                if (aliveForInterrupt)
                    Bosses.BossReflection.TryInterruptMobSkills(mob);
            }
        }

        private static void UpdateClientMobAiAuthority(Mob mob)
        {
            // Let the cine script drive the boss during a locally active boss-intro cinematic;
            // locking resumes automatically on the first update after the cine ends.
            if (WorldSync.IsLocalBossIntroCineActive() && BossSyncHelpers.IsBossMob(mob))
                return;

            if (mob == null)
                return;

            RefreshClientNetworkAttackState(mob);
            var queuedOrCharging = HasLocalQueuedOrChargingSkill(mob);
            var networkAttackActive = IsClientNetworkAttackActive(mob);

            if (queuedOrCharging)
            {
                // A host-selected native skill may need the brain unlocked while it is being
                // queued/charged. Once the action is running, lock the decision-making brain again:
                // the native action/physics can finish, but the replica cannot independently pick a
                // second target/skill and diverge from the host during an online-latency window.
                TryUnlockClientMobAiAuthority(mob);
                TryRepairClientMobAttackTarget(mob);
                return;
            }

            TryLockClientMobAiAuthority(mob);
            if (networkAttackActive)
                TryRepairClientMobAttackTarget(mob);
        }

        /// <summary>
        /// Host HP thresholds can start transformations or scripted dialogue without a separate
        /// attack packet. Give the client boss a short bounded presentation lease so those native
        /// callbacks can run; host transform, HP, targeting and death remain authoritative.
        /// </summary>
        private static void MarkClientBossPresentationLease(Mob mob)
        {
            if (mob == null || !BossSyncHelpers.IsBossMob(mob))
                return;

            MarkClientNetworkAttackActive(mob);
        }

        private static void TryRepairClientMobAttackTarget(Mob mob)
        {
            if (mob == null)
                return;
            if (!IsMobHostileToPlayers(mob))
                return;

            TryClearClientMobInvalidPlayerTargets(mob);
            if (TryGetCurrentClientAttackTarget(mob, out _))
                return;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected == null)
                return;

            try
            {
                if (!ReferenceEquals(mob.aTarget, detected))
                    mob.setAttackTarget(detected);
            }
            catch { }
        }

        private static bool TryClearClientMobInvalidPlayerTargets(Mob mob)
        {
            if (mob == null)
                return false;

            var cleared = false;

            try
            {
                var at = mob.aTarget;
                if (at != null && IsKnownPlayerEntity(at) && !IsPreservablePlayerCombatTargetForMob(mob, at))
                {
                    mob.setAttackTarget(null);
                    cleared = true;
                }
            }
            catch { }

            try
            {
                var nt = mob.nemesisTarget;
                if (nt != null && IsKnownPlayerEntity(nt) && !IsPreservablePlayerCombatTargetForMob(mob, nt))
                {
                    mob.nemesisTarget = null;
                    cleared = true;
                }
            }
            catch { }

            return cleared;
        }

        private static void TryLockClientMobAiAuthority(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                if (!clientAiLockedMobs.Add(mob))
                    return;
            }

            try
            {
                mob.lockAiS(ClientAiAuthorityLockDurationSeconds);
            }
            catch
            {
            }
        }

        private static void TryUnlockClientMobAiAuthority(Mob mob)
        {
            if (mob == null)
                return;

            lock (Sync)
            {
                if (!clientAiLockedMobs.Remove(mob))
                    return;
            }

            try
            {
                mob.unlockAi();
            }
            catch
            {
            }
        }

        private static bool HasValidLivingPlayerCombatTarget(Mob mob)
        {
            if (mob == null)
                return false;

            if (TryGetCurrentHostAttackTarget(mob, out _))
                return true;
            if (TryGetCurrentHostNemesisTarget(mob, out _))
                return true;

            return false;
        }

        private static bool TryGetCurrentHostAttackTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var attackTarget = mob.aTarget;
                if (attackTarget != null && IsPreservablePlayerCombatTargetForMob(mob, attackTarget))
                {
                    target = attackTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryGetCurrentHostNemesisTarget(Mob mob, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            try
            {
                var nemesisTarget = mob.nemesisTarget;
                if (nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, nemesisTarget))
                {
                    target = nemesisTarget;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryGetAlternateCurrentHostCombatTarget(Mob mob, Entity? excludedTarget, out Entity target)
        {
            target = null!;
            if (mob == null)
                return false;

            if (TryGetCurrentHostAttackTarget(mob, out var attackTarget) &&
                !ReferenceEquals(attackTarget, excludedTarget))
            {
                target = attackTarget;
                return true;
            }

            if (TryGetCurrentHostNemesisTarget(mob, out var nemesisTarget) &&
                !ReferenceEquals(nemesisTarget, excludedTarget))
            {
                target = nemesisTarget;
                return true;
            }

            return false;
        }

        private static bool TryRepairHostAttackTargetFromCurrentState(Mob mob)
        {
            if (mob == null)
                return false;

            if (!TryGetCurrentHostNemesisTarget(mob, out var livingNemesisTarget))
                return false;

            try
            {
                if (!ReferenceEquals(mob.aTarget, livingNemesisTarget))
                    mob.setAttackTarget(livingNemesisTarget);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSuppressHostRetarget(Mob mob)
        {
            if (mob == null)
                return false;

            if (HasLocalQueuedOrChargingSkill(mob))
                return true;

            try
            {
                return mob.aiLocked();
            }
            catch
            {
                return false;
            }
        }

        private static bool TryClearHostMobInvalidPlayerTargets(Mob mob)
        {
            if (mob == null)
                return false;

            var cleared = false;

            try
            {
                var at = mob.aTarget;
                if (at != null && IsKnownPlayerEntity(at) && !IsPreservablePlayerCombatTargetForMob(mob, at))
                {
                    mob.setAttackTarget(null);
                    cleared = true;
                }
            }
            catch
            {
            }

            try
            {
                var nt = mob.nemesisTarget;
                if (nt != null && IsKnownPlayerEntity(nt) && !IsPreservablePlayerCombatTargetForMob(mob, nt))
                {
                    mob.nemesisTarget = null;
                    cleared = true;
                }
            }
            catch
            {
            }

            return cleared;
        }

        private static void TryCollectDetectedTarget(Mob mob, Entity? candidate)
        {
            if (candidate == null)
                return;
            if (ReferenceEquals(candidate, mob))
                return;
            if (!IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: true))
                return;

            try
            {
                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                    return;
                if (!DoesLevelMatchCurrentIdentityLocked(candidate._level))
                    return;
            }
            catch
            {
                return;
            }

            if (!hostDetectedTargets.Contains(candidate))
                hostDetectedTargets.Add(candidate);
        }

        private static void RefreshHostContactAttackState(Mob mob)
        {
            if (mob == null)
                return;

            var currentTargetUserId = ResolveHostTargetUserId(ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
            lock (Sync)
            {
                if (currentTargetUserId <= 0)
                {
                    hostLastSentContactTargetUserIdByMob.Remove(mob);
                    return;
                }

                if (!hostLastSentContactTargetUserIdByMob.TryGetValue(mob, out var sentTargetUserId))
                    return;

                if (sentTargetUserId != currentTargetUserId)
                    hostLastSentContactTargetUserIdByMob.Remove(mob);
            }
        }

        private static Entity? ResolveCurrentHostPlayerCombatTarget(Mob mob)
        {
            if (mob == null)
                return null;

            if (TryGetCurrentHostAttackTarget(mob, out var attackTarget))
                return attackTarget;
            if (TryGetCurrentHostNemesisTarget(mob, out var nemesisTarget))
                return nemesisTarget;

            return null;
        }

        private static bool IsMobHostileToPlayers(Mob? mob)
        {
            if (mob == null)
                return false;

            try
            {
                var level = mob._level;
                var mobTeam = mob._team;
                if (level == null || mobTeam == null)
                    return false;

                return WorldSync.SameRuntimeObject(mobTeam, level.teamMob);
            }
            catch
            {
                return false;
            }
        }

        private static int ResolveHostTargetUserId(Entity? target, int localUserId)
        {
            if (target == null || localUserId <= 0)
                return 0;
            if (WorldSync.IsEntityDownedForCombat(target))
                return 0;

            var localHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && WorldSync.SameRuntimeObject(target, localHero))
                return localUserId;

            var gameHero = ModCore.Modules.Game.Instance?.HeroInstance;
            if (gameHero != null && WorldSync.SameRuntimeObject(target, gameHero))
                return localUserId;

            for (int i = 0; i < WorldSync.clients.Length; i++)
            {
                var clientId = WorldSync.clientIds[i];
                var client = WorldSync.clients[i];
                if (clientId <= 0 || client == null)
                    continue;

                if (WorldSync.SameRuntimeObject(target, client))
                    return clientId;
            }

            return RoomTargetSeat(target);
        }

        private static Entity? ResolveHostPlayerCombatEntity(int userId)
        {
            var net = LobbySession.NetRef;
            if (!IsHost(net) || userId <= 0)
                return null;

            var localId = net!.id;
            var localHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (userId == localId)
                return localHero != null && IsPreservablePlayerCombatTargetEntity(localHero) ? localHero : null;

            if (!WorldSync.TryGetClientIndex(localId, userId, out var index))
                return null;

            var client = WorldSync.clients[index] ?? (CoopParty.IsGuest(userId) ? OffLayer[userId]?.Actor : null);
            return client != null && IsPreservablePlayerCombatTargetEntity(client) ? client : null;
        }

        private static bool TryResolveDetectedHostCombatTarget(Mob mob, out Entity selected)
        {
            selected = null!;
            if (mob == null)
                return false;

            lock (Sync)
            {
                hostDetectedTargets.Clear();
                try
                {
                    TryCollectDetectedTarget(mob, WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance);

                    for (int i = 0; i < WorldSync.clients.Length; i++)
                    {
                        if (WorldSync.clientIds[i] <= 0)
                            continue;

                        TryCollectDetectedTarget(mob, WorldSync.clients[i]);
                    }

                    if (hostDetectedTargets.Count == 0)
                        return false;

                    try
                    {
                        var currentNemesis = mob.nemesisTarget;
                        if (currentNemesis != null && hostDetectedTargets.Contains(currentNemesis))
                        {
                            selected = currentNemesis;
                            return true;
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        var currentTarget = mob.aTarget;
                        if (currentTarget != null && hostDetectedTargets.Contains(currentTarget))
                        {
                            selected = currentTarget;
                            return true;
                        }
                    }
                    catch
                    {
                    }

                    var mx = GetWorldX(mob);
                    var my = GetWorldY(mob);
                    var bestDistSq = double.MaxValue;

                    for (int i = 0; i < hostDetectedTargets.Count; i++)
                    {
                        var candidate = hostDetectedTargets[i];
                        if (candidate == null)
                            continue;

                        var dx = GetWorldX(candidate) - mx;
                        var dy = GetWorldY(candidate) - my;
                        var distSq = dx * dx + dy * dy;
                        if (distSq < bestDistSq)
                        {
                            bestDistSq = distSq;
                            selected = candidate;
                        }
                    }

                    return selected != null;
                }
                finally
                {
                    hostDetectedTargets.Clear();
                }
            }
        }

        private static Entity? ResolveMobAttackTargetEntity(Mob mob, Entity? explicitTarget)
        {
            if (explicitTarget != null && IsPreservablePlayerCombatTargetForMob(mob, explicitTarget))
                return explicitTarget;

            try
            {
                if (mob.aTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.aTarget))
                    return mob.aTarget;
            }
            catch
            {
            }

            try
            {
                if (mob.nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.nemesisTarget))
                    return mob.nemesisTarget;
            }
            catch
            {
            }

            if (TryResolveDetectedHostCombatTarget(mob, out var detectedTarget))
                return detectedTarget;

            return null;
        }

        private static bool IsEntityOnCurrentCombatIdentity(Entity? entity)
        {
            if (entity == null)
                return false;

            try
            {
                lock (Sync)
                {
                    return DoesLevelMatchCurrentIdentityLocked(entity._level);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPreservablePlayerCombatTargetEntity(Entity entity)
        {
            if (entity == null)
                return false;
            if (IsCorpseLikeCombatTargetEntity(entity))
                return false;
            if (!IsKnownPlayerEntity(entity))
                return false;
            if (IsHardInvalidPlayerTargetEntity(entity))
                return false;

            return true;
        }

        private static bool IsInvalidPlayerTargetEntity(Entity? entity)
        {
            return IsHardInvalidPlayerTargetEntity(entity);
        }

        private static bool IsPreservablePlayerCombatTargetForMob(Mob mob, Entity entity)
        {
            // Both native target setters are deliberately empty on these
            // actors. A direct nemesisTarget write for a remote player would
            // bypass that contract, entering pursuit AI with no attack target.
            if (mob == null || entity == null || mob is dc.en.mob.Imp or dc.en.mob.MariaCat)
                return false;
            if (!IsPreservablePlayerCombatTargetEntity(entity))
                return false;

            try
            {
                if (!WorldSync.SameRuntimeObject(mob._level, entity._level) || !mob.isOpponent(entity))
                    return false;
            }
            catch
            {
                return false;
            }

            // Preserve a living opponent even when it is temporarily unhittable (roll i-frames,
            // shield/parry windows, revive protection, etc.). canBeHitBy is an acquisition/attack
            // check, not a reason to erase the mob's long-lived target; clearing it here is what made
            // mobs lose the surviving player immediately after that player attacked while a teammate
            // was downed.
            return true;
        }

        private static void TraceTargetAcquireRejected(Mob mob, Entity entity, string reason)
        {
            if (!MobSyncTrace.Enabled)
                return;

            MobSyncTrace.LogTargetAcquire(
                GetMobRuntimeClassKeySafe(mob),
                IsRemotePlayerCombatShell(entity),
                reason);
        }

        /// <summary>
        /// True when this entity is a remote player's networked shell rather than the local Hero.
        /// </summary>
        private static bool IsRemotePlayerCombatShell(Entity? entity)
        {
            if (entity == null)
                return false;

            var localHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && WorldSync.SameRuntimeObject(entity, localHero))
                return false;

            for (int i = 0; i < WorldSync.clients.Length; i++)
            {
                var client = WorldSync.clients[i];
                if (client != null && WorldSync.SameRuntimeObject(entity, client))
                    return true;
            }

            return RoomTargetSeat(entity) > 0;
        }

        private static bool IsAcquirablePlayerCombatTargetForMob(Mob mob, Entity entity, bool requireDetectArea = false)
        {
            if (!IsPreservablePlayerCombatTargetForMob(mob, entity))
                return false;

            // The remote player is a GhostKing (KingSkin), not a Hero. canBeDetected/canBeHitBy are
            // Hero-shaped vanilla checks — canBeHitBy is hooked for Hero only, and canBeDetected is
            // not hooked at all — so asking them about a KingSkin can reject a perfectly valid,
            // living target and leave the second player permanently un-aggroed. Use the mod's own
            // liveness rules for the shell instead; the detect-area test below still applies.
            var remoteShell = IsRemotePlayerCombatShell(entity);
            if (remoteShell)
            {
                if (IsHardInvalidPlayerTargetEntity(entity))
                {
                    TraceTargetAcquireRejected(mob, entity, "remote_shell_invalid");
                    return false;
                }
            }
            else
            {
                try
                {
                    if (!entity.canBeDetected())
                    {
                        TraceTargetAcquireRejected(mob, entity, "canBeDetected");
                        return false;
                    }
                    if (!entity.canBeHitBy(mob))
                    {
                        TraceTargetAcquireRejected(mob, entity, "canBeHitBy");
                        return false;
                    }
                }
                catch
                {
                    return false;
                }
            }

            if (!requireDetectArea)
                return true;

            try
            {
                if (mob.inDetectArea(entity))
                    return true;
            }
            catch
            {
                return false;
            }

            // inDetectArea is a facing-dependent cone, so it alone can never see a player standing
            // behind a mob. Vanilla still aggros the LOCAL hero from behind because the game has
            // other acquisition routes — noise, threat, ambient wake — that only ever consider
            // game.hero. The remote player has no such routes: this gate is its only way in, so a
            // cone-only test made the second player permanently sneak-proof.
            //
            // Close proximity stands in for those missing routes. Kept deliberately tight, and
            // tighter vertically than horizontally, so it approximates "same platform, right next
            // to me" rather than aggro through floors or across a room.
            if (remoteShell && IsRemotePlayerWithinProximityAggro(mob, entity))
                return true;

            TraceTargetAcquireRejected(mob, entity, "inDetectArea");
            return false;
        }

        /// <summary>Horizontal reach of the remote-player proximity fallback (~6 tiles).</summary>
        private const double RemotePlayerProximityAggroRangeXPx = 24.0 * 6.0;

        /// <summary>Vertical reach, kept short so mobs do not notice players through floors.</summary>
        private const double RemotePlayerProximityAggroRangeYPx = 24.0 * 2.5;

        /// <summary>
        /// Retention envelope. Wider than the acquire ranges on purpose: the gap between acquiring
        /// and losing a target is what stops a mob oscillating between two players standing at
        /// similar distances.
        /// </summary>
        private const double PlayerTargetRetentionRangeXPx = 24.0 * 14.0;

        private const double PlayerTargetRetentionRangeYPx = 24.0 * 6.0;

        private static bool IsWithinRangeBox(Mob mob, Entity entity, double rangeX, double rangeY)
        {
            try
            {
                var dx = GetWorldX(entity) - GetWorldX(mob);
                var dy = GetWorldY(entity) - GetWorldY(mob);
                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    return false;

                return System.Math.Abs(dx) <= rangeX && System.Math.Abs(dy) <= rangeY;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Whether a mob should keep fighting its current player target. Only a target that is
        /// genuinely gone — dead, downed, off-level, or well outside the retention box — releases
        /// the mob to re-select.
        /// </summary>
        private static bool IsPlayerCombatTargetStillRelevant(Mob mob, Entity entity)
        {
            if (IsHardInvalidPlayerTargetEntity(entity))
                return false;

            try
            {
                if (mob.inDetectArea(entity))
                    return true;
            }
            catch
            {
                // If the game cannot answer, keep the existing target rather than thrash.
                return true;
            }

            return IsWithinRangeBox(mob, entity, PlayerTargetRetentionRangeXPx, PlayerTargetRetentionRangeYPx);
        }

        private static bool IsRemotePlayerWithinProximityAggro(Mob mob, Entity entity)
        {
            return IsWithinRangeBox(mob, entity, RemotePlayerProximityAggroRangeXPx, RemotePlayerProximityAggroRangeYPx);
        }

        private static bool IsHardInvalidPlayerTargetEntity(Entity? entity)
        {
            var safeEntity = entity;
            if (safeEntity == null)
                return false;
            if (IsCorpseLikeCombatTargetEntity(safeEntity))
                return true;
            if (!IsKnownPlayerEntity(safeEntity))
                return false;
            if (WorldSync.IsEntityDownedForCombat(safeEntity))
                return true;
            if (!IsEntityOnCurrentCombatIdentity(safeEntity))
                return true;

            try
            {
                return safeEntity.destroyed || safeEntity.life <= 0 || !safeEntity._targetable;
            }
            catch
            {
                return true;
            }
        }

        private static bool IsCorpseLikeCombatTargetEntity(Entity? entity)
        {
            return entity is HeroDeadCorpse || entity is dc.en.deco.DeadCorpse;
        }


        private static bool IsKnownPlayerEntity(Entity? entity)
        {
            if (entity == null)
                return false;

            if (entity is Hero || entity is KingSkin)
                return true;

            var localHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && WorldSync.SameRuntimeObject(entity, localHero))
                return true;

            for (int i = 0; i < WorldSync.clients.Length; i++)
            {
                var client = WorldSync.clients[i];
                if (client != null && WorldSync.SameRuntimeObject(entity, client))
                    return true;
            }

            return false;
        }

    }
}

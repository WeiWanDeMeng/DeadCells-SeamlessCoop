using System.Globalization;
using dc;
using dc.en;
using dc.hl.types;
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
    public partial class MobsSynchronization
    {
        private static void ConsumeIncomingMobHits(NetNode net)
        {
            // Keep reliable hits queued across a temporary pause, just like deaths. The
            // generation check below rejects hits from a previous level on resume.
            if (IsSyncQuiescedForTransition() || !net.HasPendingMobHits)
                return;

            // A story, scroll or map is personal. Decide whether the target
            // belongs to a protected encounter after resolving each hit.
            s_mobHitMergeScratch.Clear();
            if (net.TryConsumeMobHits(out var incoming) && incoming != null && incoming.Count > 0)
            {
                try
                {
                    s_mobHitMergeScratch.AddRange(incoming);
                }
                finally
                {
                    NetNode.ReleaseConsumedList(incoming);
                }
            }

            if (s_mobHitMergeScratch.Count == 0)
                return;

            MobSyncTrace.LogRecvHits(net.IsHost ? "hitsOnHost" : "hitsOnClient", s_mobHitMergeScratch);

            ApplyIncomingMobHits(s_mobHitMergeScratch, 0, s_mobHitMergeScratch.Count, false);
        }

        private static void ConsumeIncomingMobDies(NetNode net)
        {
            // Check quiesce BEFORE dequeuing: TryConsume removes packets from the pending queue, so
            // draining during a level transition silently discarded reliable MOBDIE packets — a mob
            // then stayed alive for one player only (no watchdog for non-bosses). Leaving them queued
            // is safe: after the transition the generation check rejects stale-level packets, and
            // current-level packets apply normally.
            if (IsSyncQuiescedForTransition())
                return;

            if (!net.TryConsumeMobDies(out var dies))
                return;

            try
            {
                MobSyncTrace.LogRecvDies(net.IsHost ? "diesOnHost" : "diesOnClient", dies);

                // Host is authoritative for mob death. Ignore remote client die packets.
                if (net.IsHost)
                    return;

                ApplyIncomingMobDies(dies);
            }
            finally
            {
                NetNode.ReleaseConsumedList(dies);
            }
        }

        private static void ApplyIncomingMobDies(IReadOnlyList<NetNode.MobDie> dies)
        {
            if (dies == null || dies.Count == 0)
                return;

            int start = 0;
            if (WorldSession is { IsHost: false } net && TryGetCurrentLevelIdentityToken(out int generation))
            {
                for (int i = 0; i < dies.Count; ++i)
                {
                    var die = dies[i];
                    if (WeaponKills.Take(die, net.id, generation, Environment.TickCount64) is not { } hit) continue;
                    if (hit.CursesKiller)
                    {
                        // Respect the reliable kill order even if several zero-life
                        // samples arrived together. An earlier kill may end a curse.
                        if (start < i) ApplyMobDeathRange(dies, start, i);
                        start = i;
                        if (WorldSync.me is { curseCounter: > 0 })
                            FlushPendingClientAuthoritativeDeaths(confirmedOnly: true);
                    }
                    ConfirmWeaponKill(die, hit);
                }
            }
            ApplyMobDeathRange(dies, start, dies.Count);
        }

        private static void ApplyMobDeathRange(IReadOnlyList<NetNode.MobDie> dies, int start, int end)
        {
            s_dieVictimsScratch.Clear();
            s_dieVictimDedupScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = start; i < end; i++)
                {
                    var die = dies[i];
                    if (!ShouldAcceptPacketGenerationLocked(die.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    if (die.MobIndex <= 0) continue;
                    if (s_clientMobLifecycle.IsDead(die.Generation, die.MobIndex))
                    {
                        // The zero-life sample may have preceded the reliable death.
                        if (!die.Despawn && s_pendingReplicaDeaths.TryGetValue(die.MobIndex, out var pending) &&
                            pending.AttemptedAt == null)
                            pending.Observation = pending.Observation.WithConfirmation(die);
                        continue;
                    }

                    // A host-confirmed death always wins over a dormant client tombstone: the
                    // identity is dead, never resurrected. Clear the tombstone so no later state/hit
                    // can recreate a replica for a mob the host has confirmed dead.
                    var dormant = IsClient(LobbySession.NetRef) && HasClientMobTombstoneLocked(die.MobIndex);
                    if (dormant)
                        RemoveClientMobTombstoneLocked(die.MobIndex, "authoritative_mobdie");

                    if (die.Despawn)
                    {
                        ApplyHostRemovalLocked(die);
                        continue;
                    }

                    var mob = ResolveMobFromDieLocked(die);
                    if (mob == null)
                    {
                        // A short-lived summon may die before its first registry burst.
                        // Keep boss deaths on the existing phase-aware retry path.
                        if (!string.IsNullOrWhiteSpace(die.Type) && !BossSyncHelpers.IsBossTypeSignature(die.Type))
                        {
                            s_clientMobLifecycle.MarkDead(die.Generation, die.MobIndex);
                            if (!dormant)
                            {
                                UnboundDeathObservations[die.MobIndex] = ObserveDeath().WithConfirmation(die);
                                CaptureEarlyMobDeathLocked(die);
                            }
                        }

                        // A dropped boss death is what strands the client boss at 0/1 HP with a
                        // locked camera and no rewards. Buffer boss-typed packets for retry and
                        // bounded escalation instead of losing them.
                        RememberUnresolvedBossDieLocked(die);
                        Tools.GameTrace.Event("mob", "client MOBDIE unresolved syncId={SyncId} gen={Gen} type={Type} (boss-buffered={Boss})",
                            die.MobIndex, die.Generation, die.Type ?? string.Empty, BossSyncHelpers.IsBossTypeSignature(die.Type));
                        continue;
                    }

                    if (!BossSyncHelpers.IsBossMob(mob))
                    {
                        UnboundDeathObservations[die.MobIndex] = ObserveDeath().WithConfirmation(die);
                        QueueReplicaDeath(mob, die.MobIndex);
                        continue;
                    }
                    if (OwnsOutro(mob) || clientCompletedAuthoritativeBossDeaths.Contains(mob) || mob.destroyed)
                        continue;

                    if (s_dieVictimDedupScratch.Add(mob))
                        s_dieVictimsScratch.Add(mob);
                }
                ResolveEarlyMobDeathsLocked();
            }

            LogRejectedPacketGeneration("mobDie", rejectedCount, rejectedGeneration);

            s_dieVictimDedupScratch.Clear();

            for (int i = 0; i < s_dieVictimsScratch.Count; i++)
            {
                var mob = s_dieVictimsScratch[i];
                if (mob == null)
                    continue;

                TryWakeMobForForcedSimulation(mob);
                try
                {
                    RunWithAuthoritativeClientMobDie(mob, () =>
                    {
                        RunWithSuppressedMobDieSend(() =>
                        {
                            mob.life = 0;
                            mob.onDie();
                        });
                    });

                    Tools.GameTrace.Event("mob", "client applied authoritative death type={Type}", mob.GetType().Name);

                    if (BossSyncHelpers.IsBossMob(mob) && IsCompletedAuthoritativeBossDeath(mob))
                    {
                        lock (Sync)
                        {
                            clientCompletedAuthoritativeBossDeaths.Add(mob);
                            s_clientBossAuthoritativeZeroLifeFrame.Remove(mob);
                        }
                    }

                }
                catch
                {
                }

            }

            s_dieVictimsScratch.Clear();
        }

        private static bool IsCompletedAuthoritativeBossDeath(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.destroyed || mob.life <= 0;
            }
            catch
            {
                return true;
            }
        }

        private static void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || hits.Count == 0)
                return;
            ApplyIncomingMobHits(hits, 0, hits.Count, reResolveMobBySyncIdOnApply);
        }

        private static void ApplyIncomingMobHits(IReadOnlyList<NetNode.MobHit> hits, int start, int count, bool reResolveMobBySyncIdOnApply)
        {
            if (hits == null || count <= 0)
                return;

            var end = start + count;
            if (start < 0 || end > hits.Count)
                return;

            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            s_pendingMobHitAppliesScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;

            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = start; i < end; i++)
                {
                    var hit = hits[i];
                    if (!ShouldAcceptPacketGenerationLocked(hit.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    if (!isHost && (s_clientMobLifecycle.IsDead(hit.Generation, hit.MobIndex) ||
                        s_waitingWorldHealth.Hold(hit))) continue;
                    if (isHost && !IsKnownRemoteHitSenderOnHost(net, hit.UserId))
                        continue;

                    if (isHost && RequestRetiredMobDeathLocked(hit.MobIndex, hit.Generation)) continue;
                    var mob = ResolveMobFromHitLocked(hit, isHost);
                    if (mob == null)
                    {
                        MobSyncTrace.LogDamageDropped(isHost, hit.MobIndex, hit.UserId, hit.DamageHint);
                        continue;
                    }

                    if (hit.GuardOnly && (!isHost || mob is not dc.en.mob.Enforcer || hit.DamageHint <= 0))
                        continue;
                    if (!TryGetMobLifeAndMaxSafe(mob, out var prevLife, out var maxLife))
                        continue;

                    if (isHost && StoryActorProtected(mob)) continue;
                    if (isHost && LobbySession.NetRef?.WaitingForBossScene == true &&
                        (BossSyncHelpers.IsBossMob(mob) || mob is dc.en.mob.AmazonBase || GiantOwner(mob) != null)) continue;
                    if (hit.Control.Valid || hit.DamageHint == 0 && hit.Source.Push.Valid)
                    {
                        if (isHost && prevLife > 0 && MobHitRegistryTypeMatchesLocked(mob, hit) &&
                            MappingOwnsSyncIdLocked(mob, hit.MobIndex))
                            s_pendingMobHitAppliesScratch.Add(new PendingMobHitApply(mob, hit.UserId,
                                prevLife, prevLife, maxLife, false, hit.MobIndex, false, false, 0)
                                { Control = hit.Control, Perks = hit.Perks, Source = hit.Source });
                        continue;
                    }
                    var targetLife = System.Math.Clamp(hit.Hp, 0, maxLife);
                    if (!isHost)
                    {
                        clientMobHealth.TryGetValue(mob, out var previous);
                        if (!previous.TryHit(hit, maxLife, out var health)) continue;
                        clientMobHealth[mob] = health;
                        maxLife = health.MaxLife;
                        targetLife = System.Math.Min(health.Life, maxLife);
                    }
                    var isBoss = BossSyncHelpers.IsBossMob(mob);
                    // A remote player's hit is an INPUT/intent, never authoritative HP. Replaying the
                    // reported damage through the host's native hit path preserves elite invulnerability,
                    // phase transitions, onDamage hooks and final death logic. The absolute HP field is
                    // retained only as a compatibility fallback for packets that carry no damage hint.
                    var replaySpecialHit = isHost && hit.DamageHint > 0.0;
                    if (replaySpecialHit)
                        targetLife = prevLife;

                    // On a client, every hit in this queue came from the authoritative host, so its
                    // absolute result is applied even when it raises a speculative local value. On the
                    // host, an old/no-hint client packet can only lower HP and can never heal a mob.
                    if (isHost && !replaySpecialHit && targetLife >= prevLife)
                    {
                        replaySpecialHit = hit.DamageHint > 0.0 || ShouldReplayIncomingHitWithoutLifeDelta(mob);
                        if (!replaySpecialHit)
                            continue;

                        targetLife = prevLife;
                    }

                    var forceDie = targetLife <= 0 && prevLife > 0;
                    var syncId = -1;
                    TryGetMobSyncId(mob, out syncId);
                    MobSyncTrace.LogIncomingHitApply(syncId, hit.Hp, hit.UserId, replaySpecialHit, forceDie);
                    MobSyncTrace.LogDamageApplied(isHost, syncId, prevLife, targetLife, hit.DamageHint, replaySpecialHit);
                    s_pendingMobHitAppliesScratch.Add(new PendingMobHitApply(
                        mob,
                        hit.UserId,
                        prevLife,
                        targetLife,
                        maxLife,
                        forceDie,
                        syncId,
                        isBoss,
                        replaySpecialHit,
                        hit.DamageHint) { GuardOnly = hit.GuardOnly, Perks = hit.Perks, Source = hit.Source });
                }
            }

            LogRejectedPacketGeneration(isHost ? "mobHitOnHost" : "mobHitOnClient", rejectedCount, rejectedGeneration);

            for (int i = 0; i < s_pendingMobHitAppliesScratch.Count; i++)
            {
                var update = s_pendingMobHitAppliesScratch[i];
                Mob? mob;
                if (reResolveMobBySyncIdOnApply && update.SyncId >= 0)
                {
                    lock (Sync)
                    {
                        mob = ResolveMobBySyncIdLocked(update.SyncId);
                    }
                }
                else
                {
                    mob = update.Mob;
                }

                if (mob == null || mob.destroyed || OwnsOutro(mob) || (!isHost && IsPendingReplicaDeath(mob)))
                    continue;

                if (isHost)
                    TryWakeMobForForcedSimulation(mob);

                var lifeBeforeApply = GetMobLifeOrFallback(mob, update.PreviousLife);
                if (isHost && lifeBeforeApply <= 0) continue;
                if (update.Control.Valid)
                {
                    if (isHost) ApplyGuestControl(mob, update.Control, update.SourceUserId, update.Perks);
                    continue;
                }
                if (update.DamageHint == 0 && update.Source.Push.Valid)
                {
                    if (isHost && update.Source.Push.CanStandAlone)
                        ApplyWeaponPush(mob, null, update.Source.Push, update.SourceUserId, update.Perks);
                    continue;
                }
                // A delayed block can arrive after a second player broke the shield.
                // It must never fall through to body damage, even on a stale binding.
                if (update.GuardOnly)
                {
                    if (isHost && mob is dc.en.mob.Enforcer guard)
                        ApplyGuestShieldWear(guard, update.DamageHint);
                    continue;
                }
                var appliedLife = update.TargetLife;
                if (update.ReplaySpecialHit)
                {
                    // A queued skill can still take damage. Resolve each hit against the live
                    // mob so native invulnerability, damage caps and phase changes still apply.
                    if (!isHost)
                        TryWakeMobForForcedSimulation(mob);
                    if (KeeperChangingPhase(mob)) continue;
                    if (isHost && update.Source.ScissorSwing != 0)
                        ReplayScissorHit(update, mob, lifeBeforeApply);
                    else
                        TryReplayIncomingSpecialHitReaction(mob, update.DamageHint, update.SourceUserId, update.Perks, update.Source);
                    appliedLife = GetMobLifeOrFallback(mob, lifeBeforeApply);
                }
                else if (update.ForceDie)
                {
                    TryWakeMobForForcedSimulation(mob);
                    if (isHost)
                    {
                        if (update.IsBoss || GiantOwner(mob) != null)
                        {
                            TryApplyHostBossFinishingHit(mob, update.TargetMaxLife, update.SourceUserId);
                        }
                        else
                        {
                            try
                            {
                                if (!mob.destroyed)
                                {
                                    mob.life = 0;
                                    mob.onDie();
                                }
                                else
                                {
                                    mob.life = 0;
                                }
                            }
                            catch
                            {
                            }
                        }

                        appliedLife = GetMobLifeOrFallback(mob, 0);
                    }
                    else
                    {
                        ApplyAuthoritativeLifeState(mob, 0, update.TargetMaxLife);
                        appliedLife = 0;
                    }
                }
                else
                {
                    ApplyAuthoritativeLifeState(mob, update.TargetLife, update.TargetMaxLife);
                    appliedLife = GetMobLifeOrFallback(mob, update.TargetLife);
                }

                if (isHost)
                    RecordPartyDamage(mob, update.SourceUserId, lifeBeforeApply, appliedLife);

                if (isHost)
                {
                    var mobStillPresent = false;
                    try { mobStillPresent = !mob.destroyed; } catch { }
                    if (mobStillPresent)
                    {
                        // Publish a reliable fully-typed keyframe immediately after any remote hit.
                        // Besides HP, this carries authoritative affects/elite phase metadata and
                        // repairs a stale binding without waiting for the periodic recovery pass.
                        QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    }
                }

                if (isHost && net != null && update.SyncId >= 0)
                {
                    var destroyed = false;
                    try { destroyed = mob.destroyed; } catch { }
                    // A lethal native replay already emitted the authoritative death/tombstone.
                    // Do not read coordinates from a disposed proxy just to send a redundant HP=0.
                    if (!destroyed && TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var sx = GetWorldX(mob);
                        var sy = GetWorldY(mob);
                        var dir = NormalizeDir(mob.dir);
                        var hitEv = MobWireCodec.HostHit(appliedLife, mob.maxLife);
                        var mobType = BuildMobStateTypeSignature(mob);
                        var evUpdate = new NetNode.MobEventUpdate(update.SyncId, sx, sy, dir, SingleEvent(hitEv), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(evUpdate));
                        net.SendMobEvents(SingleUpdate(evUpdate));
                    }
                }
            }

            s_pendingMobHitAppliesScratch.Clear();
        }

        private static void TryApplyHostBossFinishingHit(Mob mob, int targetMaxLife, int attackerId)
        {
            if (mob == null)
                return;

            var replayAttempted = false;
            try
            {
                var damage = System.Math.Max(1.0, targetMaxLife * 8.0);
                if (CoopParty.IsGuest(attackerId))
                {
                    RunWithSuppressedMobHitSend(() => ReplayGuestHit(mob, attackerId, damage));
                    TryFinalizeHostMobDeath(mob);
                    return;
                }
                Hero? sourceHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                try
                {
                    if (sourceHero != null && sourceHero.destroyed)
                        sourceHero = null;
                }
                catch
                {
                    sourceHero = null;
                }

                var attackUtils = AttackUtils.Class;
                var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                if (createFromHeroAndHit != null)
                {
                    replayAttempted = true;
                    _ = createFromHeroAndHit(sourceHero, damage, null, mob);
                    if (TryFinalizeHostMobDeath(mob))
                        return;

                    // A boss that is alive after one valid finishing hit may have entered its next
                    // phase or a temporary invulnerability window. Never immediately hit it again
                    // or force life to zero; that skipped multi-phase vanilla boss logic.
                    if (GetMobLifeOrFallback(mob, 1) > 0)
                        return;
                }

                var createFromHero = attackUtils?.createFromHero;
                var hit = attackUtils?.hit;
                if (!replayAttempted && createFromHero != null && hit != null)
                {
                    var attack = createFromHero(sourceHero, damage, null);
                    if (attack != null)
                    {
                        replayAttempted = true;
                        hit(attack, mob);
                        if (TryFinalizeHostMobDeath(mob))
                            return;

                        if (GetMobLifeOrFallback(mob, 1) > 0)
                            return;
                    }
                }

                if (replayAttempted || TryFinalizeHostMobDeath(mob))
                    return;

                // Last resort only when this game/proxy revision exposes no valid attack helper.
                mob.life = 0;
                TryFinalizeHostMobDeath(mob);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Host boss finishing hit replay failed");
            }
        }

    }
}

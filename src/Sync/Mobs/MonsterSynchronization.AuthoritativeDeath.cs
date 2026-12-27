using System;
using System.Collections.Generic;
using dc.en;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // Retain only value snapshots until the level changes. No periodic traffic after
        // the initial burst. A late interest or hit from a sleeping client re-arms it.
        private static readonly Dictionary<int, HostDeathTombstone> RetiredHostMobs = new();
        private static readonly Dictionary<int, DeathObservation> UnboundDeathObservations = new();

        private static DeathObservation ObserveDeath()
        {
            var hero = WorldSync.me;
            return new(MobRoom(hero?._level), hero is { curseCounter: > 0 });
        }

        private static bool RequestRetiredMobDeathLocked(int id, int generation)
        {
            if (!RetiredHostMobs.TryGetValue(id, out var death) || death.Generation != generation) return false;
            if (IdToMob.TryGetValue(id, out var current) && !current.destroyed && current.life > 0)
                return false;
            if (s_hostDeathTombstonesBySyncId.ContainsKey(id)) return true;
            var frame = GetCurrentFrame(null);
            if (frame - death.LastSentFrame < 20) return true;
            death.CreatedFrame = frame;
            death.SendsRemaining = 2;
            s_hostDeathTombstonesBySyncId[id] = death;
            return true;
        }

        private static void RememberHostDeathTombstoneLocked(Mob mob, int syncId, double x, double y, int generation,
            int killerSeat, int weaponStrike)
        {
            if (mob == null || syncId < 0 || generation <= 0)
                return;

            var dir = 0;
            try { dir = NormalizeDir(mob.dir); } catch { }

            var type = string.Empty;
            try { type = BuildMobStateTypeSignature(mob); } catch { }

            var statePayload = string.Empty;
            try { statePayload = BuildHostMobStatePayload(mob); } catch { }

            var tombstone = new HostDeathTombstone
            {
                KillerSeat = killerSeat,
                WeaponStrike = weaponStrike,
                SyncId = syncId,
                Generation = generation,
                X = x,
                Y = y,
                Dir = dir,
                MaxLife = Math.Max(1, SafeMobMaxLife(mob)),
                Type = type,
                StatePayload = statePayload,
                CreatedFrame = GetCurrentFrame(mob),
                LastSentFrame = -99999.0,
                SendsRemaining = HostAuthoritativeDeathTombstoneResendCount
            };

            s_hostDeathTombstonesBySyncId[syncId] = tombstone;
            if (!Bosses.BossSyncHelpers.IsBossMob(mob)) RetiredHostMobs[syncId] = tombstone;
        }

        private static int SafeMobMaxLife(Mob mob)
        {
            try
            {
                return mob.maxLife > 0 ? mob.maxLife : 1;
            }
            catch
            {
                return 1;
            }
        }

        private static void FlushHostDeathTombstoneResends(NetNode net)
        {
            if (!IsHost(net))
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            s_hostDeathTombstoneScratch.Clear();
            s_hostDeathTombstoneRemoveScratch.Clear();
            var frame = GetCurrentFrame(null);
            lock (Sync)
            {
                if (s_hostDeathTombstonesBySyncId.Count == 0)
                    return;

                foreach (var pair in s_hostDeathTombstonesBySyncId)
                {
                    var t = pair.Value;
                    if (t == null)
                        continue;

                    var expired = t.Generation != identityToken ||
                                  frame - t.CreatedFrame >= HostAuthoritativeDeathTombstoneRetainFrames ||
                                  t.SendsRemaining <= 0;
                    if (expired)
                    {
                        s_hostDeathTombstoneRemoveScratch.Add(pair.Key);
                        continue;
                    }

                    if (frame - t.LastSentFrame >= HostAuthoritativeDeathTombstoneResendIntervalFrames)
                    {
                        t.LastSentFrame = frame;
                        t.SendsRemaining--;
                        s_hostDeathTombstoneScratch.Add(t);
                    }
                }

                if (s_hostDeathTombstoneRemoveScratch.Count > 0)
                {
                    for (int i = 0; i < s_hostDeathTombstoneRemoveScratch.Count; i++)
                        s_hostDeathTombstonesBySyncId.Remove(s_hostDeathTombstoneRemoveScratch[i]);
                    s_hostDeathTombstoneRemoveScratch.Clear();
                }
            }

            if (s_hostDeathTombstoneScratch.Count == 0)
                return;

            s_hostDeathTombstoneStateScratch.Clear();
            for (int i = 0; i < s_hostDeathTombstoneScratch.Count; i++)
            {
                var t = s_hostDeathTombstoneScratch[i];
                if (t == null)
                    continue;

                try
                {
                    net.SendMobDie(t.SyncId, t.X, t.Y, t.Generation, t.Type,
                        killerSeat: t.KillerSeat, weaponStrike: t.WeaponStrike);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MobSync] host tombstone MOBDIE resend failed syncId={SyncId}", t.SyncId);
                }

                s_hostDeathTombstoneStateScratch.Add(new NetNode.MobStateSnapshot(
                    t.SyncId,
                    t.X,
                    t.Y,
                    t.Dir,
                    0,
                    t.MaxLife,
                    string.Empty,
                    t.Type,
                    EncodeStatePayloadForWire(t.StatePayload),
                    t.Generation,
                    frame,
                    0.0,
                    0.0));

                if (s_hostDeathTombstoneStateScratch.Count >= 32)
                {
                    TrySendHostStatesBatchAsync(net, s_hostDeathTombstoneStateScratch);
                    s_hostDeathTombstoneStateScratch.Clear();
                }
            }

            if (s_hostDeathTombstoneStateScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, s_hostDeathTombstoneStateScratch);
                s_hostDeathTombstoneStateScratch.Clear();
            }

            s_hostDeathTombstoneScratch.Clear();
        }

        // A confirmed death and completion of the native onDie callback are separate
        // states. A sleeping replica can wake long after the host has stopped resending.
        private static bool IsPendingReplicaDeath(Mob mob)
        {
            lock (Sync)
            {
                if (s_pendingReplicaDeaths.Count == 0) return false;
                if (MobToId.TryGetValue(mob, out var id))
                    return s_pendingReplicaDeaths.TryGetValue(id, out var death) && death.Matches(mob);
                // Transient callback wrappers and actors already unregistered by
                // native code may lack a reverse mapping. Never match by position.
                foreach (var pending in s_pendingReplicaDeaths.Values)
                    if (pending.Matches(mob)) return true;
                return false;
            }
        }

        private static void QueueReplicaDeath(Mob mob, int syncId = 0)
        {
            if (mob.destroyed || OwnsOutro(mob) || Bosses.BossSyncHelpers.IsBossMob(mob)) return;
            lock (Sync)
            {
                if (syncId <= 0 && !TryGetMobSyncId(mob, out syncId)) return;
                if (syncId <= 0 || s_levelIdentityToken <= 0 || s_pendingReplicaDeaths.ContainsKey(syncId)) return;
                if (IdToMob.TryGetValue(syncId, out var owner))
                {
                    if (!WorldSync.SameRuntimeObject(mob, owner)) return;
                    mob = owner;
                }
                var observation = UnboundDeathObservations.Remove(syncId, out var early) ? early : ObserveDeath();
                s_pendingReplicaDeaths.Add(syncId, new(syncId, mob, WorldSync.SameRuntimeObject)
                {
                    Observation = observation,
                    // An unreliable zero-life sample can beat the reliable
                    // death by a retransmission. Only recent local attacks
                    // need attribution. Retaliation and oil fire can wait for
                    // credit by their ignore-block tag, never assign it by tag.
                    CreditDeadline = !observation.HasConfirmation && mob.lastAtkData is { } last &&
                        (CanHavePlayerOwner(last) || IsAuraPulse(last, mob) || last.source == null &&
                            (last.sourceItem != null || last.dmgType is dc.DamageType.Physical or dc.DamageType.Fire &&
                                last.hasTag(7)))
                        ? Environment.TickCount64 + 250 : 0
                });
                s_clientMobLifecycle.MarkDead(s_levelIdentityToken, syncId);
                RemoveClientMobTombstoneLocked(syncId, "confirmed_death");
                clientMobTargets.Remove(mob);
                clientMobHealth.Remove(mob);
                clientBarPreviews.Remove(mob);
                clientCachedAttackTargetByMob.Remove(mob);
                clientActiveNetworkAttackMobs.Remove(mob);
                clientPendingSuppressedMobDies.Remove(mob);
            }
            mob.life = 0;
            ClearContactFlags(mob);
            // The setter removes this actor from Team.asMobs. Writing the backing
            // field would make dispose skip removal and leave a fly with a null cd
            // in its siblings' onDamage / onDie loop.
            mob.set_targetable(false);
        }

        private static void FlushPendingClientAuthoritativeDeaths(bool confirmedOnly = false)
        {
            if (!IsClient(LobbySession.NetRef)) return;
            lock (Sync)
            {
                s_earlyMobDeaths.Expire(Environment.TickCount64);
                if (s_pendingReplicaDeaths.Count == 0) return;
                s_pendingReplicaDeathsScratch.Clear();
                s_pendingReplicaDeathsScratch.AddRange(s_pendingReplicaDeaths.Values);
            }

            double frame = GetCurrentFrame(null);
            foreach (var death in s_pendingReplicaDeathsScratch)
            {
                if (confirmedOnly && (!death.Observation.HasConfirmation || death.AttemptedAt != null)) continue;
                var mob = death.Actor;
                try
                {
                    // currentLevel anchors the whole generation, including the
                    // independently loaded rooms. Keep their pending deaths until
                    // the local hero enters, then complete the normal death once.
                    if (mob.destroyed || !DoesLevelMatchCurrentIdentityLocked(mob._level))
                    {
                        ClearPendingClientAuthoritativeDeath(death);
                        continue;
                    }
                    // The local cinematic still walks the pair and runs both end callbacks.
                    if (PlayingMushroomIntro(mob)) continue;
                    if (death.WaitingForCredit(Environment.TickCount64)) continue;
                    if (death.AttemptedAt == null && !death.LootPlaced && death.Observation.Loot is { } loot &&
                        mob._level.map is { } map && loot.X < map.wid && loot.Y < map.hei)
                    {
                        // A sleeping replica can still be at its spawn point. Let
                        // normal culling wake it near the host's actual loot cell.
                        if (IsMobCulledLocally(mob)) mob.setPosCase(loot.X, loot.Y, .5, 1);
                        death.LootPlaced = true;
                    }
                    if (!IsInHeroRoom(mob))
                    {
                        // Leaving before a sleeping death has settled must not
                        // bank a personal kill for the next visit.
                        death.Observation = death.Observation with { HeroRoom = -1 };
                        continue;
                    }
                    if (mob.life != 0) mob.life = 0;
                    if (death.AttemptedAt is { } attempted)
                    {
                        // A scripted early return or exception must not leave a hostile
                        // zero-HP actor. Do not repeat loot, kill counts or death effects.
                        if (frame - attempted < 24) continue;
                        death.AttemptedAt = frame;
                        RunWithAuthoritativeClientMobDie(mob, () => mob.destroy());
                    }
                    else
                    {
                        if (IsMobCulledLocally(mob)) continue;
                        death.AttemptedAt = frame;
                        RunWithAuthoritativeClientMobDie(mob, () =>
                            RunWithSuppressedMobDieSend(() =>
                            {
                                if (mob.onDieDone) return;
                                if (death.LootPlaced && death.Observation.Loot is { } cell)
                                    mob.lastStablePt = new dc.tool.CPoint(cell.X, cell.Y);
                                // A remote kill can arrive without any local attack. AmazonBase
                                // reads lastAtkData.sourceWeapon before granting the final loot.
                                // Supply no weapon or killer, and keep any real local hit intact.
                                if (mob is dc.en.mob.AmazonBase && mob.lastAtkData == null)
                                    mob.lastAtkData = dc.tool.atk.AttackUtils.Class.createFromEntity(null!, 0);
                                mob.onDie();
                            }));
                    }
                    if (mob.destroyed) ClearPendingClientAuthoritativeDeath(death);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[MobSync] incomplete replica death, retaining for cleanup");
                }
            }
            s_pendingReplicaDeathsScratch.Clear();
        }

        private static void ClearPendingClientAuthoritativeDeath(ReplicaDeath<Mob> death)
        {
            lock (Sync)
            {
                if (s_pendingReplicaDeaths.TryGetValue(death.Id, out var current) && ReferenceEquals(current, death))
                    s_pendingReplicaDeaths.Remove(death.Id);
            }
        }
    }
}

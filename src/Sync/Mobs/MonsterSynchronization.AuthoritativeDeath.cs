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

        private static void RememberHostDeathTombstoneLocked(Mob mob, int syncId, double x, double y, int generation)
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
                    net.SendMobDie(t.SyncId, t.X, t.Y, t.Generation, t.Type);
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
            lock (Sync) return s_pendingCulledMobDeaths.Contains(mob);
        }

        private static void QueueReplicaDeath(Mob mob, int syncId = 0)
        {
            if (mob.destroyed || OwnsOutro(mob) || Bosses.BossSyncHelpers.IsBossMob(mob)) return;
            lock (Sync)
            {
                if (syncId <= 0 && !TryGetMobSyncId(mob, out syncId)) return;
                if (syncId <= 0 || s_levelIdentityToken <= 0) return;
                s_clientMobLifecycle.MarkDead(s_levelIdentityToken, syncId);
                RemoveClientMobTombstoneLocked(syncId, "confirmed_death");
                if (!s_pendingCulledMobDeaths.Add(mob)) return;
                clientMobTargets.Remove(mob);
                clientMobHealth.Remove(mob);
                clientCachedAttackTargetByMob.Remove(mob);
                clientActiveNetworkAttackMobs.Remove(mob);
                clientPendingSuppressedMobDies.Remove(mob);
            }
            mob.life = 0;
            // The setter removes this actor from Team.asMobs. Writing the backing
            // field would make dispose skip removal and leave a fly with a null cd
            // in its siblings' onDamage / onDie loop.
            mob.set_targetable(false);
        }

        private static void FlushPendingClientAuthoritativeDeaths()
        {
            if (!IsClient(LobbySession.NetRef)) return;
            lock (Sync)
            {
                s_earlyMobDeaths.Expire(Environment.TickCount64);
                if (s_pendingCulledMobDeaths.Count == 0) return;
                s_pendingCulledMobDeathsScratch.Clear();
                s_pendingCulledMobDeathsScratch.AddRange(s_pendingCulledMobDeaths);
            }

            double frame = GetCurrentFrame(null);
            foreach (var mob in s_pendingCulledMobDeathsScratch)
            {
                try
                {
                    // currentLevel anchors the whole generation, including the
                    // independently loaded rooms. Keep their pending deaths until
                    // the local hero enters, then complete the normal death once.
                    if (mob.destroyed || !DoesLevelMatchCurrentIdentityLocked(mob._level))
                    {
                        ClearPendingClientAuthoritativeDeath(mob);
                        continue;
                    }
                    if (!IsInHeroRoom(mob)) continue;
                    if (mob.life != 0) mob.life = 0;
                    if (s_pendingCulledMobDeathFirstFrame.TryGetValue(mob, out var attempted))
                    {
                        // A scripted early return or exception must not leave a hostile
                        // zero-HP actor. Do not repeat loot, kill counts or death effects.
                        if (frame - attempted < 24) continue;
                        s_pendingCulledMobDeathFirstFrame[mob] = frame;
                        RunWithAuthoritativeClientMobDie(mob, () => mob.destroy());
                    }
                    else
                    {
                        if (IsMobCulledLocally(mob)) continue;
                        s_pendingCulledMobDeathFirstFrame[mob] = frame;
                        RunWithAuthoritativeClientMobDie(mob, () =>
                            RunWithSuppressedMobDieSend(() =>
                            {
                                if (mob.onDieDone) return;
                                // A remote kill can arrive without any local attack. AmazonBase
                                // reads lastAtkData.sourceWeapon before granting the final loot.
                                // Supply no weapon or killer, and keep any real local hit intact.
                                if (mob is dc.en.mob.AmazonBase && mob.lastAtkData == null)
                                    mob.lastAtkData = dc.tool.atk.AttackUtils.Class.createFromEntity(null!, 0);
                                mob.onDie();
                            }));
                    }
                    if (mob.destroyed) ClearPendingClientAuthoritativeDeath(mob);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[MobSync] incomplete replica death, retaining for cleanup");
                }
            }
            s_pendingCulledMobDeathsScratch.Clear();
        }

        private static void ClearPendingClientAuthoritativeDeath(Mob mob)
        {
            lock (Sync)
            {
                s_pendingCulledMobDeaths.Remove(mob);
                s_pendingCulledMobDeathFirstFrame.Remove(mob);
            }
        }
    }
}

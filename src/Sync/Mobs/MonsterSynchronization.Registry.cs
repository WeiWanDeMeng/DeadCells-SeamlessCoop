using System;
using System.Collections.Generic;
using dc.en;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    /// <summary>
    /// Host-owned NetId registry. Native game entity ids and client entity-list indexes are never
    /// identities. The host assigns monotonic NetIds per level generation; clients only bind local
    /// <see cref="Mob"/> references to those NetIds via MOBREG or a one-shot type+spawn state bind.
    /// </summary>
    public partial class MobsSynchronization
    {
        /// <summary>One-shot bind radius for unbound locals matching a host registry/state entry.</summary>
        private const double ClientRegistryBindMaxDistancePx = 24.0 * 8.0;

        private static readonly List<NetNode.MobRegistryEntry> s_mobRegistryScratch = new();
        private static readonly HashSet<int> s_unannouncedHostMobIds = new();
        // Keep logical feet at first contact until the first announcement or client bind.
        // A death animation can move the sprite well away from this position.
        private static readonly Dictionary<Mob, (double X, double Y)> s_unboundSpawnPositions = new(ReferenceEqualityComparer.Instance);
        private static int s_lastHostMobRegistryToken;
        private static double s_lastHostMobRegistrySendFrame = -99999.0;
        private static int s_hostMobRegistryResendsRemaining;

        private static bool IsHostAuthorityForNetIds() =>
            LobbySession.NetRef?.IsHost == true;

        /// <summary>
        /// Host assigns NetIds in walk order (assignment order only). Clients track unbound mobs
        /// and wait for MOBREG / state packets — they never invent NetIds from list index.
        /// </summary>
        private static void AssignHostNetIdsForRebuildLocked(IReadOnlyList<Mob> candidateTrackedMobs)
        {
            // Continue the session-monotonic allocator instead of restarting at 0. See the note in
            // ResetMobTrackingStateLocked: an id must never be reused for a different enemy, because
            // a same-level rebuild produces an identical wire generation and cannot fence the reuse.
            for (var i = 0; i < candidateTrackedMobs.Count; i++)
            {
                var mob = candidateTrackedMobs[i];
                if (mob == null)
                    continue;

                trackedMobs.Add(mob);
                trackedMobIndices[mob] = trackedMobs.Count - 1;
                RememberUnboundSpawnLocked(mob);

                if (!IsHostAuthorityForNetIds())
                    continue;

                if (nextRuntimeSyncId < 1)
                    nextRuntimeSyncId = 1;
                var netId = AllocateId(mob);
                s_unannouncedHostMobIds.Add(netId);
                MobToId[mob] = netId;
                IdToMob[netId] = mob;
                RememberHostMobIdentityLocked(mob, netId);
            }
        }

        private static void RememberHostMobIdentityLocked(Mob mob, int netId)
        {
            if (mob == null || netId < 0)
                return;

            try
            {
                if (!BossSyncHelpers.IsBossMob(mob))
                {
                    if (!IsBossOwnedTransientPart(mob))
                    {
                        IssuedHostMobs[netId] = new(mob);
                        IssuedHostIds.AddOrUpdate(mob, new(netId));
                    }
                    return;
                }
            }
            catch
            {
                return;
            }

            // Fold boss bid into the same NetId space for this level generation.
            // EntityId is 1-based on the wire (0 = none). NetId remains 0-based in maps.
            var entityId = netId + 1;
            s_hostBossIdentities.Remove(mob);
            s_hostBossIdentities.Add(mob, new HostBossIdentity { EntityId = entityId });
            TrackHostPrimaryBossLocked(mob, entityId);
        }

        private static void QueueHostMobRegistryAfterRebuild()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                s_lastHostMobRegistryToken = s_levelIdentityToken;
                s_lastHostMobRegistrySendFrame = -99999.0;
            }
        }

        /// <summary>
        /// Re-arms the MOBREG broadcast after a runtime mob registration, without disturbing a
        /// bootstrap burst that is still in flight.
        /// </summary>
        /// <remarks>
        /// A single resend is not enough: a client that is mid-level-load (generation not ready yet)
        /// or that loses the packet ends up with a host-only mob forever — states for its NetId fail
        /// resolution and, being non-boss, are dropped without replica creation. MOBREG is
        /// idempotent on the client, so a short burst is cheap insurance.
        /// </remarks>
        private static void MarkHostMobRegistryDirtyForRuntimeSpawnLocked(int syncId)
        {
            s_unannouncedHostMobIds.Add(syncId);
            if (s_hostMobRegistryResendsRemaining < RuntimeSpawnRegistryResendCount)
                s_hostMobRegistryResendsRemaining = RuntimeSpawnRegistryResendCount;
        }

        private static void FlushHostMobRegistry(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var frame = GetCurrentFrame(null);
            bool complete;
            bool sendSites;
            lock (Sync)
            {
                if (s_lastHostMobRegistryToken != identityToken)
                {
                    s_lastHostMobRegistryToken = identityToken;
                    s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                    s_lastHostMobRegistrySendFrame = -99999.0;
                }

                if (s_hostMobRegistryResendsRemaining <= 0)
                    return;

                // A spawn between registry retries must not wait behind its
                // own moves. Batch only the new ids in this case. Keep the
                // existing full-table retries for slow level loads.
                var newOnly = frame - s_lastHostMobRegistrySendFrame < HostAuthoritativeBootstrapResyncIntervalFrames;
                if (newOnly && s_unannouncedHostMobIds.Count == 0)
                    return;
                sendSites = !newOnly && s_hostMobRegistryResendsRemaining == HostAuthoritativeBootstrapResyncCount;
                if (!newOnly)
                {
                    s_lastHostMobRegistrySendFrame = frame;
                    s_hostMobRegistryResendsRemaining--;
                }
                complete = BuildHostMobRegistryEntriesLocked(identityToken, s_mobRegistryScratch, newOnly);
            }

            if (sendSites) PublishSpawnSites(net, identityToken);
            if (s_mobRegistryScratch.Count == 0)
                return;

            net.SendMobRegistry(identityToken, s_mobRegistryScratch, complete);
            s_mobRegistryScratch.Clear();
        }

        private static bool BuildHostMobRegistryEntriesLocked(int generation, List<NetNode.MobRegistryEntry> dst, bool newOnly)
        {
            dst.Clear();
            bool complete = !newOnly;
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || mob.destroyed) continue;
                if (!MobToId.TryGetValue(mob, out var netId) || netId <= 0)
                {
                    complete = false;
                    continue;
                }
                if (newOnly && !s_unannouncedHostMobIds.Contains(netId))
                    continue;

                double x;
                double y;
                try
                {
                    x = GetWorldX(mob);
                    y = GetWorldY(mob);
                }
                catch
                {
                    complete = false;
                    continue;
                }

                var room = MobRoom(mob._level);
                if (room < 0 || !double.IsFinite(x) || !double.IsFinite(y))
                {
                    complete = false;
                    continue;
                }
                var type = BuildMobStateTypeSignature(mob);
                int summoner = GetSummonerIdLocked(mob, out var summon);
                if (s_shrineOrigins.TryGetValue(mob, out var shrine))
                    type = shrine.Tag(type);
                else type = TagWorldSpawn(mob, type, summon);
                dst.Add(new NetNode.MobRegistryEntry(netId, generation, type, x, y,
                    summoner, mob.elite, summon != null, room,
                    campCells: summon?.CampCells ?? 0));
                if (s_unannouncedHostMobIds.Remove(netId))
                    s_unboundSpawnPositions.Remove(mob);
            }
            return complete;
        }

        private static void ConsumeIncomingMobRegistry(NetNode net)
        {
            if (!net.TryConsumeMobRegistry(out var entries) || entries == null || entries.Count == 0)
                return;

            try
            {
                var rejectedCount = 0;
                var rejectedGeneration = 0;
                lock (Sync)
                {
                    // Reserved set: group-spawned mobs (Flies, Bats) sit at identical coordinates.
                    // Binding must consume each local candidate at most once per batch, otherwise
                    // two registry entries grab the same mob and its twin stays unbound forever
                    // ("mob exists only for one player"). With consumption in place the ambiguity
                    // gap check is also relaxed inside TryBind (see reservedMobs handling there):
                    // identical-position same-type candidates are interchangeable.
                    s_registryBindReservedScratch.Clear();
                    for (var i = 0; i < entries.Count; i++)
                    {
                        var entry = entries[i];
                        if (entry.NetId <= 0)
                            continue;
                        if (!ShouldAcceptPacketGenerationLocked(entry.Generation, ref rejectedCount, ref rejectedGeneration))
                            continue;

                        if (s_clientMobRooms.TryGetValue(entry.NetId, out var priorRoom) && priorRoom != entry.Room)
                            continue;
                        if (entry.Type.StartsWith(RaisedSpawn.Marker, StringComparison.Ordinal))
                        {
                            if (!RaisedSpawn.TryRead(ref entry, out int source) ||
                                s_clientMobRooms.TryGetValue(source, out int sourceRoom) && sourceRoom != entry.Room)
                                continue;
                            // LinkSummonLocked also needs the plain type in its second pass.
                            entries[i] = entry;
                            ConsumeRaisedSoul(source, entry.NetId);
                        }
                        s_clientMobRooms[entry.NetId] = entry.Room;

                        // A death-only registration is evidence for MOBDIE, never a spawn
                        // request. Late ordinary registration can complete an earlier death.
                        var dead = s_clientMobLifecycle.IsDead(entry.Generation, entry.NetId);
                        if (entry.Type.StartsWith(ShrineCell.Marker, StringComparison.Ordinal) &&
                            HandleShrineRegistrationLocked(ref entry, dead))
                            continue;
                        if (entry.Type.StartsWith('!') && HandleWorldRegistrationLocked(ref entry, dead))
                            continue;
                        if (s_earlyMobDeaths.Intercept(entry, dead, Environment.TickCount64) || dead)
                            continue;

                        if (TryGetTrackedMobBySyncIdLocked(entry.NetId, out var already) &&
                            already != null && !already.destroyed && MappingOwnsSyncIdLocked(already, entry.NetId))
                        {
                            // A promotion can change the signature between registry retries.
                            // Replacing an existing owner would leave an unbound, live copy.
                            if (DoesMobMatchStateType(already, entry.Type)) ApplySpawnTraits(already, entry);
                            continue;
                        }

                        // A summon never owns an unrelated level spawn, even on
                        // the exact same tile and with the same runtime class.
                        if (!entry.RequiresReplica && TryBindUnboundMobByTypeAndSpawnLocked(
                                entry.NetId,
                                entry.Type,
                                entry.X,
                                entry.Y,
                                entry.Elite,
                                reservedMobs: s_registryBindReservedScratch,
                                out var bound) &&
                            bound != null)
                        {
                            s_registryBindReservedScratch.Add(bound);
                            ApplySpawnTraits(bound, entry);
                            MobSyncTrace.LogBindSyncId(
                                "mobreg_bind",
                                entry.NetId,
                                entry.Type ?? string.Empty,
                                entry.X,
                                entry.Y);
                            continue;
                        }

                        // No local mob to bind. For level-bootstrap mobs this means the packet was
                        // early and a later resync repairs it, but for a host runtime spawn (malaise
                        // wave, summon, elite replacement) the mob simply does not exist here and
                        // never will. Build the replica so the second player can see and fight it.
                        //
                        // Duplicate guard: if an UNBOUND same-type candidate still sits near this
                        // entry, a later MOBREG burst can bind it — spawning a replica now would
                        // double the enemy on this client. Defer instead.
                        if (!entry.RequiresReplica && HasUnboundSameTypeCandidateNearLocked(entry.NetId, entry.Type, entry.X, entry.Y, entry.Elite))
                        {
                            MobSyncTrace.LogBindSyncId(
                                "mobreg_defer_unbound_candidate",
                                entry.NetId,
                                entry.Type ?? string.Empty,
                                entry.X,
                                entry.Y);
                            continue;
                        }

                        var spawned = TryCreateClientMobReplica(entry.NetId, entry.Type, entry.X, entry.Y);
                        if (spawned != null)
                        {
                            MobToId[spawned] = entry.NetId;
                            IdToMob[entry.NetId] = spawned;
                            s_unboundSpawnPositions.Remove(spawned);
                            if (FindTrackedMobIndexLocked(spawned) < 0)
                            {
                                trackedMobs.Add(spawned);
                                trackedMobIndices[spawned] = trackedMobs.Count - 1;
                            }
                            s_registryBindReservedScratch.Add(spawned);
                            ApplySpawnTraits(spawned, entry);

                            MobSyncTrace.LogBindSyncId(
                                "mobreg_spawn",
                                entry.NetId,
                                entry.Type ?? string.Empty,
                                entry.X,
                                entry.Y);
                            Tools.GameTrace.Event("mob", "client spawned replica netId={NetId} type={Type} x={X:F0} y={Y:F0}", entry.NetId, entry.Type, entry.X, entry.Y);
                        }
                    }
                    s_registryBindReservedScratch.Clear();
                    ResolveEarlyMobDeathsLocked();
                    // Parents can follow their children within a registry burst.
                    foreach (var entry in entries)
                        if (entry.SummonerId > 0 && entry.Generation == s_levelIdentityToken)
                            LinkSummonLocked(entry);
                }
                ReconcileInitialSpawns(entries);
            }
            finally
            {
                NetNode.ReleaseConsumedList(entries);
            }
        }

        private static readonly HashSet<Mob> s_registryBindReservedScratch = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// True when an unbound, type-matching tracked mob sits within the registry bind radius of
        /// (x,y) — i.e. a future MOBREG bind can still claim this entry without a replica spawn.
        /// </summary>
        private static bool HasUnboundSameTypeCandidateNearLocked(int netId, string? type, double x, double y, bool elite)
        {
            if (string.IsNullOrWhiteSpace(type) || !double.IsFinite(x) || !double.IsFinite(y))
                return false;

            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || s_registryBindReservedScratch.Contains(mob))
                    continue;
                if (MobToId.ContainsKey(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, type) || !HasRegisteredRoomLocked(netId, mob) ||
                    (!elite && IsInitialElite(mob)))
                    continue;

                try
                {
                    var dx = GetWorldX(mob) - x;
                    var dy = GetWorldY(mob) - y;
                    if (dx * dx + dy * dy <= maxDistanceSq)
                        return true;
                }
                catch
                {
                }
            }

            return false;
        }

        /// <summary>
        /// One-shot bind for an unbound local mob: matching type + nearest spawn within distance.
        /// Never steals a healthy NetId mapping from another living mob.
        /// </summary>
        private static bool TryBindUnboundMobByTypeAndSpawnLocked(
            int netId,
            string? type,
            double x,
            double y,
            bool elite,
            HashSet<Mob>? reservedMobs,
            out Mob? bound)
        {
            bound = null;
            if (netId <= 0 || string.IsNullOrWhiteSpace(type))
                return false;
            if (!double.IsFinite(x) || !double.IsFinite(y))
                return false;
            bound = BindLighthouseServantLocked(netId, type, reservedMobs);
            if (bound != null) return true;

            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            QuantizeWorldPositionToCells(x, y, out var entryCx, out var entryCy);
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            Mob? best = null;
            var bestCellExact = false;
            var secondBestCellExact = false;
            var candidateCount = 0;

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || (reservedMobs != null && reservedMobs.Contains(mob)))
                    continue;
                if (!IsStateRebindCandidateLocked(mob))
                    continue;
                // A regular registration must neither consume a key guardian
                // nor turn a locally rolled elite into an ordinary monster.
                if (!DoesMobMatchStateType(mob, type) || !HasRegisteredRoomLocked(netId, mob) ||
                    (!elite && IsInitialElite(mob)))
                    continue;

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - x;
                    dy = GetWorldY(mob) - y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq > maxDistanceSq)
                    continue;

                GetMobWorldCells(mob, out var mobCx, out var mobCy);
                var cellExact = mobCx == entryCx && mobCy == entryCy;

                // Same-cell spawns with distinct host ids are separate enemies.
                if (MobToId.ContainsKey(mob))
                    continue;

                candidateCount++;
                var prefer = best == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (best != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    best = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (best == null)
                return false;

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact)
            {
                var gap = Math.Sqrt(secondBestDistanceSq) - Math.Sqrt(bestDistanceSq);
                // Registry batch binds pass a reservation set: identical-position same-type
                // candidates (group spawns like Flies) are interchangeable, and the reservation
                // guarantees each local mob is consumed by at most one NetId in the batch. The
                // ambiguity gap check would otherwise permanently refuse both entries.
                if (reservedMobs == null && !IsBossRelatedEntity(type) && gap < ClientStateRebindMinimumGapPx)
                    return false;
            }

            TryRebindTrackedMobSyncIdLocked(best, netId);
            bound = best;
            return true;
        }
    }
}

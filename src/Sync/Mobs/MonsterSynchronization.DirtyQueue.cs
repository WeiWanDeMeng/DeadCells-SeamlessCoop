using System;
using System.Collections.Generic;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using dc;
using dc.en;
using dc.hl.types;
using SeamlessCoop.Mobs.Bosses;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private static PortableCore.MobResyncCursor s_catchUpCursor;

        [Flags]
        private enum HostMobDirtyFlags
        {
            None = 0,
            Move = 1 << 0,
            State = 1 << 1,
            ForceState = 1 << 2
        }

        [Flags]
        private enum ClientMobDirtyFlags
        {
            None = 0,
            Draw = 1 << 0,
            Affect = 1 << 1,
            ForceDraw = 1 << 2,
            ForceAffect = 1 << 3
        }

        private readonly struct HostMobObservedState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly string MobType;
            public readonly string StatePayload;
            public readonly bool VisibleForSync;
            public readonly double StatePayloadFrame;
            // The managed registration the state was observed from. Mob.type and the runtime class
            // are immutable for a mob instance, so while the same registration keeps the syncId we
            // reuse the previous MobType instead of rebuilding the signature every frame.
            public readonly Mob MobRef;

            public HostMobObservedState(
                double x,
                double y,
                int dir,
                int life,
                int maxLife,
                string animPayload,
                string mobType,
                string statePayload,
                bool visibleForSync,
                double statePayloadFrame,
                Mob mobRef)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                MobType = mobType ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
                VisibleForSync = visibleForSync;
                StatePayloadFrame = statePayloadFrame;
                MobRef = mobRef;
            }
        }

        private readonly struct ClientDrawObservedState
        {
            public readonly bool IsOutOfGame;
            public readonly bool IsOnScreen;

            public ClientDrawObservedState(bool isOutOfGame, bool isOnScreen)
            {
                IsOutOfGame = isOutOfGame;
                IsOnScreen = isOnScreen;
            }
        }

        private static readonly Dictionary<int, HostMobObservedState> hostObservedMobStatesBySyncId = new();
        private static readonly HashSet<int> hostStatePayloadDirtySyncIds = new();
        private static readonly Dictionary<int, HostMobDirtyFlags> hostDirtyFlagsBySyncId = new();
        private static readonly Queue<int> hostDirtyMobQueue = new();
        private static readonly HashSet<int> hostDirtyQueuedSyncIds = new();
        private static readonly MobSendPacing s_hostSendPacing = new();
        private static readonly Dictionary<int, ClientDrawObservedState> clientObservedDrawStateBySyncId = new();
        private static readonly Dictionary<int, double> clientDrawHeartbeatFrameBySyncId = new();
        private static readonly Dictionary<int, ClientMobDirtyFlags> clientDirtyFlagsBySyncId = new();
        private static readonly Queue<int> clientDirtyMobQueue = new();
        private static readonly HashSet<int> clientDirtyQueuedSyncIds = new();

        private static void ObserveHostMobForDirtyQueue(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            // Phase 16 relevance-before-observation gate. When no connected client has registered
            // interest in this mob (MOBDRAW IsOutOfGame=false), skip the snapshot build and dirty
            // detection entirely: O(1) lock + TryGetValue + Count, no allocations, no per-client
            // enumeration. Interest is re-established by TryApplyHostDrawRequestLocked, which
            // re-opens the set AND enqueues State|ForceState on the same frame, so the client still
            // receives a current authoritative state (the existing re-interest mechanism - no second
            // resync added). SetHostClientInterestLocked invalidates the observed/last-sent caches
            // when the last interested client leaves, so that ForceState rebuild is guaranteed fresh.
            //
            // Lifecycle and repair traffic deliberately bypasses this gate: MOBREG/MOBUNREG go
            // through the registry flush, MOBDIE goes through Hook_Mob_onDie/SendMobDie, and every
            // forced repair (boss phase, stall recovery, remote activation, rebind) enqueues dirty
            // directly via QueueHostMobDirty/EnqueueHostMobDirtyLocked. The periodic resync
            // scheduler (FlushHostPriorityResync) also iterates all tracked mobs unconditionally,
            // which is what bootstraps a freshly connecting client before it can send any MOBDRAW.
            if (!IsMobClientVisibleForSync(syncId))
                return;

            double x;
            double y;
            int dir;
            int life;
            int maxLife;
            try
            {
                x = GetWorldX(mob);
                y = GetWorldY(mob);
                dir = NormalizeDir(mob.dir);
                life = mob.life;
                maxLife = mob.maxLife;
            }
            catch
            {
                return;
            }

            var visibleForSync = IsMobOnScreenForSync(mob);
            var observationFrame = GetCurrentFrame(mob);

            // Skip heavy state-payload builds for idle off-screen mobs. Anim still rebuilds whenever
            // the mob is visible so in-place attack cycles keep syncing. PrisonCourtyard (~100
            // tracked) previously built BOTH payloads every postUpdate — main-thread stall, idle CPU.
            HostMobObservedState previous;
            var hasPrevious = false;
            var payloadDirty = false;
            lock (Sync)
            {
                hasPrevious = hostObservedMobStatesBySyncId.TryGetValue(syncId, out previous);
                // Eye exposure can change with neither HP nor affects changing.
                payloadDirty = mob is dc.en.mob.boss.giant.Eye || hostStatePayloadDirtySyncIds.Contains(syncId);
            }

            var needsAnim = visibleForSync;
            var needsStatePayload = true;
            var lifeChanged = false;
            var visibilityChanged = false;
            var moveChanged = false;
            if (hasPrevious)
            {
                // Only crossings of the surface change the contact area.
                // Observe them even when only a guest is near the tentacle.
                if (mob is dc.en.mob.SewerTtcl or dc.en.mob.boss.BeholderTtcl &&
                    EnemyStage.TryRead(previous.StatePayload, out var stage) && stage.Extra != TentacleRoute(mob))
                    payloadDirty = true;
                lifeChanged = life != previous.Life || maxLife != previous.MaxLife;
                visibilityChanged = visibleForSync != previous.VisibleForSync;
                moveChanged = visibleForSync && (
                    !previous.VisibleForSync ||
                    !IsApproximatelyEqual(previous.X, x, MobStatePositionEpsilon) ||
                    !IsApproximatelyEqual(previous.Y, y, MobStatePositionEpsilon) ||
                    previous.Dir != dir);

                var refreshDue = observationFrame - previous.StatePayloadFrame >= HostStatePayloadRefreshIntervalFrames;
                // Affect hooks mark the payload immediately. Otherwise visible metadata is rebuilt
                // on a short cadence instead of once per mob per frame. Off-screen unchanged mobs
                // continue to reuse the cached payload until the reliable resync path covers them.
                needsStatePayload = payloadDirty || lifeChanged || visibilityChanged ||
                                    (visibleForSync && refreshDue);

                if (!visibleForSync && !lifeChanged && !visibilityChanged && !moveChanged && !payloadDirty)
                    needsStatePayload = false;
            }

            var animPayload = needsAnim ? BuildAnimPayload(mob) : string.Empty;
            // BuildMobStateTypeSignature allocates (type string + runtime-class FullName + joined
            // string) and runs per tracked host mob per frame. The previous signature can only be
            // stale when a different mob took over the syncId, so reuse it while the same managed
            // registration owns the slot and only rebuild for first observation / rebind.
            var mobType = hasPrevious &&
                          !string.IsNullOrEmpty(previous.MobType) &&
                          ReferenceEquals(previous.MobRef, mob)
                ? previous.MobType
                : BuildMobStateTypeSignature(mob);
            var statePayload = needsStatePayload
                ? BuildHostMobStatePayload(mob)
                : (hasPrevious ? previous.StatePayload : string.Empty);
            MobSyncTrace.RecordHostObservation(visibleForSync, needsAnim, needsStatePayload);

            lock (Sync)
            {
                var flags = HostMobDirtyFlags.None;
                if (!hostObservedMobStatesBySyncId.TryGetValue(syncId, out previous))
                {
                    if (!needsStatePayload)
                        statePayload = BuildHostMobStatePayload(mob);
                    flags = HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState;
                }
                else
                {
                    if (life != previous.Life || maxLife != previous.MaxLife)
                        flags |= HostMobDirtyFlags.State;

                    if (!string.Equals(previous.MobType, mobType, StringComparison.Ordinal) ||
                        (needsStatePayload &&
                         !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal)))
                        flags |= HostMobDirtyFlags.State;

                    if (visibleForSync)
                    {
                        var snapshotMoveChanged =
                            !previous.VisibleForSync ||
                            !IsApproximatelyEqual(previous.X, x, MobStatePositionEpsilon) ||
                            !IsApproximatelyEqual(previous.Y, y, MobStatePositionEpsilon) ||
                            previous.Dir != dir ||
                            !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);

                        if (snapshotMoveChanged)
                            flags |= previous.VisibleForSync ? HostMobDirtyFlags.Move : HostMobDirtyFlags.ForceState;
                    }
                    else if (previous.VisibleForSync)
                    {
                        flags |= HostMobDirtyFlags.State;
                    }
                }

                hostObservedMobStatesBySyncId[syncId] = new HostMobObservedState(
                    x,
                    y,
                    dir,
                    life,
                    maxLife,
                    animPayload,
                    mobType,
                    statePayload,
                    visibleForSync,
                    needsStatePayload ? observationFrame : previous.StatePayloadFrame,
                    mob);

                if (needsStatePayload)
                    hostStatePayloadDirtySyncIds.Remove(syncId);

                if (flags != HostMobDirtyFlags.None)
                    EnqueueHostMobDirtyLocked(syncId, flags);
            }
        }

        private static void ObserveClientMobForDirtyQueue(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            bool isOutOfGame;
            bool isOnScreen;
            try
            {
                isOutOfGame = mob.isOutOfGame || !IsInHeroRoom(mob);
                isOnScreen = !isOutOfGame && mob.isOnScreen;
            }
            catch
            {
                return;
            }

            lock (Sync)
            {
                var current = new ClientDrawObservedState(isOutOfGame, isOnScreen);
                var frame = GetCurrentFrame(mob);
                if (!clientObservedDrawStateBySyncId.TryGetValue(syncId, out var previous))
                {
                    clientObservedDrawStateBySyncId[syncId] = current;
                    clientDrawHeartbeatFrameBySyncId[syncId] = frame;
                    EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
                    return;
                }

                clientObservedDrawStateBySyncId[syncId] = current;
                if (previous.IsOutOfGame != current.IsOutOfGame || previous.IsOnScreen != current.IsOnScreen)
                {
                    clientDrawHeartbeatFrameBySyncId[syncId] = frame;
                    EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.Draw);
                    return;
                }

                // Re-assert visibility after registry rebuilds or a staggered level load.
                if (!current.IsOutOfGame)
                {
                    clientDrawHeartbeatFrameBySyncId.TryGetValue(syncId, out var lastBeatFrame);
                    if (frame - lastBeatFrame >= ClientDrawHeartbeatIntervalFrames)
                    {
                        clientDrawHeartbeatFrameBySyncId[syncId] = frame;
                        EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.ForceDraw);
                    }
                }
            }
        }

        private static void QueueInitialMobSync(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return;

            var net = LobbySession.NetRef;
            if (IsHost(net))
            {
                // The registry burst is armed at NetId allocation or level rebuild.
                QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                return;
            }

            if (IsClient(net))
                QueueClientMobDirty(mob, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.Affect | ClientMobDirtyFlags.ForceDraw | ClientMobDirtyFlags.ForceAffect);
        }

        private static void QueueHostMobDirty(Mob mob, HostMobDirtyFlags flags)
        {
            if (mob == null || flags == HostMobDirtyFlags.None)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            lock (Sync)
            {
                EnqueueHostMobDirtyLocked(syncId, flags);
            }
        }

        private static void QueueClientMobDirty(Mob mob, ClientMobDirtyFlags flags)
        {
            if (mob == null || flags == ClientMobDirtyFlags.None)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            lock (Sync)
            {
                EnqueueClientMobDirtyLocked(syncId, flags);
            }
        }

        private static void EnqueueHostMobDirtyLocked(int syncId, HostMobDirtyFlags flags)
        {
            if (syncId < 0 || flags == HostMobDirtyFlags.None)
                return;

            if (hostDirtyFlagsBySyncId.TryGetValue(syncId, out var existing))
                hostDirtyFlagsBySyncId[syncId] = existing | flags;
            else
                hostDirtyFlagsBySyncId[syncId] = flags;

            if (hostDirtyQueuedSyncIds.Add(syncId))
                hostDirtyMobQueue.Enqueue(syncId);
        }

        private static void EnqueueClientMobDirtyLocked(int syncId, ClientMobDirtyFlags flags)
        {
            if (syncId < 0 || flags == ClientMobDirtyFlags.None)
                return;

            if (clientDirtyFlagsBySyncId.TryGetValue(syncId, out var existing))
                clientDirtyFlagsBySyncId[syncId] = existing | flags;
            else
                clientDirtyFlagsBySyncId[syncId] = flags;

            if (clientDirtyQueuedSyncIds.Add(syncId))
                clientDirtyMobQueue.Enqueue(syncId);
        }

        private static bool TryDequeuePendingHostDirtyMob(out Mob? mob, out int syncId, out HostMobDirtyFlags flags)
        {
            while (true)
            {
                syncId = -1;
                flags = HostMobDirtyFlags.None;
                mob = null;

                // Single lock acquisition: flags removal and mob resolution used to happen under
                // two separate locks, which let a concurrent RemoveTrackedMobLocked slip between
                // them and silently drop the pending update (only the 8-frame keyframe healed it).
                lock (Sync)
                {
                    if (hostDirtyMobQueue.Count <= 0)
                        return false;

                    syncId = hostDirtyMobQueue.Dequeue();
                    hostDirtyQueuedSyncIds.Remove(syncId);
                    if (!hostDirtyFlagsBySyncId.TryGetValue(syncId, out flags))
                        continue;

                    hostDirtyFlagsBySyncId.Remove(syncId);
                    mob = ResolveMobBySyncIdLocked(syncId);
                }

                if (mob != null)
                    return true;
            }
        }

        private static bool TryDequeuePendingClientDirtyMob(out Mob? mob, out int syncId, out ClientMobDirtyFlags flags)
        {
            while (true)
            {
                syncId = -1;
                flags = ClientMobDirtyFlags.None;
                mob = null;

                lock (Sync)
                {
                    if (clientDirtyMobQueue.Count <= 0)
                        return false;

                    syncId = clientDirtyMobQueue.Dequeue();
                    clientDirtyQueuedSyncIds.Remove(syncId);
                    if (!clientDirtyFlagsBySyncId.TryGetValue(syncId, out flags))
                        continue;

                    clientDirtyFlagsBySyncId.Remove(syncId);
                    mob = ResolveMobBySyncIdLocked(syncId);
                }

                if (mob != null)
                    return true;
            }
        }


        private static void FlushHostDirtyMobQueue(NetNode net)
        {
            if (IsSyncQuiescedForTransition())
                return;

            if (!IsHost(net))
                return;

            s_batchSnapshotsScratch.Clear();
            s_moveSnapshotsScratch.Clear();
            var stateBytes = GetWireLineBaseBytes("MOBSTATE|");
            var moveBytes = GetWireLineBaseBytes("MOBMOVE|");

            // Process only the entries that existed when this frame's flush began. A move that is
            // not due yet is intentionally re-queued for a later frame. The old unbounded while
            // loop immediately dequeued that same re-queued id again, which could spin on the game
            // thread for mid-range/dormant mobs and make vanilla AI look frozen under real play.
            int entriesToProcess;
            lock (Sync)
                entriesToProcess = hostDirtyMobQueue.Count;

            for (var processed = 0; processed < entriesToProcess; processed++)
            {
                if (!TryDequeuePendingHostDirtyMob(out var mob, out var syncId, out var flags))
                    break;
                if (mob == null)
                    continue;
                if (!TryBuildHostDirtySnapshotForQueue(mob, syncId, flags, out var sendState, out var stateSnapshot, out var moveSnapshot))
                    continue;

                if (sendState)
                {
                    var entryBytes = EstimateMobStateWireBytes(stateSnapshot, s_batchSnapshotsScratch.Count);
                    if (s_batchSnapshotsScratch.Count > 0 && stateBytes + entryBytes > MobWirePacketByteBudget)
                    {
                        TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                        s_batchSnapshotsScratch.Clear();
                        stateBytes = GetWireLineBaseBytes("MOBSTATE|");
                    }

                    RecordHostMobSendFrame(syncId, (flags & HostMobDirtyFlags.ForceState) != 0);
                    s_batchSnapshotsScratch.Add(stateSnapshot);
                    stateBytes += entryBytes;
                    continue;
                }

                var moveEntryBytes = EstimateMobMoveWireBytes(moveSnapshot, s_moveSnapshotsScratch.Count);
                if (s_moveSnapshotsScratch.Count > 0 && moveBytes + moveEntryBytes > MobWirePacketByteBudget)
                {
                    TrySendHostMovesBatchAsync(net, s_moveSnapshotsScratch);
                    s_moveSnapshotsScratch.Clear();
                    moveBytes = GetWireLineBaseBytes("MOBMOVE|");
                }

                RecordHostMobSendFrame(syncId);
                s_moveSnapshotsScratch.Add(moveSnapshot);
                moveBytes += moveEntryBytes;
            }

            if (s_batchSnapshotsScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                s_batchSnapshotsScratch.Clear();
            }

            if (s_moveSnapshotsScratch.Count > 0)
            {
                TrySendHostMovesBatchAsync(net, s_moveSnapshotsScratch);
                s_moveSnapshotsScratch.Clear();
            }
        }

        private static void TrySendHostStatesBatchAsync(NetNode net, List<NetNode.MobStateSnapshot> batch)
        {
            MobSyncTrace.LogSendStatesBatch("host", batch);
            try
            {
                // Test build: keep host authority packets on the game/network frame path instead
                // of scheduling background sends. It removes one source of stale old-level packets
                // racing with level disposal/rebuild while keeping the existing wire protocol.
                net.SendMobStates(batch);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobSync] host state batch send failed");
            }
        }

        private static void TrySendHostMovesBatchAsync(NetNode net, List<NetNode.MobMoveSnapshot> batch)
        {
            MobSyncTrace.LogSendMovesBatch("host", batch);
            try
            {
                net.SendMobMoves(batch);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobSync] host move batch send failed");
            }
        }

        private static void RecordHostMobSendFrame(int syncId, bool full = false)
        {
            lock (Sync)
            {
                s_hostSendPacing.Sent(syncId, GetCurrentFrame(null), full);
            }
        }

        private static double GetHostMobMoveInterval(HostMobSyncPriority priority, Mob mob)
        {
            return priority switch
            {
                HostMobSyncPriority.Active => MobSendPacing.ActiveMoveFrames(BossSyncHelpers.IsBossMob(mob)),
                HostMobSyncPriority.MidRange => 3.0,
                HostMobSyncPriority.Dormant => 10.0,
                _ => 1.0
            };
        }

        private static bool TryBuildHostDirtySnapshotForQueue(
            Mob mob,
            int syncId,
            HostMobDirtyFlags flags,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null || syncId < 0 || flags == HostMobDirtyFlags.None)
                return false;

            var forceState = (flags & HostMobDirtyFlags.ForceState) != 0;
            var wantsState = forceState || (flags & HostMobDirtyFlags.State) != 0;
            var wantsMove = (flags & HostMobDirtyFlags.Move) != 0;
            if (!wantsState && !wantsMove)
                return false;

            if (!wantsState && !IsMobOnScreenForSync(mob))
                return false;

            return TryBuildHostMobDeltaSnapshot(
                mob,
                syncId,
                forceFullState: forceState,
                out sendStateSnapshot,
                out stateSnapshot,
                out moveSnapshot);
        }


        /// <summary>
        /// Single priority resync scheduler: bosses first, then active/visible mobs, then budgeted
        /// catch-up for the rest. Replaces the old boss-2f / active-6f / full-30f triple flush.
        /// </summary>
        private static void FlushHostPriorityResync(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var frame = GetCurrentFrame(null);
            var sendBoss = false;
            var sendActive = false;
            var sendCatchUp = false;
            var bootstrapping = false;
            lock (Sync)
            {
                if (s_lastHostBossReliableKeyframeToken != identityToken)
                {
                    s_lastHostBossReliableKeyframeToken = identityToken;
                    s_lastHostBossReliableKeyframeFrame = -99999.0;
                }

                if (s_lastHostActiveReliableKeyframeToken != identityToken)
                {
                    s_lastHostActiveReliableKeyframeToken = identityToken;
                    s_lastHostActiveReliableKeyframeFrame = -99999.0;
                }

                if (s_lastHostAuthoritativeFullResyncToken != identityToken)
                {
                    s_catchUpCursor = default;
                    s_lastHostAuthoritativeFullResyncToken = identityToken;
                    s_lastHostAuthoritativeFullResyncFrame = -99999.0;
                    s_hostAuthoritativeBootstrapResyncsRemaining = trackedMobs.Count > 0
                        ? HostAuthoritativeBootstrapResyncCount
                        : 0;
                }

                if (frame - s_lastHostBossReliableKeyframeFrame >= HostBossReliableKeyframeIntervalFrames)
                {
                    s_lastHostBossReliableKeyframeFrame = frame;
                    sendBoss = true;
                }

                if (frame - s_lastHostActiveReliableKeyframeFrame >= HostActiveReliableKeyframeIntervalFrames)
                {
                    s_lastHostActiveReliableKeyframeFrame = frame;
                    sendActive = true;
                }

                var catchUpInterval = s_hostAuthoritativeBootstrapResyncsRemaining > 0
                    ? HostAuthoritativeBootstrapResyncIntervalFrames
                    : HostAuthoritativeFullResyncIntervalFrames;
                if (frame - s_lastHostAuthoritativeFullResyncFrame >= catchUpInterval)
                {
                    s_lastHostAuthoritativeFullResyncFrame = frame;
                    bootstrapping = s_hostAuthoritativeBootstrapResyncsRemaining > 0;
                    if (bootstrapping)
                        s_hostAuthoritativeBootstrapResyncsRemaining--;
                    sendCatchUp = true;
                }

                if (!sendBoss && !sendActive && !sendCatchUp)
                    return;

                s_batchMobsScratch.Clear();
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob != null)
                        s_batchMobsScratch.Add(mob);
                }
            }

            if (s_batchMobsScratch.Count == 0)
                return;

            // Pass 1: bosses
            if (sendBoss)
                FlushHostPriorityResyncPass(net, preferBoss: true, preferActive: false, includeAll: false, bootstrap: false);

            // Pass 2: active/visible non-boss
            if (sendActive)
                FlushHostPriorityResyncPass(net, preferBoss: false, preferActive: true, includeAll: false, bootstrap: false);

            // Pass 3: budgeted catch-up for remaining tracked mobs
            if (sendCatchUp)
            {
                FlushHostPriorityResyncPass(net, preferBoss: false, preferActive: false, includeAll: true, bootstrap: bootstrapping);
            }

            s_batchMobsScratch.Clear();
        }

        private static void FlushHostPriorityResyncPass(
            NetNode net,
            bool preferBoss,
            bool preferActive,
            bool includeAll,
            bool bootstrap)
        {
            s_batchSnapshotsScratch.Clear();
            var stateBytes = GetWireLineBaseBytes("MOBSTATE|");
            var sent = 0;

            var count = s_batchMobsScratch.Count;
            var frame = GetCurrentFrame(null);
            var budget = HostPriorityResyncCatchUpBudgetPerFlush;
            if (bootstrap)
                budget = System.Math.Max(budget, (count + HostAuthoritativeBootstrapResyncCount - 1) / HostAuthoritativeBootstrapResyncCount);
            var cursor = includeAll ? s_catchUpCursor : default;
            cursor.Begin(count, includeAll ? budget : count);
            while (cursor.TryVisit(count, sent, out var i))
            {
                var mob = s_batchMobsScratch[i];
                if (mob == null)
                    continue;

                if (!TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                    continue;

                // Steady-state catch-up is repair traffic for mobs clients actually track. A mob
                // with no registered client interest is already skipped by the dirty queue
                // (Phase 16 relevance gate); force-rebuilding its full state payload here was
                // the dominant HostFlush cost (~35ms median per catch-up with 80+ tracked mobs)
                // for packets nobody consumes. Bootstrap bursts stay ungated so a freshly
                // connected client is covered before it can send any MOBDRAW.
                if (includeAll && !bootstrap && !IsMobClientVisibleForSync(syncId))
                    continue;

                var isBoss = BossSyncHelpers.IsBossMob(mob);
                if (preferBoss && !isBoss)
                    continue;
                lock (Sync)
                {
                    if (!s_hostSendPacing.NeedsKeyframe(syncId, frame, includeAll && !bootstrap))
                        continue;
                }

                var priority = GetHostMobSyncPriority(mob);
                if (preferActive)
                {
                    if (isBoss)
                        continue;
                    if (priority != HostMobSyncPriority.Active)
                        continue;
                }
                else if (!preferBoss && !includeAll)
                {
                    continue;
                }

                if (!TryBuildHostMobDeltaSnapshot(
                        mob,
                        syncId,
                        forceFullState: true,
                        out var sendState,
                        out var stateSnapshot,
                        out _,
                        priorityHint: priority) || !sendState)
                {
                    continue;
                }

                var entryBytes = EstimateMobStateWireBytes(stateSnapshot, s_batchSnapshotsScratch.Count);
                if (s_batchSnapshotsScratch.Count > 0 && stateBytes + entryBytes > MobWirePacketByteBudget)
                {
                    TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                    s_batchSnapshotsScratch.Clear();
                    stateBytes = GetWireLineBaseBytes("MOBSTATE|");
                }

                RecordHostMobSendFrame(syncId, full: true);
                s_batchSnapshotsScratch.Add(stateSnapshot);
                stateBytes += entryBytes;
                sent++;
            }
            if (includeAll) s_catchUpCursor = cursor;

            if (s_batchSnapshotsScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, s_batchSnapshotsScratch);
                s_batchSnapshotsScratch.Clear();
            }
        }

        private static int s_visibilityCursor;

        private static readonly List<(Mob Mob, ClientMobState State)> s_sleepingCorrections = new();

        // Sleeping actors get no postUpdate, including the frame on which they
        // disappear. Check a bounded slice for both missed departures and returns.
        private static void ReconcileSleepingClientMobs()
        {
            var hero = WorldSync.me;
            if (hero == null || hero.destroyed) return;
            var x = GetWorldX(hero);
            var y = GetWorldY(hero);
            s_sleepingCorrections.Clear();
            lock (Sync)
            {
                var count = trackedMobs.Count;
                var budget = System.Math.Min(count, 12);
                for (int i = 0; i < budget; i++)
                {
                    if (s_visibilityCursor >= count) s_visibilityCursor = 0;
                    var mob = trackedMobs[s_visibilityCursor++];
                    if (mob == null || !MobToId.TryGetValue(mob, out int id) || mob.destroyed)
                        continue;

                    var asleep = mob.isOutOfGame;
                    if (clientLastSentDrawStateBySyncId.TryGetValue(id, out var last) &&
                        !last.IsOutOfGame && (asleep || !IsInHeroRoom(mob)))
                    {
                        clientObservedDrawStateBySyncId[id] = new ClientDrawObservedState(true, false);
                        // Re-read visibility at flush time so a return to the room wins.
                        EnqueueClientMobDirtyLocked(id, ClientMobDirtyFlags.Draw);
                    }

                    // A pursuer can leave a sleeping copy at its spawn even
                    // while fighting another player. Use the latest accepted
                    // host sample before this copy can wake on the wrong floor.
                    if (!asleep || !clientMobTargets.TryGetValue(mob, out var target) ||
                        !IsInHeroRoom(mob) || !HasRegisteredRoomLocked(id, mob) ||
                        !clientMobHealth.TryGetValue(mob, out var hp) || hp.Life <= 0 ||
                        mob.life <= 0 || IsPendingReplicaDeath(mob) || BossSyncHelpers.IsBossMob(mob))
                        continue;

                    var age = GetCurrentFrame(mob) - target.ReceivedFrame;
                    if (age < 0 || age > 2 * HostAuthoritativeFullResyncIntervalFrames) continue;
                    var dx = GetWorldX(mob) - target.X;
                    var dy = GetWorldY(mob) - target.Y;
                    // Keep normal sub-cell drift cheap. Far from the hero,
                    // correct only material drift within the existing scan budget.
                    var near = System.Math.Abs(target.X - x) <= HostRemoteActivationRangeXPx &&
                               System.Math.Abs(target.Y - y) <= HostRemoteActivationRangeYPx;
                    var tolerance = near ? PixelsPerCase : 2 * PixelsPerCase;
                    if (dx * dx + dy * dy >= tolerance * tolerance)
                        s_sleepingCorrections.Add((mob, target));
                }
            }

            // Move outside the registry lock. Leave culling, drawing and AI to
            // vanilla so this never forces an unrelated off-screen mob active.
            foreach (var (mob, state) in s_sleepingCorrections)
            {
                if (mob.destroyed || !mob.isOutOfGame || !IsInHeroRoom(mob)) continue;
                if (mob.hasGravity)
                    PlaceGravityReplica(mob, state, state.X, state.Y, out _);
                else
                    mob.setPosPixel(state.X, state.Y);
            }
            s_sleepingCorrections.Clear();
        }

        private static void FlushClientDirtyMobQueue(NetNode net)
        {
            if (IsSyncQuiescedForTransition())
                return;

            if (!IsClient(net))
                return;

            ReconcileSleepingClientMobs();
            s_drawsScratch.Clear();
            s_batchSnapshotsScratch.Clear();
            var drawBytes = GetWireLineBaseBytes("MOBDRAW|");
            var stateBytes = GetWireLineBaseBytes("MOBSTATE|");
            while (TryDequeuePendingClientDirtyMob(out var mob, out var syncId, out var flags))
            {
                if (mob == null)
                    continue;

                if ((flags & (ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw)) != 0 &&
                    TryBuildClientDrawUpdate(net, mob, syncId, flags, out var draw))
                {
                    var drawEntryBytes = EstimateMobDrawWireBytes(draw, s_drawsScratch.Count);
                    if (s_drawsScratch.Count > 0 && drawBytes + drawEntryBytes > MobWirePacketByteBudget)
                    {
                        MobSyncTrace.LogSendDrawBatch("client", s_drawsScratch);
                        net.SendMobDrawBatch(s_drawsScratch);
                        s_drawsScratch.Clear();
                        drawBytes = GetWireLineBaseBytes("MOBDRAW|");
                    }

                    s_drawsScratch.Add(draw);
                    drawBytes += drawEntryBytes;
                }

                if ((flags & (ClientMobDirtyFlags.Affect | ClientMobDirtyFlags.ForceAffect)) != 0 &&
                    TryBuildClientAffectStateUpdate(mob, syncId, flags, out var affectSnapshot))
                {
                    var affectEntryBytes = EstimateMobStateWireBytes(affectSnapshot, s_batchSnapshotsScratch.Count);
                    if (s_batchSnapshotsScratch.Count > 0 && stateBytes + affectEntryBytes > MobWirePacketByteBudget)
                    {
                        MobSyncTrace.LogSendStatesBatch("client", s_batchSnapshotsScratch);
                        net.SendMobStates(s_batchSnapshotsScratch);
                        s_batchSnapshotsScratch.Clear();
                        stateBytes = GetWireLineBaseBytes("MOBSTATE|");
                    }

                    s_batchSnapshotsScratch.Add(affectSnapshot);
                    stateBytes += affectEntryBytes;
                }
            }

            if (s_drawsScratch.Count > 0)
            {
                MobSyncTrace.LogSendDrawBatch("client", s_drawsScratch);
                net.SendMobDrawBatch(s_drawsScratch);
                s_drawsScratch.Clear();
            }

            if (s_batchSnapshotsScratch.Count > 0)
            {
                MobSyncTrace.LogSendStatesBatch("client", s_batchSnapshotsScratch);
                net.SendMobStates(s_batchSnapshotsScratch);
                s_batchSnapshotsScratch.Clear();
            }
        }

        private static bool TryBuildClientDrawUpdate(
            NetNode net,
            Mob mob,
            int syncId,
            ClientMobDirtyFlags flags,
            out NetNode.MobDraw draw)
        {
            draw = default;
            if (mob == null || syncId < 0 || net == null || net.id <= 0)
                return false;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            bool isOutOfGame;
            bool isOnScreen;
            try
            {
                isOutOfGame = mob.isOutOfGame || !IsInHeroRoom(mob);
                isOnScreen = !isOutOfGame && mob.isOnScreen;
            }
            catch
            {
                return false;
            }

            var forceDraw = (flags & ClientMobDirtyFlags.ForceDraw) != 0;
            lock (Sync)
            {
                if (!forceDraw &&
                    clientLastSentDrawStateBySyncId.TryGetValue(syncId, out var lastDraw) &&
                    lastDraw.IsOutOfGame == isOutOfGame &&
                    lastDraw.IsOnScreen == isOnScreen)
                {
                    return false;
                }

                clientLastSentDrawStateBySyncId[syncId] = new ClientDrawSentState(isOutOfGame, isOnScreen);
            }

            draw = new NetNode.MobDraw(net.id, syncId, isOutOfGame, isOnScreen, identityToken);
            return true;
        }

        private static bool TryBuildClientAffectStateUpdate(
            Mob mob,
            int syncId,
            ClientMobDirtyFlags flags,
            out NetNode.MobStateSnapshot snapshot)
        {
            snapshot = default;
            if (mob == null || syncId < 0)
                return false;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            var payload = BuildMobAffectPresencePayload(mob);
            var forceAffect = (flags & ClientMobDirtyFlags.ForceAffect) != 0;
            lock (Sync)
            {
                if (!forceAffect &&
                    clientLastSentAffectPayloadBySyncId.TryGetValue(syncId, out var lastPayload) &&
                    string.Equals(lastPayload, payload, StringComparison.Ordinal))
                {
                    return false;
                }

                clientLastSentAffectPayloadBySyncId[syncId] = payload;
            }

            snapshot = new NetNode.MobStateSnapshot(
                syncId,
                0.0,
                0.0,
                0,
                0,
                0,
                string.Empty,
                string.Empty,
                EncodeStatePayloadForWire(payload),
                identityToken);
            return true;
        }

        private void Hook_Entity_setAffectS_MobSync(
            Hook_Entity.orig_setAffectS orig,
            Entity self,
            int id,
            double sec,
            Ref<double> ignoreResist,
            bool? allowResist)
        {
            if (self is Mob kicked && (id is WallImpact or PanImpact || IsLandingEffect(id)))
            {
                if (Ghost.KingWeaponSupport.IsInKingContext || Ghost.WeaponCamera.InRemoteImpact) return;
                if (id == StunOnLand && CaptureLaunch(kicked)) return;
                if (id is WallImpact or PanImpact && CaptureKickPower(kicked, id, ignoreResist)) return;
            }
            // Pylons and Protectors refresh this every tick. An independent local
            // refresh after a host removal would make the target immune again.
            if (id == ShieldAffect && ShieldSourceDepth > 0 && suppressClientAffectDirtyDepth == 0 &&
                self is Mob target && IsClient(LobbySession.NetRef) && IsSyncMob(target) &&
                !IsLocalEncounter(target)) return;
            orig(self, id, sec, ignoreResist, allowResist);
            if (self is Mob pushed && WorldSession is { IsHost: true })
            {
                if (IsLandingEffect(id)) RecordCollision(pushed, id, 0);
                else if (id is WallImpact or PanImpact && !ignoreResist.IsNull && ignoreResist.Value > 0)
                    RecordCollision(pushed, id, ignoreResist.Value);
            }
            TryMarkMobAffectDirty(self);
        }

        private void Hook_Entity_addTimeToAffect_MobSync(
            Hook_Entity.orig_addTimeToAffect orig,
            Entity self,
            virtual_a_t_uniqId_val_ affect,
            double frames)
        {
            orig(self, affect, frames);
            TryMarkMobAffectDirty(self);
        }

        private void Hook_Entity_removeAffects_MobSync(
            Hook_Entity.orig_removeAffects orig,
            Entity self,
            virtual_a_t_uniqId_val_ list)
        {
            orig(self, list);
            TryMarkMobAffectDirty(self);
        }

        private void Hook_Entity_removeAllAffects_MobSync(
            Hook_Entity.orig_removeAllAffects orig,
            Entity self,
            int list)
        {
            orig(self, list);
            TryMarkMobAffectDirty(self);
        }

        private static void TryMarkMobAffectDirty(Entity? entity)
        {
            if (entity is not Mob mob || !IsSyncMob(mob))
                return;

            var net = LobbySession.NetRef;
            if (IsHost(net))
            {
                if (TryGetMobSyncId(mob, out var syncId) && syncId > 0)
                {
                    lock (Sync)
                        hostStatePayloadDirtySyncIds.Add(syncId);
                }

                QueueHostMobDirty(mob, HostMobDirtyFlags.State);
                return;
            }

            if (IsClient(net))
            {
                if (System.Threading.Volatile.Read(ref suppressClientAffectDirtyDepth) > 0)
                    return;

                QueueClientMobDirty(mob, ClientMobDirtyFlags.Affect);
            }
        }

        private static void ClearQueuedDirtyStateLocked()
        {
            s_catchUpCursor = default;
            hostObservedMobStatesBySyncId.Clear();
            hostStatePayloadDirtySyncIds.Clear();
            s_hostBossPartWatch.Clear();
            hostDirtyFlagsBySyncId.Clear();
            hostDirtyQueuedSyncIds.Clear();
            s_hostSendPacing.Clear();
            while (hostDirtyMobQueue.Count > 0)
                hostDirtyMobQueue.Dequeue();

            s_visibilityCursor = 0;
            s_sleepingCorrections.Clear();
            clientObservedDrawStateBySyncId.Clear();
            clientDrawHeartbeatFrameBySyncId.Clear();
            clientDirtyFlagsBySyncId.Clear();
            clientDirtyQueuedSyncIds.Clear();
            while (clientDirtyMobQueue.Count > 0)
                clientDirtyMobQueue.Dequeue();
        }

        private static int GetWireLineBaseBytes(string prefix)
        {
            return prefix.Length + 1;
        }

        private static int EstimateMobStateWireBytes(NetNode.MobStateSnapshot snapshot, int currentCount)
        {
            return (currentCount > 0 ? 1 : 0) +
                   GetInvariantWireLength(snapshot.Index) + 1 +
                   GetInvariantWireLength(snapshot.X) + 1 +
                   GetInvariantWireLength(snapshot.Y) + 1 +
                   GetInvariantWireLength(snapshot.Dir) + 1 +
                   GetInvariantWireLength(snapshot.Life) + 1 +
                   GetInvariantWireLength(snapshot.MaxLife) + 1 +
                   GetInvariantWireLength(snapshot.Generation) + 1 +
                   GetUtf8WireLength(snapshot.AnimPayload) + 1 +
                   GetUtf8WireLength(snapshot.Type) + 1 +
                   GetUtf8WireLength(snapshot.StatePayload);
        }

        private static int EstimateMobMoveWireBytes(NetNode.MobMoveSnapshot snapshot, int currentCount)
        {
            return (currentCount > 0 ? 1 : 0) +
                   GetInvariantWireLength(snapshot.Index) + 1 +
                   GetInvariantWireLength(snapshot.X) + 1 +
                   GetInvariantWireLength(snapshot.Y) + 1 +
                   GetInvariantWireLength(snapshot.Dir) + 1 +
                   GetInvariantWireLength(snapshot.Generation) + 1 +
                   GetUtf8WireLength(snapshot.AnimPayload);
        }

        private static int EstimateMobDrawWireBytes(NetNode.MobDraw draw, int currentCount)
        {
            return (currentCount > 0 ? 1 : 0) +
                   GetInvariantWireLength(draw.UserId) + 1 +
                   GetInvariantWireLength(draw.MobIndex) + 1 +
                   1 + 1 +
                   1 +
                   GetInvariantWireLength(draw.Generation);
        }

        private static int GetUtf8WireLength(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return 0;

            // Payloads are wire-encoded ASCII except for URI-escaped type/anim tokens, whose
            // non-ASCII bytes are already percent-encoded (3 chars each). UTF8.GetByteCount walked
            // every string of every snapshot on every flush; a char count is within a byte of the
            // truth for escaped payloads, and the byte budget is a soft batching limit, not a
            // correctness constraint. Strings with raw non-ASCII (should not occur post-escape)
            // get the same small underestimate the old estimator's fallback tolerated.
            return value.Length;
        }

        private static int GetInvariantWireLength(int value)
        {
            Span<byte> buffer = stackalloc byte[16];
            return Utf8Formatter.TryFormat(value, buffer, out var written) ? written : value.ToString(CultureInfo.InvariantCulture).Length;
        }

        private static int GetInvariantWireLength(double value)
        {
            Span<byte> buffer = stackalloc byte[32];
            return Utf8Formatter.TryFormat(value, buffer, out var written) ? written : value.ToString(CultureInfo.InvariantCulture).Length;
        }
    }
}

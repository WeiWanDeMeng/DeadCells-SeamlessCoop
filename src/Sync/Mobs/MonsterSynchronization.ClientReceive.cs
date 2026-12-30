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
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {

        private static void ConsumeIncomingHostMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return;

            try
            {
                MobSyncTrace.LogRecvStates("hostStatesFromHost", states);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobStates(states);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private static void ConsumeIncomingHostMobMoves(NetNode net)
        {
            if (!net.TryConsumeMobMoves(out var moves))
                return;

            try
            {
                MobSyncTrace.LogRecvMoves("hostMovesFromHost", moves);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobMoves(moves);
            }
            finally
            {
                NetNode.ReleaseConsumedList(moves);
            }
        }

        private static void ConsumeIncomingClientMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return;

            try
            {
                MobSyncTrace.LogRecvStates("clientAffectFromClient", states);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingClientMobStatesOnHost(states);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private static void ApplyIncomingClientMobStatesOnHost(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            s_clientAffectAppliesScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                // Queues append chunked packets. Process newest-to-oldest and accept one state
                // per sync id so a delayed older chunk cannot overwrite the latest affect state.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (state.Index <= 0)
                        continue;
                    if (!s_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;

                    if (RequestRetiredMobDeathLocked(state.Index, state.Generation)) continue;
                    var mob = ResolveMobBySyncIdLocked(state.Index);
                    if (mob == null)
                        continue;
                    if (string.IsNullOrEmpty(state.StatePayload))
                        continue;

                    s_clientAffectAppliesScratch.Add(new PendingClientAffectApply(state.Index, mob, state.StatePayload));
                }
            }

            LogRejectedPacketGeneration("clientStateOnHost", rejectedCount, rejectedGeneration);
            s_latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < s_clientAffectAppliesScratch.Count; i++)
            {
                var entry = s_clientAffectAppliesScratch[i];
                ApplyClientReportedAffectStateOnHost(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            s_clientAffectAppliesScratch.Clear();
        }

        private static void ApplyClientReportedAffectStateOnHost(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;
            if (BossSyncHelpers.IsBossMob(mob))
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var payload))
                return;

            lock (Sync)
            {
                if (hostLastAppliedClientAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, payload, StringComparison.Ordinal))
                {
                    return;
                }

                hostLastAppliedClientAffectPayloadBySyncId[mobSyncId] = payload;
            }

            // Client status reports are not authoritative over the host's complete affect list.
            // Track only affects that this client path actually created, so an empty/different client
            // payload cannot prune native elite phase, invulnerability, stun or mutation state.
            ApplyClientOwnedAffectPayloadOnHost(mobSyncId, mob, payload);
        }

        private static void ApplyClientOwnedAffectPayloadOnHost(int mobSyncId, Mob mob, string payload)
        {
            if (mob == null || mob.destroyed || mobSyncId < 0)
                return;

            var desired = ParseAffectStatePayload(payload);
            HashSet<int>? previousOwned;
            lock (Sync)
            {
                hostClientOwnedAffectIdsByMob.TryGetValue(mob, out previousOwned);
            }

            // The common path is an unchanged or empty owned-affect set. Avoid copying two
            // HashSets for every client state packet; the dictionary value is replaced, never
            // mutated in place, so it is safe to inspect it outside the lock.
            if (previousOwned == null || previousOwned.Count == 0)
                return;

            HashSet<int>? nextOwned = null;
            foreach (var affectId in previousOwned)
            {
                if (desired.Contains(affectId))
                    continue;

                nextOwned ??= new HashSet<int>(previousOwned);
                try
                {
                    mob.removeAllAffects(affectId);
                    nextOwned.Remove(affectId);
                }
                catch
                {
                    // Keep ownership if removal failed so a later state can retry safely.
                }
            }

            // No differences means no dictionary write and no allocation.
            if (nextOwned == null)
                return;

            // Do not create new host affects from client presence reports. Client combat prediction
            // previously called setAffectS(..., 99999) here and permanently froze mobs after hits
            // during charge/attack (both peers). Host already applies damage via MOBHIT.

            lock (Sync)
            {
                if (nextOwned.Count > 0)
                    hostClientOwnedAffectIdsByMob[mob] = nextOwned;
                else
                    hostClientOwnedAffectIdsByMob.Remove(mob);
            }
        }

        private static readonly Dictionary<int, MobBatchMetadata> s_batchMetadata = new();

        private static bool ShouldAcceptHostPositionFrameLocked(int syncId, double incomingFrame, bool forceWhenUntimed)
        {
            if (syncId < 0)
                return false;

            if (!double.IsFinite(incomingFrame) || incomingFrame <= 0.0)
            {
                if (forceWhenUntimed || !clientLastAcceptedHostPositionFrameBySyncId.ContainsKey(syncId))
                    return true;
                return false;
            }

            if (clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out var lastFrame) &&
                incomingFrame + 0.001 < lastFrame)
            {
                return false;
            }

            if (!clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out lastFrame) || incomingFrame > lastFrame)
                clientLastAcceptedHostPositionFrameBySyncId[syncId] = incomingFrame;
            return true;
        }

        private static void ApplyIncomingHostMobStates(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            s_hostStateAppliesScratch.Clear();
            s_usedTrackedMobsScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();

                // Recover omitted metadata within this map generation, retaining its own timestamp.
                s_batchMetadata.Clear();
                for (int i = 0; i < states.Count; i++)
                {
                    var metadataState = states[i];
                    if (metadataState.Generation != s_levelIdentityToken) continue;
                    if (!string.IsNullOrWhiteSpace(metadataState.Type))
                        hostMobTypeBySyncId[metadataState.Index] = metadataState.Type;
                    if (!string.IsNullOrEmpty(metadataState.AnimPayload) || !string.IsNullOrEmpty(metadataState.StatePayload))
                    {
                        s_batchMetadata.TryGetValue(metadataState.Index, out var previous);
                        s_batchMetadata[metadataState.Index] = previous.Include(metadataState);
                    }
                }

                // Incoming state packets are accumulated across wire chunks. Newest snapshot for
                // each sync id wins; this prevents stale HP/position data and 0-HP ghost regressions.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (state.Index <= 0 || s_clientMobLifecycle.IsDead(state.Generation, state.Index) ||
                        !s_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;
                    if (s_waitingWorldHealth.Hold(state)) continue;

                    s_batchMetadata.TryGetValue(state.Index, out var metadata);
                    hostMobTypeBySyncId.TryGetValue(state.Index, out var cachedType);
                    state = metadata.Complete(state, cachedType);
                    var mob = ResolveTrackedMobForIncomingStateLocked(state, s_usedTrackedMobsScratch);
                    if (mob == null)
                    {
                        s_diagMissingSyncPackets++;
                        LogFocusSyncLifecycleLocked(state.Index, "STATE_DROP", "resolve_null");
                        continue;
                    }
                    LogFocusSyncLifecycleLocked(state.Index, "STATE_APPLY", $"life={state.Life}");
                    clientMobHealth.TryGetValue(mob, out var priorHealth);
                    var health = clientMobHealth[mob] = priorHealth.WithState(state);
                    if (health.Life > 0)
                        s_clientMobLifecycle.MarkActive(state.Generation, state.Index);

                    s_usedTrackedMobsScratch.Add(mob);
                    var incomingDir = NormalizeDir(state.Dir);
                    clientAuthoritativeStateSeenSyncIds.Add(state.Index);

                    var hasPreviousTarget = clientMobTargets.TryGetValue(mob, out var previousTarget);
                    var positionFresh = ShouldAcceptHostPositionFrameLocked(
                        state.Index,
                        state.Time,
                        forceWhenUntimed: !hasPreviousTarget || state.Life <= 0);
                    s_hostStateAppliesScratch.Add(new PendingHostStateApply(
                        state.Index,
                        mob,
                        health.Life,
                        health.MaxLife,
                        positionFresh ? incomingDir : 0,
                        state.StatePayload));
                    var animation = previousTarget.Animation.Merge(metadata.Animation);
                    var hasExplicitStatePayload = TryDecodeStatePayloadFromWire(state.StatePayload, out var mergedStatePayload);
                    if (hasPreviousTarget && !hasExplicitStatePayload)
                        mergedStatePayload = previousTarget.StatePayload;

                    // A later unreliable position may arrive before this reliable packet.
                    // Preserve that position without discarding HP, affects or phase data.
                    if (!positionFresh && hasPreviousTarget)
                    {
                        if (animation != previousTarget.Animation || mergedStatePayload != previousTarget.StatePayload)
                            clientMobTargets[mob] = previousTarget with { Animation = animation, StatePayload = mergedStatePayload };
                        continue;
                    }

                    // See ApplyIncomingHostMobMoves: the horizontal snap flag must not persist
                    // across packets or interpolation dies after the first teleport. Vertical
                    // snap stays latched only while no horizontal teleport is also in flight.
                    var forcePositionSnap =
                        ShouldForceClientMobPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.AnimPayload,
                            state.Time,
                            state.Dx);
                    var forceVerticalPositionSnap =
                        (hasPreviousTarget && previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                        ShouldForceClientMobVerticalPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.AnimPayload,
                            state.Dy);

                    clientMobTargets[mob] = new ClientMobState(
                        state.X,
                        state.Y,
                        incomingDir,
                        animation,
                        mergedStatePayload,
                        state.Time,
                        state.Dx,
                        state.Dy,
                        GetCurrentFrame(mob),
                        forcePositionSnap,
                        forceVerticalPositionSnap);
                }
            }

            LogRejectedPacketGeneration("hostStateOnClient", rejectedCount, rejectedGeneration);

            s_usedTrackedMobsScratch.Clear();
            s_latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < s_hostStateAppliesScratch.Count; i++)
            {
                var entry = s_hostStateAppliesScratch[i];
                if (entry.Dir != 0)
                {
                    try { entry.Mob.dir = entry.Dir; } catch { }
                }
                if (entry.Life > 0)
                {
                    ApplyAmbush(entry.Mob, entry.StatePayload);
                    ApplyEnemyStage(entry.Mob, entry.StatePayload);
                }
                ApplyAuthoritativeLifeState(entry.Mob, entry.Life, entry.MaxLife);
                if (!IsPendingReplicaDeath(entry.Mob))
                    ApplyAuthoritativeAffectState(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            s_hostStateAppliesScratch.Clear();
        }

        private static void ApplyIncomingHostMobMoves(IReadOnlyList<NetNode.MobMoveSnapshot> moves)
        {
            if (moves == null || moves.Count == 0)
                return;

            s_latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();

                for (int i = moves.Count - 1; i >= 0; i--)
                {
                    var move = moves[i];
                    if (!ShouldAcceptPacketGenerationLocked(move.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (s_clientMobLifecycle.IsDead(move.Generation, move.Index) || !s_latestPacketSyncIdsScratch.Add(move.Index))
                        continue;

                    var mob = ResolveTrackedMobBySyncIdLocked(move.Index);
                    if (mob == null &&
                        TryRecoverTombstonedSyncIdLocked(move.Index, null, move.X, move.Y, out var moveRecovered) &&
                        moveRecovered != null)
                    {
                        mob = moveRecovered;
                    }
                    if (mob == null)
                    {
                        s_diagMissingSyncPackets++;
                        LogFocusSyncLifecycleLocked(move.Index, "MOVE_DROP", "resolve_null");
                        continue;
                    }
                    if (clientMobTargets.TryGetValue(mob, out var previousTarget))
                    {
                        var animation = previousTarget.Animation.Merge(move.Animation);
                        if (!ShouldAcceptHostPositionFrameLocked(move.Index, move.Time, forceWhenUntimed: false))
                        {
                            // A delayed pose may still be current. Keep the newer motion intact.
                            if (animation != previousTarget.Animation)
                                clientMobTargets[mob] = previousTarget with { Animation = animation };
                            continue;
                        }
                        var snapAnimation = move.Animation.Time == move.Time ? move.AnimPayload : string.Empty;

                        // ForcePositionSnap must describe THIS packet's discontinuity only.
                        // Carrying the previous flag forward (|=) pinned the mob to hard-snap on
                        // every subsequent frame after one teleport — permanently killing
                        // interpolation and making high-BC blink enemies stutter for the rest of
                        // the fight. The vertical flag is still latched (a fall-through recovery
                        // must persist until the mob is grounded), but the horizontal snap is
                        // recomputed fresh each packet.
                        var forcePositionSnap =
                            ShouldForceClientMobPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                snapAnimation,
                                move.Time,
                                move.Dx);
                        var forceVerticalPositionSnap =
                            (previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                            ShouldForceClientMobVerticalPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                snapAnimation,
                                move.Dy);

                        clientMobTargets[mob] = new ClientMobState(
                            move.X,
                            move.Y,
                            NormalizeDir(move.Dir),
                            animation,
                            previousTarget.StatePayload,
                            move.Time,
                            move.Dx,
                            move.Dy,
                            GetCurrentFrame(mob),
                            forcePositionSnap,
                            forceVerticalPositionSnap);
                    }
                }
            }

            LogRejectedPacketGeneration("hostMoveOnClient", rejectedCount, rejectedGeneration);
            s_latestPacketSyncIdsScratch.Clear();
        }

        private static bool ShouldForceClientMobPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            string? animPayload,
            double frame,
            double hostDx)
        {
            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            if (!ShouldTreatMobMoveAsTeleport(sourceX, sourceY, targetX, targetY, animPayload)) return false;
            var gapX = targetX - sourceX;
            var gapY = targetY - sourceY;
            if (!hasPreviousTarget || IsTeleportLikeAnimPayload(animPayload) || BossSyncHelpers.IsBossMob(mob) ||
                gapX * gapX + gapY * gapY >= ClientTeleportUnlabelledMagnitudeSnapDistancePx * ClientTeleportUnlabelledMagnitudeSnapDistancePx)
                return true;

            // A replica still catching up can be four tiles behind even if
            // the host only walked a few pixels since its previous sample.
            // Compare host positions and clocks, never accumulated render lag.
            return ShouldTreatMobMoveAsTeleport(previousTarget.X, previousTarget.Y, targetX, targetY, animPayload) &&
                !MobPlacement.MatchesTravel(targetX - previousTarget.X, frame - previousTarget.Time,
                    previousTarget.Dx, hostDx);
        }

        private static bool ShouldForceClientMobVerticalPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            string? animPayload,
            double hostDy)
        {
            // Never vertically relocate a mob on the same packet that created/repaired its mapping.
            // Wait for an established target first so a distant same-type fallback cannot be placed
            // below the wrong floor.
            if (!hasPreviousTarget || !IsTeleportLikeAnimPayload(animPayload))
                return false;

            var hostVelocityYPx = ToPredictionPixelsPerFrame(hostDy);
            if (!double.IsFinite(hostVelocityYPx) ||
                System.Math.Abs(hostVelocityYPx) > ClientTeleportVerticalSnapMaxHostVerticalSpeedPx)
            {
                return false;
            }

            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            // Even horizontal teleports may change the supporting platform. Resolve both axes.
            var horizontalDelta = System.Math.Abs(targetX - sourceX);
            var verticalDelta = System.Math.Abs(targetY - sourceY);
            return verticalDelta >= ClientTeleportVerticalSnapMinimumDeltaPx ||
                   horizontalDelta >= ClientTeleportAnimSnapDistancePx;
        }

        private static bool TryGetClientMobSnapSource(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            out double sourceX,
            out double sourceY)
        {
            sourceX = 0.0;
            sourceY = 0.0;
            if (mob == null || !double.IsFinite(targetX) || !double.IsFinite(targetY))
                return false;

            if (hasPreviousTarget)
            {
                // Prefer the mob's ACTUAL rendered position as the teleport source. The last
                // target may not have been reached yet (grounded mobs converge over several
                // frames), so measuring from the target under-reports the real visual jump and
                // can miss a blink that happens mid-correction. Fall back to the previous target
                // only when the live position is unreadable.
                double liveX, liveY;
                try
                {
                    liveX = GetWorldX(mob);
                    liveY = GetWorldY(mob);
                }
                catch
                {
                    liveX = double.NaN;
                    liveY = double.NaN;
                }

                if (double.IsFinite(liveX) && double.IsFinite(liveY))
                {
                    // Use whichever source is FARTHER from the target, so neither a lagging
                    // render position nor a stale target can hide a genuine discontinuity.
                    var targetToPrevSq =
                        (previousTarget.X - targetX) * (previousTarget.X - targetX) +
                        (previousTarget.Y - targetY) * (previousTarget.Y - targetY);
                    var targetToLiveSq =
                        (liveX - targetX) * (liveX - targetX) +
                        (liveY - targetY) * (liveY - targetY);

                    if (targetToLiveSq >= targetToPrevSq)
                    {
                        sourceX = liveX;
                        sourceY = liveY;
                    }
                    else
                    {
                        sourceX = previousTarget.X;
                        sourceY = previousTarget.Y;
                    }
                }
                else
                {
                    sourceX = previousTarget.X;
                    sourceY = previousTarget.Y;
                }
            }
            else
            {
                try
                {
                    sourceX = GetWorldX(mob);
                    sourceY = GetWorldY(mob);
                }
                catch
                {
                    return false;
                }
            }

            return double.IsFinite(sourceX) && double.IsFinite(sourceY);
        }

        private static bool ShouldTreatMobMoveAsTeleport(
            double sourceX,
            double sourceY,
            double targetX,
            double targetY,
            string? animPayload)
        {
            if (!double.IsFinite(sourceX) || !double.IsFinite(sourceY) ||
                !double.IsFinite(targetX) || !double.IsFinite(targetY))
            {
                return false;
            }

            var dx = targetX - sourceX;
            var dy = targetY - sourceY;
            var absDx = System.Math.Abs(dx);
            var absDy = System.Math.Abs(dy);
            var distanceSq = dx * dx + dy * dy;

            if (IsTeleportLikeAnimPayload(animPayload))
            {
                return distanceSq >=
                       ClientTeleportAnimSnapDistancePx * ClientTeleportAnimSnapDistancePx;
            }

            // A large vertical delta by itself is usually a normal fall, drop attack, elevator
            // movement, or knock-back. Only classify an unlabelled discontinuity as a teleport when
            // it is strongly horizontal. This keeps gravity/collision vanilla and prevents the
            // client from being placed through a floor by a false teleport snap.
            if (absDx >= ClientTeleportHorizontalSnapDistancePx &&
                absDy <= ClientTeleportUnlabelledMaxVerticalDeltaPx &&
                absDx >= absDy * ClientTeleportHorizontalDominanceRatio)
            {
                return true;
            }

            // Magnitude backstop: an unlabelled jump this large in either axis cannot be ordinary
            // per-frame motion, so treat it as a teleport even without horizontal dominance. This
            // is what catches high-BC blink enemies that warp diagonally or straight up/down and
            // carry no teleport anim token. Flyers get the whole delta; gravity mobs keep their
            // safe-landing path (this only decides that a discontinuity occurred).
            return distanceSq >=
                   ClientTeleportUnlabelledMagnitudeSnapDistancePx * ClientTeleportUnlabelledMagnitudeSnapDistancePx;
        }

        private static bool IsTeleportLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("teleport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("warp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("blink", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsJumpLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("jump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("leap", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("pounce", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("hop", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void ApplyAuthoritativeAffectState(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;

            if (OwnsOutro(mob) || !TryDecodeStatePayloadFromWire(wirePayload, out var safePayload))
                return;

            // An unplayed snapshot must not fill the dedupe cache. The first
            // recovery frame after the local scene may contain identical data.
            if ((BossSyncHelpers.IsBossMob(mob) || mob is dc.en.mob.AmazonBase || GiantOwner(mob) != null) &&
                WorldSync.IsLocalBossIntroCineActive()) return;

            // Affects run vanilla calls (setAffectS etc.) on the mob; never do that on a mob
            // culled locally on a client (same .cx hazard class as culled deaths/attacks).
            // Checked BEFORE the dedupe cache so the payload re-applies once the mob wakes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob) && !IsInitializedArenaActor(mob))
                return;

            lock (Sync)
            {
                var sameMob = clientLastAppliedHostAffectMobBySyncId.TryGetValue(mobSyncId, out var lastMob) &&
                              ReferenceEquals(lastMob, mob);
                if (sameMob &&
                    clientLastAppliedHostAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal) &&
                    !ControlPreviews.TryGetValue(mob, out _) &&
                    !NetNode.MobControl.HasTimer(safePayload) &&
                    // A delayed flight callback can finish after the return snapshot.
                    !(mob is dc.en.mob.boss.DookuBeast { isOnBg: true } &&
                      safePayload.Contains(BeastForeground, StringComparison.Ordinal)))
                {
                    return;
                }

                clientLastAppliedHostAffectPayloadBySyncId[mobSyncId] = safePayload;
                clientLastAppliedHostAffectMobBySyncId[mobSyncId] = mob;
            }

            ApplyPylons(mobSyncId, mob, safePayload);
            RunWithSuppressedClientAffectDirty(() =>
            {
                if (BossSyncHelpers.IsBossMob(mob))
                {
                    BossStateSync.ApplyBossStateFromPayload(mob, safePayload);
                    ApplyBossCombatMarkers(mob, safePayload);
                    // A hidden but already active boss may not get preUpdate
                    // until it reaches the player's camera again.
                    if (mob is dc.en.mob.Boss replica && mob.isOutOfGame && IsInitializedArenaActor(mob))
                        AdvanceReplicaLevel(replica);
                    MarkClientBossPresentationLease(mob);
                    return;
                }

                ApplyExplicitAffectPayload(mob, safePayload);
                BossStateSync.ApplyBossStateFromPayload(mob, safePayload);
            });
        }

        private static void RunWithSuppressedClientAffectDirty(Action action)
        {
            if (action == null)
                return;

            suppressClientAffectDirtyDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressClientAffectDirtyDepth--;
            }
        }

        private static void ApplyExplicitAffectPayload(Mob mob, string payload)
        {
            if (mob == null || mob.destroyed)
                return;

            var desired = ParseAffectStatePayload(payload);
            int pending = PendingControl(mob, desired);
            PruneMissingSyncedAffects(mob, desired, pending);

            foreach (var affectId in desired)
                if (affectId != pending && !ApplyControlTime(mob, affectId, payload))
                    ApplySyncedAffectPresence(mob, affectId);
        }

        private static void PruneMissingSyncedAffects(Mob mob, HashSet<int> desired, int pending)
        {
            if (mob == null || mob.destroyed)
                return;

            List<int>? staleAffectIds = null;
            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return;

                for (int i = 0; i < affects.length; i++)
                {
                    if (IsPersonalAffect(i) || i == pending || desired.Contains(i))
                        continue;
                    if (TryGetDynLength(affects.getDyn(i)) <= 0)
                        continue;

                    staleAffectIds ??= new List<int>();
                    staleAffectIds.Add(i);
                }
            }
            catch
            {
                return;
            }

            if (staleAffectIds == null)
                return;

            for (int i = 0; i < staleAffectIds.Count; i++)
            {
                try
                {
                    var id = staleAffectIds[i];
                    // Preserve guest fire, bleeding, poison and shock. A guest's
                    // timed stacks report their own ticks via MOBHIT. The host's
                    // presence snapshot only describes the zero-damage marker
                    // created below, even if the two players hit the same mob.
                    if (NetNode.ElementalHit.Supports(id) && mob.getHighestAffectValue(id) > 0)
                    {
                        if (mob.getAffect(id, 0.0) is { } marker)
                            mob.removeAffects(marker);
                        continue;
                    }
                    mob.removeAllAffects(id);
                }
                catch
                {
                }
            }
        }

        private static void ApplySyncedAffectPresence(Mob mob, int affectId)
        {
            // Even a zero-power wall marker cancels velocity and bounces
            // the mob on contact. Replicate the host's resulting motion only.
            if (mob == null || mob.destroyed || affectId < 0 || affectId is WallImpact or PanImpact)
                return;

            var hadAffect = false;

            try
            {
                hadAffect = mob.hasAffect(affectId);
            }
            catch
            {
            }

            if (!hadAffect)
            {
                try
                {
                    mob.setAffectS(affectId, AuthoritativeAffectPresenceSeconds, HaxeProxy.Runtime.Ref<double>.Null, null);
                }
                catch
                {
                }
            }
        }

        private static HashSet<int> ParseAffectStatePayload(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return new HashSet<int>();

            // Do not retain unusually large/corrupt payloads. Normal affect signatures are short
            // and repeat frequently, making this cache much cheaper than Split + HashSet per packet.
            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (s_affectPayloadParseCache.TryGetValue(payload, out var cached))
                        return cached;
                }
            }

            var affects = new HashSet<int>();
            var decoded = payload;
            try { decoded = Uri.UnescapeDataString(decoded); } catch { }
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                var parts = decoded.Split('.', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    var token = parts[i]?.Trim();
                    if (string.IsNullOrWhiteSpace(token))
                        continue;

                    var idPart = token;
                    var separator = token.IndexOf(':');
                    if (separator > 0)
                        idPart = token[..separator];

                    if (int.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0 && !IsPersonalAffect(id))
                        affects.Add(id);
                }
            }

            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (!s_affectPayloadParseCache.ContainsKey(payload))
                    {
                        s_affectPayloadParseCache[payload] = affects;
                        s_affectPayloadParseCacheOrder.Enqueue(payload);
                        while (s_affectPayloadParseCacheOrder.Count > AffectPayloadParseCacheLimit)
                        {
                            var oldest = s_affectPayloadParseCacheOrder.Dequeue();
                            s_affectPayloadParseCache.Remove(oldest);
                        }
                    }
                }
            }

            return affects;
        }

        private static int TryGetDynLength(object? dynArray)
        {
            if (dynArray is not ArrayObj ao)
                return 0;

            try
            {
                return ao.length;
            }
            catch
            {
                return 0;
            }
        }

        private static void ConsumeIncomingHostMobAttacks(NetNode net)
        {
            // Quiesce check before dequeue so reliable attack events survive a level transition
            // instead of being drained and discarded (invisible attacks after doors).
            if (IsSyncQuiescedForTransition())
                return;

            if (!net.TryConsumeMobAttacks(out var attacks))
                return;

            try
            {
                MobSyncTrace.LogRecvAttacks("hostAttacksFromHost", attacks);
                ApplyIncomingHostMobAttacks(attacks);
            }
            finally
            {
                NetNode.ReleaseConsumedList(attacks);
            }
        }

        private static void ApplyIncomingHostMobAttacks(IReadOnlyList<NetNode.MobAttack> attacks)
        {
            if (attacks == null || attacks.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            for (int i = 0; i < attacks.Count; i++)
            {
                var attack = attacks[i];
                Mob? mob = null;
                lock (Sync)
                {
                    if (!ShouldAcceptPacketGenerationLocked(attack.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (s_clientMobLifecycle.IsDead(attack.Generation, attack.Index)) continue;
                    // Visual checkpoints only belong to a live, already prepared
                    // cast. They must never recreate a monster or queue an attack.
                    if (attack.SkillId == SpikePulse)
                    {
                        if (IdToMob.TryGetValue(attack.Index, out var caster) &&
                            SpikeWarnings.TryGetValue(caster, out var cast) && attack.Data is int pulse)
                            cast.Telegraph.Receive(pulse);
                        continue;
                    }
                    mob = ResolveCueTargetLocked(attack);
                    // Dormant client tombstone: the host is pushing an attack for a sync id whose
                    // local replica was removed without a confirmed death. Recreate it so the attack
                    // has a target to apply to instead of being buffered/dropped.
                    if (mob == null && attack.SkillId != EnemyWarning.Cue &&
                        TryRecoverTombstonedSyncIdLocked(attack.Index, attack.Type, attack.X, attack.Y, out var attackRecovered) &&
                        attackRecovered != null)
                    {
                        mob = attackRecovered;
                    }
                    // Phase 3: deterministically drop a replayed / out-of-order boss attack whose
                    // sequence was already applied for this stable identity. Pure check only — the
                    // high-water mark is advanced *after* the attack is actually queued below.
                    if (mob != null && IsReplayedBossAttackLocked(mob, attack.AttackSeq))
                        continue;
                }

                if (mob == null)
                {
                    QueuePendingClientBossAttack(attack);
                    Tools.GameTrace.Event("mob", "client attack buffered (unresolved) syncId={SyncId} skill={Skill}", attack.Index, attack.SkillId);
                    continue;
                }

                // Native boss attacks are not atomic: their projectiles, phase transitions, landing
                // motion, cleanup and dialogue often run for many later updates.  The client queue
                // guard still prevents the replica from choosing unrelated attacks, while the
                // presentation lease below lets the host-selected skill finish its vanilla lifecycle.
                TryQueueClientMobAttack(mob, attack);
                // Phase 3 fix: only now that the attack was dispatched to the client attack
                // processor is the sequence considered applied. An attack that was buffered (mob
                // unresolved) never reaches here, so a legitimate retry is not blocked.
                lock (Sync)
                {
                    MarkBossAttackAppliedLocked(mob, attack.AttackSeq);
                }
            }

            LogRejectedPacketGeneration("hostAttackOnClient", rejectedCount, rejectedGeneration);
        }

        /// <summary>
        /// Buffers an attack whose sync id did not resolve this frame so a later retry can still
        /// play it. Bosses need this across phase rebuilds; NORMAL mobs need it too — a runtime
        /// spawn whose MOBREG has not landed yet (or a mid-rebind wrapper churn) previously dropped
        /// the attack outright, which is the "mob never attacks on one client" symptom. The retry
        /// window is short (see ClientPendingBossAttackRetryFrames) and the cap evicts oldest, so
        /// non-boss buffering cannot starve bosses in practice.
        /// </summary>
        private static void QueuePendingClientBossAttack(NetNode.MobAttack attack)
        {
            lock (Sync)
            {
                if (clientPendingBossAttacks.Count >= ClientPendingBossAttackLimit)
                    clientPendingBossAttacks.RemoveAt(0);

                var lifetime = attack.SkillId == EnemyWarning.Cue ? EnemyWarning.RetryFrames : ClientPendingBossAttackRetryFrames;
                clientPendingBossAttacks.Add(new PendingClientBossAttack(attack, GetCurrentFrame(null) + lifetime));
            }
        }

        private static void RetryPendingClientBossAttacks()
        {
            s_resolvedClientBossAttacksScratch.Clear();
            var frame = GetCurrentFrame(null);

            lock (Sync)
            {
                for (var i = clientPendingBossAttacks.Count - 1; i >= 0; i--)
                {
                    var pending = clientPendingBossAttacks[i];
                    if (pending.Attack.Generation != s_levelIdentityToken ||
                        s_clientMobLifecycle.IsDead(pending.Attack.Generation, pending.Attack.Index) ||
                        frame > pending.ExpiresAtFrame)
                    {
                        clientPendingBossAttacks.RemoveAt(i);
                        continue;
                    }

                    var mob = ResolveCueTargetLocked(pending.Attack);
                    if (mob == null)
                        continue;

                    clientPendingBossAttacks.RemoveAt(i);
                    // Phase 3: a fresher packet may already have applied this (or a newer) sequence
                    // while it was buffered; drop the stale replay instead of double-firing. Pure
                    // check — the mark is advanced only after the attack is queued below.
                    if (IsReplayedBossAttackLocked(mob, pending.Attack.AttackSeq))
                        continue;
                    s_resolvedClientBossAttacksScratch.Add(new ResolvedClientBossAttack(mob, pending.Attack));
                }
            }

            // Reverse the scratch list because pending entries were removed newest-to-oldest.
            for (var i = s_resolvedClientBossAttacksScratch.Count - 1; i >= 0; i--)
            {
                var resolved = s_resolvedClientBossAttacksScratch[i];
                TryQueueClientMobAttack(resolved.Mob, resolved.Attack);
                // Phase 3 fix: sequence is applied only after the buffered attack was dispatched.
                lock (Sync)
                {
                    MarkBossAttackAppliedLocked(resolved.Mob, resolved.Attack.AttackSeq);
                }
            }

            s_resolvedClientBossAttacksScratch.Clear();
        }

        private static void ConsumeIncomingMobDraws(NetNode net)
        {
            if (!net.TryConsumeMobDraws(out var draws))
                return;

            try
            {
                MobSyncTrace.LogRecvDraws("clientDrawsFromClient", draws);
                if (IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingMobDraws(draws);
            }
            finally
            {
                NetNode.ReleaseConsumedList(draws);
            }
        }

        private static void ApplyIncomingMobDraws(IReadOnlyList<NetNode.MobDraw> draws)
        {
            if (draws == null || draws.Count == 0)
                return;

            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                PruneInvalidTrackedMobsLocked();
                for (int i = 0; i < draws.Count; i++)
                {
                    var draw = draws[i];
                    if (!ShouldAcceptPacketGenerationLocked(draw.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;

                    if (!draw.IsOutOfGame && RequestRetiredMobDeathLocked(draw.MobIndex, draw.Generation)) continue;
                    var mob = ResolveTrackedMobBySyncIdLocked(draw.MobIndex);
                    if (!draw.IsOutOfGame && mob is not { destroyed: false })
                        mob = RecoverMissingHostMobLocked(draw.MobIndex, draw.Generation);
                    if (mob == null)
                        continue;

                    if (!IsSyncMob(mob))
                        continue;

                    TryApplyHostDrawRequestLocked(mob, draw);
                }
            }

            LogRejectedPacketGeneration("clientDrawOnHost", rejectedCount, rejectedGeneration);
        }

        private static void TryApplyHostDrawRequestLocked(Mob mob, NetNode.MobDraw draw)
        {
            if (mob == null)
                return;

            if (TryGetMobSyncId(mob, out var drawSyncId) && drawSyncId >= 0)
            {
                SetHostClientInterestLocked(drawSyncId, draw.UserId, !draw.IsOutOfGame);
                if (!draw.IsOutOfGame)
                {
                    EnqueueHostMobDirtyLocked(drawSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    if (draw.IsOnScreen)
                        TryWakeMobForForcedSimulation(mob);
                }
            }
        }

        private static void TryQueueClientMobAttack(Mob mob, NetNode.MobAttack attack, bool afterWake = false)
        {
            var skillId = attack.SkillId;
            var data = attack.Data;
            int targetUserId = attack.TargetUserId;
            if (mob == null || mob.destroyed || mob.cd?.fastCheck == null ||
                IsPendingReplicaDeath(mob) || PlayingMushroomIntro(mob) ||
                OwnsOutro(mob) || clientCompletedAuthoritativeBossDeaths.Contains(mob) || string.IsNullOrWhiteSpace(skillId))
                return;

            if (skillId == EnemyWarning.Cue)
            {
                ReceiveAttackWarning(mob, attack);
                return;
            }
            if (skillId == ContactChange)
            {
                ReceiveContactChange(mob, attack);
                return;
            }
            if (skillId == BossPulse)
            {
                ReceiveBossPulse(mob, attack);
                return;
            }
            if (mob is dc.en.mob.boss.DookuBeast dragon && ReceiveBeastAttack(dragon, attack)) return;
            if (skillId == GiantRock)
            {
                if (mob is dc.en.mob.boss.Giant giant) ReceiveGiantRock(giant, attack);
                return;
            }
            if (skillId == KeeperSword)
            {
                if (mob is dc.en.mob.boss.TimeKeeper keeper) ReceiveKeeperSword(keeper, attack);
                return;
            }
            if (skillId == CollectorDrop)
            {
                if (mob is dc.en.mob.boss.Collector collector) ReceiveCollectorDrop(collector, attack);
                return;
            }
            if (mob is dc.en.mob.boss.KingsHand king && skillId.StartsWith(ThroneBanner, StringComparison.Ordinal))
            {
                ReceiveBanner(king, attack);
                return;
            }
            if (skillId is SporeLaunch or MushroomPlant or MushroomArm or MushroomToss)
            {
                if (mob is dc.en.mob.boss.GardenerBoss planter)
                {
                    if (skillId == SporeLaunch) ReceiveGardenerSpore(planter, attack);
                    else ReceiveFloorMushroom(planter, attack);
                }
                return;
            }
            if (skillId.StartsWith(PortableCore.EyeBurst.Prefix, StringComparison.Ordinal))
            {
                if (mob is dc.en.mob.boss.Beholder firing) ReceiveEyeBurst(firing, attack);
                return;
            }
            if (skillId == EyeVolleyStop)
            {
                if (mob is dc.en.mob.boss.Beholder eye && data == eye.bossLevel)
                    StopEyeVolley(eye);
                return;
            }
            if (skillId == GolemPull)
            {
                if (mob is dc.en.mob.Golem golem) ReceiveGolemPull(golem, targetUserId, data);
                return;
            }
            if (skillId == MushroomDropEvent)
            {
                if (mob is dc.en.mob.Pitcher pitcher) CancelMushroomThrow(pitcher, data);
                return;
            }
            if (mob is dc.en.mob.Pitcher thrower && !DecodeMushroomThrow(thrower, ref skillId)) return;
            if (mob is dc.en.mob.boss.death.Death reaper && ReceiveDeathCue(reaper, attack)) return;
            if (mob is dc.en.mob.boss.Dooku vampire && skillId.StartsWith(PortableCore.DraculaRow.Prefix, StringComparison.Ordinal))
            {
                ReceiveDraculaRow(vampire, attack);
                return;
            }
            if (mob is dc.en.mob.boss.Dooku dracula && SkipDraculaGrip(dracula, attack)) return;
            if (mob is dc.en.mob.boss.TimeKeeper clock && skillId == KeeperHookStart)
                BeginKeeperHook(clock, attack.AttackSeq);
            if (mob is dc.en.mob.boss.TimeKeeper clockSwing && skillId == KeeperStrike &&
                DeferKeeperSwing(clockSwing, attack)) return;
            if (skillId == ShieldEvent)
            {
                if (mob is dc.en.mob.Enforcer guard) ReceiveShieldState(guard, data);
                return;
            }
            if (skillId is WallEvent or CageEvent)
            {
                ReceiveEliteWall(mob, attack);
                return;
            }
            if (skillId == PillarEvent && mob is dc.en.mob.boss.DookuBeast beast)
            {
                ReplayBeastPillar(beast, data);
                return;
            }
            if (skillId == FocusEvent)
            {
                if (mob is dc.en.mob.boss.death.Death or dc.en.mob.boss.DookuBeast &&
                    CoopParty.IsPlayer(targetUserId))
                    ScriptTargets.GetOrCreateValue(mob).Seat = targetUserId;
                return;
            }
            if (mob is dc.en.mob.Boss { ready: false } && WorldSync.IsLocalBossIntroCineActive())
                return;

            if (mob is dc.en.mob.boss.Collector && skillId == StompRelease ||
                mob is dc.en.mob.Spiker && skillId == SpikeRelease ||
                mob is dc.en.mob.U28_VacuumCleaner && skillId == GorgerRelease)
                EndSpikeWarning(mob, attack.AttackSeq);
            if (ReceiveMovementOrAnchor(mob, attack, afterWake)) return;
            if (mob is dc.en.mob.boss.Beholder shooter && skillId == OldSkillExecutePacketPrefix + Spikes)
            {
                // Normal volleys fire their first row inside execute itself.
                if (!IsInitializedArenaActor(shooter) || shooter.isDying ||
                    !DoesLevelMatchCurrentIdentityLocked(shooter._level) || !ValidSkillOrigin(shooter, attack)) return;
                var origin = MobFoot.FromPixels(attack.X, attack.Y);
                shooter.setPosCase(origin.Cx, origin.Cy, origin.Xr, origin.Yr);
            }
            if (mob is dc.en.mob.boss.Collector stomper &&
                skillId is StompStart or StompRelease &&
                !AlignStomp(stomper, attack)) return;
            if (mob is dc.en.mob.Earthquaker or dc.en.mob.Stomper &&
                IsGroundStrike(mob, MovementAction(skillId)) &&
                (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ||
                 skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal)) &&
                CanReplayMovement(mob) && ValidSkillOrigin(mob, attack))
            {
                // A sub-pixel interpolation difference at a tile boundary
                // can add or lose a whole warning tile at the platform edge.
                var foot = MobFoot.FromPixels(attack.X, attack.Y);
                if (mob.cx != foot.Cx || mob.cy != foot.Cy)
                    mob.setPosCase(foot.Cx, foot.Cy, foot.Xr, foot.Yr);
            }
            if (mob is dc.en.mob.Fugitive lancer && !AlignFugitiveAttack(lancer, attack)) return;
            if (mob is dc.en.mob.AmazonBrutal blades) EndPreviousServantDash(blades, attack);
            if (mob is dc.en.mob.boss.Dooku or dc.en.mob.boss.DookuBeast &&
                !ApplyDraculaState(mob, skillId, ref data)) return;
            if (mob is dc.en.mob.boss.GardenerBoss gardener && !ApplyGardenerCast(gardener, attack, ref data)) return;
            if (mob is dc.en.mob.boss.giant.HandBase hand && IsGiantVolley(skillId))
            {
                // Every stage carries the key so even an isolated release can be replayed.
                if (!SelectGiantVolley(hand, data)) return;
                data = null;
            }
            if (mob is dc.en.mob.JavelinSnake snake && !AcceptJavelinCue(snake, attack)) return;
            if (mob is dc.en.mob.boss.Queen queen)
            {
                // Every local hit starts its own throw in the grab callback.
                if (IsQueenThrow(skillId) || skillId == OldSkillChargeCompletePacketPrefix + "grabHero" &&
                    WorldSync.IsLocalPlayerDowned()) return;
                RecordQueenCue(queen, skillId, attack.AttackSeq);
            }
            var intent = new ClientMobAttackIntent(skillId, attack.RequiresTargetInArea, data, targetUserId, attack.Dir)
                { ReleaseSequence = attack.AttackSeq };
            if (BossSyncHelpers.IsBossMob(mob))
            {
                MarkClientBossSkillCallbackLease(mob);
                // Force boss entity sync when attack starts to ensure projectiles/tentacles are in sync
                if (TryGetMobSyncId(mob, out var mobSyncId))
                    EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            }
            if (mob is dc.en.mob.boss.TimeKeeper timeKeeper && skillId == KeeperSmoke)
            {
                ReplayKeeperSmoke(timeKeeper, attack, intent);
                return;
            }
            if (mob is dc.en.mob.boss.MamaTick tick &&
                skillId is OldSkillPreparePacketPrefix + "change side" or OldSkillChargeCompletePacketPrefix + "change side" or
                    OldSkillPreparePacketPrefix + "change position" or OldSkillChargeCompletePacketPrefix + "change position")
            {
                // These are arena transitions. Their target can leave or go
                // down between the dive and emergence.
                if (!IsMobCulledLocally(tick) || IsInitializedArenaActor(tick))
                    WithClientNetworkAttackReplayContext(tick, () => ReplayTickShift(tick, attack));
                return;
            }
            if (mob is dc.en.mob.SewerTtcl or dc.en.mob.boss.BeholderTtcl &&
                skillId is OldSkillPreparePacketPrefix + "stroke" or OldSkillChargeCompletePacketPrefix + "stroke" &&
                CanReplayMovement(mob) && ValidSkillOrigin(mob, attack))
            {
                // A shortened interpolation step can skip the last cell
                // of a dash. Anchor the dirt warning and strike to one spot.
                EndTentacleSweep(mob);
                var foot = MobFoot.FromPixels(attack.X, attack.Y);
                mob.setPosCase(foot.Cx, foot.Cy, foot.Xr, foot.Yr);
            }
            WithClientNetworkAttackReplayContext(mob, () => ProcessClientMobAttackIntent(mob, intent));
            // A vanished target or room change can invalidate the release.
            // Successful throws have already detached the partner.
            if (mob is dc.en.mob.Pitcher launcher && skillId == MushroomRelease)
                CancelMushroomThrow(launcher, data);
        }

        private static void ProcessClientMobAttackIntent(Mob mob, ClientMobAttackIntent intent)
        {
            if (mob == null || string.IsNullOrWhiteSpace(intent.SkillId))
                return;

            var skillId = intent.SkillId;
            var traceRoute = ResolveClientAttackRouteForTrace(skillId);
            _ = TryGetMobSyncId(mob, out var traceSyncId);

            // Never replay remote mob attacks on mobs that are culled locally: contact/skill
            // replays run vanilla combat code on a never-initialized mob (same hazard class as
            // the culled-death .cx fatal). A locally-culled mob is far from the local hero, so
            // the replay is off-screen and its target is out of reach here anyway; position/life
            // still sync via state snapshots.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob) && !IsInitializedArenaActor(mob))
            {
                MobSyncTrace.LogClientAttackRoute("skipped_culled_" + traceRoute, traceSyncId, skillId);
                return;
            }

            if (ReceiveFlee(mob, skillId)) return;
            if (mob is dc.en.mob.boss.Queen queen && ReplayQueenCut(queen, intent)) return;

            // JavelinSnake teleports to its own spear. Only this exact pair of
            // cues can restore and validate the anchor before running vanilla.
            if (mob is dc.en.mob.JavelinSnake snake &&
                skillId is JavelinStart or JavelinRelease or JavelinLand or JavelinWarpStart or JavelinWarp)
            {
                if (!BindJavelin(snake, skillId, intent.Data)) return;
                intent = new ClientMobAttackIntent(skillId, intent.RequiresTargetInArea, null,
                    intent.TargetUserId, intent.AttackDir);
            }
            if (mob is dc.en.mob.SpikedSatyr satyr &&
                skillId is OldSkillPreparePacketPrefix + "turnBack" or OldSkillExecutePacketPrefix + "turnBack")
            {
                ReplaySatyrTurn(satyr, intent);
                return;
            }
            if (mob is dc.en.mob.Spiker spiker && skillId is SpikeStart or SpikeRelease)
            {
                ReplaySpikes(spiker, intent);
                return;
            }
            if (mob is dc.en.mob.U28_VacuumCleaner gorger && skillId is GorgerStart or GorgerRelease)
            {
                ReplayGorgerSpikes(gorger, intent);
                return;
            }
            if (TryReplayContactSkill(mob, intent)) return;
            if (TryReplayPlainCharge(mob, intent)) return;
            var action = OldSkillAction(skillId);
            if (mob is dc.en.mob.Spinner or dc.en.mob.CastleKnight && action == "spin" && !CanStartSpin(mob)) return;
            if (mob is dc.en.mob.Pitcher && action == "grabHardy") return;
            if (IsElectricSkill(action) && !EnsureElitePower(mob, action)) return;
            MobSyncTrace.LogClientAttackRoute(traceRoute, traceSyncId, skillId);

            if (string.Equals(skillId, ContactAttackPacketSkillId, StringComparison.Ordinal))
            {
                ProcessClientContactAttack(mob, intent);
                return;
            }

            if (skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillExecute(mob, skillId[OldSkillExecutePacketPrefix.Length..], intent);
                return;
            }

            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillPrepare(mob, skillId[OldSkillPreparePacketPrefix.Length..], intent);
                return;
            }

            if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientOldSkillExecute(mob, skillId[OldSkillChargeCompletePacketPrefix.Length..], intent);
                return;
            }

            if (skillId.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal))
            {
                ProcessClientNewSkillExecute(mob, skillId[NewSkillExecutePacketPrefix.Length..], intent);
                return;
            }

            ProcessClientOldSkillQueue(mob, intent);
        }

        private static string ResolveClientAttackRouteForTrace(string skillId)
        {
            if (string.Equals(skillId, ContactAttackPacketSkillId, StringComparison.Ordinal))
                return "contact";

            if (skillId.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal))
                return "oldSkillExecute";

            if (skillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
                return "oldSkillPrepare";

            if (skillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
                return "oldSkillChargeComplete";

            if (skillId.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal))
                return "newSkillExecute";

            return "oldSkillQueue";
        }

        private static void ProcessClientContactAttack(Mob mob, ClientMobAttackIntent intent)
        {
            TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
            TryWakeMobForForcedSimulation(mob);

            var target = ResolveClientAttackTargetEntity(mob, intent.TargetUserId);
            if (target == null)
                target = ResolveClientAttackTargetEntity(mob, 0);
            if (target == null || SkipHeroContact(target))
                return;

            RegisterClientNetworkAttackExecuted(mob);

            try
            {
                mob.contactAttack(target);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client contactAttack failed for mob");
            }
        }

        private static void ProcessClientOldSkillExecute(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            // Skill bodies read level state directly, and executing one against a detached or mid-transition
            // mob hard-throws inside native code. A Hashlink exception unwinding out of a
            // half-executed skill leaves VM state inconsistent - prime suspect for the stackless
            // 0xCFFFFFFF exits. Never replay into that state.
            if (mob == null || mob.destroyed || mob._level == null ||
                !IsInHeroRoom(mob) || !DoesLevelMatchCurrentIdentityLocked(mob._level))
                return;

            var replayKey = BuildMobStateTypeSignature(mob) + "|" + normalizedSkillId;
            lock (Sync)
            {
                // Self-healing blocklist: a (boss type, skill) pair that ever threw is never
                // replayed again this session. The anim payload still shows the attack visually;
                // only the crashing native re-execution stops.
                if (s_poisonedOldSkillReplays.Contains(replayKey))
                    return;
            }

            try
            {
                var skillId = normalizedSkillId.AsHaxeString();
                if (!mob.hasOldSkill(skillId))
                    return;

                if (mob is dc.en.mob.boss.TimeKeeper keeper && normalizedSkillId == "shuriken")
                {
                    ReplayShuriken(keeper, intent);
                    return;
                }
                var oldSkill = mob.getOldSkill(skillId) as OldMobSkill;
                if (oldSkill == null || !CanUseAttack(oldSkill, oldSkill.owner, mob))
                    return;

                bool hostRelease = WaitForHostRelease(mob, normalizedSkillId, oldSkill);
                if (!hostRelease && ShouldSkipClientOldSkillExecuteFromMarker(mob, normalizedSkillId))
                    return;

                if (TryGetChargingOldSkillId(mob, out var chargingOldSkillId))
                {
                    // Grabbing a wall also shakes loose rocks. This instant
                    // effect neither replaces nor interrupts the wall grab.
                    if (!string.Equals(chargingOldSkillId, normalizedSkillId, StringComparison.Ordinal) &&
                        !(mob is dc.en.mob.boss.DookuBeast && normalizedSkillId == "wallRocks" &&
                          chargingOldSkillId == "grabWall"))
                    {
                        // The host can interrupt its previous skill to grab.
                        // A stale replica wind-up must not swallow that release.
                        if (!(mob is dc.en.mob.boss.Queen && normalizedSkillId == "grabHero" ||
                              mob is dc.en.mob.Medusa && normalizedSkillId == "gorgonLook" ||
                              mob is dc.en.mob.boss.Dooku or dc.en.mob.boss.DookuBeast && normalizedSkillId == "grab")) return;
                        mob.getChargingOldSkill()?.interrupt();
                    }
                }

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (ResolveClientAttackTargetEntity(mob, intent.TargetUserId) == null)
                    TrySetClientMobAttackTarget(mob, 0, intent.AttackDir, forceRetarget: true);

                bool anchored = HasBeastAnchor(mob, normalizedSkillId);
                if (!anchored && !TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                    return;

                bool timerFinished = false;
                if (hostRelease)
                {
                    lock (Sync)
                        timerFinished = clientQueuedOldSkillMarkers.TryGetValue(mob, out var fired) && fired == normalizedSkillId;
                }
                int? nativeData = mob is dc.en.mob.boss.giant.HandBase && normalizedSkillId == "chargeSuper" ||
                                  mob is dc.en.mob.boss.KingsHand && IsThroneCast(normalizedSkillId) ||
                                  mob is dc.en.mob.boss.death.Death && normalizedSkillId == "scytheThrow" ||
                                  mob is dc.en.mob.AmazonSurvival && normalizedSkillId == "wreckingBallThrow"
                    ? null : intent.Data;
                if (!timerFinished && !IsGroundStrike(mob, normalizedSkillId) && !TryGetChargingOldSkillId(mob, out _))
                {
                    if (mob is dc.en.mob.Pitcher pitcher && normalizedSkillId == "throwHardy")
                    {
                        if (!TryPrepareMushroomThrow(pitcher, intent.Data)) return;
                    }
                    else if (normalizedSkillId == "rotor") PrepareRotor(oldSkill, intent.Data);
                    else if (IsLinkedWeapon(mob, normalizedSkillId)) PrepareWeaponReplay(oldSkill);
                    else if (anchored || UsesDirectPrepare(mob, normalizedSkillId) ||
                             !TryExecuteClientOldSkillNativeLike(oldSkill, nativeData))
                        oldSkill.prepare(nativeData);
                }

                // An instant prepare can remove the attacker or replace its
                // skills. Never forward the old callback to the replacement.
                if (!CanUseAttack(oldSkill, oldSkill.owner, mob)) return;
                if (mob is dc.en.mob.AmazonSurvival sister && normalizedSkillId == "wreckingBallThrow")
                    SetFlailAim(sister, intent.Data, intent.AttackDir, false);
                if (hostRelease)
                    ReplayHostRelease(mob, normalizedSkillId, oldSkill, intent.Data, intent.AttackDir, intent.ReleaseSequence);
                else
                {
                    TryInvokeOldSkillChargeComplete(oldSkill);
                    oldSkill.execute(null);
                }
                lock (Sync)
                {
                    clientQueuedOldSkillMarkers.Remove(mob);
                }
            }
            catch (Exception ex)
            {
                bool poisoned;
                int failures;
                lock (Sync)
                {
                    s_oldSkillReplayFailures.TryGetValue(replayKey, out failures);
                    failures++;
                    s_oldSkillReplayFailures[replayKey] = failures;
                    poisoned = failures >= OldSkillReplayPoisonThreshold;
                    if (poisoned)
                        s_poisonedOldSkillReplays.Add(replayKey);
                }

                if (poisoned)
                    Log.Warning(ex, "[MobsSync] Client oldSkill execute failed {Failures}x (replay poisoned for this session): {SkillId}", failures, normalizedSkillId);
                else
                    Log.Warning(ex, "[MobsSync] Client oldSkill execute failed ({Failures}/{Threshold}), will retry: {SkillId}", failures, OldSkillReplayPoisonThreshold, normalizedSkillId);
            }
        }

        private static readonly HashSet<string> s_poisonedOldSkillReplays = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> s_oldSkillReplayFailures = new(StringComparer.Ordinal);
        /// <summary>
        /// Failures allowed per (type, skill) before the replay is poisoned for the session. One
        /// transient failure (mob mid-transition, detached level) used to disable the attack
        /// permanently — that is the "attack became invisible" symptom. Repeated failures mean the
        /// native body genuinely crashes on replay and must stay blocked.
        /// </summary>
        private const int OldSkillReplayPoisonThreshold = 3;

        private static void ProcessClientOldSkillPrepare(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            try
            {
                if (!TryGetMobOldSkill(mob, normalizedSkillId, out var oldSkill))
                    return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                // A late previous release can leave the replica on cooldown
                // when the host has already started the next windup.
                if (mob is dc.en.mob.boss.TimeKeeper && normalizedSkillId is "hook" or "bigFront" ||
                    mob is dc.en.mob.boss.MamaTick && normalizedSkillId == "harvest")
                    oldSkill.resetCoolDown();
                if (mob is dc.en.mob.AmazonSurvival sister && normalizedSkillId == "wreckingBallThrow")
                {
                    oldSkill.resetCoolDown();
                    if (oldSkill.prepare(null))
                        SetFlailAim(sister, intent.Data, intent.AttackDir, true);
                    return;
                }
                if (mob is dc.en.mob.boss.TimeKeeper keeper && normalizedSkillId == "shuriken")
                {
                    if (intent.Data is not (>= 1 and <= 7) || !HasShurikenTarget(keeper)) return;
                    keeper.curShurikenAttk = intent.Data.Value;
                    oldSkill.resetCoolDown();
                    oldSkill.prepare(null);
                    return;
                }
                if (mob is dc.en.mob.boss.DookuBeast beast && IsBeastLaser(normalizedSkillId))
                {
                    PrepareBeastLaser(beast, normalizedSkillId, oldSkill, intent.Data);
                    return;
                }
                // This room-wide transition also has to play for downed spectators.
                // Its native callback advances phase and moves the local hero together.
                if (mob is dc.en.mob.boss.Collector collector && normalizedSkillId == "switchRoom")
                {
                    if (PortableCore.CollectorRoom.TryDecode(intent.Data, out var room))
                    {
                        collector.phase = room.Phase;
                        collector.drinkPhase = room.Drinks;
                    }
                    oldSkill.prepare(null);
                    return;
                }
                if (ResolveClientAttackTargetEntity(mob, intent.TargetUserId) == null)
                    TrySetClientMobAttackTarget(mob, 0, intent.AttackDir, forceRetarget: true);

                bool anchored = HasBeastAnchor(mob, normalizedSkillId);
                if (!anchored && !TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                    return;

                if (oldSkill is OldMobSkill charged && WaitForHostRelease(mob, normalizedSkillId, charged))
                {
                    // prepareOnOwnerTarget executes instant attacks synchronously.
                    // Its trailing prepare packet is not another strike.
                    if (oldSkill.chargeMaxF <= 0 || oldSkill.chargeF > 0) return;
                    lock (Sync) clientQueuedOldSkillMarkers.Remove(mob);
                    // Only a confirmed new windup can supersede a residual
                    // local cooldown. Never restart a running charge.
                    if (oldSkill.coolDownF > 0 && mob is not dc.en.mob.Boss)
                        oldSkill.resetCoolDown();
                    if (IsGroundStrike(mob, normalizedSkillId))
                    {
                        PrepareGroundStrike(mob, oldSkill, intent);
                        return;
                    }
                    if (DirectWindup(mob, normalizedSkillId))
                    {
                        oldSkill.prepare(null);
                        return;
                    }
                    if (IsLinkedWeapon(mob, normalizedSkillId))
                    {
                        // A few frames of local cooldown can otherwise suppress
                        // the entire telegraph of a consecutive throw.
                        PrepareWeaponReplay(charged);
                        return;
                    }
                    if (mob is dc.en.mob.Pitcher pitcher && normalizedSkillId == "throwHardy")
                    {
                        TryPrepareMushroomThrow(pitcher, intent.Data);
                        return;
                    }
                    if (oldSkill is OldMobSkill rotor && normalizedSkillId == "rotor")
                    {
                        PrepareRotor(rotor, intent.Data);
                        return;
                    }
                    if (anchored || UsesDirectPrepare(mob, normalizedSkillId))
                    {
                        oldSkill.prepare(null);
                        return;
                    }
                }
                if (oldSkill is OldMobSkill oldMobSkill && TryExecuteClientOldSkillNativeLike(oldMobSkill, intent.Data))
                    return;

                if (!oldSkill.prepare(intent.Data))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client oldSkill prepare failed: {SkillId}", normalizedSkillId);
            }
        }

        private static void ProcessClientNewSkillExecute(Mob mob, string rawSkillId, ClientMobAttackIntent intent)
        {
            if (string.IsNullOrWhiteSpace(rawSkillId))
                return;

            var normalizedSkillId = rawSkillId.Trim();
            if (string.IsNullOrWhiteSpace(normalizedSkillId))
                return;

            try
            {
                if (TryGetChargingNewSkillId(mob, out var chargingNewSkillId))
                {
                    if (!string.Equals(chargingNewSkillId, normalizedSkillId, StringComparison.Ordinal))
                        return;

                    var chargingSkill = mob.getChargingNewSkill() as MobSkill;
                    if (chargingSkill == null || !CanUseAttack(chargingSkill, chargingSkill.owner, mob))
                        return;

                    RegisterClientNetworkAttackExecuted(mob);
                    TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                    TryWakeMobForForcedSimulation(mob);
                    if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                        return;
                    chargingSkill.execute(null);
                    return;
                }

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);

                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                    return;

                var skillId = normalizedSkillId.AsHaxeString();
                var skill = mob.getSkill(skillId) as MobSkill;
                if (skill == null || !CanUseAttack(skill, skill.owner, mob))
                    return;

                skill.prepare(intent.Data);
                skill.execute(null);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client newSkill execute failed: {SkillId}", normalizedSkillId);
            }
        }

        private static void ProcessClientOldSkillQueue(Mob mob, ClientMobAttackIntent intent)
        {
            // The host sends the actual prepare after its AI dequeues this
            // attack. Queuing it locally too can interrupt a later wind-up.
            if (UsesHostRelease(mob, intent.SkillId)) return;
            try
            {
                if (IsQueuedOrChargingOldSkillId(mob, intent.SkillId))
                    return;

                RegisterClientNetworkAttackExecuted(mob);
                TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
                TryWakeMobForForcedSimulation(mob);
                if (ResolveClientAttackTargetEntity(mob, intent.TargetUserId) == null)
                    TrySetClientMobAttackTarget(mob, 0, intent.AttackDir, forceRetarget: true);

                if (!TryResolveClientExecuteTargetEntity(mob, intent.TargetUserId, out _))
                    return;

                var haxeSkillId = intent.SkillId.AsHaxeString();
                if (!mob.hasOldSkill(haxeSkillId))
                    return;

                var oldSkill = mob.getOldSkill(haxeSkillId) as OldMobSkill;
                if (oldSkill == null || !CanUseAttack(oldSkill, oldSkill.owner, mob))
                    return;

                WithClientNetworkQueuedAttackContext(mob, () =>
                {
                    mob.queueAttack(oldSkill, intent.RequiresTargetInArea, intent.Data);
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Client oldSkill queue failed: {SkillId}", intent.SkillId);
            }
        }

        private static void TryInvokeOldSkillChargeComplete(OldSkill oldSkill)
        {
            if (oldSkill == null || !CanUseAttack(oldSkill, oldSkill.owner))
                return;

            try
            {
                var cb = oldSkill.dynOnChargeComplete;
                if (cb != null)
                {
                    cb.Invoke();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] OldSkill dynOnChargeComplete invoke failed");
            }
        }

        private static bool TryExecuteClientOldSkillNativeLike(OldMobSkill oldSkill, int? data)
        {
            if (oldSkill == null)
                return false;

            if (TryPrepareClientOldSkillOnOwnerTarget(oldSkill, null, data))
                return true;

            if (!data.HasValue && TryPrepareClientOldSkillOnOwnerTarget(oldSkill, null, null))
                return true;

            if (TryPrepareClientOldSkillOnOwnerTarget(oldSkill, true, data))
                return true;

            return !data.HasValue && TryPrepareClientOldSkillOnOwnerTarget(oldSkill, true, null);
        }

        private static bool TryPrepareClientOldSkillOnOwnerTarget(OldMobSkill oldSkill, bool? useTargetData, int? data)
        {
            try
            {
                return oldSkill.prepareOnOwnerTarget(useTargetData, data);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetMobOldSkill(Mob mob, string normalizedSkillId, out OldSkill oldSkill)
        {
            oldSkill = null!;
            if (mob == null || string.IsNullOrWhiteSpace(normalizedSkillId))
                return false;

            try
            {
                var skillId = normalizedSkillId.AsHaxeString();
                if (!mob.hasOldSkill(skillId))
                    return false;

                oldSkill = mob.getOldSkill(skillId) as OldSkill;
                return oldSkill != null && CanUseAttack(oldSkill, oldSkill.owner, mob);
            }
            catch
            {
                oldSkill = null!;
                return false;
            }
        }

        private static bool IsQueuedOrChargingOldSkillId(Mob mob, string expectedSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(expectedSkillId))
                return false;

            if (IsQueuedOldSkillId(mob, expectedSkillId))
                return true;

            if (TryGetChargingOldSkillId(mob, out var chargingOldSkillId) &&
                string.Equals(chargingOldSkillId, expectedSkillId, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static bool IsQueuedOldSkillId(Mob mob, string expectedSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(expectedSkillId))
                return false;

            if (!TryGetQueuedOldSkillId(mob, out var queuedOldSkillId))
                return false;

            return string.Equals(queuedOldSkillId, expectedSkillId, StringComparison.Ordinal);
        }

        private static bool TryGetQueuedOldSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var queued = mob.queuedOldSkill;
                var queuedSkill = queued?.a;
                skillId = queuedSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static bool TryGetChargingOldSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var chargingOldSkill = mob.getChargingOldSkill() as OldSkill;
                skillId = chargingOldSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static bool TryGetChargingNewSkillId(Mob mob, out string skillId)
        {
            skillId = string.Empty;
            if (mob == null)
                return false;

            try
            {
                var chargingNewSkill = mob.getChargingNewSkill();
                skillId = chargingNewSkill?.id?.ToString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(skillId);
            }
            catch
            {
                skillId = string.Empty;
                return false;
            }
        }

        private static void RegisterClientQueuedOldSkillMarker(Mob mob, string skillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            lock (Sync)
            {
                // skill.owner can be a second proxy, including for ordinary
                // enemies. Release packets look up the registered instance.
                // A marker on the proxy would replay prepare (and its FX).
                var actor = ClientReplicaLocked(mob);
                if (MobToId.ContainsKey(actor))
                    clientQueuedOldSkillMarkers[actor] = skillId;
            }
        }

        private static bool ShouldSkipClientOldSkillExecuteFromMarker(Mob mob, string incomingSkillId)
        {
            if (mob == null || string.IsNullOrWhiteSpace(incomingSkillId))
                return false;

            lock (Sync)
            {
                if (!clientQueuedOldSkillMarkers.TryGetValue(mob, out var markerSkillId))
                    return false;

                if (string.Equals(markerSkillId, incomingSkillId, StringComparison.Ordinal))
                {
                    clientQueuedOldSkillMarkers.Remove(mob);
                    // Marker is only meaningful if the mob is still actively queued/charging this skill
                    // (e.g. client-side behavior fired it and the host event would be a duplicate).
                    // If the skill is not queued/charging, the marker is stale from our own replay
                    // and the incoming host event is a fresh attack — do not skip.
                    if (IsQueuedOrChargingOldSkillId(mob, incomingSkillId))
                        return true;
                    return false;
                }

                if (!IsQueuedOrChargingOldSkillId(mob, markerSkillId))
                    clientQueuedOldSkillMarkers.Remove(mob);
            }

            return false;
        }

        private static bool TryGetCurrentClientAttackTarget(Mob mob, out Entity target)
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

        private static bool TryGetCurrentClientNemesisTarget(Mob mob, out Entity target)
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

        private static bool TryResolveClientExecuteTargetEntity(Mob mob, int targetUserId, out Entity target)
        {
            target = null!;
            if (mob == null || !IsMobHostileToPlayers(mob))
                return false;

            if (targetUserId > 0 && TryResolveClientDirectPlayerCombatTarget(mob, targetUserId, out target))
                return true;
            if (TryGetCurrentClientAttackTarget(mob, out target))
                return true;
            if (TryGetCurrentClientNemesisTarget(mob, out target))
                return true;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected != null)
            {
                target = detected;
                return true;
            }

            return false;
        }

        private static void TrySetClientMobAttackTarget(Mob mob, int targetUserId, int attackDir, bool forceRetarget = false)
        {
            Entity? target = null;

            lock (Sync)
            {
                if (!forceRetarget &&
                    clientCachedAttackTargetByMob.TryGetValue(mob, out var cached) &&
                    cached != null &&
                    IsPreservablePlayerCombatTargetForMob(mob, cached))
                {
                    target = cached;
                }
            }

            if (target == null)
            {
                target = ResolveClientAttackTargetEntity(mob, targetUserId);

                // Only fall back to "whoever is nearby" when the host named NO target. If the host
                // did name one and we cannot resolve it locally, substituting the local player
                // re-aims an attack that was swung at someone else. That is why dodging behind a
                // boss still connected: the host's boss struck forward at the other player, the
                // replica retargeted the local hero standing behind it, and vanilla attack
                // resolution hit them.
                if (target == null && targetUserId <= 0 && IsMobHostileToPlayers(mob))
                    target = ResolveDetectedClientTargetEntity(mob);

                if (target == null)
                {
                    // Keep the authoritative facing so the swing still looks right, but leave the
                    // replica's attack target alone.
                    try
                    {
                        var hostDir = NormalizeDir(attackDir);
                        if (hostDir != 0)
                            mob.dir = hostDir;
                    }
                    catch
                    {
                    }

                    return;
                }

                lock (Sync)
                {
                    clientCachedAttackTargetByMob[mob] = target;
                }
            }

            var normalizedAttackDir = NormalizeDir(attackDir);
            if (!forceRetarget)
            {
                try
                {
                    if (targetUserId <= 0)
                    {
                        if (mob.aTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.aTarget))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }

                        if (mob.nemesisTarget != null && IsPreservablePlayerCombatTargetForMob(mob, mob.nemesisTarget))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }
                    }
                    else
                    {
                        if (WorldSync.SameRuntimeObject(mob.aTarget, target) && WorldSync.SameRuntimeObject(mob.nemesisTarget, target))
                        {
                            if (normalizedAttackDir != 0)
                                mob.dir = normalizedAttackDir;
                            return;
                        }
                    }
                }
                catch
                {
                }
            }

            TrySetMobAttackTargetsExact(mob, target, attackDir, forceAttackDir: true);
        }

        private static Entity? ResolveClientAttackTargetEntity(Mob mob, int targetUserId)
        {
            if (!IsMobHostileToPlayers(mob))
                return null;

            if (targetUserId > 0 && TryResolveClientDirectPlayerCombatTarget(mob, targetUserId, out var directTarget))
                return directTarget;
            if (TryGetCurrentClientAttackTarget(mob, out var attackTarget))
                return attackTarget;
            if (TryGetCurrentClientNemesisTarget(mob, out var nemesisTarget))
                return nemesisTarget;

            var detected = ResolveDetectedClientTargetEntity(mob);
            if (detected != null)
                return detected;

            return null;
        }

        private static bool TryResolveClientDirectPlayerCombatTarget(Mob mob, int targetUserId, out Entity target)
        {
            target = null!;
            if (mob == null || targetUserId <= 0 || !IsMobHostileToPlayers(mob))
                return false;

            var net = LobbySession.NetRef;
            var localId = net?.id ?? 0;
            if (localId <= 0)
                return false;

            if (targetUserId == localId)
            {
                var localHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                if (localHero != null && IsPreservablePlayerCombatTargetForMob(mob, localHero))
                {
                    target = localHero;
                    return true;
                }

                return false;
            }

            if (!WorldSync.TryGetClientIndex(localId, targetUserId, out var index))
                return false;

            var client = WorldSync.clients[index];
            if (client == null || !IsPreservablePlayerCombatTargetForMob(mob, client))
                return false;

            target = client;
            return true;
        }

        private static Entity? ResolveDetectedClientTargetEntity(Mob mob)
        {
            if (mob == null)
                return null;
            if (!IsMobHostileToPlayers(mob))
                return null;

            s_clientDetectedTargetsScratch.Clear();
            var hero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (hero != null)
                s_clientDetectedTargetsScratch.Add(hero);

            for (int i = 0; i < WorldSync.clients.Length; i++)
            {
                var client = WorldSync.clients[i];
                if (client != null)
                    s_clientDetectedTargetsScratch.Add(client);
            }

            Entity? best = null;
            var bestDistSq = double.MaxValue;
            var mx = GetWorldX(mob);
            var my = GetWorldY(mob);

            for (int i = 0; i < s_clientDetectedTargetsScratch.Count; i++)
            {
                var candidate = s_clientDetectedTargetsScratch[i];
                if (candidate == null || ReferenceEquals(candidate, mob))
                    continue;
                if (!IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: true))
                    continue;

                var dx = GetWorldX(candidate) - mx;
                var dy = GetWorldY(candidate) - my;
                var distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = candidate;
                }
            }

            s_clientDetectedTargetsScratch.Clear();
            return best;
        }

        private static bool HasLocalQueuedOrChargingSkill(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                if (mob.queuedSkill != null)
                    return true;
            }
            catch
            {
            }

            try
            {
                if (mob.queuedOldSkill?.a != null)
                    return true;
            }
            catch
            {
            }

            return TryGetChargingOldSkillId(mob, out _) || TryGetChargingNewSkillId(mob, out _);
        }

        private static void RegisterClientNetworkAttackExecuted(Mob mob)
        {
            MarkClientNetworkAttackActive(mob);
        }

        private static bool TryFinalizeHostMobDeath(Mob mob)
        {
            if (mob == null)
                return true;

            try
            {
                if (mob.destroyed)
                    return true;
            }
            catch
            {
            }

            var life = GetMobLifeOrFallback(mob, 1);
            if (life > 0)
                return false;

            try
            {
                mob.life = 0;
                mob.onDie();
            }
            catch
            {
            }

            try
            {
                return mob.destroyed || GetMobLifeOrFallback(mob, 1) <= 0;
            }
            catch
            {
                return true;
            }
        }

        private static bool ShouldReplayIncomingHitWithoutLifeDelta(Mob mob)
        {
            if (mob == null)
                return false;

            var typeId = GetMobTypeIdSafe(mob);
            if (string.Equals(typeId, "mushroom", StringComparison.OrdinalIgnoreCase))
                return true;

            var runtimeClass = GetMobRuntimeClassKeySafe(mob);
            return string.Equals(runtimeClass, "Mushroom", StringComparison.OrdinalIgnoreCase);
        }

        // Spanning the arena can put the boss outside a third player's
        // camera. Do not promote hidden actors, create skills on an unready
        // object, or replay a different room's attacks.
        private static bool IsInitializedArenaActor(Mob mob)
        {
            if (mob is not (dc.en.mob.Boss or dc.en.mob.AmazonBase) && GiantOwner(mob) == null) return false;
            if (mob.destroyed || mob.life <= 0 || mob.spr == null || !IsInHeroRoom(mob) ||
                OwnsOutro(mob) || WorldSync.IsLocalBossIntroCineActive()) return false;
            if (mob is dc.en.mob.AmazonBase sister)
                return sister.inFirstBossFight || sister.inSecondBossFight || sister.inThirdBossFight;
            var boss = mob as dc.en.mob.Boss ?? GiantOwner(mob);
            return boss is { destroyed: false, ready: true } &&
                WorldSync.SameRuntimeObject(boss, mob._level?.boss);
        }

        // Never wake an ordinary distant mob whose behaviour has not been
        // initialized by proximity. Its next native update can dereference null.
        private static bool IsMobCulledLocally(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return !IsInHeroRoom(mob) || (mob.isOutOfGame && !mob.isOnScreen);
            }
            catch
            {
                return false;
            }
        }

        private static void TryReplayIncomingSpecialHitReaction(Mob mob, double damageHint, int attackerId,
            NetNode.ExecutionPerks perks, NetNode.HitSource source)
        {
            if (mob == null)
                return;

            // Cosmetic replay only: skip it on clients for mobs culled locally. Running vanilla
            // hit resolution on a sleeping, never-initialized mob is hazardous, and the reaction
            // is off-screen anyway. The authoritative life still arrives via state snapshots.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            try
            {
                RunWithSuppressedMobHitSend(() =>
                {
                    var safeDamage = double.IsFinite(damageHint) && damageHint > 0.0
                        ? System.Math.Clamp(damageHint, 1.0, System.Math.Max(1.0, GetMobLifeOrFallback(mob, 1) * 8.0))
                        : 1.0;
                    if (LobbySession.NetRef is { IsHost: true } && CoopParty.IsGuest(attackerId))
                    {
                        ReplayGuestHit(mob, attackerId, safeDamage, perks, source);
                        return;
                    }
                    Hero? replaySourceHero = null;
                    if (IsHost(LobbySession.NetRef))
                    {
                        replaySourceHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                        try
                        {
                            if (replaySourceHero != null && replaySourceHero.destroyed)
                                replaySourceHero = null;
                        }
                        catch
                        {
                            replaySourceHero = null;
                        }
                    }

                    var attackUtils = AttackUtils.Class;
                    var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                    if (createFromHeroAndHit != null)
                    {
                        _ = createFromHeroAndHit(replaySourceHero, safeDamage, null, mob);
                        return;
                    }

                    var createFromHero = attackUtils?.createFromHero;
                    var hit = attackUtils?.hit;
                    if (createFromHero == null || hit == null)
                        return;

                    var attack = createFromHero(replaySourceHero, safeDamage, null);
                    if (attack != null)
                        hit(attack, mob);
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Special incoming mob hit replay failed");
            }
        }

        private static void TryWakeMobForForcedSimulation(Mob mob)
        {
            if (mob == null)
                return;

            // The wake is required on the authoritative HOST (it must simulate mobs that remote
            // players are fighting). On clients it only served cosmetic hit/death replays; waking
            // a locally culled mob there runs vanilla behavior logic on uninitialized state and crashes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        private static bool ShouldSendHostContactPacket(Mob mob, Entity? target)
        {
            if (mob == null)
                return false;

            var userId = ResolveHostTargetUserId(target ?? ResolveCurrentHostPlayerCombatTarget(mob), LobbySession.NetRef?.id ?? 0);
            if (userId <= 0)
                return false;

            lock (Sync)
            {
                if (hostLastSentContactTargetUserIdByMob.TryGetValue(mob, out var lastTargetUserId) &&
                    lastTargetUserId == userId)
                    return false;

                hostLastSentContactTargetUserIdByMob[mob] = userId;
                return true;
            }
        }

        private static Mob? ResolveMobFromHitLocked(NetNode.MobHit hit, bool isHost)
        {
            var registryMob = ResolveMobBySyncIdLocked(hit.MobIndex);
            if (registryMob == null && isHost)
                registryMob = RecoverMissingHostMobLocked(hit.MobIndex, hit.Generation, hit.Room);
            if (isHost && registryMob != null && hit.Room != MobRoom(registryMob._level))
                return null;
            // A reliable HP result can arrive after an unreliable teleport. On a
            // client the live, level-checked binding already identifies the mob.
            // Keep position checks for requests sent to the host.
            if (!isHost && registryMob != null && MappingOwnsSyncIdLocked(registryMob, hit.MobIndex))
                return registryMob;

            var typeMatchesRegistry = MobHitRegistryTypeMatchesLocked(registryMob, hit);

            if (registryMob != null && typeMatchesRegistry)
            {
                if (!MobHitRegistryStillTrustworthyLocked(registryMob, hit))
                {
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "hit",
                        hit.MobIndex,
                        hit.Type ?? string.Empty,
                        BuildMobStateTypeSignature(registryMob),
                        "position_mismatch");
                    // The host DOES own this identity, so the client is not hitting a ghost - the
                    // two simulations have drifted apart far enough that the position no longer
                    // corroborates. Dropping and saying nothing left the client hitting a mob that
                    // could never take damage. Force an authoritative keyframe so the client snaps
                    // back onto the host's position and the NEXT hit corroborates.
                    RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "position_mismatch");
                    return null;
                }

                return registryMob;
            }

            // A type-signature disagreement on a sync id the host still owns is NOT proof that the
            // client is hitting the wrong thing. The sync id is the authoritative identity; the type
            // string is only a bind hint, and it legitimately changes under the host's feet when an
            // elite transforms, a boss swaps in a phase proxy, or a mob is replaced in place. Vetoing
            // the damage there produced exactly the reported symptom: an enemy the client can hit
            // forever and never kill, with the host seeing full HP.
            //
            // Position is what actually disambiguates, so require that instead and let the host's
            // native damage path decide the rest.
            if (registryMob != null && MobHitRegistryStillTrustworthyLocked(registryMob, hit))
            {
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_type_mismatch_accepted_by_position",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount: 1,
                    rebound: false);
                // The client's bind hint is stale; a fresh authoritative state carries the new
                // signature so later packets stop mismatching.
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_mismatch_accepted");
                return registryMob;
            }

            var missReason = registryMob == null ? "missing_sync_id" : "type_mismatch";
            s_diagHitResolveFails++;
            MobSyncTrace.LogHitResolveFail(hit.MobIndex, missReason);
            MobSyncTrace.LogIncomingMappingMismatch(
                "hit",
                hit.MobIndex,
                hit.Type ?? string.Empty,
                registryMob != null ? BuildMobStateTypeSignature(registryMob) : string.Empty,
                missReason);

            if (registryMob != null)
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_and_position_mismatch");
            else if (!isHost && TryRecoverTombstonedSyncIdLocked(
                         hit.MobIndex, hit.Type, hit.X, hit.Y, out var recovered))
                return recovered;

            return null;
        }

        /// <summary>
        /// Host side: a client reported damage against a sync id we own but could not corroborate.
        /// Republish that mob's authoritative state so the client's mapping (position, type
        /// signature, HP) is repaired and its next hit resolves.
        /// </summary>
        private static void RequestAuthoritativeHitReconcileLocked(Mob? mob, int syncId, string reason)
        {
            if (mob == null || syncId < 0)
                return;
            if (!IsHost(LobbySession.NetRef))
                return;

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var minTicks = (long)(System.Diagnostics.Stopwatch.Frequency * HitReconcileMinIntervalSeconds);
            if (s_lastHitReconcileTicksBySyncId.TryGetValue(syncId, out var last) &&
                last != 0 &&
                now - last < minTicks)
            {
                return;
            }

            s_lastHitReconcileTicksBySyncId[syncId] = now;
            EnqueueHostMobDirtyLocked(syncId, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            Log.Information(
                "[MobSync] host hit reconcile syncId={SyncId} reason={Reason}: republishing authoritative state",
                syncId,
                reason);
        }

        private static bool MobHitRegistryTypeMatchesLocked(Mob? registryMob, NetNode.MobHit hit)
        {
            if (registryMob == null)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type))
                return true;
            return DoesMobMatchStateType(registryMob, hit.Type);
        }

        private static bool MobHitQuantizedPositionCloseEnoughLocked(Mob mob, NetNode.MobHit hit)
        {
            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hx, out var hy);
            GetMobWorldCells(mob, out var mx, out var my);
            return mx == hx && my == hy;
        }

        private static bool MobHitQuantizedFallbackPositionMatchesLocked(Mob mob, NetNode.MobHit hit)
        {
            if (mob == null)
                return false;

            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hx, out var hy);
            GetMobWorldCells(mob, out var mx, out var my);

            var grounded = true;
            try
            {
                grounded = mob.hasGravity;
            }
            catch
            {
            }

            return grounded ? mx == hx : (mx == hx && my == hy);
        }

        private static bool MobHitRegistryStillTrustworthyLocked(Mob mob, NetNode.MobHit hit)
        {
            if (mob == null)
                return false;

            if (MobHitQuantizedPositionCloseEnoughLocked(mob, hit) ||
                MobHitQuantizedFallbackPositionMatchesLocked(mob, hit))
                return true;

            // Old code required exact quantized coordinates for client damage reports. That caused
            // valid hits to be rejected as position_mismatch once the same mob drifted even slightly
            // between host/client. If the sync id and type already match, accept the hit within a
            // generous same-room distance and let the normal host mob-state packets correct the drift.
            try
            {
                var dx = GetWorldX(mob) - hit.X;
                var dy = GetWorldY(mob) - hit.Y;
                if (double.IsFinite(dx) && double.IsFinite(dy))
                    return (dx * dx + dy * dy) <= (MobHitTrustedSyncIdDistancePx * MobHitTrustedSyncIdDistancePx);
            }
            catch
            {
            }

            return false;
        }

        private static Mob? ResolveMobFromDieLocked(NetNode.MobDie die)
        {
            lock (Sync)
            {
                var mapped = ResolveMobBySyncIdLocked(die.MobIndex);
                if (mapped != null)
                {
                    if (string.IsNullOrWhiteSpace(die.Type) ||
                        DoesMobMatchStateType(mapped, die.Type) ||
                        (BossSyncHelpers.IsBossMob(mapped) && DoesBossMatchAuthoritativeType(mapped, die.Type)))
                    {
                        return mapped;
                    }

                    // MOBDIE is keyed by the host-owned NetId. An elite may have changed its
                    // native wrapper/type signature before the death packet arrives, and an
                    // elite teleport makes position corroboration unreliable. The mapping has
                    // already passed generation/level validation in ResolveMobBySyncIdLocked;
                    // preserve it and finish vanilla onDie instead of stranding the replica at
                    // zero HP.
                    if (IsStateRebindCandidateLocked(mapped) &&
                        MappingOwnsSyncIdLocked(mapped, die.MobIndex))
                    {
                        MobSyncTrace.LogFallbackMatchResolved(
                            "death_type_mismatch_accepted_by_authoritative_id",
                            die.MobIndex,
                            die.Type,
                            die.X,
                            die.Y,
                            candidateCount: 1,
                            rebound: false);
                        return mapped;
                    }

                    InvalidateTrackedSyncCacheLocked(die.MobIndex, "death_type_mismatch");
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "death",
                        die.MobIndex,
                        die.Type,
                        BuildMobStateTypeSignature(mapped),
                        "type_mismatch");
                }

                // An untyped legacy MOBDIE packet must never let an
                // unrelated missing normal-mob death fall through and select the only boss.
                if (string.IsNullOrWhiteSpace(die.Type))
                    return null;

                // MOBEVENT deaths carry the host type signature.  This is the last-resort path for
                // a boss whose native phase rebuilt the local wrapper between its final HP state
                // and death packet.  Require one unique compatible boss; never guess among Boss
                // Rush encounters.
                Mob? uniqueBoss = null;
                var candidateCount = 0;
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var candidate = trackedMobs[i];
                    if (candidate == null || !IsStateRebindCandidateLocked(candidate) ||
                        !BossSyncHelpers.IsBossMob(candidate) ||
                        !DoesBossMatchAuthoritativeType(candidate, die.Type))
                    {
                        continue;
                    }

                    candidateCount++;
                    uniqueBoss = candidate;
                    if (candidateCount > 1)
                        return null;
                }

                if (uniqueBoss == null)
                    return null;

                TryRebindTrackedMobSyncIdLocked(uniqueBoss, die.MobIndex);
                return uniqueBoss;
            }
        }

        private static Mob? ResolveMobBySyncIdLocked(int mobIndex)
        {
            var mob = ResolveTrackedMobBySyncIdLocked(mobIndex);
            if (mob == null || !IsSyncMob(mob))
            {
                if (mob == null)
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "tracked_null");
                else
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "not_sync_mob");
                return null;
            }

            try
            {
                if (mob.destroyed || mob._level == null)
                {
                    s_trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(
                        mobIndex,
                        "HIT_RESOLVE",
                        mob.destroyed ? "mapped_but_destroyed" : "mapped_but_level_null");
                    return null;
                }

                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                {
                    s_trackedMobValidationPending = true;
                    LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_level_mismatch");
                    return null;
                }
            }
            catch
            {
                s_trackedMobValidationPending = true;
                LogFocusSyncLifecycleLocked(mobIndex, "HIT_RESOLVE", "mapped_but_threw");
                return null;
            }

            return mob;
        }

        private static bool IsKnownRemoteHitSenderOnHost(NetNode? net, int senderId)
        {
            if (!IsHost(net))
                return true;

            var localId = net?.id ?? 0;
            if (senderId <= 0 || senderId == localId)
                return false;

            // The reliable hit can precede the first position / ghost after a
            // door. Validate the sending connection, not the render slot.
            return net!.IsHostClientHandshakeComplete(senderId);
        }

        private static bool TryGetMobLifeAndMaxSafe(Mob mob, out int life, out int maxLife)
        {
            life = 0;
            maxLife = 1;
            if (mob == null)
                return false;

            try
            {
                life = mob.life;
                maxLife = System.Math.Max(1, mob.maxLife);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int GetMobLifeOrFallback(Mob mob, int fallback)
        {
            if (mob == null)
                return fallback;

            try
            {
                return mob.life < 0 ? 0 : mob.life;
            }
            catch
            {
                return fallback;
            }
        }
    }
}

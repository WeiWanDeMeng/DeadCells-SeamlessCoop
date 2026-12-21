using System;
using System.Diagnostics;
using dc;
using dc.en;
using dc.libs.heaps.slib._AnimManager;
using SeamlessCoop.Mobs.Bosses;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // Native updates and skill.owner can both wrap an already registered
        // actor in a second proxy. Use one key for its movement, HP, AI and
        // charge markers. Never identify a mob by its type or coordinates.
        private static Mob ClientReplicaLocked(Mob self)
        {
            if (!MobToId.ContainsKey(self) && TryGetMobSyncId(self, out int id) &&
                IdToMob.TryGetValue(id, out var actor) && WorldSync.SameRuntimeObject(actor, self))
                return actor;
            return self;
        }

        private static void ApplyInterpolatedState(Mob self)
        {
            ClientMobState target;
            ClientMobHealth health;
            bool hasPosition;
            lock (Sync)
            {
                self = ClientReplicaLocked(self);
                if (!clientMobHealth.TryGetValue(self, out health)) return;
                hasPosition = clientMobTargets.TryGetValue(self, out target);
            }

            if (OwnsOutro(self) || PlayingMushroomIntro(self)) return;

            // Life/death must sync even when the mob is far/off-screen (visual interpolation stays gated below).
            ApplyAuthoritativeLifeState(self, health.Life, health.MaxLife);

            // Moving snapshots may arrive after a reliable landing. Keep the
            // sprite in the same four cells as the native collision platform.
            if (self is dc.en.mob.boss.giant.Hand hand && PinGiantPlatform(hand)) return;

            if (!hasPosition || health.Life <= 0 || !ShouldProcessClientVisualState(self))
                return;

            if (BossSyncHelpers.IsBossMob(self))
            {
                ApplyAuthoritativeBossTransform(self, target);
                return;
            }

            bool arrival = MovementOrders.TryGetValue(self, out var order) && order.HasArrival &&
                           TryGetMobSyncId(self, out int id) && TryGetCurrentLevelIdentityToken(out int generation) &&
                           order.TakeArrival(target.X, target.Y, Environment.TickCount64, id, generation);
            var forcePositionSnap = target.ForcePositionSnap || arrival;
            var forceVerticalPositionSnap = target.ForceVerticalPositionSnap;

            bool hasGravity;
            try
            {
                hasGravity = self.hasGravity;
            }
            catch
            {
                hasGravity = true;
            }

            var networkAttackActive = IsClientNetworkAttackActive(self);
            var jumpLikeMotion =
                hasGravity &&
                (IsJumpLikeAnimPayload(target.AnimPayload) ||
                 (networkAttackActive &&
                  double.IsFinite(target.Dy) &&
                  System.Math.Abs(target.Dy) > ClientJumpVelocityEpsilon));
            var preserveLocalMotion = HasLocalQueuedOrChargingSkill(self) || networkAttackActive;

            // The host position remains authoritative even while a native attack animation/action is
            // running on the replica. Previously those attack windows skipped position convergence,
            // so charges/elite skills could run locally for seconds and permanently diverge online.
            // Keep the native action for visuals, but continuously and safely converge it to the host.
            {
                var currentX = GetWorldX(self);
                var currentY = GetWorldY(self);
                var interpolationAlpha = GetClientInterpolationAlpha();

                // Predict from the LOCAL receive frame, not by subtracting host/client ftime values.
                double predictedX = target.X;
                double predictedY = target.Y;
                var velocityXPx = ToPredictionPixelsPerFrame(target.Dx);
                var velocityYPx = ToPredictionPixelsPerFrame(target.Dy);
                var receiveFrame = target.ReceivedFrame > 0.0 ? target.ReceivedFrame : GetCurrentFrame(self);
                var elapsed = GetCurrentFrame(self) - receiveFrame;
                // Knock-ups often keep the idle animation. Follow the reported
                // height through the usual terrain checks, without extrapolating.
                const double maxRiseAgeFrames = 6;
                var freshRise = hasGravity && !jumpLikeMotion && !preserveLocalMotion &&
                    !forcePositionSnap && !forceVerticalPositionSnap && self is not dc.en.mob.Imp &&
                    target.ReceivedFrame > 0 && elapsed is >= 0 and <= maxRiseAgeFrames &&
                    target.Dy < -ClientJumpVelocityEpsilon && target.Y < currentY;
                if (!forcePositionSnap &&
                    elapsed > 0.0 &&
                    (System.Math.Abs(velocityXPx) > 0.001 || System.Math.Abs(velocityYPx) > 0.001))
                {
                    var maxPrediction = hasGravity
                        ? ClientGroundedMaxPredictionFrames
                        : ClientMaxPredictionFrames;
                    elapsed = System.Math.Min(elapsed, maxPrediction);
                    predictedX = target.X + velocityXPx * elapsed;

                    // Flyers always predict Y. Gravity mobs predict Y only during a real jump/leap;
                    // ordinary grounded movement remains controlled by local vanilla collision.
                    if (!hasGravity || jumpLikeMotion)
                        predictedY = target.Y + velocityYPx * elapsed;
                }

                var deltaX = predictedX - currentX;
                var deltaY = predictedY - currentY;
                var distSq = deltaX * deltaX + deltaY * deltaY;
                var hardSnapX = forcePositionSnap ||
                    (!hasGravity &&
                     distSq >= ClientAuthoritativeHardSnapDistancePx * ClientAuthoritativeHardSnapDistancePx);

                var syncY = !hasGravity || jumpLikeMotion || IsClientVerticalSyncEnabled();
                var hardSnapY = hardSnapX || forceVerticalPositionSnap;

                double lerpedX;
                if (hasGravity && forcePositionSnap)
                {
                    // Resolve both axes together on a teleport.
                    lerpedX = predictedX;
                }
                else if (hasGravity)
                {
                    var desiredStep = 0.0;
                    var absDeltaXForGate = System.Math.Abs(deltaX);
                    var canCorrectHorizontally =
                        System.Math.Abs(deltaY) <= ClientGroundedMaxVerticalMismatchPx ||
                        jumpLikeMotion ||
                        // Escape hatch: a grounded mob whose vertical mismatch normally blocks
                        // horizontal correction would otherwise FREEZE in X forever when it lands
                        // on a differently-elevated spot (high-BC blink onto another platform).
                        // Once the horizontal error is large, allow X convergence regardless of
                        // the vertical gap — the safe-landing/vertical paths handle Y separately.
                        absDeltaXForGate >= ClientGroundedMaxDirectCorrectionDistancePx;

                    if (canCorrectHorizontally)
                    {
                        var absDeltaX = System.Math.Abs(deltaX);
                        if (absDeltaX <= ClientGroundedMaxDirectCorrectionDistancePx)
                        {
                            var groundedAlphaCeiling = System.Math.Max(0.35, interpolationAlpha);
                            var distanceAlpha = System.Math.Min(
                                0.35 + absDeltaX / (PixelsPerCase * 8.0),
                                groundedAlphaCeiling);
                            var maxStep = System.Math.Clamp(
                                ClientGroundedBaseCorrectionPxPerFrame + System.Math.Abs(velocityXPx) * 0.35,
                                ClientGroundedBaseCorrectionPxPerFrame,
                                jumpLikeMotion || preserveLocalMotion
                                    ? ClientGroundedLargeDriftCorrectionPxPerFrame
                                    : ClientGroundedMaxCorrectionPxPerFrame);
                            desiredStep = absDeltaX < 0.20
                                ? 0.0
                                : System.Math.Clamp(deltaX * distanceAlpha, -maxStep, maxStep);
                        }
                        else
                        {
                            var maxStep = absDeltaX >= ClientGroundedEmergencyDriftDistancePx
                                ? ClientGroundedEmergencyDriftCorrectionPxPerFrame
                                : ClientGroundedLargeDriftCorrectionPxPerFrame;
                            desiredStep = System.Math.Clamp(deltaX, -maxStep, maxStep);
                        }
                    }

                    lerpedX = currentX + desiredStep;
                }
                else
                {
                    lerpedX = hardSnapX
                        ? predictedX
                        : currentX + deltaX * interpolationAlpha;
                }

                var lerpedY = currentY;
                if (syncY || freshRise)
                {
                    lerpedY = hardSnapY ? predictedY : currentY + deltaY * interpolationAlpha;
                }

                bool landed = false;
                try
                {
                    if (hasGravity)
                    {
                        if (!PlaceGravityReplica(self, target, lerpedX, lerpedY, out landed,
                            followMotion: !forcePositionSnap && self is not dc.en.mob.Imp)) return;
                    }
                    else self.setPosPixel(lerpedX, lerpedY);
                }
                catch { return; }

                if (jumpLikeMotion && !landed)
                {
                    TryAlignClientJumpMotion(self, target, predictedY);
                }
                else
                {
                    // A weapon launch is simulated only by the host. Local gravity
                    // otherwise builds up through the ascent and shortens it by a
                    // tile. Cancel the opposing fall, never add a second impulse.
                    if (freshRise && !landed && self.dy > 0)
                        self.dy = 0;

                    ApplyClientReplicaVelocityHints(
                        self,
                        target,
                        hasGravity,
                        syncY,
                        preserveLocalMotion,
                        deltaX,
                        deltaY);
                }
            }

            if (forcePositionSnap || forceVerticalPositionSnap)
                ClearClientForcePositionSnapAfterApply(self, target);

            var responsiveDir = ComputeResponsiveFacingDir(self, target);
            if (responsiveDir != 0)
            {
                self.dir = responsiveDir;
                if (self is dc.en.mob.Skull skull) skull.moveDir = responsiveDir;
            }
        }

        private static void ApplyAuthoritativeBossTransform(Mob boss, ClientMobState target)
        {
            if (boss == null)
                return;

            // A reliable dash release can overtake the last stationary snapshot.
            // TimeKeeper.fixedUpdate treats dx == 0 as the end of the attack.
            // Keep the native motion until the first sample travelling with
            // this leg, or the matching stop from the host.
            if (boss is dc.en.mob.boss.TimeKeeper { isDashing: true } &&
                target.Dx * boss.dir <= 0 && !target.ForceVerticalPositionSnap)
                return;

            var hasGravity = true;
            try { hasGravity = boss.hasGravity; } catch { }
            var networkAttackActive = IsClientNetworkAttackActive(boss);
            var jumpLikeMotion =
                hasGravity &&
                (IsJumpLikeAnimPayload(target.AnimPayload) ||
                 (networkAttackActive &&
                  double.IsFinite(target.Dy) &&
                  System.Math.Abs(target.Dy) > ClientJumpVelocityEpsilon));
            var safeGroundedLanding =
                hasGravity &&
                (target.ForcePositionSnap || target.ForceVerticalPositionSnap);
            var syncVerticalPosition = !hasGravity || jumpLikeMotion || safeGroundedLanding;

            var currentX = GetWorldX(boss);
            var currentY = GetWorldY(boss);
            var predictedX = target.X;
            var predictedY = target.Y;
            var velocityXPx = ToPredictionPixelsPerFrame(target.Dx);
            var velocityYPx = ToPredictionPixelsPerFrame(target.Dy);
            var receiveFrame = target.ReceivedFrame > 0.0 ? target.ReceivedFrame : GetCurrentFrame(boss);
            var elapsed = System.Math.Clamp(
                GetCurrentFrame(boss) - receiveFrame,
                0.0,
                ClientBossMaxPredictionFrames);

            if (!target.ForcePositionSnap && elapsed > 0.0)
            {
                predictedX += velocityXPx * elapsed;
                if (syncVerticalPosition)
                    predictedY += velocityYPx * elapsed;
            }

            // The boss path intentionally keeps ordinary grounded Y movement under vanilla
            // collision. Unlike regular mobs, however, it previously had no recovery when that
            // local replica lost floor contact. Concierge could therefore continue falling forever
            // while the host remained safely landed. Recover upward only after the host is stable;
            // never push a boss down or interrupt a real host jump/fall.
            var recoverGroundedBossFromBelowFloor =
                hasGravity &&
                !jumpLikeMotion &&
                !target.ForceVerticalPositionSnap &&
                ShouldRecoverGroundedMobFromBelowHost(
                    currentX,
                    currentY,
                    predictedX,
                    predictedY,
                    velocityYPx);
            safeGroundedLanding =
                hasGravity &&
                (target.ForcePositionSnap ||
                 target.ForceVerticalPositionSnap ||
                 recoverGroundedBossFromBelowFloor);
            syncVerticalPosition = !hasGravity || jumpLikeMotion || safeGroundedLanding;

            var deltaX = predictedX - currentX;
            var deltaY = predictedY - currentY;
            var hardSnap = target.ForcePositionSnap ||
                           target.ForceVerticalPositionSnap ||
                           deltaX * deltaX + (syncVerticalPosition ? deltaY * deltaY : 0.0) >=
                           ClientBossHardSnapDistancePx * ClientBossHardSnapDistancePx;
            var alpha = System.Math.Max(ClientBossMinimumInterpolationAlpha, GetClientInterpolationAlpha());
            var nextX = hardSnap ? predictedX : currentX + deltaX * alpha;
            var nextY = currentY;
            if (safeGroundedLanding)
                nextY = target.Y;
            else if (syncVerticalPosition)
                nextY = hardSnap ? predictedY : currentY + deltaY * alpha;

            try
            {
                if (hasGravity)
                {
                    if (!PlaceGravityReplica(boss, target, nextX, nextY, out var grounded)) return;
                    if (grounded) syncVerticalPosition = false;
                }
                else boss.setPosPixel(nextX, nextY);
            }
            catch { return; }

            // While a host-selected native attack is active, keep the host velocity phase on the
            // replica. Boss scripts such as Hand of the King's leaps use velocity/collision to
            // transition into landing and cleanup states. Grounded vertical physics remain local;
            // repeatedly zeroing gravity was what left walking bosses hovering above the floor.
            try
            {
                if (IsClientNetworkAttackActive(boss))
                {
                    boss.dx = double.IsFinite(target.Dx)
                        ? System.Math.Clamp(target.Dx, -ClientBossVisualVelocityMaxRawMagnitude, ClientBossVisualVelocityMaxRawMagnitude)
                        : 0.0;
                    if (syncVerticalPosition)
                    {
                        boss.dy = double.IsFinite(target.Dy)
                            ? System.Math.Clamp(target.Dy, -ClientBossVisualVelocityMaxRawMagnitude, ClientBossVisualVelocityMaxRawMagnitude)
                            : 0.0;
                        boss.bdy = 0;
                    }
                }
                else
                {
                    boss.dx = 0;
                    if (!hasGravity)
                    {
                        boss.dy = 0;
                        boss.bdy = 0;
                        boss.fallStartY = nextY;
                    }
                }

                boss.bdx = 0;
            }
            catch
            {
            }

            if (target.ForcePositionSnap || target.ForceVerticalPositionSnap)
                ClearClientForcePositionSnapAfterApply(boss, target);

            var responsiveDir = ComputeResponsiveFacingDir(boss, target);
            if (responsiveDir != 0)
                boss.dir = responsiveDir;
        }

        private static void ApplyClientReplicaVelocityHints(
            Mob mob,
            ClientMobState target,
            bool hasGravity,
            bool syncY,
            bool preserveLocalMotion,
            double deltaX,
            double deltaY)
        {
            if (mob == null)
                return;

            try
            {
                var hostDx = double.IsFinite(target.Dx)
                    ? System.Math.Clamp(target.Dx, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude)
                    : 0.0;
                var localDx = mob.dx + mob.bdx;

                // During a host-selected native action, keep small local phase differences so the
                // animation/skill can finish naturally. Correct meaningful divergence immediately.
                // TimeKeeperBot ends a dash immediately when dx is zero.
                // Keep the native jump velocity even when the last received
                // snapshot still shows the wind-up. Position still converges.
                if (mob is not dc.en.mob.TimeKeeperBot { isDashing: true } &&
                    (!preserveLocalMotion ||
                    System.Math.Abs(deltaX) >= ClientGroundedMaxCorrectionPxPerFrame ||
                    System.Math.Abs(localDx - hostDx) > 0.50))
                {
                    mob.dx = hostDx;
                    mob.bdx = 0;
                }

                if (!hasGravity && syncY)
                {
                    var hostDy = double.IsFinite(target.Dy)
                        ? System.Math.Clamp(target.Dy, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude)
                        : 0.0;
                    var localDy = mob.dy + mob.bdy;
                    if (!preserveLocalMotion ||
                        System.Math.Abs(deltaY) >= ClientGroundedMaxCorrectionPxPerFrame ||
                        System.Math.Abs(localDy - hostDy) > 0.50)
                    {
                        mob.dy = hostDy;
                        mob.bdy = 0;
                    }
                }
            }
            catch
            {
                // Position convergence above is sufficient if optional velocity fields differ in a proxy build.
            }
        }

        private static void TryAlignClientJumpMotion(
            Mob mob,
            ClientMobState target,
            double predictedHostY)
        {
            if (mob == null || !double.IsFinite(predictedHostY))
                return;

            // Position was already collision-checked. Correct only the velocity phase.
            try
            {
                var hostDx = double.IsFinite(target.Dx)
                    ? System.Math.Clamp(target.Dx, -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude)
                    : 0.0;
                var hostDy = double.IsFinite(target.Dy)
                    ? System.Math.Clamp(target.Dy, -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude)
                    : 0.0;

                var localDx = mob.dx + mob.bdx;
                var localDy = mob.dy + mob.bdy;

                if (System.Math.Abs(hostDx) > ClientJumpVelocityEpsilon &&
                    (System.Math.Sign(localDx) != System.Math.Sign(hostDx) ||
                     System.Math.Abs(localDx - hostDx) > 0.15))
                {
                    mob.dx = hostDx;
                    mob.bdx = 0;
                }

                if (System.Math.Abs(hostDy) > ClientJumpVelocityEpsilon &&
                    (System.Math.Sign(localDy) != System.Math.Sign(hostDy) ||
                     System.Math.Abs(localDy - hostDy) > 0.12))
                {
                    mob.dy = hostDy;
                    mob.bdy = 0;
                }
            }
            catch
            {
                // Keep the local vanilla jump if optional velocity fields are unavailable.
            }
        }

        private static void ClearClientForcePositionSnapAfterApply(Mob mob, ClientMobState applied)
        {
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(mob, out var current) ||
                    (!current.ForcePositionSnap && !current.ForceVerticalPositionSnap) ||
                    current.ReceivedFrame != applied.ReceivedFrame)
                {
                    return;
                }

                clientMobTargets[mob] = new ClientMobState(
                    current.X,
                    current.Y,
                    current.Dir,
                    current.Animation,
                    current.StatePayload,
                    current.Time,
                    current.Dx,
                    current.Dy,
                    current.ReceivedFrame,
                    forcePositionSnap: false,
                    forceVerticalPositionSnap: false);
            }
        }



        private static bool ShouldRecoverGroundedMobFromBelowHost(
            double currentX,
            double currentY,
            double predictedX,
            double predictedY,
            double hostVelocityYPx)
        {
            if (!double.IsFinite(currentX) || !double.IsFinite(currentY) ||
                !double.IsFinite(predictedX) || !double.IsFinite(predictedY) ||
                !double.IsFinite(hostVelocityYPx))
            {
                return false;
            }

            // Dead Cells Y grows downward. Recover only when the client mob has dropped well below
            // the host's authoritative resting position. Never use this path to push a mob downward.
            var belowHostPx = currentY - predictedY;
            if (belowHostPx < ClientGroundedBelowHostRecoveryDistancePx)
                return false;

            if (System.Math.Abs(predictedX - currentX) > ClientGroundedBelowHostRecoveryMaxHorizontalDriftPx)
                return false;

            // Wait until the host has effectively landed. This avoids fighting legitimate vanilla
            // falls, jumps, drop attacks, and knock-backs.
            return System.Math.Abs(hostVelocityYPx) <= ClientGroundedBelowHostRecoveryMaxHostVerticalSpeedPx;
        }

        private static double ToPredictionPixelsPerFrame(double velocity)
        {
            if (!double.IsFinite(velocity))
                return 0.0;

            // Dead Cells entity velocity is normally expressed in case fractions per frame. A few
            // proxy/game revisions expose already-scaled values, so avoid multiplying obvious pixel
            // velocities a second time.
            return System.Math.Abs(velocity) <= 1.5
                ? velocity * PixelsPerCase
                : velocity;
        }

        private static bool ShouldPreserveClientAttackMotion(Mob mob)
        {
            if (mob == null)
                return false;

            if (HasLocalQueuedOrChargingSkill(mob))
                return true;

            try
            {
                var motion =
                    System.Math.Abs(mob.dx) +
                    System.Math.Abs(mob.bdx) +
                    System.Math.Abs(mob.dy) +
                    System.Math.Abs(mob.bdy);
                return motion > 0.02;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldProcessClientVisualState(Mob mob)
        {
            if (mob == null || OwnsOutro(mob))
                return false;
            if (BossSyncHelpers.IsBossMob(mob))
            {
                // A dead or dying boss belongs entirely to its native death sequence; forcing
                // host visuals onto it can hold the victory cinematic's end conditions hostage.
                bool dyingBoss;
                try { dyingBoss = mob.destroyed || mob.life <= 0; }
                catch { dyingBoss = true; }
                if (dyingBoss)
                    return false;

                // While a boss-intro cinematic runs locally, the cine script owns the boss.
                // Interpolating/snapping it to the host's live fight position (the Hand of the
                // King WALKS IN during his intro) or forcing host anims makes the cine's end
                // conditions unreachable — letterboxed camera and control lock for the whole
                // fight. Life sync is applied before this gate, so HP truth still flows during
                // the cinematic; full visual sync resumes the frame the cine ends.
                return !WorldSync.IsLocalBossIntroCineActive();
            }
            if (HasValidLivingPlayerCombatTarget(mob))
                return true;
            if (IsClientNetworkAttackActive(mob))
                return true;

            if (TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent))
            {
                if (isOnScreen || !isOutOfGame || onScreenRecent > 0.0)
                    return true;
            }

            return false;
        }

        // Vanilla redraws the bar from life every postUpdate. An older snapshot
        // between the local impact and its confirmation made it flash back to
        // full. Adjust the fill only, after vanilla has computed its layout.
        private static void DrawPendingHit(Mob mob)
        {
            MobBarPreview hit;
            lock (Sync)
            {
                if (!clientBarPreviews.TryGetValue(mob, out hit)) return;
                if (!clientMobHealth.TryGetValue(mob, out var health) ||
                    !hit.Applies(health, Environment.TickCount64))
                {
                    clientBarPreviews.Remove(mob);
                    return;
                }
            }
            if (mob.life != hit.From || mob.maxLife != hit.Max ||
                mob.lifeBar is not { bar: { } fill } bar || bar.lastV != hit.From) return;
            if (!bar.visible)
            {
                if (hit.From != hit.Max || dc.ui.Console.Class.ME?.flags.exists(dc.ui.Console.Class.HIDE_UI) == true)
                    return;
                bar.visible = bar.bg.visible = bar.outline.visible = bar.lastMax.visible = fill.visible = true;
                if (bar.lines is { } lines)
                    for (int i = 0; i < lines.length; i++)
                        if (lines.getDyn(i) is dc.h2d.Object line) line.visible = true;
            }
            fill.scaleX *= (double)hit.To / hit.From;
        }

        private static void ApplyAuthoritativeLifeState(Mob mob, int targetLife, int targetMaxLife)
        {
            if (mob == null || mob.destroyed || IsPendingReplicaDeath(mob) || OwnsOutro(mob)) return;
            int maximum = targetMaxLife > 0 ? targetMaxLife : mob.maxLife;
            int life = maximum > 0 ? System.Math.Clamp(targetLife, 0, maximum) : System.Math.Max(0, targetLife);
            bool changed = mob.life != life;
            if (targetMaxLife > 0)
                BossHpScaling.SetMaximum(mob, targetMaxLife);
            if (life <= 0 && !BossSyncHelpers.IsBossMob(mob) && IsClient(LobbySession.NetRef))
            {
                QueueReplicaDeath(mob);
                return;
            }
            if (changed) mob.life = life;
            if (!BossSyncHelpers.IsBossMob(mob)) return;
            if (life <= 0) MarkClientBossAuthoritativeZeroLife(mob);
            else if (changed)
            {
                ClearClientBossAuthoritativeZeroLife(mob);
                MarkClientBossPresentationLease(mob);
            }
        }

        private static void ApplyClientAnimationStateBeforeUpdate(Mob self)
        {
            ClientMobState target;
            var shouldApplyAnimThisFrame = true;
            lock (Sync)
            {
                self = ClientReplicaLocked(self);
                if (!clientMobTargets.TryGetValue(self, out target) ||
                    !clientMobHealth.TryGetValue(self, out var health) || health.Life <= 0)
                    return;

                shouldApplyAnimThisFrame = ShouldApplyClientAnimationForFrameLocked(self);
            }

            // While a boss-intro cinematic is running locally, the cine script owns the boss.
            // Forcing the host's (already-fighting) animation payload onto it here kept the
            // intro from ever reaching its end conditions — letterbox and control lock held
            // forever for the second player into the arena (reported on Death). Sync resumes
            // on the first frame after the cine ends.
            if (BossSyncHelpers.IsBossMob(self) && WorldSync.IsLocalBossIntroCineActive())
                return;

            if (!ShouldProcessClientVisualState(self))
                return;

            // The host's missed grab has no hand track. Replacing a local
            // catch with it makes vanilla release this Hero before the drain.
            if (self is dc.en.mob.boss.Dooku { grabbedHero: not null } or
                dc.en.mob.boss.Queen { grabbedHero: not null }) return;

            var responsiveDir = ComputeResponsiveFacingDir(self, target);
            if (responsiveDir != 0)
            {
                self.dir = responsiveDir;
                if (self is dc.en.mob.Skull skull) skull.moveDir = responsiveDir;
            }

            if (!shouldApplyAnimThisFrame)
                return;

            var boss = BossSyncHelpers.IsBossMob(self);
            var charging = HasLocalQueuedOrChargingSkill(self);
            if (!boss && (charging || IsClientNetworkAttackActive(self)))
            {
                if (!TryGetParsedAnimPayloadCached(target.AnimPayload, out var host)) return;
                if (EnemyWindup.IsWindup(host.Group))
                {
                    // Native prepare already displayed this cue. Don't restart it
                    // between the end of the local timer and the host's release.
                    if (self.spr?.groupName?.ToString() == host.Group)
                    {
                        lock (Sync) clientLastAppliedAnimPayloadByMob[self] = target.AnimPayload;
                    }
                    return;
                }

                // Movement can keep an attack active well past release (notably
                // on flyers). Only correct an obsolete, previously seen wind-up.
                // Never execute another skill or change the movement/AI lease.
                if (charging || !EnemyWindup.IsLocomotion(host.Group)) return;
                string? prior;
                lock (Sync) clientLastAppliedAnimPayloadByMob.TryGetValue(self, out prior);
                if (prior == null || !TryGetParsedAnimPayloadCached(prior, out var seen) ||
                    !EnemyWindup.CanResume(seen.Group, self.spr?.groupName?.ToString(), host.Group))
                    return;
            }
            else if (charging)
                return;

            if (ApplyAnimPayload(self, target.AnimPayload) && boss)
                MarkClientBossSkillCallbackLease(self);
        }

        private static bool ShouldApplyClientAnimationForFrameLocked(Mob mob)
        {
            if (mob == null)
                return true;

            try
            {
                var level = mob._level ?? currentLevel;
                if (level == null)
                    return true;

                var frame = level.ftime;
                if (clientLastAnimationApplyFrameByMob.TryGetValue(mob, out var lastFrame) &&
                    lastFrame == frame)
                {
                    return false;
                }

                clientLastAnimationApplyFrameByMob[mob] = frame;
                return true;
            }
            catch
            {
                return true;
            }
        }

        private static bool ApplyAnimPayload(Mob mob, string? payload)
        {
            if (mob == null || mob is dc.en.mob.boss.Giant || mob.life <= 0 || mob.destroyed)
                return false;

            var safePayload = payload ?? string.Empty;
            
            // For bosses, force animation sync even if the payload is the same
            // This ensures boss transformations and phase changes are visually synced
            if (BossSyncHelpers.IsBossMob(mob) && !string.IsNullOrWhiteSpace(safePayload))
            {
                return ApplyBossAnimPayloadForce(mob, safePayload);
            }
            lock (Sync)
            {
                if (clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!TryGetParsedAnimPayloadCached(safePayload, out var parsed))
                return false;

            var spr = mob.spr;
            if (spr == null)
                return false;

            var animManager = GetMobAnimManager(mob);
            if (animManager == null)
                return false;

            try
            {
                var top = GetTopAnimInstance(animManager);
                var currentGroup = top?.group?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(currentGroup))
                    currentGroup = spr.groupName?.ToString() ?? string.Empty;

                if (!string.Equals(currentGroup, parsed.Group, StringComparison.Ordinal))
                {
                    // A host anim name the local lib does not contain (lib swapped mid-transition,
                    // different asset variant) must be skipped, not handed to slib to throw on.
                    if (!SpriteHasAnimGroup(spr, parsed.Group))
                        return false;

                    animManager.play(parsed.Group.AsHaxeString(), null, null).loop(null);
                    top = GetTopAnimInstance(animManager);
                }

                if (top != null)
                {
                    if (top.reverse != parsed.Reverse)
                        top.reverse = parsed.Reverse;
                    if (System.Math.Abs(top.speed - parsed.Speed) > ClientAnimSpeedEpsilon)
                        top.speed = parsed.Speed;
                }
            }
            catch
            {
                return false;
            }

            // Cache only after the sprite and animation manager accepted the payload. Boss and
            // helper proxies can receive their first host snapshot before native graphics finish
            // initialization; caching that failed attempt permanently hid later phase animations.
            lock (Sync)
                clientLastAppliedAnimPayloadByMob[mob] = safePayload;

            return true;
        }
    }
}

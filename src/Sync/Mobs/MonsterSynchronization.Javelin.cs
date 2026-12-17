using System.Runtime.CompilerServices;
using dc.en;
using dc.en.bu;
using dc.en.mob;
using dc.tool.skill;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string JavelinStart = OldSkillPreparePacketPrefix + "javelinThrow";
    private const string JavelinRelease = OldSkillChargeCompletePacketPrefix + "javelinThrow";
    private const string JavelinLand = "@javelin:land";
    private const string JavelinWarpStart = OldSkillPreparePacketPrefix + "teleport";
    private const string JavelinWarp = OldSkillChargeCompletePacketPrefix + "teleport";

    private static bool IsJavelinSkill(Mob owner, string id) =>
        owner is JavelinSnake && id is "javelinThrow" or "teleport";

    private static void PrepareJavelinReplay(OldMobSkill skill)
    {
        // prepare() alone skips the native selection of the hit area. Force
        // the normal fallback area when the hero has already moved away.
        skill.resetCoolDown();
        if (!TryPrepareClientOldSkillOnOwnerTarget(skill, true, null)) skill.prepare(null);
    }

    private static bool HasJavelin(JavelinSnake snake) =>
        !snake.destroyed && snake._level != null &&
        snake.stuckInGroundJavelin is { destroyed: false } ammo &&
        WorldSync.SameRuntimeObject(ammo.fromMob, snake) &&
        WorldSync.SameRuntimeObject(ammo._level, snake._level);

    private static bool RefreshJavelinTarget(JavelinSnake snake)
    {
        bool Present(dc.Entity? target) => target is { destroyed: false } &&
            WorldSync.SameRuntimeObject(snake._level, target._level) &&
            (!IsKnownPlayerEntity(target) || IsPreservablePlayerCombatTargetForMob(snake, target));
        if (Present(snake.aTarget)) return true;
        if (snake.aTarget != null) snake.setAttackTarget(null);
        if (!Present(snake.nemesisTarget)) snake.nemesisTarget = null;
        TryAssignHostAttackTarget(snake, nextStrike: true);
        return Present(snake.aTarget);
    }

    private static void InstallJavelinSkills(Hook_JavelinSnake.orig_initSkills orig, JavelinSnake snake)
    {
        orig(snake);
        var shot = snake.getOldSkill("javelinThrow".AsHaxeString());
        var warp = snake.getOldSkill("teleport".AsHaxeString());
        if (shot == null || warp == null) return;

        // Vanilla snapshots aTarget during the wind-up and resets the point
        // on release. A replica may be seeing a later frame of a falling hero.
        if (shot.dynOnChargeStart is { } begin)
            shot.dynOnChargeStart = () =>
            {
                // A previous interrupted cast never ran the release reset.
                if (WorldSession is { IsHost: true }) snake.hasJavelinTarget = false;
                begin.Invoke();
            };
        if (shot.dynOnCharging is { } aim)
            shot.dynOnCharging = progress =>
            {
                if (WorldSession is { } net)
                {
                    if (!net.IsHost) return;
                    if (!snake.hasJavelinTarget && !RefreshJavelinTarget(snake))
                    {
                        shot.interrupt();
                        return;
                    }
                }
                aim.Invoke(progress);
            };
        if (shot.dynOnChargeComplete is { } launch)
            shot.dynOnChargeComplete = () =>
            {
                if (WorldSession is { } net &&
                    ((!net.IsHost && !WorldSync.SameRuntimeObject(shot, _bossRelease)) ||
                     !snake.hasJavelinTarget || snake.destroyed || snake._level == null)) return;
                launch.Invoke();
            };

        // All three native callbacks dereference the planted spear. It may
        // disappear during charge, e.g. on a fatal fall or room change.
        if (warp.dynOnChargeStart is { } announce)
            warp.dynOnChargeStart = () =>
            {
                if (WorldSession == null || HasJavelin(snake)) announce.Invoke();
            };
        if (warp.dynOnCharging is { } warn)
            warp.dynOnCharging = progress =>
            {
                if (WorldSession != null && !HasJavelin(snake))
                {
                    warp.interrupt();
                    return;
                }
                warn.Invoke(progress);
            };
        if (warp.dynOnChargeComplete is { } arrive)
            warp.dynOnChargeComplete = () =>
            {
                if (WorldSession is { } net &&
                    ((!net.IsHost && !WorldSync.SameRuntimeObject(warp, _bossRelease)) ||
                     !HasJavelin(snake))) return;
                // Facing is chosen at arrival, independently of the frozen aim.
                if (WorldSession is { IsHost: true }) RefreshJavelinTarget(snake);
                arrive.Invoke();
            };
    }

    private static bool IsActiveJavelin(dc.Entity entity) =>
        entity is Javelin { destroyed: false, parent: JavelinSnake { destroyed: false, life: > 0 } snake } &&
        WorldSync.SameRuntimeObject(snake.currentJavelinBullet, entity) &&
        WorldSync.SameRuntimeObject(snake._level, entity._level);

    // A suspended room normally discards new projectiles to avoid replaying
    // a volley on return. This projectile is also the snake's destination.
    // Step its native physics on its original layer, once per remote tick.
    private static void StepRemoteJavelin(JavelinSnake snake, int steps)
    {
        if (snake.currentJavelinBullet is not { } bullet || !IsActiveJavelin(bullet)) return;
        PromoteMobToSyncVisibleState(bullet);
        bullet.preUpdate();
        for (int i = 0; i < steps && !bullet.destroyed; i++)
            if (bullet.canUpdate()) bullet.fixedUpdate();
        if (!bullet.destroyed) bullet.postUpdate();
    }

    private sealed class JavelinFlight
    {
        public int Sequence;
        public int NearbySeats;
        public long ReleasedAt;
        public long LandedAt;
        public NetNode.MobAttack? Pending;
        public long Deadline;
        public long WakeReady;
        public bool ClearOnWake;
        public bool StoppedLocally;
        public MobFoot ReleasePosition;
        // -1 in flight, 0 consumed, otherwise the cell of the planted spear.
        public int Cell;
    }

    private static int _nextJavelin;
    private static readonly ConditionalWeakTable<JavelinSnake, JavelinFlight> JavelinFlights = new();

    private static int JavelinCell(int x, int y) =>
        x is >= 0 and <= 32767 && y is >= 0 and <= 65535 ? (x << 16) | y : 0;

    private static bool EncodeJavelin(JavelinSnake snake, string cue, ref int data)
    {
        switch (cue)
        {
            case JavelinRelease:
                // Read the projectile's frozen world point, not the current victim.
                if (snake.currentJavelinBullet is not { destroyed: false, target: { } point }) return false;
                data = JavelinCell((int)(point.x / MobFoot.Cell), (int)(point.y / MobFoot.Cell));
                if (data <= 0) return false;
                var flight = JavelinFlights.GetOrCreateValue(snake);
                flight.Sequence = ++_nextJavelin;
                flight.ReleasedAt = System.Environment.TickCount64;
                flight.NearbySeats = 0;
                for (int id = 2; id <= CoopParty.Capacity; id++)
                    if (NearJavelin(snake, id)) flight.NearbySeats |= 1 << id;
                flight.Cell = -1;
                flight.LandedAt = 0;
                return true;
            case JavelinWarpStart:
                if (!HasJavelin(snake)) return false;
                data = JavelinCell(snake.stuckInGroundJavelin.cx, snake.stuckInGroundJavelin.cy);
                return data > 0;
            case JavelinWarp:
                if (snake.javelinAndTeleportPhase || snake.stuckInGroundJavelin != null) return false;
                data = JavelinCell(snake.cx, snake.cy);
                JavelinFlights.GetOrCreateValue(snake).Cell = 0;
                ForceEnemyState(snake);
                return data > 0;
            default:
                return true;
        }
    }

    private static void TrackJavelinFlight(Hook_JavelinSnake.orig_postUpdate orig, JavelinSnake snake)
    {
        orig(snake);
        if (snake.destroyed || snake.life <= 0 || WorldSession is not { } net ||
            !JavelinFlights.TryGetValue(snake, out var flight)) return;
        if (!net.IsHost)
        {
            if ((!flight.ClearOnWake && !flight.Pending.HasValue) || IsMobCulledLocally(snake)) return;
            if (flight.ClearOnWake)
            {
                // postUpdate may run several times inside one physics step.
                // Let vanilla finish its wake and target reset before starting
                // a buffered telegraph. A confirmed release always supersedes it.
                flight.ClearOnWake = false;
                flight.WakeReady = System.Environment.TickCount64 + 32;
                RemoveJavelin(snake);
                return;
            }
            if (flight.Pending is not { } cue) return;
            if (cue.SkillId is JavelinStart or JavelinWarpStart && System.Environment.TickCount64 < flight.WakeReady) return;
            flight.Pending = null;
            if (System.Environment.TickCount64 <= flight.Deadline && !IsSyncQuiescedForTransition() &&
                TryGetMobSyncId(snake, out int id) && id == cue.Index &&
                TryGetCurrentLevelIdentityToken(out int generation) && generation == cue.Generation)
                TryQueueClientMobAttack(snake, cue);
            return;
        }
        if (flight.Cell == 0 || snake.currentJavelinBullet is { destroyed: false }) return;
        int cell = HasJavelin(snake) ? JavelinCell(snake.stuckInGroundJavelin.cx, snake.stuckInGroundJavelin.cy) : 0;
        if (cell == flight.Cell) return;
        if (cell > 0 && flight.Cell < 0)
        {
            // Let a remote impact reach us before correcting the visual anchor.
            // The host's charge timer and actual ground collision are untouched.
            long now = System.Environment.TickCount64;
            if (flight.LandedAt == 0) flight.LandedAt = now;
            if (now - flight.LandedAt < 220) return;
        }
        flight.Cell = cell;
        TrySendHostMobAttack(snake, JavelinLand, false, cell);
    }

    private static bool AcceptJavelinCue(JavelinSnake snake, NetNode.MobAttack cue)
    {
        if (cue.SkillId is not (JavelinStart or JavelinRelease or JavelinLand or JavelinWarpStart or JavelinWarp))
            return true;
        var flight = JavelinFlights.GetOrCreateValue(snake);
        if (cue.SkillId == JavelinRelease && cue.AttackSeq <= flight.Sequence) return false;
        // A high-latency stop report can cross the initial landing correction.
        // Keep the victim's consumed spear gone unless an actual warp follows.
        if (cue.SkillId == JavelinLand && cue.Data is > 0 && flight.StoppedLocally) return false;
        if (cue.SkillId is JavelinStart or JavelinRelease) flight.StoppedLocally = false;
        flight.Pending = null;
        if (IsMobCulledLocally(snake))
        {
            // A spear planted while visible may have been consumed off camera.
            flight.ClearOnWake = true;
            if (cue.SkillId == JavelinLand && cue.Data is > 0)
            {
                // The landing is persistent until consumed. A returning player
                // should see the spear before the teleport warning. Any newer
                // cue clears this entry, including a stop or an off-screen warp.
                flight.Pending = cue;
                flight.Deadline = long.MaxValue;
                return false;
            }
            // A camera move can lag the player's arrival. Keep at most one
            // nearby cue until vanilla wakes the actor. Never force a wake or
            // play a stale wind-up after the release, landing or next throw.
            int ttl = cue.SkillId switch
            {
                JavelinStart => 750,
                JavelinWarpStart => 400,
                JavelinRelease => 180,
                _ => 0
            };
            if (ttl > 0 && IsInHeroRoom(snake) && WorldSync.me is { } hero &&
                System.Math.Abs(hero.cx - snake.cx) <= 24 && System.Math.Abs(hero.cy - snake.cy) <= 16)
            {
                flight.Pending = cue;
                flight.Deadline = System.Environment.TickCount64 + ttl;
            }
            return false;
        }
        flight.ClearOnWake = false;
        if (cue.SkillId is JavelinRelease or JavelinWarp)
        {
            if (!double.IsFinite(cue.X) || !double.IsFinite(cue.Y) ||
                snake._level?.map is not { } map || cue.X < 0 || cue.X >= map.wid * MobFoot.Cell ||
                cue.Y <= 0 || cue.Y > map.hei * MobFoot.Cell) return false;
            flight.ReleasePosition = MobFoot.FromPixels(cue.X, cue.Y);
            if (cue.SkillId == JavelinRelease) flight.Sequence = cue.AttackSeq;
        }
        return true;
    }

    private static void AlignJavelinRelease(JavelinSnake snake, int direction, OldMobSkill? landing = null)
    {
        if (snake.destroyed || !JavelinFlights.TryGetValue(snake, out var flight)) return;
        if (direction is 1 or -1) snake.dir = direction;
        // Native teleport randomizes xr. Apply the exact position before
        // executeOnArea, otherwise edge hits differ until the next snapshot.
        var p = flight.ReleasePosition;
        if (landing != null)
        {
            if (snake.cx != p.Cx || snake.cy != p.Cy) return;
            // resetCharge clears this field if the replica was interrupted.
            if (landing.chargeArea == null && landing.areas is { length: > 0 } areas &&
                areas.getDyn(0) is dc.tool.Area area)
                landing.chargeArea = area;
        }
        snake.setPosCase(p.Cx, p.Cy, p.Xr, p.Yr);
    }

    private static void ReportJavelinStop(NetNode net, JavelinSnake snake)
    {
        if (snake.destroyed || !JavelinFlights.TryGetValue(snake, out var flight) ||
            flight.StoppedLocally || flight.Sequence <= 0 ||
            !TryGetMobSyncId(snake, out int id) || !TryGetCurrentLevelIdentityToken(out int generation)) return;
        flight.StoppedLocally = true;
        var update = new NetNode.MobEventUpdate(id, GetWorldX(snake), GetWorldY(snake), 0,
            SingleEvent($"javelinStop|{flight.Sequence}"), BuildMobStateTypeSignature(snake), generation);
        net.SendMobEvents(SingleUpdate(update));
    }

    private static bool NearJavelin(JavelinSnake snake, int seat) =>
        ResolveHostPlayerCombatEntity(seat) is { } hero &&
        WorldSync.SameRuntimeObject(snake._level, hero._level) &&
        System.Math.Abs(hero.cx - snake.cx) <= 32 && System.Math.Abs(hero.cy - snake.cy) <= 24;

    private static void ConsumeJavelinStops(NetNode net)
    {
        if (!net.TryConsumeMobAttacks(out var stops)) return;
        try
        {
            if (!TryGetCurrentLevelIdentityToken(out int generation)) return;
            foreach (var stop in stops)
            {
                if (stop.SkillId != "javelinStop" || stop.Generation != generation ||
                    !CoopParty.IsGuest(stop.TargetUserId)) continue;
                JavelinSnake? snake;
                lock (Sync) snake = ResolveTrackedMobBySyncIdLocked(stop.Index) as JavelinSnake;
                if (snake is not { destroyed: false, life: > 0 } ||
                    !JavelinFlights.TryGetValue(snake, out var flight) || flight.Cell == 0 ||
                    flight.Sequence != stop.AttackSeq)
                    continue;
                // A door position can arrive before the impact from the same
                // frame. Accept that throw's original nearby seats briefly.
                if (!NearJavelin(snake, stop.TargetUserId) &&
                    ((flight.NearbySeats & (1 << stop.TargetUserId)) == 0 ||
                     System.Environment.TickCount64 - flight.ReleasedAt > 1000)) continue;
                // Remote avatars do not consume native bullets on the host.
                // A stop only retires this throw. Damage stays on the victim.
                flight.Cell = 0;
                if (snake.getOldSkill("teleport".AsHaxeString()) is { chargeF: > 0 } warp)
                    warp.interrupt();
                RemoveJavelin(snake);
                TrySendHostMobAttack(snake, JavelinLand, false, 0);
            }
        }
        finally { NetNode.ReleaseConsumedList(stops); }
    }

    private static void RemoveJavelin(JavelinSnake snake)
    {
        if (snake.currentJavelinBullet is { destroyed: false } bullet) bullet.destroy();
        snake.currentJavelinBullet = null;
        if (HasJavelin(snake)) snake.stuckInGroundJavelin.destroy();
        snake.stuckInGroundJavelin = null;
        snake.javelinAndTeleportPhase = false;
    }

    private static bool BindJavelin(JavelinSnake snake, string cue, int? data)
    {
        if (snake.life <= 0 || !IsInHeroRoom(snake) || snake._level?.map is not { } map ||
            !DoesLevelMatchCurrentIdentityLocked(snake._level)) return false;
        if (cue == JavelinStart || (cue == JavelinLand && data is null or 0))
        {
            RemoveJavelin(snake);
            return cue == JavelinStart;
        }
        if (data is not > 0) return false;
        int x = data.Value >> 16, y = data.Value & 65535;
        if ((uint)x >= map.wid || (uint)y >= map.hei) return false;
        if (cue == JavelinRelease)
        {
            RemoveJavelin(snake);
            snake.javelinTargetCX = x;
            snake.javelinTargetCY = y;
            snake.hasJavelinTarget = true;
            return true;
        }

        // A local collision can stop the replica's projectile before it lands.
        // Restore only the inert anchor, never another damaging projectile.
        if (snake.currentJavelinBullet is { destroyed: false } bullet) bullet.destroy();
        snake.currentJavelinBullet = null;
        if (!HasJavelin(snake))
        {
            if (snake._infos is not { } info) return false;
            var ammo = new JavelinAmmo(snake._level, x, y, snake,
                info.glowInnerColor.GetValueOrDefault(), info.glowOuterColor.GetValueOrDefault());
            ammo.init();
            bool touch = false;
            ammo.disableAllPhysics(ref touch);
            ammo.cancelVelocities();
            ammo.stuckInWall = true;
            ammo.ang = ammo.baseAng = System.Math.Atan2(y - snake.cy + 3, x - snake.cx);
            ammo.setPosCase(x, y, 0.5, 1);
        }
        else if (snake.stuckInGroundJavelin.cx != x || snake.stuckInGroundJavelin.cy != y)
            snake.stuckInGroundJavelin.setPosCase(x, y, 0.5, 1);
        snake.javelinAndTeleportPhase = HasJavelin(snake);
        return cue != JavelinLand && snake.javelinAndTeleportPhase;
    }
}

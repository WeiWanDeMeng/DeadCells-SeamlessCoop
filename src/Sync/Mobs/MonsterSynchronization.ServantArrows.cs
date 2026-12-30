using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.tool.skill;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// The native archer stores the angle from her target back to her bow.
// Its sign is unrelated to which of the two bow offsets the sprite uses.
internal static class ServantArrow
{
    internal const string Packet = "@servant:arrow";
    private const int Scale = 1_000_000;
    private const int MaxCode = 1 + (int)(2 * Math.PI * Scale + .5);

    internal static int Encode(double radians, bool down)
    {
        if (!double.IsFinite(radians) || Math.Abs(radians) > Math.PI) return 0;
        int code = 1 + (int)Math.Round((radians + Math.PI) * Scale);
        return down ? code : -code;
    }

    internal static bool TryDecode(int? data, out double angle, out bool down)
    {
        int code = data.GetValueOrDefault();
        angle = 0;
        down = code > 0;
        if (code == 0 || code is < -MaxCode or > MaxCode) return false;
        angle = (Math.Abs(code) - 1) / (double)Scale - Math.PI;
        return true;
    }
}

public partial class MobsSynchronization
{
    // Airborne arrows are individual delayed shots. In vanilla each callback
    // tests telejumping, may be cancelled by landing, and reads the archer's
    // current position. The replica never runs TeleJump's AI. Publish what
    // actually left the bow, including diagonal chase shots and rush variants.
    private sealed class ServantVolley
    {
        public dc.libs._Delayer.Task? Shot;
        public bool Charging;
    }
    private static readonly ConditionalWeakTable<AmazonTactic, ServantVolley> ServantVolleys = new();
    [ThreadStatic] private static AmazonTactic? _releasedArrow;

    private static void InstallServantArrows()
    {
        Hook_Bullet.initOrigin += (orig, bullet, x, y) =>
        {
            orig(bullet, x, y);
            if (bullet is dc.en.bu.DookuBFireBall { speed: > 0 } fire &&
                fire.parent is dc.en.mob.boss.DookuBeast beast && WorldSession is { IsHost: true } &&
                Math.Abs(y - beast.skyBallYSpawnPos) < .01)
                SendBeastShot(beast, fire, PortableCore.BeastShot.Rain, fire.speed);
            if (bullet.parent is not AmazonTactic { destroyed: false, airShoot: true, telejumping: true } archer ||
                WorldSession is not { IsHost: true }) return;
            int shot = ServantArrow.Encode(archer.angle, archer.airShootIsDownAnim);
            if (shot != 0) TrySendHostMobAttack(archer, ServantArrow.Packet, false, shot);
        };
        // The chase callback also cancels a shot when the local Hero is too
        // close. The host already made that decision for this one projectile.
        Hook_AmazonBase.inBossRoom += (orig, sister) =>
            _releasedArrow != null && WorldSync.SameRuntimeObject(_releasedArrow, sister) || orig(sister);
    }

    private static void EndServantVolley(AmazonTactic archer)
    {
        if (!ServantVolleys.Remove(archer) || !archer.airShoot) return;
        archer.airShoot = false;
        archer.startHolding = false;
        archer.shootStarsFx = null;
        ReleaseReticle(archer.amazonAirShootArrowFx);
        archer.amazonAirShootArrowFx = null;
    }

    private static void ReceiveServantArrow(AmazonTactic archer, NetNode.MobAttack cue)
    {
        bool prepare = cue.SkillId == OldSkillPreparePacketPrefix + "airShoot";
        bool release = cue.SkillId == OldSkillChargeCompletePacketPrefix + "airShoot";
        bool projectile = cue.SkillId == ServantArrow.Packet;
        if (!prepare && !release && !projectile) return;
        double angle = 0;
        bool down = cue.Data == 1;
        if (projectile && !ServantArrow.TryDecode(cue.Data, out angle, out down)) return;
        if (WorldSession is not { IsHost: false } || archer.life <= 0 || archer.spr == null ||
            archer.fledChase || archer.playingDeathAnim || archer.playingPotionAnim ||
            archer._level?.game?.hero == null || archer._level.fx == null ||
            !IsInHeroRoom(archer) || !ValidSkillOrigin(archer, cue) ||
            IsMobCulledLocally(archer) && !IsInitializedArenaActor(archer) ||
            !TryGetMobOldSkill(archer, "airShoot", out var skill)) return;

        var volley = ServantVolleys.GetOrCreateValue(archer);
        // A new wind-up can precede the last arrow of the previous burst
        // by a few milliseconds. Keep the old shot until the new release.
        if (prepare || release || volley.Shot == null)
        {
            if (prepare || !volley.Charging || !archer.airShoot || archer.amazonAirShootArrowFx == null)
            {
                ReleaseReticle(archer.amazonAirShootArrowFx);
                archer.amazonAirShootArrowFx = null;
                TrySetClientMobAttackTarget(archer, cue.TargetUserId, cue.Dir, forceRetarget: true);
                ChargeServantBow(archer, skill, down);
                volley.Charging = true;
            }
            // dynOnExecute dereferences the load particle unconditionally.
            if (prepare || archer.amazonAirShootArrowFx == null) return;
            archer.airShootIsDownAnim = down;
            volley.Shot = CaptureServantShot(archer, skill);
            volley.Charging = false;
        }
        if (projectile && volley.Shot?.cb is { } fire)
            ReplayServantArrow(archer, cue, angle, down, fire);
    }

    private static void ChargeServantBow(AmazonTactic archer, OldSkill skill, bool down)
    {
        bool forced = archer.acrossBossRoomAirShootForced, vertical = archer.acrossBossRoomAirShootVertical;
        try
        {
            archer.acrossBossRoomAirShootForced = archer.acrossBossRoomAirShootVertical = down;
            skill.dynOnChargeStart?.Invoke();
            archer.airShootIsDownAnim = down;
        }
        finally
        {
            archer.acrossBossRoomAirShootForced = forced;
            archer.acrossBossRoomAirShootVertical = vertical;
        }
    }

    // Vanilla schedules identical callbacks sharing one attack and one
    // per-victim cooldown. Use its native arrow, hitbox, parry, VFX and SFX.
    // Keep that list off the real timeline so no local timer fires a duplicate.
    private static dc.libs._Delayer.Task? CaptureServantShot(AmazonTactic archer, OldSkill skill)
    {
        var timeline = archer.delayer;
        var queued = new dc.libs.Delayer(60.0);
        try
        {
            archer.delayer = queued;
            skill.dynOnExecute?.Invoke(1.0);
            return queued.delays is { length: > 0 } tasks ? tasks.getDyn(0) as dc.libs._Delayer.Task : null;
        }
        finally
        {
            archer.delayer = timeline;
            queued.destroy();
        }
    }

    private static void ReplayServantArrow(AmazonTactic archer, NetNode.MobAttack cue, double angle, bool down,
        HaxeProxy.Runtime.HlAction fire)
    {
        var previous = _releasedArrow;
        var foot = (archer.cx, archer.cy, archer.xr, archer.yr, archer.dir);
        var aim = (archer.telejumping, archer.airShoot, archer.airShootIsDownAnim, archer.acrossBossRoomAirShootForced,
            archer.airShootTargetX, archer.airShootTargetY, archer.angle);
        try
        {
            // Read the origin from this release rather than a later movement
            // snapshot. Do not run setPosPixel or disturb the interpolation.
            (archer.cx, archer.cy, archer.xr, archer.yr) = MobFoot.FromPixels(cue.X, cue.Y);
            if (cue.Dir is 1 or -1) archer.dir = cue.Dir;
            archer.telejumping = archer.airShoot = true;
            archer.airShootIsDownAnim = down;
            archer.acrossBossRoomAirShootForced = false;
            archer.airShootTargetX = archer.get_shootStartX() - Math.Cos(angle) * MobFoot.Cell;
            archer.airShootTargetY = archer.get_shootStartY() - Math.Sin(angle) * MobFoot.Cell;
            _releasedArrow = archer;
            fire.Invoke();
        }
        finally
        {
            _releasedArrow = previous;
            (archer.cx, archer.cy, archer.xr, archer.yr, archer.dir) = foot;
            (archer.telejumping, archer.airShoot, archer.airShootIsDownAnim, archer.acrossBossRoomAirShootForced,
                archer.airShootTargetX, archer.airShootTargetY, archer.angle) = aim;
        }
    }
}

using dc.en;
using dc.en.mob;
using SeamlessCoop.Ghost;
using System.Runtime.CompilerServices;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The hidden branch in Mob.fixedUpdate only enumerates Hero instances.
    // Mirror its elite, affect and pending reveal guards for the remote players
    // already collected by the host activation pass.
    private const int RevealCooldown = 343932928;

    // awake() queues endAwake after a 0.1s fade. Several fixed updates, or
    // another state packet, can arrive before the native awaken flag changes.
    private static readonly ConditionalWeakTable<HauntedArmor, object> WakingArmor = new();

    private static void BeginArmorWake(Hook_HauntedArmor.orig_awake orig, HauntedArmor armor)
    {
        if (WorldSession == null || !IsSyncMob(armor))
        {
            orig(armor);
            return;
        }
        if (armor.life <= 0 || armor.awaken || !WakingArmor.TryAdd(armor, new object())) return;
        orig(armor);
        if (WorldSession is { IsHost: true }) ForceEnemyState(armor);
    }

    private static void CheckArmorProximity(HauntedArmor armor)
    {
        // HauntedArmor.fixedUpdate considers game.hero only. Use its native
        // platform, center-to-center range and detectability checks for guests.
        if (armor.awaken || WakingArmor.TryGetValue(armor, out _) ||
            armor._infos?.props?.near is not { } near || armor.get_pf() is not { } platform) return;
        foreach (var player in s_hostRemoteActivationPlayers)
        {
            if (!WorldSync.SameRuntimeObject(armor._level, player._level)) continue;
            double dx = armor.cx + armor.xr - player.cx - player.xr;
            double dy = armor.cy + armor.yr - player.cy - player.yr - (armor.hei - player.hei) / 48.0;
            if (dx * dx + dy * dy >= near * near ||
                !WorldSync.SameRuntimeObject(platform, player.get_pf()) || !player.canBeDetected()) continue;
            armor.awake();
            break;
        }
    }

    private static void CheckRemoteRevealer(Mob mob)
    {
        if (mob is HauntedArmor armor) CheckArmorProximity(armor);
        if (!mob.hidden || mob.elite || mob.hasAffect(8) || mob.cd.fastCheck.exists(RevealCooldown) ||
            mob._level?.game?.hero is not { } hero) return;

        foreach (var player in s_hostRemoteActivationPlayers)
        {
            if (player is not KingSkin king || !WorldSync.SameRuntimeObject(king._level, mob._level) ||
                !IsWithinRangeBox(mob, king, HostRemoteActivationRangeXPx, HostRemoteActivationRangeYPx))
                continue;

            // Both virtual methods take Hero. Keep the actual remote entity
            // for delayed emergence, threat attribution and facing.
            bool detected = KingWeaponSupport.WithKingContext(hero, king, () =>
            {
                if (!mob.canBeRevealedBy(hero)) return false;
                mob.revealer = king;
                mob.onDetectRevealer(hero);
                return true;
            });
            if (detected) break;
        }
    }

    private static string AppendAmbush(Mob mob, string payload)
    {
        // Fugitive has its own ambush, independent of Mob.hidden. Gravity
        // switches on for both partners before the sprite offset runs out.
        if (mob is Fugitive { hasGravity: true } lancer)
            return EnemyStage.WithAmbush(payload, lancer.sprYOffset > 0 ? "fd" : "fu");
        if (mob is HauntedArmor armor && (armor.awaken || WakingArmor.TryGetValue(armor, out _)))
            return EnemyStage.WithAmbush(payload, "aw");
        // A necromancer raises an existing body without assigning a Hero
        // revealer. Late observers need its current state, not the cast.
        if (mob is BootlegBase)
            return mob.hidden ? payload : EnemyStage.WithAmbush(payload, "up");
        if (!mob.hidden && mob.revealer != null)
            return EnemyStage.WithAmbush(payload, "rv");
        return mob is WormZombie or FlyZombie
            ? EnemyStage.WithAmbush(payload, mob.hidden ? "hid" : "up")
            : payload;
    }

    private static void ApplyAmbush(Mob mob, string? payload)
    {
        if (string.IsNullOrEmpty(payload) || mob.destroyed) return;
        if (mob is BootlegBase body)
        {
            // Native reveal also wakes the soul and clears the three dormant
            // affects. Never re-bury a living actor on a delayed snapshot.
            if (body.hidden && EnemyStage.HasAmbushTag(payload, "up")) body.reveal();
            return;
        }
        if (mob is Fugitive lancer)
        {
            bool clear = EnemyStage.HasAmbushTag(payload, "fu");
            if (clear || EnemyStage.HasAmbushTag(payload, "fd"))
                ReleaseFugitive(lancer, clear);
            return;
        }
        if (mob is HauntedArmor { awaken: false } armor && EnemyStage.HasAmbushTag(payload, "aw"))
        {
            if (!WakingArmor.TryGetValue(armor, out _)) armor.awake();
            return;
        }

        // Both constructors roll an independent 20% chance to start buried.
        // Do not replay an emergence for a mob that spawned above ground,
        // or rebury one whose detection has overtaken its spawn snapshot.
        if (mob is WormZombie or FlyZombie && mob.revealer == null)
        {
            if (!mob.hidden && !mob.elite && EnemyStage.HasAmbushTag(payload, "hid"))
            {
                mob.hide(mob is WormZombie ? 0.6 : 0.4);
                return;
            }
            if (mob.hidden && EnemyStage.HasAmbushTag(payload, "up"))
            {
                mob.hidden = false;
                mob.enableRepelling();
                mob.visible = true;
                return;
            }
        }

        if (!EnemyStage.HasAmbushTag(payload, "rv") || !mob.hidden ||
            mob.cd.fastCheck.exists(RevealCooldown) || mob._level?.game?.hero is not { } hero)
            return;

        // Reproduce native side effects (in particular Tick's arena doors)
        // exactly once, including on peers away when the fight began.
        mob.revealer = hero;
        mob.onDetectRevealer(hero);
    }

    private static void DropFugitivePair(Hook_Fugitive.orig_dropDown orig, Fugitive mob)
    {
        bool publish = WorldSession is { IsHost: true, HasRemote: true } && !mob.destroyed &&
            !mob.hasGravity && IsSyncMob(mob);
        orig(mob);
        if (!publish || !mob.hasGravity) return;
        ForceEnemyState(mob);
        // The native drop changes the partner directly, without a second callback.
        if (mob.friend is { destroyed: false, life: > 0, hasGravity: true } partner &&
            WorldSync.SameRuntimeObject(mob._level, partner._level)) ForceEnemyState(partner);
    }

    private static void ReleaseFugitive(Fugitive mob, bool clear)
    {
        // Safe even on an off-screen replica. Do not start a detection or
        // a skill here. A late falling snapshot must never re-hang a mob.
        if (!mob.hasGravity) mob.dropDown();
        if (clear && mob.sprYOffset > 0) mob.sprYOffset = 0;
    }

    private static bool AlignFugitiveAttack(Fugitive mob, NetNode.MobAttack cue)
    {
        var action = MovementAction(cue.SkillId);
        if (action is not ("charge" or "thrust") || action == cue.SkillId) return true;
        if (!CanReplayMovement(mob) || !ValidSkillOrigin(mob, cue) || !CanUpdateCharge(mob)) return false;
        if (action == "charge" && !HasFugitiveCharge(mob)) return false;

        // Both attacks require ground. A reliable wind-up can arrive before
        // the landing state. Use its foot position, never the next tile's
        // top edge (setPosPixel would leave get_pf() null for the charge).
        bool justDropped = !mob.hasGravity || mob.sprYOffset > 0;
        ReleaseFugitive(mob, true);
        RestoreChargeGround(mob, cue, justDropped);
        return action != "charge" || mob.get_pf() != null;
    }

    private static void RestoreChargeGround(Mob mob, NetNode.MobAttack cue, bool justDropped = false)
    {
        const int recentGround = 39845888;
        var cd = mob.cd;
        bool grounded = cd.fastCheck.exists(recentGround);
        if ((justDropped || !grounded || mob.get_pf() == null) &&
            MobPlacement.Resting(new LevelTerrain(mob._level.map), MobFoot.FromPixels(cue.X, cue.Y), out var feet))
        {
            mob.setPosCase(feet.Cx, feet.Cy, feet.Xr, feet.Yr);
            mob.dy = mob.bdy = 0;
            mob.fallStartY = feet.Y;
            // A position correction can bypass Entity.fixedUpdate's landing
            // frame. OldMobSkill.update interrupts the new wind-up immediately
            // unless the native quarter-second ground contact is present.
            if (!grounded && cd.cdList != null)
            {
                var timer = new dc.tool._Cooldown.CdInst(recentGround, cd.baseFps * 0.25);
                cd.fastCheck.set(recentGround, timer);
                cd.cdList.push(timer);
            }
        }
    }

    // The one-shot charge schedules movement and chargeFx.set_visible
    // 0.45s later. Interrupting its wind-up permanently disposes that FX.
    private static bool HasFugitiveCharge(Fugitive mob) =>
        mob.chargeFx is { destroyed: false } && mob.chargeHit != null && mob.move != null &&
        mob.delayer?.delays != null && mob._team?.opponentsIterator != null &&
        !mob.cd.fastCheck.exists(134217728);
}

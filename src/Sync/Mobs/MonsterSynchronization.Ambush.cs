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
        if (mob is HauntedArmor armor && (armor.awaken || WakingArmor.TryGetValue(armor, out _)))
            return EnemyStage.WithAmbush(payload, "aw");
        if (!mob.hidden && mob.revealer != null)
            return EnemyStage.WithAmbush(payload, "rv");
        return mob is WormZombie or FlyZombie
            ? EnemyStage.WithAmbush(payload, mob.hidden ? "hid" : "up")
            : payload;
    }

    private static void ApplyAmbush(Mob mob, string? payload)
    {
        if (string.IsNullOrEmpty(payload) || mob.destroyed) return;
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
}

using dc.en;
using dc.en.mob;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The hidden branch in Mob.fixedUpdate only enumerates Hero instances.
    // Mirror its elite, affect and pending reveal guards for the remote players
    // already collected by the host activation pass.
    private const int RevealCooldown = 343932928;

    private static void CheckRemoteRevealer(Mob mob)
    {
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
        if (!mob.hidden && mob.revealer != null)
            return EnemyStage.WithAmbush(payload, "rv");
        return mob is WormZombie or FlyZombie
            ? EnemyStage.WithAmbush(payload, mob.hidden ? "hid" : "up")
            : payload;
    }

    private static void ApplyAmbush(Mob mob, string? payload)
    {
        if (string.IsNullOrEmpty(payload) || mob.destroyed) return;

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

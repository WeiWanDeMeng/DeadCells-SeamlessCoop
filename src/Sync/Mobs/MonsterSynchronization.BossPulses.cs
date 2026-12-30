using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string BossPulse = "@boss:pulse";
    private const string EyeVolleyStop = "@beholder:stop-volley";
    [ThreadStatic] private static Beholder? _levellingEye;

    // Native spikesShoot / megaSpikesShoot schedule each follow-up on the
    // boss's cooldown list, independently of the initiating OldSkill.
    private static bool HasEyeVolley(Beholder eye) =>
        HasWallTimer(eye, SpikesTimer) || HasWallTimer(eye, MegaSpikesTimer);

    private static void StopEyeVolley(Beholder eye)
    {
        if (eye is { ready: true, isDying: false, life: > 0, destroyed: false } &&
            HasEyeVolley(eye) && IsInHeroRoom(eye) && DoesLevelMatchCurrentIdentityLocked(eye._level) &&
            !WorldSync.IsLocalBossIntroCineActive() && !OwnsOutro(eye))
            eye.onStun();
    }

    // The client advances these phases without running the host AI, hand
    // resets or tentacle spawns. Send the actual cast once, never a snapshot.
    private static void InstallBossPulses()
    {
        Hook_Collector.prepareDrink += (orig, boss) =>
        {
            orig(boss);
            SendBossPulse(boss);
        };
        Hook_Giant.onScream += (orig, boss) =>
        {
            orig(boss);
            // The entrance cinematic plays its own roar without screamBump.
            if (!boss.destroyed && boss._level?.game?.hasCinematic() == false)
                SendBossPulse(boss);
        };
        Hook_Beholder.onScream += (orig, boss) =>
        {
            orig(boss);
            // The last tentacle advances the phase. Earlier ones only roar.
            SendBossPulse(boss, WorldSync.SameRuntimeObject(_levellingEye, boss));
        };
        Hook_Beholder.onCooldownEnd += FireEyeBurst;
        Hook_Beholder.onStun += (orig, eye) =>
        {
            // prepareLevelUp interrupts the volley before the trip back to
            // centre. The scream at the end of that trip clears live spikes.
            bool firing = WorldSession is { IsHost: true, HasRemote: true } && HasEyeVolley(eye);
            orig(eye);
            if (eye.destroyed || !HasEyeVolley(eye)) EyeBursts.Remove(eye);
            if (firing && !eye.destroyed && eye.life > 0 && !HasEyeVolley(eye) && !OwnsOutro(eye))
                TrySendHostMobAttack(eye, EyeVolleyStop, false, eye.bossLevel);
        };
    }

    private static void SendBossPulse(Boss boss, bool transition = false)
    {
        if (WorldSession is { IsHost: true, HasRemote: true, WaitingForBossScene: false } &&
            !boss.destroyed && boss.life > 0 && boss.ready && !OwnsOutro(boss))
            TrySendHostMobAttack(boss, BossPulse, false, transition ? 1 : null);
    }

    private static void ReceiveBossPulse(Mob mob, NetNode.MobAttack cue)
    {
        if (mob is not Boss { ready: true, life: > 0 } boss || !IsInHeroRoom(boss) ||
            !DoesLevelMatchCurrentIdentityLocked(boss._level) || WorldSync.IsLocalBossIntroCineActive() ||
            WorldSync.IsLocalPlayerDowned() || WorldSync.me is not { destroyed: false, life: > 0 } hero)
            return;

        switch (boss)
        {
            case Giant giant:
                // Native screamBump stops movement and stuns after half a second.
                giant.onScream();
                break;
            case Beholder eye:
                // Includes its eight-cell distance check and spike cleanup.
                eye.onScream();
                if (cue.Data == 1) hero.setAffectS(5, 1.1, Ref<double>.Null, null);
                break;
            case Collector:
                // prepareDrink also increments drinkPhase and changes boss
                // resistances. Only replay its five-cell impact on this hero.
                double dx = GetWorldX(hero) - cue.X;
                double dy = GetWorldY(hero) - cue.Y + (boss.hei - hero.hei) * .5;
                if (dx * dx + dy * dy > 25 * PixelsPerCase * PixelsPerCase) return;
                hero.setAffectS(8, 1, Ref<double>.Null, null);
                hero.bump((dx < 0 ? -1 : 1) * (.6 + Random.Shared.NextDouble() * .2),
                    -.2 - Random.Shared.NextDouble() * .3, null);
                break;
        }
    }
}

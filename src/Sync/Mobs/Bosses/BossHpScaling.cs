using System.Runtime.CompilerServices;
using dc.en;

namespace SeamlessCoop.Mobs.Bosses;

public static class BossHpScaling
{
    private sealed class ScaleState
    {
        public int BaseMaxLife;
        public int AppliedMaxLife;
        public double AppliedMultiplier;
    }

    private static readonly ConditionalWeakTable<Mob, ScaleState> ScaleStates = new();

    // Entity.postUpdate draws the overhead bar using lifeBar.max, independent
    // of the maxLife used for combat and the boss HUD. A bar created later
    // reads maxLife in Entity.enableBar. Neither path needs Mob.initLife,
    // which would apply the game's elite/boss difficulty modifier again.
    internal static void SetMaximum(Mob mob, int maximum)
    {
        if (mob.maxLife != maximum) mob.maxLife = maximum;
        if (mob.lifeBar is { } bar && bar.max != maximum) bar.max = maximum;
    }

    // A gorger adds its native growth bonus to an already scaled maximum.
    // Scale only the new part, preserving damage dealt before evolution.
    internal static void ScaleGrowth(Mob mob, int before)
    {
        if (mob.life <= 0 || before <= 0) return;
        if (mob.maxLife > before && ScaleStates.TryGetValue(mob, out var scale) &&
            scale.AppliedMaxLife == before)
        {
            int deficit = System.Math.Max(0, mob.maxLife - mob.life);
            scale.BaseMaxLife += mob.maxLife - before;
            scale.AppliedMaxLife = BossSyncConstants.ScaleLife(
                scale.BaseMaxLife, 1, 1, scale.AppliedMultiplier).MaxLife;
            SetMaximum(mob, scale.AppliedMaxLife);
            mob.oldLife = mob.life = System.Math.Max(1, mob.maxLife - deficit);
        }
        if (mob.life > mob.maxLife) mob.life = mob.maxLife;
    }

    // An in-place elite promotion replaces an already scaled health pool.
    // New actors still go through the regular post-registration scaling pass.
    internal static bool ScalePromotion(Mob mob)
    {
        if (!ScaleStates.TryGetValue(mob, out var old) || old.AppliedMaxLife <= 0 ||
            mob.maxLife <= 0 || mob.maxLife == old.AppliedMaxLife) return false;
        ScaleForMultiplayer(mob);
        return true;
    }

    // The native clone skill writes a fraction of the *current*, already
    // scaled HP pool to both actors. Keep that pool intact when the next
    // spawn pass runs. A split before the first scaling pass needs no fix.
    internal static void InheritSplitHealth(Mob owner, Mob clone, int before)
    {
        if (before <= 0 || !ScaleStates.TryGetValue(owner, out var source) ||
            source.AppliedMaxLife != before || source.AppliedMultiplier <= 0) return;
        RememberPool(owner, source.AppliedMultiplier);
        RememberPool(clone, source.AppliedMultiplier);
    }

    internal static void RememberPool(Mob actor, double multiplier)
    {
        if (actor.destroyed || actor.maxLife <= 0 || !double.IsFinite(multiplier) || multiplier <= 0) return;
        int maximum = actor.maxLife;
        var state = ScaleStates.GetValue(actor, static _ => new ScaleState());
        state.BaseMaxLife = System.Math.Max(1, (int)System.Math.Round(maximum / multiplier));
        state.AppliedMaxLife = maximum;
        state.AppliedMultiplier = multiplier;
        SetMaximum(actor, maximum);
    }

    public static void ScaleForMultiplayer(Mob mob)
    {
        if (mob == null)
            return;

        // The host owns authoritative mob HP. Scaling client proxies locally can briefly create a
        // different max-life value and can multiply the same boss more than once before the first
        // host snapshot arrives.
        var net = SeamlessCoop.LobbySession.NetRef;
        if (net == null || !net.IsAlive || !net.IsHost)
            return;

        var playerCount = 1 + NetNode.ConnectedClientCount;

        try
        {
            var mult = BossSyncHelpers.GetHpMultiplierForMob(mob, playerCount);
            if (double.IsNaN(mult) || double.IsInfinity(mult) || mult <= 0)
                mult = 1.0;

            var currentMaxLife = System.Math.Max(1, mob.maxLife);
            var currentLife = System.Math.Clamp(mob.life, 0, currentMaxLife);
            var state = ScaleStates.GetValue(mob, static _ => new ScaleState());

            int baseMaxLife;

            if (state.AppliedMaxLife > 0 && currentMaxLife == state.AppliedMaxLife)
            {
                // This exact native object already carries our scaled value. Repeated calls from
                // registerEntity + entitiesPostCreate must be idempotent.
                if (System.Math.Abs(state.AppliedMultiplier - mult) <= 0.0001)
                {
                    SetMaximum(mob, state.AppliedMaxLife);
                    return;
                }

                baseMaxLife = System.Math.Max(1, state.BaseMaxLife);
            }
            else
            {
                // Vanilla may rewrite HP after entity registration or during a phase transition.
                // Treat the new value as the fresh baseline and preserve its current life ratio.
                baseMaxLife = currentMaxLife;
            }

            var (newLife, newMaxLife) = BossSyncConstants.ScaleLife(baseMaxLife, currentLife, currentMaxLife, mult);

            bool changed = mob.maxLife != newMaxLife || mob.life != newLife;
            SetMaximum(mob, newMaxLife);
            if (changed) mob.oldLife = mob.life = newLife;

            state.BaseMaxLife = baseMaxLife;
            state.AppliedMaxLife = newMaxLife;
            state.AppliedMultiplier = mult;
        }
        catch
        {
            // Boss HP scaling is optional. Never let a proxy/version mismatch break the fight.
        }
    }
}

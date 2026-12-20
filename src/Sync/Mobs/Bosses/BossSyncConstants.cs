namespace SeamlessCoop.Mobs.Bosses;

public static class BossSyncConstants
{
    public const bool DisableBossSyncTemporarily = false;
    internal static double GetBaseHpMultiplier(bool isBoss, int playerCount, EnemyHealthRules? rules = null) =>
        (rules ?? EnemyHealthRules.Default).Percent(isBoss, playerCount) / 100.0;

    internal static (int Life, int MaxLife) ScaleLife(int baseMaxLife, int life, int maxLife, double multiplier)
    {
        var maximum = (int)System.Math.Clamp(System.Math.Round(baseMaxLife * multiplier), 1, int.MaxValue);
        var ratio = System.Math.Clamp(life / (double)System.Math.Max(1, maxLife), 0.0, 1.0);
        // A smaller party can shrink a nearly depleted health pool. Only an
        // actual death should produce zero, never rounding during rescaling.
        int scaled = (int)System.Math.Round(maximum * ratio);
        return (life > 0 ? System.Math.Max(1, scaled) : 0, maximum);
    }
}

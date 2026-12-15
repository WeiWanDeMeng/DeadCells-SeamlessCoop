namespace SeamlessCoop.Mobs.Bosses;

public static class BossSyncConstants
{
    public const bool DisableBossSyncTemporarily = false;
    public const double BossHpMultiplierPerPlayer = 1.5;
    public const double RegularMobHpMultiplierPerPlayer = 0.8;

    internal static double GetBaseHpMultiplier(bool isBoss, int playerCount)
    {
        var perPlayer = isBoss ? BossHpMultiplierPerPlayer : RegularMobHpMultiplierPerPlayer;
        return playerCount > 1 ? 1.0 + (playerCount - 1) * perPlayer : 1.0;
    }

    internal static (int Life, int MaxLife) ScaleLife(int baseMaxLife, int life, int maxLife, double multiplier)
    {
        var maximum = System.Math.Max(1, (int)System.Math.Round(baseMaxLife * multiplier));
        var ratio = System.Math.Clamp(life / (double)System.Math.Max(1, maxLife), 0.0, 1.0);
        // A smaller party can shrink a nearly depleted health pool. Only an
        // actual death should produce zero, never rounding during rescaling.
        int scaled = (int)System.Math.Round(maximum * ratio);
        return (life > 0 ? System.Math.Max(1, scaled) : 0, maximum);
    }
}

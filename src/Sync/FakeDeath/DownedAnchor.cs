using SeamlessCoop.Mobs.MobsSynchronization;

namespace SeamlessCoop;

internal static class DownedAnchor
{
    // A jump can end on the first surface directly below the player. Do not
    // search down an entire shaft or cross another floor to find a landing.
    private const int MaxFallCells = 4;
    private const double FootTolerance = 0.5;

    internal static bool IsHazard(string? source)
    {
        // A missing/recycled AttackData source is not evidence of a trap.
        if (string.IsNullOrEmpty(source)) return false;
        if (source.Contains("Bullet", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Projectile", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Arrow", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Shot", StringComparison.OrdinalIgnoreCase)) return false;
        return source.Contains("Trap", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Spike", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Hazard", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Saw", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Lava", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Acid", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Crusher", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Valid(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) && x >= 0 && y > 0 && x < 1e7 && y < 1e7;

    // A hero can already be marked out of the simulation by the death hook.
    // Only a hazard or a genuinely invalid world position can justify using a teammate.
    internal static bool NeedsRescueFallback(bool hazard, double x, double y, int width, int height) =>
        hazard || !Valid(x, y) || (width > 0 && x >= width * MobFoot.Cell) ||
        (height > 0 && y >= height * MobFoot.Cell);

    // lastStablePt names the cell occupied by the hero, not the tile below.
    // Verify the actual surface in case the platform has since disappeared.
    internal static bool TryFallReturn<T>(T terrain, int cx, int cy, out MobFoot floor)
        where T : struct, IMobTerrain =>
        MobPlacement.Surface(terrain, new MobFoot(cx, cy, .5, 1), out floor);

    // A journal has no velocity. Keep short jumps in their own column,
    // but a long drop or a fatal fall needs a real previous foothold.
    internal static bool UsePreviousPlatform<T>(T terrain, double x, double y, bool falling,
        int stableX, int stableY, out MobFoot platform) where T : struct, IMobTerrain
    {
        platform = default;
        return (falling || !TryFloor(terrain, x, y, true, out _)) &&
               TryFallReturn(terrain, stableX, stableY, out platform);
    }

    internal static bool TryAtDeath<T>(T terrain, double x, double y, bool hazard, bool onLift,
        out double landingY) where T : struct, IMobTerrain
    {
        landingY = y;
        if (hazard || !Valid(x, y)) return false;
        // A rider is supported by the actual deck, not the bottom of the shaft.
        if (onLift) return true;
        if (!TryFloor(terrain, x, y, true, out var floor)) return false;
        if (floor.Y - y > FootTolerance) landingY = floor.Y;
        return true;
    }

    internal static bool TryFloor<T>(T terrain, double x, double y, bool allowDrop,
        out MobFoot floor) where T : struct, IMobTerrain
    {
        floor = default;
        if (!Valid(x, y)) return false;
        var start = MobFoot.FromPixels(x, y);
        // Offset floors can put the feet a few pixels below the cell boundary.
        var above = start with { Cy = start.Cy - 1, Yr = start.Yr + 1 };
        if (MobPlacement.Surface(terrain, above, out floor) &&
            (Math.Abs(floor.Y - y) <= FootTolerance || (allowDrop && floor.Y > y))) return true;

        int cells = allowDrop ? MaxFallCells : 0;
        for (int row = 0; row <= cells; row++)
        {
            var point = row == 0 ? start : start with { Cy = start.Cy + row, Yr = 0 };
            if (MobPlacement.Wall(terrain, point.Cx, point.Cy)) return false;
            if (!MobPlacement.Surface(terrain, point, out floor)) continue;
            double drop = floor.Y - y;
            return drop >= -FootTolerance && drop <= cells * MobFoot.Cell + FootTolerance;
        }
        return false;
    }
}

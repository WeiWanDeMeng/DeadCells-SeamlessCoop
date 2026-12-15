namespace SeamlessCoop.Mobs.MobsSynchronization;

// The game stores a creature's feet on the bottom edge of its current cell (yr = 1).
// setPosPixel(…, 1200) instead produces cy = 50 and yr = 0, inside the next tile.
internal readonly record struct MobFoot(int Cx, int Cy, double Xr, double Yr)
{
    internal const double Cell = 24;
    internal double X => (Cx + Xr) * Cell;
    internal double Y => (Cy + Yr) * Cell;

    internal static MobFoot FromPixels(double x, double y)
    {
        int cx = (int)Math.Floor(x / Cell);
        int cy = (int)Math.Ceiling(y / Cell) - 1;
        return new(cx, cy, x / Cell - cx, y / Cell - cy);
    }
}

internal interface IMobTerrain
{
    int Flags(int x, int y);
    double FloorRatio(int x, int y);
}

internal static class MobPlacement
{
    private const int Solid = 1, OneWay = 128, Slope = 512, Descending = 1024;
    private const double Tolerance = .02;
    private const double Step = MobFoot.Cell / 4;

    internal static bool Wall<T>(T grid, int x, int y) where T : struct, IMobTerrain
    {
        var flags = grid.Flags(x, y);
        return flags < 0 || ((flags & Solid) != 0 && (flags & (OneWay | Slope)) == 0);
    }

    internal static bool Surface<T>(T grid, MobFoot point, out MobFoot placed)
        where T : struct, IMobTerrain
    {
        placed = point;
        int flags = grid.Flags(point.Cx, point.Cy);
        int below = grid.Flags(point.Cx, point.Cy + 1);
        if (flags < 0 || below < 0 || Wall(grid, point.Cx, point.Cy)) return false;
        double yr;
        if ((flags & Slope) != 0 && ((below & OneWay) != 0 || point.Yr < 1))
            yr = (flags & Descending) != 0 ? point.Xr : 1 - point.Xr;
        else
        {
            if ((below & Solid) == 0) return false;
            yr = grid.FloorRatio(point.Cx, point.Cy);
        }
        if (!double.IsFinite(yr) || yr < 0 || yr > 1.5) return false;
        placed = point with { Yr = yr };
        return true;
    }

    private static bool Resting<T>(T grid, MobFoot host, out MobFoot floor)
        where T : struct, IMobTerrain
    {
        if (Surface(grid, host, out floor) && Math.Abs(floor.Y - host.Y) <= Tolerance)
            return true;
        // Some tiles offset the feet a fraction below the logical cell boundary.
        var above = host with { Cy = host.Cy - 1, Yr = host.Yr + 1 };
        return Surface(grid, above, out floor) && Math.Abs(floor.Y - host.Y) <= Tolerance;
    }

    private static bool ClearSegment<T>(T grid, MobFoot a, MobFoot b)
        where T : struct, IMobTerrain
    {
        var distance = Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
        if (distance > MobFoot.Cell * 3) return false;
        int count = Math.Max(1, (int)Math.Ceiling(distance / Step));
        for (int i = 1; i <= count; ++i)
        {
            var p = MobFoot.FromPixels(a.X + (b.X - a.X) * i / count, a.Y + (b.Y - a.Y) * i / count);
            if (Wall(grid, p.Cx, p.Cy)) return false;
        }
        return true;
    }

    // Only claim a landing when the *host* is stationary vertically and has support.
    // Never search down for a floor under a jumping, falling or flying enemy.
    internal static bool TryResolve<T>(T grid, double localX, double localY,
        double hostX, double hostY, double dy, double smoothX, double smoothY, bool discontinuity,
        out MobFoot result, out bool landed) where T : struct, IMobTerrain
    {
        result = default;
        landed = false;
        if (!InBounds(hostX, hostY) || !double.IsFinite(dy)) return false;
        var host = MobFoot.FromPixels(hostX, hostY);
        var from = InBounds(localX, localY) ? MobFoot.FromPixels(localX, localY) : host;
        var step = InBounds(smoothX, smoothY) ? MobFoot.FromPixels(smoothX, smoothY) : host;

        if (Math.Abs(dy) <= .003 && Resting(grid, host, out var floor))
        {
            landed = true;
            result = floor;
            if (discontinuity || Math.Abs(localY - hostY) > MobFoot.Cell / 2 ||
                Math.Abs(localX - hostX) > MobFoot.Cell * 1.5 || Wall(grid, from.Cx, from.Cy))
                return true;

            // Horizontal prediction ends at a wall or unsupported ledge. A large correction
            // between floors uses the complete host point, never one axis at a time.
            var x = Math.Clamp(step.X, hostX - Step, hostX + Step);
            var horizontal = MobFoot.FromPixels(x, hostY) with { Cy = floor.Cy, Yr = floor.Yr };
            if (Surface(grid, horizontal, out var candidate) &&
                Math.Abs(candidate.Y - floor.Y) <= Step &&
                ClearSegment(grid, from, candidate))
                result = candidate;
            return true;
        }

        if (Wall(grid, host.Cx, host.Cy)) return false;
        result = host;
        if (!discontinuity && !Wall(grid, from.Cx, from.Cy) &&
            Math.Abs(host.Y - step.Y) < MobFoot.Cell && Math.Abs(host.X - step.X) < MobFoot.Cell &&
            ClearSegment(grid, from, step) && ClearSegment(grid, step, host))
            result = step;
        return true;
    }

    private static bool InBounds(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) < 1e7 && Math.Abs(y) < 1e7;
}

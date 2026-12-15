using SeamlessCoop.Mobs.MobsSynchronization;
using LevelTerrain = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.LevelTerrain;

namespace SeamlessCoop;

internal static class DownedPlacement
{
    // The revive point is already in world coordinates. Keep feet on the bottom
    // of the walkable cell when the point is exactly on a tile boundary.
    internal static void Place(dc.Entity entity, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || entity.destroyed)
            return;

        var feet = MobFoot.FromPixels(x, y);
        // An offset surface (yr > 1) belongs to the open cell above the solid tile.
        // Keep both local and remote bodies in that cell without changing their world Y.
        if (feet.Yr <= 0.5 && entity._level?.map is { } map &&
            DownedAnchor.TryFloor(new LevelTerrain(map), x, y, false, out var floor) &&
            floor.Cy == feet.Cy - 1)
            feet = feet with { Cy = floor.Cy, Yr = feet.Yr + 1 };

        if (entity.cx == feet.Cx && entity.cy == feet.Cy &&
            Math.Abs(entity.xr - feet.Xr) < 1e-7 && Math.Abs(entity.yr - feet.Yr) < 1e-7)
            return;

        entity.setPosCase(feet.Cx, feet.Cy, feet.Xr, feet.Yr);
    }
}

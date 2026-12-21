using System.Runtime.InteropServices;
using dc.en;
using dc.hl.types;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Borrow the current level's arrays for a single update. Never retain a map across loads.
    // This uses the same checked ArrayBytes access as the input binding reader and avoids
    // calling LevelMap.getGroundYr through the unstable Ref<double> bridge.
    internal readonly struct LevelTerrain(dc.level.LevelMap map) : IMobTerrain
    {
        private readonly int _width = map.wid;
        private readonly int _height = map.hei;
        private readonly ArrayBytes_Int _tiles = map.collisions;
        private readonly ArrayBytes_Float _heights = map.groundYr;

        private int Index(int x, int y) =>
            (uint)x < (uint)_width && (uint)y < (uint)_height ? y * _width + x : -1;

        public int Flags(int x, int y)
        {
            int i = Index(x, y);
            return _tiles != null && (uint)i < (uint)_tiles.length && _tiles.bytes != 0
                ? Marshal.ReadInt32(_tiles.bytes, checked(i * 4)) : -1;
        }

        public double FloorRatio(int x, int y)
        {
            int i = Index(x, y);
            return _heights != null && (uint)i < (uint)_heights.length && _heights.bytes != 0
                ? BitConverter.Int64BitsToDouble(Marshal.ReadInt64(_heights.bytes, checked(i * 8)))
                : double.NaN;
        }
    }

    private static bool PlaceGravityReplica(Mob mob, ClientMobState target, double x, double y,
        out bool landed, bool followMotion = false)
    {
        landed = false;
        var map = mob._level?.map;
        if (map == null || !MobPlacement.TryResolve(new LevelTerrain(map), GetWorldX(mob), GetWorldY(mob),
            target.X, target.Y, target.Dy, x, y, target.ForcePositionSnap || target.ForceVerticalPositionSnap,
            out var feet, out landed, followMotion))
            return false;

        mob.setPosCase(feet.Cx, feet.Cy, feet.Xr, feet.Yr);
        if (landed)
        {
            mob.dy = mob.bdy = 0;
            mob.fallStartY = feet.Y;
        }
        return true;
    }
}

using SeamlessCoop.Interaction;

namespace SeamlessCoop;

internal static partial class RunResume
{
    private static readonly Dictionary<string, string> Fixtures = new(StringComparer.Ordinal);
    private static int _floor;

    private static void BeginFloor(int map)
    {
        if (_floor == map) return;
        Fixtures.Clear();
        _floor = map;
    }

    private static void ClearFloor() => BeginFloor(0);

    internal static void Remember(string key, string value)
    {
        if (Restoring || _active is not { Net.IsHost: true, Closed: false } a || a.Map != _floor ||
            _floor == 0 || Fixtures.Count >= 1000 || Fixtures.GetValueOrDefault(key) == value) return;
        Fixtures[key] = value;
        a.Revision++;
    }

    private static string[] SavedFixtures(int map) => _floor == map ? Fixtures.Values.ToArray() : [];

    private static void RestoreFixtures(int map, string[] items, bool host)
    {
        if (map != _floor || items.Length > 1000) return;
        int rift = NativeCheckpoint.PairedRift(map);
        foreach (var wire in items)
        {
            if (wire == null || wire.Length > 512 ||
                !InteractionSync.ReadPersistent(wire, map, out var key, false, rift) ||
                Fixtures.GetValueOrDefault(key) == wire) continue;
            Fixtures[key] = wire;
            if (!host) InteractionSync.ReadPersistent(wire, map, out _, true, rift);
        }
    }
}

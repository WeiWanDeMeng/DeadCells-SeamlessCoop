using System.Globalization;
using System.Text;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// Pending objects have no mob id yet. Use the same position and pack ordinal
// as the eventual WorldSpawn, including when only part of a nest remains.
internal readonly record struct SpawnSite(WorldSpawn Cell, string Kind, bool Elite, bool Instant, int X, int Y);

internal sealed record SpawnSites(int Generation, int Room, WorldSpawnKind Category, SpawnSite[] Sites)
{
    internal const string Prefix = "SCSITES|";
    private const int Limit = 512;

    // The only two placement pools with these flags in the game's mob table.
    // Never turn an arbitrary type name from a packet into a native factory.
    internal static bool Accepts(WorldSpawnKind category, string kind) => category switch
    {
        WorldSpawnKind.Egg => kind == "S_WallEggWorm",
        WorldSpawnKind.Statue => kind is "ClusterGrenader" or "Demon" or "Duelist" or "Golem" or
            "Grenader" or "Mage360" or "Rampager" or "Shielder" or "Zombie",
        _ => false
    };

    internal string Pack()
    {
        var text = new StringBuilder(Prefix);
        text.Append(CultureInfo.InvariantCulture, $"{Generation}|{Room}|{(int)Category}");
        foreach (var site in Sites)
        {
            int flags = (site.Elite ? 1 : 0) | (site.Instant ? 2 : 0);
            text.Append(CultureInfo.InvariantCulture,
                $"|{site.Cell.X},{site.Cell.Y},{site.Cell.Ordinal},{site.Kind},{flags},{site.X},{site.Y}");
        }
        return text.ToString();
    }

    internal static bool TryRead(string line, out SpawnSites plan)
    {
        plan = null!;
        if (line.Length > 20480 || !line.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var fields = line[Prefix.Length..].Split('|', Limit + 4);
        if (fields.Length < 3 || fields.Length > Limit + 3 ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int generation) ||
            generation <= 0 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int room) ||
            room > 0x40000000 || !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int raw) ||
            (WorldSpawnKind)raw is not (WorldSpawnKind.Statue or WorldSpawnKind.Egg)) return false;
        var category = (WorldSpawnKind)raw;
        var sites = new SpawnSite[fields.Length - 3];
        var cells = new HashSet<WorldSpawn>();
        for (int i = 0; i < sites.Length; i++)
        {
            var data = fields[i + 3].Split(',', 8);
            if (data.Length != 7 || !Accepts(category, data[3]) ||
                !ushort.TryParse(data[0], NumberStyles.None, CultureInfo.InvariantCulture, out var x) ||
                !ushort.TryParse(data[1], NumberStyles.None, CultureInfo.InvariantCulture, out var y) ||
                !ushort.TryParse(data[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) ||
                ordinal >= Limit || data[4] is not ("0" or "1" or "2" or "3") ||
                !ushort.TryParse(data[5], NumberStyles.None, CultureInfo.InvariantCulture, out var actualX) ||
                !ushort.TryParse(data[6], NumberStyles.None, CultureInfo.InvariantCulture, out var actualY)) return false;
            var cell = new WorldSpawn(category, x, y, ordinal);
            if (!cells.Add(cell)) return false;
            var instant = data[4] is "2" or "3";
            if (instant && category != WorldSpawnKind.Statue) return false;
            sites[i] = new(cell, data[3], data[4] is "1" or "3", instant, actualX, actualY);
        }
        plan = new(generation, room, category, sites);
        return true;
    }
}

using System.Globalization;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// Match the fixed shrine cell, not the elite's current (possibly teleported)
// position. The enclosing MOBREG already carries the map, seed and retry token.
internal sealed record ShrineCell(int X, int Y)
{
    internal const string Marker = "!shrine:";

    internal string Tag(string type) => FormattableString.Invariant($"{Marker}{X}:{Y}:{type}");

    internal static bool TryRead(string tag, out ShrineCell cell, out string type)
    {
        cell = null!;
        type = "";
        if (!tag.StartsWith(Marker, StringComparison.Ordinal)) return false;
        var fields = tag[Marker.Length..].Split(':', 3);
        if (fields.Length != 3 || !TryCell(fields[0], fields[1], out cell) ||
            string.IsNullOrWhiteSpace(fields[2]) || fields[2].StartsWith('!')) return false;
        type = fields[2];
        return true;
    }

    internal static bool TryCell(string sx, string sy, out ShrineCell cell)
    {
        cell = null!;
        if (!ushort.TryParse(sx, NumberStyles.None, CultureInfo.InvariantCulture, out var x) ||
            !ushort.TryParse(sy, NumberStyles.None, CultureInfo.InvariantCulture, out var y)) return false;
        cell = new(x, y);
        return true;
    }
}

internal readonly record struct ShrinePulse(int Generation, ShrineCell Cell, bool Spent, int Room = 0)
{
    internal string Pack() =>
        FormattableString.Invariant($"SCELITE|{Generation}|{Cell.X}|{Cell.Y}|{(Spent ? 1 : 0)}|{Room}");

    internal static bool TryParse(string payload, bool host, out ShrinePulse pulse)
    {
        pulse = default;
        if (payload.Length > 40) return false;
        var fields = payload.Split('|');
        if (fields.Length != 5 ||
            !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out int room) ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int generation) ||
            generation <= 0 || !ShrineCell.TryCell(fields[1], fields[2], out var cell) ||
            (fields[3] != "0" && (host || fields[3] != "1"))) return false;
        pulse = new(generation, cell, fields[3] == "1", room);
        return true;
    }
}

// A request may race another player's activation. Only the host starts the
// encounter. Clients play the cue once and wait for a particular live NetId.
internal sealed class ShrineVisit
{
    private long _retryAt;
    internal bool Attached { get; private set; }
    internal bool RestoreCulling;

    internal bool RequestDue(long now)
    {
        if (now < _retryAt) return false;
        _retryAt = now + 600;
        return true;
    }

    internal bool TryAttach(bool dead)
    {
        if (Attached || dead) return false;
        Attached = true;
        return true;
    }
}

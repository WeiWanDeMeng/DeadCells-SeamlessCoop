using System.Globalization;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// The native crystal is an interaction, not a Mob. Carry its full state on
// the protected enemy's reliable state stream, never on movement packets.
internal readonly record struct PylonState(int Id, int X, int Y, int Hp, int Max)
{
    internal string Pack() => FormattableString.Invariant($"py:{Id}:{X}:{Y}:{Hp}:{Max}");

    internal static bool TryRead(string token, out PylonState state)
    {
        state = default;
        var a = token.Split(':');
        if (a.Length != 6 || a[0] != "py" ||
            !int.TryParse(a[1], out var id) || id <= 0 ||
            !int.TryParse(a[2], out var x) || x is < 0 or > 65535 ||
            !int.TryParse(a[3], out var y) || y is < 0 or > 65535 ||
            !int.TryParse(a[4], out var hp) || hp <= 0 ||
            !int.TryParse(a[5], out var max) || max < hp) return false;
        state = new(id, x, y, hp, max);
        return true;
    }
}

internal readonly record struct PylonHit(int Sender, int Generation, int Room, int Owner, int Id, int Sequence, double Damage)
{
    internal string Pack() =>
        FormattableString.Invariant($"SCPYLON|{Generation}|{Room}|{Owner}|{Id}|{Sequence}|{Damage:R}");

    // Sender comes from the authenticated peer. Coordinates are never an id.
    internal static bool TryRead(string line, int sender, out PylonHit hit)
    {
        hit = default;
        if (line.Length > 108 || !CoopParty.IsGuest(sender)) return false;
        var a = line.Split('|');
        if (a.Length != 7 || a[0] != "SCPYLON" ||
            !int.TryParse(a[1], out var generation) || generation <= 0 ||
            !int.TryParse(a[2], out var room) || room is < 0 or > 0x40000000 ||
            !int.TryParse(a[3], out var owner) || owner <= 0 ||
            !int.TryParse(a[4], out var id) || id <= 0 ||
            !int.TryParse(a[5], out var seq) || seq <= 0 ||
            !double.TryParse(a[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var damage) ||
            !double.IsFinite(damage) || damage <= 0) return false;
        hit = new(sender, generation, room, owner, id, seq, damage);
        return true;
    }

    internal bool Targets(int generation, int room, int owner, int id) =>
        Generation == generation && Room == room && Owner == owner && Id == id;
}

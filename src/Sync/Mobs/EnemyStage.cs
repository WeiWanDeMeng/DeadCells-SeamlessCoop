using System.Globalization;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// A coin can be present on several peers. Report the local cumulative amount
// and evolve at the largest observed total, without multiplying it by party size.
internal readonly record struct GoldPickup(int Sender, int Generation, int Room, int Id, int Total)
{
    internal string Pack() => FormattableString.Invariant($"SCGOLD|{Generation}|{Room}|{Id}|{Total}");

    internal static bool TryRead(string line, int sender, out GoldPickup pickup)
    {
        pickup = default;
        if (line.Length > 52 || !CoopParty.IsGuest(sender)) return false;
        var fields = line.Split('|');
        if (fields.Length != 5 || fields[0] != "SCGOLD" ||
            !Number(fields[1], out var generation) || generation < 1 ||
            !Number(fields[2], out var room) ||
            !Number(fields[3], out var id) || id < 1 ||
            !Number(fields[4], out var total) || total is < 1 or > 1_000_000)
            return false;
        pickup = new(sender, generation, room, id, total);
        return true;
    }

    private static bool Number(string field, out int result) =>
        int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out result);

    internal static int Advance(Dictionary<int, int> totals, int id, int total)
    {
        totals.TryGetValue(id, out int prior);
        if (total <= prior) return 0;
        totals[id] = total;
        return total - prior;
    }
}

// Piggyback the native stage on the same reliable snapshot that sets HP.
// Extra is the gold threshold reached or the tentacle's current sweep.
internal readonly record struct EnemyStage(int Tier, int Extra)
{
    // Keep the boss's unlock flag independent from the two endpoints.
    // A buried arm has no active damage area, even en route to the edge.
    internal bool SweepEnabled => (Extra & 1) != 0;

    internal static int Sweep(bool enabled, bool exposed, int from, int to)
    {
        int flag = enabled ? 1 : 0;
        if (!exposed || from == to || (uint)from >= 32767 || (uint)to >= 32767) return flag;
        return ((from + 1) << 16) | ((to + 1) << 1) | flag;
    }

    internal bool TrySweep(int width, out int from, out int to)
    {
        from = (Extra >> 16) - 1;
        to = ((Extra >> 1) & 32767) - 1;
        return from != to && (uint)from < width && (uint)to < width;
    }

    // The ambush tag is always last. "up" and "hid" describe the initial
    // random roll, while "rv" means a native reveal actually took place.
    internal static string WithAmbush(string payload, string tag) =>
        payload.Length == 0 ? tag : payload + "." + tag;

    internal static bool HasAmbushTag(string payload, string tag)
    {
        int pos = payload.Length - tag.Length;
        return (pos == 0 || pos > 0 && payload[pos - 1] == '.') &&
            payload.EndsWith(tag, StringComparison.Ordinal);
    }

    internal string Append(string payload) =>
        payload + (payload.Length == 0 ? "" : ".") + FormattableString.Invariant($"ev:{Tier}:{Extra}");

    internal static bool TryRead(string? payload, out EnemyStage stage)
    {
        stage = default;
        if (payload == null) return false;
        foreach (Range part in payload.AsSpan().Split('.'))
        {
            var item = payload.AsSpan(part);
            if (!item.StartsWith("ev:", StringComparison.Ordinal)) continue;
            if (item.Length < 6 || item[3] is < '1' or > '3' || item[4] != ':' ||
                !int.TryParse(item[5..], NumberStyles.None, CultureInfo.InvariantCulture, out int extra))
                return false;
            stage = new(item[3] - '0', extra);
            return true;
        }
        return false;
    }
}

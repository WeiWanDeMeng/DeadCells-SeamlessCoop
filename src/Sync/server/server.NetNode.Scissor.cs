using System.Globalization;

public sealed partial class NetNode
{
    // Preserve the native source flags. Positive ids are the initial cut,
    // negative ids are that same swing's delayed follow-up.
    internal static string ScissorOrigin(HitSource source)
    {
        var flag = source.Direct ? (source.HeroScaling ? "d1" : "d0") : source.HeroScaling ? "1" : "0";
        return flag + "s" + source.ScissorSwing.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadScissorOrigin(ref string flag, out int swing)
    {
        swing = 0;
        int split = flag.IndexOf('s');
        if (split < 0) return true;
        if (split is not (1 or 2) || flag[0] == 'x' ||
            !int.TryParse(flag.AsSpan(split + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out swing)
            || swing is 0 or int.MinValue) return false;
        flag = flag[..split];
        return true;
    }
}

// The follow-up is earned by the attacker's own confirmed kill. A different
// swing, a second player's kill or an untouched bystander cannot grant it.
internal sealed class ScissorCuts
{
    private sealed class Swing
    {
        internal bool Triggered;
        internal readonly HashSet<int> Targets = [];
        internal long Expires;
    }

    private readonly Dictionary<(int Seat, int Room, int Swing), Swing> _cuts = [];

    internal void Record(int seat, int room, int swing, int id, bool killed, long now)
    {
        foreach (var (key, old) in _cuts)
            if (old.Expires <= now) _cuts.Remove(key);
        var index = (seat, room, swing);
        if (!_cuts.TryGetValue(index, out var cut))
            _cuts.Add(index, cut = new() { Expires = now + 5000 });
        if (killed) cut.Triggered = true;
        else cut.Targets.Add(id);
    }

    internal bool CanFinish(int seat, int room, int swing, int id, long now) =>
        _cuts.TryGetValue((seat, room, swing), out var cut) && cut.Triggered &&
        now < cut.Expires && cut.Targets.Remove(id);

    internal void Clear() => _cuts.Clear();
}

using System.Globalization;
using SeamlessCoop;

internal enum HuntAction { Throw, Reply, Extract }

// Only the host can allocate the replacement. No item or blueprint id comes
// from the wire: the thrower's own save decides which blueprint is available.
internal readonly record struct HuntPulse(HuntAction Action, int Owner, int Generation, int Room,
    int Target, int Replacement = 0)
{
    internal string Pack() =>
        FormattableString.Invariant($"SCHUNT|{(int)Action}|{Owner}|{Generation}|{Room}|{Target}|{Replacement}");

    internal static bool TryRead(string line, bool host, int sender, int self, out HuntPulse pulse)
    {
        pulse = default;
        if (line.Length > 64) return false;
        var fields = line[7..].Split('|');
        if (fields.Length != 6) return false;
        Span<int> n = stackalloc int[6];
        for (int i = 0; i < n.Length; i++)
            if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return false;
        if (!CoopParty.IsGuest(n[1]) || n[2] == 0 || n[3] > 0x40000000 || n[4] == 0 || n[5] == n[4])
            return false;
        var action = (HuntAction)n[0];
        if (host ? sender != n[1] || action is not (HuntAction.Throw or HuntAction.Extract) || n[5] != 0
                 : sender != 1 || action != HuntAction.Reply || n[1] != self) return false;
        pulse = new(action, n[1], n[2], n[3], n[4], n[5]);
        return true;
    }
}

public sealed partial class NetNode
{
    private readonly PendingQueue<HuntPulse> _pendingHunts = new(PendingInteractionLimit);

    private bool TryQueueHunt(string line, int? sender)
    {
        if (!line.StartsWith("SCHUNT|", StringComparison.Ordinal)) return false;
        if (HuntPulse.TryRead(line, _role == NetRole.Host, sender ?? 1, ID, out var pulse))
            lock (_sync) _pendingHunts.AddBounded(pulse, PendingInteractionLimit);
        return true;
    }

    internal bool TryConsumeHunts(out List<HuntPulse> pulses) => TryConsumePending(_pendingHunts, out pulses);

    internal void SendHunt(HuntPulse pulse) => SendRaw(pulse.Pack());
}

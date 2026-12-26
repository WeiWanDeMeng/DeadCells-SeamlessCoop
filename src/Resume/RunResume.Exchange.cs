using dc.pr;

namespace SeamlessCoop;

internal static partial class RunResume
{
    internal static bool NeedsReceipt(NetNode net) =>
        !net.IsHost && _active is { Closed: false } a && a.Net == net && a.Incarnation != Guid.Empty &&
        (a.Staged != null || a.Anchor != null);

    // Durable before publication. A guest that has put a weapon down cannot
    // reconnect with the old inventory once the host has accepted the offer.
    // Until the host sees the ticket the prior joint save remains authoritative.
    internal static bool TryRecordExchange(NetNode net, out Guid point)
    {
        point = Guid.Empty;
        if (!NeedsReceipt(net)) return true;
        var a = _active!;
        if (Game.Class.ME is not { } game || Restoring || a.WaitForWorld != Guid.Empty) return false;
        var id = Guid.NewGuid();
        try
        {
            if ((a.Staged ?? a.Anchor)?.Image.Map != a.Map) AnchorFloor(a, game);
            var copy = WithCharacter(a, game, id);
            if (copy == null) return false;
            RunFiles.RecordExchange(a.File, copy);
            point = id;
            return true;
        }
        catch (Exception ex)
        {
            Report(ex, "save inventory");
            return false;
        }
    }

    internal static void GroundChanged(NetNode net, int sender, Guid point)
    {
        if (_active is not { Closed: false } a || a.Net != net || !net.IsHost) return;
        a.Revision++;
        if (sender > 1 && point != Guid.Empty) a.Exchanges[sender] = point;
    }

    internal static RunMember[] IncludeExchanges(RunMember[] members, IReadOnlyDictionary<int, Guid> exchanges,
        int[] online, Guid point, IReadOnlySet<int>? played = null, Guid world = default) =>
        members.Select(m => m.Seat == 1 || online.Contains(m.Seat)
            ? m with { Point = point, OfflineWorld = Guid.Empty, OfflinePoint = Guid.Empty }
            : m with
            {
                Point = exchanges.GetValueOrDefault(m.Seat, m.Point),
                OfflineWorld = played?.Contains(m.Seat) == true ? world : m.OfflineWorld,
                OfflinePoint = played?.Contains(m.Seat) == true ? point : m.OfflinePoint
            }).ToArray();
}

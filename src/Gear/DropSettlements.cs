namespace SeamlessCoop;

// Owned by one SharedDrops instance (one session, run and attempt). A reliable
// Steam write can be rejected before enqueueing. Even a successful write needs
// a host receipt, since that receipt itself might fail to leave the host.
internal sealed class DropSettlements
{
    private const int RetryMs = 1500;
    private sealed class Pending(DropEvent result, long now)
    {
        internal readonly DropEvent Result = result;
        internal long Due = now + RetryMs;
    }

    private readonly Dictionary<Guid, Pending> _pending = new();
    internal bool HasPending => _pending.Count != 0;
    internal bool Contains(Guid id) => _pending.ContainsKey(id);

    internal void Track(DropEvent result, long now) => _pending.Add(result.Id, new(result, now));

    internal void Confirm(DropEvent receipt)
    {
        if (!_pending.TryGetValue(receipt.Id, out var pending)) return;
        var result = pending.Result;
        if (receipt.Seat != result.Seat || receipt.Ticket != result.Ticket ||
            receipt.Session != result.Session || receipt.Run != result.Run ||
            receipt.Attempt != result.Attempt || !receipt.InRoom(result.Map, result.Room)) return;
        if (receipt.Op == (result.Op == DropOp.Take ? DropOp.Gone : DropOp.Released))
            _pending.Remove(receipt.Id);
    }

    internal void Retry(long now, Action<DropEvent> send)
    {
        foreach (var entry in _pending.Values)
        {
            if (now < entry.Due) continue;
            entry.Due = now + RetryMs;
            send(entry.Result);
        }
    }
}

namespace SeamlessCoop.PortableCore;

// One instance per host launch. The transport supplies the seat, never the payload.
internal sealed class LaunchConfirmations
{
    private readonly HashSet<int> _queued = new();
    private readonly HashSet<int> _ready = new();

    internal void SetQueued(int seat, bool accepted)
    {
        if (!CoopParty.IsGuest(seat)) return;
        if (accepted) _queued.Add(seat);
        else _queued.Remove(seat);
    }

    internal bool MarkReady(int seat) => CoopParty.IsGuest(seat) && _ready.Add(seat);

    internal bool Covers(IReadOnlyCollection<int> connected)
    {
        if (connected.Count == 0) return false;
        foreach (var seat in connected)
            if (!_queued.Contains(seat) && !_ready.Contains(seat)) return false;
        return true;
    }
}

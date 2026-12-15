namespace SeamlessCoop.PortableCore;

// Keep the next unsent slot across repair passes. A pass visits each slot at
// most once, including mobs that no longer have an interested client.
internal struct MobResyncCursor
{
    private int _next;
    private int _remaining;
    private int _budget;

    internal void Begin(int count, int budget)
    {
        _remaining = count;
        _budget = budget;
        if (_next >= count) _next = 0;
    }

    internal bool TryVisit(int count, int sent, out int index)
    {
        index = _next;
        if (_remaining == 0 || sent >= _budget) return false;
        _remaining--;
        if (++_next == count) _next = 0;
        return true;
    }
}

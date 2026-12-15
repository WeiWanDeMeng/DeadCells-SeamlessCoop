namespace SeamlessCoop.Mobs.MobsSynchronization;

// Host decisions use the level's logical clock, never the number of displayed
// frames. All callers hold the mob registry lock. A level change clears the table.
internal sealed class MobSendPacing
{
    internal const double ActiveKeyframeFrames = 8;
    private struct Entry
    {
        public double? Wake;
        public double? Sent;
        public double? Full;
    }

    private readonly Dictionary<int, Entry> _entries = new();

    internal bool FirstWake(int id, double frame)
    {
        _entries.TryGetValue(id, out var entry);
        var prior = entry.Wake;
        // Refresh even on a suppressed wake so continuous off-screen culling
        // never creates a second periodic stream alongside the keyframes.
        entry.Wake = frame;
        _entries[id] = entry;
        return !prior.HasValue || frame < prior.Value || frame - prior.Value >= ActiveKeyframeFrames;
    }

    internal void Sent(int id, double frame, bool full)
    {
        _entries.TryGetValue(id, out var entry);
        entry.Sent = frame;
        if (full) entry.Full = frame;
        _entries[id] = entry;
    }

    internal bool NeedsKeyframe(int id, double frame, bool catchUp)
    {
        if (!_entries.TryGetValue(id, out var entry) || entry.Full is not double full || frame < full)
            return true;
        // Don't repeat a full dirty snapshot in the same flush. Steady-state
        // repair also skips mobs already covered by the active/boss pass.
        return catchUp ? frame - full >= ActiveKeyframeFrames : frame != full;
    }

    internal static double ActiveMoveFrames(bool boss) => boss ? 1 : 2;

    internal bool CanSendMovement(int id, double frame, double interval, string previous, string current)
    {
        if (!_entries.TryGetValue(id, out var entry) || entry.Sent is not double sent ||
            frame < sent || frame - sent >= interval)
            return true;

        if (string.Equals(previous, current, StringComparison.Ordinal))
            return false;
        // An animation starts immediately. Only speed changes on the same
        // group and direction are cosmetic and can wait for the next move.
        int oldEnd = previous.LastIndexOf('~'), newEnd = current.LastIndexOf('~');
        return oldEnd <= 0 || newEnd != oldEnd ||
               !previous.AsSpan(0, oldEnd).SequenceEqual(current.AsSpan(0, newEnd));
    }

    internal void Remove(int id) => _entries.Remove(id);
    internal void Clear() => _entries.Clear();
}

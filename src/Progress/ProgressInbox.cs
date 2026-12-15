namespace SeamlessCoop;

// Each sender resends its cumulative changes. Keep the latest snapshot per seat,
// and merge only messages from the local run on the game thread.
internal sealed class ProgressInbox
{
    private readonly Dictionary<int, string> _latest = new();

    internal bool Store(int sender, string wire)
    {
        if (!CoopParty.IsPlayer(sender) || wire.Length is 0 or > 196680) return false;
        lock (_latest) _latest[sender] = wire;
        return true;
    }

    internal Unlocks? Take(RunKey run)
    {
        string[] pending;
        lock (_latest)
        {
            if (_latest.Count == 0) return null;
            pending = _latest.Values.ToArray();
            _latest.Clear();
        }

        Unlocks? merged = null;
        foreach (var wire in pending)
        {
            if (run.Decode(wire) is not { } delta) continue;
            merged ??= new Unlocks();
            foreach (var (key, stage) in delta) merged.Raise(key, stage);
        }
        return merged;
    }
}

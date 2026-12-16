namespace SeamlessCoop;

// All sessions share one native Steam pipe. A lobby can close and reopen, the
// process pipe cannot. Check both lifetimes *after* acquiring the shared lock.
internal sealed class SteamCallGate(SteamCallGate? process = null)
{
    internal object Sync { get; } = process?.Sync ?? new object();
    private volatile bool _stopped;
    private int _exitChecks;

    internal bool Blocked => _stopped || Volatile.Read(ref _exitChecks) != 0 ||
        (process?.Blocked ?? Environment.HasShutdownStarted);

    internal T Run<T>(Func<T> call) where T : struct
    {
        lock (Sync) return Blocked ? default : call();
    }

    internal void Run(Action call)
    {
        lock (Sync)
            if (!Blocked) call();
    }

    internal bool Stop()
    {
        lock (Sync)
        {
            if (_stopped) return false;
            _stopped = true;
            return true;
        }
    }

    // Boot.onExit can reject a close (e.g. while saving), but on success it
    // shuts Steam down before returning. Drain native calls first, without
    // holding the lock across game code or joining a worker under that lock.
    internal bool RequestExit(Func<bool> onExit)
    {
        lock (Sync) ++_exitChecks;
        try
        {
            if (!onExit()) return false;
            Stop();
            return true;
        }
        finally
        {
            lock (Sync) --_exitChecks;
        }
    }
}

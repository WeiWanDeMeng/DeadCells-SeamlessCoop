using System.Diagnostics;
using Boot = dc.Boot;
using Hook_Boot = dc.Hook_Boot;

namespace SeamlessCoop;

// One native load can generate a main map, several nested maps and retries.
// All share a single loading screen and the same pending return to the menu.
internal sealed class LevelGeneration
{
    private long _nextDraw;
    internal int Skipped { get; private set; }
    internal double SlowestMs { get; private set; }
    internal bool Aborted { get; private set; }

    internal bool TryAbort()
    {
        if (Aborted) return false;
        Aborted = true;
        return true;
    }

    internal bool AllowDraw(long now)
    {
        if (now >= _nextDraw) return true;
        Skipped++;
        return false;
    }

    internal void FinishDraw(long start, long end)
    {
        // Vanilla stamps the 40 ms progress timer BEFORE drawing. A slow
        // present can therefore trigger another draw for every template.
        // Keep fast frames unchanged. forceRender also pumps window events,
        // so never suppress requests for more than two native intervals.
        var elapsed = end - start;
        SlowestMs = Math.Max(SlowestMs, Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
        _nextDraw = elapsed < Stopwatch.Frequency / 50
            ? end
            : end + Math.Clamp(elapsed, Stopwatch.Frequency / 25, 2 * Stopwatch.Frequency / 25);
    }
}

public partial class WorldSync
{
    [ThreadStatic] private static LevelGeneration? s_levelGeneration;

    // Map generation, room attachment and the first draw of the scenery all
    // request progress frames. Resume and sublevel activation can also do the
    // last two without calling LevelGen.generate at all.
    private readonly ref struct LoadingScope
    {
        private readonly WorldSync? _owner;

        internal LoadingScope(WorldSync owner)
        {
            if (s_levelGeneration != null || (_net is not { IsAlive: true } && !IsMainLevelTransitionActive))
                return;
            s_levelGeneration = new();
            _owner = owner;
        }

        public void Dispose() => _owner?.EndLevelGeneration();
    }

    private static void Hook_Boot_forceRender(Hook_Boot.orig_forceRender orig, Boot self)
    {
        if (s_levelGeneration is not { } load)
        {
            orig(self);
            return;
        }
        var start = Stopwatch.GetTimestamp();
        if (!load.AllowDraw(start)) return;
        orig(self);
        load.FinishDraw(start, Stopwatch.GetTimestamp());
    }

    private void EndLevelGeneration()
    {
        var load = s_levelGeneration;
        s_levelGeneration = null;
        if (load is { Skipped: > 0 })
            Logger.Information("[LevelSync] Slow loading screen peak={Peak:F1}ms skippedRedraws={Skipped}",
                load.SlowestMs, load.Skipped);
    }

    private static void AbortLevelGeneration(string reason)
    {
        // AbortClientWorldSync queues work on the main thread. It cannot run
        // until the current native call returns. Never block on the next seed
        // or graph of a world that has already been discarded.
        if (s_levelGeneration?.TryAbort() != false)
            LobbySession.AbortClientWorldSync(reason);
    }
}

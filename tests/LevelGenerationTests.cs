using System.Diagnostics;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class LevelGenerationTests
{
    private static long Ms(int milliseconds) => Stopwatch.Frequency * milliseconds / 1000;

    [Fact]
    public void FastLoadingScreenKeepsNativeProgressCadence()
    {
        var load = new LevelGeneration();
        for (int i = 0; i < 30; i++)
        {
            Assert.True(load.AllowDraw(Ms(i * 40)));
            load.FinishDraw(Ms(i * 40), Ms(i * 40 + 16));
        }
        Assert.Equal(0, load.Skipped);
    }

    [Fact]
    public void SlowPresentLeavesTimeForTemplatesAndStillRedraws()
    {
        var load = new LevelGeneration();
        load.FinishDraw(0, Ms(78));
        Assert.False(load.AllowDraw(Ms(78)));
        Assert.False(load.AllowDraw(Ms(155)));
        Assert.True(load.AllowDraw(Ms(156)));
        Assert.Equal(2, load.Skipped);

        // A long stall must not also defer the window event pump indefinitely.
        load.FinishDraw(Ms(156), Ms(1156));
        Assert.False(load.AllowDraw(Ms(1235)));
        Assert.True(load.AllowDraw(Ms(1236)));
        load.FinishDraw(Ms(1236), Ms(1252));
        Assert.True(load.AllowDraw(Ms(1252)));
    }

    [Fact]
    public void MissingChildSeedAbortsOnlyTheCurrentLoadOnce()
    {
        var load = new LevelGeneration();
        Assert.True(load.TryAbort());
        Assert.True(load.Aborted);
        Assert.False(load.TryAbort());
        Assert.False(new LevelGeneration().Aborted);
    }
}

using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class DefeatTimingTests
{
    [Fact]
    public void NativeCompletionDoesNotWaitForTheTimeout()
    {
        Assert.False(DefeatTiming.CanRestart(false, true, 4200));
        Assert.True(DefeatTiming.CanRestart(true, true, 4200));
    }

    [Fact]
    public void ADelayedGuestDoesNotStartANewTenSecondWindow()
    {
        var finished = new RunBallot();
        finished.Apply(1, 7);
        finished.Apply(3, 7);
        Assert.False(DefeatTiming.CanRestart(true, finished.Passed, 9999));
        Assert.True(DefeatTiming.CanRestart(true, finished.Passed, 10000));
        Assert.True(finished.Apply(2, 7));
        Assert.True(DefeatTiming.CanRestart(true, finished.Passed, 4800));
    }
}

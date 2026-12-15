using System.Diagnostics;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class RescueHoldTests
{
    private static long At(int ms) => Stopwatch.Frequency * ms / 1000;

    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    [InlineData(400)]
    public void FullBarStaysFilledUntilTheRightTeammateResponds(int delay)
    {
        var hold = new RescueHold();
        Assert.False(hold.Advance(2, true, true, At(0)));
        Assert.False(hold.Advance(2, true, true, At(350)));
        Assert.Equal(0.5, hold.Progress, 3);
        Assert.True(hold.Advance(2, true, true, At(700)));
        for (int t = 700; t < 700 + delay; t += 5)
        {
            Assert.False(hold.Expire(At(t)));
            Assert.False(hold.Advance(2, t < 720, true, At(t)));
            Assert.Equal(1, hold.Progress);
        }
        Assert.False(hold.Complete(3, 1, 1));
        Assert.True(hold.Complete(2, 1, 1));
        Assert.False(hold.Complete(2, 1, 1));
        Assert.Equal(0, hold.Progress);
    }

    [Fact]
    public void ChangingTargetReleaseOrEmptyFlaskCannotCarryProgress()
    {
        var hold = new RescueHold();
        hold.Advance(1, true, true, At(10));
        Assert.False(hold.Advance(3, true, true, At(680)));
        Assert.Equal(0, hold.Progress);
        Assert.False(hold.Advance(3, false, true, At(1360)));
        Assert.False(hold.Advance(3, true, true, At(1490)));
        Assert.False(hold.Advance(3, true, false, At(2390)));
        Assert.Equal(0, hold.Progress);
        Assert.False(hold.Advance(3, true, true, At(2490)));
        Assert.False(hold.Pending);
    }

    [Fact]
    public void OnlyTheConfirmedRescuerPaysWhenTwoPlayersFinishTogether()
    {
        var first = new RescueHold();
        first.Advance(3, true, true, At(0));
        Assert.True(first.Advance(3, true, true, At(700)));
        var second = first;
        Assert.False(first.Complete(3, 2, 1));
        Assert.True(second.Complete(3, 2, 2));
        Assert.False(first.Pending);
        Assert.False(second.Pending);
        Assert.False(second.Complete(3, 2, 2));
    }

    [Fact]
    public void TimedOutRequestClearsOnceAndAllowsRetry()
    {
        var hold = new RescueHold();
        hold.Advance(5, true, true, At(0));
        Assert.True(hold.Advance(5, true, true, At(700)));
        Assert.False(hold.Expire(At(2699)));
        Assert.True(hold.Expire(At(2700)));
        Assert.False(hold.Expire(At(2701)));
        Assert.False(hold.Complete(5, 1, 1));
        Assert.False(hold.Advance(5, true, true, At(2702)));
        Assert.Equal(0, hold.Progress);
    }
}

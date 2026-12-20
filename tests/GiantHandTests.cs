using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class GiantHandTests
{
    [Theory]
    [InlineData("gh:L0", false, false, 0)]
    [InlineData("5.gh:R1", true, true, 0)]
    [InlineData("5.6.gh:R2:52", true, true, 52)]
    [InlineData("gh:L2:65", false, true, 65)]
    public void GiantHandUsesTheHostLandingEvenAcrossTheArena(string wire, bool right, bool down, int x)
    {
        Assert.True(GiantFistState.TryRead(wire, right, 50, 68, out var hand));
        Assert.Equal(new GiantFistState(down, x), hand);
    }

    [Theory]
    [InlineData("gh:L2")]
    [InlineData("gh:L2:0")]
    [InlineData("gh:L2:51")]
    [InlineData("gh:L2:66")]
    [InlineData("gh:L2:2147483648")]
    [InlineData("gh:R2:56")]
    [InlineData("gh:L1:56")]
    [InlineData("gh:L2:56xyz")]
    public void GiantHandNeverWritesAnUnknownOrOutOfArenaPlatform(string wire) =>
        Assert.False(GiantFistState.TryRead(wire, false, 50, 68, out _));

    [Theory]
    [InlineData(52, 52, true)]
    [InlineData(55, 52, true)]
    [InlineData(52, 56, true)]
    [InlineData(57, 52, false)]
    [InlineData(0, 0, false)]
    public void GiantHandsRestoreSharedCellsAndClimbEdgesOnly(int first, int second, bool overlap) =>
        Assert.Equal(overlap, GiantFistState.SharesEdge(first, second));
}

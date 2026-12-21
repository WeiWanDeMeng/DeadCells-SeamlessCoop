using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class SpikeStripTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(239, 250, 221)]
    [InlineData(193, 205, 166)]
    [InlineData(16371, 16383, 8190)]
    public void WarningAndImpactUseTheSameInclusiveFloor(int left, int right, int row)
    {
        var chosen = new SpikeStrip(left, right, row);
        Assert.True(SpikeStrip.TryRead(chosen.Encode(), right + 1, row + 2, out var result));
        Assert.Equal(chosen, result);
        Assert.False(SpikeStrip.TryRead(chosen.Encode(), right, row + 2, out _));
        Assert.False(SpikeStrip.TryRead(chosen.Encode(), right + 1, row + 1, out _));
    }

    [Fact]
    public void InvalidSpikesNeverWrapToAnotherFloor()
    {
        Assert.Equal(0, new SpikeStrip(-1, 10, 90).Encode());
        Assert.Equal(0, new SpikeStrip(8, 7, 90).Encode());
        Assert.Equal(0, new SpikeStrip(5, 18, 90).Encode());
        Assert.Equal(0, new SpikeStrip(8, 11, 8192).Encode());
        foreach (var data in new int?[] { null, 0, -1, 16, 30, 31 })
            Assert.False(SpikeStrip.TryRead(data, 100, 100, out _));
    }
}

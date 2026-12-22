using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class SpikeStripTests
{
    [Fact]
    public void AReleaseDiscardsAllQueuedParticlesAndLateReplies()
    {
        var host = new SpikeTelegraph(19);
        var guest = new SpikeTelegraph(19);
        guest.Receive(host.Observe(1));
        guest.Receive(host.Observe(3));
        guest.End();
        Assert.Equal(0, guest.Take());
        guest.Receive(host.Observe(4));
        Assert.Equal(0, guest.Take());
        Assert.Equal(0, guest.Observe(4));
    }

    [Fact]
    public void APreviousReleaseCannotSilenceTheNextWindup()
    {
        var host = new SpikeTelegraph(45);
        var guest = new SpikeTelegraph(45);
        guest.Receive(host.Observe(1));
        guest.End(44);
        Assert.Equal(1, guest.Take());
        guest.Receive(host.Observe(2));
        guest.End(46);
        Assert.Equal(0, guest.Take());
    }

    [Fact]
    public void AStoppedLocalChargeOnlyDrawsNewCurrentHostProgress()
    {
        var host = new SpikeTelegraph(19);
        var guest = new SpikeTelegraph(19);
        guest.Observe(1);
        guest.Receive(host.Observe(1));
        Assert.Equal(0, guest.Take());
        int second = host.Observe(2);
        guest.Receive(second);
        guest.Receive(host.Observe(3));
        guest.Receive(new SpikeTelegraph(18).Observe(4));
        Assert.Equal(3, guest.Take());
        guest.Receive(second);
        Assert.Equal(0, guest.Take());
        guest.Receive(host.Observe(4));
        guest.Observe(4);
        Assert.Equal(0, guest.Take());
    }

    [Fact]
    public void CollectorExclamationFollowsRemainingChargeTime()
    {
        Assert.Equal(0, SpikeTelegraph.Stage(.01, true, .99));
        Assert.Equal(1, SpikeTelegraph.Stage(.23, true, .77));
        Assert.Equal(2, SpikeTelegraph.Stage(.75, true, .33));
        Assert.Equal(3, SpikeTelegraph.Stage(.68, true, .32));
        Assert.Equal(4, SpikeTelegraph.Stage(.90, true, .12));
        Assert.Equal(3, SpikeTelegraph.Stage(.70, false, .42));
        Assert.Equal(0, new SpikeTelegraph(0).Observe(4));
    }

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

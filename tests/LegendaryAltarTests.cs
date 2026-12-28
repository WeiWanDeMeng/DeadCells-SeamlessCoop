using SeamlessCoop.Interaction;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void LegendaryAltarAcceptsOnlyTheHostAndLatestSealForThisFloor()
    {
        using var host = Peer(1);
        using var first = Peer(2);
        using var second = Peer(3);
        var locked = new LegendaryAltarFrame(45, 54321, 28, 58, true, -999);
        var open = locked with { Locked = false };
        Assert.Null(Receive(host, locked.Pack(0, 1), 2));
        Assert.False(host.LatestLegendaryAltar(45).Present);
        Assert.Null(Receive(first, locked.Pack(0, 2), 3));
        Assert.Equal(default, first.LatestLegendaryAltar(45));
        Receive(first, locked.Pack(0, 1));
        Assert.Equal(locked, first.LatestLegendaryAltar(45));
        Assert.Equal(default, first.LatestLegendaryAltar(46));
        Receive(first, open.Pack(0, 2));
        Receive(first, locked.Pack(0, 1));
        Receive(second, open.Pack(0, 2)); // missed the first announcement
        Assert.Equal(open, first.LatestLegendaryAltar(45));
        Assert.Equal(open, second.LatestLegendaryAltar(45));
        Receive(second, locked.Pack(0, 3)); // a new enemy moved into range
        Assert.Equal(locked, second.LatestLegendaryAltar(45));
        first.BeginRetry();
        Receive(first, open.Pack(0, 3));
        var empty = new LegendaryAltarFrame(46, -1, 0, 0, false, 1);
        Receive(first, empty.Pack(0, 4));
        Assert.Equal(default, first.LatestLegendaryAltar(46));
        Receive(first, empty.Pack(1, 5));
        Assert.Equal(empty, first.LatestLegendaryAltar(46));
        Assert.False(first.LatestLegendaryAltar(46).Present);
    }

    [Theory]
    [InlineData("1|45|-1|10|20|0|1")]
    [InlineData("1|45|-1|0|0|1|1")]
    [InlineData("1|45|-2|0|0|0|1")]
    [InlineData("1|45|0|-1|0|1|-999")]
    [InlineData("1|45|0|0|1|0|-999|item")]
    [InlineData("1|45|0|0|1|0|NaN")]
    public void InvalidLegendaryAltarCannotClearARealOne(string payload)
    {
        Assert.False(LegendaryAltarFrame.TryRead(payload, out _, out _));
    }
}

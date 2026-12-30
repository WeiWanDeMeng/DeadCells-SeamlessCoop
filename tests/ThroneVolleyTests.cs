using SeamlessCoop.PortableCore;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class ThroneVolleyTests
{
    [Theory]
    [InlineData(60, 32, 56.6012, 30)]
    [InlineData(40, 29, 43.3326, 28)]
    [InlineData(40, 29, 44.0, 29)]
    [InlineData(511, 511, 507.0, 509)]
    public void PairedThrowKeepsTheAimAndTheSideGrenade(int x, int y, double sideX, int sideY)
    {
        var pair = new ThroneVolley(x, y, sideX, sideY);
        Assert.True(ThroneVolley.TryDecode(pair.Encode(), out var restored));
        Assert.Equal((x, y, sideY), (restored.X, restored.Y, restored.SideY));
        Assert.InRange(Math.Abs(sideX - restored.SideX), 0, .00051);
    }

    [Fact]
    public void UnrelatedOrImpossibleThrowsDoNotMoveEitherGrenade()
    {
        Assert.False(ThroneVolley.TryDecode(null, out _));
        Assert.False(ThroneVolley.TryDecode(0, out _));
        Assert.False(ThroneVolley.TryDecode(3 << 18, out _));
        Assert.False(ThroneVolley.TryDecode(int.MaxValue, out _));
        Assert.Equal(0, new ThroneVolley(40, 30, double.NaN, 30).Encode());
        Assert.Equal(0, new ThroneVolley(40, 30, 44.5, 30).Encode());
        Assert.Equal(0, new ThroneVolley(40, 30, 43, 26).Encode());
    }
}

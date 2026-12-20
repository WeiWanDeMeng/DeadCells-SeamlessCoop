using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(-Math.PI / 2, true)]
    [InlineData(-Math.PI, false)]
    [InlineData(Math.PI, false)]
    [InlineData(-2.75, true)]
    [InlineData(0.5, false)]
    public void ServantArrowRetainsHostAngleAndBowPosition(double angle, bool down)
    {
        using var guest = Peer(3);
        int shot = ServantArrow.Encode(angle, down);
        var line = MobWireCodec.BuildMobEventsLine([new(42, 3084, 1656, -1,
            [$"attack|{Uri.EscapeDataString(ServantArrow.Packet)}|0|0|0|{shot}|2|-1|231"], "AmazonTactic", 7)]);
        Receive(guest, line);
        Assert.True(guest.TryConsumeMobAttacks(out var packets));
        var arrow = Assert.Single(packets);
        Assert.Equal(ServantArrow.Packet, arrow.SkillId);
        Assert.True(ServantArrow.TryDecode(arrow.Data, out double actual, out bool pose));
        Assert.InRange(Math.Abs(angle - actual), 0.0, .00000051);
        Assert.Equal(down, pose);
        Assert.Equal(3084, arrow.X);
        Assert.Equal(1656, arrow.Y);
        Assert.Equal(-1, arrow.Dir);
        var order = new MovementOrder();
        Assert.True(order.Accept(arrow, 100, 0));
        Assert.False(order.Accept(arrow, 300, 0));
        Assert.True(order.Accept(new(42, "@jump:land", false, null, 3000, 1700, 2,
            generation: 7, attackSeq: 233), 410, 0));
        Assert.False(order.Accept(new(42, ServantArrow.Packet, false, shot, 3010, 1620, 2,
            generation: 7, attackSeq: 232), 500, 0));
        NetNode.ReleaseConsumedList(packets);
    }

    [Fact]
    public void ServantArrowRejectsInvalidDirections()
    {
        foreach (var angle in new[] { double.NaN, double.PositiveInfinity, -Math.PI - .001 })
            Assert.Equal(0, ServantArrow.Encode(angle, true));
        foreach (int? code in new int?[] { null, 0, int.MinValue, int.MaxValue, -6283187, 6283187 })
            Assert.False(ServantArrow.TryDecode(code, out _, out _));
    }
}

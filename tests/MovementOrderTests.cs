using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class MovementOrderTests
{
    private static NetNode.MobAttack Cue(int sequence, string id = "@oldcc:anchorThrow") =>
        new(12, id, false, (42 << 16) | 21, 803, 504, 2, generation: 7, attackSeq: sequence);

    [Theory]
    [InlineData(150, 12, 7, true)]
    [InlineData(220, 12, 7, true)]
    [InlineData(221, 12, 7, false)]
    [InlineData(20, 13, 7, false)]
    [InlineData(20, 12, 8, false)]
    public void NearbyReleaseRequiresSameLiveActorAndExpires(int delay, int index, int generation, bool expected)
    {
        var order = new MovementOrder();
        Assert.False(order.Accept(Cue(10), 1000, 220));
        Assert.Equal(expected, order.Take(1000 + delay, index, generation).HasValue);
        Assert.Null(order.Take(1000 + delay, 12, 7));
        Assert.False(order.Accept(Cue(10), 1500, 0));
    }

    [Fact]
    public void GroundStrikeCancelsAWindupWaitingForTheCamera()
    {
        var order = new MovementOrder();
        Assert.False(order.Accept(Cue(10, "@oldprep:cc"), 1000, 150));
        Assert.True(order.Accept(Cue(11, "@oldcc:cc"), 1100, 0));
        Assert.Null(order.Take(1110, 12, 7));
        Assert.False(order.Accept(Cue(10, "@oldprep:cc"), 1120, 150));
        Assert.Null(order.Take(1130, 12, 7));
    }

    [Fact]
    public void ShortTeleportConsumesOnlyItsArrivalOnce()
    {
        var order = new MovementOrder();
        Assert.True(order.Accept(Cue(10, "@oldcc:teleport"), 100, 0, teleport: true));
        Assert.False(order.TakeArrival(745, 504, 110, 12, 7));
        Assert.True(order.TakeArrival(803, 504, 215, 12, 7));
        Assert.False(order.TakeArrival(803, 504, 225, 12, 7));
        Assert.True(order.Accept(Cue(11, "@oldcc:teleport"), 250, 0, teleport: true));
        Assert.False(order.TakeArrival(803, 504, 551, 12, 7));
        Assert.True(order.Accept(Cue(12, "@oldcc:teleport"), 600, 0, teleport: true));
        Assert.True(order.Accept(Cue(13, "@oldprep:anchorThrow"), 610, 0));
        Assert.False(order.TakeArrival(803, 504, 620, 12, 7));
        Assert.True(order.Accept(Cue(14, "@oldcc:teleport"), 630, 0, teleport: true));
        Assert.False(order.TakeArrival(803, 504, 640, 12, 8));
    }

    [Fact]
    public void ReleaseSupersedesWindupAndCannotReplayAfterLanding()
    {
        var order = new MovementOrder();
        Assert.False(order.Accept(Cue(10, "@oldprep:anchorThrow"), 0, 450));
        Assert.False(order.Accept(Cue(11), 110, 220));
        Assert.False(order.Accept(Cue(10, "@oldprep:anchorThrow"), 180, 450));
        Assert.Equal(11, order.Take(200, 12, 7)?.AttackSeq);
        Assert.False(order.Accept(Cue(12), 350, 220));
        Assert.True(order.Accept(Cue(13, "@anchor:land"), 440, 0));
        Assert.Null(order.Take(460, 12, 7));
        Assert.False(order.Accept(Cue(12), 500, 0));
        Assert.True(order.Accept(Cue(14, "@jump:land"), 730, 0));
        Assert.False(order.Accept(Cue(14, "@jump:land"), 740, 0));
    }
}

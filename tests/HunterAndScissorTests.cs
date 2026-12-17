using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void OnlyTheThrowerReceivesTheExtractorAndOnlyTheHostReplacesTheActor()
    {
        using var host = Peer(1);
        using var thrower = Peer(6);
        using var guest = Peer(2);
        var request = new HuntPulse(HuntAction.Throw, 6, int.MaxValue, 0x40000000, 23);
        var reply = request with { Action = HuntAction.Reply, Replacement = 113 };
        foreach (var packet in new[] { request, request with { Action = HuntAction.Extract, Target = 113 } })
        {
            Assert.Null(Receive(host, packet.Pack(), 2));
            Assert.Null(Receive(host, reply.Pack(), 6));
            Assert.False(host.TryConsumeHunts(out _));
            Assert.Null(Receive(host, packet.Pack(), 6));
            Assert.True(host.TryConsumeHunts(out var got));
            Assert.Equal(packet, Assert.Single(got));
            NetNode.ReleaseConsumedList(got);
        }

        Receive(thrower, reply.Pack(), 2);
        Receive(guest, reply.Pack());
        Assert.False(guest.TryConsumeHunts(out _));
        Assert.False(thrower.TryConsumeHunts(out _));
        foreach (var outcome in new[] { reply, reply with { Replacement = 0 } })
        {
            Receive(thrower, outcome.Pack());
            Assert.True(thrower.TryConsumeHunts(out var result));
            Assert.Equal(outcome, Assert.Single(result));
            NetNode.ReleaseConsumedList(result);
        }
    }

    [Theory]
    [InlineData("0|2|3|4|5|6")]
    [InlineData("2|2|0|4|5|0")]
    [InlineData("0|2|3|4|0|0")]
    [InlineData("0|2|3|-4|5|0")]
    [InlineData("2|2|3|4|5|5")]
    [InlineData("4|2|3|4|5|0")]
    [InlineData("0|2|3|4|5|0|6")]
    public void RejectsInvalidHunterTargets(string fields)
    {
        using var host = Peer(1);
        Receive(host, "SCHUNT|" + fields, 2);
        Assert.False(host.TryConsumeHunts(out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    [InlineData(-98231)]
    public void ScissorSourceSurvivesWireRoundTrip(int swing)
    {
        using var host = Peer(1);
        var source = new NetNode.HitSource(8, true, 1.25, 1, 0, Direct: true, ScissorSwing: swing);
        var hit = new ClientHitIntent(12, 10.5, 55, 70, "Archer", 29, Source: source);
        Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(999, 88)]), 3);
        Assert.True(host.TryConsumeMobHits(out var incoming));
        Assert.Equal(source, Assert.Single(incoming).Source);
        NetNode.ReleaseConsumedList(incoming);
    }

    [Fact]
    public void OnlySameSwingAndRoomCanSpendAConfirmedScissorKill()
    {
        var cuts = new ScissorCuts();
        cuts.Record(2, 17, 10, 45, false, 0);
        cuts.Record(3, 17, 10, 46, true, 10);
        cuts.Record(2, 17, 11, 46, true, 20);
        cuts.Record(2, 18, 10, 46, true, 30);
        Assert.False(cuts.CanFinish(2, 17, 10, 45, 40));
        cuts.Record(2, 17, 10, 46, true, 200);
        Assert.False(cuts.CanFinish(2, 17, 10, 47, 250));
        Assert.True(cuts.CanFinish(2, 17, 10, 45, 300));
        Assert.False(cuts.CanFinish(2, 17, 10, 45, 301));
        cuts.Record(2, 17, 10, 48, false, 302);
        Assert.False(cuts.CanFinish(2, 17, 10, 48, 5500));
        cuts.Record(2, 17, 12, 50, true, 6000);
        cuts.Clear();
        cuts.Record(2, 17, 12, 51, false, 6001);
        Assert.False(cuts.CanFinish(2, 17, 12, 51, 6002));
    }
}

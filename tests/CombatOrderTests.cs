using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.Mobs.MobsSynchronization;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(93015)]
    public void ShieldWearStaysSeparateFromBodyDamageAcrossRooms(int room)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var guard = new ClientHitIntent(476, 0.625, 24, 36, "Enforcer", room, GuardOnly: true);
        var body = new ClientHitIntent(447, 29, 24, 36, "Enforcer", room);
        var line = MobWireCodec.BuildMobEventsLine([guard.ToEvent(17, 9), body.ToEvent(17, 9)]);
        Receive(host, line, 6);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.True(hits[0].GuardOnly);
        Assert.Equal((6, 17, 9, room, 0.625), (hits[0].UserId, hits[0].MobIndex, hits[0].Generation,
            hits[0].Room, hits[0].DamageHint));
        Assert.False(hits[1].GuardOnly);
        Assert.Equal(29, hits[1].DamageHint);
        NetNode.ReleaseConsumedList(hits);
        Receive(guest, MobWireCodec.BuildMobEventsLine([guard.ToEvent(17, 9)]));
        Assert.False(guest.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData("0|0|guard")]
    [InlineData("NaN|0|guard")]
    [InlineData("1|0|guard|extra")]
    [InlineData("1|0|invalid")]
    public void MalformedShieldHitsNeverBecomeBodyHits(string suffix)
    {
        using var host = Peer(1);
        var update = new NetNode.MobEventUpdate(17, 24, 36, 0, ["hit|0|" + suffix], "Enforcer", 9);
        Receive(host, MobWireCodec.BuildMobEventsLine([update]), 3);
        Assert.False(host.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData(false, 2, 180)]
    [InlineData(false, 6, 500)]
    [InlineData(true, 2, 250)]
    [InlineData(true, 6, 850)]
    public void FirstHitUsesTheHostsFullScaleEvenAboveSoloLife(bool boss, int players, int expectedMax)
    {
        using var guest = Peer(2);
        var multiplier = BossSyncConstants.GetBaseHpMultiplier(boss, players);
        var (life, maximum) = BossSyncConstants.ScaleLife(100, 100, 100, multiplier);
        Assert.Equal(expectedMax, maximum);
        var type = boss ? "Behemoth" : "Zombie";
        Receive(guest, MobWireCodec.BuildMobStatesLine(
            [new(7, 10, 20, -1, life, maximum, "idle", type, "", 42, 1)]));
        Receive(guest, MobWireCodec.BuildMobEventsLine(
            [new(7, 10, 20, -1, [$"hit|{life * 9 / 10}"], type, 42)]));

        Assert.True(guest.TryConsumeMobStates(out var states));
        Assert.True(guest.TryConsumeMobHits(out var hits));
        var hp = new ClientMobHealth().WithState(Assert.Single(states));
        Assert.True(hp.TryHit(Assert.Single(hits), 100, out var damaged));
        Assert.True(damaged.Life > 100);
        Assert.Equal(expectedMax, damaged.MaxLife);
        Assert.Equal(0.9, damaged.Life / (double)damaged.MaxLife, 8);
        NetNode.ReleaseConsumedList(states);
        NetNode.ReleaseConsumedList(hits);
    }

    [Fact]
    public void PartyScalingUsesThePostDifficultyBaselineOnceAndPreservesDamage()
    {
        var (life, maximum) = BossSyncConstants.ScaleLife(120, 90, 120, 2.5);
        Assert.Equal((225, 300), (life, maximum));
        Assert.Equal((360, 480), BossSyncConstants.ScaleLife(120, life, maximum, 4.0));
        Assert.Equal((1, 300), BossSyncConstants.ScaleLife(120, 1, 1020, 2.5));
        Assert.Equal((0, 300), BossSyncConstants.ScaleLife(120, 0, 120, 2.5));
    }

    [Theory]
    [InlineData("9.49", "", "9.49")]
    [InlineData("9.49", "~", "~")]
    [InlineData("~", "31", "31")]
    [InlineData("~", "", "~")]
    public void HpDeltasKeepExplicitBossAndAffectDataWhenMovementOvertakesThem(
        string initial, string update, string expected)
    {
        using var guest = Peer(3);
        Receive(guest, MobWireCodec.BuildMobMovesLine([new(7, 120, 60, 1, "run", 18, 105)]));
        Assert.True(guest.TryConsumeMobMoves(out var moves));
        var move = Assert.Single(moves);
        NetNode.ReleaseConsumedList(moves);
        Receive(guest, MobWireCodec.BuildMobStatesLine(
            [new(7, 90, 60, -1, 150, 200, "idle", "Zombie", initial, 18, 102)]));
        Receive(guest, MobWireCodec.BuildMobStatesLine(
            [new(7, 99, 60, -1, 125, 200, "", "", update, 18, 103)]));
        Assert.True(guest.TryConsumeMobStates(out var batch));
        var fields = new MobBatchMetadata();
        foreach (var state in batch) fields = fields.Include(state);
        var result = fields.Complete(batch[^1], batch[0].Type);
        Assert.Equal(expected, result.StatePayload);
        Assert.Equal("Zombie", result.Type);
        Assert.True(result.HealthOrder > batch[0].HealthOrder);
        Assert.Equal(batch[^1].HealthOrder, result.HealthOrder);
        Assert.Equal(125, new ClientMobHealth().WithState(result).Life);
        Assert.True(move.Time > result.Time);
        Assert.Equal("run", move.Animation.Merge(fields.Animation).Payload);
        NetNode.ReleaseConsumedList(batch);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(120)]
    [InlineData(200)]
    public void HitsSurviveMotionLossAndWaitForConsumptionOnce(int latency)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var delivery = new PriorityQueue<(int Seat, string Wire), int>();
        for (int n = 0; n < 13; n++)
        {
            int seat = 2 + n % 4;
            var hit = new ClientHitIntent(584, 16, 24, 24, "Zombie");
            var wire = MobWireCodec.BuildMobEventsLine([hit.ToEvent(17, 9)]);
            Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType(wire));
            delivery.Enqueue((seat, wire), latency + n * 5 + (5 - seat) * 4);
            if (n % 3 == 0) continue;
            delivery.Enqueue((1, MobWireCodec.BuildMobMovesLine([new(17, 24 + n, 24, 1, "run", 9, n + 1)])),
                20 + n * 5);
        }
        while (delivery.TryDequeue(out var frame, out _))
            Receive(frame.Seat == 1 ? guest : host, frame.Wire, frame.Seat);
        Assert.True(host.HasPendingMobHits);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(13, hits.Count);
        Assert.Equal(4, hits.Select(h => h.UserId).Distinct().Count());
        Assert.Equal(208.0, hits.Sum(h => h.DamageHint));
        NetNode.ReleaseConsumedList(hits);
        Assert.False(host.HasPendingMobHits);
        Assert.False(host.TryConsumeMobHits(out _));
        Assert.False(guest.TryConsumeMobHits(out _));
    }

    [Fact]
    public void RetryingDiscardsHitsAndDeathsStillWaitingForACinematic()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var hit = new ClientHitIntent(80, 20, 24, 24, "Zombie");
        Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(17, 9)]), 2);
        Receive(guest, MobWireCodec.BuildMobDieLine(new(1, 17, 24, 24, 9, "Zombie")));
        Assert.True(host.HasPendingMobHits);
        host.BeginRetry();
        guest.BeginRetry();
        Assert.False(host.HasPendingMobHits);
        Assert.False(guest.TryConsumeMobDies(out _));
    }
}

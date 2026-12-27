using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.Mobs.MobsSynchronization;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(-1, -1, true)]
    [InlineData(1, 1, false)]
    [InlineData(-1, 1, true)]
    [InlineData(1, -1, false)]
    [InlineData(-1, 0, true)]
    [InlineData(1, 0, false)]
    [InlineData(0, 0, true)]
    public void SatyrFrontIsBoundToOneStrike(int side, int front, bool rolled)
    {
        using var host = Peer(1);
        var source = rolled ? new NetNode.HitSource(3, true, .25, 1.2, 0) : default;
        var reaction = front switch
        {
            -1 => NetNode.HitReaction.SatyrFacingLeft,
            1 => NetNode.HitReaction.SatyrFacingRight,
            _ => NetNode.HitReaction.None
        };
        var strike = new ClientHitIntent(42, 8, 54, 20, "SpikedSatyr", 7,
            Source: source with { Contact = new(side, reaction) });
        var next = strike with { Source = source, Life = 34 };
        Receive(host, MobWireCodec.BuildMobEventsLine([strike.ToEvent(9, 3), next.ToEvent(9, 3)]), 2);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.Equal(strike.Source, hits[0].Source);
        Assert.Equal(front != 0, hits[0].Source.Contact.AllowsTurn(front));
        Assert.False(hits[0].Source.Contact.AllowsTurn(-front));
        Assert.Equal(source, hits[1].Source);
        Assert.False(hits[1].Source.Contact.AllowsTurn(front));
        NetNode.ReleaseConsumedList(hits);
    }

    [Fact]
    public void OnlyFrontalSatyrContactsCanStartTurns()
    {
        foreach (int side in new[] { -1, 1 })
        {
            var crawl = new NetNode.HitContact(side, NetNode.HitReaction.NinjaCrawl);
            Assert.Equal(crawl, NetNode.HitContact.Read(crawl.Wire));
            Assert.False(crawl.AllowsTurn(side));
            Assert.Equal(default, NetNode.HitContact.Read(side * 5));
        }
        Assert.Equal(default, NetNode.HitContact.Read(int.MinValue));
    }

    [Theory]
    [InlineData(346, 346, 317, 399, true)]
    [InlineData(346, 346, 317, 400, false)]
    [InlineData(346, 346, 0, 20, false)]
    [InlineData(317, 346, 317, 20, false)]
    [InlineData(310, 346, 317, 20, false)]
    [InlineData(0, 346, 317, 20, false)]
    [InlineData(346, 400, 317, 20, false)]
    public void HitPreviewEndsOnHostChangeOrTimeout(int life, int max, int to, int now, bool visible)
    {
        var preview = new MobBarPreview(346, to, 346, 400);
        Assert.Equal(visible, preview.Applies(new ClientMobHealth(life, max, 7), now));
    }

    [Theory]
    [InlineData(1, 0, -1, true)]
    [InlineData(1, 0, -0.42, true)]
    [InlineData(1, 0, 0, false)]
    [InlineData(0, 1.25, -0.37, true)]
    [InlineData(2, 2.6, -0.444, true, 99.5)]
    [InlineData(2, -1.25, -0.37, false, 89)]
    [InlineData(3, -1, 0, false, 200)]
    [InlineData(4, -0.5, -0.1, true, 22.75)]
    [InlineData(5, 1.1, -0.37, true, 90)]
    [InlineData(6, 1.4, -0.15, false, 82)]
    [InlineData(7, -1.5, -0.5, true, 90)]
    [InlineData(8, 1.8, 0, true, 120)]
    [InlineData(9, -1, 0, false, 140)]
    [InlineData(10, 0.4, -0.2, true)]
    public void WeaponPushStaysWithOneGuestStrike(int kind, double x, double y, bool rolled, double power = 0)
    {
        using var host = Peer(1);
        using var peer = Peer(3);
        var source = rolled ? new NetNode.HitSource(3, true, .25, 1.2, 0) : default;
        var push = new NetNode.WeaponPush(x, y, (NetNode.PushKind)kind, power);
        var hit = new ClientHitIntent(34, 17, 30, 62, "Zombie", 917,
            Perks: NetNode.ExecutionPerks.NoMercy, Source: source with { Push = push });
        var pending = new UnboundMobHits<object>();
        var target = new object();
        pending.Add(target, 8, 0, hit);
        pending.Add(target, 8, 1, hit with { Source = source });
        pending.Drain(8, 220, _ => 14, (id, strike) =>
        {
            var line = MobWireCodec.BuildMobEventsLine([strike.ToEvent(id, 8)]);
            Receive(host, line, 2);
            Receive(peer, line);
        });
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.Equal((14, 2, 917, hit.Perks, hit.Source),
            (hits[0].MobIndex, hits[0].UserId, hits[0].Room, hits[0].Perks, hits[0].Source));
        Assert.Equal(source, hits[1].Source);
        NetNode.ReleaseConsumedList(hits);
        Assert.False(peer.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData(0, 1, true, 0, 1.021, 0, false)]
    [InlineData(1, 9, true, 0.25, 1.42, 10.5, false)]
    [InlineData(3, 0, false, -0.4, 2, 0, false)]
    [InlineData(1, 1, true, 0, 1, 0, true)]
    [InlineData(0, 2, false, 0, 1, 0, false, true)]
    [InlineData(13, 5, true, 0.25, 1.42, 10.5, false, true)]
    public void GuestStrikeKeepsItsOwnBonusesAcrossDelayedBinding(int flags, int tier, bool scale, double bonus,
        double extra, double add, bool extraDamage, bool direct = false)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var source = new NetNode.HitSource(tier, scale, bonus, extra, add, extraDamage, direct);
        var hit = new ClientHitIntent(92, 17.75, 41, 67, "Behemoth", 2304,
            Perks: (NetNode.ExecutionPerks)flags, Source: source);
        var pending = new UnboundMobHits<object>();
        pending.Add(new object(), 6, 10, hit);
        pending.Drain(6, 261, _ => 9, (id, value) =>
        {
            var line = MobWireCodec.BuildMobEventsLine([value.ToEvent(id, 6)]);
            Receive(host, line, 3);
            Receive(guest, line);
        });
        Assert.True(host.TryConsumeMobHits(out var hits));
        var received = Assert.Single(hits);
        Assert.Equal((3, 9, hit.Room, hit.Damage, hit.Perks, source), (received.UserId, received.MobIndex,
            received.Room, received.DamageHint, received.Perks, received.Source));
        NetNode.ReleaseConsumedList(hits);
        Assert.False(guest.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(17014, 2)]
    [InlineData(915, 3)]
    [InlineData(0, 4)]
    [InlineData(0, 12)]
    [InlineData(0, 13)]
    [InlineData(0, 15)]
    public void ExecutionPerksBelongToOneGuestHit(int room, int flags)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var perks = (NetNode.ExecutionPerks)flags;
        var hit = new ClientHitIntent(0, 3, 41, 30, "Behemoth", room, Perks: perks);
        var plain = hit with { Perks = NetNode.ExecutionPerks.None };
        var line = MobWireCodec.BuildMobEventsLine([hit.ToEvent(22, 18), plain.ToEvent(22, 18)]);
        Receive(host, line, 4);
        Assert.True(host.TryConsumeMobHits(out var events));
        Assert.Equal(2, events.Count);
        Assert.Equal((4, 18, room, 3d, perks, false), (events[0].UserId, events[0].Generation, events[0].Room,
            events[0].DamageHint, events[0].Perks, events[0].GuardOnly));
        Assert.Equal(NetNode.ExecutionPerks.None, events[1].Perks);
        NetNode.ReleaseConsumedList(events);
        Receive(guest, MobWireCodec.BuildMobEventsLine([hit.ToEvent(22, 18)]));
        Assert.False(guest.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData(2, 0, false)]
    [InlineData(3, 1, true)]
    [InlineData(6, 3, true)]
    public void VampireKillerCreditStaysOnTheOriginalBeastHit(int seat, int execution, bool rolled)
    {
        using var host = Peer(1);
        using var other = Peer(2);
        var perks = (NetNode.ExecutionPerks)execution;
        var hit = new ClientHitIntent(5, 41, 50, 178, "DookuBeast|DookuBeast", Perks: perks,
            Source: rolled ? new NetNode.HitSource(3, true, .25, 1.2, 0) : default);
        var whip = hit with { Perks = perks | NetNode.ExecutionPerks.VampireKiller };
        var line = MobWireCodec.BuildMobEventsLine([whip.ToEvent(93, 18), hit.ToEvent(93, 18)]);
        Receive(host, line, seat);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.Equal((seat, whip.Perks, hit.Damage, hit.Source), (hits[0].UserId, hits[0].Perks,
            hits[0].DamageHint, hits[0].Source));
        Assert.Equal(perks, hits[1].Perks);
        NetNode.ReleaseConsumedList(hits);
        Receive(other, MobWireCodec.BuildMobEventsLine([whip.ToEvent(93, 18)]));
        Assert.False(other.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData("Dooku", 16)]
    [InlineData("Collector", 17)]
    [InlineData("DookuBeast|DookuBeast", 20)]
    [InlineData("DookuBeast", 28)]
    public void VampireKillerCannotBeCombinedWithOtherBossEvents(string target, int flags)
    {
        using var host = Peer(1);
        var hit = new ClientHitIntent(0, 20, 50, 178, target, Perks: (NetNode.ExecutionPerks)flags);
        Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(93, 18)]), 3);
        Assert.False(host.TryConsumeMobHits(out _));
    }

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
    [InlineData("NaN|0|p1")]
    [InlineData("0|0|p2")]
    [InlineData("1|0|p16")]
    [InlineData("1|0|p8")]
    [InlineData("1|0|p11")]
    [InlineData("1|0|guard|mercy")]
    [InlineData("1|0|guard|1|1|0|1|0")]
    [InlineData("1|0|strike|1|1|0|1")]
    [InlineData("1|0|strike|256|1|0|1|0")]
    [InlineData("1|0|strike|1|2|0|1|0")]
    [InlineData("1|0|strike|1|1|NaN|1|0")]
    [InlineData("1|0|p1|1|1|0|Infinity|0")]
    [InlineData("1|0|strike|1|1|0|1|-1")]
    [InlineData("1|0|strike|b0|NaN|0|0")]
    [InlineData("1|0|strike|b0|0|Infinity|0")]
    [InlineData("1|0|strike|b0|0|0|0")]
    [InlineData("1|0|strike|b1|0|1|0")]
    [InlineData("1|0|strike|b1|0|-1|5")]
    [InlineData("1|0|strike|b2|1|0|NaN")]
    [InlineData("1|0|strike|b3|1|0|-1")]
    [InlineData("1|0|strike|b4|1|0|0")]
    [InlineData("1|0|guard|b0|1|0|0")]
    [InlineData("1|0|strike|1|1|0|1|0|b0|-40|0|0")]
    [InlineData("1|0|strike|1|x|0|1|0|b0|0|-1|0")]
    [InlineData("1|0|strike|1|1s25|0|1|0|b1|0|-1|0")]
    [InlineData("1|0|strike|1|1|0|1|0|b0|1|-1")]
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

    [Theory]
    [InlineData(450, 500)]
    [InlineData(45, 500)]
    [InlineData(990, 1100)]
    [InlineData(0, 500)]
    public void EnemyHealthFirstHitCarriesItsOwnScaleBeforeTheInitialState(int life, int max)
    {
        using var guest = Peer(2);
        Receive(guest, MobWireCodec.BuildMobEventsLine(
            [new(7, 10, 20, -1, [MobWireCodec.HostHit(life, max)], "Zombie", 42)]));
        Assert.True(guest.TryConsumeMobHits(out var hits));
        Assert.True(new ClientMobHealth().TryHit(Assert.Single(hits), 100, out var health));
        Assert.Equal((life, max), (health.Life, health.MaxLife));
        NetNode.ReleaseConsumedList(hits);
    }

    [Fact]
    public void EnemyHealthRequiresAValidPairFromTheHost()
    {
        using var host = Peer(1);
        Receive(host, MobWireCodec.BuildMobEventsLine(
            [new(7, 10, 20, -1, [MobWireCodec.HostHit(0, 500)], "Zombie", 42)]), 2);
        Assert.False(host.TryConsumeMobHits(out _));

        using var guest = Peer(2);
        Receive(guest, MobWireCodec.BuildMobEventsLine(
            [new(7, 10, 20, -1, ["hit|101|m100", "hit|0|m0", "hit|3|m", "hit|-1|m500"], "Zombie", 42)]));
        Assert.False(guest.TryConsumeMobHits(out _));
    }

    [Fact]
    public void EnemyHealthOlderStateCannotReplaceTheMaximumOfANewerHit()
    {
        using var guest = Peer(2);
        Receive(guest, MobWireCodec.BuildMobStatesLine(
            [new(7, 10, 20, -1, 100, 100, "idle", "Zombie", "", 42, 1)]));
        Receive(guest, MobWireCodec.BuildMobEventsLine(
            [new(7, 10, 20, -1, [MobWireCodec.HostHit(450, 500)], "Zombie", 42)]));
        Assert.True(guest.TryConsumeMobHits(out var hits));
        Assert.True(new ClientMobHealth().TryHit(Assert.Single(hits), 500, out var health));
        Assert.True(guest.TryConsumeMobStates(out var states));
        var merged = health.WithState(Assert.Single(states));
        Assert.Equal((450, 500), (merged.Life, merged.MaxLife));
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

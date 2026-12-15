using SeamlessCoop.PortableCore;
using SeamlessCoop.Interaction;
using SeamlessCoop.Mobs.Bosses;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class CoopRegressionTests
{
    [Theory]
    [InlineData(1, 1.0, 1.0)]
    [InlineData(2, 1.8, 2.5)]
    [InlineData(3, 2.6, 4.0)]
    [InlineData(4, 3.4, 5.5)]
    [InlineData(5, 4.2, 7.0)]
    [InlineData(6, 5.0, 8.5)]
    public void EnemyHpScalesLinearlyWithAdditionalPlayers(int players, double regular, double boss)
    {
        Assert.Equal(regular, BossSyncConstants.GetBaseHpMultiplier(false, players), 10);
        Assert.Equal(boss, BossSyncConstants.GetBaseHpMultiplier(true, players), 10);
    }

    [Fact]
    public void LiftCallsUseTheFixedShaftAndTheConnectedPlayer()
    {
        var trip = new InterElevatorEvent(1, 71, "Observatory", 0, 30, 32, 128, 244, 128);
        Assert.True(InterElevatorEvent.TryRead(trip.Payload(), 6, out var received));
        Assert.Equal(trip with { UserId = 6 }, received);
        Assert.True(received.Matches(30, 32, 128, 244));
        Assert.False(received.Matches(30, 32, 40, 127));
        Assert.False(received.Matches(33, 35, 128, 244));
        Assert.True(InterElevatorEvent.TryRead((trip with { Destination = 244 }).Payload(), null, out _));
    }

    [Fact]
    public void RejectLiftCommandsOutsideTheTrackOrWithoutAValidIdentity()
    {
        var trip = new InterElevatorEvent(2, 71, "Observatory", 0, 30, 32, 128, 244, 244);
        foreach (var invalid in new[] {
            trip with { Destination = 245 }, trip with { Destination = 127 },
            trip with { Top = 244 }, trip with { Right = 29 }, trip with { UserId = 7 },
            trip with { Sequence = 0 }, trip with { Room = -1 }, trip with { LevelId = "" }
        })
            Assert.False(InterElevatorEvent.TryRead(invalid.Payload(), null, out _));
        Assert.False(InterElevatorEvent.TryRead("2|30|40|3|Observatory", 2, out _));
    }

    [Fact]
    public void OnlyPeersOnTheSameSideOfTheSameRewardDoorAreVisible()
    {
        const string map = "T_PurpleGarden";
        foreach (int local in new[] { 0, 43517432, 1745987563 })
        foreach (int remote in new[] { 0, 43517432, 1745987563 })
            Assert.Equal(local == remote, RoomVisibility.Matches(map, local, map, remote));
        Assert.False(RoomVisibility.Matches(map, 0, "PrisonStart", 0));
        Assert.False(RoomVisibility.Matches(map, 2, null, null));
        Assert.False(RoomVisibility.Matches(map, -1, map, 0));
        Assert.True(RoomVisibility.Matches(map, 0, null, null));
    }

    [Fact]
    public void MultipleEntrancesUseOneRoomAcrossDifferentLoadOrders()
    {
        (int, int, int)[] Host(int room) => room == 0
            ? [(171, 60, 2), (174, 123, 3), (190, 123, 2)] : [(92, 28, 0)];
        (int, int, int)[] Peer(int room) => room == 4
            ? [(190, 123, 1), (174, 123, 0), (171, 60, 1)] : [(92, 28, 4)];
        var castle = RoomVisibility.Branch(0, 2, Host);
        Assert.True(castle > 0);
        Assert.Equal(castle, RoomVisibility.Branch(4, 1, Peer));
        Assert.NotEqual(castle, RoomVisibility.Branch(4, 0, Peer));
        Assert.Equal(0, RoomVisibility.Branch(4, 4, Peer));
    }

    [Fact]
    public void NestedDoorsAtTheSameCoordinatesHaveDistinctParents()
    {
        (int, int, int)[] Doors(int room) => room switch
        {
            0 => [(105, 152, 1), (180, 148, 2)],
            1 => [(21, 22, 0), (32, 22, 3)],
            2 => [(25, 28, 0), (32, 22, 4)],
            _ => []
        };
        var first = RoomVisibility.Branch(0, 3, Doors);
        var second = RoomVisibility.Branch(0, 4, Doors);
        Assert.NotEqual(first, second);
        Assert.False(RoomVisibility.Matches("PrisonStart", first, "PrisonStart", second));
        Assert.NotEqual(first, RoomVisibility.Branch(0, 3, _ => []));
        Assert.Equal(-1, RoomVisibility.Branch(0, -1, Doors));
    }

    [Fact]
    public void CollectorProgressSurvivesRestartLocallyWithoutBeingBroadcast()
    {
        var book = new ProgressBook(new(), new() { ["i:Flask2"] = 1 });
        book.Observe(new() { ["i:Flask2"] = 1, ["c:Flask2"] = 3 }, paired: true);
        Assert.True(book.Dirty);
        Assert.Empty(book.Outgoing);
        var saved = book.Saved.Pack();
        Assert.Null(Unlocks.Parse(saved));
        var restored = Unlocks.Parse(saved, localFile: true)!;
        Assert.Equal(1, restored["i:Flask2"]);
        Assert.Equal(3, restored["c:Flask2"]);
        book = new(restored, new());
        book.Observe(new() { ["i:Flask2"] = 1, ["c:Flask2"] = 1 }, paired: false);
        Assert.Equal(0, book.Apply(new() { ["c:Flask2"] = 99 }, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(3, book.Saved["c:Flask2"]);
    }

    [Fact]
    public void DepositingABlueprintIsSharedButBuyingItIsPrivate()
    {
        var owner = new ProgressBook(new(), new());
        var friend = new ProgressBook(new(), new());
        owner.ShareBlueprint("A", delivered: false);
        Assert.Equal("b:A=1", owner.Outgoing.Pack());
        friend.Apply(owner.Outgoing, (_, _) => true);
        Assert.Empty(friend.Saved);
        Assert.Null(Unlocks.Parse(owner.Outgoing.Pack(), localFile: true));

        owner.Observe(new() { ["i:A"] = 1, ["c:A"] = 2 }, true);
        friend.Apply(owner.Outgoing, (_, _) => true);
        friend.Observe(new() { ["i:A"] = 1, ["c:A"] = 6 }, true);
        owner.Observe(new() { ["i:A"] = 2, ["p:A"] = 1 }, true, _ => false);
        Assert.Equal("i:A=1", owner.Outgoing.Pack());
        Assert.Equal("i:A=2,p:A=1", owner.Saved.Pack());
        Assert.Empty(friend.Outgoing);
        Assert.Equal(0, friend.Apply(new() { ["i:A"] = 2 }, (_, _) => throw new InvalidOperationException()));
        Assert.Equal("c:A=6,i:A=1", friend.Saved.Pack());
        Assert.Equal(2, Unlocks.Parse(owner.Saved.Pack(), localFile: true)!["i:A"]);
    }

    [Fact]
    public void OrdinaryMobSwitchesOnDamageWithoutFlickerAndDropsIneligibleSeats()
    {
        var threat = new PartyThreat();
        ThreatCandidate[] party = [new(1, 4), new(2, 4), new(3, 4), new(4, 4)];
        Assert.Equal(1, threat.Choose(party, false, 0, 1));
        threat.Hit(4, 20, 100, 0.1);
        Assert.Equal(1, threat.Choose(party, false, 1, 1));
        Assert.Equal(4, threat.Choose(party, false, 1.5, 1));
        Assert.Equal(3, threat.Choose([new(2, 7), new(3, 1)], false, 1.6, 0));
        Assert.Equal(0, threat.Recent(4, 1.6));
        Assert.Equal(0, threat.Choose([], false, 1.7, 0));
    }

    [Fact]
    public void BossCanSwitchToTheLastTwoSeatsInAFullParty()
    {
        var threat = new PartyThreat();
        var party = Enumerable.Range(1, 6).Select(id => new ThreatCandidate(id, 5)).ToArray();
        Assert.Equal(1, threat.Choose(party, true, 0, 1));
        threat.Hit(6, 20, 100, 2.9);
        Assert.Equal(6, threat.Choose(party, true, 3, 1));
        threat.Hit(5, 45, 100, 5.9);
        Assert.Equal(5, threat.Choose(party, true, 6, 1));
    }

    [Fact]
    public void TrackingReusesNativeAccelerationAndRespectsTheArrivalRadius()
    {
        Assert.Equal((5d, -5d), BossAim.Redirect(2, -1, -3, -1, 30, -40, 24));
        Assert.Equal((2d, -1d), BossAim.Redirect(2, -1, -3, -1, 0, 0, 24));
        Assert.Equal((2d, -1d), BossAim.Redirect(2, -1, 2, -1, 30, 10, 0));
        Assert.Equal((2d, -1d), BossAim.Redirect(2, -1, 4, -6, 23, 0, 24));
        Assert.Equal((2d, 4d), BossAim.Redirect(2, -1, -3, -1, 0, 24, 24));
    }

    [Fact]
    public void CollectorSwitchCarriesTheRoomBeforeTeleportAndTheDrinkStage()
    {
        for (int phase = 1; phase <= 4; phase++)
        for (int drinks = 0; drinks <= 4; drinks++)
        {
            var start = new CollectorRoom(phase, drinks);
            Assert.True(CollectorRoom.TryDecode(start.Encode(), out var received));
            Assert.Equal(start, received);
        }
        foreach (int? invalid in new int?[] { null, 0, -1, 21, int.MaxValue })
            Assert.False(CollectorRoom.TryDecode(invalid, out _));
        Assert.Equal(0, new CollectorRoom(5, 0).Encode());
    }

    [Fact]
    public void MeleeApproachUsesTheOtherSideAtAnArenaBoundary()
    {
        Assert.Equal(78, BossAim.Approach(70, 150, 72, 0, 240));
        Assert.Equal(128, BossAim.Approach(30, 56, 72, 0, 240));
        Assert.Equal(146, BossAim.Approach(230, 218, 72, 0, 240));
    }

    [Fact]
    public void SustainedDamageCannotMonopolizeBossAndMissingPlayersNeverWin()
    {
        var threat = new PartyThreat();
        ThreatCandidate[] party = [new(1, 0), new(2, 30), new(3, 16), new(4, 10)];
        Assert.Equal(1, threat.Choose(party, true, 0, 1));
        for (int i = 1; i <= 16 && threat.Current == 1; i++)
        {
            threat.Hit(1, 50, 100, i);
            threat.Hit(1, 50, 100, i);
            threat.Choose(party, true, i, 1);
        }
        Assert.Equal(4, threat.Current);
        Assert.Equal(1, threat.Choose([new(1, 0)], true, 16, 1));
        Assert.Equal(1, threat.Choose([new(1, 0)], true, 100, 1));
        Assert.Equal(0, threat.Choose([], true, 101, 1));
    }

    [Fact]
    public void BossCanRotateWhileEveryoneIsAliveAndRetargetsImmediatelyOnDown()
    {
        var threat = new PartyThreat();
        ThreatCandidate[] party = [new(1, 6), new(2, 6), new(3, 6), new(4, 6)];
        Assert.Equal(1, threat.Choose(party, true, 0, 1));
        Assert.Equal(1, threat.Choose(party, true, 4, 1));
        Assert.Equal(2, threat.Choose(party, true, 6, 1));
        Assert.Equal(3, threat.Choose(party, true, 12, 1));
        Assert.Equal(4, threat.Choose([new(4, 8)], true, 12.1, 1));
    }
}

using SeamlessCoop.PortableCore;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void DownedPlateUsesReliableStateDuringCinematicWithoutConsumingTheRescue()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        using var observer = Peer(3);
        var down = guest.BuildPlayerDownLine(new(2, true, 10, 20, "Challenge", bodyRoom: 0));
        Receive(observer, Receive(host, down, 2)!);
        foreach (var peer in new[] { host, observer })
        {
            Assert.True(peer.TryGetRemoteHpSnapshots(out var first));
            Assert.True(Assert.Single(first).Downed);
            NetNode.ReleaseConsumedList(first);
        }

        // The client uses a non-zero internal HP floor while waiting for help.
        Receive(observer, Receive(host, "HP|2|80|100|80|1|3", 2)!);
        foreach (var peer in new[] { host, observer })
        {
            Assert.True(peer.TryGetRemoteHpSnapshots(out var shown));
            var plate = Assert.Single(shown);
            Assert.Equal((true, 0, 100, 0, 0, 0),
                (plate.Downed, plate.Life, plate.MaxLife, plate.Lif, plate.BonusLife, plate.Recover));
            NetNode.ReleaseConsumedList(shown);
            Assert.True(peer.TryConsumePlayerDownStates(out var pending));
            Assert.True(Assert.Single(pending).IsDowned);
            NetNode.ReleaseConsumedList(pending);
        }

        var up = guest.BuildPlayerDownLine(new(2, false, 10, 20, "Challenge", revivedBy: 3, bodyRoom: 0));
        Receive(observer, Receive(host, up, 2)!);
        Receive(observer, Receive(host, "HP|2|35|100|35|0|0", 2)!);
        Assert.True(observer.TryGetRemoteHpSnapshots(out var awake));
        Assert.False(Assert.Single(awake).Downed);
        Assert.Equal(35, awake[0].Life);
        NetNode.ReleaseConsumedList(awake);

        Receive(observer, down);
        observer.BeginRetry();
        Receive(observer, down);
        Receive(observer, "HP|2|100|100|100|0|0");
        Assert.True(observer.TryGetRemoteHpSnapshots(out var next));
        Assert.False(Assert.Single(next).Downed);
        Assert.Equal(100, next[0].Life);
        NetNode.ReleaseConsumedList(next);
    }

    [Theory]
    [InlineData("Challenge", "PrisonStart", "PrisonStart", true)]
    [InlineData("Castle", "Challenge", "Castle", true)]
    [InlineData("Challenge", "Bank", "Castle", false)]
    [InlineData("Challenge", "Challenge", "Challenge", false)]
    [InlineData("PrisonStart", "Castle", "Castle", false)]
    [InlineData("PrisonStart", "Challenge", null, false)]
    public void OnlyPairedRiftSharesPartyDecisions(string here, string there, string? parent, bool paired)
    {
        Assert.Equal(paired, ChallengeRift.Paired(here, there, parent));
        // Both maps have room zero. Their corpses must remain separate.
        if (here != there) Assert.False(RoomVisibility.Matches(here, 0, there, 0));
    }

    [Fact]
    public void RiftCarryDoesNotCountAnIsolatedOrStaleDeath()
    {
        Assert.False(ChallengeRift.Confirmed(0, 800));
        Assert.False(ChallengeRift.Confirmed(400, 0));
        Assert.True(ChallengeRift.Confirmed(800, 200));
        Assert.False(ChallengeRift.Confirmed(800, 2100));
    }

    [Theory]
    [InlineData("Castle", 334911136, false)]
    [InlineData("StiltVillage", 505002, true)]
    [InlineData("Castle", 0, true)]
    public void DownedPacketSurvivesMissingDoorwayPoseAndHostRelay(string map, int room, bool withHead)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        using var observer = Peer(6);
        var previous = room == 0 ? 999 : 0;
        var pose = NetNode.BuildPosLine(2, 55, 33, 1, map, 10, previous, 0, 0);
        Receive(host, pose, 2);
        // No movement through the door ever arrives. A second guest even
        // sees the stale movement AFTER receiving the reliable down message.
        var line = guest.BuildPlayerDownLine(new(2, true, 230.5, 711, map, withHead,
            230, 710, withHead, "idle", bodyRoom: room));
        Receive(observer, Receive(host, line, 2)!);
        Receive(observer, pose);
        foreach (var peer in new[] { host, observer })
        {
            Assert.True(peer.TryGetRemotePose(2, out _, out _, out _, out var oldRoom));
            Assert.Equal(previous, oldRoom);
            Assert.True(peer.TryConsumePlayerDownStates(out var states));
            var body = Assert.Single(states);
            Assert.Equal(2, body.UserId);
            Assert.True(body.IsDowned);
            Assert.Equal(230.5, body.X);
            Assert.True(RoomVisibility.Matches(map, room, body.LevelId, body.BodyRoom));
            Assert.False(RoomVisibility.Matches(map, previous, body.LevelId, body.BodyRoom));
            Assert.Equal(withHead, body.HasHeadPosition);
            Assert.Equal(withHead ? "idle" : null, body.HeadAnim);
        }

        var up = guest.BuildPlayerDownLine(new(2, false, 230.5, 711, map, revivedBy: 6, bodyRoom: room));
        Receive(observer, Receive(host, up, 2)!);
        Assert.True(observer.TryConsumePlayerDownStates(out var revived));
        var result = Assert.Single(revived);
        Assert.False(result.IsDowned);
        Assert.Equal(6, result.RevivedBy);
        Assert.Equal(room, result.BodyRoom);
    }

    [Fact]
    public void TwoLocksUsingTheSameKeyRemainDistinctDuringRelay()
    {
        using var host = Peer(1);
        using var peer = Peer(3);
        foreach (int x in new[] { 304, 308 })
            Receive(peer, Receive(host, $"INTERDOOR|2|{x}|182|state_key_open/CastleKey|0|Castle#312@0", 2)!);
        Assert.True(peer.TryConsumeInterDoorEvents(out var events));
        Assert.Equal(new double[] { 304, 308 }, events.Select(e => e.X));
        Assert.All(events, e =>
        {
            Assert.Equal(2, e.UserId);
            Assert.Equal("state_key_open/CastleKey", e.Action);
            Assert.Equal("Castle#312@0", e.LevelId);
        });
    }
}

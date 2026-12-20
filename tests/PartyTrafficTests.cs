using System.Diagnostics;
using System.Text;
using SeamlessCoop.Network;
using SeamlessCoop.PortableCore;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(830842007)]
    public void PartyExitRetainsTheVotersLayerOnRelayAndCommit(int room)
    {
        using var host = Peer(1);
        using var voter = Peer(2);
        using var fallen = Peer(3);
        var vote = voter.BuildExitReadyLine(new(2, 55, 76, true, true, false, true, "StiltVillage", room: room));
        var relayed = Receive(host, vote, 2);
        Assert.NotNull(relayed);
        Receive(fallen, relayed);
        foreach (var node in new[] { host, fallen })
        {
            Assert.True(node.TryConsumeExitReadyStates(out var votes));
            Assert.Equal(room, Assert.Single(votes).Room);
            NetNode.ReleaseConsumedList(votes);
        }
        var commit = host.BuildExitCommitLine(new(1, 55, 76, "StiltVillage", "T_Crypt", room));
        Receive(fallen, commit);
        Assert.True(fallen.TryConsumeExitTransitionCommits(out var commits));
        var exit = Assert.Single(commits);
        Assert.Equal(room, exit.Room);
        Assert.Equal("T_Crypt", exit.DestinationLevelId);
        NetNode.ReleaseConsumedList(commits);
    }

    [Fact]
    public void OnlyBankCommitsCarryTheHostsReplacementBiome()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var cell = NetNode.ExitReadyState.BankVoteCell;
        var vote = guest.BuildExitReadyLine(new(2, cell.X, cell.Y, true, true, false, true, "T_Castle"));
        Receive(host, vote, 2);
        Assert.True(host.TryConsumeExitReadyStates(out var votes));
        var ready = Assert.Single(votes);
        Assert.Equal(cell, (ready.DoorCx, ready.DoorCy));
        NetNode.ReleaseConsumedList(votes);
        var line = host.BuildExitCommitLine(new(2, cell.X, cell.Y, "T_Castle", "Bank", 0, "Shipwreck"));
        Receive(host, line, 2);
        Assert.False(host.TryConsumeExitTransitionCommits(out _));
        Receive(guest, line.Replace("|Bank|", "|Castle|"));
        Receive(guest, line.Replace("Shipwreck", "Wrong/Id"));
        Receive(guest, line.Replace("Shipwreck", ""));
        Receive(guest, line);
        Assert.True(guest.TryConsumeExitTransitionCommits(out var batch));
        var bank = Assert.Single(batch);
        Assert.Equal(cell, (bank.DoorCx, bank.DoorCy));
        Assert.Equal("Bank", bank.DestinationLevelId);
        Assert.Equal("Shipwreck", bank.BankReplacedLevel);
        NetNode.ReleaseConsumedList(batch);
    }

    [Fact]
    public void InvalidRoomCannotBecomeAMainFloorVoteOrCommit()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        Receive(host, guest.BuildExitReadyLine(new(2, 55, 76, true, true, false, true, "StiltVillage", room: -1)), 2);
        Assert.False(host.TryConsumeExitReadyStates(out _));
        Receive(guest, host.BuildExitCommitLine(new(1, 55, 76, "StiltVillage", "T_Crypt", -1)));
        Assert.False(guest.TryConsumeExitTransitionCommits(out _));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(200)]
    [InlineData(240)]
    public void PoseVolumeDoesNotScaleWithRenderSpeed(int fps)
    {
        var moving = new PositionCadence();
        var idle = new PositionCadence();
        int walks = 0, rests = 0;
        for (int i = 0; i < fps * 5; i++)
        {
            long now = i * Stopwatch.Frequency / fps;
            if (moving.ShouldSend(now, i * 100.0 / fps, 10, 1, "A", 0, 0, 0)) walks++;
            if (idle.ShouldSend(now, 5, 10, 1, "A", 0, 0, 0)) rests++;
        }
        Assert.InRange(walks, 148, 151);
        Assert.InRange(rests, 38, 41);
    }

    [Fact]
    public void RoomElevatorFacingWarpAndRetryBypassTheMotionTimer()
    {
        var cadence = new PositionCadence();
        Assert.False(cadence.ShouldSend(0, double.NaN, 0, 1, "A", 0, 0, 0));
        Assert.True(cadence.ShouldSend(0, 0, 0, 1, "A", 0, 0, 0));
        Assert.False(cadence.ShouldSend(1, 1, 0, 1, "A", 0, 0, 0));
        Assert.True(cadence.ShouldSend(2, 1, 0, 1, "A", 7, 0, 0));
        Assert.True(cadence.ShouldSend(3, 1, 0, 1, "A", 7, 4, 0));
        Assert.True(cadence.ShouldSend(4, 1, 0, -1, "A", 7, 4, 0));
        Assert.True(cadence.ShouldSend(5, 73, 0, -1, "A", 7, 4, 0));
        Assert.True(cadence.ShouldSend(6, 73, 0, -1, "B", 7, 4, 0));
        Assert.True(cadence.ShouldSend(7, 73, 0, -1, "B", 7, 4, 1));
        Assert.False(cadence.ShouldSend(Stopwatch.Frequency / 8 + 6, 73, 0, -1, "B", 7, 4, 1));
        Assert.True(cadence.ShouldSend(Stopwatch.Frequency / 8 + 7, 73, 0, -1, "B", 7, 4, 1));

        var motion = new RemoteMotion();
        motion.Sample(0, 20, 1, "B", 7, false, 0);
        Assert.Equal((3d, 20d), motion.Sample(6, 20, 2, "B", 7, false, Stopwatch.Frequency / 30));
        Assert.Equal((6d, 20d), motion.Sample(6, 20, 2, "B", 7, false, Stopwatch.Frequency / 18));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstCopyOfExitVoteWinsAndDelayedPacketsCannotUndoCancellation(bool fastFirst)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        using var observer = Peer(5);
        string Vote(bool ready) => guest.BuildExitReadyLine(new(4, 107, 159, ready, ready, false, true, "PrisonStart"));
        static string Fast(string line) => line.Replace("EXITREADY|", "EXITFAST|");
        var idle = Vote(false);
        var ready = Vote(true);
        var fast = Fast(ready);
        Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType(ready));
        Assert.Equal(EP2PSend.k_EP2PSendUnreliable, NetNode.ResolveSteamSendType(fast));
        var accepted = Receive(host, fastFirst ? fast : ready, 2);
        Assert.StartsWith("EXITREADY|0|2|", accepted);
        Assert.Null(Receive(host, fastFirst ? ready : fast, 2));
        Assert.Null(Receive(host, idle, 2));
        Receive(observer, fast);
        Assert.False(observer.TryConsumeExitReadyStates(out _));
        Receive(observer, accepted!);
        var delayed = Vote(true);
        var cancel = Vote(false);
        var relayed = Receive(host, Fast(cancel), 2);
        Assert.NotNull(relayed);
        Receive(observer, relayed);
        Assert.Null(Receive(host, cancel, 2));
        Assert.Null(Receive(host, delayed, 2));
        Assert.Null(Receive(host, Fast(delayed), 2));
        Receive(observer, accepted!);
        foreach (var node in new[] { host, observer })
        {
            Assert.True(node.TryConsumeExitReadyStates(out var votes));
            Assert.Equal(2, votes.Count);
            Assert.Equal(2, votes[0].UserId);
            Assert.True(votes[0].Pressed && votes[0].InsideCircle);
            Assert.False(votes[1].Pressed);
            Assert.True(votes[0].Sequence < votes[1].Sequence);
            NetNode.ReleaseConsumedList(votes);
        }
        Receive(observer, "SCLEFT|2");
        var late = Vote(true);
        Receive(observer, Receive(host, late, 2)!);
        Assert.False(observer.TryConsumeExitReadyStates(out _));
        host.BeginRetry();
        Assert.Null(Receive(host, Fast(Vote(true)), 2));
        Assert.False(host.TryConsumeExitReadyStates(out _));
        guest.BeginRetry();
        Assert.NotNull(Receive(host, Vote(true), 2));
    }

    [Fact]
    public void LinkSamplesKeepBothTransportsSeparateAndExpireLateReplies()
    {
        var local = new SteamLinkProbe();
        var remote = new SteamLinkProbe();
        long stamp = Stopwatch.Frequency;
        Assert.False(local.Begin(stamp).HasPrevious);
        static string Line(byte[] packet) => Encoding.ASCII.GetString(packet).TrimEnd();
        foreach (bool reliable in new[] { false, true })
        {
            var request = Line(SteamLinkProbe.Packet(stamp, reliable, false));
            Assert.True(remote.Handle(request, stamp, out var reply, out var mode));
            Assert.NotNull(reply);
            Assert.Equal(reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable, mode);
            Assert.True(remote.Handle(request, stamp + 1, out var duplicate, out _));
            Assert.Null(duplicate);
            var rx = stamp + Stopwatch.Frequency / (reliable ? 5 : 50);
            Assert.True(local.Handle(Line(reply), rx, out var echo, out _));
            Assert.Null(echo);
            local.Handle(Line(reply), rx + stamp, out _, out _);
        }
        var first = local.Begin(stamp * 4);
        Assert.True(first.HasPrevious);
        Assert.Equal(200d, first.ReliableMs);
        Assert.Equal(20d, first.DatagramMs);
        local.Handle(Line(SteamLinkProbe.Packet(stamp, true, true)), 5 * stamp, out _, out _);
        Assert.True(local.Handle("SPING|U|wrong", stamp * 5, out var invalid, out _));
        Assert.Null(invalid);
        var missing = local.Begin(stamp * 7);
        Assert.Null(missing.ReliableMs);
        Assert.Null(missing.DatagramMs);
    }
}

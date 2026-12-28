using System.Text;
using System.Diagnostics;
using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.Network;
using SeamlessCoop.PortableCore;
using Serilog;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    // Same parser, forwarding and pending queues as Steam, with no native callback loop.
    private static NetNode Peer(int seat)
    {
        var peer = new NetNode(Log.Logger, seat == 1 ? NetRole.Host : NetRole.Client, default);
        if (seat != 1) Receive(peer, $"ID|{seat}");
        return peer;
    }

    private static string? Receive(NetNode peer, string line, int sender = 1)
    {
        Assert.True(peer.HandleLine(line.TrimEnd('\n'), sender, out var forward));
        return forward;
    }

    [Fact]
    public void PlayableHeadStaysWithItsPositionAcrossRelayLossAndRecall()
    {
        using var host = Peer(1);
        using var guest = Peer(3);
        var rune = new HomunculusPose(true, -55.5, 12.75);
        rune.SetPart(HomunculusPose.Eye, -4, -10.5, 1, 1);
        string Packet(long seq, HomunculusPose? pose) =>
            NetNode.BuildPosLine(2, 120, 144, -1, "Throne", seq, 0, 0, 0, pose);
        NetNode.RemoteSnapshot Snapshot()
        {
            Assert.True(guest.TryConsumeRemoteSnapshot(out var views));
            return Assert.Single(views);
        }

        var first = Receive(host, Packet(1, rune), 2)!;
        Receive(guest, first);
        var pose = Snapshot().Homunculus!;
        Assert.True(pose.Attached);
        Assert.Equal((-55.5, 12.75), (pose.OffsetX, pose.OffsetY));
        Assert.Equal((-4d, -10.5, 1d, 1d), pose.Part(HomunculusPose.Eye));
        var blob = Receive(host, Packet(3, new HomunculusPose(false, 0, 0)), 2)!;
        Receive(guest, blob);
        Receive(guest, first);
        Assert.False(Snapshot().Homunculus!.Attached);
        Receive(guest, Packet(7, null).TrimEnd() + "|corrupt");
        Assert.Equal(3, Snapshot().PositionSequence);
        Receive(guest, Receive(host, Packet(5, null), 2)!);
        Receive(guest, blob);
        Assert.Null(Snapshot().Homunculus);

        var cadence = new PositionCadence();
        Assert.True(cadence.ShouldSend(0, 1, 1, 1, "A", 0, 0, 0));
        Assert.True(cadence.ShouldSend(1, 1, 1, 1, "A", 0, 0, 0, true));
        Assert.True(cadence.ShouldSend(Stopwatch.Frequency / 20, 1, 1, 1, "A", 0, 0, 0, true));
        Assert.True(cadence.ShouldSend(Stopwatch.Frequency / 20 + 1, 1, 1, 1, "A", 0, 0, 0));
    }

    [Theory]
    [InlineData(2, 20, 20)]
    [InlineData(2, 20, 200)]
    [InlineData(3, 200, 200)]
    [InlineData(3, 20, 200)]
    [InlineData(4, 20, 200)]
    [InlineData(5, 20, 200)]
    [InlineData(6, 20, 200)]
    [InlineData(6, 200, 200)]
    public void PlayersNeverGoBackwardsWithLossJitterAndRelaying(int players, int minMs, int maxMs)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var random = new Random(177);
        int Delay() => random.Next(minMs, maxMs + 1);
        var packets = new PriorityQueue<(int Seat, string Wire, bool Relayed), int>();
        for (int seat = 2; seat <= players; seat++)
        for (int frame = 1; frame <= 240; frame++)
        {
            if (frame % 17 == 0) continue;
            string map = frame <= 120 ? "PrisonStart" : "Sewers";
            var wire = NetNode.BuildPosLine(1, frame, seat, 1, map, frame, frame / 40, 0, 0);
            packets.Enqueue((seat, wire, false), frame * 16 + Delay());
            if (frame % 19 == 0) packets.Enqueue((seat, wire, false), frame * 16 + Delay());
        }
        var last = new int[2, players + 1];
        while (packets.TryDequeue(out var p, out var time))
        {
            var target = p.Relayed ? guest : host;
            var forward = Receive(target, p.Wire, p.Relayed ? 1 : p.Seat);
            if (forward != null && p.Seat != 2)
                packets.Enqueue((p.Seat, forward, true), time + Delay());
            Assert.True(target.TryGetRemotePosition(p.Seat, out var x, out var y, out var map));
            Assert.Equal(p.Seat, y);
            Assert.Equal(x <= 120 ? "PrisonStart" : "Sewers", map);
            ref var applied = ref last[p.Relayed ? 1 : 0, p.Seat];
            Assert.True(x >= applied);
            applied = (int)x;
        }
        for (int seat = 2; seat <= players; seat++)
        {
            Assert.Equal(240, last[0, seat]);
            if (seat > 2) Assert.Equal(240, last[1, seat]);
        }
    }

    [Fact]
    public void LatePositionsCannotRecreateDepartedGuestsOrCrossLevelBoundary()
    {
        using var guest = Peer(2);
        Receive(guest, NetNode.BuildPosLine(3, 1, 2, 1, "A", 1, 0, 0, 0));
        Receive(guest, "LEVEL|3|B|3|0");
        Receive(guest, NetNode.BuildPosLine(3, 1, 2, 1, "A", 2, 0, 0, 0));
        Assert.False(guest.TryGetRemotePosition(3, out _, out _, out _));
        Receive(guest, NetNode.BuildPosLine(3, 8, 9, 1, "B", 4, 0, 0, 0));
        Receive(guest, "LEVEL|3|A|2|0");
        Assert.True(guest.TryGetRemotePosition(3, out _, out _, out var map));
        Assert.Equal("B", map);
        Receive(guest, "SCLEFT|3");
        Receive(guest, NetNode.BuildPosLine(3, 9, 10, 1, "B", 5, 0, 0, 0));
        Assert.False(guest.TryGetRemotePosition(3, out _, out _, out _));
    }

    [Fact]
    public void HiddenGhostKeepsItsLatestPoseWhenTheRoomChanges()
    {
        using var guest = Peer(2);
        Receive(guest, NetNode.BuildPosLine(1, 0, 0, 1, "A", 1, 2, 0, 0));
        Receive(guest, "ANIM|1|idle|2|1");
        Receive(guest, "HEADANIM|1|flame");
        Assert.True(guest.TryConsumeRemoteSnapshot(out var hidden));
        NetNode.ReleaseConsumedList(hidden);
        Receive(guest, NetNode.BuildPosLine(1, 30, 10, 1, "A", 2, 3, 0, 0));
        Assert.True(guest.TryConsumeRemoteSnapshot(out var visible));
        var pose = Assert.Single(visible);
        Assert.Equal(3, pose.RoomId);
        Assert.True(pose.HasAnim && pose.HasHeadAnim);
        Assert.Equal("idle", pose.Anim);
        Assert.Equal("flame", pose.HeadAnim);
        NetNode.ReleaseConsumedList(visible);
    }

    [Fact]
    public void GuestInteractionPosesSurviveRelayAndOnlyAWeaponSwingReplacesTheBodyPose()
    {
        using var host = Peer(1);
        using var observer = Peer(3);
        void Relay(string line)
        {
            Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType(line));
            var forwarded = Receive(host, line, 2);
            Assert.NotNull(forwarded);
            Receive(observer, forwarded);
        }
        void CheckPose(string? name, int? value = null, bool? reverse = null)
        {
            foreach (var peer in new[] { host, observer })
            {
                Assert.True(peer.TryConsumeRemoteSnapshot(out var snapshot));
                var pose = Assert.Single(snapshot);
                Assert.Equal(2, pose.Id);
                Assert.Equal(name != null, pose.HasAnim);
                Assert.Equal(name, pose.Anim);
                Assert.Equal(value, pose.AnimQueue);
                Assert.Equal(reverse, pose.AnimG);
                NetNode.ReleaseConsumedList(snapshot);
            }
        }

        var pos = Receive(host, NetNode.BuildPosLine(2, 15, 10, 1, "A", 1, 0, 0, 0), 2);
        Assert.NotNull(pos);
        Receive(observer, pos);
        Relay("ANIM|2|@item:carry|2|0");
        CheckPose("@item:carry", 2, false);
        Relay("ANIM|2|@item:carry|1|1");
        CheckPose("@item:carry", 1, true);
        Relay("ANIM|2|@pad:transit||");
        CheckPose("@pad:transit");
        Relay("ANIM|2|@pad:arrival|33|");
        CheckPose("@pad:arrival", 33);
        Relay("ANIM|2|idle||");
        Relay("ATK|2|__effect|-1|0|ATK");
        CheckPose("idle");
        Relay("ATK|2|StartSword|0|54|ATK");
        CheckPose(null);
        Relay("ANIM|2|idle||");
        CheckPose("idle");
    }

    [Fact]
    public void RepeatedParryIsNewEvenWhenTheIntermediateIdleWasNotRendered()
    {
        using var guest = Peer(3);
        Receive(guest, NetNode.BuildPosLine(2, 15, 10, 1, "A", 1, 0, 0, 0));
        long Revision()
        {
            Assert.True(guest.TryConsumeRemoteSnapshot(out var frames));
            var pose = Assert.Single(frames);
            NetNode.ReleaseConsumedList(frames);
            Assert.Equal("blockEndWoodenShield", pose.Anim);
            return pose.AnimRevision;
        }
        const string parry = "ANIM|2|blockEndWoodenShield||";
        Receive(guest, parry);
        var first = Revision();
        Receive(guest, NetNode.BuildPosLine(2, 16, 10, 1, "A", 2, 0, 0, 0));
        Assert.Equal(first, Revision());
        Receive(guest, "ANIM|2|idle||");
        Receive(guest, parry);
        Assert.True(Revision() > first);
    }

    [Fact]
    public void RetriedParriesAreSpacedOutAndNeverOverrideANewerMove()
    {
        using var guest = Peer(3);
        Receive(guest, NetNode.BuildPosLine(2, 15, 10, 1, "A", 1, 0, 0, 0));
        NetNode.RemoteSnapshot Pose()
        {
            Assert.True(guest.TryConsumeRemoteSnapshot(out var frames));
            var pose = Assert.Single(frames);
            NetNode.ReleaseConsumedList(frames);
            return pose;
        }
        var playback = new BodyPosePlayback();
        long Tick(int ms) => Stopwatch.Frequency + Stopwatch.Frequency * ms / 1000;
        const string parry = "ANIM|2|blockEndWoodenShield||";
        Receive(guest, "ANIM|2|idle||");
        Assert.True(playback.TryBegin(Pose(), Tick(0)));
        for (int i = 0; i < 3; i++) Receive(guest, parry);
        Assert.True(playback.TryBegin(Pose(), Tick(10)));
        Assert.False(playback.TryBegin(Pose(), Tick(20)));
        Assert.True(playback.TryBegin(Pose(), Tick(90)));
        Assert.True(playback.TryBegin(Pose(), Tick(170)));
        Assert.False(playback.TryBegin(Pose(), Tick(255)));
        Receive(guest, parry);
        Receive(guest, parry);
        Assert.True(playback.TryBegin(Pose(), Tick(300)));
        Receive(guest, "ANIM|2|jumpUp||");
        Assert.True(playback.TryBegin(Pose(), Tick(301)));
        Assert.False(playback.TryBegin(Pose(), Tick(500)));
    }

    [Theory]
    [InlineData("StartBow|0|123|9|ATK|1", NetNode.ShotVisual.Pierce, 9)]
    [InlineData("MagicBow|1|123|ATK|2", NetNode.ShotVisual.SuperPierce)]
    [InlineData("Starfury|0|-1|ATK|4", NetNode.ShotVisual.DoubleStars)]
    [InlineData("StartBow|0|123|ATK|5", NetNode.ShotVisual.Pierce)]
    [InlineData("Starfury|1|123|ATK", NetNode.ShotVisual.None)]
    [InlineData("StartBow|0|123|ATK|77", NetNode.ShotVisual.None)]
    [InlineData("StartBow|0|123|ATK|1|2", NetNode.ShotVisual.None)]
    [InlineData("Starfury|1|123|INT|4", NetNode.ShotVisual.None)]
    [InlineData("__effect|-1|123|8|ATK|3", NetNode.ShotVisual.None, 8)]
    public void ShotVisualsStayWithOneWeaponSwingAcrossTheHost(string payload, NetNode.ShotVisual expected,
        int? ammo = null)
    {
        using var host = Peer(1);
        using var guest = Peer(3);
        var relay = Receive(host, $"ATK|2|{payload}", 2)!;
        Receive(guest, relay);
        foreach (var peer in new[] { host, guest })
        {
            Assert.True(peer.TryConsumeRemoteAttacks(out var attacks));
            var attack = Assert.Single(attacks);
            Assert.Equal(2, attack.Id);
            Assert.Equal(expected, attack.Shot);
            Assert.Equal(ammo, attack.Ammo);
            NetNode.ReleaseConsumedList(attacks);
        }
    }

    [Fact]
    public void SwitchingHandsDoesNotReplayThePreviousSwingWithTheNewWeapon()
    {
        using var guest = Peer(3);
        Receive(guest, "ATK|2|StartSword|0|-1|ATK");
        Receive(guest, "ATK|1|StartBow|0|5|ATK");
        Receive(guest, "ATK|2|__effect|-1|25|ATK");
        Receive(guest, "ATK|2|DualDaggers|1|7|ATK");
        Receive(guest, "ATK|2|StartSword|0|-1|INT");
        Assert.True(guest.TryConsumeRemoteAttacks(out var attacks));
        Assert.Equal(new[] { "StartBow", "__effect", "DualDaggers" },
            attacks.Where(a => a.Action == RemoteAttackAction.Attack).Select(a => a.Kind));
        NetNode.ReleaseConsumedList(attacks);
    }

    [Theory]
    [InlineData("ATK|2|StartBow|1|90|INT", 0)]
    [InlineData("ANIM|2|idle||", 0)]
    [InlineData("ANIM|2|blockEndWoodenShield||", 0)]
    [InlineData("INV|2|StartBow|1|91|6", 0)]
    [InlineData("ATK|2|StartBow|1|91|INT", 1)]
    [InlineData("INV|2|StartBow|1|90|5", 1)]
    [InlineData("INV|2|StartSword|0|80", 1)]
    [InlineData("ATK|2|StartBow|1|90|ATK", 2)]
    public void OnlyMatchingCancellationOrReplacementEndsQueuedWeaponStarts(string next, int expected)
    {
        using var host = Peer(1);
        using var guest = Peer(3);
        foreach (var message in new[] { "ATK|2|StartBow|1|90|ATK", next })
        {
            var relayed = Receive(host, message, 2);
            Assert.NotNull(relayed);
            Receive(guest, relayed);
        }
        foreach (var peer in new[] { host, guest })
        {
            peer.TryConsumeRemoteAttacks(out var actions);
            Assert.Equal(expected, actions.Count(a => a.Action == RemoteAttackAction.Attack));
            NetNode.ReleaseConsumedList(actions);
        }
    }

    [Fact]
    public void InvalidFramesCannotAdvanceThePositionSequence()
    {
        using var host = Peer(1);
        foreach (var wire in new[] {
            "2|NaN|5|1|A|100|1|0|0", "2|0|Infinity|1|A|100|1|0|0",
            "2|0|5|1|A|100|1|0", "2|0|5|1|A|100|1|0|1", "2|0|5|1|A|0|1|0|0" })
            Assert.Null(Receive(host, wire, 2));
        Assert.False(host.TryGetRemotePosition(2, out _, out _, out _));
        Assert.NotNull(Receive(host, "2|10|5|1|A|1|1|0|0", 2));
        Assert.True(host.TryGetRemotePosition(2, out var x, out _, out _));
        Assert.Equal(10, x);
    }

    [Fact]
    public void RetryRejectsOldMovementRescueAndExitMessagesInBothQueues()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        string[] messages = [
            NetNode.BuildPosLine(1, 1, 2, 1, "PrisonStart", 1, 0, 0, 0),
            host.BuildPlayerDownLine(new(1, true, 1, 2, "PrisonStart")),
            host.BuildPlayerReviveLine(new(1, 2)),
            host.BuildExitReadyLine(new(1, 34, 51, true, true, false, true, "PrisonStart")),
            host.BuildExitCommitLine(new(1, 34, 51, "PrisonStart", "Sewers"))
        ];
        foreach (var line in messages) Receive(guest, line);
        Assert.True(guest.TryConsumeExitTransitionCommits(out _));
        guest.LastExitSequence = 1;
        guest.BeginRetry();
        foreach (var line in messages) Receive(guest, line);
        Assert.False(guest.TryGetRemotePosition(1, out _, out _, out _));
        Assert.False(guest.TryConsumePlayerDownStates(out _));
        Assert.False(guest.TryConsumePlayerReviveRequests(out _));
        Assert.False(guest.TryConsumeExitReadyStates(out _));
        Assert.False(guest.TryConsumeExitTransitionCommits(out _));
        host.BeginRetry();
        Receive(guest, host.BuildPlayerDownLine(new(1, false, 5, 7, "PrisonStart", revivedBy: 2)));
        Assert.True(guest.TryConsumePlayerDownStates(out var revived));
        Assert.Equal(2, Assert.Single(revived).RevivedBy);
        Assert.Equal(1, guest.LastExitSequence);
        using var nextLobby = Peer(2);
        Assert.Equal(0, nextLobby.LastExitSequence);
    }

    [Fact]
    public void MobMovesSplitAtUtf8BoundariesAndReassembleThroughReceiver()
    {
        using var peer = Peer(2);
        var batch = Enumerable.Range(1, 160).Select(i =>
            new NetNode.MobMoveSnapshot(i, 120.55 * i, 199.8, -1, "移动~0~1", 217, 123.456, 0.2, -0.9)).ToArray();
        var line = MobWireCodec.BuildMobMovesLine(batch);
        var parts = ProtocolWire.SplitMobMoves(line).ToArray();
        Assert.True(parts.Length > 1);
        foreach (var packet in parts.Reverse())
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(packet), 1, 1200);
            Assert.Equal(EP2PSend.k_EP2PSendUnreliable, NetNode.ResolveSteamSendType(packet));
            Receive(peer, packet);
        }
        Assert.True(peer.TryConsumeMobMoves(out var moves));
        Assert.Equal(batch, moves.OrderBy(m => m.Index));
    }

    [Fact]
    public void MobSplitCountsTheTagSeparatorsAndNewlineAtTheLimit()
    {
        const string start = "MOBMOVE|1,0,0,1,1,行,1,0,0;2,0,0,1,1,";
        const string end = ",1,0,0\n";
        var padding = 1200 - Encoding.UTF8.GetByteCount(start + end);
        foreach (var bytes in new[] { 1199, 1200, 1201 })
        {
            var wire = start + new string('a', padding + bytes - 1200) + end;
            var parts = ProtocolWire.SplitMobMoves(wire).ToArray();
            Assert.Equal(bytes <= 1200 ? 1 : 2, parts.Length);
            Assert.All(parts, part => Assert.InRange(Encoding.UTF8.GetByteCount(part), 1, 1200));
            Assert.Equal(wire, "MOBMOVE|" + string.Join(';', parts.Select(p => p[8..^1])) + "\n");
        }
    }

    [Fact]
    public void OnlyOversizedSingleMoveUsesReliableFallback()
    {
        var line = MobWireCodec.BuildMobMovesLine([
            new(1, 0, 0, 1, "idle", 1), new(2, 0, 0, 1, new string('动', 410), 1), new(3, 0, 0, 1, "idle", 1)
        ]);
        Assert.Equal(new[] { EP2PSend.k_EP2PSendUnreliable, EP2PSend.k_EP2PSendReliable, EP2PSend.k_EP2PSendUnreliable },
            ProtocolWire.SplitMobMoves(line).Select(NetNode.ResolveSteamSendType));
    }

    [Fact]
    public void MobDeltaInSameRenderFrameKeepsNewestPositionAndAnimation()
    {
        using var peer = Peer(2);
        foreach (var t in new[] { 20, 24, 22, 24, 19 })
            Receive(peer, MobWireCodec.BuildMobMovesLine([new(5, t, 0, 1, t == 20 ? "run" : "", 11, t)]));
        Receive(peer, "MOBMOVE|5,NaN,1,1,11,idle,25,0,0");
        Receive(peer, MobWireCodec.BuildMobMovesLine([new(5, 8, 0, 1, "idle", 12, 1)]));
        Assert.True(peer.TryConsumeMobMoves(out var pending));
        Assert.Equal(2, pending.Count);
        Assert.Equal(24, pending[0].X);
        Assert.Equal("run", pending[0].AnimPayload);
        Assert.Equal(12, pending[1].Generation);
    }

    [Theory]
    [InlineData(1, 2, 3)]
    [InlineData(1, 3, 2)]
    [InlineData(2, 1, 3)]
    [InlineData(2, 3, 1)]
    [InlineData(3, 1, 2)]
    [InlineData(3, 2, 1)]
    public void MotionAndAnimationKeepIndependentTimestamps(int a, int b, int c)
    {
        using var peer = Peer(2);
        foreach (var t in new[] { a, b, c })
            Receive(peer, MobWireCodec.BuildMobMovesLine([new(5, t, 2, 1,
                t == 1 ? "idle" : t == 2 ? "run" : "", 11, t, t, t)]));
        Assert.True(peer.TryConsumeMobMoves(out var pending));
        var move = Assert.Single(pending);
        Assert.Equal(3, move.X);
        Assert.Equal(3, move.Dx);
        Assert.Equal(3, move.Time);
        Assert.Equal("run", move.AnimPayload);
        Assert.Equal(2, move.Animation.Time);
        // Across render frames, a late update can change only the still-outdated pose.
        var changed = move.Animation.Merge(new("jump", 2.5));
        Assert.Equal("jump", changed.Payload);
        Assert.Equal(changed, changed.Merge(new("idle", 1)));
        Assert.Equal(changed, changed.Merge(new("", 4)));
    }

    [Theory]
    [InlineData(0, 2, 0.68, 0.8)]
    [InlineData(1, 0, 0.34, 1.0)]
    [InlineData(2, 0, 0.34, 1.0)]
    [InlineData(-1, 1, 0.34, 1.0)]
    [InlineData(-1, 2, 0.34, 1.0)]
    [InlineData(-1, -1, 0.68, 0.8)]
    public void PartyDisplayTracksLiveModeAndFallsBackToGameMode(int mode, int fallback, double name, double bar)
    {
        var scales = SeamlessCoop.Core.Services.DisplayScaleProvider.ResolveScales(mode, fallback);
        Assert.Equal(name, scales.Nickname);
        Assert.Equal(bar, scales.Plate);
    }

    [Fact]
    public void RelayedHealthUsesTheSendingSeatAndIgnoresPartialUpdates()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        using var other = Peer(3);
        guest.SendHP(14.5, 120, 14.5, 1, 0);
        Assert.True(guest.TryBuildLocalHpLine(out var cached));
        var line = Receive(host, "HP|1|15|120|15|1|0", 2);
        Assert.Equal(cached, line);
        Assert.Equal("HP|2|15|120|15|1|0\n", line);
        Receive(other, line!);
        Receive(other, "HP|2|0|120|0");
        Receive(other, "HP|2|broken|120|0|1|0");
        Assert.True(other.TryGetRemoteHpSnapshots(out var states));
        var current = Assert.Single(states);
        Assert.Equal(2, current.Id);
        Assert.Equal(15, current.Life);
        Assert.Equal(120, current.MaxLife);
        NetNode.ReleaseConsumedList(states);
    }

    [Fact]
    public void ChangeOnlyMessagesRemainOrderedAndAttacksRoundTrip()
    {
        foreach (var tag in new[] { "MOBDRAW", "MOBSTATE2", "MOBREG", "HP", "ANIM", "HEADANIM",
                     "PDOWN", "PREVIVE", "MOBEVENT", "EXITCOMMIT", "SCDELTA", "SCDROP" })
            Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType(tag + "|1\n"));
        using var peer = Peer(2);
        var attack = new NetNode.MobAttack(4, "speed,up", true, 8, 19, 42, 6, -1, generation: 44);
        Receive(peer, MobWireCodec.BuildMobAttackLine(attack));
        Assert.True(peer.TryConsumeMobAttacks(out var pending));
        Assert.Equal(attack, Assert.Single(pending));
    }

    [Fact]
    public void JavelinAimAndStopIdentifyTheSameThrowWithoutReportingDamage()
    {
        using var host = Peer(1);
        using var guest = Peer(3);
        int aim = (644 << 16) | 181;
        var release = MobWireCodec.BuildMobEventsLine([new(124, 10, 20, 1,
            [$"attack|%40oldcc%3AjavelinThrow|0|0|0|{aim}|3|1|91"], "JavelinSnake", 42)]);
        Receive(guest, release);
        Assert.True(guest.TryConsumeMobAttacks(out var shots));
        var shot = Assert.Single(shots);
        Assert.Equal("@oldcc:javelinThrow", shot.SkillId);
        Assert.Equal(aim, shot.Data);
        Assert.Equal(91, shot.AttackSeq);

        var contact = MobWireCodec.BuildMobEventsLine([new(124, 10, 20, 1,
            ["javelinStop|91", "javelinStop|-1", "javelinStop|0", "javelinStop|91|2"], "JavelinSnake", 42)]);
        Assert.Null(Receive(host, contact, 3));
        Assert.True(host.TryConsumeMobAttacks(out var reports));
        var stop = Assert.Single(reports);
        Assert.Equal((shot.Index, shot.Generation, shot.AttackSeq, 3),
            (stop.Index, stop.Generation, stop.AttackSeq, stop.TargetUserId));
        Assert.False(host.TryConsumeMobHits(out _));
        Receive(guest, contact);
        Assert.False(guest.TryConsumeMobAttacks(out _));
    }

    [Fact]
    public void OnlyHostConfirmsDeathsEvenInsideMixedEventBatch()
    {
        using var host = Peer(1);
        var wire = MobWireCodec.BuildMobEventsLine([new(7, 10, 20, -1, ["hit|0|14", "die"], "Archer", 42)]);
        Assert.Null(Receive(host, wire, 4));
        Assert.False(host.TryConsumeMobDies(out _));
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(4, Assert.Single(hits).UserId);
        using var peer = Peer(6);
        Receive(peer, MobWireCodec.BuildMobDieLine(new(1, 7, 10, 20, 42, "Archer")));
        Assert.True(peer.TryConsumeMobDies(out var deaths));
        Assert.Equal(7, Assert.Single(deaths).MobIndex);
    }

    [Fact]
    public void GuestTimeoutAllowsLoadingAndEndsSilentSessionsWithoutSteamCallback()
    {
        long Seconds(int n) => n * Stopwatch.Frequency;
        Assert.False(NetNode.HasSteamGuestTimedOut(0, Seconds(7), false, 0));
        Assert.True(NetNode.HasSteamGuestTimedOut(0, Seconds(8), false, 0));
        Assert.False(NetNode.HasSteamGuestTimedOut(0, Seconds(29), true, 0));
        Assert.False(NetNode.HasSteamGuestTimedOut(0, Seconds(31), true, 1));
        Assert.False(NetNode.HasSteamGuestTimedOut(Seconds(30), Seconds(31), true, 0));
        Assert.True(NetNode.HasSteamGuestTimedOut(0, Seconds(30), true, 0));
        Assert.True(NetNode.HasSteamGuestTimedOut(0, Seconds(90), true, 1));
    }

    [Fact]
    public void OnlyShortMotionGapsBlendAndTheFinalFrameSettles()
    {
        var motion = new RemoteMotion();
        (double X, double Y) Sample(int x, int frame, int ms, int room = 0, bool snap = false) =>
            motion.Sample(x, 30, frame, "A", room, snap, Stopwatch.Frequency * ms / 1000);
        Assert.Equal((0d, 30d), Sample(0, 1, 0));
        Assert.Equal((4d, 30d), Sample(4, 2, 16));
        Assert.Equal((36d, 30d), Sample(54, 14, 216));
        Assert.InRange(Sample(54, 14, 241).X, 44.99, 45.01);
        Assert.Equal((54d, 30d), Sample(54, 14, 266));
        Assert.Equal((200d, 30d), Sample(200, 24, 390));
        Assert.Equal((220d, 30d), Sample(220, 30, 490, 1));
        Assert.Equal((240d, 30d), Sample(240, 35, 590, 1, true));
    }

    [Fact]
    public void ClientReceivesCompleteSplitBootstrapAndIgnoresDamagedChunks()
    {
        using var peer = Peer(2);
        var states = Enumerable.Range(1, 181).Select(id =>
            new NetNode.MobStateSnapshot(id, id + 0.25, 100, -1, 123, 250, "run", "Archer|Archer", "flags", 77, 800, 0.1, 0.2)).ToArray();
        foreach (var chunk in states.Chunk(32))
        {
            Assert.True(MobWireBinary.TryBuildMobStatesBinary(chunk, out var encoded));
            Receive(peer, "MOBSTATE2|" + Convert.ToBase64String(encoded![..^1]));
            Receive(peer, "MOBSTATE2|" + Convert.ToBase64String(encoded));
        }
        Assert.True(peer.TryConsumeMobStates(out var snapshot));
        Assert.Equal(states.Select((s, i) => s with { HealthOrder = i + 1 }), snapshot);
        Receive(peer, MobWireCodec.BuildMobStatesLine(states));
        Assert.True(peer.TryConsumeMobStates(out var textSnapshot));
        Assert.Equal(states.Select((s, i) => s with { HealthOrder = states.Length + i + 1 }), textSnapshot);
    }

    [Fact]
    public void RelayedReviveResponseChargesOnlyTheWinningGuestAtFourSlowHops()
    {
        using var host = Peer(1);
        using var target = Peer(2);
        using var winner = Peer(6);
        using var other = Peer(3);
        var hold = new RescueHold();
        var losingHold = new RescueHold();
        hold.Advance(2, true, true, 0);
        losingHold.Advance(2, true, true, 0);
        var now = Stopwatch.Frequency;
        Assert.True(hold.Advance(2, true, true, now));
        Assert.True(losingHold.Advance(2, true, true, now));
        var request = Receive(host, winner.BuildPlayerReviveLine(new(1, 2)), 6);
        Receive(target, request!);
        Assert.True(target.TryConsumePlayerReviveRequests(out var requests));
        var reviver = Assert.Single(requests).ReviverId;
        Assert.Equal(6, reviver);
        var ack = Receive(host, target.BuildPlayerDownLine(new(2, false, 24, 24, "A", revivedBy: reviver)), 2);
        Receive(winner, ack!);
        Receive(other, ack!);
        Assert.True(winner.TryConsumePlayerDownStates(out var states));
        var result = Assert.Single(states);
        Assert.False(hold.Expire(now + Stopwatch.Frequency * 800 / 1000));
        Assert.True(hold.Complete(result.UserId, result.RevivedBy, 6));
        Assert.False(hold.Complete(result.UserId, result.RevivedBy, 6));
        Assert.True(other.TryConsumePlayerDownStates(out var others));
        Assert.False(losingHold.Complete(2, Assert.Single(others).RevivedBy, 3));
    }

    [Fact]
    public void LaunchRequiresEveryConnectedSeatAndToleratesDeparture()
    {
        var gate = new LaunchConfirmations();
        gate.SetQueued(2, true);
        gate.SetQueued(2, true);
        gate.SetQueued(3, true);
        gate.SetQueued(4, true);
        Assert.True(gate.MarkReady(6));
        Assert.False(gate.MarkReady(6));
        Assert.False(gate.Covers([2, 3, 4, 5, 6]));
        Assert.True(gate.Covers([2, 3, 4, 6]));
        gate.SetQueued(5, true);
        Assert.True(gate.Covers([2, 3, 4, 5, 6]));
        gate.SetQueued(5, false);
        Assert.False(gate.Covers([2, 3, 4, 5, 6]));
    }

    [Fact]
    public void BudgetedMobRepairReachesTheTailAndHandlesShrinkingRegistries()
    {
        var cursor = new MobResyncCursor();
        var visited = new HashSet<int>();
        for (int pass = 0; pass < 4; pass++)
        {
            cursor.Begin(167, 48);
            var sent = 0;
            while (cursor.TryVisit(167, sent, out var index))
            {
                visited.Add(index);
                if (index % 6 != 0) sent++;
            }
            Assert.Equal(48, sent);
        }
        Assert.Equal(167, visited.Count);
        cursor.Begin(1, 48);
        Assert.True(cursor.TryVisit(1, 0, out var only));
        Assert.Equal(0, only);
        Assert.False(cursor.TryVisit(1, 0, out _));
    }
}

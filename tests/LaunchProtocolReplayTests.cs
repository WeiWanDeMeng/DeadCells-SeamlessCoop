using SeamlessCoop.PortableCore;
using SeamlessCoop.Network;
using SeamlessCoop.Tools;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class LaunchProtocolReplayTests
{
    [Fact]
    public void BossRushConfirmationSurvivesHostRetriesWithoutConsumingTheDoorSeed()
    {
        var run = CreateDescriptor() with
        {
            LaunchKind = "dc.LaunchMode+BossRush", BossRush = true, BossRushSeed = 12345,
            InitialLevelId = "BossRushZone", TargetArena = "BossRushZone", Route = "Trial1"
        };
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Client);
        try
        {
            var execute = new RunLaunchExecute(run.SessionId, run.RunId, run.Sequence);
            Assert.False(RunLaunchCoordinator.TryAcceptRemoteExecute(execute, out _));
            Assert.False(RunLaunchCoordinator.TryAcceptRemoteDescriptor(
                run with { ProtocolVersion = run.ProtocolVersion - 1 }, out _, out _));
            Assert.True(RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, out var ack, out var fresh), ack.Error);
            Assert.True(fresh);
            Assert.Null(RunLaunchCoordinator.BuildClientQueued(run.Sequence, true, ""));
            Assert.True(RunLaunchCoordinator.TryAcceptRemoteExecute(execute, out var error), error);
            var queued = RunLaunchCoordinator.BuildClientQueued(run.Sequence, true, "");
            Assert.NotNull(queued);
            Assert.True(RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, out _, out fresh));
            Assert.False(fresh);
            Assert.True(RunLaunchCoordinator.TryAcceptRemoteExecute(execute, out _));
            Assert.True(RunLaunchCoordinator.HasLocalQueued(run.Sequence));
            Assert.Equal(queued, RunLaunchCoordinator.BuildClientQueued(run.Sequence, true, ""));
            Assert.True(RunLaunchCoordinator.TryConsumeRemoteLaunch(0, out var launch, out error), error);
            Assert.Equal(run, launch);
            Assert.False(RunLaunchCoordinator.TryConsumeRemoteLaunch(0, out _, out _));
        }
        finally
        {
            RunLaunchCoordinator.OnRoleChanged(NetRole.Client, NetRole.None);
        }
    }

    [Fact]
    public void CommittedEnemyHealthCannotChangeOnRetry()
    {
        var run = CreateDescriptor() with { EnemyHealth = new EnemyHealthRules(25, 75, 2) };
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Client);
        try
        {
            Assert.True(RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, out var ack, out _), ack.Error);
            var changed = run with { EnemyHealth = new EnemyHealthRules(80, 150, 1) };
            Assert.False(RunLaunchCoordinator.TryAcceptRemoteDescriptor(changed, out _, out _));
            var changedAssist = run with { Assist = run.Assist with { EnemyHealth = .5, Revision = 1 } };
            Assert.False(RunLaunchCoordinator.TryAcceptRemoteDescriptor(changedAssist, out _, out _));
            Assert.True(RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, out _, out var fresh));
            Assert.False(fresh);
        }
        finally
        {
            RunLaunchCoordinator.OnRoleChanged(NetRole.Client, NetRole.None);
        }
    }

    [Fact]
    public void CommitLine_RoundTripsDescriptor()
    {
        var descriptor = CreateDescriptor() with
        {
            EnemyHealth = new EnemyHealthRules(0, 200, 3),
            Assist = new AssistRules(true, true, false, true, false, true, true, .525, .75, .4, 2)
        };
        Assert.False((descriptor with { EnemyHealth = new EnemyHealthRules(0, 201, 3) }).TryValidate(out _));
        Assert.False((descriptor with { Assist = descriptor.Assist with { EnemyDamage = double.NaN } }).TryValidate(out _));

        var line = RunLaunchWireCodec.BuildCommitLine(descriptor);
        Assert.StartsWith("RUNCOMMIT|", line, StringComparison.Ordinal);
        Assert.True(
            RunLaunchWireCodec.TryDecodeCommit(line["RUNCOMMIT|".Length..], out var decoded, out var error),
            error);
        Assert.NotNull(decoded);
        Assert.Equal(descriptor, decoded);
    }

    [Fact]
    public void AssistRoomUpdatesRequireValidNativeValuesAndARevision()
    {
        var rules = new AssistRules(true, true, true, false, true, false, true, .2, 1, .6, 4);
        static string Payload(AssistRules r) => RunLaunchWireCodec.BuildAssistLine(r)["ASSIST|".Length..];
        Assert.True(RunLaunchWireCodec.TryDecodeAssist(Payload(rules), out var copy));
        Assert.Equal(rules, copy);
        Assert.False(RunLaunchWireCodec.TryDecodeAssist(Payload(rules with { Revision = 0 }), out _));
        Assert.False(RunLaunchWireCodec.TryDecodeAssist(Payload(rules with { EnemyHealth = .19 }), out _));
        Assert.False(RunLaunchWireCodec.TryDecodeAssist(Payload(rules with { TrapDamage = 1.1 }), out _));
        Assert.False(RunLaunchWireCodec.TryDecodeAssist("invalid", out _));
    }

    [Fact]
    public void ReplayRejectsStaleAndIllegalTransitions()
    {
        var state = new CoopSessionStateMachine();

        Assert.True(state.TryTransition(CoopSessionPhase.Lobby, 1, "connected", out var error), error);
        Assert.True(state.TryTransition(CoopSessionPhase.LaunchCommitted, 2, "commit", out error), error);
        Assert.False(state.TryTransition(CoopSessionPhase.Playing, 2, "stale", out error));
        Assert.Contains("Stale transition", error, StringComparison.Ordinal);
        Assert.False(state.TryTransition(CoopSessionPhase.Disconnected, 3, "illegal", out error));
        Assert.Contains("Illegal co-op session transition", error, StringComparison.Ordinal);
        Assert.Equal(CoopSessionPhase.LaunchCommitted, state.Phase);
    }

    [Fact]
    public void MalformedAndOversizedCommitPayloadsAreRejected()
    {
        Assert.False(RunLaunchWireCodec.TryDecodeCommit("not-base64", out _, out var malformedError));
        Assert.False(string.IsNullOrWhiteSpace(malformedError));

        var oversized = new string('A', 64 * 1024 + 1);
        Assert.False(RunLaunchWireCodec.TryDecodeCommit(oversized, out _, out var oversizedError));
        Assert.Contains("exceeds", oversizedError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ClientLaunchGateMapsToPortableSessionPhases()
    {
        Assert.Equal(
            CoopSessionPhase.LaunchCommitted,
            RunLaunchCoordinator.MapClientLaunchPhaseToSessionPhase(LobbySession.ClientLaunchPhase.Armed));
        Assert.Equal(
            CoopSessionPhase.LoadingLevel,
            RunLaunchCoordinator.MapClientLaunchPhaseToSessionPhase(LobbySession.ClientLaunchPhase.Starting));
        Assert.Equal(
            CoopSessionPhase.Playing,
            RunLaunchCoordinator.MapClientLaunchPhaseToSessionPhase(LobbySession.ClientLaunchPhase.InRun));
    }

    [Fact]
    public void RealtimeBudgetDropsOnlyWhenWindowIsFull()
    {
        var budget = new NetPacketBudget(maxBytes: 10, windowMilliseconds: 1000);

        Assert.True(budget.TryConsume(6));
        Assert.False(budget.TryConsume(5));
        Assert.Equal(1, budget.DroppedPackets);
        Assert.Equal(5, budget.DroppedBytes);
    }

    [Fact]
    public void LifecycleTrackerInvalidatesOldGenerationOnStop()
    {
        var tracker = new LifecycleTracker("replay");
        var generation = tracker.Start();

        Assert.True(tracker.IsCurrent(generation));
        Assert.True(tracker.TryBeginStop());
        Assert.False(tracker.IsCurrent(generation));

        tracker.MarkDisposed();
        Assert.Equal(LifecycleState.Disposed, tracker.Snapshot.State);
    }


    [Fact]
    public void MobLifecycleLedgerIsIdempotentPerGeneration()
    {
        var ledger = new MobLifecycleLedger();

        ledger.MarkActive(10, 7);
        Assert.False(ledger.IsDead(10, 7));

        ledger.MarkDead(10, 7);
        Assert.True(ledger.IsDead(10, 7));

        // A stale active observation must not resurrect a confirmed death.
        ledger.MarkActive(10, 7);
        Assert.True(ledger.IsDead(10, 7));

        // The same NetId is valid again only in a new level generation.
        Assert.False(ledger.IsDead(11, 7));
    }

    private static RunLaunchDescriptor CreateDescriptor()
    {
        return new RunLaunchDescriptor(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            RunId: 7,
            Sequence: 3,
            ProtocolVersion: BuildInfo.NetworkProtocolVersion,
            RunSeed: 12345,
            LaunchKind: "normal",
            InitialLevelId: "PrisonStart",
            InitialLevelSeed: 42.5,
            Difficulty: 2,
            BossCells: 2,
            BossRush: false,
            DlcFlags: 0,
            SaveSlot: 1,
            BossRushSeed: 0,
            LevelGenSeed: 0,
            BossRushTier: 0,
            Route: string.Empty,
            BossSequence: string.Empty,
            Modifiers: 0,
            TargetArena: "PrisonStart");
    }
}

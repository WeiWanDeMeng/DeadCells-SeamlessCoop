using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(200)]
    [InlineData(240)]
    public void MobPacingRepeatedCullingDoesNotForceEveryFrame(int fps)
    {
        var pacing = new MobSendPacing();
        int wakeCount = 0, fullCount = 0;
        double lastActive = -10;
        // Seven enemies are culled and reawakened on every frame for five
        // seconds. The first wake and the periodic pass can share one snapshot.
        for (int i = 0; i < fps * 5; i++)
        {
            var frame = i * 60d / fps;
            bool active = frame - lastActive >= MobSendPacing.ActiveKeyframeFrames;
            if (active) lastActive = frame;
            for (int id = 35; id <= 41; id++)
            {
                if (pacing.FirstWake(id, frame))
                {
                    wakeCount++;
                    pacing.Sent(id, frame, full: true);
                    fullCount++;
                }
                if (active && pacing.NeedsKeyframe(id, frame, catchUp: false))
                {
                    pacing.Sent(id, frame, full: true);
                    fullCount++;
                }
            }
        }
        Assert.Equal(7, wakeCount);
        Assert.Equal(38 * 7, fullCount);
    }

    [Fact]
    public void MobPacingResetsForReturningEnemiesDisposalAndLevelChange()
    {
        var pacing = new MobSendPacing();
        Assert.True(pacing.FirstWake(4, 20));
        pacing.Sent(4, 20, full: true);
        Assert.False(pacing.FirstWake(4, 20.3));
        Assert.True(pacing.FirstWake(4, 40));
        Assert.True(pacing.FirstWake(4, 0));
        pacing.Remove(4);
        Assert.True(pacing.FirstWake(4, 1));
        Assert.True(pacing.NeedsKeyframe(4, 20, catchUp: false));
        pacing.Sent(4, 21, full: true);
        pacing.Clear();
        Assert.True(pacing.FirstWake(4, 1));
        Assert.True(pacing.NeedsKeyframe(4, 21, catchUp: false));
    }

    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 60)]
    public void MobPacingLimitsMotionAndSpeedChangesButKeepsNewPosesImmediate(bool boss, int expected)
    {
        var pacing = new MobSendPacing();
        var interval = MobSendPacing.ActiveMoveFrames(boss);
        int moves = 0;
        for (int i = 0; i < 240; i++)
        {
            var frame = i / 4d;
            if (!pacing.CanSendMovement(5, frame, interval, "run~0~1", "run~0~1.1")) continue;
            moves++;
            pacing.Sent(5, frame, full: false);
        }
        Assert.Equal(expected, moves);
        Assert.False(pacing.CanSendMovement(5, 59.9, interval, "run~0~1", "run~0~1"));
        Assert.True(pacing.CanSendMovement(5, 59.9, interval, "run~0~1", "jump~0~1"));
        Assert.True(pacing.CanSendMovement(5, 59.9, interval, "run~0~1", "run~1~1"));
        Assert.True(pacing.CanSendMovement(5, 60, interval, "run~0~1", "run~0~1"));
    }

    [Fact]
    public void MobPacingMovementCannotSuppressReliableRepair()
    {
        var pacing = new MobSendPacing();
        pacing.Sent(4, 15, full: true);
        Assert.False(pacing.NeedsKeyframe(4, 15, catchUp: false));
        Assert.False(pacing.NeedsKeyframe(4, 16, catchUp: true));
        Assert.True(pacing.NeedsKeyframe(4, 18, catchUp: false));
        pacing.Sent(4, 23, full: false);
        Assert.True(pacing.NeedsKeyframe(4, 23, catchUp: true));
        Assert.True(pacing.NeedsKeyframe(4, 23, catchUp: false));
    }

    [Fact]
    public void MobPacingNewSpawnRegistryBatchAppendsBetweenFullPasses()
    {
        using var guest = Peer(4);
        const int generation = 299464946;
        var spawn = Enumerable.Range(35, 17)
            .Select(id => new NetNode.MobRegistryEntry(id, generation, "S_Fly|S_Fly", 4999.88, 2040)).ToArray();
        Receive(guest, MobWireCodec.BuildMobRegistryLine(generation, [new(34, generation, "Zombie", 300, 240)]));
        Receive(guest, MobWireCodec.BuildMobRegistryLine(generation, spawn));
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(Enumerable.Range(34, 18), entries.Select(e => e.NetId));
        Assert.All(entries, e => Assert.Equal(generation, e.Generation));
        NetNode.ReleaseConsumedList(entries);
    }
}

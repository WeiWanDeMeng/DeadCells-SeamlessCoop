using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void EnemyWarningStaysSeparateFromReleaseAndDeduplicatesOnlyItsOwnCast()
    {
        using var guest = Peer(2);
        var line = MobWireCodec.BuildMobEventsLine([new(17, 100, 70, -1,
            ["attack|%40warn|0|0|0|52|2|-1|0", "attack|%40oldcc%3Ashoot|0|0|0|0|2|-1|0"], "Archer", 11)]);
        Receive(guest, line);
        Assert.True(guest.TryConsumeMobAttacks(out var cues));
        Assert.Equal(2, cues.Count);
        var warning = cues[0];
        Assert.Equal((EnemyWarning.Cue, 11, 17, 2), (warning.SkillId, warning.Generation, warning.Index, warning.TargetUserId));
        Assert.Equal("@oldcc:shoot", cues[1].SkillId);
        NetNode.ReleaseConsumedList(cues);

        var archer = new EnemyWarning();
        Assert.False(archer.Accept(null));
        Assert.True(archer.Accept(warning.Data));
        Assert.False(archer.Accept(warning.Data));
        Assert.False(archer.Accept(51));
        Assert.True(archer.Accept(53));
        Assert.True(new EnemyWarning().Accept(51));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(-295, 155, true)]
    [InlineData(296, 0, false)]
    [InlineData(0, -156, false)]
    public void EnemyWarningUsesTheLocalCameraInset(int dx, int dy, bool overhead) =>
        Assert.Equal(overhead, EnemyWarning.InView(dx, dy, 640, 360));
}

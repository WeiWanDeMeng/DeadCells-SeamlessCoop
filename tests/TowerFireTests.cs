using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(-30, 1.2)]
    [InlineData(120, 1.2)]
    [InlineData(204, 2.6)]
    [InlineData(288, 4.0)]
    [InlineData(456, 12.4)]
    public void TowerFireKeepsNativeSpeedAndSlowZones(double distance, double expected)
    {
        Assert.Equal(expected, TowerFire.Speed(distance, false), 6);
        Assert.Equal(expected / 2, TowerFire.Speed(distance, true), 6);
    }

    [Fact]
    public void TowerFireUsesLowerPlayerAndStopsBeforeArena()
    {
        Assert.Equal(998.8, TowerFire.Step(1000, 950, 650, false), 6);
        Assert.Equal(996, TowerFire.Step(1000, 712, 650, false), 6);
        Assert.Equal(650, TowerFire.Step(652, 300, 650, false));
        Assert.Equal(640, TowerFire.Step(640, 300, 650, false));
    }

    [Theory]
    [InlineData(1, false, 950, "Combat", true)]
    [InlineData(2, false, 950, "Special", true)]
    [InlineData(0, false, 950, "Combat", false)]
    [InlineData(3, false, 950, "Combat", false)]
    [InlineData(2, true, 950, "Combat", false)]
    [InlineData(1, false, 950, "Boss", false)]
    [InlineData(1, false, 950, null, false)]
    [InlineData(1, false, 1000, "Combat", false)]
    [InlineData(2, false, 1050, "Combat", false)]
    public void TowerFireFollowsSurvivorsOnlyAboveAClearedArena(int chase, bool fighting, int feet,
        string? room, bool expected) =>
        Assert.Equal(expected, TowerFire.LeftArena(chase, fighting, 1000, feet, room));

    [Fact]
    public void TowerFireOnlyAcceptsNewHostSamples()
    {
        using var guest = Peer(3);
        using var host = Peer(1);
        var sample = new TowerFireFrame(917, 55, 1, 977.125, 4.6);
        Receive(guest, sample.Pack(), 2);
        Receive(host, sample.Pack(), 3);
        Assert.Equal(0, host.LatestTowerFire().Sequence);
        Assert.Equal(0, guest.LatestTowerFire().Sequence);
        Receive(guest, sample.Pack());
        Receive(guest, (sample with { Sequence = 54, Y = 1300 }).Pack());
        Assert.Equal(55, guest.LatestTowerFire().Sequence);
        Assert.Equal(977.12, guest.LatestTowerFire().Y, 2);
    }

    [Theory]
    [InlineData("SCFIRE|1|1|1|NaN|1")]
    [InlineData("SCFIRE|1|1|1|123|Infinity")]
    [InlineData("SCFIRE|1|1|4|123|1")]
    [InlineData("SCFIRE|1|1|2|-1|0")]
    [InlineData("SCFIRE|1|0|1|100|0")]
    public void TowerFireRejectsInvalidSamples(string line) => Assert.False(TowerFireFrame.TryParse(line, out _));
}

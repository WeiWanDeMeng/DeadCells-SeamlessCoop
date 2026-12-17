using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class EliteEntranceTests
{
    [Theory]
    [InlineData(13, 37, 1, 12)]
    [InlineData(14, 36, 1, 13)]
    [InlineData(16, 34, 1, 12)]
    public void CastleSealNeedsLocalCrossingFromEitherSide(int left, int right, int top, int bottom)
    {
        var gate = new EliteEntrance(left, right, top, bottom);
        Assert.False(gate.Inside(left - 4, bottom - 1));
        Assert.False(gate.Inside(left + 1.25, bottom - 1));
        Assert.True(gate.Inside(left + 1.5, bottom - 1));
        Assert.True(gate.Inside(right - 0.5, top));
        Assert.False(gate.Inside(right - 0.25, top));
        Assert.False(gate.Inside(right + 4, top));
        Assert.False(gate.Inside(left + 2, top - 1));
        Assert.False(gate.Inside(left + 2, bottom));
        Assert.Equal(left + 1, gate.GuardCell(left - 2));
        Assert.Equal(right - 1, gate.GuardCell(right + 3));
        Assert.Equal(left + 2, gate.GuardCell(left + 2));
    }

    [Theory]
    [InlineData("OssBoss", "", true)]
    [InlineData("CryptBoss", "", true)]
    [InlineData("RoofMiniBoss", "", true)]
    [InlineData("RoofMiniBoss", "elite", true)]
    [InlineData("RoofMiniBoss <=>", "elite", true)]
    [InlineData("RoofMiniBoss <=>", "", true)]
    [InlineData("OssBoss <=>", "", true)]
    [InlineData("CryptBoss <=>", "", true)]
    [InlineData("OssBoss <=>", "secret", false)]
    [InlineData("OtherBoss <=>", "", false)]
    [InlineData("ClockTowerEntrance", "", false)]
    [InlineData("TeleportGateKey", null, false)]
    [InlineData("ALKeyA", null, false)]
    [InlineData("CryptBoss", "CryptKey", false)]
    [InlineData(null, "", false)]
    public void OnlyEliteSealsIgnoreRemoteDoorState(string? template, string? marker, bool local)
        => Assert.Equal(local, EliteEntrance.IsScriptedSeal(template, marker));
}

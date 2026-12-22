using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class EliteEntranceTests
{
    [Theory]
    [InlineData(58, 16, true)]
    [InlineData(84, 26, true)]
    [InlineData(71, 26, true)]
    [InlineData(29, 27, false)]
    [InlineData(57, 26, false)]
    [InlineData(85, 26, false)]
    [InlineData(70, 27, false)]
    [InlineData(70, 15, false)]
    public void CastleGuardUsesItsOriginalSpawnInsideTheEncounter(int x, int y, bool guard)
        => Assert.Equal(guard, EliteEntrance.GuardSpawn(x, y, 58, 16, 27, 11));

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
        Assert.False(gate.OutsideHeight(top));
        Assert.False(gate.OutsideHeight(bottom - 1));
        Assert.True(gate.OutsideHeight(top - 1));
        Assert.True(gate.OutsideHeight(bottom));
    }

    [Theory]
    [InlineData("OssBoss", "", true)]
    [InlineData("CryptBoss", "", true)]
    [InlineData("RoofMiniBoss", "", true)]
    [InlineData("RoofMiniBoss", "elite", true)]
    [InlineData("RoofMiniBoss <=>", "elite", true)]
    [InlineData("RoofMiniBoss <=>", "", true)]
    [InlineData("RoofMiniBoss <=> (LF)", "elite", true)]
    [InlineData("CryptBoss (LF)", "", true)]
    [InlineData("OssBoss <=> (LF)", "", true)]
    [InlineData("CryptBoss <=> (LF)", "CryptKey", false)]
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

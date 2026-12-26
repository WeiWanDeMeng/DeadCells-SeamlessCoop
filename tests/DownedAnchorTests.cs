using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class DownedAnchorTests
{
    private readonly record struct Grid(int Row, double Height = 1, int Blocked = -1) : IMobTerrain
    {
        public int Flags(int x, int y) => x != 10 || y == Blocked ? -1 : y == Row ? 3 : 0;
        public double FloorRatio(int x, int y) => Height;
    }

    [Theory]
    [InlineData(1200, 1)]
    [InlineData(1199.8, 1)]
    [InlineData(1203, 1.125)]
    public void CombatKeepsDeathFeetEvenWithoutAnyHistory(double y, double height)
    {
        var terrain = new Grid(50, height);
        Assert.True(DownedAnchor.TryAtDeath(terrain, 250.5, y, false, false, out var place));
        Assert.Equal(y, place);
        Assert.True(DownedAnchor.TryFloor(terrain, 250.5, y, false, out var foot));
        Assert.Equal(49, foot.Cy);
        Assert.Equal(250.5, foot.X, 6);
    }

    [Fact]
    public void AirborneDeathLandsInTheSameColumnButIsNotSampledAsStableGround()
    {
        var terrain = new Grid(50);
        Assert.False(DownedAnchor.TryFloor(terrain, 253, 1145, false, out _));
        Assert.True(DownedAnchor.TryAtDeath(terrain, 253, 1145, false, false, out var y));
        Assert.Equal(1200, y);
        Assert.False(DownedAnchor.TryAtDeath(new Grid(50, Blocked: 48), 253, 1145, false, false, out _));
        Assert.False(DownedAnchor.TryAtDeath(new Grid(60), 253, 1145, false, false, out _));
    }

    [Fact]
    public void FatalFallUsesCurrentPlatformHeightAndRejectsRemovedOrBlockedGround()
    {
        Assert.True(DownedAnchor.TryFallReturn(new Grid(50, 1.125), 10, 49, out var floor));
        Assert.Equal(252, floor.X);
        Assert.Equal(1203, floor.Y);
        Assert.False(DownedAnchor.TryFallReturn(new Grid(60), 10, 49, out _));
        Assert.False(DownedAnchor.TryFallReturn(new Grid(50, Blocked: 49), 10, 49, out _));
        Assert.False(DownedAnchor.TryFallReturn(new Grid(50), -1, 49, out _));
    }

    [Fact]
    public void LiveRecoveryUsesTheLastPlatformOnlyOnDeepDropsOrPendingFalls()
    {
        var terrain = new Grid(50);
        Assert.False(DownedAnchor.UsePreviousPlatform(terrain, 253, 1145, false, 10, 49, out _));
        Assert.True(DownedAnchor.UsePreviousPlatform(terrain, 253, 1050, false, 10, 49, out var floor));
        Assert.Equal(49, floor.Cy);
        Assert.True(DownedAnchor.UsePreviousPlatform(terrain, 253, 1145, true, 10, 49, out _));
        Assert.False(DownedAnchor.UsePreviousPlatform(terrain, 253, 1050, false, 10, 48, out _));
        Assert.False(DownedAnchor.UsePreviousPlatform(new Grid(50, Blocked: 49), 253, 1050, true, 10, 49, out _));
    }

    [Fact]
    public void LiftRiderIsNotProjectedOntoTheFloorBelowTheDeck()
    {
        Assert.True(DownedAnchor.TryAtDeath(new Grid(50), 247, 1155.8, false, true, out var y));
        Assert.Equal(1155.8, y);
    }

    [Fact]
    public void MissingHistoryOrTerrainDoesNotSendAValidBodyToAnotherPlayer()
    {
        Assert.False(DownedAnchor.NeedsRescueFallback(false, 1822, 1199.8, 100, 70));
        Assert.False(DownedAnchor.NeedsRescueFallback(false, 1822, 1199.8, 0, 0));
        Assert.True(DownedAnchor.NeedsRescueFallback(true, 1822, 1199.8, 100, 70));
        Assert.True(DownedAnchor.NeedsRescueFallback(false, 1822, 1920, 100, 70));
        Assert.True(DownedAnchor.NeedsRescueFallback(false, double.NaN, 1199.8, 100, 70));
    }

    [Fact]
    public void OnlyKnownHazardsAndInvalidLocationsForceRecoveryOnSolidGround()
    {
        Assert.False(DownedAnchor.IsHazard(null));
        Assert.False(DownedAnchor.IsHazard("dc.en.Entity"));
        Assert.False(DownedAnchor.IsHazard("dc.en.bullet.SpikeShot"));
        Assert.True(DownedAnchor.IsHazard("dc.en.trap.Spikes"));
        Assert.False(DownedAnchor.TryAtDeath(new Grid(50), 251, 1200, true, false, out _));
        Assert.False(DownedAnchor.TryAtDeath(new Grid(50), double.NaN, 1200, false, false, out _));
    }
}

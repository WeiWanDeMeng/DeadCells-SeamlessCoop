using SeamlessCoop.Interaction;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class GardenElevatorTests
{
    // The repair switch in PGTowerButton is 38 tiles below its new limit.
    private static readonly InterElevatorEvent Repair = new(1, 52, "PurpleGarden", 0, 17, 22, 103, 187, 141);

    [Fact]
    public void RepairCallUsesTheLinkedSwitchAndItsOwnUpperMarker()
    {
        int limit = InterElevatorEvent.GardenLimit(141, 103, 1);
        Assert.Equal(103, limit);
        Assert.Equal(141, InterElevatorEvent.GardenLimit(141, 137, 5));
        Assert.True(InterElevatorEvent.TryRead(Repair.Payload(), 6, out var call));
        Assert.Equal(6, call.UserId);
        Assert.True(call.MatchesGarden(17, 22, 156, 187, true, limit == call.Top));
        Assert.False(call.MatchesGarden(17, 22, 156, 187, false, true));
        Assert.False(call.MatchesGarden(17, 22, 156, 187, true, false));
        Assert.False(call.Matches(17, 22, 156, 187));
    }

    [Fact]
    public void HostCanConfirmAnExpandedTrackAfterSkippingTheIntermediateStop()
    {
        var upper = Repair with { Destination = Repair.Top };
        Assert.True(upper.MatchesGarden(17, 22, 156, 187, false, true));
        Assert.True(upper.MatchesGarden(17, 22, 103, 187, false, false));
        Assert.True((Repair with { Destination = Repair.Bottom }).MatchesGarden(17, 22, 156, 187, false, true));
        Assert.False((upper with { Destination = 129 }).MatchesGarden(17, 22, 156, 187, false, true));
        Assert.False((upper with { Top = 99 }).MatchesGarden(17, 22, 156, 187, false, false));
        Assert.False(upper.MatchesGarden(18, 23, 156, 187, false, true));
        Assert.False(upper.MatchesGarden(17, 22, 156, 188, false, true));
        Assert.False((upper with { LevelId = "Bank" }).MatchesGarden(17, 22, 156, 187, false, true));
    }

    [Theory]
    [InlineData(103, 103, 187)]
    [InlineData(187, 187, 103)]
    [InlineData(141, 141, 103)]
    [InlineData(140, 103, 187)]
    [InlineData(140, 187, 103)]
    public void CabinUsesTheCurrentTargetBetweenStops(int row, int target, int expected) =>
        Assert.Equal(expected, InterElevatorEvent.GardenCabinTarget(row, target, 103, 187));
}

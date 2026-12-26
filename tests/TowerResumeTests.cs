using System.Text.Json;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class TowerResumeTests
{
    private static TowerCheckpoint Arena() => new(4, 6972, 0, true, true, true, false, false, true,
        6840, -1, -1, 3120, 6840,
        new(2, true, false, true, false, false, true, false, true, 0, 135, 284, 130, 279),
        new(0, true, false, false, true, false, true, false, false, 5991919, 111, 279, 130, 279),
        null, [new(113, 279, true)]);

    [Theory]
    [InlineData(0, 14592, false, true)]
    [InlineData(2, 11448, false, true)]
    [InlineData(3, 11448, false, true)]
    [InlineData(4, 6840, true, false)]
    [InlineData(4, 6840, false, true)]
    [InlineData(4, 7056, true, true)]
    public void OnlyRelocateLostOrBurningClimbers(int previous, int y, bool inRoom, bool move)
    {
        Assert.Equal(move, Arena().UnsafeFloor(previous, y, inRoom));
    }

    [Fact]
    public void MissingAShortIntroductionDoesNotTeleportAClimber()
    {
        var chase = Arena() with { Stage = 5, Flail = null, Open = true, Y = 6327 };
        Assert.False(chase.UnsafeFloor(4, 6170, false));
        Assert.True(chase.UnsafeFloor(4, 6840, false));
    }

    [Fact]
    public void AClosedUnlockedDoorDoesNotBecomeAnOpenPassage()
    {
        var before = Arena() with { Doors = [new(100, 69, false) { Closed = true }, new(129, 69, false)] };
        var after = JsonSerializer.Deserialize<TowerCheckpoint>(JsonSerializer.Serialize(before))!;
        Assert.True(after.Doors[0].Closed);
        Assert.False(after.Doors[0].Locked);
        Assert.False(after.Doors[1].Closed);
    }

    [Fact]
    public void AClimberAtTheFireEdgeCannotBeASafeReturnPoint()
    {
        var chase = Arena() with { Stage = 5, Y = 4993, Flail = null, Bow = null };
        Assert.True(chase.InFlames(4992));
        Assert.False(chase.InFlames(4176));
        Assert.False((chase with { Started = false }).InFlames(4992));
        Assert.False(chase.UnsafeFloor(5, 4176, false));
    }

    [Fact]
    public void OnlyTheHostCanSupplyTheTowerAndOnlyForTheMatchingLevel()
    {
        var stamp = new RunStamp(Guid.NewGuid(), 12, 2, 1024);
        var go = new ResumeNotice(ResumeOp.Go, stamp, Guid.NewGuid()) { Tower = Arena(), Level = "Lighthouse" };
        var read = JsonSerializer.Deserialize<ResumeNotice>(JsonSerializer.Serialize(go))!;
        Assert.True(read.Allowed(false));
        Assert.Equal(5991919, read.Tower!.Bow!.Down);
        Assert.True(read.Tower.Doors.Single().Locked);
        Assert.True((read with { Kind = ResumeOp.CatchUp }).Allowed(false));
        Assert.False((read with { Kind = ResumeOp.Loaded }).Allowed(true));
        Assert.False((read with { Level = "T_Queen" }).Allowed(false));
        Assert.False((read with { Tower = Arena() with { Stage = 7 } }).Allowed(false));
        Assert.False((read with { Tower = Arena() with { Y = double.NaN } }).Allowed(false));
    }
}

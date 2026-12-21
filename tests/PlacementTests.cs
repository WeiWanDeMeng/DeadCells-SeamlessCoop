using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class PlacementTests
{
    private readonly record struct Grid(int Row, int Last = 500, int Wall = -1, double Height = 1) : IMobTerrain
    {
        public int Flags(int x, int y) => (y == Row && x <= Last) || x == Wall ? 3 : 0;
        public double FloorRatio(int x, int y) => Height;
    }

    [Fact]
    public void ExactFloorBelongsToTheOpenCellAbove()
    {
        var position = MobFoot.FromPixels(2997.6, 1200);
        Assert.Equal(49, position.Cy);
        Assert.Equal(1, position.Yr);
        Assert.Equal(1200, position.Y);
    }

    [Theory]
    [InlineData(1272.0, 52, 1.0)]
    [InlineData(1271.8, 52, 0.99166666667)]
    [InlineData(1272.2, 53, 0.00833333333)]
    public void RemoteFootOnlyReportsGroundAtTheExactTileEdge(double y, int cy, double yr)
    {
        var feet = MobFoot.FromPixels(1236, y);
        Assert.Equal(cy, feet.Cy);
        Assert.Equal(yr, feet.Yr, 8);
        Assert.Equal(y, feet.Y, 8);
    }

    [Theory]
    [InlineData(3877.3, 1392.0, 161, 57)]
    [InlineData(3777.1, 1264.8, 157, 52)]
    public void DownedAnchorPreservesFootPosition(double x, double y, int column, int row)
    {
        var feet = MobFoot.FromPixels(x, y);
        Assert.Equal(column, feet.Cx);
        Assert.Equal(row, feet.Cy);
        Assert.Equal(x, feet.X, 6);
        Assert.Equal(y, feet.Y, 6);
        Assert.InRange(feet.Yr, double.Epsilon, 1);
    }

    [Fact]
    public void FugitiveWindupUsesTheConfirmedPlatformWithoutSearchingBelowAnAirborneCue()
    {
        var platform = new Grid(102);
        var cue = MobFoot.FromPixels(354.5 * 24, 102 * 24);
        Assert.True(MobPlacement.Resting(platform, cue, out var feet));
        Assert.Equal(new MobFoot(354, 101, .5, 1), feet);
        Assert.False(MobPlacement.Resting(platform, cue with { Yr = .95 }, out _));
        Assert.False(MobPlacement.Resting(new Grid(103), cue, out _));
        Assert.False(MobPlacement.Resting(new Grid(102, Last: 353), cue, out _));
    }

    [Fact]
    public void RecoversFromMeasuredFallThroughWithoutAFrameOfHover()
    {
        Assert.True(MobPlacement.TryResolve(new Grid(50), 2885.1, 1262.4, 2854.8, 1200, 0,
            2885.1, 1249.92, false, out var pos, out var landed));
        Assert.True(landed);
        Assert.Equal(2854.8, pos.X, 4);
        Assert.Equal(1200, pos.Y);
        Assert.Equal(49, pos.Cy);
    }

    [Fact]
    public void PredictionCannotWalkPastLedgeOrThroughWall()
    {
        foreach (var map in new[] { new Grid(50, 10), new Grid(50, Wall: 11) })
        {
            Assert.True(MobPlacement.TryResolve(map, 260, 1200, 263, 1200, 0, 267, 1200, false,
                out var pos, out var landed));
            Assert.True(landed);
            Assert.Equal(10, pos.Cx);
            Assert.Equal(263, pos.X, 5);
        }
    }

    [Fact]
    public void KeepsActualHeightOfOffsetFloor()
    {
        Assert.True(MobPlacement.TryResolve(new Grid(50, Height: 1.125),
            280, 1200, 278, 1203, 0, 279, 1201, false, out var pos, out var landed));
        Assert.True(landed);
        Assert.Equal(49, pos.Cy);
        Assert.Equal(1.125, pos.Yr);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.32)]
    [InlineData(0.45)]
    public void MidairMotionIsNotProjectedOntoFloor(double velocity)
    {
        Assert.True(MobPlacement.TryResolve(new Grid(50), 231, 1152, 233, 1145, velocity, 232, 1149,
            false, out var pos, out var landed));
        Assert.False(landed);
        Assert.Equal(1149, pos.Y, 4);
    }

    [Fact]
    public void TeleportReplacesBothCoordinatesAtOnce()
    {
        Assert.True(MobPlacement.TryResolve(new Grid(50, Wall: 10), 120, 980, 380, 1200, 0,
            245, 1145, true, out var pos, out var landed));
        Assert.True(landed);
        Assert.Equal(380, pos.X, 4);
        Assert.Equal(1200, pos.Y);
    }

    [Theory]
    [InlineData(-72)]
    [InlineData(-24)]
    [InlineData(48)]
    [InlineData(96)]
    public void ActiveEnemyClosesAMissedMoveInBoundedSteps(double offset)
    {
        const double goal = 260;
        double x = goal + offset;
        for (int i = 0; i < 14; i++)
        {
            var requested = x + Math.Clamp((goal - x) * .35, -2.25, 2.25);
            Assert.True(MobPlacement.TryResolve(new Grid(50), x, 1200, goal, 1200, 0,
                requested, 1200, false, out var step, out var landed, followMotion: true));
            Assert.True(landed);
            Assert.Equal(1200, step.Y);
            Assert.InRange(Math.Abs(step.X - x), 0, 16.00001);
            Assert.True(Math.Abs(step.X - goal) < Math.Abs(x - goal));
            x = step.X;
        }
        Assert.InRange(Math.Abs(x - goal), 0, 1);
    }

    [Fact]
    public void LeapWithMissingSamplesDoesNotSkipStraightToTheVictim()
    {
        Assert.True(MobPlacement.TryResolve(new Grid(50), 180, 1140, 243, 1170, .45,
            183, 1146, false, out var step, out var landed, followMotion: true));
        Assert.False(landed);
        Assert.InRange(step.X, 181, 196.00001);
        Assert.InRange(step.Y, 1141, 1156.00001);
    }

    [Theory]
    [InlineData(true, -1)]
    [InlineData(false, 10)]
    public void ActiveEnemyUsesTheWholeLandingForBlinkOrWall(bool blink, int wall)
    {
        Assert.True(MobPlacement.TryResolve(new Grid(50, Wall: wall), 220, 1200, 280, 1200, 0,
            225, 1200, blink, out var step, out var landed, followMotion: true));
        Assert.True(landed);
        Assert.Equal(280, step.X, 4);
        Assert.Equal(1200, step.Y);
    }

    [Theory]
    [InlineData(96, 8, .5, 0, true)]
    [InlineData(-96, 8, 0, -.5, true)]
    [InlineData(96, 2, .5, .5, false)]
    [InlineData(96, 8, -.5, 0, false)]
    [InlineData(96, 8, 0, 0, false)]
    [InlineData(96, 90, .5, .5, false)]
    [InlineData(240, 10, 1, 1, false)]
    public void OnlyRecentTravelInTheSameDirectionCanExplainADash(
        double dx, double elapsed, double before, double after, bool matches) =>
        Assert.Equal(matches, MobPlacement.MatchesTravel(dx, elapsed, before, after));

    [Fact]
    public void JournalAloneStillAllowsCopyButAnExplicitDeletionDoesNot()
    {
        var dir = Directory.CreateTempSubdirectory("CoopImport-");
        var file = Path.Combine(dir.FullName, "user_0.dat");
        var journal = Path.ChangeExtension(file, ".progress");
        try
        {
            SlotJournal.Save(journal, new Unlocks { ["n:Knight"] = 4 });
            SlotJournal.Save(journal, new Unlocks { ["n:Knight"] = 4, ["s:DLCPUnlockCineDone"] = 1 });
            Assert.True(LocalSlots.CanImport(file, "user_0.dat"));
            File.WriteAllBytes(file, [1]);
            Assert.False(LocalSlots.CanImport(file, "user_0.dat"));
            File.Delete(file);
            File.WriteAllBytes(file + ".empty", []);
            Assert.False(LocalSlots.CanImport(file, "user_0.dat"));
            Assert.Equal(4, SlotJournal.Load(journal)["n:Knight"]);
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".empty");
            SlotJournal.Clear(journal);
            dir.Delete();
        }
    }
}

using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class SpireKeyTests
{
    [Theory]
    [InlineData(0, true, false)]
    [InlineData(4, true, false)]
    [InlineData(5, true, true)]
    [InlineData(5, false, false)]
    [InlineData(6, false, true)]
    [InlineData(100, true, true)]
    public void SpireKeyAccessCountsANewRunOnce(int runs, bool starting, bool eligible)
    {
        var gates = SpireKeys.EntryGate(runs, starting);
        var other = WorldGate.GardenBridge | WorldGate.Cavern;
        var access = new WorldAccess(Guid.NewGuid(), 1, 0, gates | other, "");
        Assert.True(WorldAccess.TryParse(access.Pack(), out var decoded));
        Assert.Equal(eligible, decoded.Allows(WorldGate.SpireKeys));
        Assert.Equal(other, decoded.BorrowedGates(WorldGate.SpireKeys));
        Assert.Null(Unlocks.Parse(access.Pack(), localFile: true));
    }

    [Fact]
    public void SpireKeyEligibilityKeepsTheGuestsActualRunsPrivateAcrossSessions()
    {
        var current = new Unlocks { ["w:runs"] = 5 };
        var book = new ProgressBook(new(), current);
        book.Observe(current, true);
        Assert.True(book.Dirty);
        Assert.Empty(book.Outgoing);
        Assert.Null(Unlocks.Parse(book.Saved.Pack()));
        var journal = Unlocks.Parse(book.Saved.Pack(), localFile: true)!;
        Assert.Equal(5, journal["w:runs"]);
        var next = new Unlocks { ["w:runs"] = 6 };
        var resumed = new ProgressBook(journal, next);
        resumed.Observe(next, true);
        resumed.Observe(current, true);
        Assert.Equal(6, journal["w:runs"]);
        Assert.Empty(resumed.Outgoing);
        Assert.Equal(0, resumed.Apply(new() { ["w:runs"] = 20 }, (_, _) => throw new InvalidOperationException()));
        Assert.Null(Unlocks.Parse("w:runs=2147483647", localFile: true));
    }
}

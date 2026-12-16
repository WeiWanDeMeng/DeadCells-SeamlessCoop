using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class CliffPassageTests
{
    private const string Story = "s:cliffUnlocked";
    private const string Visit = "v:cliff";

    [Fact]
    public void AnExistingUnlockIsPersonalAndTheHostCanOfferAccess()
    {
        var prior = new Unlocks { [Story] = 1 };
        var book = new ProgressBook(new(), prior);
        book.Observe(prior, true);
        Assert.Empty(book.Outgoing);
        Assert.Equal(WorldGate.Cliff, WorldAccess.FromStory(prior));
        Assert.Equal(WorldGate.None, WorldAccess.FromStory(new() { [Visit] = 1 }));
        Assert.NotNull(Unlocks.Parse(prior.Pack(), localFile: true));
        Assert.Null(Unlocks.Parse(prior.Pack()));
    }

    [Fact]
    public void OnlyTheSolverKeepsTheStoryAndAnotherVisitorMaySolveLater()
    {
        var solver = new ProgressBook(new(), new());
        solver.Observe(new() { [Story] = 1 }, true);
        Assert.Equal(1, solver.Saved[Story]);
        Assert.Equal(Visit + "=1", solver.Outgoing.Pack());

        var run = new RunKey(Guid.NewGuid(), 8, 13579, 1);
        var delta = Assert.IsType<Unlocks>(run.Decode(run.Encode(solver.Outgoing)));
        var visitor = new ProgressBook(new(), new());
        var native = new Unlocks();
        Assert.Equal(0, visitor.Apply(delta, native.Raise));
        Assert.True(visitor.HasCliffPass);
        Assert.Empty(native);
        Assert.Empty(visitor.Saved);
        Assert.Empty(visitor.Outgoing);
        Assert.False(visitor.Dirty);
        visitor.Observe(new() { [Story] = 1 }, true);
        Assert.Equal(1, visitor.Saved[Story]);
        Assert.DoesNotContain(Visit, visitor.Saved.Keys);
        Assert.Equal(Visit + "=1", visitor.Outgoing.Pack());
    }

    [Fact]
    public void AVisitCannotBeRestoredOrReplayedOnTheNextAttempt()
    {
        var run = new RunKey(Guid.NewGuid(), 3, 715);
        var pass = new Unlocks { [Visit] = 1 };
        Assert.Null(Unlocks.Parse(pass.Pack(), localFile: true));
        Assert.Null(Unlocks.Parse(Visit + "=2"));
        Assert.Null((run with { Attempt = 1 }).Decode(run.Encode(pass)));
        var journal = new Unlocks();
        var current = new ProgressBook(journal, new());
        current.Apply(pass, (_, _) => throw new InvalidOperationException());
        Assert.True(current.HasCliffPass);
        Assert.False(new ProgressBook(journal, new()).HasCliffPass);
    }

    [Fact]
    public void AVisitDoesNotBlockUnrelatedStoryOrOverwritePersonalProgress()
    {
        var book = new ProgressBook(new(), new());
        var native = new Unlocks();
        var incoming = new Unlocks { [Visit] = 1, [Story] = 1, ["s:sawForge"] = 1 };
        Assert.Equal(1, book.Apply(incoming, native.Raise));
        Assert.Equal(0, book.Apply(incoming, native.Raise));
        Assert.Equal("s:sawForge=1", book.Saved.Pack());
        Assert.Equal(book.Saved.Pack(), native.Pack());
        Assert.True(book.HasCliffPass);
    }
}

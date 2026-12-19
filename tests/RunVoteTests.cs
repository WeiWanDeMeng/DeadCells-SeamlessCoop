using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class RunVoteTests
{
    [Fact]
    public void ConfirmingAnOutletNeitherSkipsTheFilmNorConfirmsAnotherOutlet()
    {
        var codes = new HashSet<int> { RunVotes.Restart, RunVotes.Finished, RunVotes.DefeatStart, RunVotes.DefeatDone };
        for (int film = RunVotes.Movie; film <= RunVotes.Exit; ++film)
        {
            Assert.True(codes.Add(film));
            Assert.True(codes.Add(film + RunVotes.Last));
        }
        foreach (int outlet in new[] { RunVotes.Sewer, RunVotes.Pipe })
        {
            Assert.True(codes.Add(outlet));
            Assert.True(RunVotes.Valid(outlet));
            Assert.InRange(outlet, RunVotes.Exit + 1, RunVotes.LastBallot);
            var ballot = new RunBallot();
            Assert.True(ballot.Apply(2, 7));
            Assert.False(ballot.Apply(2, 7));
            Assert.True(ballot.Apply(1, 7));
            Assert.False(ballot.Passed);
            Assert.True(ballot.Apply(3, 7));
            Assert.True(ballot.Passed);
        }
    }

    [Fact]
    public void DuplicatesAndAbsentSeatsCannotFillTheSixthSeat()
    {
        var ballot = new RunBallot();
        for (int id = 6; id > 1; --id)
        {
            Assert.True(ballot.Apply(id, 63));
            Assert.False(ballot.Apply(id, 63));
            Assert.False(ballot.Passed);
        }
        Assert.False(ballot.Apply(7, 63));
        Assert.True(ballot.Apply(1, 63));
        Assert.True(ballot.Passed);
        Assert.False(ballot.Apply(1, 63));
    }

    [Fact]
    public void DefeatSignalsDoNotOverlapSkipsAndWaitForEveryConnectedSeat()
    {
        Assert.True(RunVotes.DefeatStart > 2 * RunVotes.Last);
        Assert.True(RunVotes.Valid(RunVotes.DefeatStart));
        Assert.True(RunVotes.Valid(RunVotes.DefeatDone));
        Assert.False(RunVotes.Valid(RunVotes.DefeatDone + 1));

        var completed = new RunBallot();
        const int all = 0b111111;
        foreach (int id in new[] { 2, 2, 6, 4, 1, 3, 1 })
        {
            completed.Apply(id, all);
            Assert.False(completed.Passed);
        }
        Assert.True(completed.Apply(1, all & ~(1 << 4)));
        Assert.True(completed.Passed);
    }

    [Fact]
    public void ALeavingSeatLosesItsVote()
    {
        var b = new RunBallot();
        b.Apply(2, 7);
        b.Apply(1, 7);
        b.Apply(0, 5);
        Assert.Equal(1, b.Votes);
        b.Apply(3, 7);
        Assert.False(b.Passed);
        b.Apply(0, 5);
        Assert.True(b.Passed);
        Assert.False(RunVotes.ValidState(2, 1));
        Assert.False(RunVotes.ValidState(0, 0));
        Assert.False(RunVotes.ValidState(0, 127));
    }

    [Fact]
    public void MixedCollectorEndingsOnlyCountSettledPlayersForMovieVotes()
    {
        // Seat 2 went straight to credits. Seats 1 and 3 have a throne epilogue.
        var epilogue = new RunBallot();
        Assert.True(epilogue.Apply(1, 7, RunVotes.CompletedViewers(RunVotes.Epilogue, 2)));
        Assert.Equal(3, epilogue.Votes);
        Assert.False(epilogue.Passed);
        Assert.True(epilogue.Apply(3, 7, RunVotes.CompletedViewers(RunVotes.Epilogue, 2)));
        Assert.True(epilogue.Passed);
        // The same rule must work if a skip was requested before settlement.
        var pending = new RunBallot();
        Assert.True(pending.Apply(2, 7));
        Assert.True(pending.Apply(0, 7, RunVotes.CompletedViewers(RunVotes.Credits, 5)));
        Assert.True(pending.Passed);
        foreach (int kind in new[] { RunVotes.Restart, RunVotes.Finished, RunVotes.Sewer, RunVotes.Pipe })
            Assert.Equal(0, RunVotes.CompletedViewers(kind, 7));
    }

    [Fact]
    public void CollectorCostumesAndHeadsStayOnTheWinningProfile()
    {
        var winner = new ProgressBook(new(), new());
        var ordinary = new ProgressBook(new(), new());
        winner.Observe(new() { ["i:KingDefault"] = 2, ["i:KingWhite"] = 2,
            ["i:GlitchyHead"] = 2, ["s:collectorKilled"] = 1, ["w:clears"] = 1 }, true);
        Assert.Equal("s:collectorKilled=1", winner.Outgoing.Pack());
        ordinary.Apply(winner.Outgoing, (_, _) => true);
        Assert.Equal("s:collectorKilled=1", ordinary.Saved.Pack());
        Assert.Null(Unlocks.Parse("i:KingDefault=2"));
        Assert.Null(Unlocks.Parse("i:KingWhite=2"));
        Assert.Equal(2, winner.Saved["i:KingDefault"]);
        Assert.Equal(2, winner.Saved["i:KingWhite"]);
    }

    [Fact]
    public void CostumeDialoguesStayLocalAcrossSavesWithoutHidingSharedStory()
    {
        var personal = ProgressRules.Story.Where(id => id.StartsWith("queenMet") ||
            id.StartsWith("hasSeenDooku")).Select(id => "s:" + id).ToArray();
        Assert.Equal(13, personal.Length);
        var book = new ProgressBook(new(), new());
        var current = new Unlocks { ["s:killedDookuBeast"] = 1 };
        foreach (var id in personal) current[id] = 1;
        book.Observe(current, true);
        Assert.Equal("s:killedDookuBeast=1", book.Outgoing.Pack());
        var saved = Assert.IsType<Unlocks>(Unlocks.Parse(book.Saved.Pack(), localFile: true));
        var other = new ProgressBook(new(), new());
        foreach (var id in personal)
        {
            Assert.Equal(1, saved[id]);
            Assert.Null(Unlocks.Parse(id + "=1"));
        }
        Assert.Equal(1, other.Apply(current, (_, _) => true));
        Assert.Equal("s:killedDookuBeast=1", other.Saved.Pack());
    }

    [Fact]
    public void LocalCreditsAreCountedOnceAndNeverAdvertised()
    {
        var book = new ProgressBook(new(), new() { ["w:clears"] = 3 });
        for (int i = 0; i < 3; i++)
            book.Observe(new() { ["w:clears"] = 4, ["s:kingKilled"] = 1 }, true);
        Assert.Equal(4, book.Saved["w:clears"]);
        Assert.Equal("s:kingKilled=1", book.Outgoing.Pack());
        Assert.Null(Unlocks.Parse("f:win=1"));
        Assert.Null(Unlocks.Parse("w:clears=4"));
        Assert.Equal(4, Unlocks.Parse("w:clears=4", localFile: true)!["w:clears"]);
    }

    [Fact]
    public void StreakResetsWithoutChangingTheLifetimeCountOrAnyoneElsesSave()
    {
        var book = new ProgressBook(new(), new() { ["w:streak"] = 2 });
        book.Observe(new() { ["w:streak"] = 3, ["w:clears"] = 7 }, true);
        book.Observe(new() { ["w:streak"] = 1, ["w:clears"] = 7 }, true);
        Assert.Equal(1, book.Saved["w:streak"]);
        Assert.Equal(7, book.Saved["w:clears"]);
        Assert.Empty(book.Outgoing);
        Assert.Null(Unlocks.Parse("w:streak=100"));
    }

    [Fact]
    public void WorldBranchMessagesStaySeparateFromPersonalUnlocks()
    {
        var view = new WorldAccess(Guid.NewGuid(), 6, 2, WorldGate.All, "HomKey", StoryView.All);
        Assert.True(WorldAccess.TryParse(view.Pack(), out var copy));
        Assert.Equal(view, copy);
        Assert.False(WorldAccess.TryParse((view with { Story = StoryView.All + 1 }).Pack(), out _));
        Assert.Null(Unlocks.Parse(view.Pack(), localFile: true));
        Assert.Null(Unlocks.Parse(view.Pack()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500000)]
    [InlineData(999999)]
    public void NewSeedExcludesTheCurrentWorld(int seed)
    {
        for (int i = 0; i < 500; i++)
        {
            int next = LobbySession.NextWorldSeed(seed);
            Assert.NotEqual(seed, next);
            Assert.InRange(next, 1, 999999);
        }
    }
}

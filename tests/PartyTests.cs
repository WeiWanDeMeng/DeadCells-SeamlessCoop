using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class PartyTests
{
    [Fact]
    public void EachPlayerSeesTheOtherFiveInIndependentSlots()
    {
        Assert.Equal(6, CoopParty.Capacity);
        Assert.Equal(6, Enumerable.Range(1, 6).Select(CoopParty.Color).Distinct().Count());
        foreach (int local in Enumerable.Range(1, 6))
        {
            var slots = new List<int>();
            for (int remote = 0; remote <= 7; remote++)
            {
                bool mapped = CoopParty.TryGetRemoteSlot(local, remote, out int slot);
                Assert.Equal(remote is >= 1 and <= 6 && remote != local, mapped);
                if (mapped) slots.Add(slot);
                else Assert.Equal(-1, slot);
            }
            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, slots);
        }
        Assert.False(CoopParty.TryGetRemoteSlot(0, 1, out _));
        Assert.False(CoopParty.TryGetRemoteSlot(7, 2, out _));
    }

    [Theory]
    [InlineData(0, 1, 1, false)]
    [InlineData(1, 2, 2, true)]
    [InlineData(2, 3, 3, true)]
    [InlineData(3, 4, 4, true)]
    [InlineData(3, 4, 3, false)]
    [InlineData(3, 3, 3, false)]
    [InlineData(4, 5, 5, true)]
    [InlineData(5, 6, 6, true)]
    [InlineData(5, 6, 5, false)]
    [InlineData(5, 5, 5, false)]
    [InlineData(6, 7, 7, false)]
    public void StartRequiresEveryonePresentAndReady(int guests, int shown, int ready, bool allowed)
    {
        Assert.Equal(allowed, CoopParty.CanStart(guests, shown, ready));
    }

    [Fact]
    public void EachSourceContributesItsLatestChangesInTheSameFrame()
    {
        var run = new RunKey(Guid.NewGuid(), 10, 472032);
        var inbox = new ProgressInbox();
        inbox.Store(2, run.Encode(new Unlocks { ["i:Bow"] = 1 }));
        inbox.Store(3, run.Encode(new Unlocks { ["i:Bow"] = 1, ["s:sawForge"] = 1 }));
        inbox.Store(2, run.Encode(new Unlocks { ["i:Bow"] = 1, ["s:mariaFree"] = 1 }));
        inbox.Store(4, run.Encode(new Unlocks { ["n:Collector"] = 4 }));
        inbox.Store(5, run.Encode(new Unlocks { ["s:queenMetKing"] = 1 }));
        inbox.Store(6, run.Encode(new Unlocks { [CliffPassage.VisitKey] = 1 }));
        var changes = Assert.IsType<Unlocks>(inbox.Take(run));
        Assert.Equal(6, changes.Count);
        Assert.Equal(1, changes["s:queenMetKing"]);
        Assert.Equal(1, changes[CliffPassage.VisitKey]);
        Assert.Equal(1, changes["i:Bow"]);
        Assert.Equal(1, changes["s:mariaFree"]);
        Assert.Equal(1, changes["s:sawForge"]);
        Assert.Equal(4, changes["n:Collector"]);
        Assert.Null(inbox.Take(run));
    }

    [Fact]
    public void StaleOrInvalidProgressCannotMaskAnotherPlayer()
    {
        var run = new RunKey(Guid.NewGuid(), 2, 1);
        var inbox = new ProgressInbox();
        var wire = run.Encode(new Unlocks { ["f:met"] = 1 });
        Assert.False(inbox.Store(7, wire));
        Assert.False(inbox.Store(0, wire));
        Assert.False(inbox.Store(2, new string('x', 196681)));
        inbox.Store(1, wire);
        inbox.Store(3, (run with { Run = 1 }).Encode(new Unlocks { ["f:left"] = 1 }));
        inbox.Store(4, "bad");
        var result = Assert.IsType<Unlocks>(inbox.Take(run));
        Assert.Equal("f:met", Assert.Single(result).Key);
    }
}

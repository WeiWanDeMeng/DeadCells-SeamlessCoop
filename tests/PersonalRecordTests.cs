using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class PersonalRecordTests
{
    [Fact]
    public void AcceptedCellsSurviveLeavingBeforeTheNextScanAndChangingRoles()
    {
        var start = new Unlocks { ["w:forge.1"] = 500, ["w:forge.2"] = 681 };
        var guest = new ProgressBook(new(), start);
        guest.Observe(start, true);
        guest.Remember("w:forge.2", 692);
        Assert.True(guest.Dirty);
        Assert.Empty(guest.Outgoing);
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "user_0.progress");
        try
        {
            SlotJournal.Save(path, guest.Saved);
            var next = new ProgressBook(SlotJournal.Load(path), new());
            next.Observe(start, true);
            Assert.Equal(500, next.Saved["w:forge.1"]);
            Assert.Equal(692, next.Saved["w:forge.2"]);
            Assert.Empty(next.Outgoing);
            Assert.Empty(SlotJournal.Load(Path.Combine(root.FullName, "user_1.progress")));
        }
        finally
        {
            SlotJournal.Clear(path);
            root.Delete();
        }
    }

    [Theory]
    [InlineData(0, 56, 500, 56)]
    [InlineData(56, 63, 500, 63)]
    [InlineData(692, 681, 3000, 692)]
    [InlineData(3270, 3270, 10000, 3270)]
    [InlineData(0, 9999, 500, 500)]
    public void RestoreUsesTheAbsoluteTotalAndFullCost(int current, int saved, int cost, int expected)
    {
        Assert.Equal(expected, PersonalKeys.RestoreForge(current, saved, cost));
        Assert.Equal(expected, PersonalKeys.RestoreForge(expected, saved, cost));
    }

    [Fact]
    public void PendingRewardCanClearBeforeTheFirstSampleWithoutReappearingOrReachingAPeer()
    {
        const string pending = "w:pending.richterCastleTpSword";
        var saved = new Unlocks { [pending] = 1 };
        var current = new Unlocks { [pending] = 2, ["i:TPSword"] = 1, ["w:event.BankAtmFirstTimeInteract"] = 1 };
        var guest = new ProgressBook(saved, current);
        guest.Observe(current, true);
        Assert.True(guest.Dirty);
        Assert.Equal(2, saved[pending]);
        Assert.Equal(1, saved["i:TPSword"]);
        Assert.Equal(1, saved["w:event.BankAtmFirstTimeInteract"]);
        Assert.Empty(guest.Outgoing);
        Assert.Null(Unlocks.Parse(saved.Pack()));
        guest.MarkWritten();
        guest.Observe(current, true);
        Assert.False(guest.Dirty);
    }

    [Fact]
    public void PersonalTotalsAndVisitsAreNeverAcceptedFromTheRoom()
    {
        var book = new ProgressBook(new(), new());
        foreach (var k in new[] { "w:forge.1", "w:forge.2", "w:forge.3", "w:stat.cellsSpent",
                     "w:level.Bank", "w:path.Bank>T_Bank", "w:kill.Zombie", "w:slain.Zombie",
                     "w:elite.Zombie", "w:lore.Shrine", "w:tutorial.roll", "w:rush.top.2", "w:rush.mode.1" })
        {
            book.Remember(k, 1);
            Assert.Equal(1, book.Saved[k]);
            Assert.Null(Unlocks.Parse(k + "=1"));
        }
        Assert.NotNull(Unlocks.Parse(book.Saved.Pack(), localFile: true));
        var other = new ProgressBook(new(), new());
        Assert.Equal(0, other.Apply(book.Saved, (_, _) => throw new InvalidOperationException()));
        Assert.Empty(other.Saved);
        Assert.Empty(book.Outgoing);
    }

    [Theory]
    [InlineData("w:forge.0=50")]
    [InlineData("w:forge.4=50")]
    [InlineData("w:forge.1=0")]
    [InlineData("w:forge.1=66000")]
    [InlineData("w:rush.mode.-1=1")]
    [InlineData("w:path.X>=1")]
    [InlineData("w:path.A>B>C=1")]
    [InlineData("w:stat.dailyRunWon=1")]
    [InlineData("w:lore.X=2")]
    public void BrokenRecordsAreRejected(string wire) => Assert.Null(Unlocks.Parse(wire, localFile: true));
}

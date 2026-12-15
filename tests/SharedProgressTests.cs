using System.Text;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class SharedProgressTests
{
    [Fact]
    public void MergeOnlyNewMilestonesAndDoNotEcho()
    {
        var key = new RunKey(Guid.NewGuid(), 2, 789);
        var host = new ProgressBook(new(), new() { ["i:FireBrands"] = 1, ["p:LadderKey"] = 1 });
        var guest = new ProgressBook(new(), new() { ["s:sawForge"] = 1 });
        var loan = new WorldAccess(key.Session, key.Run, key.Attempt, WorldGate.None, "LadderKey");
        using (RuneCheck.Movement()) Assert.True(loan.AllowsRune("LadderKey"));
        host.Observe(new() { ["p:LadderKey"] = 1, ["i:FireBrands"] = 2, ["s:metHotK"] = 1 }, true);
        var profile = new Unlocks { ["s:sawForge"] = 1, ["p:TeleportKey"] = 1 };
        guest.Observe(profile, true);
        var message = key.Encode(host.Outgoing);
        Assert.Equal(1, guest.Apply(key.Decode(message)!, profile.Raise));
        guest.Observe(profile, true);
        Assert.Equal("p:TeleportKey=1", guest.Outgoing.Pack());
        Assert.Equal("p:TeleportKey=1,s:metHotK=1", guest.Saved.Pack());
        Assert.Equal(0, guest.Apply(key.Decode(message)!, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(1, host.Apply(guest.Outgoing, (_, _) => true));
        Assert.Equal("i:FireBrands=2,p:TeleportKey=1,s:metHotK=1", host.Saved.Pack());
    }

    [Theory]
    [InlineData("LadderKey")]
    [InlineData("TeleportKey")]
    [InlineData("BreakableGroundKey")]
    [InlineData("WallJumpKey")]
    [InlineData("HomKey")]
    [InlineData("ExploKey")]
    public void BorrowedRunesAreMovementOnlyAndCanStillBeEarned(string id)
    {
        var access = new WorldAccess(Guid.NewGuid(), 1, 0, WorldGate.None, id);
        Assert.True(WorldAccess.TryParse(access.Pack(), out var loan));
        var book = new ProgressBook(new(), new());
        Assert.False(loan.AllowsRune(id));
        using (RuneCheck.Movement())
        {
            Assert.True(loan.AllowsRune(id));
            Assert.False(loan.AllowsRune("ScoringKey"));
            Assert.False(loan.AllowsRune("Key"));
            Assert.False(loan.AllowsRune(id == "LadderKey" ? "TeleportKey" : "LadderKey"));
            using (RuneCheck.Personal()) Assert.False(loan.AllowsRune(id));
            Assert.True(loan.AllowsRune(id));
        }
        Assert.False(loan.AllowsRune(id));
        book.Observe(new(), true);
        Assert.Empty(book.Saved);
        Assert.Empty(book.Outgoing);
        var pickup = new Unlocks { ["p:" + id] = 1 };
        book.Observe(pickup, true);
        Assert.Equal(pickup.Pack(), book.Saved.Pack());
        Assert.Equal(pickup.Pack(), book.Outgoing.Pack());
    }

    [Fact]
    public void MovementScopeUnwindsOnExceptionAndOnlyAdmitsExactCurrentKeys()
    {
        var access = new WorldAccess(Guid.NewGuid(), 4, 2, WorldGate.None, "LadderKey,TeleportKey,WallJumpKey");
        void FailDuringMovement()
        {
            using var movement = RuneCheck.Movement();
            Assert.True(access.AllowsRune("TeleportKey"));
            Assert.False((access with { Runes = "LadderKey" }).AllowsRune("TeleportKey"));
            Assert.False((access with { Runes = "BossRune1" }).AllowsRune("BossRune1"));
            throw new InvalidOperationException();
        }
        Assert.Throws<InvalidOperationException>(FailDuringMovement);
        Assert.False(access.AllowsRune("TeleportKey"));
    }

    [Fact]
    public void RejectWrongSessionRunSeedAndUnrecognizedInput()
    {
        var key = new RunKey(Guid.NewGuid(), 5, 33);
        var message = key.Encode(new() { ["s:kingKilled"] = 1 });
        Assert.Null((key with { Session = Guid.NewGuid() }).Decode(message));
        Assert.Null((key with { Run = 6 }).Decode(message));
        Assert.Null((key with { Seed = 0 }).Decode(message));
        Assert.Null((key with { Attempt = 1 }).Decode(message));
        foreach (var suffix in new[] { ",s:unknown=1", ",i:../path=1", ",i:A=3", ",i:A=2", ",c:A=3", ",n:Knight=-1", ",p:Id=1|42" })
            Assert.Null(key.Decode(message + suffix));
    }

    [Fact]
    public void DoNotSaveUninstalledContentOrResurrectConsumedStory()
    {
        var book = new ProgressBook(new(), new());
        book.Observe(new() { ["s:metHotK"] = 1 }, true);
        Assert.Equal(0, book.Apply(new() { ["i:Missing"] = 2 }, (_, _) => false));
        Assert.Single(book.Saved);
        book.Observe(new(), true);
        Assert.Empty(book.Outgoing);
        Assert.Empty(book.Saved);
    }

    [Fact]
    public void JournalRecoversFromInterruptedWriteWithoutCrossingSlots()
    {
        var dir = Directory.CreateTempSubdirectory("SeamlessTest-");
        var file = Path.Combine(dir.FullName, "user_3.progress");
        try
        {
            var first = new Unlocks { ["n:Knight"] = 2 };
            SlotJournal.Save(file, first);
            SlotJournal.Save(file, new() { ["n:Knight"] = 3 });
            Assert.Equal(3, SlotJournal.Load(file)["n:Knight"]);
            File.WriteAllText(file, "partial", Encoding.UTF8);
            Assert.Equal(first.Pack(), SlotJournal.Load(file).Pack());
            Assert.Empty(SlotJournal.Load(Path.Combine(dir.FullName, "user_4.progress")));
        }
        finally { SlotJournal.Clear(file); dir.Delete(); }
    }
}

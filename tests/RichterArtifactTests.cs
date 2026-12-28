using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class RichterArtifactTests
{
    [Theory]
    [InlineData("RichterDashKey")]
    [InlineData("RichterUppercutKey")]
    public void PersonalArtifactCannotReserveAnotherPlayersPickup(string id)
    {
        string key = "p:" + id;
        var local = new ProgressBook(new(), new());
        local.Observe(new() { [key] = 1, ["p:WallJumpKey"] = 1 }, true, _ => true);
        Assert.Equal("p:WallJumpKey=1", local.Saved.Pack());
        Assert.Equal(local.Saved.Pack(), local.Outgoing.Pack());
        Assert.Null(Unlocks.Parse(key + "=1"));
        var guest = new ProgressBook(new(), new());
        Assert.Equal(0, guest.Apply(new() { [key] = 1 }, (_, _) => throw new InvalidOperationException()));
        Assert.Empty(guest.Saved);
    }

    [Fact]
    public void LegacyJournalRetainsOtherProgressAndThePersonalRichterReward()
    {
        const string prior = "p:RichterDashKey=1,c:Flask2=8,p:RichterUppercutKey=1,s:richterCastleComplete=1," +
                             "w:pending.richterCastleTpSword=2,p:BossRune1=1";
        var restored = Assert.IsType<Unlocks>(Unlocks.Parse(prior, localFile: true));
        Assert.Equal("c:Flask2=8,p:BossRune1=1,s:richterCastleComplete=1,w:pending.richterCastleTpSword=2", restored.Pack());
        Assert.Null(Unlocks.Parse("p:RichterDashKey=2", localFile: true));
        Assert.Null(Unlocks.Parse("p|RichterDashKey=1", localFile: true));
        Assert.Null(Unlocks.Parse(prior + ",p:Bad Key=1", localFile: true));
    }
}

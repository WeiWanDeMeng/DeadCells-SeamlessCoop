using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class GiantRewardTests
{
    [Fact]
    public void PresentationDoesNotDecideEligibility()
    {
        for (int cells = 0; cells < 32; cells++)
        for (int active = 0; active <= 6; active++)
        foreach (bool special in new[] { false, true })
        {
            bool allowed = cells == 15 && (active == 4 || active == 5);
            var drop = GiantReward.Decide(special, active, (cells & 15) == 15, (cells & 16) != 0, false, false);
            Assert.Equal(allowed, drop is GiantDrop.Keep or GiantDrop.Create);
            Assert.Equal(special, drop is GiantDrop.Keep or GiantDrop.Remove);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NativeRestrictionsApplyToBothFilms(bool aspect, bool subMode)
    {
        Assert.Equal(GiantDrop.Remove, GiantReward.Decide(true, 4, true, false, aspect, subMode));
        Assert.Equal(GiantDrop.None, GiantReward.Decide(false, 5, true, false, aspect, subMode));
    }

    [Fact]
    public void FifthCellSurvivesLocalReloadButNeverTransfers()
    {
        var earns = new ProgressBook(new(), new());
        earns.Observe(new() { ["p:BossRune5"] = 1, ["s:giantKilled"] = 1, ["p:BossRune4"] = 1 }, true, _ => true);
        Assert.Equal("p:BossRune4=1,s:giantKilled=1", earns.Outgoing.Pack());
        Assert.Equal(1, Unlocks.Parse(earns.Saved.Pack(), localFile: true)!["p:BossRune5"]);
        Assert.Null(Unlocks.Parse("p:BossRune5=1"));

        var visitor = new ProgressBook(new(), new());
        Assert.Equal(0, visitor.Apply(new() { ["p:BossRune5"] = 1 }, (_, _) => throw new InvalidOperationException()));
        Assert.Empty(visitor.Saved);
    }
}

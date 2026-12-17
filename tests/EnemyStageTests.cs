using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 115)]
    [InlineData(3, 1)]
    public void EnemyTierCoexistsWithAffectsAndPylons(int tier, int extra)
    {
        var stage = new EnemyStage(tier, extra);
        var payload = stage.Append("28.py:7:2:9:100:200");
        Assert.True(EnemyStage.TryRead(payload, out var parsed));
        Assert.Equal(stage, parsed);
        Assert.True(EnemyStage.TryRead(stage.Append(""), out parsed));
        Assert.Equal(stage, parsed);
    }

    [Theory]
    [InlineData("ev:0:0")]
    [InlineData("ev:4:0")]
    [InlineData("ev:1:-1")]
    [InlineData("py:7:2:9:100:200")]
    [InlineData("~")]
    public void OrdinaryStateCannotTriggerAnEvolution(string token) =>
        Assert.False(EnemyStage.TryRead(token, out _));

    [Theory]
    [InlineData("rv")]
    [InlineData("hid")]
    [InlineData("up")]
    [InlineData("aw")]
    public void AmbushMarkerIsIndependentOfOtherState(string tag)
    {
        var stage = new EnemyStage(2, 1);
        var payload = EnemyStage.WithAmbush(stage.Append("28.py:7:2:9:100:200"), tag);
        Assert.True(EnemyStage.HasAmbushTag(EnemyStage.WithAmbush(string.Empty, tag), tag));
        Assert.True(EnemyStage.HasAmbushTag(payload, tag));
        Assert.True(EnemyStage.TryRead(payload, out var growth));
        Assert.Equal(stage, growth);
        Assert.False(EnemyStage.HasAmbushTag("28.w" + tag, tag));
        Assert.False(EnemyStage.HasAmbushTag("28", tag));
        Assert.False(EnemyStage.HasAmbushTag(string.Empty, tag));
    }

    [Fact]
    public void CoinTotalsAreNotAddedAcrossPlayersOrDuplicateMessages()
    {
        var totals = new Dictionary<int, int>();
        Assert.Equal(115, GoldPickup.Advance(totals, 7, 115));
        Assert.Equal(0, GoldPickup.Advance(totals, 7, 115));
        Assert.Equal(0, GoldPickup.Advance(totals, 7, 54));
        Assert.Equal(25, GoldPickup.Advance(totals, 7, 140));
        Assert.Equal(115, GoldPickup.Advance(totals, 8, 115));
    }

    [Fact]
    public void OnlyHostReceivesGuestGorgerReports()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var pickup = new GoldPickup(2, 95, 8201937, 7, 115);
        Assert.Null(Receive(host, pickup.Pack(), 2));
        Assert.True(host.TryConsumeGoldPickups(out var rows));
        Assert.Equal(pickup, Assert.Single(rows));
        NetNode.ReleaseConsumedList(rows);
        Receive(guest, pickup.Pack());
        Assert.False(guest.TryConsumeGoldPickups(out _));
        Receive(host, "SCGOLD|95|-1|7|115", 2);
        Receive(host, "SCGOLD|95|0|7|-1", 2);
        Receive(host, "SCGOLD|95|0|7|115|2", 2);
        Assert.False(host.TryConsumeGoldPickups(out _));
    }
}

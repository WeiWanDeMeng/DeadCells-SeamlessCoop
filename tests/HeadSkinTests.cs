using SeamlessCoop.KingHead;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void RelayedHeadsStayWithTheirOwnerWhenTheBodyArrivesLater()
    {
        using var host = Peer(1);
        using var viewer = Peer(3);
        Receive(viewer, "SKIN|1|PrisonerDefault");
        Receive(viewer, "HEAD|1|TimeKeeperHat");
        Receive(viewer, Receive(host, "HEAD|2|BaseFlame", 2)!);
        Receive(viewer, Receive(host, "SKIN|2|KingWhite", 2)!);

        Assert.True(viewer.TryGetRemoteCosmetics(2, out var skin, out var head));
        Assert.Equal("KingWhite", skin);
        Assert.Equal("BaseFlame", head);
        Assert.True(viewer.TryGetRemoteCosmetics(1, out skin, out head));
        Assert.Equal("PrisonerDefault", skin);
        Assert.Equal("TimeKeeperHat", head);
    }

    [Theory]
    [InlineData("BaseFlame", false, false, false, null)]
    [InlineData("TimeKeeperHat", false, false, false, null)]
    [InlineData("TimeKeeperHat", true, false, false, "TimeKeeperHat")]
    [InlineData("TimeKeeperHat", true, true, false, "BaseFlame")]
    [InlineData("ScarecrowHat", true, false, true, "BaseFlame")]
    [InlineData(null, true, false, false, "BaseFlame")]
    public void OutfitControlsTheExtraHeadLayer(string? selected, bool separateHead, bool onlyDefault,
        bool excluded, string? expected) =>
        Assert.Equal(expected, HeadSkinData.SelectOverlay(selected, separateHead, onlyDefault, excluded));
}

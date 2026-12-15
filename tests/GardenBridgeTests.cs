using SeamlessCoop.PortableCore;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class GardenBridgeTests
{
    private static readonly RunLaunchDescriptor Launch = new(Guid.NewGuid(), 7, 2,
        BuildInfo.NetworkProtocolVersion, 123, "normal", "PrisonStart", null, 0, 0,
        false, 0, 1, 0, 0, 0, "", "", 0, "PrisonStart");

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void StartingAccessIsSeparateFromNewStoryEvents(bool opened, bool hasRunes)
    {
        var runes = hasRunes ? string.Join(',', ProgressRules.Traversal) : "";
        var value = new WorldAccess(Launch.SessionId, Launch.RunId, 2,
            opened ? WorldGate.GardenBridge : WorldGate.None, runes);
        Assert.True(WorldAccess.TryParse(value.Pack(), out var decoded));
        Assert.Equal(value, decoded);
        Assert.True(decoded.Matches(Launch, 2));
        Assert.Equal(opened, decoded.BridgeOpen);
        Assert.DoesNotContain(GardenBridge.Counter, decoded.Runes);
        Assert.Null(Unlocks.Parse(value.Pack()));
        Assert.Null(Unlocks.Parse(value.Pack(), localFile: true));
        Assert.False(WorldAccess.TryParse(value.Pack() + ",activatedGardenBridge", out _));
    }

    [Fact]
    public void SwitchingRunsDisconnectingAndRetryingInvalidateOldAccess()
    {
        var prior = new WorldAccess(Launch.SessionId, Launch.RunId, 0, WorldGate.All, "");
        Assert.False(prior.Matches(null, 0));
        Assert.False(prior.Matches(Launch with { SessionId = Guid.NewGuid() }, 0));
        Assert.False(prior.Matches(Launch with { RunId = Launch.RunId + 1, SaveSlot = 2 }, 0));
        Assert.False(prior.Matches(Launch, 1));
        var next = prior with { Attempt = 1 };
        Assert.True(next.Matches(Launch, 1));
        Assert.True(prior.IsOlderThan(next));
        var switched = prior with { Run = Launch.RunId + 1, Gates = WorldGate.None };
        Assert.True(next.IsOlderThan(switched));
        Assert.False(switched.IsOlderThan(next));
    }

    [Fact]
    public void HigherAndEqualProgressKeepTheirNativeInteractions()
    {
        var access = new WorldAccess(Launch.SessionId, Launch.RunId, 0, WorldGate.GiantDoor | WorldGate.Cliff, "");
        Assert.Equal(WorldGate.GiantDoor, access.BorrowedGates(WorldGate.Cliff));
        Assert.Equal(WorldGate.None, access.BorrowedGates(access.Gates));
        Assert.Equal(WorldGate.None, access.BorrowedGates(WorldGate.All));
        Assert.Equal(access.Gates, access.BorrowedGates(WorldGate.Shipwreck));
    }

    [Fact]
    public void EveryCombinationIsScopedAndNeverBecomesAProgressDelta()
    {
        var known = new WorldAccess(Launch.SessionId, Launch.RunId, 2, WorldGate.None, "");
        for (int value = 0; value <= byte.MaxValue; value++)
        {
            var access = known with { Gates = (WorldGate)value };
            var wire = access.Pack();
            Assert.Equal(value <= (int)WorldGate.All, WorldAccess.TryParse(wire, out var decoded));
            if (value <= (int)WorldGate.All) Assert.Equal(access, decoded);
            Assert.Null(Unlocks.Parse(wire));
            Assert.Null(Unlocks.Parse(wire, localFile: true));
        }
        Assert.False(WorldAccess.TryParse(known.Pack().Replace("v4:0:", "v4:-1:"), out _));
        Assert.False(WorldAccess.TryParse(known.Pack().Replace("v4:0:", "v2:1:"), out _));
    }

    [Theory]
    [InlineData("s:kingKilled", 1, 2)]
    [InlineData("s:kickedBackByBerserk", 1, 2)]
    [InlineData("s:cavernDoorOpened", 1, 4)]
    [InlineData("s:cliffUnlocked", 1, 8)]
    [InlineData("s:unlockKeyDoors-ShipwreckKey", 1, 16)]
    [InlineData("n:RichterNpc", 1, 0)]
    [InlineData("n:RichterNpc", 2, 32)]
    [InlineData("n:Fisherfish", 2, 0)]
    [InlineData("n:Fisherfish", 3, 64)]
    [InlineData("s:hasUnlockedShipwreck", 1, 0)]
    [InlineData("s:richterCastleComplete", 1, 0)]
    [InlineData("s:mariaFree", 1, 0)]
    public void OnlyTheExactOriginalConditionBorrowsOnePassage(string key, int stage, int expected)
    {
        var host = new Unlocks { [key] = stage };
        Assert.Equal((WorldGate)expected, WorldAccess.FromStory(host));
        var prior = new ProgressBook(new(), host);
        prior.Observe(host, true);
        Assert.Empty(prior.Outgoing);
        var fresh = new ProgressBook(new(), new());
        fresh.Observe(host, true);
        Assert.Equal(stage, fresh.Outgoing[key]);
        var guest = new ProgressBook(new(), new());
        var profile = new Unlocks();
        Assert.Equal(0, guest.Apply(prior.Outgoing, profile.Raise));
        Assert.Empty(guest.Saved);
        Assert.Equal(1, guest.Apply(fresh.Outgoing, profile.Raise));
        Assert.Equal(stage, guest.Saved[key]);
    }

    [Theory]
    [InlineData("cliffEntranceEnigma", "Tumulus", 8)]
    [InlineData("cliffEntranceEnigma", "T_Cliff", 0)]
    [InlineData("unlockShipwreck", "T_Castle", 16)]
    [InlineData("tentacleDLC3Cine", "T_Castle", 16)]
    [InlineData("unlockShipwreck", "Castle", 0)]
    [InlineData("giantEscape", "PrisonStart", 0)]
    [InlineData("purpleBridge", "PurpleGarden", 1)]
    public void UnrelatedTriggersRemainNative(string id, string map, int expected)
    {
        Assert.Equal((WorldGate)expected, VisitGates.TriggerGate(id, map));
    }

    [Fact]
    public void OnlyANewLeverActivationIsSavedAndShared()
    {
        const string flag = GardenBridge.StoryKey;
        var unlocked = new Unlocks { [flag] = 1 };
        var alreadyOpen = new ProgressBook(new(), new() { [flag] = 1 });
        alreadyOpen.Observe(unlocked, true);
        Assert.Empty(alreadyOpen.Outgoing);

        var firstVisit = new ProgressBook(new(), new());
        firstVisit.Observe(unlocked, true);
        Assert.Equal(1, firstVisit.Saved[flag]);
        var guestProfile = new Unlocks();
        var guest = new ProgressBook(new(), new());
        Assert.Equal(0, guest.Apply(alreadyOpen.Outgoing, guestProfile.Raise));
        Assert.Empty(guest.Saved);
        Assert.Equal(1, guest.Apply(firstVisit.Outgoing, guestProfile.Raise));
        guest.Observe(guestProfile, true);
        Assert.Equal(1, guest.Saved[flag]);
        Assert.Empty(guest.Outgoing);
    }
}

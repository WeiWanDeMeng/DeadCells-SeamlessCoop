using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class CustomModeTests
{
    private static int Group(string id) => id switch
    {
        "turret" => 0, "grenade" => 1, "power" => 3, "sword" => 4, "bow" => 5, "shield" => 6,
        "upgrade" => 9, "mutation" => 12, _ => -1
    };

    private static JsonObject Profile(params string[] locked) => CustomRules.Read(JsonSerializer.Serialize(new
    {
        itemsLocked = locked, fixedSeed = 20574, numBossCells = 4, prctForge = new[] { 100, 70, 30 },
        customName = "personal", unlimitedAmmo = true, hasLockedTooManyItems = true
    }));

    private static JsonObject Launch(JsonObject world, JsonObject? personal, bool restart = false) =>
        JsonNode.Parse(CustomRules.ForPlayer(world, personal, Group, restart))!.AsObject();

    private static string[] Locked(JsonObject profile) =>
        profile["itemsLocked"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    [Fact]
    public void EachPlayerUsesOnlyTheirOwnGearAndOnlyTheHostsWorldRules()
    {
        var host = Profile("upgrade", "sword", "mutation", "shield", "unknown");
        var guest = Profile("bow", "turret", "grenade", "power", "bow", "unknown");
        guest["numBossCells"] = 0;
        guest["unlimitedAmmo"] = false;
        var world = CustomRules.Read(CustomRules.World(host, Group));
        var a = Launch(world, host);
        var b = Launch(world, guest);
        var c = Launch(world, null);

        Assert.Equal(new[] { "upgrade", "mutation", "sword", "shield" }, Locked(a));
        Assert.Equal(new[] { "upgrade", "mutation", "bow", "turret", "grenade", "power" }, Locked(b));
        Assert.Equal(new[] { "upgrade", "mutation" }, Locked(c));
        Assert.Equal(4, b["numBossCells"]!.GetValue<int>());
        Assert.True(b["unlimitedAmmo"]!.GetValue<bool>());
        Assert.False(b["hasLockedTooManyItems"]!.GetValue<bool>());
        Assert.Null(world["customName"]);
        Assert.Equal("personal", host["customName"]!.GetValue<string>());
        Assert.Equal(0, guest["numBossCells"]!.GetValue<int>());
    }

    [Fact]
    public void RestartKeepsFiltersWithoutReusingTheCustomSeedOrChangingSavedSettings()
    {
        var host = Profile("bow");
        var guest = Profile("mutation", "sword");
        var world = CustomRules.Read(CustomRules.World(host, Group));
        var retry = Launch(world, guest, restart: true);
        Assert.Equal(-1, retry["fixedSeed"]!.GetValue<int>());
        Assert.Equal(new[] { "sword" }, Locked(retry));
        Assert.Equal(20574, Launch(world, guest)["fixedSeed"]!.GetValue<int>());
        Assert.Equal(20574, guest["fixedSeed"]!.GetValue<int>());
    }

    [Fact]
    public void InvalidItemListIsRejectedBeforeBuildingTheNativeProfile()
    {
        var profile = Profile("sword");
        profile["itemsLocked"] = "sword";
        Assert.Throws<JsonException>(() => CustomRules.Read(profile.ToJsonString()));
    }
}

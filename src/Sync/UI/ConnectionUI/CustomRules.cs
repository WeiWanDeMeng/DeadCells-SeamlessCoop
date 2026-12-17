using System.Text.Json;
using System.Text.Json.Nodes;

namespace SeamlessCoop;

// Vanilla stores equipment, upgrades and mutations in the same array.
// Send only the world part. Never serialize a guest's equipment to the host.
internal static class CustomRules
{
    internal static bool Equipment(int group) => group is 0 or 1 or 3 or 4 or 5 or 6;

    private static IEnumerable<string> Locked(JsonObject profile)
    {
        if (profile["itemsLocked"] == null) yield break;
        if (profile["itemsLocked"] is not JsonArray list || list.Count > 1024)
            throw new JsonException("Invalid custom item list");
        foreach (var entry in list)
        {
            var id = entry?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id) && id.Length <= 128)
                yield return id;
        }
    }

    internal static JsonObject Read(string json)
    {
        if (json.Length > 65536 || JsonNode.Parse(json, documentOptions: new() { MaxDepth = 12 }) is not JsonObject rules ||
            !rules.ContainsKey("itemsLocked") || rules["fixedSeed"]?.GetValue<int>() is not (>= -1 and <= 999999) ||
            rules["numBossCells"]?.GetValue<int>() is not (>= -1 and <= 5) ||
            rules["prctForge"] is not JsonArray { Count: 3 })
            throw new JsonException("Invalid custom mode profile");
        // Reject malformed entries while the caller can still fall back to
        // an unrestricted personal pool, before entering native game code.
        _ = Locked(rules).Count();
        return rules;
    }

    internal static string World(JsonObject profile, Func<string, int> group)
    {
        var world = (JsonObject)profile.DeepClone();
        world["itemsLocked"] = new JsonArray(Locked(profile).Where(id => group(id) is 9 or 12)
            .Distinct(StringComparer.Ordinal).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        // The game recalculates this against the receiving player's actual pool.
        world["hasLockedTooManyItems"] = false;
        world["customName"] = null;
        world.Remove("__uid");
        world.Remove("");
        return world.ToJsonString();
    }

    internal static byte[] ForPlayer(JsonObject world, JsonObject? local, Func<string, int> group, bool restart)
    {
        var rules = (JsonObject)world.DeepClone();
        var shared = Locked(world).Where(id => group(id) is 9 or 12);
        var personal = local == null ? Enumerable.Empty<string>() : Locked(local).Where(id => Equipment(group(id)));
        rules["itemsLocked"] = new JsonArray(shared.Concat(personal).Distinct(StringComparer.Ordinal)
            .Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        // Only the initial launch may use the host's explicit seed. A voted restart
        // or the next run after an ending uses the newly negotiated co-op seed.
        if (restart) rules["fixedSeed"] = -1;
        return JsonSerializer.SerializeToUtf8Bytes(rules);
    }
}

using dc.level;

namespace SeamlessCoop;

internal static class StartingEquipment
{
    // The host supplies the layout but LootGen.armory is derived from this
    // player's ArmoryUnlock. In PrisonStart it suppresses all ordinary starter
    // markers outside the tubes. Trust the generated layout for this roll only.
    internal static bool NeedsOrdinaryStart(bool guest, bool armory, string? biome,
        IEnumerable<string?> templates) =>
        guest && armory && biome == "PrisonStart" &&
        !templates.Any(t => t is "PrisonArmory" or "TrainingArmory");

    private static IEnumerable<string?> Rooms(LootGen generator)
    {
        var rooms = generator.rooms;
        for (int i = 0; i < rooms.length; i++)
            if (rooms.getDyn(i) is Room room)
                yield return room.rTemplate?.ToString();
    }

    internal static void Install()
    {
        Hook_LootGen.generate += (orig, generator) =>
        {
            var guest = LobbySession.NetRef is { IsHost: false, IsAlive: true };
            if (!guest || generator.rooms == null ||
                !NeedsOrdinaryStart(guest, generator.armory, generator.lInfos?.id?.ToString(), Rooms(generator)))
            {
                orig(generator);
                return;
            }

            // Keep the guest's own item pool, custom mode rules and saved
            // unlocks. Vanilla generates interactable items at the map markers.
            generator.armory = false;
            try { orig(generator); }
            finally { generator.armory = true; }
        };
    }
}

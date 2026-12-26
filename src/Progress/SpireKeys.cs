using dc.en.inter;
using dc.level;
using dc.pr;

namespace SeamlessCoop;

internal static class SpireKeys
{
    // Game.canSpawnEvents checks the sixth run. Prepare runs immediately
    // before User.newGame increments runs, but a continue already counted it.
    internal static WorldGate EntryGate(int runs, bool startingRun) =>
        runs >= (startingRun ? 5 : 6) ? WorldGate.SpireKeys : WorldGate.None;

    [ThreadStatic] private static Game? _keyGeneration;

    // On this build the only canSpawnEvents checks in LootGen.generate are
    // STSAltarKey and STSMerchantKey. The shrine adds STSEliteKey when the
    // registered elite is attached. Keep all three personal inventory, skin,
    // blueprint and purchase checks on their original native paths.
    internal static void Install()
    {
        // The generator puts one reference to the blue key in each shop
        // category. A shop without a category selector can display that
        // very same key on multiple stands. Only the buyer's successful
        // purchase consumes these copies. Never remove the other wares.
        Hook_ShopBooth.onActivate += (orig, booth, hero, held) =>
        {
            if (booth.item?.getItemKind() is not { } kind || kind.ToString() != "STSMerchantKey" ||
                !WorldSync.SameRuntimeObject(hero, WorldSync.me) ||
                !SharedProgress.IsRunUser(booth._level?.game?.user) || hero.inventory is not { } inventory)
            {
                orig(booth, hero, held);
                return;
            }
            var level = booth._level;
            var key = booth.item;
            if (inventory.countItemKind(kind) == 0)
            {
                orig(booth, hero, held);
                if (!booth.destroyed && inventory.countItemKind(kind) == 0) return;
            }
            if (level?.savedEntities is not { } actors) return;
            for (int i = actors.length - 1; i >= 0; --i)
                if (actors.getDyn(i) is ShopBooth { destroyed: false } other &&
                    WorldSync.SameRuntimeObject(other.item, key)) other.destroy();
        };
        Hook_LootGen.generate += (orig, generator) =>
        {
            var previous = _keyGeneration;
            _keyGeneration = generator.user?.game;
            try { orig(generator); }
            finally { _keyGeneration = previous; }
        };
        Hook_EliteShrine.onCooldownEnd += (orig, shrine, key, sub) =>
        {
            var previous = _keyGeneration;
            _keyGeneration = key?.ToString() == "spawn" ? shrine._level?.game : null;
            try { orig(shrine, key!, sub); }
            finally { _keyGeneration = previous; }
        };
        Hook_Game.canSpawnEvents += (orig, game) =>
            orig(game) || _keyGeneration != null && WorldSync.SameRuntimeObject(_keyGeneration, game) &&
            !game.get_isInSubMode() && SharedProgress.IsRunUser(game.user) &&
            SharedProgress.Borrows(WorldGate.SpireKeys);
    }
}

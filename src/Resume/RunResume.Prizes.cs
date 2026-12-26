using dc.en;
using dc.en.loot;
using dc.pr;
using ModCore.Utilities;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

internal static partial class RunResume
{
    // Leave special pickups (boss cells, keys, event rewards and projectiles)
    // with their original logic. Only replay ordinary, local ground loot.
    private static GroundPrize? SnapshotPrize(Loot item)
    {
        if (item._level?.map == null) return null;
        GroundPrize At(PrizeKind kind, int amount, bool combo = false, string? plan = null,
            bool disableStats = false, double scale = 1) =>
            new(item.__uid, MobSync.MobRoom(item._level), item.cx, item.cy, item.xr, item.yr,
                kind, amount, combo, plan, disableStats, scale, NativeCheckpoint.InRift(item._level));
        return item switch
        {
            Gem gem => At(PrizeKind.Gem, gem.value, gem.fromCombo),
            GoldOre ore => At(PrizeKind.Ore, ore.value, ore.fromCombo),
            GenericCell cell => At(PrizeKind.Cell, cell.value, disableStats: cell.disableStats, scale: cell.scale),
            Blueprint { active: true } plan when plan is not BrBlueprint =>
                At(PrizeKind.Blueprint, 0, plan: plan.itemId?.ToString()),
            _ => null
        };
    }

    private static void RestoreGroundPrizes(Game game, RunCharacter character)
    {
        if (character.Prizes is not { } prizes) return;
        var outstanding = prizes.ToDictionary(p => p.Uid);
        foreach (var item in SavedActors(game).OfType<Loot>().ToArray())
        {
            if (SnapshotPrize(item) is not { Valid: true } original) continue;
            // An item present in both records already has its native physics,
            // lifetime and owner. An item only in the old image has been spent.
            if (!outstanding.Remove(original.Uid)) item.destroy();
        }
        // Loot generated since the last full copy has no native actor. Spawn
        // once, with no kill callbacks, RNG roll for value, or remote echo.
        foreach (var prize in outstanding.Values)
        {
            var level = NativeCheckpoint.Layers(game).FirstOrDefault(l => l?.map != null &&
                NativeCheckpoint.InRift(l) == prize.InRift && MobSync.MobRoom(l) == prize.Room);
            if (level?.fx == null || prize.X < 0 || prize.Y < 0 ||
                prize.X >= level.map.wid || prize.Y >= level.map.hei) continue;
            int x = prize.X, y = prize.Y;
            bool combo = prize.Combo;
            Loot drop;
            switch (prize.Kind)
            {
                case PrizeKind.Gem: drop = new Gem(level, x, y, prize.Amount, ref combo); break;
                case PrizeKind.Ore: drop = new GoldOre(level, x, y, prize.Amount, ref combo); break;
                case PrizeKind.Cell:
                    bool light = true;
                    double scale = prize.Scale;
                    drop = new GenericCell(level, x, y, ref light, ref scale, null)
                    {
                        value = prize.Amount, disableStats = prize.DisableStats
                    };
                    break;
                case PrizeKind.Blueprint:
                    var key = prize.Plan!.AsHaxeString();
                    if (game.hero.hasBlueprint(key) || dc.Data.Class.item?.resolve(key, true) == null) continue;
                    drop = new Blueprint(level, x, y, key);
                    break;
                default: continue;
            }
            drop.init();
            if (!drop.destroyed) drop.setPosCase(x, y, prize.Xr, prize.Yr);
        }
    }
}

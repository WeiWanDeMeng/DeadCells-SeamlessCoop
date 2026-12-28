using System.Runtime.CompilerServices;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using dc.tool;
using ModCore.Utilities;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop.Interaction;

// LootGen.generateLegendaries rolls at most one LegendaryAltar across all
// layers. Its RNG and occupied-room scores depend on personal loot. Use the
// host's final cell (the constructor can move it), not the guest's lottery.
internal static class LegendaryAltars
{
    private sealed class Floor(Level main, int generation)
    {
        internal readonly Level Main = main;
        internal readonly int Generation = generation;
        internal LegendaryAltar? Altar;
        internal LegendaryAltarFrame Layout;
        internal long NextSend;
    }

    private sealed record Receipt(int Generation);
    private static readonly ConditionalWeakTable<Game, Floor> Floors = new();
    private static readonly ConditionalWeakTable<Game, Receipt> Receipts = new();
    private static long _nextCheck;

    // A replacement can have a different uid from the guest's level-entry
    // checkpoint, or no predecessor in it. The receipt belongs to this floor.
    internal static bool Claimed(Game game, int map) =>
        Receipts.TryGetValue(game, out var receipt) && receipt.Generation == map;

    internal static void RememberClaim(Game game, int map) => Receipts.AddOrUpdate(game, new(map));

    internal static void Install()
    {
        Hook_LegendaryAltar.onPick += (orig, altar) =>
        {
            bool hadItem = altar.item != null;
            orig(altar);
            if (hadItem && altar.item == null && altar._level is { game: { } game } layer)
            {
                altar.locked = false;
                RememberClaim(game, MobSync.ComputeLevelIdentityToken(layer));
            }
        };
        Hook_LegendaryAltar.fixedUpdate += (orig, altar) =>
        {
            // Keep native links, glow and recycling rules. Local prediction
            // must not override the seal or expose a guest-only roll on entry.
            orig(altar);
            if (altar.item != null && LobbySession.NetRef is { IsHost: false, IsAlive: true })
                altar.locked = Sealed(altar);
        };
        Hook_LegendaryAltar.onActivate += (orig, altar, hero, held) =>
        {
            if (altar.destroyed || altar.item == null) return;
            if (LobbySession.NetRef is { IsHost: false, IsAlive: true })
                altar.locked = Sealed(altar);
            orig(altar, hero, held);
        };
    }

    private static bool Sealed(LegendaryAltar altar) =>
        altar.destroyed || altar._level?.game is not { } game ||
        !Floors.TryGetValue(game, out var floor) || !WorldSync.SameRuntimeObject(floor.Altar, altar) ||
        !floor.Layout.Present || floor.Layout.Locked || Claimed(game, floor.Generation);

    internal static void Tick(NetNode net)
    {
        var now = Environment.TickCount64;
        if (now < _nextCheck || !net.HasRemote || RunResume.Restoring ||
            WorldSync.me?._level?.game is not { data: not null, curLevel: not null } game) return;
        _nextCheck = now + 120;
        var main = NativeCheckpoint.Floor(game.curLevel);
        if (main.isSubLevel)
            main = NativeCheckpoint.Layers(game).FirstOrDefault(l => l is { isSubLevel: false, isSecret: false });
        if (main?.map == null || main.destroyed || NativeCheckpoint.InRift(main)) return;
        int map = MobSync.ComputeLevelIdentityToken(main);
        if (!Floors.TryGetValue(game, out var floor) || floor.Generation != map ||
            !WorldSync.SameRuntimeObject(floor.Main, main))
        {
            floor = new(main, map);
            foreach (var layer in NativeCheckpoint.Layers(game))
            {
                if (NativeCheckpoint.InRift(layer)) continue;
                if (layer?.entities == null || layer.destroyed) return;
                var actors = layer.savedEntities ?? layer.entities;
                for (int i = 0; i < actors.length; i++)
                    if (actors.getDyn(i) is LegendaryAltar { destroyed: false } existing)
                    {
                        floor.Altar = existing;
                        if (existing.item == null) RememberClaim(game, map);
                        break;
                    }
            }
            // A successful native roll resets the counter to -999. Never
            // announce an empty floor if its altar is still being attached.
            if (net.IsHost && floor.Altar == null && game.data.legendaryAltarBonus == -999) return;
            Floors.AddOrUpdate(game, floor);
        }

        if (net.IsHost)
        {
            var altar = floor.Altar;
            if (altar is { destroyed: true } or { _level.destroyed: true }) return;
            int room = altar == null ? -1 : MobSync.MobRoom(altar._level);
            if (altar != null && room is < 0 or > 0x40000000) return;
            bool locked = altar != null && Guarded(altar);
            // Native updates sleep off-screen. Keep the actual host object
            // in the same state as the frame even when only a guest is here.
            if (altar != null) altar.locked = altar.item != null && locked;
            var frame = new LegendaryAltarFrame(map, room, altar?.cx ?? 0, altar?.cy ?? 0,
                locked, (int)game.data.legendaryAltarBonus);
            if (frame == floor.Layout && now < floor.NextSend) return;
            net.SendLegendaryAltar(frame);
            floor.Layout = frame;
            floor.NextSend = now + 1500;
            return;
        }

        var snapshot = net.LatestLegendaryAltar(map);
        if (snapshot.Generation != map || snapshot == floor.Layout) return;
        if (!Reconcile(game, floor, snapshot)) return;
        floor.Layout = snapshot;
        game.data.legendaryAltarBonus = snapshot.Bonus;
    }

    // The native fixedUpdate stops checking enemies once the local item
    // has been taken. A roaming enemy can still seal another player's item,
    // including when the host is looking at a different layer.
    private static bool Guarded(LegendaryAltar altar)
    {
        var layer = altar._level;
        var actors = layer.entitiesByClass?.get(32068) as ArrayObj ?? layer.entities;
        double x = altar.cx + altar.xr, y = altar.cy + altar.yr - altar.hei / 48;
        for (int i = 0; i < actors.length; i++)
        {
            if (actors.getDyn(i) is not dc.en.Mob { life: > 0, destroyed: false, elite: false, hidden: false } mob ||
                !WorldSync.SameRuntimeObject(mob._team, layer.teamMob)) continue;
            double dx = x - mob.cx - mob.xr, dy = y - mob.cy - mob.yr + mob.hei / 48;
            if (dx * dx + dy * dy <= 14 * 14) return true;
        }
        return false;
    }

    private static bool Reconcile(Game game, Floor floor, LegendaryAltarFrame snapshot)
    {
        var local = floor.Altar;
        if (!snapshot.Present)
        {
            Retire(local);
            floor.Altar = null;
            return true;
        }
        var layer = NativeCheckpoint.Layers(game).FirstOrDefault(l =>
            !NativeCheckpoint.InRift(l) && MobSync.MobRoom(l) == snapshot.Room);
        int x = snapshot.X, y = snapshot.Y;
        if (layer?.map == null || layer.destroyed || x >= layer.map.wid || y >= layer.map.hei ||
            layer.map.getRoomAt(x, y) == null) return false;
        if (local == null || !WorldSync.SameRuntimeObject(local._level, layer) ||
            local.cx != x || local.cy != y)
        {
            bool spent = Claimed(game, floor.Generation);
            var item = spent ? null : local?.item ?? RollPersonalItem(layer);
            if (!spent && item == null) return false;
            // Entity.init registers the final cell in the spatial index.
            // Teleporting an already registered static altar leaves its old
            // interaction hitbox behind.
            var placed = new LegendaryAltar(layer, x, y, item!);
            placed.setPosCase(x, y, .5, 1);
            placed.init();
            Retire(local);
            floor.Altar = local = placed;
        }
        // The native bubble effect checks locked even when item is null.
        local.locked = local.item != null && snapshot.Locked;
        return true;
    }

    private static void Retire(LegendaryAltar? altar)
    {
        if (altar is not { destroyed: false }) return;
        // The floating weapon is attached directly to the layer's scroller,
        // outside the altar sprite. Do not play onPick or touch its reward.
        if (altar.icon is { } icon)
        {
            icon.parent?.removeChild(icon);
            altar.icon = null!;
        }
        if (altar._level.minimap is { destroyed: false } mini) mini.stopTracking(altar);
        altar.destroy();
        // A sleeping Z-door layer processes its disposal queue only on the
        // next visit. This retired roll must not block the party's checkpoint
        // in the meantime or reappear in that guest's native save.
        altar._level.savedEntities?.remove(altar);
    }

    private static InventItem? RollPersonalItem(Level layer)
    {
        // Same isolated, item-only constructor used by native NPC rewards.
        // Skip generate(): chests, monster drops and gems are already final.
        var game = layer.game;
        var maps = (ArrayObj)ArrayUtils.CreateDyn().array;
        maps.push(layer.map);
        bool bonus = false, itemOnly = true;
        var gen = new LootGen(game.user, maps, layer.map.seed, game.data.tierDistribution,
            game.hero, ref bonus, ref itemOnly);
        gen.initLegendayPool();
        return gen.legendItems.totalProba > 0 ? gen.createLegendaryItem(1) : null;
    }
}

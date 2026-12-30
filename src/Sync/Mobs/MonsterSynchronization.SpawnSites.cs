using System.Runtime.CompilerServices;
using dc.en.inter;
using dc.pr;
using ModCore.Utilities;
using NativeSpawn = dc.level.Mob;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Only the host keeps its native pack order. A replacement fixture is
    // outside Room.mobs, so remember the original ordinal for its callbacks.
    private static readonly ConditionalWeakTable<Level, Dictionary<(IntPtr, int), WorldSpawn>> ReplicaSites = new();
    private static readonly ConditionalWeakTable<Level, Dictionary<(IntPtr, int), WorldSpawn>> NativeSites = new();

    private readonly record struct Fixture(dc.Entity Entity, NativeSpawn Spawn, SpawnSite Site);

    // Rooms can overlap. getRoomAt may return the neighbour and report slot
    // zero for every member of a pack. Number the actual placement list once,
    // before any of the eggs hatch, and keep the gaps left by spent siblings.
    private static Dictionary<(IntPtr, int), WorldSpawn> IndexNativeSites(Level level)
    {
        var result = new Dictionary<(IntPtr, int), WorldSpawn>();
        var counts = new Dictionary<WorldSpawn, int>();
        var rooms = level.map.rooms;
        for (int i = 0; i < rooms.length; ++i)
        {
            if (rooms.getDyn(i) is not dc.level.Room { mobs: { } mobs }) continue;
            for (int j = 0; j < mobs.length; ++j)
            {
                if (mobs.getDyn(j) is not NativeSpawn spawn || !(spawn.inStone || spawn.inEgg)) continue;
                var cell = new WorldSpawn(spawn.inStone ? WorldSpawnKind.Statue : WorldSpawnKind.Egg,
                    spawn.cx, spawn.cy);
                int ordinal = counts.GetValueOrDefault(cell);
                if (result.TryAdd((spawn.HashlinkPointer, spawn.__uid), cell with { Ordinal = ordinal }))
                    counts[cell] = ordinal + 1;
            }
        }
        return result;
    }

    private static WorldSpawnKind? SiteCategory(Level level) => level.map?.id?.ToString() switch
    {
        "AncientTemple" when level.atManager != null => WorldSpawnKind.Statue,
        "StiltVillage" or "Swamp" => WorldSpawnKind.Egg,
        _ => null
    };

    private static Dictionary<WorldSpawn, Fixture>? PendingFixtures(Level level, WorldSpawnKind category)
    {
        var result = new Dictionary<WorldSpawn, Fixture>();
        var entities = level.entities;
        for (int i = 0; i < entities.length; ++i)
        {
            if (entities.getDyn(i) is not dc.Entity { destroyed: false } entity) continue;
            var spawn = entity switch
            {
                ATStatue { isReleased: false, lMob.inStone: true } stone => stone.lMob,
                WallEgg { mobData.inEgg: true } egg => egg.mobData,
                _ => null
            };
            if (spawn == null || spawn.boss || spawn.inShrine) continue;
            var cell = DescriptorCell(level, spawn);
            var kind = spawn.kind?.ToString() ?? "";
            if (cell.Kind != category || !SpawnSites.Accepts(category, kind) ||
                !result.TryAdd(cell, new(entity, spawn, new(cell, kind, spawn.elite,
                    spawn.outOfStoneInstantly, entity.cx, entity.cy))))
                return null; // Never apply a partial table to a scripted or ambiguous group.
        }
        return result;
    }

    private static void PublishSpawnSites(NetNode net, int generation)
    {
        foreach (var level in IndexedLayers)
        {
            if (SiteCategory(level) is not { } category) continue;
            int room = MobRoom(level);
            if (room < 0 || PendingFixtures(level, category) is not { } fixtures) continue;
            net.SendSpawnSites(new(generation, room, category, fixtures.Values.Select(f => f.Site).ToArray()));
        }
    }

    private static void RestoreReleasedSite(Level level, WorldSpawn cell, WorldVisit<dc.en.Mob> visit,
        NetNode.MobRegistryEntry entry)
    {
        // A reconnect can see a live enemy after its marker has been spent.
        // Only the live host registration may replace it. An outstanding
        // native statue animation still owns its future attach callback.
        if (visit.Actor != null || visit.Started || visit.DeathOnly || SiteCategory(level) != cell.Kind ||
            !ReplicaSites.TryGetValue(level, out _) ||
            !TrySplitStateTypeSignature(entry.Type, out var kind, out var runtime) ||
            kind != runtime || !SpawnSites.Accepts(cell.Kind, kind)) return;
        var entities = level.entities;
        for (int i = 0; i < entities.length; ++i)
        {
            var descriptor = entities.getDyn(i) switch
            {
                ATStatue { destroyed: false } stone => stone.lMob,
                WallEgg { destroyed: false } egg => egg.mobData,
                _ => null
            };
            if (descriptor != null && MatchesWorldDescriptor(level, cell, descriptor)) return;
        }
        if (TryCreateClientMobReplica(entry.NetId, entry.Type, entry.X, entry.Y) is not { } replica) return;
        visit.Actor = replica;
        ApplySpawnTraits(replica, entry);
    }

    private static void ConsumeSpawnSites(NetNode net)
    {
        if (!net.TryConsumeSpawnSites(out var plans)) return;
        try
        {
            foreach (var plan in plans)
            {
                if (plan.Generation != s_levelIdentityToken || LevelForMobRoom(plan.Room) is not { } level ||
                    SiteCategory(level) != plan.Category || ReplicaSites.TryGetValue(level, out _) ||
                    plan.Sites.Any(s => s.Cell.X >= level.map.wid || s.Cell.Y >= level.map.hei ||
                        s.X >= level.map.wid || s.Y >= level.map.hei) ||
                    PendingFixtures(level, plan.Category) is not { } pending) continue;
                AlignPendingFixtures(level, pending, plan.Sites);
            }
        }
        finally { NetNode.ReleaseConsumedList(plans); }
    }

    private static void AlignPendingFixtures(Level level, Dictionary<WorldSpawn, Fixture> pending, SpawnSite[] sites)
    {
        // This is a one-time, non-blocking correction during bootstrap. Leave
        // exact matches alone. Repeated tables must not resurrect spent sites.
        var assigned = ReplicaSites.GetOrCreateValue(level);
        var missing = new List<SpawnSite>();
        foreach (var site in sites)
        {
            if (pending.TryGetValue(site.Cell, out var local) && local.Site.Kind == site.Kind &&
                local.Site.X == site.X && local.Site.Y == site.Y)
            {
                local.Spawn.elite = site.Elite;
                local.Spawn.outOfStoneInstantly = site.Instant;
                pending.Remove(site.Cell);
                continue;
            }
            var visit = WorldVisitAt(level, site.Cell);
            if (!visit.Started && visit.Actor == null && visit.NetId == 0) missing.Add(site);
        }
        if (missing.Count == 0 && pending.Count == 0) return;

        // Reuse each local reward list at most once, preferring the same
        // monster and elite status. The host does not supply personal loot.
        var spare = pending.Values.Select(f => f.Spawn).ToList();
        foreach (var fixture in pending.Values)
        {
            if (fixture.Entity is WallEgg egg) egg.mobData = null!;
            fixture.Entity.destroy();
        }
        foreach (var site in missing)
        {
            var cell = site.Cell;
            int index = spare.FindIndex(m => m.elite == site.Elite && m.kind.ToString() == site.Kind);
            if (index < 0) index = spare.FindIndex(m => m.elite == site.Elite);
            if (index < 0 && spare.Count != 0) index = 0;
            var source = index < 0 ? null : spare[index];
            var desc = new NativeSpawn(site.Kind.AsHaxeString(), cell.X, cell.Y,
                source?.dmgTier ?? level.map.mobDmgTier, source?.lifeTier ?? level.map.mobLifeTier, site.Elite)
            {
                inStone = cell.Kind == WorldSpawnKind.Statue,
                inEgg = cell.Kind == WorldSpawnKind.Egg,
                outOfStoneInstantly = site.Instant
            };
            if (source != null)
            {
                spare.RemoveAt(index);
                desc.loots = source.loots;
                desc.flawlessLoots = source.flawlessLoots;
                desc.carriedInfection = source.carriedInfection;
            }
            assigned[(desc.HashlinkPointer, desc.__uid)] = cell;
            dc.Entity fixture = desc.inStone ? new ATStatue(level, cell.X, cell.Y, desc)
                : new WallEgg(level, cell.X, cell.Y, desc);
            // WallEgg rolls a wall mount near its pack's origin. Align that
            // separate position before initGfx constructs the attached veins.
            if (fixture.cx != site.X || fixture.cy != site.Y)
                fixture.setPosCase(site.X, site.Y, null, null);
            fixture.init();
        }
    }
}

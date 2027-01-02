using System.Runtime.CompilerServices;
using dc.en.inter;
using dc.en.inter.button;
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

    // The manager, hero and registry can have different managed wrappers
    // for the very same native floor. Keep the room key alive for this
    // generation only. Never match another instance just by map name.
    private static Level SiteLayer(Level level)
    {
        if (currentLevel is { } root && WorldSync.SameRuntimeObject(root, level)) return root;
        foreach (var indexed in IndexedLayers)
            if (WorldSync.SameRuntimeObject(indexed, level)) return indexed;
        return level;
    }

    // A fast host can finish all bootstrap sends while a guest still consumes
    // packets on the previous map. The mob registry alone cannot identify
    // statues that rolled a different monster or a different position there.
    private sealed class SiteRecovery
    {
        internal long NextCheck = Environment.TickCount64 + 350;
        internal long NextReply;
        internal int Attempts;
        internal long SwitchDeadline;
        internal double AlignedAt = -1;
    }
    private static readonly ConditionalWeakTable<Level, SiteRecovery> SiteRecoveries = new();

    private static void CheckSpawnSites(NetNode net)
    {
        if (currentLevel is not { } level || !net.HasRemote) return;
        var recovery = SiteRecoveries.GetOrCreateValue(level);
        long now = Environment.TickCount64;
        if (now < recovery.NextCheck) return;
        recovery.NextCheck = long.MaxValue;
        if (LevelForMobRoom(0) is not { } main) return;
        // A delayed load can also miss every MOBREG on a floor without
        // fixtures. Do not request anything for an empty or bound floor.
        bool missingRoster = s_initialSpawns is { Count: > 0 } && s_clientMobRooms.Count == 0;
        bool missingSites = SiteCategory(main) is { } category &&
            (!ReplicaSites.TryGetValue(SiteLayer(main), out _) || IndexedLayers.Any(other =>
                SiteCategory(other) == category && !ReplicaSites.TryGetValue(SiteLayer(other), out _)));
        if ((!missingRoster && !missingSites) || recovery.Attempts >= 5) return;
        recovery.NextCheck = now + (recovery.Attempts++ < 3 ? 1100 : 10000);
        net.SendWorldSpawn(new(s_levelIdentityToken, new(WorldSpawnKind.RequestSites, 0, 0)));
    }

    private static void AnswerSpawnSites(NetNode net, Level level, int generation)
    {
        if (!net.IsHost || level.isSubLevel) return;
        var recovery = SiteRecoveries.GetOrCreateValue(level);
        long now = Environment.TickCount64;
        if (now < recovery.NextReply) return;
        recovery.NextReply = now + 800;
        if (SiteCategory(level) != null) PublishSpawnSites(net, generation);
        // The guest may also have missed the entire initial registry. Use
        // the normal ordered flush once for live actors, then their health.
        lock (Sync)
        {
            s_hostMobRegistryResendsRemaining = Math.Max(1, s_hostMobRegistryResendsRemaining);
            s_lastHostMobRegistrySendFrame = -99999.0;
            // One flush visits only part of a large floor. Cover the whole
            // roster once, with the same per-frame cap as a normal load.
            int passes = (trackedMobs.Count + HostPriorityResyncCatchUpBudgetPerFlush - 1) /
                         HostPriorityResyncCatchUpBudgetPerFlush;
            s_hostAuthoritativeBootstrapResyncsRemaining = Math.Max(s_hostAuthoritativeBootstrapResyncsRemaining,
                Math.Min(HostAuthoritativeBootstrapResyncCount, passes));
            s_lastHostAuthoritativeFullResyncFrame = -99999.0;
        }
    }

    private static void ReceiveTempleSwitch(NetNode net, Level level, WorldSpawn cell)
    {
        if (net.IsHost || level.isSubLevel || level.atManager is not { isOpened: false } ||
            SiteCategory(level) != WorldSpawnKind.Statue || level.game?.hero is not { } hero) return;
        var entities = level.entities;
        for (int i = 0; i < entities.length; ++i)
        {
            if (entities.getDyn(i) is not ATSwitch { destroyed: false } button ||
                button.cx != cell.X || button.cy != cell.Y || button.isActivated()) continue;
            button.setActivated();
            button.onActivationSuccess(hero);
            InheritTempleSwitch(hero._level);
            return;
        }
    }

    private static void WaitForTempleSites(Hook_AncientTempleManager.orig_updateState orig, AncientTempleManager manager)
    {
        // updateState traverses the class list and immediately spawns every
        // instant statue. Let the native switch latch, but wait for the host
        // layout and disposal of obsolete fixtures before running that loop.
        var level = manager.lvl;
        if (WorldSession is { IsHost: false } && !manager.isOpened && level is { isSubLevel: false } &&
            SiteCategory(level) == WorldSpawnKind.Statue && TempleUnlocked(level))
        {
            level = SiteLayer(level);
            var recovery = SiteRecoveries.GetOrCreateValue(level);
            if (recovery.SwitchDeadline == 0)
            {
                recovery.SwitchDeadline = Environment.TickCount64 + 5000;
                if (!ReplicaSites.TryGetValue(level, out _))
                {
                    recovery.Attempts = 0;
                    recovery.NextCheck = 0;
                }
            }
            if (!TempleReady(level, recovery)) return;
            recovery.SwitchDeadline = 0;
        }
        orig(manager);
    }

    // An unknown layout or a missing reply must never lock the native
    // switch. Fall back to the game's own layout after bounded retries.
    private static bool TempleReady(Level level, SiteRecovery recovery) =>
        Environment.TickCount64 >= recovery.SwitchDeadline ||
        (ReplicaSites.TryGetValue(level, out _) && GetCurrentFrame(null) > recovery.AlignedAt);

    private static void ResumeTempleSwitch()
    {
        if (currentLevel?.atManager == null || LevelForMobRoom(0) is not { atManager: { } manager } main) return;
        main = SiteLayer(main);
        if (!SiteRecoveries.TryGetValue(main, out var recovery) || recovery.SwitchDeadline == 0 ||
            !TempleReady(main, recovery)) return;
        if (!manager.isOpened && TempleUnlocked(main)) manager.updateState();
        else recovery.SwitchDeadline = 0;
    }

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
            if (room < 0) continue;
            if (PendingFixtures(level, category) is { } fixtures)
                net.SendSpawnSites(new(generation, room, category, fixtures.Values.Select(f => f.Site).ToArray()));
            if (category != WorldSpawnKind.Statue || room != 0) continue;
            var entities = level.entities;
            for (int i = 0; i < entities.length; ++i)
                if (entities.getDyn(i) is ATSwitch { destroyed: false } button && button.isActivated())
                    net.SendWorldSpawn(new(generation, new(WorldSpawnKind.TempleSwitch, button.cx, button.cy)));
        }
    }

    private static void RestoreReleasedSite(Level level, WorldSpawn cell, WorldVisit<dc.en.Mob> visit,
        NetNode.MobRegistryEntry entry)
    {
        // A reconnect can see a live enemy after its marker has been spent.
        // Only the live host registration may replace it. An outstanding
        // native statue animation still owns its future attach callback.
        if (visit.Actor != null || visit.Started || visit.DeathOnly || SiteCategory(level) != cell.Kind ||
            !ReplicaSites.TryGetValue(SiteLayer(level), out _) ||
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
                    SiteCategory(level) != plan.Category || ReplicaSites.TryGetValue(SiteLayer(level), out _) ||
                    plan.Sites.Any(s => s.Cell.X >= level.map.wid || s.Cell.Y >= level.map.hei ||
                        s.X >= level.map.wid || s.Y >= level.map.hei) ||
                    PendingFixtures(level, plan.Category) is not { } pending) continue;
                AlignPendingFixtures(SiteLayer(level), pending, plan.Sites);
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
        if (!level.isSubLevel && level.atManager != null)
            SiteRecoveries.GetOrCreateValue(level).AlignedAt = GetCurrentFrame(null);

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

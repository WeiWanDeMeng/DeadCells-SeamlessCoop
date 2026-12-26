using dc.en;
using dc.pr;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The native map id and generation are shared by the main floor and its ZDoors.
    // NetIds remain session-unique. Keep their room even while a replica is dormant.
    private static readonly Dictionary<int, int> s_clientMobRooms = new();
    private static readonly Dictionary<Level, int> s_subLevelRooms = new(ReferenceEqualityComparer.Instance);

    internal static int MobRoom(Level? level)
    {
        if (level == null) return -1;
        if (!level.isSubLevel) return 0;
        if (s_subLevelRooms.TryGetValue(level, out int token)) return token;

        var id = level.map?.id?.ToString();
        if (string.IsNullOrEmpty(id)) return -1;
        token = WorldSync.Instance?.ComputeLevelBranchToken(level, id) ?? -1;
        // Do not cache an incomplete doorway graph during level generation.
        if (token is > 0 and <= 0x40000000)
            s_subLevelRooms[level] = token;
        return token;
    }

    // Native construction registers the entities of several layers before
    // the first entitiesPostCreate commits the common generation. None of
    // those deferred registrations will run again when a ZDoor is used.
    private static readonly HashSet<Level> IndexedLayers = new(ReferenceEqualityComparer.Instance);

    internal static void RestoreCastleRegistry(Level active, int[]? bindings)
    {
        if (bindings is not { Length: > 0 } || !IsHostAuthorityForNetIds())
        {
            RebuildCastle(active);
            return;
        }
        lock (Sync)
        {
            _restoringIds = UnpackBindings(bindings);
            nextRuntimeSyncId = Math.Max(nextRuntimeSyncId, bindings[0]);
            try { RebuildCastle(active); }
            finally { _restoringIds = null; }
        }
    }

    private static void RebuildCastle(Level active)
    {
        var root = active;
        if (active.isSubLevel && active.game?.subLevels is { } layers)
            for (int i = 0; i < layers.length; i++)
                if (layers.getDyn(i) is Level { isSubLevel: false } main)
                {
                    root = main;
                    break;
                }
        if (!RebuildMobArray(root)) return;
        lock (Sync)
        {
            IndexFloorLayers(root);
            if (!IsHostAuthorityForNetIds()) return;
            // The native checkpoint already contains multiplayer health.
            // Register those values before processing the queued spawns.
            int players = 1 + NetNode.ConnectedClientCount;
            foreach (var mob in trackedMobs)
                Bosses.BossHpScaling.RememberPool(mob, Bosses.BossSyncHelpers.GetHpMultiplierForMob(mob, players));
        }
    }

    private static void IndexFloorLayers(Level active)
    {
        var layers = active.game?.subLevels;
        if (layers == null) return;
        for (int i = 0; i < layers.length; i++)
        {
            if (layers.getDyn(i) is not Level layer || IndexedLayers.Contains(layer) ||
                !DoesLevelMatchCurrentIdentityLocked(layer) || layer.entities is not { } entities ||
                entities.length == 0) continue;
            for (int j = 0; j < entities.length; j++)
            {
                if (entities.getDyn(j) is not Mob mob || !IsSyncMob(mob) ||
                    FindTrackedMobIndexLocked(mob) >= 0) continue;
                // TryGetMobSyncId allocates the authoritative id and queues
                // scaling on the host. Clients retain the native spawn to bind.
                if (IsHostAuthorityForNetIds()) TryGetMobSyncId(mob, out _);
                else AddTrackedMobLocked(mob);
            }
            IndexedLayers.Add(layer);
        }
    }

    private static Level? ClientReplicaLevelLocked(int netId) =>
        s_clientMobRooms.TryGetValue(netId, out var room) ? LevelForMobRoom(room) : null;

    internal static Level? LevelForMobRoom(int room)
    {
        if (currentLevel == null || room < 0) return null;
        if (MobRoom(currentLevel) == room)
            return currentLevel;

        var levels = currentLevel.game?.subLevels;
        if (levels != null)
            for (var i = 0; i < levels.length; i++)
                if (levels.getDyn(i) is Level layer && DoesLevelMatchCurrentIdentityLocked(layer) &&
                    MobRoom(layer) == room)
                    return layer;
        return null;
    }

    private static bool HasRegisteredRoomLocked(int id, Mob mob) =>
        s_clientMobRooms.TryGetValue(id, out var room) && room == MobRoom(mob._level);

    private static bool IsInHeroRoom(Mob mob) =>
        WorldSync.me?._level is { } here && WorldSync.SameRuntimeObject(mob._level, here);
}

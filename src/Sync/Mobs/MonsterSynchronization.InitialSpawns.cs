using dc.en;
using dc.pr;
using SeamlessCoop.Mobs.Bosses;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Freeze the generated population once, before the first MOBREG. Later
    // summons, shrine waves and scripted spawns must keep waiting for their
    // own ids, even if a complete registry from an earlier frame arrives.
    private static HashSet<Mob>? s_initialSpawns;

    // MobsGen can roll different wandering elites on the same layout (including
    // mutations that add an elite). Only tag those from ordinary level placement.
    // A scripted guardian, egg or shrine has its own trigger and lifetime.
    // A native actor can outlive its managed proxy between attachMob and
    // IndexFloorLayers (notably inside inactive sublevels). Do not key this
    // by the short-lived wrapper or keep the whole old level alive.
    private static readonly HashSet<(IntPtr Address, int Uid)> RoamingElites = new();

    private static void RememberRoamingElite(Level level, dc.level.Mob spawn, Mob actor)
    {
        if (spawn is not { elite: true, boss: false, disableEliteSkill: false,
                inShrine: false, inStone: false, inEgg: false } ||
            CastleRooms.Any(f => f.Owns(actor)) ||
            level.map?.getRoomAt(spawn.cx, spawn.cy) is not { } room ||
            EliteEntrance.IsScriptedSeal(room.tplName?.ToString(), "")) return;
        RoamingElites.Add((actor.HashlinkPointer, actor.__uid));
    }

    private static bool IsInitialElite(Mob mob) =>
        mob.elite && s_initialSpawns?.Contains(mob) == true;

    private static bool IsInitialRoamingElite(Mob mob) =>
        IsInitialElite(mob) && RoamingElites.Contains((mob.HashlinkPointer, mob.__uid));

    private static void CaptureInitialSpawnsLocked()
    {
        if (s_initialSpawns != null || !IsClient(LobbySession.NetRef)) return;
        s_initialSpawns = new(s_unboundSpawnPositions.Keys, ReferenceEqualityComparer.Instance);
    }

    private static void ReconcileInitialSpawns(List<NetNode.MobRegistryEntry> entries)
    {
        List<Mob>? surplus = null;
        lock (Sync)
        {
            if (s_initialSpawns is not { Count: > 0 } initial) return;
            // A consume pass can contain several packets, including small
            // additions and death records. Only use a whole current snapshot.
            int start = entries.FindLastIndex(e => e.FullCount > 0 && e.Generation == s_levelIdentityToken);
            if (start < 0 || entries[start].FullCount > entries.Count - start) return;
            initial.RemoveWhere(m => !s_unboundSpawnPositions.ContainsKey(m) || m.destroyed);
            if (initial.Count == 0) return;

            var covered = new HashSet<int>();
            var unresolved = new HashSet<int>();
            int end = start + entries[start].FullCount;
            for (int i = start; i < end; i++)
            {
                var entry = entries[i];
                if (entry.Generation != s_levelIdentityToken) return;
                if (entry.RequiresReplica || entry.Type.StartsWith('!') ||
                    entry.Type.StartsWith(ShrineCell.Marker, StringComparison.Ordinal) ||
                    s_clientMobLifecycle.IsDead(entry.Generation, entry.NetId)) continue;
                if (!IdToMob.TryGetValue(entry.NetId, out var actor) || actor.destroyed ||
                    !MappingOwnsSyncIdLocked(actor, entry.NetId) || MobRoom(actor._level) != entry.Room ||
                    !DoesMobMatchStateType(actor, entry.Type))
                    unresolved.Add(entry.Room);
                else
                    covered.Add(entry.Room);
            }
            covered.ExceptWith(unresolved);
            foreach (var mob in initial)
            {
                if (mob.life <= 0 || (mob.elite && !IsInitialRoamingElite(mob)) ||
                    mob.parent is Mob || !IsStateRebindCandidateLocked(mob) ||
                    !covered.Contains(MobRoom(mob._level)) || !IsMobHostileToPlayers(mob) ||
                    BossSyncHelpers.IsBossMob(mob) || IsBossOwnedTransientPart(mob) ||
                    IsPendingReplicaDeath(mob) || TryGetMobSyncId(mob, out _)) continue;
                (surplus ??= new()).Add(mob);
            }
            initial.RemoveWhere(m => covered.Contains(MobRoom(m._level)));
        }
        if (surplus == null) return;

        // Native destroy unregisters the local object. No onDie, rewards,
        // kill counters or network death for a mob that never had a host id.
        int elites = 0;
        foreach (var mob in surplus)
        {
            if (mob.destroyed || TryGetMobSyncId(mob, out _)) continue;
            if (mob.elite) elites++;
            mob.set_targetable(false);
            mob.destroy();
        }
        Log.Information("[MobSync] removed unmatched initial enemies level={Level} count={Count} roamingElites={Elites}",
            GetLevelTraceIdSafe(currentLevel), surplus.Count, elites);
    }
}

using System;
using System.Collections.Generic;
using dc.en;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly EarlyMobDeaths<Mob> s_earlyMobDeaths = new();

    private static void RememberUnboundSpawnLocked(Mob mob)
    {
        try
        {
            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            if (double.IsFinite(x) && double.IsFinite(y))
                s_unboundSpawnPositions.TryAdd(mob, (x, y));
        }
        catch
        {
            // First contact may precede native position initialization. No
            // evidence is safer than guessing a position for an orphan death.
        }
    }

    private static bool IsUnboundDeathCandidateLocked(Mob mob, string type)
    {
        if (MobToId.ContainsKey(mob) || s_mobSyncAliases.TryGetValue(mob, out _) ||
            !s_unboundSpawnPositions.ContainsKey(mob) || !IsStateRebindCandidateLocked(mob) ||
            IsPendingReplicaDeath(mob) || BossSyncHelpers.IsBossMob(mob))
            return false;

        var signature = BuildMobStateTypeSignature(mob);
        return signature == type || (!type.Contains('|') && signature == $"{type}|{type}");
    }

    private static void CaptureEarlyMobDeathLocked(NetNode.MobDie die)
    {
        // Keep only actors that existed when MOBDIE arrived. A fresh spawn at
        // the same coordinates after this frame must never inherit an old kill.
        var candidates = new List<EarlyMobDeaths<Mob>.Candidate>();
        foreach (var (mob, pos) in s_unboundSpawnPositions)
            if (IsUnboundDeathCandidateLocked(mob, die.Type))
                candidates.Add(new(mob, pos.X, pos.Y, MobRoom(mob._level), IsInitialElite(mob)));

        s_earlyMobDeaths.Confirm(die, candidates, Environment.TickCount64);
    }

    private static void ResolveEarlyMobDeathsLocked()
    {
        s_earlyMobDeaths.Resolve(s_levelIdentityToken, Environment.TickCount64, static mob => MobToId.ContainsKey(mob),
            static (id, mob, type) =>
            {
                if (IdToMob.ContainsKey(id) || !s_clientMobLifecycle.IsDead(s_levelIdentityToken, id) ||
                    !IsUnboundDeathCandidateLocked(mob, type))
                    return;

                // At this point both pieces of evidence agree. Reserve the
                // confirmed actor while sleeping or waiting for native onDie.
                TryRebindTrackedMobSyncIdLocked(mob, id);
                if (MappingOwnsSyncIdLocked(mob, id))
                    QueueReplicaDeath(mob, id);
            });
    }
}

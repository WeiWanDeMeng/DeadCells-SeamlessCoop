using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.pr;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly ConditionalWeakTable<EliteShrine, ShrineVisit> s_shrineVisits = new();
    private static readonly ConditionalWeakTable<Mob, ShrineCell> s_shrineOrigins = new();
    private static readonly List<EliteShrine> s_armingShrines = new();
    [ThreadStatic] private static EliteShrine? s_confirmedShrine;
    [ThreadStatic] private static Mob? s_attachedElite;

    private static void InstallShrineHooks()
    {
        Hook_EliteShrine.trigger += (orig, shrine, by) =>
        {
            var net = LobbySession.NetRef;
            if (net is not { IsAlive: true } || shrine.lMob is not { inShrine: true, boss: false } spawn)
            {
                orig(shrine, by);
                return;
            }
            if (shrine.used || shrine.destroyed) return;
            var visit = s_shrineVisits.GetOrCreateValue(shrine);
            var request = !net.IsHost && !WorldSync.SameRuntimeObject(shrine, s_confirmedShrine);
            // fixedUpdate checks distance and line-of-sight again every tick.
            if (request && !visit.RequestDue(Environment.TickCount64)) return;
            var pulse = new ShrinePulse(ComputeLevelIdentityToken(shrine._level), new(spawn.cx, spawn.cy), false, MobRoom(shrine._level));
            if (request)
            {
                net.SendShrine(pulse);
                return;
            }

            // An off-screen shrine must keep ticking for the 1.6 s animation
            // even if only a guest is still in sight of it.
            visit.RestoreCulling = !shrine.isAlwaysUpdated;
            shrine.isAlwaysUpdated = true;
            orig(shrine, by);
            if (net.IsHost && shrine.used)
            {
                s_armingShrines.Add(shrine);
                net.SendShrine(pulse);
            }
        };

        Hook_EliteShrine.onCooldownEnd += (orig, shrine, key, sub) =>
        {
            if (key?.ToString() == "spawn" && shrine.lMob is { inShrine: true, boss: false })
            {
                s_shrineVisits.TryGetValue(shrine, out var visit);
                if (visit is { RestoreCulling: true })
                {
                    shrine.isAlwaysUpdated = false;
                    visit.RestoreCulling = false;
                }
                // The client's local timer is only for the visual effect. Its
                // real spawn comes from the corresponding MOBREG, in either order.
                if (IsClient(LobbySession.NetRef))
                {
                    if (!WorldSync.SameRuntimeObject(shrine, s_confirmedShrine)) return;
                }
                // This also guards the last client callback if a disconnect
                // happens between the host's registration and the local timer.
                else if (visit != null && !visit.TryAttach(false)) return;
            }
            orig(shrine, key!, sub);
        };

        Hook_Level.attachMob += (orig, level, spawn) =>
        {
            var mob = orig(level, spawn);
            if (mob != null && spawn is { inShrine: true, boss: false })
            {
                if (IsHost(LobbySession.NetRef))
                {
                    EnsureMobTracked(mob);
                    lock (Sync) s_shrineOrigins.AddOrUpdate(CanonicalSpawnLocked(mob), new(spawn.cx, spawn.cy));
                }
                else if (s_confirmedShrine != null &&
                         WorldSync.SameRuntimeObject(spawn, s_confirmedShrine.lMob))
                    s_attachedElite = mob;
            }
            return mob!;
        };
    }

    private static EliteShrine? FindShrine(int room, ShrineCell cell)
    {
        var entities = LevelForMobRoom(room)?.entities;
        if (entities == null) return null;
        for (int i = 0, n = entities.length; i < n; i++)
            if (entities.getDyn(i) is EliteShrine { destroyed: false,
                    lMob: { inShrine: true, boss: false } spawn } shrine &&
                spawn.cx == cell.X && spawn.cy == cell.Y) return shrine;
        return null;
    }

    private static void MarkShrineSpent(EliteShrine shrine)
    {
        if (shrine.used) return;
        shrine.used = true;
        shrine.removeAllLights(false);
        shrine.sprAdd?.remove();
        shrine.glowAdd?.remove();
        shrine.sprAdd = shrine.glowAdd = null!;
    }

    private static void ConsumeIncomingShrines(NetNode net)
    {
        // isAlwaysUpdated bypasses culling, but does not advance the cooldown
        // of an entire paused layer. Tick the same native timer only while away.
        if (net.IsHost && WorldSync.me?._level is { } here && !here.game.paused)
        {
            for (int i = s_armingShrines.Count - 1; i >= 0; i--)
            {
                var shrine = s_armingShrines[i];
                if (shrine.destroyed || !s_shrineVisits.TryGetValue(shrine, out var visit) ||
                    visit.Attached || shrine.cd == null || !DoesLevelMatchCurrentIdentityLocked(shrine._level))
                    s_armingShrines.RemoveAt(i);
                else if (!WorldSync.SameRuntimeObject(shrine._level, here))
                    shrine.cd.update(here.game.tmod);
            }
        }
        if (!net.TryConsumeShrines(out var pulses)) return;
        try
        {
            if (!TryGetCurrentLevelIdentityToken(out var generation)) return;
            foreach (var pulse in pulses)
            {
                if (pulse.Generation != generation || FindShrine(pulse.Room, pulse.Cell) is not { } shrine) continue;
                if (shrine.used)
                {
                    // Also settles late joiners walking up to a cleared shrine.
                    if (net.IsHost) net.SendShrine(pulse with { Spent = true });
                    continue;
                }
                if (pulse.Spent || (!net.IsHost && (!shrine.isOnScreen ||
                    !WorldSync.SameRuntimeObject(shrine._level, WorldSync.me?._level))))
                {
                    MarkShrineSpent(shrine);
                    continue;
                }
                if (shrine._level.game?.hero is not { } hero ||
                    shrine.sprAdd == null || shrine.glowAdd == null) continue;
                s_confirmedShrine = shrine;
                try { shrine.trigger(hero); }
                finally { s_confirmedShrine = null; }
            }
        }
        finally { NetNode.ReleaseConsumedList(pulses); }
    }

    private static bool HandleShrineRegistrationLocked(ref NetNode.MobRegistryEntry entry, bool dead)
    {
        if (!ShrineCell.TryRead(entry.Type, out var cell, out var type)) return true;
        entry = new(entry.NetId, entry.Generation, type, entry.X, entry.Y, entry.SummonerId, entry.Elite, entry.HostSpawn, entry.Room);
        if (IdToMob.ContainsKey(entry.NetId)) return true;
        if (FindShrine(entry.Room, cell) is not { } shrine) return dead;
        MarkShrineSpent(shrine);
        if (dead) return true;
        var visit = s_shrineVisits.GetOrCreateValue(shrine);
        if (visit.Attached) return true;

        // Random shrines choose their monster from the local placement RNG.
        // The cell can agree while the species differs. Keep the local rune,
        // item and tier data but feed the host's kind into native attachMob.
        var spawn = shrine.lMob;
        if (!spawn.disableEliteSkill && TrySplitStateTypeSignature(type, out var kind, out _) &&
            kind.Length != 0 && spawn.kind?.ToString() != kind)
        {
            var key = kind.AsHaxeString();
            if (!dc.Data.Class.mob.byId.exists(key)) return true;
            spawn.kind = key;
        }
        if (!visit.TryAttach(dead)) return true;

        // Replay the native attach exactly once. Its map descriptor provides
        // elite stats, skills and local rune/key drops that a generic copy lacks.
        s_confirmedShrine = shrine;
        try
        {
            shrine.onCooldownEnd("spawn".AsHaxeString(), 0);
            if (s_attachedElite is not { destroyed: false } mob) return false;
            TryLockClientMobAiAuthority(mob);
            TryRebindTrackedMobSyncIdLocked(mob, entry.NetId);
            s_registryBindReservedScratch.Add(mob);
            return true;
        }
        finally
        {
            s_attachedElite = null;
            s_confirmedShrine = null;
        }
    }
}

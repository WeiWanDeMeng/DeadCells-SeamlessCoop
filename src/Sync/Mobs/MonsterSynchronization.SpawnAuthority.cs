using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A sidekick is registered before addSideKick assigns the hero team.
    // The camera's crows and a purchase-triggered mimic also have local owners:
    // a generic replica has neither the manager nor the purchased equipment.
    private static bool IsLocalEncounter(Mob mob) =>
        mob is dc.en.pet.PetMob or dc.en.pet.AdeleScytheGhost or Decoy or
            S_HeroWorm or S_HeroChicken or FlyingCrow or ShopMimic or MariaCat || IsPersonalWorldSpawn(mob);

    private sealed record HostSpawn(Mob? Owner);
    private static readonly ConditionalWeakTable<Mob, HostSpawn> s_hostSummons = new();

    private static Mob CanonicalSpawnLocked(Mob actor)
    {
        int index = FindTrackedMobIndexLocked(actor);
        return index >= 0 ? trackedMobs[index] : actor;
    }

    private static void MarkHostSummon(Mob child, Mob? summoner = null)
    {
        if (!IsHost(LobbySession.NetRef) || child.destroyed || IsLocalEncounter(child)) return;
        if (summoner is { destroyed: false } && WorldSync.SameRuntimeObject(summoner._level, child._level))
            EnsureMobTracked(summoner);
        EnsureMobTracked(child);
        lock (Sync)
        {
            s_hostSummons.AddOrUpdate(CanonicalSpawnLocked(child),
                new(summoner == null ? null : CanonicalSpawnLocked(summoner)));
        }
    }

    private static void ApplySpawnTraits(Mob mob, NetNode.MobRegistryEntry entry)
    {
        if (!entry.Elite || mob.elite || mob.destroyed || mob.life <= 0 ||
            BossSyncHelpers.IsBossMob(mob) || IsPendingReplicaDeath(mob)) return;
        // Keep the host's elite variant without rolling a second local special.
        // setElite can reinitialize HP when the registry trails a snapshot.
        mob.setElite(true);
        if (clientMobHealth.TryGetValue(mob, out var hp))
            ApplyAuthoritativeLifeState(mob, hp.Life, hp.MaxLife);
    }

    // Native replacement, timer expiry and encounter cleanup can go straight
    // to destroy, skipping onDie. Do not infer removal from time or visibility.
    // Wait until the next flush so a real death in the same call wins.
    private static readonly Dictionary<int, int> s_hostRemovals = new();

    private static void CaptureHostRemoval(Hook_Mob.orig_destroy orig, Mob mob)
    {
        var net = LobbySession.NetRef;
        int id = 0, generation = 0;
        if (net is { IsAlive: true, IsHost: true, HasRemote: true } &&
            !mob.destroyed && !mob.onDieDone && !IsSyncQuiescedForTransition() &&
            !IsLocalEncounter(mob) && !BossSyncHelpers.IsBossMob(mob) && !IsBossOwnedTransientPart(mob))
        {
            lock (Sync)
            {
                if (IsLevelIdentityReadyLocked(mob._level) && MobToId.TryGetValue(CanonicalSpawnLocked(mob), out id))
                    generation = s_levelIdentityToken;
            }
        }

        orig(mob);
        if (generation <= 0 || id <= 0 || !mob.destroyed || !ReferenceEquals(net, LobbySession.NetRef)) return;
        lock (Sync)
        {
            if (generation == s_levelIdentityToken && !RetiredHostMobs.ContainsKey(id))
                s_hostRemovals[id] = generation;
        }
    }

    private static void FlushHostRemovals(NetNode net)
    {
        List<int>? send = null;
        int generation;
        lock (Sync)
        {
            if (s_hostRemovals.Count == 0) return;
            generation = s_levelIdentityToken;
            foreach (var (id, level) in s_hostRemovals)
            {
                if (level != generation || RetiredHostMobs.ContainsKey(id) ||
                    (IdToMob.TryGetValue(id, out var actor) && !actor.destroyed)) continue;
                (send ??= new()).Add(id);
            }
            s_hostRemovals.Clear();
        }
        if (send != null)
            foreach (var id in send) net.SendMobDie(id, 0, 0, generation, despawn: true);
    }

    private static void ApplyHostRemovalLocked(NetNode.MobDie removal)
    {
        // Only the exact authoritative ID may be retired. Never look up by
        // position: a newly promoted elite can occupy its predecessor's cell.
        if (!IdToMob.TryGetValue(removal.MobIndex, out var actor) || actor.destroyed)
        {
            s_clientMobLifecycle.MarkDead(removal.Generation, removal.MobIndex);
            return;
        }
        if (!MappingOwnsSyncIdLocked(actor, removal.MobIndex) || BossSyncHelpers.IsBossMob(actor) ||
            IsLocalEncounter(actor) || OwnsOutro(actor)) return;
        s_clientMobLifecycle.MarkDead(removal.Generation, removal.MobIndex);
        actor.set_targetable(false);
        actor.destroy();
        RemoveTrackedMobLocked(actor, "host_despawn");
    }
}

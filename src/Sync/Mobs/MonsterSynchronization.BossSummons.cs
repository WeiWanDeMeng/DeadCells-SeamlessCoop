using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.skill;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// Multiple allies can land on one tile, and neither position nor type identifies
// a particular wave. Only keep state for the actual live native references.
internal sealed class BossSummonState<T> where T : class
{
    private readonly ConditionalWeakTable<T, T> _owners = new();
    private readonly ConditionalWeakTable<T, StrongBox<int>> _waiting = new();

    internal bool Attach(T child, T owner) =>
        !ReferenceEquals(child, owner) && _owners.TryAdd(child, owner);

    internal void BeginWave(T boss, int phase) => _waiting.AddOrUpdate(boss, new(phase));

    internal bool EndWave(T boss, int hostPhase) =>
        _waiting.TryGetValue(boss, out var phase) && hostPhase > phase.Value && _waiting.Remove(boss);
}

public partial class MobsSynchronization
{
    private static readonly BossSummonState<Mob> BossSummons = new();
    [ThreadStatic] private static KingsHand? CompletingHandWave;

    private static Mob? GetClientBossReplica(Mob boss)
    {
        if (LobbySession.NetRef is not { IsHost: false, IsAlive: true, HasRemote: true } ||
            boss.destroyed || boss.life <= 0 || IsSyncQuiescedForTransition()) return null;
        // A new proxy may refer to the same live boss after a phase transition.
        // Only the registered reference receives snapshots and owns the summon wave.
        lock (Sync)
        {
            return IsLevelIdentityReadyLocked(boss._level) && TryGetMobSyncId(boss, out int id) &&
                   IdToMob.TryGetValue(id, out var replica) && WorldSync.SameRuntimeObject(boss, replica)
                ? replica : null;
        }
    }

    private static void InstallBossSummonHooks()
    {
        Hook_KingsHand.createAllies += (orig, boss) =>
        {
            // Only the host rolls the wave. The platform and phase timers
            // belong to the caller, outside this callback.
            if (GetClientBossReplica(boss) is { } replica) BossSummons.BeginWave(replica, boss.combatPhase);
            else orig(boss);
        };
        Hook_KingsHand.onElitesDone += (orig, boss) =>
        {
            // Vanilla counts the live elites in this room. While MOBREG is
            // in flight the guest may count zero before a single add arrives.
            if (WorldSync.SameRuntimeObject(CompletingHandWave, boss) || GetClientBossReplica(boss) == null)
                orig(boss);
        };
        Hook_KingsHand.createAlly += (orig, boss, kind, point, elite) =>
        {
            var child = orig(boss, kind, point, elite);
            if (child != null) MarkHostSummon(child, boss);
            return child!;
        };
        Hook_GardenerBoss.createMushMob += (orig, boss) =>
        {
            if (GetClientBossReplica(boss) != null) return;
            int start = boss.mobs?.length ?? 0;
            orig(boss);
            if (boss.mobs?.length > start &&
                boss.mobs.getDyn(start) is Mob child)
                MarkHostSummon(child, boss);
        };
        Hook_GardenerBoss.initMushroom += (orig, boss, x) =>
        {
            // A landing seed or a hoe can create a floor mushroom OR a
            // Boss Rush Spiker. Let just one side choose between the two.
            if (GetClientBossReplica(boss) != null) return;
            int start = boss.mobs?.length ?? 0;
            int first = boss.mushes?.length ?? 0;
            orig(boss, x);
            if (boss.mobs?.length > start && boss.mobs.getDyn(start) is Spiker child)
                MarkHostSummon(child, boss);
            else if (WorldSession is { IsHost: true } && boss.mushes?.length > first &&
                     boss.mushes.getDyn(first) is dc.en.mob.boss.gardener.Mushroom floor)
                PublishFloorMushroom(boss, floor);
        };
        Hook_DookuBeast.createAlly += (orig, boss, x, y, kind, elite) =>
        {
            // callMobsEnd drops the return value for the random ground wave.
            // Skip the local roll's actor and its delayed wake-up callbacks.
            bool guest = GetClientBossReplica(boss) != null;
            if (guest && kind?.ToString() is "BoneThrower" or "Merman" or "HauntedArmor" or "LancerPurple" or "Werewolf")
                return null!;

            // The Harpy branch still reads the actor's bounds for the off-screen
            // warning. Native destroy queues disposal until after the callback.
            var child = orig(boss, x, y, kind, elite);
            if (child != null)
            {
                if (guest) IgnoreLocalSpawn(child);
                else MarkHostSummon(child, boss);
            }
            return child!;
        };
        Hook_OldSkill.execute += CaptureHandShockers;
    }

    internal static void CompleteHandWave(KingsHand boss, int hostPhase)
    {
        if (GetClientBossReplica(boss) is not { } replica || !BossSummons.EndWave(replica, hostPhase)) return;

        // The host killed the last elite or its wave timed out. Preserve the
        // native floor removal, stomp and cooldown. The enclosing state update
        // writes the host's combatPhase immediately after this callback.
        var previous = CompletingHandWave;
        CompletingHandWave = boss;
        try { boss.onElitesDone(); }
        finally { CompletingHandWave = previous; }
    }

    private static void CaptureHandShockers(Hook_OldSkill.orig_execute orig, OldSkill skill, double? ratio)
    {
        // The altered Hand directly constructs Shockers instead of arena
        // bombs. Inspect only actors appended during this specific callback.
        if (skill?.owner is not KingsHand boss || skill.id?.ToString() != "castMegaBomb" ||
            boss._level?.entities is not { } entities ||
            (!IsHost(LobbySession.NetRef) && GetClientBossReplica(boss) == null))
        {
            orig(skill, ratio);
            return;
        }
        int start = entities.length;
        orig(skill, ratio);
        for (int i = start, end = entities.length; i < end; i++)
        {
            if (entities.getDyn(i) is not Shocker child) continue;
            if (!IgnoreLocalSpawn(child)) MarkHostSummon(child, boss);
        }
    }

    private static void LinkBossSummonLocked(Mob child, Mob parent)
    {
        // Restore local visuals and native phase-cleanup lists once. Never
        // invoke the boss's spawn callback while applying a registry entry.
        switch (parent)
        {
            case GardenerBoss gardener when child is ThrowableMushroom or Pitcher or Spiker:
                if (gardener.mobs == null || !BossSummons.Attach(child, parent)) return;
                if (child is ThrowableMushroom mushroom)
                {
                    mushroom.fromBoss = true;
                    mushroom.gardener = gardener;
                }
                gardener.mobs.push(child);
                break;
            case KingsHand when child is Shocker:
                if (BossSummons.Attach(child, parent)) child.gravity *= 0.5;
                break;
            case DookuBeast when child is BoneThrower or Merman or HauntedArmor or LancerPurple or Werewolf or Harpy:
                if (!BossSummons.Attach(child, parent)) return;
                child.disableDeathSplatter = child.disableSplatter = child.forceBodyPart = true;
                if (child is HauntedArmor { awaken: false } armor)
                {
                    // The vanilla factory passes true here. The generic
                    // replica constructor defaults its extra bool to false.
                    armor.canWakeUp = true;
                    armor.awake();
                }
                break;
        }
    }
}

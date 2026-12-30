using dc.en;
using dc.en.mob;
using dc.tool.skill;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static void InstallSummonHooks()
    {
        InstallBossSummonHooks();
        InstallEnemySummonHooks();
        Hook_Mob.destroy += CaptureHostRemoval;
        Hook_DeathMage.createSkull += (orig, mage, direction) =>
        {
            var net = LobbySession.NetRef;
            if (net is { IsHost: false, IsAlive: true, HasRemote: true }) return;
            if (!IsHost(net) || mage._level?.entities is not { } entities)
            {
                orig(mage, direction);
                return;
            }
            // A flying skull has no native parent. Remember only the actors
            // created by this call, never a skull already roaming the room.
            int first = entities.length;
            orig(mage, direction);
            for (int i = first, end = entities.length; i < end; i++)
                if (entities.getDyn(i) is Skull child) MarkHostSummon(child, mage);
        };
        Hook_Fly.tryToFlee += (orig, fly) => CanRollFlee(fly, fly.flee) && orig(fly);
        Hook_S_Fly.tryToFlee += (orig, fly) => CanRollFlee(fly, fly.flee) && orig(fly);
        Hook_S_ZombieFly.tryToFlee += (orig, fly) => CanRollFlee(fly, fly.flee) && orig(fly);
        Hook_Harpy.tryToFlee += (orig, fly) => CanRollFlee(fly, fly.flee) && orig(fly);
    }

    // Group damage can find a neighbour in its disposal frame. A live
    // replica must not roll again and interrupt a different attacker.
    private static bool CanRollFlee(Mob fly, OldSkill? flee) =>
        fly.life > 0 && CanUseAttack(flee, fly) && !IsPendingReplicaDeath(fly) &&
        !(WorldSession is { IsHost: false } && IsSyncMob(fly));

    private static bool ReceiveFlee(Mob mob, string packet)
    {
        if (packet is not (OldSkillExecutePacketPrefix + "flee" or OldSkillPreparePacketPrefix + "flee") ||
            mob is not (Fly or S_Fly or S_ZombieFly or Harpy)) return false;

        // This instant skill executes before its prepare marker. The native
        // callback picks a random impulse, already in the host's movement.
        if (packet == OldSkillExecutePacketPrefix + "flee" && CanUpdateCharge(mob) && IsInHeroRoom(mob))
        {
            mob.interruptSkills();
            mob.unlockAi();
        }
        return true;
    }

    private static bool IsSummonRelease(Mob? owner, OldSkill skill) => owner switch
    {
        Hammer => skill.id?.ToString() == "invoke",
        FlyZombie => skill.id?.ToString() == "birdCage",
        _ => false
    };

    private static void PlaySummonEffects(OldSkill skill)
    {
        // Hammer's release callback also carries its visual and sound cues.
        if (skill.owner is not Hammer { destroyed: false, isOnScreen: true } hammer ||
            hammer._level is not { } level) return;
        level.viewport?.shakeS(0.2, 0.5, 0.3);
        skill.playReleaseSfx(null, null, Ref<bool>.Null, Ref<double>.Null, null);
        level.fx?.hammerPop(GetWorldX(hammer), GetWorldY(hammer) - 75.6);
    }

    // The summon callbacks set parent/source AFTER init. Check on the first
    // native simulation tick, not in registerEntity. A projectile or a Spawner
    // timer can release another child long after the attack replay has ended.
    private static bool DiscardLocalSummon(Mob mob)
    {
        if (mob is not (S_Fly { parent: Hammer } or S_ZombieFly { parent: FlyZombie } or
            S_Worm { parent: WormZombie } or Spawnling { source: not null } or S_WallEggWorm))
            return false;

        return IgnoreLocalSpawn(mob);
    }

    private static bool IgnoreLocalSpawn(Mob mob)
    {
        if (LobbySession.NetRef is not { IsHost: false, IsAlive: true, HasRemote: true } ||
            IsLocalEncounter(mob)) return false;

        // Never drop a registered actor, a player pet, a level bootstrap mob or
        // a neighbour selected by distance. Only clients discard native copies.
        lock (Sync)
        {
            if (!IsLevelIdentityReadyLocked(mob._level) || TryGetMobSyncId(mob, out _)) return false;
        }
        if (mob.destroyed) return true;
        mob.set_targetable(false);
        if (mob is S_ZombieFly { parent: FlyZombie parent } fly && !parent.destroyed)
            parent.children?.remove(fly);
        // destroy schedules native disposal without onDie, loot or kill credit.
        mob.destroy();
        return true;
    }

    private static int GetSummonerIdLocked(Mob child, out HostSpawn? origin)
    {
        s_hostSummons.TryGetValue(child, out origin);
        Mob? parent = child switch
        {
            S_Fly or S_ZombieFly or S_Worm => child.parent as Mob,
            Spawnling spawn => spawn.source,
            _ => null
        };
        parent ??= origin?.Owner;
        return parent != null && MobToId.TryGetValue(CanonicalSpawnLocked(parent), out int id) ? id : 0;
    }

    private static void LinkSummonLocked(NetNode.MobRegistryEntry entry)
    {
        if (!IdToMob.TryGetValue(entry.NetId, out var child) ||
            !IdToMob.TryGetValue(entry.SummonerId, out var parent) ||
            child.destroyed || parent.destroyed || child.life <= 0 || parent.life <= 0 ||
            !WorldSync.SameRuntimeObject(child._level, parent._level) ||
            !DoesMobMatchStateType(child, entry.Type)) return;

        switch (child, parent)
        {
            case ({ parent: null }, Necromant):
            case (S_Fly { parent: null }, Hammer):
            case (S_Worm { parent: null }, WormZombie):
                child.parent = parent;
                break;
            case (Spawnling { source: null } spawn, Spawner source):
                spawn.source = source;
                break;
            case (S_ZombieFly { parent: null } fly, FlyZombie zombie) when zombie.children != null:
                // The vanilla ring uses these links for visuals, contact and
                // removal. Replayed registrations must not add a child twice.
                fly.parent = zombie;
                zombie.children.push(fly);
                zombie.reorganizeFlies();
                break;
            default:
                LinkBossSummonLocked(child, parent);
                break;
        }
    }
}

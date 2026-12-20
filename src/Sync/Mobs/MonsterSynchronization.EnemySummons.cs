using dc.en;
using dc.en.gr;
using dc.en.mob;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal enum EnemyRelease { None, Clone, Scream, Morpher }

internal static class EnemySummonRules
{
    // The same factory serves map generation, scripted fights and item effects.
    // Only accept the exact cell and kinds used by the active native callback.
    internal static bool Matches(EnemyRelease release, bool sameCell, string? kind, string? ownerKind) =>
        sameCell && !string.IsNullOrEmpty(kind) && (release switch
        {
            EnemyRelease.Clone => kind == ownerKind,
            EnemyRelease.Scream => kind is "Lancer" or "Grenader" or "Shield" or "Hooker",
            EnemyRelease.Morpher => true, // mobA and mobB take the kind from skill data
            _ => false
        });
}

public partial class MobsSynchronization
{
    [ThreadStatic]
    private static (EnemyRelease Release, dc.Entity? Origin, Mob? Owner) s_enemyRelease;
    [ThreadStatic] private static Mob? s_spawnedClone;

    private static void InstallEnemySummonHooks()
    {
        Hook_Mob.setElite += (orig, mob, disableSkill) =>
        {
            bool promoted = !mob.elite;
            orig(mob, disableSkill);
            if (!promoted || !mob.elite || mob.destroyed || !IsHost(LobbySession.NetRef) ||
                !IsSyncMob(mob) || IsLocalEncounter(mob)) return;
            Mob actor;
            lock (Sync) actor = CanonicalSpawnLocked(mob);
            if (BossHpScaling.ScalePromotion(actor))
                QueueHostMobDirty(actor, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
        };

        Hook__Mob.create += (orig, kind, level, cx, cy, tier, lifeTier) =>
        {
            var (release, origin, owner) = s_enemyRelease;
            if (origin == null || LobbySession.NetRef is not { IsAlive: true } net ||
                !EnemySummonRules.Matches(release, origin.cx == cx && origin.cy == cy &&
                    WorldSync.SameRuntimeObject(origin._level, level), kind?.ToString(), owner?.type?.ToString()))
                return orig(kind, level, cx, cy, tier, lifeTier);

            // Only scream ignores the result. Clone and Morpher both immediately
            // dereference it, so guests skip those callbacks at their source.
            if (!net.IsHost && net.HasRemote && release == EnemyRelease.Scream) return null!;
            var child = orig(kind, level, cx, cy, tier, lifeTier);
            if (net.IsHost && child != null)
            {
                MarkHostSummon(child, owner);
                if (release == EnemyRelease.Clone) s_spawnedClone = child;
            }
            return child;
        };

        Hook_Screamer.initSkills += (orig, caller) =>
        {
            orig(caller);
            var skill = caller.getOldSkill("scream".AsHaxeString());
            if (skill?.dynOnChargeComplete is not { } complete) return;
            // Let the native mask, elite transition, HP ratio and sound run.
            skill.dynOnChargeComplete = () =>
            {
                var previous = s_enemyRelease;
                s_enemyRelease = (EnemyRelease.Scream, caller, caller);
                try { complete(); }
                finally { s_enemyRelease = previous; }
            };
        };

        Hook_MorpherPop.init += (orig, pop) =>
        {
            orig(pop);
            // mobA/B set onTrigger *after* init. All four native trigger paths
            // test canTrigger first, including wall impact and timer expiry.
            var canTrigger = pop.canTrigger;
            pop.canTrigger = () =>
            {
                if (!canTrigger()) return false;
                pop.canTrigger = canTrigger;
                var trigger = pop.onTrigger;
                pop.onTrigger = () =>
                {
                    pop.onTrigger = trigger;
                    if (LobbySession.NetRef is { IsAlive: true, IsHost: false, HasRemote: true })
                    {
                        pop._level?.fx?.gibExplosion((pop.cx + pop.xr) * 24,
                            (pop.cy + pop.yr) * 24 - pop.hei * 0.5);
                        return;
                    }
                    var previous = s_enemyRelease;
                    s_enemyRelease = (EnemyRelease.Morpher, pop, pop.parent as Morpher);
                    try { trigger(); }
                    finally { s_enemyRelease = previous; }
                };
                return true;
            };
        };

        Hook_NecromancySpot.activateByNecromant += (orig, spot, caster) =>
        {
            if (LobbySession.NetRef is not { IsAlive: true, IsHost: false, HasRemote: true })
            {
                var child = orig(spot, caster);
                if (child is Mob mob) MarkHostSummon(mob, caster);
                return child;
            }
            if (!spot.canStartNecromancy()) return null!;
            spot.activator = caster;
            spot._level?.fx?.risingMob((spot.cx + spot.xr) * 24, (spot.cy + spot.yr) * 24,
                0.5, 14305573, 1501552);
            spot.smallSoul?.destroy();
            spot.destroy();
            // The caster checks for null before adding a locally raised enemy
            // to revivedEntities. Only the host owns that lifetime and loot.
            return null!;
        };
    }

    private static void RunEnemyFixedUpdate(Hook_Mob.orig_fixedUpdate orig, Mob self)
    {
        if (StoryActorProtected(self) && IsHost(LobbySession.NetRef)) self.lockAiS(0.12);
        using var scene = new CombatSceneScope(self);
        if (self.elite && self.eSpecialAtkUpdate != null && self.eliteSkillId?.ToString() is string power &&
            power is "horizontalWall" or "cage" &&
            LobbySession.NetRef is { IsAlive: true, HasRemote: true } netForWall &&
            IsSyncMob(self) && !IsLocalEncounter(self))
        {
            UpdateEliteWall(orig, self, netForWall.IsHost, power == "cage" ? Cage : Horizontal);
            return;
        }

        // Only the host runs the placement, cooldown and replacement callback.
        if (self.elite && self.eliteSkillId?.ToString() == "shieldPylon" &&
            self.eSpecialAtkUpdate is { } place && IsClient(LobbySession.NetRef) && !IsLocalEncounter(self))
        {
            self.eSpecialAtkUpdate = null!;
            try { orig(self); }
            finally { if (!self.destroyed && self.eSpecialAtkUpdate == null) self.eSpecialAtkUpdate = place; }
            return;
        }

        if (!self.elite || self.eliteSkillId?.ToString() != "clone" ||
            self.eSpecialAtkUpdate is not { } special || IsLocalEncounter(self) ||
            LobbySession.NetRef is not { IsAlive: true } net)
        {
            orig(self);
            return;
        }

        var previous = s_enemyRelease;
        var previousClone = s_spawnedClone;
        int previousMaximum = self.maxLife;
        s_spawnedClone = null;
        // The clone callback also reinitializes both life pools. Let the
        // ordinary fixed update run and take both new HP values from the host.
        if (!net.IsHost && net.HasRemote) self.eSpecialAtkUpdate = null!;
        else if (net.IsHost) s_enemyRelease = (EnemyRelease.Clone, self, self);
        try
        {
            orig(self);
            // The native split writes life and maxLife after the factory returns.
            if (net.IsHost && s_spawnedClone is { destroyed: false } clone && !self.destroyed)
            {
                Mob source, copy;
                lock (Sync)
                {
                    source = CanonicalSpawnLocked(self);
                    copy = CanonicalSpawnLocked(clone);
                }
                BossHpScaling.InheritSplitHealth(source, copy, previousMaximum);
                QueueHostMobDirty(source, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            }
        }
        finally
        {
            s_enemyRelease = previous;
            s_spawnedClone = previousClone;
            if (!net.IsHost && !self.destroyed && self.elite && self.eSpecialAtkUpdate == null &&
                self.eliteSkillId?.ToString() == "clone") self.eSpecialAtkUpdate = special;
        }
    }
}

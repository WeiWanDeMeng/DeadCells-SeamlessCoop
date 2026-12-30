using System.Globalization;
using dc.cine;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.tool.atk;
using dc.tool.skill;
using HaxeProxy.Runtime;
using SeamlessCoop.Ghost;
using Garden = dc.en.mob.boss.gardener;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Mama Tick's isEmerged belongs to the pre-fight ritual. Combat uses
    // independent hit, touch and submerged-protection switches.
    [Flags]
    private enum ArenaFlags
    {
        Ready = 1, Targetable = 2, Touch = 4, Protected = 8, OnSide = 16,
        Emerged = 32, CameraOff = 64, FacingLeft = 128,
        Hittable = 256, NextPhase = 512, Looped = 1024,
        LeftVineHit = 2048, RightVineHit = 4096
    }

    private readonly record struct ArenaSnapshot(ArenaFlags Flags, int Stage, int Quarter)
    {
        internal bool Has(ArenaFlags bit) => (Flags & bit) != 0;
    }

    private sealed class ArenaMemory
    {
        internal ArenaSnapshot? Last;
        internal bool Opening;
        internal long NextSummonSweep;
    }

    private static readonly BossStateTable<Boss, ArenaMemory> ArenaStates = new();
    private const int TickSubmergedProtection = 5;

    private static void InstallArenaPhases()
    {
        InstallGardenerSpores();
        // Death overrides bossLevelUp without calling the base implementation.
        Hook_Death.bossLevelUp += (orig, death) =>
        {
            orig(death);
            if (WorldSession is { IsHost: true } && !death.destroyed && death.life > 0)
                ForceEnemyState(death);
        };
        Hook_MamaTick.onDamage += (orig, tick, attack) =>
        {
            // The eye's native opener requires a Hero. A guest impact uses
            // a ghost, so start just that scene without borrowing host perks.
            if (!tick.ready && WorldSession is { IsHost: true } &&
                WorldSync.SameRuntimeObject(_guestImpact.Target, tick) &&
                WorldSync.SameRuntimeObject(_guestImpact.Attack, attack))
                OpenTickArena(tick);
            orig(tick, attack);
        };
        Hook_MamaTick.postUpdate += (orig, tick) =>
        {
            // postUpdate places the body, its eyes and arms using the
            // *current* offset. Correct it before those sprites are drawn.
            if (WorldSession is { IsHost: false } && tick is { destroyed: false, ready: true, life: > 0 } &&
                ArenaStates.TryGetValue(tick, out var memory) && memory.Last is { } host &&
                tick.bossLevel == host.Stage && host.Has(ArenaFlags.Ready) && !OwnsOutro(tick))
                AlignTickBody(tick, host);
            orig(tick);
            ObserveArena(tick);
        };
        Hook_GardenerBoss.onDie += FinishGardenerFight;
        Hook_GardenerBoss.postUpdate += (orig, gardener) =>
        {
            orig(gardener);
            ObserveArena(gardener);
        };
        Hook_GardenerBoss.onDamage += (orig, gardener, attack) =>
        {
            // Mob.onDamage dispatches direct hits once via tag 18. Let the
            // Gardener override check the ground, move and ligaments itself.
            // The base player-perk callback is filtered in InstallHitSourceHooks.
            const int directHit = 18;
            if (!IsGuestGardenerStrike(gardener, attack) || attack.hasTag(directHit))
            {
                orig(gardener, attack);
                return;
            }
            attack.addTag(directHit);
            try { orig(gardener, attack); }
            finally { attack.removeTag(directHit); }
        };
        Hook_GardenerBoss.getHitLigament += (orig, gardener) =>
        {
            // Only a confirmed strike can cause a fall or stun. The guest
            // still runs the native player-perk part of onDirectHitFromHero.
            if (WorldSession is not { IsHost: false }) orig(gardener);
        };
        Hook_GardenerBoss.attackOnLigaments += (orig, gardener) =>
        {
            // This presentation callback picks the side using game.hero.x.
            // Restore the hero before GardenerBoss evaluates the stun.
            var hit = _guestImpact;
            if (hit.Source.Direct && WorldSync.SameRuntimeObject(hit.Target, gardener) &&
                hit.Attack?.source is KingSkin { destroyed: false } remote &&
                gardener._level?.game?.hero is { destroyed: false } hero &&
                WorldSync.SameRuntimeObject(gardener._level, remote._level))
                KingWeaponSupport.WithKingContext(hero, remote, () => orig(gardener));
            else
                orig(gardener);
        };
    }

    private static void FinishGardenerFight(Hook_GardenerBoss.orig_onDie orig, GardenerBoss boss)
    {
        if (WorldSession == null || boss.destroyed || boss.isBeaten)
        {
            orig(boss);
            return;
        }

        // Each native kill removes its own entry during a forward walk. The
        // boss then replaces the arrays, leaving every skipped hazard alive.
        var mushrooms = boss.mushes;
        var seeds = boss.seeds;
        var sickles = boss.sicklesAr;
        orig(boss);
        if (!boss.isBeaten || boss._level?.entitiesGC == null) return;

        Retire(seeds, boss.seeds);
        Retire(sickles, boss.sicklesAr);
        Retire(mushrooms, boss.mushes);

        void Retire(dc.hl.types.ArrayObj? old, dc.hl.types.ArrayObj? current)
        {
            if (old == null || WorldSync.SameRuntimeObject(old, current)) return;
            for (int i = old.length - 1; i >= 0; --i)
            {
                if (old.getDyn(i) is not dc.Entity { destroyed: false } entity ||
                    !WorldSync.SameRuntimeObject(entity._level, boss._level)) continue;
                // Destroy silently. Replaying kill could trigger another
                // explosion. Never touch a permanent platform or another boss.
                switch (entity)
                {
                    case Garden.GardenerSeed seed when WorldSync.SameRuntimeObject(seed.coll, boss):
                        seed.destroy();
                        break;
                    case Garden.Sickle sickle when WorldSync.SameRuntimeObject(sickle.from, boss):
                        sickle.destroy();
                        break;
                    case Garden.Mushroom { unKillable: false, sideOfTheRoom: 0 } mushroom
                        when WorldSync.SameRuntimeObject(mushroom.coll, boss):
                        mushroom.destroy();
                        break;
                }
            }
        }
    }

    private static bool IsGuestGardenerStrike(Mob mob, AttackData attack) =>
        mob is GardenerBoss && _guestImpact.Source.Direct &&
        WorldSync.SameRuntimeObject(_guestImpact.Target, mob) &&
        WorldSync.SameRuntimeObject(_guestImpact.Attack, attack);

    private static void OpenTickArena(MamaTick tick)
    {
        if (tick.destroyed || tick.ready || tick.life <= 0 || OwnsOutro(tick) ||
            tick._level?.game is not { hero: { destroyed: false } hero } game || game.hasCinematic() ||
            !WorldSync.SameRuntimeObject(hero._level, tick._level)) return;
        var state = ArenaStates.GetOrCreateValue(tick);
        if (state.Opening) return;
        state.Opening = true;
        _ = new EnterRoomBoss(hero);
        tick.isEmerged = false;
    }

    private static void AlignTickBody(MamaTick tick, ArenaSnapshot host)
    {
        // Once above water the two native tweens end at different depths.
        // Leave the tween alone throughout the protected part of the move.
        bool exposed = host.Has(ArenaFlags.Touch) && host.Has(ArenaFlags.Targetable) &&
                       !host.Has(ArenaFlags.Protected);
        if (host.Has(ArenaFlags.OnSide))
        {
            int dir = host.Has(ArenaFlags.FacingLeft) ? -1 : 1;
            tick.dir = dir;
            tick.sprOffsetX = -dir * 4 * PixelsPerCase;
            tick.hei = 6 * PixelsPerCase;
            tick.radius = 2 * PixelsPerCase;
            if (exposed) tick.sprOffsetY = PixelsPerCase;
        }
        else if (host.Stage == 1 && exposed)
        {
            tick.sprOffsetX = 0;
            tick.sprOffsetY = 410;
        }
    }

    private static void ReplayTickShift(MamaTick tick, NetNode.MobAttack cue)
    {
        string action = OldSkillAction(cue.SkillId);
        if (!CanUpdateCharge(tick) || !tick.ready || !ValidSkillOrigin(tick, cue) ||
            (action == "change side" ? tick.bossLevel is not (3 or 5) : tick.bossLevel != 1) ||
            !TryGetMobOldSkill(tick, action, out var raw) || raw is not OldMobSkill skill ||
            !CanUseAttack(skill, skill.owner, tick)) return;

        RegisterClientNetworkAttackExecuted(tick);
        lock (Sync) clientQueuedOldSkillMarkers.Remove(tick);
        if (cue.SkillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
        {
            skill.resetCoolDown();
            skill.prepare(null);
            return;
        }

        // goToSide flips its input direction. The release is sent AFTER that
        // flip, and a state packet may have applied the new direction already.
        if (action == "change side" && cue.Dir is 1 or -1) tick.dir = -cue.Dir;
        ReplayHostRelease(tick, action, skill, null, cue.Dir, cue.AttackSeq);
        // change position picks a random cell. Even goToSide randomizes the
        // fraction within the cell. Use the exact outcome of the host's roll.
        if (!tick.destroyed && tick.life > 0 && cue.X >= tick.leftSide * PixelsPerCase &&
            cue.X < (tick.rightSide + 1) * PixelsPerCase)
            tick.setPosPixel(cue.X, GetWorldY(tick));
    }

    private static bool AdvanceArenaLevel(Boss boss, int target)
    {
        if (boss is Death death)
        {
            // The native transition cleans up the old scythe, resets the
            // current action and configures all six skills for this difficulty.
            if (death.phases == null || target >= death.phases.length) return true;
            death.bossLevel = target - 1;
            MarkClientBossPresentationLease(death);
            WithClientNetworkAttackReplayContext(death, death.bossLevelUp);
            return true;
        }
        if (boss is not MamaTick tick) return false;
        // Steps 2/4 submerge, 3/5 move to the wall and restore the full
        // hitbox. Replaying just the newest step avoids overlapping tweens.
        var snapshot = ArenaStates.GetOrCreateValue(tick).Last;
        if (snapshot is { } host && host.Stage == target)
            tick.dir = host.Has(ArenaFlags.FacingLeft) ? -1 : 1;
        tick.bossLevel = target - 1;
        MarkClientBossPresentationLease(tick);
        WithClientNetworkAttackReplayContext(tick, tick.bossLevelUp);
        if (snapshot is { } latest && latest.Stage == target && !tick.destroyed)
            RestoreArena(tick, latest);
        return true;
    }

    private static ArenaSnapshot ReadArena(Boss boss)
    {
        ArenaFlags flags = boss.ready ? ArenaFlags.Ready : 0;
        if (boss._targetable) flags |= ArenaFlags.Targetable;
        if (boss is MamaTick tick)
        {
            if (tick.hasEntityTouchChecks) flags |= ArenaFlags.Touch;
            if (tick.hasAffect(TickSubmergedProtection)) flags |= ArenaFlags.Protected;
            if (tick.isOnSide) flags |= ArenaFlags.OnSide;
            if (tick.isEmerged) flags |= ArenaFlags.Emerged;
            if (tick.cameraTrackingDisabled) flags |= ArenaFlags.CameraOff;
            if (tick.dir < 0) flags |= ArenaFlags.FacingLeft;
            return new(flags, tick.bossLevel, 0);
        }
        var gardener = (GardenerBoss)boss;
        if (gardener.isHittable) flags |= ArenaFlags.Hittable;
        if (gardener.isNextStepANewPhase) flags |= ArenaFlags.NextPhase;
        if (gardener.looped) flags |= ArenaFlags.Looped;
        if (gardener.leftLigamentAttacked) flags |= ArenaFlags.LeftVineHit;
        if (gardener.rightLigamentAttacked) flags |= ArenaFlags.RightVineHit;
        return new(flags, gardener.phase, gardener.currentLifeQuarter);
    }

    private static void ObserveArena(Boss boss)
    {
        if (WorldSession is not { } session || boss.destroyed || boss.life <= 0 ||
            OwnsOutro(boss) || WorldSync.IsLocalBossIntroCineActive()) return;
        var state = ArenaStates.GetOrCreateValue(boss);
        if (boss is GardenerBoss { ready: true, isBeaten: false } gardener &&
            Environment.TickCount64 >= state.NextSummonSweep)
        {
            state.NextSummonSweep = Environment.TickCount64 + 1000;
            // Native onDie walks this list to destroy surviving adds. Both the
            // native spawner and the guest replica keep past waves until then.
            // Run after postUpdate, outside the spawn and death callbacks.
            if (gardener.mobs is { } summons)
                for (int i = summons.length - 1; i >= 0; --i)
                    if (summons.getDyn(i) is Mob { destroyed: true } expired)
                        summons.remove(expired);
        }
        if (session.IsHost)
        {
            var now = ReadArena(boss);
            if (now == state.Last) return;
            state.Last = now;
            ForceEnemyState(boss);
        }
        else if (state.Last is { } host && !IsPendingReplicaDeath(boss))
        {
            // Local delayed callbacks can run after the snapshot. Duplicate
            // reliable keyframes are deduplicated before ApplyArenaState.
            RestoreArena(boss, host);
        }
    }

    internal static void AppendArenaState(List<string> parts, Mob mob)
    {
        if (mob is not (MamaTick or GardenerBoss) || mob.destroyed) return;
        var s = ReadArena((Boss)mob);
        parts.Add(string.Create(CultureInfo.InvariantCulture, $"arena:{(int)s.Flags}:{s.Stage}:{s.Quarter}"));
    }

    internal static void ApplyArenaState(Mob mob, string[] parts)
    {
        if (mob is not (MamaTick or GardenerBoss) || WorldSession is not { IsHost: false } ||
            mob.destroyed || mob.life <= 0 || OwnsOutro(mob) || IsPendingReplicaDeath(mob)) return;
        foreach (var token in parts)
        {
            if (!token.StartsWith("arena:", StringComparison.Ordinal)) continue;
            var fields = token.Split(':');
            if (fields.Length != 4 || !int.TryParse(fields[1], out var flags) || flags is < 0 or > 8191 ||
                !int.TryParse(fields[2], out var stage) || stage is < 0 or > 5 ||
                !int.TryParse(fields[3], out var quarter) || quarter is < 0 or > 64) return;
            var boss = (Boss)mob;
            if (boss is MamaTick && stage < boss.bossLevel) return;
            var snapshot = new ArenaSnapshot((ArenaFlags)flags, stage, quarter);
            ArenaStates.GetOrCreateValue(boss).Last = snapshot;
            RestoreArena(boss, snapshot);
            return;
        }
    }

    private static void RestoreArena(Boss boss, ArenaSnapshot host)
    {
        if (!host.Has(ArenaFlags.Ready)) return;
        if (boss is MamaTick tick)
        {
            if (!tick.ready)
            {
                // A delayed observer may have seen the ritual trigger but
                // missed the eye hit that actually starts the battle.
                OpenTickArena(tick);
                return;
            }
            if (tick.bossLevel != host.Stage) return;
            tick.hasEntityTouchChecks = host.Has(ArenaFlags.Touch);
            tick.isOnSide = host.Has(ArenaFlags.OnSide);
            tick.isEmerged = host.Has(ArenaFlags.Emerged);
            tick.cameraTrackingDisabled = host.Has(ArenaFlags.CameraOff);
            bool protect = host.Has(ArenaFlags.Protected);
            if (tick.hasAffect(TickSubmergedProtection) != protect)
            {
                if (protect) tick.setAffectS(TickSubmergedProtection, 99999, Ref<double>.Null, null);
                else tick.removeAllAffects(TickSubmergedProtection);
            }
        }
        else if (boss is GardenerBoss { ready: true, isBeaten: false } gardener)
        {
            gardener.isHittable = host.Has(ArenaFlags.Hittable);
            gardener.currentLifeQuarter = host.Quarter;
            gardener.isNextStepANewPhase = host.Has(ArenaFlags.NextPhase);
            gardener.looped = host.Has(ArenaFlags.Looped);
            gardener.leftLigamentAttacked = host.Has(ArenaFlags.LeftVineHit);
            gardener.rightLigamentAttacked = host.Has(ArenaFlags.RightVineHit);
            // The native nextStep also derives phaseName. Running the whole
            // method would roll a new independent attack and reset its counters.
            if (host.Stage is >= 1 and <= 4 && (int?)gardener.phaseName?.Index != host.Stage)
                gardener.phaseName = host.Stage switch
                {
                    1 => new Phase.HoeFork(),
                    2 => new Phase.HoeForkSickles(),
                    3 => new Phase.HoeForkSicklesShovel(),
                    _ => new Phase.HoeForkSicklesShovelPlant()
                };
        }
        else return;
        bool targetable = host.Has(ArenaFlags.Targetable);
        if (boss._targetable != targetable) boss.set_targetable(targetable);
    }
}

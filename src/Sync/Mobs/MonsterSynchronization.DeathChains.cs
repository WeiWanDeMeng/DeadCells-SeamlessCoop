using dc.en;
using dc.en.mob.boss.death;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string DeathSouls = "@souls", DeathChains = "@chains", DeathCaught = "@caught", DeathFree = "@unchain";
    private const string DeathRecovered = "@scytheBack";
    private const int RetrievingScythe = 186646528;
    private sealed class SoulFight
    {
        internal readonly int[] LastHit = new int[CoopParty.Capacity + 1];
        internal int NextHit, Seat;
        internal BossVictims Touching, Victims;
        internal bool Applying, Caught, Protected;
        internal bool ReturnConfirmed;
        internal int ThrowDestination;
        internal long Deadline;
    }

    private static readonly BossStateTable<Death, SoulFight> SoulFights = new();

    private static void InstallDeathChains()
    {
        // All five native steal sites call this only after a real Hero hit.
        // Replicas contribute their victim's hit. The host chooses the amount.
        Hook_Death.stealSoul += (orig, death, amount) =>
        {
            if (WorldSession is not { } net)
            {
                orig(death, amount);
                return;
            }
            var state = SoulFights.GetOrCreateValue(death);
            if (!net.IsHost && !state.Applying)
            {
                if (death.soulUltimate?.active == true && state.Seat == 0 && !WorldSync.IsLocalPlayerDowned())
                    ReportBossVictim(death, NetNode.SoulReport, ++state.NextHit);
                return;
            }
            int before = death.soulLevel;
            if (before >= 6) return;
            orig(death, Math.Min(amount, 6 - before));
            if (net.IsHost && death.soulLevel != before)
                TrySendHostMobAttack(death, DeathSouls, false, death.soulLevel);
        };
        Hook_Death.summonUltiChains += SummonSoulChains;
        Hook_DeathChain.fixedUpdate += CheckSoulChain;
        Hook_DeathChain.setPosPixel += (orig, chain, x, y) =>
        {
            // Entity.fixedUpdate moved the tip since our last sample. The
            // native reach check just succeeded and is about to snap the tip
            // to a visual offset. Sample here, before that offset is applied.
            if (chain.targetReached && chain.active && chain.parent is Death death &&
                WorldSession is { IsHost: true } && SoulFights.TryGetValue(death, out var state) &&
                state.Seat > 0 && !(death.soulUltimate?.chargeF > 0))
                state.Touching = SoulContacts(death, chain);
            orig(chain, x, y);
        };
        Hook_Death.onHeroCaughtByChain += CatchSoulVictim;
        Hook_Death.startHeroChoke += (orig, death) =>
        {
            if (SoulFights.TryGetValue(death, out var state) && state.Seat > 0 &&
                !state.Victims.Has(WorldSession?.id ?? 0))
            {
                // Preserve Death's own protection while the actual victim
                // is held on a different machine. Never lock the observer.
                death.setAffectS(5, 99999, Ref<double>.Null, null);
                state.Protected = true;
                return;
            }
            orig(death);
        };
        Hook_Death.initSkills += (orig, death) =>
        {
            orig(death);
            // The last part of invocation_start turns to game.hero again.
            // Only the arbiter follows the actual opponent during wind-up.
            if (death.bigScytheAtkDown is { dynOnCharging: { } turn } blade)
                blade.dynOnCharging = ratio =>
                {
                    if (WorldSession is { IsHost: false }) return;
                    if (RemoteAim(death) is { } focus && death._level?.game?.hero is { destroyed: false } local)
                        Ghost.KingWeaponSupport.WithKingContext(local, focus, () => turn.Invoke(ratio));
                    else turn.Invoke(ratio);
                };
            if (death.soulUltimate is not { dynOnExecute: { } execute } skill) return;
            skill.dynOnExecute = ratio =>
            {
                SoulFights.TryGetValue(death, out var state);
                if (WorldSession == null && (state == null || state.Seat == 0))
                {
                    execute.Invoke(ratio);
                    return;
                }
                state ??= SoulFights.GetOrCreateValue(death);
                if (state.Caught && state.Victims.Has(WorldSession?.id ?? 0) &&
                    death.isChokingHero && !WorldSync.IsLocalPlayerDowned())
                    execute.Invoke(ratio);
                else
                {
                    // Vanilla also removes equipment, starts item cooldowns and
                    // kills or damages Game.hero. Only replay the arena half.
                    skill.playReleaseSfx(null, null, Ref<bool>.Null, Ref<double>.Null, null);
                    death.currentAction = new DeathAction.None();
                    death.lockAiS(2.5);
                    ClearPowerTimer(death, 717225984);
                    ClearSoulHold(death, state);
                    death._level?.fx?.dispShockWave(GetWorldX(death), GetWorldY(death) - death.hei * .5, 240, null, null);
                }
                ResetSoulHold(state);
            };
        };
        Hook_DeathScythe.init += (orig, blade) =>
        {
            if (WorldSession is { } net && blade.parent is Death death && blade.target is { } point)
            {
                var state = SoulFights.GetOrCreateValue(death);
                state.ReturnConfirmed = false;
                if (net.IsHost)
                {
                    // The wall is scripted, the throw height follows the victim.
                    if (RemoteAim(death) is { } target)
                        point.y = GetWorldY(target) - target.hei * .5 - PixelsPerCase;
                }
                else if (state.ThrowDestination > 0 && death._level?.map is { } map)
                {
                    int x = state.ThrowDestination >> 16, y = state.ThrowDestination & 65535;
                    if (x > 0 && y > 0 && x < map.wid * PixelsPerCase && y < map.hei * PixelsPerCase)
                        (point.x, point.y) = (x, y);
                }
            }
            orig(blade);
        };
        Hook_Death.onTouch += (orig, death, entity) =>
        {
            bool returning = entity is DeathScythe && WorldSession is { IsHost: true } &&
                WorldSync.SameRuntimeObject(death.scythe, entity) && HasWallTimer(death, RetrievingScythe);
            orig(death, entity);
            if (returning && !death.destroyed && death.scythe == null)
                TrySendHostMobAttack(death, DeathRecovered, false, null);
        };
        Hook_Death.fixedUpdate += (orig, death) =>
        {
            if (!death.destroyed && SoulFights.TryGetValue(death, out var fight) && fight.Seat != 0)
            {
                var net = WorldSession;
                if (net is { IsHost: true } && fight.Caught)
                {
                    fight.Victims = LiveBossVictims(death, fight.Victims);
                    if (!fight.Victims.Has(fight.Seat))
                        fight.Seat = fight.Victims.Any ? fight.Victims.First : -1;
                }
                if (fight.Seat < 0 || net == null || death.life <= 0 || Environment.TickCount64 > fight.Deadline ||
                    net.IsHost && !ValidSoulTarget(death, ResolveHostPlayerCombatEntity(fight.Seat)))
                {
                    if (net is { IsHost: true } && death.life > 0)
                        TrySendHostMobAttack(death, DeathFree, false, null);
                    AbortSoulHold(death, fight);
                }
            }
            orig(death);
            RecoverScythe(death);
        };
    }

    private static void RecoverScythe(Death death)
    {
        // Off-camera the engine can skip the entity contact even after
        // reaching the scythe. Death.actionUpdate waits for it indefinitely.
        if (death.destroyed || !death.ready || death.life <= 0 || death.scythe is not { destroyed: false } blade ||
            !HasWallTimer(death, RetrievingScythe) || WorldSession is not { } net ||
            !WorldSync.SameRuntimeObject(blade._level, death._level) || OwnsOutro(death)) return;
        if (net.IsHost)
        {
            double dx = GetWorldX(blade) - GetWorldX(death);
            double dy = GetWorldY(blade) - blade.hei * .5 - GetWorldY(death) + death.hei * .5;
            double reach = blade.radius + death.radius;
            if (dx * dx + dy * dy > reach * reach) return;
        }
        else if (!SoulFights.TryGetValue(death, out var state) || !state.ReturnConfirmed) return;

        // Vanilla removes the return timer, disposes the weapon, resets
        // movement and applies the normal recovery before the next action.
        death.onTouch(blade);
    }

    private static void ConfirmStolenSoul(NetNode.MobAttack cue)
    {
        Death? death;
        lock (Sync) death = ResolveTrackedMobBySyncIdLocked(cue.Index) as Death;
        if (death is not { destroyed: false, ready: true, life: > 0 } || OwnsOutro(death) ||
            !ValidSoulTarget(death, ResolveHostPlayerCombatEntity(cue.TargetUserId))) return;
        var state = SoulFights.GetOrCreateValue(death);
        if (cue.AttackSeq <= state.LastHit[cue.TargetUserId]) return;
        state.LastHit[cue.TargetUserId] = cue.AttackSeq;
        if (state.Seat == 0) death.stealSoul(death.getStealSoulCount());
    }

    private static bool ValidSoulTarget(Death death, dc.Entity? target) =>
        target is { destroyed: false, spr: not null } && IsPreservablePlayerCombatTargetForMob(death, target) &&
        !WorldSync.IsEntityDownedForCombat(target);

    private static void SummonSoulChains(Hook_Death.orig_summonUltiChains orig, Death death)
    {
        if (WorldSession is not { } net) { orig(death); return; }
        var state = SoulFights.GetOrCreateValue(death);
        dc.Entity? target;
        if (net.IsHost)
        {
            target = death.aTarget;
            if (!ValidSoulTarget(death, target) || !CoopParty.IsPlayer(ResolveHostTargetUserId(target, net.id)))
                target = Enumerable.Range(1, CoopParty.Capacity).Select(ResolveHostPlayerCombatEntity)
                    .FirstOrDefault(x => ValidSoulTarget(death, x));
            state.Seat = ResolveHostTargetUserId(target, net.id);
            // The caller locks AI after this callback, so unwind next tick.
            if (state.Seat <= 0) { state.Seat = -1; return; }
            TrySendHostMobAttack(death, DeathChains, false, state.Seat, target);
        }
        else
        {
            if (!state.Applying || !TryResolveClientDirectPlayerCombatTarget(death, state.Seat, out var actor)) return;
            target = actor;
        }
        state.Deadline = Environment.TickCount64 + 15000;
        orig(death);
        if (death.ultiChains is not { } chains) return;
        for (int i = 0; i < chains.length; i++)
            if (chains.getDyn(i) is DeathChain { destroyed: false } chain)
                chain.target = target!;
    }

    private static void CheckSoulChain(Hook_DeathChain.orig_fixedUpdate orig, DeathChain chain)
    {
        if (WorldSession is not { IsHost: true } || chain.destroyed || !chain.active || chain.targetReached ||
            chain.parent is not Death { destroyed: false, life: > 0 } death ||
            !SoulFights.TryGetValue(death, out var state) || state.Seat <= 0 ||
            death.soulUltimate?.chargeF > 0)
        {
            orig(chain);
            return;
        }
        // An intervening player can intercept a chain headed for someone else.
        var contacts = SoulContacts(death, chain);
        if (contacts.Any && !contacts.Has(ResolveHostTargetUserId(chain.target, WorldSession.id)))
            chain.target = ResolveHostPlayerCombatEntity(contacts.First)!;
        state.Touching = contacts;
        try { orig(chain); }
        finally { state.Touching = default; }
    }

    private static BossVictims SoulContacts(Death death, DeathChain chain)
    {
        var contacts = new BossVictims();
        for (int seat = 1; seat <= CoopParty.Capacity; seat++)
        {
            if (ResolveHostPlayerCombatEntity(seat) is not { } hero || !ValidSoulTarget(death, hero)) continue;
            double x = GetWorldX(chain) - GetWorldX(hero);
            double y = GetWorldY(chain) - chain.hei * .5 - GetWorldY(hero) + hero.hei * .5;
            if (x * x + y * y <= PixelsPerCase * PixelsPerCase) contacts = contacts.With(seat);
        }
        return contacts;
    }

    private static bool CatchSoulVictim(Hook_Death.orig_onHeroCaughtByChain orig, Death death)
    {
        if (WorldSession is not { } net) return orig(death);
        if (!net.IsHost || !SoulFights.TryGetValue(death, out var state) || state.Seat <= 0) return false;
        var contacts = state.Touching;
        if (state.Caught)
        {
            if ((contacts.Mask & ~state.Victims.Mask) == 0) return false;
            state.Victims = new(state.Victims.Mask | contacts.Mask);
            if (contacts.Has(net.id) && !death.isChokingHero) death.startHeroChoke();
            TrySendHostMobAttack(death, DeathCaught, false, state.Victims.Mask, ResolveHostPlayerCombatEntity(state.Seat));
            return false;
        }
        if (!contacts.Any) contacts = contacts.With(state.Seat);
        int anchor = contacts.Has(net.id) ? net.id : contacts.Has(state.Seat) ? state.Seat : contacts.First;
        if (ResolveHostPlayerCombatEntity(anchor) is not { } victim || !ValidSoulTarget(death, victim)) return false;
        state.Victims = contacts;
        bool caught = victim is KingSkin remote && death._level?.game?.hero is { } hero
            ? Ghost.KingWeaponSupport.WithKingContext(hero, remote, () => orig(death))
            : orig(death);
        if (!caught) { state.Victims = default; return false; }
        state.Seat = anchor;
        state.Caught = true;
        state.Deadline = Environment.TickCount64 + 15000;
        TrySendHostMobAttack(death, DeathCaught, false, state.Victims.Mask, victim);
        return true;
    }

    private static bool ReceiveDeathCue(Death death, NetNode.MobAttack cue)
    {
        if (cue.SkillId is SickleGone or SickleClear || cue.SkillId.StartsWith(SickleBirth, StringComparison.Ordinal) ||
            cue.SkillId.StartsWith(SickleLeg, StringComparison.Ordinal))
        {
            ReceiveSickle(death, cue);
            return true;
        }
        var state = SoulFights.GetOrCreateValue(death);
        if (cue.SkillId == DeathRecovered)
        {
            state.ReturnConfirmed = true;
            RecoverScythe(death);
            return true;
        }
        if (OldSkillAction(cue.SkillId) == "soulUltimate") return !state.Caught;
        if (cue.SkillId is not (DeathSouls or DeathChains or DeathCaught or DeathFree)) return false;
        state.Applying = true;
        try
        {
            if (cue.SkillId == DeathFree)
            {
                if (state.Seat != 0) AbortSoulHold(death, state);
                return true;
            }
            if (cue.SkillId == DeathSouls)
            {
                if (cue.Data is > 0 and <= 6 && cue.Data > death.soulLevel && state.Seat == 0)
                    death.stealSoul(cue.Data.Value - death.soulLevel);
                return true;
            }
            if (cue.Data is not int value) return true;
            var victims = new BossVictims(value);
            if (cue.SkillId == DeathCaught && !victims.Valid) return true;
            int seat = cue.SkillId == DeathChains ? value : victims.Has(cue.TargetUserId) ? cue.TargetUserId : victims.First;
            if (!CoopParty.IsPlayer(seat)) return true;
            if (state.Seat == 0)
            {
                state.Seat = seat;
                state.Deadline = Environment.TickCount64 + 15000;
                death.summonUltiChains();
            }
            if (cue.SkillId == DeathCaught)
            {
                int local = WorldSession?.id ?? 0;
                bool newlyCaught = victims.Has(local) && !state.Victims.Has(local);
                if (!state.Caught) death.destroySickles();
                state.Caught = true;
                state.Seat = seat;
                state.Victims = victims;
                state.Deadline = Environment.TickCount64 + 15000;
                if (newlyCaught && !WorldSync.IsLocalPlayerDowned()) death.startHeroChoke();
            }
            return true;
        }
        finally { state.Applying = false; }
    }

    private static void ClearSoulHold(Death death, SoulFight state)
    {
        if (death.isChokingHero) death.endHeroChoke();
        else
        {
            if (state.Protected) death.removeAllAffects(5);
            if (death.ultiChains is { } chains)
            {
                for (int i = 0; i < chains.length; i++)
                    if (chains.getDyn(i) is DeathChain { destroyed: false } chain) chain.destroy();
                chains.splice(0, chains.length);
            }
        }
        if (death.ultiDarkness is { } dark)
        {
            dark.parent?.removeChild(dark);
            death.ultiDarkness = null;
            if (death._level?.lDisp?.tgSmoke is { } smoke) smoke.alpha = 1;
            dc.ui.HUD.Class.ME?.show(null);
        }
    }

    private static void ResetSoulHold(SoulFight state)
    {
        state.Seat = 0;
        state.Touching = state.Victims = default;
        state.Protected = state.Caught = false;
        state.Deadline = 0;
    }

    private static void AbortSoulHold(Death death, SoulFight state)
    {
        ClearSoulHold(death, state);
        ResetSoulHold(state);
        if (death.soulUltimate is { destroyed: false, chargeF: > 0 } skill) skill.resetCharge();
        if (death.life <= 0 || OwnsOutro(death)) return;
        death.currentAction = death.nextAction = new DeathAction.None();
        death.resetSoulLevel();
        death.unlockAi();
    }
}

using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.atk;
using dc.tool.skill;
using SeamlessCoop.Ghost.GhostBase;
using Source = NetNode.QueenSource;
using Reaction = NetNode.QueenReaction;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class QueenFight
    {
        internal readonly QueenCombo Combo = new();
        internal readonly int[] LastWarning = new int[CoopParty.Capacity + 1];
        internal int Guard, NextWarning;
        internal (int Sequence, long Started) Grab;
        internal long SwingUntil, VolleyUntil;
        internal bool Swing;
        internal dc.Entity? Bullet;
    }

    private static readonly BossStateTable<Queen, QueenFight> QueenFights = new();
    [ThreadStatic] private static (OldMobSkill? Blade, int Sequence) _queenStrike;

    // The seven initMeleeAtk callbacks share the same result bookkeeping.
    // Skill proxies can be collected and recreated between prepare and impact.
    private static bool IsQueenBlade(ReadOnlySpan<char> id) => id is
        "ccQuickHigh" or "ccQuickLow" or "ccQuickFull" or "ccStrongComboA" or
        "ccStrongComboB" or "parryCounterAtk" or "removeRoot";

    // The grab starts this follow-up *inside* its hit callback. Sending its
    // prepare independently puts it before the grab release on the wire.
    private static bool IsQueenThrow(string id) => id is "throwHero"
        or OldSkillPreparePacketPrefix + "throwHero"
        or OldSkillChargeCompletePacketPrefix + "throwHero"
        or OldSkillExecutePacketPrefix + "throwHero";

    private static bool HasQueenVictim(Queen queen) =>
        !queen.destroyed && queen.grabbedHero is { destroyed: false, spr: not null } victim &&
        WorldSync.SameRuntimeObject(victim._level, queen._level);

    // Queen.onDamage uses both source class and the original carrier. Capture
    // those facts before ReplayGuestHit replaces the source with a ghost.
    private static Source ReadQueenSource(AttackData attack) => attack.source switch
    {
        Hero when attack.hasTag(17) && (attack.carrier != null || attack.hasTag(14)) => Source.Ranged,
        Hero when attack.hasTag(18) ||
            attack.carrier == null && !attack.hasTag(14) && !attack.hasTag(29) => Source.Melee,
        Hero => Source.Other,
        Active => Source.Turret,
        Pet or dc.en.pet.PetMob => Source.Pet,
        Grenade => Source.Grenade,
        _ => Source.None
    };

    private static void InstallQueenCombat()
    {
        Hook_Queen.initOffensiveSkills += (orig, queen) =>
        {
            orig(queen);
            if (queen.throwHeroSkill is not { } skill) return;
            // The hero can also be released mid-charge. Both callbacks use
            // grabbedHero directly, even when the grab was already interrupted.
            if (skill.dynOnCharging is { } tick)
                skill.dynOnCharging = ratio =>
                {
                    if (HasQueenVictim(queen)) tick.Invoke(ratio);
                };
            if (skill.dynOnChargeComplete is { } finish)
                skill.dynOnChargeComplete = () =>
                {
                    if (HasQueenVictim(queen)) finish.Invoke();
                };
        };
        Hook_Queen.releaseGrabbedHero += (orig, queen) =>
        {
            if (queen.grabbedHero != null && !HasQueenVictim(queen))
                queen.grabbedHero = null;
            else orig(queen);
        };
        Hook_Queen.onDamage += (orig, queen, attack) =>
        {
            orig(queen, attack);
            var hit = _guestImpact;
            if (hit.Source.QueenAttack == Source.None || queen.destroyed ||
                !WorldSync.SameRuntimeObject(queen, hit.Target) || !WorldSync.SameRuntimeObject(attack, hit.Attack) ||
                attack.source is Hero or Active or Pet or dc.en.pet.PetMob or Grenade ||
                queen.attackReceivedMemory is not { } memory) return;
            switch (hit.Source.QueenAttack)
            {
                case Source.Melee: memory.melee++; break;
                case Source.Ranged: memory.ranged++; break;
                case Source.Other: memory.other++; break;
                case Source.Turret: memory.turret++; break;
                case Source.Pet: memory.pet++; break;
                case Source.Grenade: memory.grenade++; break;
            }
        };
        Hook_Queen.resetAttackDealtMemory += (orig, queen) =>
        {
            orig(queen);
            if (QueenFights.TryGetValue(queen, out var fight)) fight.Combo.Reset();
        };
        Hook_OldMobSkill.onTouchEntity += OnQueenBlade;
        Hook_Queen.detectedUrgentThreat += DetectQueenThreat;
    }

    private static void RecordQueenCue(Queen queen, string id, int sequence)
    {
        if (sequence <= 0) return;
        var fight = QueenFights.GetOrCreateValue(queen);
        if (id == OldSkillChargeCompletePacketPrefix + "grabHero")
            fight.Grab = (sequence, Environment.TickCount64);
        else if (fight.Grab.Sequence > 0 && sequence > fight.Grab.Sequence)
            fight.Grab = default;
        if (id == OldSkillPreparePacketPrefix + "parry")
            fight.Guard = sequence;
        else if (WorldSession is { IsHost: true } &&
                 id.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal) &&
                 IsQueenBlade(id.AsSpan(OldSkillChargeCompletePacketPrefix.Length)))
            fight.Combo.Released(sequence);
    }

    private static void OnQueenBlade(Hook_OldMobSkill.orig_onTouchEntity orig, OldMobSkill skill, dc.Entity target)
    {
        if (target is not (Hero or GhostKing) || skill.owner is not Queen queen ||
            !IsQueenBlade(skill.id?.ToString()) || WorldSession is not { } net)
        {
            orig(skill, target);
            return;
        }
        // The ordinary ghost damage guard returns Miss. Skip the entire blade
        // callback for this proxy so the native post-hit branch cannot count it.
        if (target is GhostKing) return;
        if (net.IsHost || !WorldSync.SameRuntimeObject(target, WorldSync.me) ||
            _queenStrike.Sequence <= 0 || !WorldSync.SameRuntimeObject(skill, _queenStrike.Blade) ||
            queen.attackDealtMemory is not { } memory)
        {
            orig(skill, target);
            return;
        }

        int seq = _queenStrike.Sequence;
        int hit = memory.hit, parry = memory.parried, dodge = memory.dodged;
        int roll = memory.rolledAcross, away = memory.gotAway;
        orig(skill, target);
        if (queen.destroyed || !WorldSync.SameRuntimeObject(memory, queen.attackDealtMemory)) return;
        // Read the game's actual branches. A partial parry can register both
        // hit and parried, and a roll through the blade is a subtype of dodge.
        Reaction result = memory.hit > hit ? memory.parried > parry ? Reaction.HitAndParried : Reaction.Hit
            : memory.parried > parry ? Reaction.Parried
            : memory.dodged <= dodge ? default
            : memory.rolledAcross > roll ? Reaction.RolledAcross
            : memory.gotAway > away ? Reaction.GotAway : Reaction.Dodged;
        if (result != default) SendQueenReaction(net, queen, result, seq);
    }

    private static void SendQueenReaction(NetNode net, Queen queen, Reaction result, int sequence)
    {
        if (sequence <= 0 || net.IsHost || queen.destroyed || queen.life <= 0 || OwnsOutro(queen) ||
            !TryGetMobSyncId(queen, out var id) || !TryGetCurrentLevelIdentityToken(out int generation)) return;
        var update = new NetNode.MobEventUpdate(id, GetWorldX(queen), GetWorldY(queen), 0,
            SingleEvent(FormattableString.Invariant($"queen|{(int)result}|{sequence}")),
            BuildMobStateTypeSignature(queen), generation);
        net.SendMobEvents(SingleUpdate(update));
    }

    private static void ApplyQueenReaction(NetNode.MobAttack cue)
    {
        Queen? queen;
        lock (Sync) queen = ResolveTrackedMobBySyncIdLocked(cue.Index) as Queen;
        int seat = cue.TargetUserId;
        if (queen is not { destroyed: false, ready: true, life: > 0 } || OwnsOutro(queen) ||
            WorldSession is not { IsHost: true, WaitingForBossScene: false } ||
            queen.get_isInCutScreenPhase() || cue.Data == null ||
            !CoopParty.IsGuest(seat)) return;
        var result = (Reaction)cue.Data.Value;
        var fight = QueenFights.GetOrCreateValue(queen);
        if (result is Reaction.Swing or Reaction.Volley or Reaction.Counter or Reaction.Grabbed)
        {
            if (ResolveHostPlayerCombatEntity(seat) is not { } attacker ||
                !IsPreservablePlayerCombatTargetForMob(queen, attacker) ||
                !WorldSync.SameRuntimeObject(queen._level, attacker._level)) return;
            if (result == Reaction.Grabbed)
            {
                var grab = fight.Grab;
                if (grab.Sequence != cue.AttackSeq) return;
                fight.Grab = default;
                if (Environment.TickCount64 - grab.Started > 500 || queen.grabbedHero != null ||
                    queen.getChargingOldSkill() != null || queen.throwHeroSkill is not { destroyed: false } pose)
                    return;
                // Use the Queen's normal wind-up so she cannot start a backdash
                // half way through the guest's throw. No proxy or local Hero is
                // assigned here. The guarded victim callbacks run only on that guest.
                pose.prepare(null);
                return;
            }
            if (result == Reaction.Counter)
            {
                if (cue.AttackSeq != fight.Guard || queen.parrySkill is not { chargeF: > 0 } parry ||
                    queen.parryCounterAtk is not { destroyed: false } counter) return;
                fight.Guard = 0;
                // Recoil and player control lock already happened on the victim.
                // Run only the Queen's half of the parry here.
                parry.interrupt();
                queen.lookAt(attacker);
                counter.prepareOnOwnerTarget(null, null);
                return;
            }
            if (cue.AttackSeq <= fight.LastWarning[seat]) return;
            fight.LastWarning[seat] = cue.AttackSeq;
            if (result == Reaction.Swing && Math.Abs(attacker.cx - queen.cx) <= 12 &&
                Math.Abs(attacker.cy - queen.cy) <= 6)
                fight.SwingUntil = Environment.TickCount64 + 120;
            else if (result == Reaction.Volley && WorldSync.SameRuntimeObject(attacker, queen.nemesisTarget))
                fight.VolleyUntil = Environment.TickCount64 + 120;
            return;
        }
        if (queen.attackDealtMemory is not { } memory || !fight.Combo.Accept(cue.AttackSeq, seat)) return;
        if (result is Reaction.Hit or Reaction.HitAndParried) memory.hit++;
        if (result is Reaction.Parried or Reaction.HitAndParried) memory.parried++;
        if (result is Reaction.Dodged or Reaction.RolledAcross or Reaction.GotAway) memory.dodged++;
        if (result == Reaction.RolledAcross) memory.rolledAcross++;
        if (result == Reaction.GotAway) memory.gotAway++;
    }

    // Only the owning machine has the real weapon and its current attack area.
    // Warn once per swing. The host still decides whether and when to defend.
    private static void ObserveQueenThreat(NetNode net, Queen queen)
    {
        if (WorldSync.me is not { destroyed: false, life: > 0, weaponsManager: { } weapons } hero ||
            net.WaitingForBossScene || WorldSync.IsLocalPlayerDowned() || OwnsOutro(queen) ||
            queen.get_isInTutorialPhase() || queen.get_isInCutScreenPhase() ||
            !WorldSync.SameRuntimeObject(queen._level, hero._level)) return;
        var fight = QueenFights.GetOrCreateValue(queen);
        bool swing = weapons.hasChargingWeapon() &&
                     weapons.findChargingWeapon() is { destroyed: false, item: { } item } weapon &&
                     item.isGroup(4) && weapon.isPlayingAttackAnim() &&
                     (weapon.areas == null || weapon.canHit(queen, null));
        if (swing && !fight.Swing)
            SendQueenReaction(net, queen, Reaction.Swing, ++fight.NextWarning);
        fight.Swing = swing;

        if (!WorldSync.SameRuntimeObject(queen.nemesisTarget, hero) || queen.repelBulletSkill == null) return;
        var bullets = queen.getIncomingEnemyBullets();
        if (bullets is { length: > 0 } && bullets.getDyn(0) is Bullet { destroyed: false } next)
        {
            if (!WorldSync.SameRuntimeObject(fight.Bullet, next))
                SendQueenReaction(net, queen, Reaction.Volley, ++fight.NextWarning);
            fight.Bullet = next;
        }
        else fight.Bullet = null;
    }

    private static bool DetectQueenThreat(Hook_Queen.orig_detectedUrgentThreat orig, Queen queen)
    {
        if (orig(queen)) return true;
        if (WorldSession is not { IsHost: true, WaitingForBossScene: false } ||
            !QueenFights.TryGetValue(queen, out var fight) || queen.destroyed || !queen.ready ||
            queen.get_isInTutorialPhase() || queen.get_isInCutScreenPhase() || OwnsOutro(queen) ||
            queen.attackReceivedMemory is not { } memory) return false;
        long now = Environment.TickCount64;
        if (now < fight.SwingUntil && memory.melee > queen.parrySkillInf?.props?.count &&
            queen.parrySkill is { destroyed: false } parry && parry.isReady())
        {
            fight.SwingUntil = 0;
            queen.interruptSkills();
            return parry.prepare(null);
        }
        if (now < fight.VolleyUntil && memory.ranged > queen.repelBulletSkillInf?.props?.count &&
            queen.repelBulletSkill is { destroyed: false } repel && repel.isReady())
        {
            fight.VolleyUntil = 0;
            return repel.prepare(null);
        }
        return false;
    }

    private static bool ReportQueenCounter(OldMobSkill skill, NetNode? net)
    {
        if (skill.owner is not Queen queen || net is not { IsHost: false, IsAlive: true, HasRemote: true } ||
            !WorldSync.SameRuntimeObject(skill, queen.parryCounterAtk) || IsClientNetworkAttackReplayAllowed(queen))
            return false;
        if (QueenFights.TryGetValue(queen, out var fight) && fight.Guard > 0)
        {
            SendQueenReaction(net, queen, Reaction.Counter, fight.Guard);
            fight.Guard = 0;
        }
        return true;
    }
}

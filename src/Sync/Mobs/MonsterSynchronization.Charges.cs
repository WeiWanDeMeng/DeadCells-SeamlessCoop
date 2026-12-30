using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.skill;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Plain OldSkill ticks independently of Mob AI. Reset pending wind-ups
    // once on the game thread before the guest waits to return to the menu.
    // interrupt() itself can read a departed player in dynOnInterrupt.
    internal static void CancelDisconnectedGuestCharges()
    {
        static void CancelIn(dc.pr.Level? level)
        {
            if (level is not { destroyed: false, entities: { } entities }) return;
            for (int i = 0; i < entities.length; ++i)
            {
                if (entities.getDyn(i) is not Mob { destroyed: false, oldSkills: { } skills }) continue;
                for (int j = 0; j < skills.length; ++j)
                    if (skills.getDyn(j) is OldSkill { destroyed: false, chargeF: > 0 } skill)
                        skill.resetCharge();
            }
        }

        var game = dc.pr.Game.Class.ME;
        CancelIn(game?.curLevel);
        if (game?.subLevels is not { } layers) return;
        for (int i = 0; i < layers.length; ++i)
            if (layers.getDyn(i) is dc.pr.Level layer && !WorldSync.SameRuntimeObject(layer, game.curLevel))
                CancelIn(layer);
    }

    // In these skills charge completion itself moves the attacker, arms
    // contact, or creates a hit. Suppressing execute alone is too late.
    // Match the owner and skill together: e.g. other "charge" skills only
    // animate here, and several teleports have separate replay protocols.
    private static bool DefersChargeImpact(Mob mob, string id, OldSkill skill) =>
        skill is OldMobSkill && skill.chargeMaxF > 0 && mob switch
        {
            BatDasher => id is "charge" or "multiCharge1",
            Harpy or Fugitive or ThrowableMushroom => id == "charge",
            Buer => id is "rush" or "superRush",
            SpikedSatyr or BootlegSwordsman => id == "roll",
            Shield => id == "dash",
            KingsFinger => id is "shieldCharge" or "stomp" or "jumpBack",
            Enforcer => id == "shieldBash",
            Minimoth => id == "shockWave",
            Blobby => id == "bodySlam",
            Comboter => id is "slash0" or "slash1" or "slash2",
            Tick => id == "jumpOver",
            MamaTick => id is "change position" or "change side" or "harvest",
            Pitcher => id == "throwRock",
            Spiker => id == "spikes",
            U28_Steal => id is "cc" or "ccWithoutRun" or "cc2" or "cc3",
            U28_VacuumCleaner => id is "megaPunch" or "groundSpikes",
            _ => false
        };

    private static bool IsPlainCharge(Mob mob, string? id) =>
        mob is BatDasher && id is "multiCharge2" or "multiCharge3" ||
        mob is Beholder && id is "dash" or Spikes or MegaSpikes ||
        mob is TimeKeeper && id == "smokeBomb" ||
        mob is TimeKeeperBot && id is "dash" or "smokeBomb";

    private static bool HasPlainCharge(Mob? mob) => mob is BatDasher or TimeKeeperBot or TimeKeeper or Beholder;

    private static bool IsReplicaPlainCharge(Mob? mob, OldSkill? skill) =>
        mob != null && HasPlainCharge(mob) && skill is not OldMobSkill &&
        IsPlainCharge(mob, skill?.id?.ToString()) && WorldSession is { IsHost: false } && IsSyncMob(mob);

    private static void GuardChargeImpacts(Mob mob)
    {
        if (mob.destroyed || mob.oldSkills is not { } skills) return;
        for (int i = 0; i < skills.length; i++)
        {
            if (skills.getDyn(i) is not OldSkill { destroyed: false } skill ||
                skill is not OldMobSkill && !HasPlainCharge(mob) ||
                skill.id?.ToString() is not { } id ||
                !DefersChargeImpact(mob, id, skill) && !IsPlainCharge(mob, id) ||
                skill.dynOnChargeComplete is not { } begin) continue;
            if (mob is Spiker && id == "spikes" || mob is U28_VacuumCleaner && id == "groundSpikes")
                WatchSpikeCharge(mob, skill);
            skill.dynOnChargeComplete = () =>
            {
                if (!CanUpdateCharge(mob) || !CanUseAttack(skill, skill.owner, mob)) return;
                if (WorldSession is { IsHost: false } && IsSyncMob(mob) &&
                    !WorldSync.SameRuntimeObject(_bossRelease, skill)) return;
                if (mob is Fugitive lancer && WorldSession != null && !HasFugitiveCharge(lancer)) return;
                // The gorger also checks its melee target after spawning the
                // spikes. A target that left the room is no longer usable.
                if (mob is U28_VacuumCleaner && id == "groundSpikes" && WorldSession is { } net &&
                    (net.IsHost ? !RefreshWeaponTarget(mob) :
                        mob.aTarget is not { destroyed: false } target ||
                        !WorldSync.SameRuntimeObject(target._level, mob._level))) return;
                begin.Invoke();
            };
        }
    }

    // Plain OldSkill has separate prepare and execute cues for each leg.
    private static bool TryReplayPlainCharge(Mob mob, ClientMobAttackIntent intent)
    {
        if (!HasPlainCharge(mob)) return false;
        string packet = intent.SkillId, id = MovementAction(packet);
        if (!IsPlainCharge(mob, id)) return false;
        if (!CanUpdateCharge(mob) || !IsInHeroRoom(mob) || !DoesLevelMatchCurrentIdentityLocked(mob._level) ||
            !TryGetMobOldSkill(mob, id, out var skill) || skill is OldMobSkill) return true;
        bool prepare = packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal);
        if (!prepare && !packet.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal)) return true;
        RegisterClientNetworkAttackExecuted(mob);
        TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
        bool needStart = prepare;
        if (mob is Beholder eye && id == "dash")
        {
            if (!ReadSkillCell(eye, intent.Data, out _, out _)) return true;
            needStart |= !EyeDashes.TryGetValue(eye, out var dash) || dash.Cell != intent.Data;
        }
        if (mob is TimeKeeperBot bot)
        {
            if (bot.isDashing) bot.endDash(true);
            if (intent.AttackDir is 1 or -1) bot.dir = intent.AttackDir;
            if (id == "dash")
            {
                // A fresh replica can receive the release before it saw the
                // reveal. The native wind-up computes the horizontal jump
                // distance, which would otherwise still be zero.
                if (bot.hidden) bot.reveal();
                needStart |= bot.dashCount <= 0;
                bot.dashCount = 1;
            }
            else
            {
                // The host selects a random platform before the smoke bomb.
                // The release callback reads this point unconditionally.
                if (!ReadSkillCell(bot, intent.Data, out var x, out var y)) return true;
                bot.smokebombDest = new dc.tool.CPoint(x, y);
            }
        }
        if (needStart)
        {
            skill.resetCoolDown();
            if (!skill.prepare(mob is Beholder && id == "dash" ? intent.Data : null) || prepare) return true;
        }
        if (mob is Beholder released && id == "dash") EyeDashes.Remove(released);
        if (!CanUpdateCharge(mob) || !CanUseAttack(skill, skill.owner, mob)) return true;
        var previous = _bossRelease;
        _bossRelease = skill;
        try
        {
            skill.chargeF = 0;
            TryInvokeOldSkillChargeComplete(skill);
            if (CanUpdateCharge(mob) && CanUseAttack(skill, skill.owner, mob))
            {
                skill.execute(null);
                if (mob is Beholder firing && id is Spikes or MegaSpikes)
                    BeginEyeBurst(firing, intent.ReleaseSequence, id == MegaSpikes);
            }
        }
        finally { _bossRelease = previous; }
        return true;
    }

    // Do not call stopSpin/stopCharge on a dying actor. They apply collision
    // reactions, manipulate sprites and restart timers the actor no longer owns.
    private static void ClearContactFlags(Mob mob)
    {
        switch (mob)
        {
            case Spinner spinner: spinner.spinning = false; break;
            case CastleKnight knight: knight.spinning = false; break;
            case BatDasher bat: bat.charging = false; bat.remainingDist = 0; break;
            case Harpy harpy: harpy.charging = false; harpy.remainingDist = 0; break;
            case TimeKeeperBot bot: bot.isDashing = false; bot.dashCount = 0; break;
        }
    }

    private static bool CanUpdateCharge(Mob mob) =>
        !mob.destroyed && mob.life > 0 && !mob.onDieDone &&
        mob.cd?.fastCheck != null && mob.spr != null && mob._level?.fx != null;

    private static void SendContactEnd(Mob mob, ContactSignal signal)
    {
        // A wall, stun or parry can end contact well before its normal timer.
        if (WorldSession is { IsHost: true } && CanUpdateCharge(mob))
            TrySendHostMobAttack(mob, ContactChange, false, (int)signal);
    }

    private static void InstallChargeHooks()
    {
        InstallGroundWindups();
        // Mob.init calls the concrete initSkills before it returns.
        Hook_Mob.init += (orig, mob) =>
        {
            orig(mob);
            if (mob is not (MamaTick or U28_VacuumCleaner)) GuardChargeImpacts(mob);
        };
        // Mama Tick replaces its whole skill list on each phase change.
        // In particular, change side does not exist during the eye phase.
        Hook_MamaTick.initSkills += (orig, tick) =>
        {
            orig(tick);
            GuardChargeImpacts(tick);
        };
        // Collecting gold replaces both the punch and the spike callbacks.
        Hook_U28_VacuumCleaner.initSkills += (orig, gorger) =>
        {
            orig(gorger);
            GuardChargeImpacts(gorger);
        };

        // Each override continues past Mob.fixedUpdate's pending-death check.
        // Guard the outermost callback, including late collision/stop callbacks.
        Hook_Spinner.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Spinner.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Spinner.stopSpin += (orig, m) =>
        {
            if (!CanUpdateCharge(m) || !m.spinning) return;
            orig(m);
            SendContactEnd(m, ContactSignal.StopSpin);
        };
        Hook_CastleKnight.fixedUpdate += (orig, m) =>
        {
            // Spin contact has its own cinematic test after Mob.fixedUpdate.
            using var scene = new CombatSceneScope(m);
            if (CanUpdateCharge(m)) orig(m);
        };
        Hook_CastleKnight.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_CastleKnight.stopSpin += (orig, m) =>
        {
            if (!CanUpdateCharge(m) || !m.spinning) return;
            orig(m);
            SendContactEnd(m, ContactSignal.StopSpin);
        };
        Hook_BatDasher.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_BatDasher.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_BatDasher.stopCharge += (orig, m) =>
        {
            if (!CanUpdateCharge(m) || !m.charging) return;
            orig(m);
            SendContactEnd(m, ContactSignal.StopDash);
        };
        Hook_Harpy.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Harpy.stopCharge += (orig, m) =>
        {
            if (!CanUpdateCharge(m) || !m.charging) return;
            orig(m);
            SendContactEnd(m, ContactSignal.StopDash);
        };
        Hook_TimeKeeperBot.prepareDashAttk += (orig, m) =>
        {
            // Reveal can also run locally. Only the host rolls the dash count.
            if (CanUpdateCharge(m) && (WorldSession is not { IsHost: false } || !IsSyncMob(m))) orig(m);
        };
        Hook_TimeKeeperBot.prepareSmokebomb += (orig, m) =>
        {
            if (CanUpdateCharge(m) && (WorldSession is not { IsHost: false } || !IsSyncMob(m))) orig(m);
        };
        Hook_TimeKeeperBot.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_TimeKeeperBot.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_TimeKeeperBot.onDashing += (orig, m) => { if (CanUpdateCharge(m) && m.isDashing) orig(m); };
        Hook_TimeKeeperBot.endDash += (orig, m, interrupt) =>
        {
            if (!CanUpdateCharge(m)) return;
            // Vanilla decrements the counter and prepares another dash for
            // ANY nonzero value. Send the stop before that next prepare.
            if (WorldSession is { IsHost: false } && IsSyncMob(m)) m.dashCount = 1;
            else if (m.isDashing) SendContactEnd(m, ContactSignal.StopDash);
            orig(m, interrupt);
        };
        Hook_Buer.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Buer.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Buer.rushUpdate += (orig, m, super) => { if (CanUpdateCharge(m)) orig(m, super); };
        Hook_Buer.stopRush += (orig, m, wall, dir) => { if (CanUpdateCharge(m)) orig(m, wall, dir); };
        Hook_Buer.stopSRush += (orig, m, wall, dir) => { if (CanUpdateCharge(m)) orig(m, wall, dir); };
        Hook_SpikedSatyr.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_SpikedSatyr.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_SpikedSatyr.stopRoll += (orig, m, wall, dir) => { if (CanUpdateCharge(m)) orig(m, wall, dir); };
        Hook_Minimoth.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Minimoth.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Minimoth.stopRoll += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Fugitive.dropDown += DropFugitivePair;
        Hook_Fugitive.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Fugitive.postUpdate += (orig, m) =>
        {
            if (!CanUpdateCharge(m)) return;
            bool falling = m.hasGravity && m.sprYOffset > 0;
            orig(m);
            if (falling && !m.destroyed && m.sprYOffset <= 0 &&
                WorldSession is { IsHost: true, HasRemote: true } && IsSyncMob(m)) ForceEnemyState(m);
        };
        Hook_Fugitive.onChargeEnd += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Shield.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_KingsFinger.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_KingsFinger.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Bull.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Bull.interruptCharge += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_AggressiveZombie.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_AggressiveZombie.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_AggressiveZombie.stopEverything += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_AggressiveZombie.stopJumping += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_StompSkeleton.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_StompSkeleton.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_StompSkeleton.stopHellStomp += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_StompSkeleton.stopMove += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_StompSkeleton.shockWaveHit += (orig, m, x, y, info) => { if (CanUpdateCharge(m)) orig(m, x, y, info); };

        // These areas are checked on subsequent physics ticks or landings,
        // even when no OldSkill is charging any more.
        Hook_Shocker.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Shocker.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Enforcer.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Enforcer.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Enforcer.stopEverything += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Duelist.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Duelist.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Duelist.stopEverything += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_BootlegSwordsman.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_ThrowableMushroom.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_ThrowableMushroom.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Comboter.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Comboter.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_U28_Steal.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_U28_Steal.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_PirateChief.doSlash += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Zombie.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Zombie.applyJumpHit += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Rat.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_Rat.applyJumpHit += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_LeapingDuelyst.fixedUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
        Hook_LeapingDuelyst.postUpdate += (orig, m) => { if (CanUpdateCharge(m)) orig(m); };
    }
}

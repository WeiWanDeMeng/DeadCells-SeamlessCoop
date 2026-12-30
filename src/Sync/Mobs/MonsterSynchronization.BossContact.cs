using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.collector;
using dc.en.mob.boss.death;
using dc.tool.skill;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// Ordered on the same reliable stream as mob skill releases. A reversal
// belongs to the current charge, never to a timer left by the preceding one.
internal enum ContactStage { Idle, Shield, Pause, Dash, Spin, Combo }
// Zero is reserved for a missing attack payload on the wire.
internal enum ContactSignal { StopShield = 1, PauseShield, ResumeLast, ResumePair, StopDash, StopSpin, StopCombo, StopGaze, StopFrenzy }

internal sealed class ContactWindow
{
    private ContactStage _stage;

    internal ContactSignal? Change(ContactStage next, int legs = 1)
    {
        var old = _stage;
        _stage = next;
        if (old == next) return null;
        if (next == ContactStage.Pause) return ContactSignal.PauseShield;
        if (old == ContactStage.Pause && next == ContactStage.Shield)
            return legs == 2 ? ContactSignal.ResumePair : ContactSignal.ResumeLast;
        return old switch
        {
            ContactStage.Shield or ContactStage.Pause => ContactSignal.StopShield,
            ContactStage.Dash => ContactSignal.StopDash,
            ContactStage.Spin => ContactSignal.StopSpin,
            ContactStage.Combo => ContactSignal.StopCombo,
            _ => null
        };
    }

    internal bool AcceptTurn(ContactSignal signal)
    {
        bool waiting = _stage == ContactStage.Pause;
        _stage = signal == ContactSignal.PauseShield ? ContactStage.Pause : ContactStage.Idle;
        return waiting && signal is ContactSignal.ResumeLast or ContactSignal.ResumePair;
    }
}

public partial class MobsSynchronization
{
    private const string ContactChange = "@contact:change";
    private const int ShieldRun = 134217728;
    private const int ShieldWait = 1845493760;
    private const int CollectorSpin = 25165824;
    private const int CollectorRush = 27262976;
    private const int CollectorThrust = -1577058304;
    private const int QueenLunge = 33554432;
    private const int QueenThrust = -1533018112;
    private const int ScytheCombo = 752877568;
    private static readonly ConditionalWeakTable<Mob, ContactWindow> ContactWindows = new();

    private static void InstallBossContact()
    {
        InstallMedusaGaze();
        Hook_Collector.initSkills += (orig, boss) =>
        {
            orig(boss);
            if (boss.bigStompSkill is { } stomp)
            {
                WatchSpikeCharge(boss, stomp);
                if (stomp.dynOnExecute is { } impact)
                    stomp.dynOnExecute = ratio =>
                    {
                        if (WorldSession is not { IsHost: false })
                        {
                            impact.Invoke(ratio);
                            return;
                        }
                        // The stomp schedules its ceiling drops on the boss
                        // delayer. Preserve its spikes and impact, but leave
                        // the delayed random launches on the host timeline.
                        var timeline = boss.delayer;
                        var local = new dc.libs.Delayer(60);
                        try
                        {
                            boss.delayer = local;
                            impact.Invoke(ratio);
                        }
                        finally
                        {
                            boss.delayer = timeline;
                            local.destroy();
                        }
                    };
            }
            if (boss.throwBombSkill is not { dynOnCharging: { } aim } bomb) return;
            if (bomb.dynOnExecute is { } release)
                bomb.dynOnExecute = ratio =>
                {
                    var previous = _throwingBomb;
                    _throwingBomb = boss;
                    try { release.Invoke(ratio); }
                    finally { _throwingBomb = previous; }
                };
            // A disconnect clears the target before the old level stops
            // ticking. No active session does not imply a valid target.
            bomb.dynOnCharging = ratio =>
            {
                if (HasBombTarget(boss)) aim.Invoke(ratio);
            };
        };
        // Later summoning rooms also have periodic ceiling drops independent
        // of bigStomp. Aimed throws already carry their own landing cell.
        Hook_Collector.spawnBomb += (orig, boss) =>
        {
            if (WorldSession is not { IsHost: false }) orig(boss);
        };
        Hook_CollectorBomb.init += (orig, bomb) =>
        {
            orig(bomb);
            if (WorldSession is not { IsHost: true, HasRemote: true } || bomb.destroyed ||
                bomb.collector is not { ready: true, destroyed: false, phase: >= 1 and <= 4 } owner ||
                WorldSync.SameRuntimeObject(owner, _throwingBomb) ||
                bomb.cx is < 0 or >= 1024 || bomb.cy is < 0 or >= 1024) return;
            var fraction = Math.Clamp((int)Math.Round(bomb.xr * 511), 0, 511);
            TrySendHostMobAttack(owner, CollectorDrop, false,
                ((owner.phase - 1) << 29) | (bomb.cx << 19) | (bomb.cy << 9) | fraction);
        };
        Hook_CollectorBomb.throwUsingFakePhysics += (orig, bomb, x, y) =>
        {
            if (WorldSession is not { } net || bomb.collector is not { destroyed: false } boss)
            {
                orig(bomb, x, y);
                return;
            }
            if (!net.IsHost && WorldSync.SameRuntimeObject(_bossRelease, boss.throwBombSkill) &&
                ReadSkillCell(boss, _bombCell, out int cx, out int cy))
                orig(bomb, cx, cy);
            else orig(bomb, x, y);
            if (net.IsHost)
                TrySendHostMobAttack(boss, OldSkillExecutePacketPrefix + "throwBomb", false, SkillCell((int)x, (int)y));
        };

        Hook_KingsHand.initSkills += (orig, boss) =>
        {
            orig(boss);
            var shield = boss.getOldSkill("shieldCharge".AsHaxeString());
            if (shield?.dynOnChargeComplete is not { } begin) return;
            // The callback arms the wave BEFORE execute. A guest's charge
            // timer can finish even after the host interrupted its wind-up.
            shield.dynOnChargeComplete = () =>
            {
                if (WorldSession is { IsHost: false })
                {
                    if (!WorldSync.SameRuntimeObject(_bossRelease, shield)) return;
                    ClearPowerTimer(boss, ShieldWait);
                }
                begin.Invoke();
            };
        };

        Hook_TimeKeeper.endDash += (orig, boss, interrupt) =>
        {
            // The native method decrements the count and immediately prepares
            // another dash for ANY nonzero result (including -1). Each leg
            // already has its own prepare and execute from the host.
            if (WorldSession is { IsHost: false }) boss.curDashAttk = 1;
            orig(boss, interrupt);
        };
    }

    [ThreadStatic] private static int? _bombCell;
    [ThreadStatic] private static Collector? _throwingBomb;
    private const string CollectorDrop = "@collector:ceiling";

    private static void ReceiveCollectorDrop(Collector boss, NetNode.MobAttack cue)
    {
        if (!boss.ready || boss.life <= 0 || !IsInHeroRoom(boss) || !DoesLevelMatchCurrentIdentityLocked(boss._level) ||
            cue.Data is not int raw || raw <= 0 || (raw >> 29) + 1 != boss.phase) return;
        int x = (raw >> 19) & 1023, y = (raw >> 9) & 1023;
        if (boss._level.map is not { } map || x >= map.wid || y >= map.hei) return;
        var bomb = new CollectorBomb(boss, x, y) { xr = (raw & 511) / 511d };
        bomb.init();
    }

    private static bool HasBombTarget(Collector boss) =>
        !boss.destroyed && boss.aTarget is { destroyed: false } target && boss._level?.map != null &&
        WorldSync.SameRuntimeObject(boss._level, target._level);

    // v35 constructs both of the Collector's skills with the id "throwBomb".
    // Compare the actual instance before serializing, even for the wind-up.
    private static string ContactName(Mob mob, OldSkill? skill, string name) =>
        mob is Collector boss && name == "throwBomb" && WorldSync.SameRuntimeObject(boss.spinSkill, skill)
            ? "collectorSpin" : name;

    // These use plain OldSkill. Its local charge timer can finish before
    // the host, or never start because the previous cooldown is still live.
    // Run each damaging callback only on its confirmed @oldexec release.
    private static bool IsContactSkill(Mob mob, string? name) =>
        mob is TimeKeeper && name == "dash" ||
        mob is Collector && name is "throwBomb" or "collectorSpin" or "smallDash" or "bigStomp" or "laserBeam";

    private static bool TryReplayContactSkill(Mob mob, ClientMobAttackIntent intent)
    {
        if (mob is not (TimeKeeper or Collector)) return false;
        string packet = intent.SkillId, name = MovementAction(packet);
        if (!IsContactSkill(mob, name)) return false;
        if (mob is not Boss { ready: true, life: > 0 } || mob._level?.fx == null ||
            !IsInHeroRoom(mob) || !DoesLevelMatchCurrentIdentityLocked(mob._level)) return true;

        OldSkill? skill = mob switch
        {
            TimeKeeper keeper => keeper.dashAttk,
            Collector boss when name == "collectorSpin" => boss.spinSkill,
            Collector boss when name == "throwBomb" => boss.throwBombSkill,
            Collector boss when name == "smallDash" => boss.smallDashSkill,
            Collector boss when name == "bigStomp" => boss.bigStompSkill,
            Collector { laserBeamArea: not null } boss when name == "laserBeam" => boss.laserBeamSkill,
            _ => null
        };
        if (skill == null || !CanUseAttack(skill, skill.owner, mob)) return true;
        RegisterClientNetworkAttackExecuted(mob);
        TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
        if (packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
        {
            // The native dash flips direction at the start of the telegraph.
            // The host sends its direction after that flip.
            if (mob is TimeKeeper tk)
            {
                if (tk.isDashing) tk.endDash(true);
                if (intent.AttackDir is 1 or -1) tk.dir = -intent.AttackDir;
                tk.curDashAttk = 1;
            }
            skill.resetCoolDown();
            if (mob is Collector && name == "bigStomp")
            {
                if (skill.chargeF > 0) skill.resetCharge();
                if (skill.prepare(null)) BeginSpikeWarning(mob, intent.ReleaseSequence, skill);
                else EndSpikeWarning(mob);
                return true;
            }
            skill.prepare(null);
            return true;
        }
        if (!packet.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal)) return true;
        if (name == "throwBomb" && !ReadSkillCell(mob, intent.Data, out _, out _)) return true;
        if (intent.AttackDir is 1 or -1) mob.dir = intent.AttackDir;
        if (skill.chargeF > 0)
        {
            skill.chargeF = 0;
            TryInvokeOldSkillChargeComplete(skill);
        }
        var previous = _bossRelease;
        var cell = _bombCell;
        _bossRelease = skill;
        _bombCell = intent.Data;
        try { skill.execute(null); }
        finally { _bossRelease = previous; _bombCell = cell; }
        return true;
    }

    private static ContactStage ReadContact(Mob mob) => mob switch
    {
        KingsHand or KingsFinger when HasWallTimer(mob, ShieldRun) =>
            HasWallTimer(mob, ShieldWait) ? ContactStage.Pause : ContactStage.Shield,
        TimeKeeper { isDashing: true } => ContactStage.Dash,
        Queen when HasWallTimer(mob, QueenLunge) => ContactStage.Dash,
        Collector when HasWallTimer(mob, CollectorSpin) => ContactStage.Spin,
        Collector when HasWallTimer(mob, CollectorRush) => ContactStage.Dash,
        Death when HasWallTimer(mob, ScytheCombo) => ContactStage.Combo,
        _ => ContactStage.Idle
    };

    private static void ObserveHostContact(Mob mob)
    {
        if (mob is not (KingsHand or KingsFinger or TimeKeeper or Collector or Queen or Death) ||
            mob.destroyed || mob.life <= 0 || WorldSession is not { IsHost: true }) return;
        var state = ContactWindows.GetOrCreateValue(mob);
        var next = ReadContact(mob);
        var change = state.Change(next, mob is KingsHand hand ? hand.shieldChargeCpt : 1);
        if (!change.HasValue) return;
        TrySendHostMobAttack(mob, ContactChange, false, (int)change.Value);
    }

    private static void ReceiveContactChange(Mob mob, NetNode.MobAttack cue)
    {
        if (cue.Data is not int data || mob.life <= 0 || !IsInHeroRoom(mob) ||
            !DoesLevelMatchCurrentIdentityLocked(mob._level)) return;
        var signal = (ContactSignal)data;
        if (mob is KingsHand or KingsFinger)
        {
            if (signal is < ContactSignal.StopShield or > ContactSignal.ResumePair) return;
            var state = ContactWindows.GetOrCreateValue(mob);
            bool resume = state.AcceptTurn(signal);
            if (signal is ContactSignal.StopShield or ContactSignal.PauseShield)
            {
                ClearPowerTimer(mob, ShieldRun);
                ClearPowerTimer(mob, ShieldWait);
                if (mob is KingsHand hand) hand.shieldChargeCpt = 0;
                return;
            }
            if (!resume || cue.Dir is not (1 or -1) ||
                !CanReplayMovement(mob) && !IsInitializedArenaActor(mob) ||
                !TryGetMobOldSkill(mob, "shieldCharge", out var shield)) return;

            // Only re-arm the original contact timer. No second wind-up,
            // attack area, SFX or projectile. The actual turn may be a parry
            // rather than a wall, so keep the host's remaining leg count.
            var previous = _bossRelease;
            _bossRelease = shield;
            try
            {
                mob.dir = cue.Dir;
                TryInvokeOldSkillChargeComplete(shield);
                if (mob is KingsHand king) king.shieldChargeCpt = signal == ContactSignal.ResumePair ? 2 : 1;
            }
            finally { _bossRelease = previous; }
            return;
        }

        switch (mob)
        {
            case Medusa snake when signal == ContactSignal.StopFrenzy && snake.getChargingOldSkill() == null:
                snake.frenzyMissed = snake.frenzyMissedMax;
                snake.spr?.get_anim()?.stopWithStateAnims();
                break;
            case Medusa medusa when signal == ContactSignal.StopGaze && HasWallTimer(medusa, GazeTimer):
                ClearPowerTimer(medusa, GazeTimer);
                medusa.medusaLookEnd();
                break;
            case BatDasher { charging: true } bat when signal == ContactSignal.StopDash:
                bat.stopCharge();
                break;
            case Harpy { charging: true } harpy when signal == ContactSignal.StopDash:
                harpy.stopCharge();
                break;
            case Spinner { spinning: true } spinner when signal == ContactSignal.StopSpin:
                spinner.stopSpin();
                break;
            case CastleKnight { spinning: true } knight when signal == ContactSignal.StopSpin:
                knight.stopSpin();
                break;
            case TimeKeeperBot { isDashing: true } bot when signal == ContactSignal.StopDash:
                bot.endDash(true);
                break;
            case TimeKeeper { isDashing: true, dashAttk: not null, spr: not null } keeper when signal == ContactSignal.StopDash:
                keeper.endDash(true);
                break;
            case Queen when signal == ContactSignal.StopDash:
                // stopDash also modifies the current animation stack, which
                // may already belong to the next skill on a replica.
                ClearPowerTimer(mob, QueenLunge);
                ClearPowerTimer(mob, QueenThrust);
                break;
            case Collector when signal == ContactSignal.StopDash:
                ClearPowerTimer(mob, CollectorRush);
                ClearPowerTimer(mob, CollectorThrust);
                break;
            case Collector collector when signal == ContactSignal.StopSpin:
                if (HasWallTimer(mob, CollectorSpin) && collector._level?.fx != null)
                    collector.stopSpin();
                break;
            case Death death when signal == ContactSignal.StopCombo && HasWallTimer(mob, ScytheCombo):
                ClearPowerTimer(death, ScytheCombo);
                death.scytheComboFx?.kill();
                death.scytheComboFx = null;
                break;
        }
    }
}

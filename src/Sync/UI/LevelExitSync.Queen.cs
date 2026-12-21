using System.Diagnostics;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.ltrap;
using SeamlessCoop.Mobs.MobsSynchronization;

namespace SeamlessCoop.MultiplayerModUI.LevelExit;

public partial class LevelExitSync
{
    // Keep the real exit as the network key (including for spectators). Only
    // move the vote and its display to the foot of the lift that crosses it.
    private PulleyAttachPoint? _queenPlate;
    private ExitToQueenTrigger? _queenGate;
    private long _queenAscentStarted;

    private bool WaitingOnQueenPulley =>
        _waitingPassage == null && _queenPlate is { destroyed: false } && _queenGate is { destroyed: false } gate &&
        _localDoorKey == ExitKey(gate);

    private void LocateQueenPulley(ExitToQueenTrigger gate)
    {
        var level = gate._level;
        if (level.map?.id?.ToString() != "T_Queen") return;
        var entities = level.entities;
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not PulleyAttachPoint { destroyed: false, linkedTrap: { destroyed: false } rope } plate ||
                !ServantStage.CrossesQueenExit(plate.cy, rope.cy, gate.cy)) continue;
            _queenGate = gate;
            _queenPlate = plate;
            return;
        }
    }

    private Entity VoteLocation(Entity target) =>
        target is ExitToQueenTrigger && _queenPlate is { destroyed: false } plate &&
        LobbySession.NetRef is { IsAlive: true, HasRemote: true } ? plate : target;

    private bool IsQueenPlate(PulleyAttachPoint plate)
    {
        if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true } ||
            plate._level?.map?.id?.ToString() != "T_Queen" ||
            !WorldSync.SameRuntimeObject(plate._level, WorldSync.me?._level)) return false;
        if (!WorldSync.SameRuntimeObject(_lastLevel, plate._level)) ResetLevelState(plate._level);
        EnsureExitTargetCandidates(plate._level);
        return _queenGate is { destroyed: false } && WorldSync.SameRuntimeObject(plate, _queenPlate);
    }

    private void HookQueenPulley()
    {
        Hook_PulleyAttachPoint.trigger += (orig, plate, by) =>
        {
            if (by is Ghost.GhostBase.GhostKing) return;
            var local = WorldSync.SameRuntimeObject(by, WorldSync.me);
            if (local && WorldSync.IsLocalPlayerDowned()) return;
            if (!DeferQueenPull(plate, local)) orig(plate, by);
        };
        // A direct grab can enter the climbing pose in trigger and start
        // the pull independently in trigger_execute. Defer both until commit.
        Hook_Pulley.trigger += (orig, rope, x, y, fromHero) =>
        {
            if (rope.triggerPlate is { } plate && DeferQueenPull(plate, fromHero.IsNull || fromHero.Value)) return;
            orig(rope, x, y, fromHero);
        };
        Hook_Pulley.trigger_execute += (orig, rope, fromHero, x, y) =>
        {
            if (rope.triggerPlate is { } plate && DeferQueenPull(plate, fromHero.IsNull || fromHero.Value)) return;
            orig(rope, fromHero, x, y);
        };
        // Attacks can otherwise break the latch before anyone steps on it.
        Hook_Entity.applyAttackResult += (orig, victim, hit) =>
        {
            if (victim is not PulleyAttachPoint plate || !IsQueenPlate(plate)) orig(victim, hit);
        };
        Hook_ExitToQueenTrigger.trigger += (orig, gate, by) =>
        {
            if (_queenAscentStarted != 0 && WorldSync.SameRuntimeObject(gate, _queenGate))
            {
                if (WorldSync.me is { } hero && WorldSync.SameRuntimeObject(by, hero))
                    TriggerExitTransition(gate, hero, () => orig(gate, hero));
                return;
            }
            HandlePassage(gate, by, () => orig(gate, by));
        };
    }

    private bool DeferQueenPull(PulleyAttachPoint plate, bool fromHero)
    {
        if (!IsQueenPlate(plate) || _queenAscentStarted != 0) return false;
        if (!fromHero || _localPressed || _transitionDoorKey.Length != 0 || _queenGate is not { used: false } gate ||
            WorldSync.me is not { } hero || WorldSync.IsLocalPlayerDowned() ||
            !IsEntityInsideExitCircle(hero, plate)) return true;
        HandleExitTargetActivate(gate, hero, () => gate.trigger(hero), null);
        return true;
    }

    private bool StartQueenAscent(ExitToQueenTrigger gate, Hero hero)
    {
        if (_queenAscentStarted != 0)
        {
            _queenAscentStarted = 0;
            return false;
        }
        if (_waitingPassage != null || WorldSync.IsLocalPlayerDowned() ||
            !WorldSync.SameRuntimeObject(gate, _queenGate) ||
            _queenPlate is not { destroyed: false, active: true, linkedTrap: { destroyed: false, triggered: false } } plate)
            return false;

        _queenAscentStarted = Stopwatch.GetTimestamp();
        _transitionDoorKey = ExitKey(gate);
        ApplyLocalTimerPause(false);
        hero.cancelVelocities();
        hero.setPosCase(plate.cx, plate.cy, 0.5, 1.0);
        plate.trigger(hero);
        return true;
    }

    private bool AscendingToQueen(Hero hero)
    {
        if (_queenAscentStarted == 0) return false;
        // The native pull normally hits the upper trigger in about a second.
        // A missed contact must not strand a peer after an accepted commit.
        if (_queenGate is not { destroyed: false } gate)
        {
            _queenAscentStarted = 0;
            return false;
        }
        if (Stopwatch.GetElapsedTime(_queenAscentStarted).TotalSeconds >= 3)
            TriggerExitTransition(gate, hero, null);
        return true;
    }
}

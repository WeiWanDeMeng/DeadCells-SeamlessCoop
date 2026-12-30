using dc.en.mob.boss;
using dc.tool.skill;
using ModCore.Utilities;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string QueenCutSkill = "splitScreenTest";
    private const string QueenCutNow = "@queen:now";
    [ThreadStatic] private static (Queen? Owner, QueenSlice? Line) _drawingCut;

    private static void InstallQueenCuts()
    {
        dc.Hook_Fx.queenCutLine += (orig, fx, line) =>
        {
            if (_drawingCut.Owner is { destroyed: false } queen &&
                WorldSync.SameRuntimeObject(queen._level?.fx, fx))
            {
                // This exact object goes into activeCutLines and the delayed
                // hit callback. Change it before the warning is displayed.
                if (_drawingCut.Line is { } host)
                {
                    line.centerX = host.X;
                    line.centerY = host.Y;
                    line.angle = host.Angle;
                }
                else _drawingCut.Line = new(line.centerX, line.centerY, line.angle);
            }
            orig(fx, line);
        };
    }

    private static void ExecuteQueenCut(Hook_OldMobSkill.orig_execute orig, Queen queen, OldMobSkill skill, double? ratio)
    {
        if (queen.bossLevel is not (2 or 4 or 6))
        {
            orig(skill, ratio);
            return;
        }
        if (!ChooseCutTarget(queen)) return;
        int phase = queen.bossLevel;
        var previous = _drawingCut;
        _drawingCut = (queen, null);
        try
        {
            orig(skill, ratio);
            if (_drawingCut.Line is { } cut && !queen.destroyed)
                TrySendHostMobAttack(queen, cut.Encode(), false, phase);
        }
        finally { _drawingCut = previous; }
    }

    private static bool ChooseCutTarget(Queen queen)
    {
        // The native generator reads nemesisTarget before it emits a line.
        // A downed or disconnected target can vanish during this barrage.
        if (queen.nemesisTarget is { } current && IsPreservablePlayerCombatTargetForMob(queen, current)) return true;
        if (WorldSession is { IsHost: true }) RefreshWeaponTarget(queen);
        if (queen.aTarget is { } target && IsPreservablePlayerCombatTargetForMob(queen, target))
            queen.nemesisTarget = target;
        else if (WorldSync.me is { destroyed: false, life: > 0 } hero &&
                 WorldSync.SameRuntimeObject(hero._level, queen._level) && !WorldSync.IsLocalPlayerDowned())
            queen.nemesisTarget = hero;
        else return false;
        return true;
    }

    private static bool ReplayQueenCut(Queen queen, ClientMobAttackIntent intent)
    {
        if (intent.SkillId == QueenCutNow)
        {
            // In the final wave vanilla can shorten the charge when its
            // target enters the safe spot. Only the host chooses that time.
            if (queen.bossLevel == 6 && queen.ready && queen.delayer is { } timeline)
            {
                var key = "cutScreen".AsHaxeString();
                double remaining = timeline.getNextDelayF(key);
                if (remaining > 0) timeline.modifyDelayF(key, -remaining);
            }
            return true;
        }
        if (!intent.SkillId.StartsWith(QueenSlice.Prefix, StringComparison.Ordinal)) return false;
        if (!queen.ready || queen.life <= 0 || queen._level?.map is not { } map ||
            !QueenSlice.TryRead(intent.SkillId, intent.Data, queen.bossLevel, out var cut) ||
            cut.X < -360 || cut.Y < -216 || cut.X > map.wid * MobFoot.Cell + 360 ||
            cut.Y > map.hei * MobFoot.Cell + 216) return true;

        var replay = new ClientMobAttackIntent(OldSkillChargeCompletePacketPrefix + QueenCutSkill,
            false, null, intent.TargetUserId, intent.AttackDir) { ReleaseSequence = intent.ReleaseSequence };
        var previous = _drawingCut;
        _drawingCut = (queen, cut);
        try { ProcessClientOldSkillExecute(queen, QueenCutSkill, replay); }
        finally { _drawingCut = previous; }
        return true;
    }
}

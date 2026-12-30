using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class QueenPose
    {
        internal int Level;
        internal bool InPlace;
        internal bool Gravity;
    }

    private static readonly ConditionalWeakTable<Queen, QueenPose> QueenPoses = new();
    [ThreadStatic] private static Queen? _confirmedQueen;

    private static void InstallQueenLevels()
    {
        InstallQueenCuts();
        InstallQueenCombat();
        dc.cine.Hook_FakeHeroDeath.hitQueenFor += (orig, scene, amount) =>
        {
            // This script writes life directly. The ordinary player damage
            // path is deliberately disabled while another seat watches it.
            orig(scene, amount);
            if (WorldSession is { IsHost: false } net && amount > 0 &&
                WorldSync.SameRuntimeObject(scene, dc.pr.Game.Class.ME?.curCine) &&
                TryGetCurrentLevelIdentityToken(out int generation))
                net.ReportQueenStrike(generation);
        };
        Hook_Queen.fixedUpdate += (orig, queen) =>
        {
            bool finalCut = queen.lastCutReady && queen.bossLevel == 6 && WorldSession != null;
            if (finalCut && WorldSession is { IsHost: false }) queen.lastCutReady = false;
            orig(queen);
            if (WorldSession is { IsHost: false } client && !queen.destroyed && queen.ready && queen.life > 0)
                ObserveQueenThreat(client, queen);
            if (WorldSession is not { IsHost: true } net || queen.destroyed || queen.life <= 0 ||
                !queen.ready || OwnsOutro(queen)) return;
            if (finalCut && !queen.lastCutReady && queen.bossLevel == 6)
                TrySendHostMobAttack(queen, QueenCutNow, false, 6);
            if (TryGetCurrentLevelIdentityToken(out int generation) && net.TakeQueenStrikes(generation) is > 0 and var strikes)
            {
                queen.life = (int)Math.Max(1L, queen.life - strikes * (long)(queen.maxLife * 0.02));
                ForceEnemyState(queen);
            }
            var pose = QueenPoses.GetOrCreateValue(queen);
            if (pose.Level == queen.bossLevel && pose.InPlace == queen.isInPlaceForCutScreen &&
                pose.Gravity == queen.hasGravity) return;
            pose.Level = queen.bossLevel;
            pose.InPlace = queen.isInPlaceForCutScreen;
            pose.Gravity = queen.hasGravity;
            ForceEnemyState(queen);
        };
    }

    internal static void AppendQueenState(List<string> parts, Mob mob)
    {
        if (mob is Queen queen)
            parts.Add((queen.isInPlaceForCutScreen, queen.hasGravity) switch
            {
                (true, true) => "qc:3", (true, false) => "qc:2", (false, true) => "qc:1", _ => "qc:0"
            });
    }

    internal static void ApplyQueenState(Mob mob, string[] parts, int? phase)
    {
        if (mob is not Queen queen || phase is not (>= 1 and <= 7) || phase < queen.bossLevel ||
            !queen.ready || OwnsOutro(queen)) return;
        foreach (var part in parts)
        {
            if (part is not ("qc:0" or "qc:1" or "qc:2" or "qc:3")) continue;
            var pose = QueenPoses.GetOrCreateValue(queen);
            if (pose.Level > phase.Value) return;
            pose.Level = phase.Value;
            pose.InPlace = part is "qc:2" or "qc:3";
            pose.Gravity = part is "qc:1" or "qc:3";
            ApplyQueenPose(queen, pose);
            return;
        }
    }

    private static void ApplyQueenPose(Queen queen, QueenPose pose)
    {
        if (pose.Level != queen.bossLevel) return;
        queen.isInPlaceForCutScreen = pose.InPlace;
        queen.hasGravity = pose.Gravity;
    }

    private static bool AdvanceQueenLevel(Boss boss, int target)
    {
        if (boss is not Queen queen) return false;
        // Entering and leaving the slash sequence both rebuild the skill list.
        // Never replay skipped volleys or run the client's independent AI.
        var previous = _confirmedQueen;
        _confirmedQueen = queen;
        try
        {
            MarkClientBossPresentationLease(queen);
            queen.bossLevel = target - 1;
            WithClientNetworkAttackReplayContext(queen, queen.bossLevelUp);
            if (!queen.destroyed && QueenPoses.TryGetValue(queen, out var pose)) ApplyQueenPose(queen, pose);
        }
        finally { _confirmedQueen = previous; }
        return true;
    }
}

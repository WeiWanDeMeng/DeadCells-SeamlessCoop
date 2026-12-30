using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.pr;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class ReplicaLevel
    {
        public int Requested;
    }

    private static readonly BossStateTable<Boss, ReplicaLevel> ReplicaLevels = new();
    private static WeakReference<dc.GameCinematic>? _keeperTransition;

    // The Time Keeper uses the base GameCinematic class for both the
    // transformation and the defeat. Track only the one created by level-up.
    internal static bool IsKeeperTransition(dc.GameCinematic cine) =>
        _keeperTransition != null && _keeperTransition.TryGetTarget(out var transition) &&
        WorldSync.SameRuntimeObject(cine, transition);

    // The cinematic starts synchronously. The network barrier is published
    // on the next update, possibly after more hits in the same batch.
    private static bool KeeperChangingPhase(Mob mob) =>
        mob is TimeKeeper && Game.Class.ME?.curCine is { destroyed: false } cine && IsKeeperTransition(cine);

    // The Giant stores its thresholds on the eye. Its own list is empty.
    private static int LevelStepCount(Boss boss) => boss is Giant giant
        ? giant.eye?.levelUpSteps?.length ?? 0
        : boss.levelUpSteps?.length ?? 0;

    internal static bool UsesBossLevels(Boss boss) =>
        boss is not (Collector or GardenerBoss or KingsHand) && LevelStepCount(boss) > 0;

    private static void InstallBossLevels()
    {
        InstallArenaPhases();
        InstallBossPulses();
        InstallCollectorSync();
        InstallQueenLevels();
        InstallGiantParts();
        InstallServantStages();
        // The native check samples local HP, nemesisTarget and AI locks.
        // A replica has a permanent AI lock and can also predict an early hit.
        // Only the host decides whether the current step's condition is met.
        Hook_Boss.checkForLevelUp += (orig, boss) =>
        {
            if (WorldSession is { } net && UsesBossLevels(boss) &&
                (!net.IsHost || net.WaitingForBossScene || OwnsOutro(boss))) return;
            orig(boss);
        };
        Hook_Boss.bossLevelUp += (orig, boss) =>
        {
            // A delayed final slash can otherwise advance a replica a second
            // time after the host has already confirmed the next phase.
            if (boss is Queen && WorldSession is { IsHost: false } &&
                !WorldSync.SameRuntimeObject(_confirmedQueen, boss)) return;
            var previous = Game.Class.ME?.curCine;
            if (boss is Beholder eye && WorldSession is { IsHost: true })
            {
                var prior = _levellingEye;
                _levellingEye = eye;
                try { orig(boss); }
                finally { _levellingEye = prior; }
            }
            else orig(boss);
            if (WorldSession is not { } net || boss.destroyed || boss.life <= 0) return;
            if (boss is TimeKeeper && Game.Class.ME?.curCine is { destroyed: false } scene &&
                !WorldSync.SameRuntimeObject(previous, scene))
                _keeperTransition = new(scene);
            if (net.IsHost) ForceEnemyState(boss);
        };
        Hook_TimeKeeper.doLevelUp += (orig, keeper) =>
        {
            if (WorldSession is not { IsHost: false })
            {
                orig(keeper);
                return;
            }
            // This also runs from a delayed cinematic callback. Let the native
            // radius skill finish and call endLevelUp exactly once.
            if (keeper.destroyed || keeper.isBeaten || keeper.life <= 0 || OwnsOutro(keeper)) return;
            MarkClientBossSkillCallbackLease(keeper);
            WithClientNetworkAttackReplayContext(keeper, () => orig(keeper));
        };
    }

    internal static void ConfirmBossLevel(Boss boss, int level)
    {
        if (WorldSession is not { IsHost: false } || boss.destroyed || level <= boss.bossLevel ||
            !UsesBossLevels(boss)) return;
        // Conjunctivius advances once on crossing each threshold and
        // once more when the last tentacle of the wave dies.
        int maximum = 1 + LevelStepCount(boss) * (boss is Beholder or Queen ? 2 : 1);
        if (level > maximum) return;
        var state = ReplicaLevels.GetOrCreateValue(boss);
        state.Requested = System.Math.Max(level, state.Requested);
    }

    private static void AdvanceReplicaLevel(Boss boss)
    {
        if (!ReplicaLevels.TryGetValue(boss, out var state) || state.Requested <= boss.bossLevel ||
            boss.destroyed || boss.life <= 0 || !boss.isReady() || OwnsOutro(boss) ||
            WorldSync.IsLocalBossIntroCineActive() || (IsMobCulledLocally(boss) && !IsInitializedArenaActor(boss))) return;

        int target = state.Requested;
        state.Requested = 0;
        if (AdvanceArenaLevel(boss, target) || AdvanceQueenLevel(boss, target)) return;
        if (boss is Behemoth or TimeKeeper)
        {
            // A late full snapshot may span several steps. Only enter the
            // current one. Replaying intermediate roars or volleys stacks locks.
            boss.bossLevel = target - 1;
            MarkClientBossPresentationLease(boss);
            WithClientNetworkAttackReplayContext(boss, boss.bossLevelUp);
        }
        else
        {
            // Other bosses can spawn adds, reset hands or switch arenas in
            // onBossLevelUp. Those actions have their own host-owned messages.
            Bosses.BossReflection.TryInterruptMobSkills(boss);
            boss.bossLevel = target;
            if (boss is Beholder eye && target is >= 1 and <= 7)
            {
                // A full snapshot can arrive before the interrupt cue.
                StopEyeVolley(eye);
                // Mirror only the attack parameters from Beholder.onBossLevelUp.
                // Even phases keep the previous set during the tentacle wave.
                // A late snapshot can skip that phase. Never replay the camera
                // lock, spawn tentacles or restart an in-flight volley here.
                (eye.numSpikesThrowed, eye.numShootSpikes, eye.speedBreathing) = target switch
                {
                    1 or 2 => (4, 1, 10),
                    3 or 4 => (4, 2, 8),
                    5 or 6 => (5, 3, 6),
                    _      => (6, 4, 3)
                };
            }
            if (boss is Dooku dooku && target >= 3 &&
                dooku.getOldSkill("shadowStep".AsHaxeString()) is { } step)
                step.chargeMul = dooku.speedMultiplier;
        }
    }
}

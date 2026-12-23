using dc.en;
using dc.en.mob;
using GiantEye = dc.en.mob.boss.giant.Eye;
using dc.en.mob.boss;
using dc.tool.atk;
using dc.pr;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The host confirms the start of the native defeat script. MOBDIE is its
    // consequence, not an instruction to jump over the script on a slower peer.
    private static readonly List<Mob> PlayingOutros = new();
    private static readonly HashSet<(int, string)> BegunOutros = new();
    private static bool _replayingOutro;
    private static (TimeKeeper Boss, dc.GameCinematic Scene)? _keeperExit;

    internal static TimeKeeper? KeeperExitingIn(dc.GameCinematic scene) =>
        _keeperExit is { } exit && WorldSync.SameRuntimeObject(scene, exit.Scene) ? exit.Boss : null;

    private static void InstallBossOutros()
    {
        Hook_Behemoth.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_Beholder.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_Dooku.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_DookuBeast.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp), VampireKillerSeat(boss, attack));
        Hook_GardenerBoss.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_KingsHand.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_MamaTick.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_Queen.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        Hook_TimeKeeper.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => FinishTimeKeeper(boss, () => orig(boss, attack, hp)));
        dc.en.mob.Hook_Medusa.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        dc.en.mob.boss.giant.Hook_Eye.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        dc.en.mob.boss.death.Hook_Death.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        dc.en.mob.Hook_AmazonBrutal.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        dc.en.mob.Hook_AmazonSurvival.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        dc.en.mob.Hook_AmazonTactic.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => orig(boss, attack, hp));
        dc.en.mob.boss.Hook_Collector.tryToPreventDeath += (orig, boss, attack, hp) =>
            OnFinisher(boss, () => CollectorFinisher(boss, attack, () => orig(boss, attack, hp)));
    }

    private static bool FinishTimeKeeper(TimeKeeper keeper, Func<bool> native)
    {
        if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true } ||
            keeper._level?.game is not { hero: { destroyed: false } hero } game || WorldSync.PartyDefeatActive)
            return native();

        // The native escape script uses the nemesis for the teleport, camera and
        // hero reaction. A combat target can be a temporary KingSkin or disappear.
        keeper.nemesisTarget = hero;
        // Vanilla otherwise stops after setting isBeaten and permanent immunity,
        // before it creates the scene. A spectator is still in the winning party.
        var previous = game.curCine;
        bool spectator = hero.onDieDone && WorldSync.IsLocalPlayerDowned();
        if (spectator) hero.onDieDone = false;
        bool prevented;
        try { prevented = native(); }
        finally { if (spectator && !hero.destroyed) hero.onDieDone = true; }
        // Both the phase change and escape use the untyped GameCinematic.
        // Only the escape created by this lethal hit owns the dialogue signal.
        if (prevented && !keeper.destroyed && keeper.isBeaten && game.curCine is { destroyed: false } scene &&
            !WorldSync.SameRuntimeObject(previous, scene))
            _keeperExit = (keeper, scene);
        return prevented;
    }

    private static bool OnFinisher(Mob boss, Func<bool> native, int whipSeat = 0)
    {
        if (_replayingOutro || LobbySession.NetRef is not { IsAlive: true, HasRemote: true } net)
            return native();
        if (OwnsOutro(boss)) return true;
        if (boss is AmazonBase servant)
            return FinishServant(net, servant, native);
        if (!net.IsHost) return DeferPredictedBossOutro(boss) || native();
        if (!TryGetCurrentLevelIdentityToken(out int generation)) return native();
        TryGetMobSyncId(boss, out int id);
        string kind = boss.GetType().Name;
        var game = Game.Class.ME;
        var level = game?.curLevel?.map?.id?.ToString();
        if (string.IsNullOrEmpty(level)) return native();
        bool final = boss is Queen or DookuBeast or dc.en.mob.boss.Collector;
        // Collector can reject a lethal hit in earlier phases. Only its actual
        // onLastHit script counts. The lighthouse chase has a similar life cap.
        var previous = game!.curCine;
        bool prevented = native();
        var scene = game.curCine;
        if (scene == null || scene.destroyed || WorldSync.SameRuntimeObject(previous, scene) ||
            (!prevented && !IsGiantOutro(boss, scene))) return prevented;
        int branch = EndingSync.CaptureBranch(scene);
        if (final && !game.isBossRush() && !game.isTraining())
        {
            if (boss is DookuBeast && level == "DookuArena") branch = whipSeat;
            EndingSync.BeginFinale();
        }
        if (!boss.destroyed) PlayingOutros.Add(GiantOwner(boss) ?? boss);
        WorldSync.AllowVictoryControls(boss, net);
        net.SendStory(level, generation, id, kind, branch);
        WorldSync.Instance?.Logger.Information("[Outro] host {Kind} id={Id} scene={Scene} branch={Branch}",
            kind, id, scene.GetType().Name, branch);
        return prevented;
    }

    // The eye sets its life back to one and returns false even when the
    // native defeat script starts. The script drives the entire Giant.
    private static bool IsGiantOutro(Mob mob, dc.GameCinematic? scene) =>
        mob is GiantEye && scene is dc.cine.GiantDeath or dc.cine.GiantDeath4;

    private static bool OwnsOutro(Mob? mob)
    {
        if (mob is AmazonBase && ServantSceneActive()) return true;
        if (mob == null || PlayingOutros.Count == 0) return false;
        var owner = GiantOwner(mob) ?? mob;
        foreach (var item in PlayingOutros)
            if (WorldSync.SameRuntimeObject(owner, item)) return true;
        return false;
    }

    private static void ClearOutros()
    {
        _keeperExit = null;
        PlayingOutros.Clear();
        BegunOutros.Clear();
        _servantTransition = null;
    }

    internal static bool ReplayOutro(NetNode net, int generation, int index, string kind, int branch)
    {
        if (net.IsHost || !TryGetCurrentLevelIdentityToken(out int current) || current != generation)
            return false;
        if (BegunOutros.Contains((index, kind))) return true;
        var actorKind = ServantStage.Decode(kind, out var step);
        Mob? mob = null;
        lock (Sync)
        {
            if (index > 0 && IdToMob.TryGetValue(index, out var exact) && !exact.destroyed &&
                exact.GetType().Name == actorKind) mob = exact;
            else
            {
                foreach (var candidate in trackedMobs)
                {
                    if (candidate.destroyed || candidate.GetType().Name != actorKind) continue;
                    if (mob != null) return false;
                    mob = candidate;
                }
            }
        }
        if (mob == null || mob.destroyed || mob.onDieDone || OwnsOutro(mob)) return false;
        if (WorldSync.IsLocalBossIntroCineActive()) return false;
        var game = Game.Class.ME;
        if (game == null || !WorldSync.SameRuntimeObject(game.curLevel, mob._level)) return false;
        if (mob is AmazonBase servant)
            return ReplayServant(servant, step, index, kind, game);
        BegunOutros.Add((index, kind));
        WorldSync.AllowVictoryControls(mob, net);
        TryWakeMobForForcedSimulation(mob);
        TryUnlockClientMobAiAuthority(mob);
        int previous = Math.Max(1, mob.life);
        var owner = GiantOwner(mob) ?? mob;
        PlayingOutros.Add(owner);
        bool started = false;
        try
        {
            _replayingOutro = true;
            if (mob is (Queen or DookuBeast or dc.en.mob.boss.Collector) &&
                !game.isBossRush() && !game.isTraining()) EndingSync.BeginFinale();
            if (mob is GiantEye) EndingSync.ReplayBranch = branch;
            var attack = AttackUtils.Class.createFromEntity(game.hero, 0);
            mob.life = 0;
            RunWithAuthoritativeClientMobDie(mob, () =>
            {
                if (mob is dc.en.mob.boss.Collector collector)
                {
                    collector.onLastHit();
                    started = true;
                    return;
                }
                started = mob switch
                {
                    Behemoth b => b.tryToPreventDeath(attack, previous),
                    Beholder b => b.tryToPreventDeath(attack, previous),
                    Dooku b => b.tryToPreventDeath(attack, previous),
                    DookuBeast b => b.tryToPreventDeath(attack, previous),
                    GardenerBoss b => b.tryToPreventDeath(attack, previous),
                    KingsHand b => b.tryToPreventDeath(attack, previous),
                    MamaTick b => b.tryToPreventDeath(attack, previous),
                    Queen b => b.tryToPreventDeath(attack, previous),
                    TimeKeeper b => b.tryToPreventDeath(attack, previous),
                    dc.en.mob.Medusa b => b.tryToPreventDeath(attack, previous),
                    GiantEye b => b.tryToPreventDeath(attack, previous) || IsGiantOutro(b, game.curCine),
                    dc.en.mob.boss.death.Death b => b.tryToPreventDeath(attack, previous),
                    _ => false
                };
            });
            if (started && owner is Giant giant)
            {
                // Eye.tryToPreventDeath resets both actions. A replica never
                // ran the native grounded action, so its reset skips onRecover.
                RetireGiantPlatform(giant.leftHand);
                RetireGiantPlatform(giant.rightHand);
            }
            if (started && mob is DookuBeast && branch == net.id && CoopParty.IsGuest(branch) &&
                IsDraculaFinale(game))
                QueueVampireKillerAchievement(game);
            WorldSync.Instance?.Logger.Information("[Outro] guest {Kind} id={Id} scene={Scene} branch={Branch} started={Started}",
                kind, index, game.curCine?.GetType().Name, branch, started);
        }
        catch (Exception ex)
        {
            WorldSync.Instance?.Logger.Warning(ex, "[Outro] failed to begin {Kind}", kind);
        }
        finally
        {
            _replayingOutro = false;
            EndingSync.ReplayBranch = null;
            if (!started)
            {
                PlayingOutros.Remove(owner);
                if (!mob.destroyed) mob.life = previous;
            }
        }
        return true;
    }
}

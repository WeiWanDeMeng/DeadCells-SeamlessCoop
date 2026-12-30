using dc.en.mob;
using dc.pr;
using dc.tool.atk;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed record ServantScene(dc.GameCinematic Cine, AmazonBase Actor, ServantStep Step)
    {
        internal readonly ServantDeathWait Wait = new();
    }

    private static ServantScene? _servantTransition;
    [ThreadStatic] private static dc.level.Marker? _servantRetreat;
    [ThreadStatic] private static (AmazonBase? Actor, bool AfterAi) _servantUpdate;

    // The three native entrances assign the arena flags only on their
    // last keyframes. A faster peer must not start a defeat script earlier.
    internal static bool IsServantTransition(dc.GameCinematic cine) =>
        cine is dc.cine.EnterLighthouse or dc.cine.IntroduceAmazonTactic or dc.cine.IntroduceAmazonBrutal
            or dc.cine.StartAmazonSurvivalBossFight or dc.cine.StartAmazonTacticBossFight
            or dc.cine.StartAmazonBrutalBossFight ||
        _servantTransition is { } scene && WorldSync.SameRuntimeObject(scene.Cine, cine);

    private static void RememberServantScene(dc.GameCinematic cine, AmazonBase sister, ServantStep step)
    {
        _servantTransition = new(cine, sister, step);
        if (step == ServantStep.Final && !sister.destroyed) PlayingOutros.Add(sister);
    }

    // Only the last sister's script waits for the death sprite's onEnd.
    // A stopped/replaced animation leaves that callback unreachable. The
    // native queue still owns kill(), rewards, dialogue and opening the exit.
    internal static void TickServantDeath(dc.GameCinematic cine)
    {
        if (_servantTransition is not { Step: ServantStep.Final } scene ||
            !WorldSync.SameRuntimeObject(scene.Cine, cine) || cine.destroyed ||
            Game.Class.ME is not { paused: false } game || !WorldSync.SameRuntimeObject(game.curCine, cine) ||
            WorldSync.PartyDefeatActive || WorldSync.IsMainLevelTransitionActive ||
            scene.Actor is not { destroyed: false, onDieDone: false, playingDeathAnim: true, life: 1 } sister ||
            !WorldSync.SameRuntimeObject(game.curLevel, sister._level) ||
            sister._level?.map?.id?.ToString() != "Lighthouse" ||
            cine.cm?.curQueue is not { length: > 0 } queue) return;

        var head = queue.getDyn(0);
        var step = head as Hashlink.Virtuals.virtual_f_s_t_ ??
            (head as HaxeDynObj)?.ToVirtual<Hashlink.Virtuals.virtual_f_s_t_>();
        if (step?.s?.ToString() != ServantDeathWait.Signal) return;

        // sendToGround normally restores both. A pending dive or wall
        // action can leave zero gravity even with physics enabled.
        if (!sister.hasGravity || sister.gravity <= 0 || sister.baseWeight <= 0)
        {
            sister.enableAllPhysics(Ref<bool>.Null);
            if (sister.gravity <= 0) sister.gravity = 0.065; // native landing gravity
        }

        var sprite = sister.spr;
        int frame = sprite is { destroyed: false } && sprite.groupName?.ToString() == "death"
            ? sprite.frame : -1;
        var action = scene.Wait.Observe(cine.framesToSec(cine.ftime), frame);
        if (action == ServantDeathWait.Action.Repair && sprite is { destroyed: false } &&
            sprite.get_anim() is { destroyed: false } anim)
        {
            anim.unsuspend();
            if (frame >= 0) anim.resumeCurrentAnim();
            else anim.play("death".AsHaxeString(), null, null).stopOnLastFrame(Ref<bool>.Null);
        }
        else if (action == ServantDeathWait.Action.Release)
        {
            cine.cm.signal(ServantDeathWait.Signal.AsHaxeString());
            WorldSync.Instance?.Logger.Information("[Outro] Recovered interrupted death animation for {Kind}",
                sister.GetType().Name);
        }
    }

    private static bool ServantSceneActive()
    {
        if (Game.Class.ME?.curCine is { destroyed: false } cine && IsServantTransition(cine)) return true;
        _servantTransition = null;
        return false;
    }

    private static void InstallServantStages()
    {
        InstallServantArrows();
        Hook_AmazonSurvival.onCooldownEnd += CheckFlailMiss;
        Hook_AmazonSurvival.behaviourAi += DecideFlailFollowUp;
        // This geometry query reads Game.hero for the ball and aTarget for
        // the height test. Use the same victim for both, only during the query.
        Hook_AmazonSurvival.touchHeroWreckingBall += (orig, sister) =>
            RemoteAim(sister) is { } target && sister._level?.game?.hero is { destroyed: false } hero
                ? Ghost.KingWeaponSupport.WithKingContext(hero, target, () => orig(sister))
                : orig(sister);
        InstallTowerFire();
        Hook_AmazonBrutal.cineDashPhaseSpinning += UpdateBladesEntrance;
        // During the chase a remote target can be between platforms when
        // the teleport charges. Vanilla ignores findTPSpotBehindHero's false
        // result and can consume the initial (0,0) as a real destination.
        Hook_AmazonBase.teleportCloseToHero += (orig, sister, behind) =>
        {
            orig(sister, behind);
            if (WorldSession is not { IsHost: true } || sister.destroyed || InServantFight(sister) ||
                sister._level?.map is not { } map || map.id?.ToString() != "Lighthouse" ||
                sister.teleportTo is { } point && (uint)point.cx < map.wid && (uint)point.cy < map.hei &&
                map.getRoomAt(point.cx, point.cy) != null) return;
            // Stay on this floor and let the next native attempt choose a
            // landing spot. Do not change scripted retreats or arena jumps.
            sister.teleportTo = new dc.tool.CPoint(sister.cx, sister.cy);
        };
        // The native second-fight retreat reads the marker in the hero's
        // room, then offsets it by the servant's room. A spectator or a
        // teammate on the stairs can be in a different room altogether.
        dc.level.Hook_Room.getMarker += (orig, room, kind, id, required) =>
            _servantRetreat is { } retreat && kind?.ToString() == "CustomSpot" &&
            id?.ToString() == "behindDoor" ? retreat : orig(room, kind, id, required);
        Hook_AmazonBase.checkForFleeDuringChase += (orig, sister) =>
        {
            if (WorldSession is not { } net) orig(sister);
            else if (net.IsHost && !InServantFight(sister)) orig(sister);
        };
        Hook_AmazonBase.fixedUpdate += (orig, sister) =>
        {
            // A late chase hit can land after the manager's one-time reset,
            // while the last sister is still travelling to the arena. She
            // would stay on the upper platform even as the only survivor.
            if (sister is { destroyed: false, life: > 0, fledChase: true } &&
                InServantFight(sister) && WorldSession != null && sister.inBossRoom() &&
                !OwnsOutro(sister) && !WorldSync.IsLocalBossIntroCineActive())
                sister.resetFledDuringChase();
            ReturnStrandedServant(sister);
            var previous = _servantUpdate;
            _servantUpdate = (sister, false);
            try { orig(sister); }
            finally { _servantUpdate = previous; }
        };
        Hook_AmazonBase.fleeDuringChase += (orig, sister) =>
        {
            orig(sister);
            if (WorldSession is { IsHost: true } && !sister.destroyed) ForceEnemyState(sister);
        };
        Hook_AmazonBase.resetFledDuringChase += (orig, sister) =>
        {
            orig(sister);
            if (WorldSession is { IsHost: true } && !sister.destroyed) ForceEnemyState(sister);
        };
    }

    private static bool InServantFight(AmazonBase sister) =>
        sister.inFirstBossFight || sister.inSecondBossFight || sister.inThirdBossFight;

    // In the native AI the teleport out of the wall spin clears dashPhase.
    // Replicas follow the host's position and skip that teleport. While the
    // flag survives, getChargingOldSkill reports dashAtk even with no timer
    // and rejects every blade hit. Only a confirmed melee cue ends the spin.
    private static void EndPreviousServantDash(AmazonBrutal sister, NetNode.MobAttack cue)
    {
        if (!sister.dashPhase || sister.playingDeathAnim || sister.playingPotionAnim ||
            !(cue.SkillId.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ||
              cue.SkillId.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal)) ||
            OldSkillAction(cue.SkillId) is not ("atkA" or "atkB" or "atkC") ||
            !IsInitializedArenaActor(sister) || !ValidSkillOrigin(sister, cue) ||
            sister.move == null || sister.cd?.fastCheck == null || sister.spr?.get_anim() == null) return;
        sister.stopDashPhase();
    }

    private static void UpdateBladesEntrance(Hook_AmazonBrutal.orig_cineDashPhaseSpinning orig, AmazonBrutal sister)
    {
        // Only the third entrance sets this cinematic dash. A fall return
        // can strand its wall target on a lower floor. Unlike the other two
        // sisters, Brutal.postUpdate keeps playing the spin even over death,
        // replacing the animation whose onEnd releases the entire party.
        if (WorldSession == null || sister._level?.map?.id?.ToString() != "Lighthouse" ||
            (!sister.playingDeathAnim && !sister.playingPotionAnim && sister.cineTargetWallPos != null &&
             sister._level.game?.curCine is dc.cine.StartAmazonBrutalBossFight { destroyed: false }))
        {
            orig(sister);
            return;
        }

        // Match the native landing cleanup without replaying the impact
        // or interrupting a combat dash, a potion or a defeat animation.
        const int cinematicDash = 511705088;
        ClearPowerTimer(sister, cinematicDash);
        sister.cineTargetWallPos = null;
        if (sister.playingDeathAnim || sister.playingPotionAnim || sister.spinning || sister.dashPhase) return;
        sister.cancelVelocities();
        sister.move?.stop();
        sister.hasGravity = true;
        sister.enableAllPhysics(Ref<bool>.Null);
        if (sister.spr?.groupName?.ToString() == "spinAtk")
            sister.spr.get_anim()?.stopWithStateAnims();
    }

    // The chase can move a sister to another floor before a slow client
    // finishes loading. The initial registry burst may then be gone, and the
    // normal spawn-radius check cannot identify her. Each Lighthouse manager
    // owns one fixed actor per role throughout the chase and all three fights.
    private static AmazonBase? BindLighthouseServantLocked(int id, string type, HashSet<dc.en.Mob>? reserved)
    {
        if (id <= 0 || !type.Contains("Amazon", StringComparison.Ordinal) ||
            currentLevel is not { isSubLevel: false } level || GetLevelTraceIdSafe(level) != "Lighthouse" ||
            IdToMob.ContainsKey(id) || s_clientMobRooms.TryGetValue(id, out int room) && room != 0 ||
            s_earlyMobDeaths.Contains(s_levelIdentityToken, id)) return null;

        AmazonBase? actor = null;
        foreach (var mob in trackedMobs)
        {
            if (mob is not AmazonBase { destroyed: false, manager: { } manager } sister ||
                !WorldSync.SameRuntimeObject(level, sister._level) || !DoesMobMatchStateType(sister, type)) continue;
            AmazonBase? native = sister switch
            {
                AmazonSurvival => manager.amazonSurvival,
                AmazonTactic => manager.amazonTactic,
                AmazonBrutal => manager.amazonBrutal,
                _ => null
            };
            if (native == null || !WorldSync.SameRuntimeObject(sister, native)) continue;
            if (actor != null || reserved?.Contains(sister) == true || MobToId.ContainsKey(sister) ||
                !IsStateRebindCandidateLocked(sister)) return null;
            actor = sister;
        }
        if (actor == null) return null;
        TryRebindTrackedMobSyncIdLocked(actor, id);
        s_clientMobRooms[id] = 0;
        hostMobTypeBySyncId[id] = type;
        return actor;
    }

    // After Mob.fixedUpdate the native AmazonBase update interrupts jumps
    // and requests a teleport solely on distance from the LOCAL hero (>50).
    // Keep the actual AI, attacks and scripted retreats out of this check.
    private static bool SkipServantRecall(AmazonBase sister)
    {
        if (!_servantUpdate.AfterAi || !WorldSync.SameRuntimeObject(_servantUpdate.Actor, sister) ||
            WorldSession is not { IsHost: true } || sister.fledChase || InServantFight(sister) ||
            sister._level?.map is not { } map || map.id?.ToString() != "Lighthouse" ||
            Game.Class.ME?.hero is not { } hero) return false;
        if (hero.cy > sister.cy || WorldSync.IsLocalPlayerDowned()) return true;
        if (sister.aTarget is { destroyed: false, life: > 0 } target &&
            Math.Abs(target.cx - sister.cx) < 25 && Math.Abs(target.cy - sister.cy) < 25) return true;
        // Kleio's emergency move reuses the last landing point, initially
        // (0,0). A stale landing can put her into a loop of self-teleports.
        return sister is AmazonBrutal && (sister.teleportTo is not { } point ||
            point.cx == sister.cx && point.cy == sister.cy ||
            (uint)point.cx >= map.wid || (uint)point.cy >= map.hei || map.getRoomAt(point.cx, point.cy) == null);
    }

    private static void ReturnStrandedServant(AmazonBase sister)
    {
        // A pending chase teleport can finish after the native arena placement.
        // Leave wall jumps and the upper waiting platform entirely to the AI.
        if (sister.destroyed || !InServantFight(sister) || sister.currentBossRoom is not { } room ||
            !ServantStage.FarOutside(sister.cx, sister.cy, room.x, room.y, room.wid, room.hei) ||
            sister.onDieDone || sister.life <= 0 || sister.endBossFightBool ||
            WorldSession is not { IsHost: true } || OwnsOutro(sister) || WorldSync.IsMainLevelTransitionActive ||
            Game.Class.ME is not { hero: { destroyed: false } hero } game || game.hasCinematic() ||
            sister._level?.map is not { } map || map.id?.ToString() != "Lighthouse" ||
            !WorldSync.SameRuntimeObject(hero._level, sister._level) ||
            !WorldSync.SameRuntimeObject(room, sister.manager?.currentHeroRoom) ||
            !WorldSync.SameRuntimeObject(room, map.getRoomAt(hero.cx, hero.cy))) return;
        bool required = false;
        var spot = room.getMarker("CustomSpot".AsHaxeString(), "bossSpot".AsHaxeString(), Ref<bool>.From(ref required));
        if (spot == null || (uint)spot.cx >= room.wid || (uint)spot.cy >= room.hei) return;
        sister.cancelVelocities();
        sister.setPosCase(room.x + spot.cx, room.y + spot.cy, .5, 1);
        ForceEnemyState(sister);
    }

    internal static string AppendServantState(AmazonBase sister, string payload)
    {
        var state = sister.fledChase ? "af:1" : "af:0";
        return payload.Length == 0 ? state : payload + "." + state;
    }

    internal static void ApplyServantState(AmazonBase sister, string payload)
    {
        if (WorldSession is not { IsHost: false } || OwnsOutro(sister)) return;
        var mark = payload.AsSpan(payload.LastIndexOf('.') + 1);
        if (mark is "af:1" && !sister.fledChase && !sister.inBossRoom() && !InServantFight(sister))
            sister.fleeDuringChase();
        else if (mark is "af:0" && sister.fledChase)
            sister.resetFledDuringChase();
    }

    private static bool FinishServant(NetNode net, AmazonBase sister, Func<bool> native)
    {
        if (!net.IsHost)
        {
            // The sisters derive directly from Mob. The usual Boss-only
            // prediction guard misses them and can start a second cinematic.
            MarkSuppressedClientBossDie(sister);
            sister.life = 1;
            return true;
        }
        var game = Game.Class.ME;
        var level = game?.curLevel?.map?.id?.ToString();
        if (game == null || string.IsNullOrEmpty(level) ||
            !TryGetCurrentLevelIdentityToken(out int generation)) return native();
        TryGetMobSyncId(sister, out int id);
        var previous = game.curCine;
        bool first = sister.inFirstBossFight, second = sister.inSecondBossFight, third = sister.inThirdBossFight;
        bool needsRetreat = second && sister.inBossRoom() && NeedsPartnerKnockdown(sister);
        var retreat = needsRetreat ? FindRetreatPoint(sister, game) : null;
        if (needsRetreat && retreat == null)
        {
            sister.life = 1;
            return true;
        }
        var previousRetreat = _servantRetreat;
        bool prevented;
        try
        {
            _servantRetreat = retreat;
            prevented = native();
        }
        finally { _servantRetreat = previousRetreat; }
        var scene = game.curCine;
        // Tactic returns false even when she starts her native cinematic.
        var step = ServantStage.Identify(first, second, third,
            scene is { destroyed: false } && !WorldSync.SameRuntimeObject(previous, scene),
            second && !sister.destroyed && !sister.inSecondBossFight && sister.life == 1);
        if (step == ServantStep.None) return prevented;
        if (step != ServantStep.Weaken) RememberServantScene(scene!, sister, step);
        string kind = ServantStage.Encode(sister.GetType().Name, step);
        net.SendStory(level, generation, id, kind, 0);
        if (!sister.destroyed) ForceEnemyState(sister);
        WorldSync.Instance?.Logger.Information("[Outro] host {Kind} id={Id}", kind, id);
        return prevented;
    }

    // In the second arena the native two-actor script checks the other
    // servant's knockdown timer and teleports the first behind the door.
    // Do not enter that script until the room marker and the preceding
    // knockdown have reached this player.
    private const int ServantDown = -1746927616;

    private static bool NeedsPartnerKnockdown(AmazonBase sister)
    {
        AmazonBase? other = sister is AmazonSurvival ? sister.manager?.amazonTactic : sister.manager?.amazonSurvival;
        return other is { destroyed: false, life: > 0 } &&
            (sister is not AmazonSurvival || other.didIntroduce) && !other.cd.fastCheck.exists(ServantDown);
    }

    private static dc.level.Marker? FindRetreatPoint(AmazonBase sister, Game game)
    {
        // Tactic dereferences the local room before getMarker can run.
        if (game.hero is not { } hero || hero._level?.map?.getRoomAt(hero.cx, hero.cy) == null)
            return null;
        var room = sister._level?.map?.getRoomAt(sister.cx, sister.cy);
        bool required = false;
        return room?.getMarker("CustomSpot".AsHaxeString(), "behindDoor".AsHaxeString(), Ref<bool>.From(ref required));
    }

    private static bool ReadyForServantStep(AmazonBase sister, ServantStep step, Game game)
    {
        // hasCinematic excludes the spectator's fake death scene.
        if (game.hasCinematic() || !sister.inBossRoom()) return false;
        if (step == ServantStep.First) return sister.inFirstBossFight;
        if (step == ServantStep.Final) return sister.inThirdBossFight || game.isBossRush() || game.isTraining();
        if (!sister.inSecondBossFight || sister.manager == null) return false;
        if (step == ServantStep.Second) return !NeedsPartnerKnockdown(sister);
        return NeedsPartnerKnockdown(sister);
    }

    private static bool ReplayServant(AmazonBase sister, ServantStep step, int index, string kind, Game game)
    {
        if (step == ServantStep.None) return true;
        if (!ReadyForServantStep(sister, step, game)) return false;
        var retreat = step == ServantStep.Weaken ? FindRetreatPoint(sister, game) : null;
        if (step == ServantStep.Weaken && retreat == null) return false;
        TryWakeMobForForcedSimulation(sister);
        TryUnlockClientMobAiAuthority(sister);
        var previous = Math.Max(1, sister.life);
        var previousCine = game.curCine;
        var previousRetreat = _servantRetreat;
        try
        {
            _replayingOutro = true;
            _servantRetreat = retreat;
            var attack = AttackUtils.Class.createFromEntity(game.hero, 0);
            // AmazonBase.onDie reads lastAtkData even on spectators.
            sister.lastAtkData ??= attack;
            sister.life = 0;
            RunWithAuthoritativeClientMobDie(sister, () => sister.tryToPreventDeath(attack, previous));
            if (game.curCine is { destroyed: false } scene && !WorldSync.SameRuntimeObject(previousCine, scene))
            {
                RememberServantScene(scene, sister, step);
            }
            else if (step != ServantStep.Weaken || sister.inSecondBossFight) return false;
            BegunOutros.Add((index, kind));
            WorldSync.Instance?.Logger.Information("[Outro] guest {Kind} id={Id}", kind, index);
            return true;
        }
        finally
        {
            _servantRetreat = previousRetreat;
            _replayingOutro = false;
            if (!sister.destroyed && sister.life <= 0 && !sister.onDieDone) sister.life = previous;
        }
    }
}

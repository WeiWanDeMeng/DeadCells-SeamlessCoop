using dc;
using dc.cine;
using dc.en;
using dc.en.mob;
using dc.pr;
using dc.tool.atk;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Game.hasCinematic also gates hero controls, invulnerability, saving and
    // level transitions. Only the native mob update / incoming hit test can
    // ignore a local interaction. An attack nested inside AI has its own target.
    [ThreadStatic] private static Mob? _combatActor;
    [ThreadStatic] private static GameCinematic? _startingScene;
    private static dc.ui.TierSelect? _scrollChoice;

    private readonly ref struct CombatSceneScope
    {
        private readonly Mob? _previous;
        internal CombatSceneScope(Mob? mob)
        {
            _previous = _combatActor;
            _combatActor = mob;
        }
        public void Dispose() => _combatActor = _previous;
    }

    private static bool CanSimulateDuringScene(Mob mob, GameCinematic? cine) =>
        !WorldSync.IsMainLevelTransitionActive && cine is not (LevelTransition or ExitLevelStairs or HeroDeathBase) &&
        mob is not (Boss or AmazonBase) && !BossSyncHelpers.IsBossMob(mob) &&
        !IsBossOwnedTransientPart(mob) && GiantOwner(mob) == null && !StoryActorProtected(mob);

    private static bool PersonalPanel(Hero hero) =>
        RunResume.ProtectTransitionHero(hero) ||
        hero._level?.game is { wasModalPause: true } game && WorldSession != null &&
        WorldSync.SameRuntimeObject(game.hero, hero) &&
        (_scrollChoice is { destroyed: false } choice && WorldSync.SameRuntimeObject(choice.hero, hero) ||
            game.hud?.minimap is { isFullscreen: true, target.origin: not null });

    // contactAttack pushes even if AttackUtils reports Miss. Network replay
    // invokes it directly, bypassing the cinematic check in Mob.onTouch.
    private static bool SkipHeroContact(Entity target)
    {
        if (target is not Hero hero) return false;
        if (RunResume.ProtectTransitionHero(hero)) return true;
        if (WorldSession == null || hero._level?.game is not { } game ||
            !WorldSync.SameRuntimeObject(game.hero, hero)) return false;
        using var scene = new CombatSceneScope(null);
        return game.hasCinematic() || PersonalPanel(hero);
    }

    private static bool KeepFighting(Mob mob, GameCinematic scene) =>
        !(scene is FirstCastleScreamerMeeting && mob is Screamer) &&
        !(scene is NunchuckPanIntro && mob is NunchuckPitcher or NunchuckThrowableMushroom) &&
        CanSimulateDuringScene(mob, scene);

    private static void InstallSceneCombat()
    {
        Hook_Game.hasCinematic += (orig, game) =>
        {
            // In ordinary play there is no scene. Avoid resolving a session,
            // mob identity or level on this hot path until vanilla says yes.
            if (!orig(game)) return false;
            return _combatActor is not { destroyed: false } mob || game.paused || WorldSession == null ||
                !WorldSync.SameRuntimeObject(mob._level?.game, game) || !CanSimulateDuringScene(mob, game.curCine);
        };

        // A TierSelect or a teleport destination can outlive the pickup
        // cinematic. The co-op pause hook deliberately keeps Game running.
        dc.ui.Hook__TierSelect.__constructor__ += (orig, panel, hero, source, item) =>
        {
            orig(panel, hero, source, item);
            if (WorldSession != null) _scrollChoice = panel;
        };
        dc.ui.Hook_TierSelect.onDispose += (orig, panel) =>
        {
            if (WorldSync.SameRuntimeObject(panel, _scrollChoice)) _scrollChoice = null;
            orig(panel);
        };
        Hook_Hero.canBeHitBy += (orig, hero, by) =>
        {
            using var scene = new CombatSceneScope(null);
            return !PersonalPanel(hero) && orig(hero, by);
        };
        Hook_AttackTargetImpl.shouldMissEarly += (orig, target, attack) =>
        {
            var actor = target.parent;
            if (actor is Hero hero && PersonalPanel(hero) ||
                actor is Mob mob && StoryActorProtected(mob) ||
                attack.source is Mob source && StoryActorProtected(source)) return true;
            using var scene = new CombatSceneScope(actor as Mob);
            return orig(target, attack);
        };
        Hook_Mob.isWalking += (orig, mob) =>
        {
            using var scene = new CombatSceneScope(mob);
            return orig(mob);
        };
        Hook_Mob.onAffectChange += (orig, mob, affect, active) =>
        {
            using var scene = new CombatSceneScope(mob);
            if (!active && affect == 23 && IsLocalControlAction() && IsSyncMob(mob))
                PreviewControl(mob, affect, false);
            // A thaw can itself stun or slow the mob. Do not report these
            // automatic secondary effects as a second player attack.
            _changingAffect++;
            try { orig(mob, affect, active); }
            finally { _changingAffect--; }
        };
        // Spikes test the global cinematic before constructing an attack.
        // Skull's wall directly applies stun and knockback even on a miss.
        dc.en.ltrap.Hook_Spikes.onTouch += (orig, spikes, target) =>
        {
            using var scene = new CombatSceneScope(target as Mob);
            orig(spikes, target);
        };
        Hook_Skull.wallHit += (orig, skull, target) =>
        {
            if (!SkipHeroContact(target)) orig(skull, target);
        };

        // GameCinematic interrupts every mob and clears projectiles in the
        // Bullet class bucket (1428). Keep unrelated enemy shots in flight
        // for this sweep only, without intercepting their normal destruction.
        Hook__GameCinematic.__constructor__ += (orig, cine) =>
        {
            var previous = _startingScene;
            _startingScene = WorldSession != null ? cine : null;
            List<Bullet>? preserved = null;
            try
            {
                if (_startingScene != null && Game.Class.ME?.curLevel?.entitiesByClass?.get(1428) is dc.hl.types.ArrayObj shots)
                    for (int i = 0; i < shots.length; i++)
                    {
                        if (shots.getDyn(i) is not Bullet { destroyed: false, destroyOnCinematic: true,
                            parent: Mob { destroyed: false } owner } shot || owner is dc.en.pet.PetMob ||
                            !KeepFighting(owner, cine)) continue;
                        (preserved ??= new()).Add(shot);
                        shot.destroyOnCinematic = false;
                    }
                orig(cine);
            }
            finally
            {
                _startingScene = previous;
                if (preserved != null)
                    foreach (var shot in preserved)
                        if (!shot.destroyed) shot.destroyOnCinematic = true;
            }
            // Send the room cue from the native start, before its first
            // keyframe. The regular scene tick also covers late joiners.
            int stage = WorldSync.ServantEntrance(cine);
            if (ServantStage.BringsParty(stage) && WorldSession is { } net &&
                !WorldSync.IsMainLevelTransitionActive && !WorldSync.PartyDefeatActive &&
                Game.Class.ME?.curLevel?.map?.id?.ToString() == "Lighthouse" &&
                TryGetCurrentLevelIdentityToken(out int generation))
                net.EnterServantScene(generation, stage);
        };
        Hook_Mob.interruptSkills += (orig, mob) =>
        {
            if (_startingScene == null || !KeepFighting(mob, _startingScene)) orig(mob);
        };
    }

    private static void UpdateStoryWatch(NetNode net)
    {
        if (!net.HasRemote || !TryGetCurrentLevelIdentityToken(out var generation)) return;
        int actor = 0, room = 0;
        var game = Game.Class.ME;
        if (game?.curCine is { destroyed: false } cine && game.curLevel is { } level)
        {
            if (cine is NunchuckPanIntro) actor = StoryWatch.MushroomPair;
            else if (cine is FirstCastleScreamerMeeting { mob: { destroyed: false } screamer } &&
                     TryGetMobSyncId(screamer, out int id)) actor = id;
            if (actor != 0) room = MobRoom(level);
        }
        if (room >= 0) net.TickStoryWatch(generation, room, actor);
    }

    private static bool StoryActorProtected(Mob mob)
    {
        if (mob is not (NunchuckPitcher or NunchuckThrowableMushroom or Screamer) ||
            WorldSession is not { } net || mob._level is not { } level) return false;
        var cine = level.game?.curCine;
        int actor;
        if (mob is Screamer)
        {
            if (cine is FirstCastleScreamerMeeting { destroyed: false } scene &&
                WorldSync.SameRuntimeObject(scene.mob, mob)) return true;
            if (!TryGetMobSyncId(mob, out actor)) return false;
        }
        else
        {
            if (cine is NunchuckPanIntro { destroyed: false }) return true;
            actor = StoryWatch.MushroomPair;
        }
        return TryGetCurrentLevelIdentityToken(out int generation) &&
            net.StoryActorBusy(generation, MobRoom(level), actor);
    }
}

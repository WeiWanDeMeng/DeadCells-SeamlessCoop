using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss.death;
using dc.pr;
using dc.tool;
using ModCore.Utilities;
using SeamlessCoop.Ghost.GhostBase;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

// The base game serializes more than savedEntities. A remote hero can also
// be reached through a camera, a team or a monster. Temporarily cut just
// those edges; disposing and respawning avatars on every save breaks aggro.
internal sealed class NativeCheckpoint : IDisposable
{
    [ThreadStatic] private static NativeCheckpoint? _active;
    private readonly Stack<Action> _restore = new();
    private bool _hasAvatar;

    internal static void SawAvatar()
    {
        if (_active != null) _active._hasAvatar = true;
    }

    internal static IEnumerable<Level> Layers(Game game)
    {
        yield return game.curLevel;
        if (game.subLevels == null) yield break;
        for (int i = 0; i < game.subLevels.length; i++)
            if (game.subLevels.getDyn(i) is Level layer && !WorldSync.SameRuntimeObject(layer, game.curLevel))
                yield return layer;
    }

    // The Challenge is a second room zero. It belongs to the current
    // native game, not to the main-level generator. Enemy ids and shared
    // world changes continue to belong to the parent while the party is in it.
    internal static bool InRift(Level? level) =>
        level is { isSecret: true } && level.map?.id?.ToString() == "Challenge";

    internal static Level Floor(Level current)
    {
        if (!InRift(current)) return current;
        if (current.from is { destroyed: false } parent &&
            WorldSync.SameRuntimeObject(parent.game, current.game)) return parent;
        // Native deserialization may rebuild the layers before restoring from.
        foreach (var layer in Layers(current.game))
            if (layer is { destroyed: false, isSecret: false, isSubLevel: false } &&
                WorldSync.SameRuntimeObject(layer.game, current.game)) return layer;
        return current;
    }

    internal static int Rift(Level? level) => InRift(level) ? MobSync.ComputeLevelIdentityToken(level) : 0;

    internal static int PairedRift(int map)
    {
        if (Game.Class.ME?.curLevel is not { } current || MobSync.ComputeLevelIdentityToken(Floor(current)) != map)
            return 0;
        if (InRift(current)) return Rift(current);
        return Rift(ChallengeRift.OtherSide(current, "Challenge"));
    }

    internal static bool OnFloor(int target, int map, int rift) =>
        target > 0 && (target == map || target == rift);

    internal static void RestoreDoor(dc.en.inter.door.BossDoor door, bool closed, bool locked)
    {
        if (closed == door._closed && locked == door.locked) return;
        if (closed && locked) door.closeAndLock(null!);
        else if (closed)
        {
            if (!door._closed) door.closeFast(null);
            door.locked = false;
        }
        else
        {
            int direction = 1;
            door.openAndUnlock(ref direction);
            door.locked = locked;
        }
    }

    internal static bool CanRead(byte[] native)
    {
        if (native.Length is < 59 or > RunFiles.MaxNative) return false;
        var bytes = dc.haxe.io.Bytes.Create((byte[])native.Clone());
        var header = _Save.s_readHeader(bytes);
        return header != null && (header.flags & 2) != 0 && _Save.s_canUseSave(bytes, header) &&
            _Save.s_shouldLoadUser(header) && _Save.s_shouldLoadGame(header);
    }

    internal static bool Ready(Game game, NetNode net)
    {
        if (_active != null || WorldSync.IsMainLevelTransitionActive || WorldSync.PartyDefeatActive ||
            game?.curLevel?.map == null || game.controller == null || game.user == null ||
            !WorldSync.SameRuntimeObject(game.user.mainGame, game) ||
            !WorldSync.SameRuntimeObject(game.user.game, game) ||
            game.hero is dc.en.hero.Richter ||
            game.hero is not { destroyed: false, life: > 0, inventory: not null, cd: not null } hero ||
            !WorldSync.SameRuntimeObject(hero, WorldSync.me) ||
            !WorldSync.SameRuntimeObject(hero._level, game.curLevel) ||
            // The native timer would subtract fall damage again on each
            // return to this image. A downed hero retains the fall marker
            // for the wipe cinematic, but has no pending damage or return.
            Ghost.FatalFallRecovery.HasPendingReturn(hero) ||
            Ghost.FatalFallRecovery.IsFalling(hero) && !WorldSync.IsLocalPlayerDowned() ||
            CollectorRecovery.Switching(game.curLevel) ||
            WorldSync.ChangingDracula(game.curLevel) ||
            // The first boss-cell tutorial is a modal, with no curCine.
            // prepareSave refuses it. Wait here so dismissing it can satisfy
            // the current group request without a failed-write backoff.
            (game.curCine != null || game.hasCinematic()) && !WorldSync.IsLocalPlayerDowned() ||
            MobSync.ChoosingScroll(game) ||
            !SharedDrops.CanCheckpoint(net)) return false;
        foreach (var layer in Layers(game))
        {
            // These delayed vanilla callbacks are not serialized. Wait for
            // the shopkeeper to transform and the chosen rack to clear.
            if ((!layer.paused || WorldSync.SameRuntimeObject(layer, game.curLevel)) &&
                layer.savedEntities is { } actors)
            {
                for (int i = 0; i < actors.length; ++i)
                {
                    if (actors.getDyn(i) is not Entity { destroyed: false } e) continue;
                    // The manager keeps a stale reference to the swallowed
                    // prop. Only the living mimic owns the pending callback.
                    if (e is ShopMimicManager { rewards.length: > 0 } s &&
                        (s.mob == null || s.mob is { destroyed: false, life: > 0, itemToEat.destroyed: false }))
                        return false;
                    if (e is not dc.en.inter.ArmoryButton { isActivated: true } button) continue;
                    var room = layer.map.getRoomAt(button.cx, button.cy);
                    for (int j = 0; j < actors.length; ++j)
                        if (actors.getDyn(j) is dc.en.inter.ItemDrop { destroyed: false, inArmory: true } drop &&
                            WorldSync.SameRuntimeObject(room, layer.map.getRoomAt(drop.cx, drop.cy))) return false;
                }
            }
            if (layer.entitiesGC is not { length: > 0 } queued) continue;
            // Paused layers only run their disposal queue on the next visit.
            // A spent projectile there must not block the entire party's save.
            // Neither this queue nor entities outside savedEntities are written.
            for (int i = 0; i < queued.length; i++)
            {
                if (queued.getDyn(i) is not Entity { destroyed: true } removed) return false;
                if (removed is GhostKing or HeroDeadCorpse) continue; // Detached below.
                if (!layer.paused || WorldSync.SameRuntimeObject(layer, game.curLevel) ||
                    !WorldSync.SameRuntimeObject(removed._level, layer) ||
                    layer.savedEntities is not { } saved) return false;
                // A teammate may have killed this enemy in the sleeping
                // room, or it was pruned while catching up. Exclude the
                // destroyed instance from the copy below. An unpaid death
                // remains a live object at zero HP and is journalled normally.
                if (removed is Mob && !WorldSync.SameRuntimeObject(removed, layer.boss)) continue;
                for (int j = 0; j < saved.length; j++)
                    if (saved.getDyn(j) is Entity actor && WorldSync.SameRuntimeObject(actor, removed)) return false;
            }
        }
        return true;
    }

    internal static byte[]? Capture(Game game, NetNode net)
    {
        if (!Ready(game, net)) return null;
        var user = game.user;
        using var scope = new NativeCheckpoint();
        _active = scope;
        foreach (var layer in Layers(game)) scope.Detach(layer, game);
        if (!user.prepareSave()) return null;
        using var identity = GameDataSync.BeginLocalSerializerSaveScope("co-op checkpoint");
        var data = _Save.s_genSave(user, false).AsSpan().ToArray();
        if (scope._hasAvatar || !CanRead(data))
        {
            WorldSync.Instance?.Logger.Warning("[Resume] Rejected native copy (avatar={Avatar}, length={Length})",
                scope._hasAvatar, data.Length);
            return null;
        }
        return data;
    }

    private void DetachMembers(Team? team)
    {
        if (team?.members is not { } members) return;
        for (int i = members.length - 1; i >= 0; i--)
        {
            // Team.serialize writes members separately from savedEntities.
            if (members.getDyn(i) is not (GhostKing or Mob { destroyed: true })) continue;
            if (WorldSync.SameRuntimeObject(team.members, members))
            {
                _restore.Push(() => team.members = members);
                team.members = members.copy();
            }
            team.members.splice(i, 1);
        }
    }

    private void Detach(Level level, Game game)
    {
        // Level.boss and the lighthouse manager serialize their own references.
        // A defeated boss may no longer be a member of savedEntities, yet
        // still own its final threat list and attack target.
        if (level.boss is Mob boss) DetachTargets(boss);
        if (level.viewport is { } view && view.tracked is { } target &&
            (target is GhostKing || WorldSync.IsLocalPlayerDowned() && !WorldSync.SameRuntimeObject(target, game.hero)))
        {
            _restore.Push(() => view.tracked = target);
            view.tracked = WorldSync.SameRuntimeObject(game.curLevel, level) ? game.hero : null!;
        }
        DetachMembers(level.teamHero);
        if (level.entitiesGC is { length: > 0 }) DetachMembers(level.teamMob);
        if (level.savedEntities is { } saved)
        {
            for (int i = saved.length - 1; i >= 0; i--)
            {
                var actor = saved.getDyn(i);
                if (actor is Mob mob) DetachTargets(mob);
                if (actor is AmazonManager tower)
                {
                    if (tower.amazonSurvival != null) DetachTargets(tower.amazonSurvival);
                    if (tower.amazonTactic != null) DetachTargets(tower.amazonTactic);
                    if (tower.amazonBrutal != null) DetachTargets(tower.amazonBrutal);
                }
                if (actor is DeathChain chain) DetachChain(chain);
                // Native reload clears destroyed, including on objects
                // reachable only via a merchant's cinematic references.
                if (actor is ShopMimicManager { mob: not null, itemToEat: { } prop } seller)
                {
                    _restore.Push(() => seller.itemToEat = prop);
                    seller.itemToEat = null!;
                }
                if (actor is DeathSickle { target: GhostKing aimed } sickle)
                {
                    _restore.Push(() => sickle.target = aimed);
                    sickle.target = null!;
                }
                if (actor is dc.en.inter.PressurePlate { lastTriggerer: GhostKing stepped } plate)
                {
                    _restore.Push(() => plate.lastTriggerer = stepped);
                    plate.lastTriggerer = null!;
                }
                if (actor is not (GhostKing or HeroDeadCorpse or ShopMimicManager { mob: { destroyed: true } or { life: <= 0 } }) &&
                    !(actor is dc.en.inter.ItemDrop drop && SharedDrops.IsShared(drop)) &&
                    !(actor is Mob dead && (dead.destroyed || MobSync.DiscardSpentDeath(dead))))
                    continue;
                if (WorldSync.SameRuntimeObject(level.savedEntities, saved))
                {
                    _restore.Push(() => level.savedEntities = saved);
                    level.savedEntities = saved.copy();
                }
                level.savedEntities.splice(i, 1);
            }
        }
    }

    private void DetachChain(DeathChain chain)
    {
        if (chain.target is not GhostKing target) return;
        _restore.Push(() => chain.target = target);
        chain.target = null!;
    }

    private void DetachTargets(Mob mob)
    {
        if (mob is Death { ultiChains: { } chains })
            for (int i = 0; i < chains.length; i++)
                if (chains.getDyn(i) is DeathChain chain) DetachChain(chain);
        if (mob is Bull { currentTarget: GhostKing charged } bull)
        {
            _restore.Push(() => bull.currentTarget = charged);
            bull.currentTarget = null!;
        }
        if (mob is S_LilStaphy { tJumpTarget: GhostKing leap } jumper)
        {
            _restore.Push(() => jumper.tJumpTarget = leap);
            jumper.tJumpTarget = null!;
        }
        if (mob.aTarget is GhostKing attack)
        {
            _restore.Push(() => mob.aTarget = attack);
            mob.aTarget = null!;
        }
        if (mob.nemesisTarget is GhostKing nemesis)
        {
            _restore.Push(() => mob.nemesisTarget = nemesis);
            mob.nemesisTarget = null!;
        }
        if (mob.revealer is GhostKing revealer)
        {
            _restore.Push(() => mob.revealer = revealer);
            mob.revealer = null!;
        }
        if (mob.threatList is not { } entries) return;
        for (int i = entries.length - 1; i >= 0; i--)
        {
            if (entries.getDyn(i) is not MobThreat { e: GhostKing }) continue;
            if (WorldSync.SameRuntimeObject(mob.threatList, entries))
            {
                _restore.Push(() => mob.threatList = entries);
                mob.threatList = entries.copy();
            }
            mob.threatList.splice(i, 1);
        }
    }

    public void Dispose()
    {
        try
        {
            while (_restore.TryPop(out var undo)) undo();
        }
        finally { _active = null; }
    }
}

using dc;
using dc.en;
using dc.en.bu;
using dc.en.mob;
using dc.pr;
using SeamlessCoop.Ghost.GhostBase;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // An off-layer teammate has no rendered GhostKing. Keep only a combat
    // target in that layer, never a second hero or a party HUD/minimap slot.
    private sealed class RoomPlayer
    {
        internal int Room;
        internal long Seen;
        internal double X, Y;
        internal bool Riding;
        internal int Dir;
        internal GhostKing? Actor;
    }

    private static readonly RoomPlayer?[] OffLayer = new RoomPlayer?[CoopParty.Capacity + 1];
    private static readonly List<Mob> RemoteRoomMobs = new();
    private static readonly List<BodyPart> RemoteRoomBlasts = new();
    private sealed class PausedProjectiles
    {
        internal readonly HashSet<Entity> Existing = new(ReferenceEqualityComparer.Instance);
        internal int LastCount;
    }

    private static readonly Dictionary<Level, PausedProjectiles> SuspendedShots = new(ReferenceEqualityComparer.Instance);
    private static double _lastRoomTime, _roomAccu;
    private static bool _steppingRemoteRoom;

    internal static void ObservePlayerLayer(NetNode.RemoteSnapshot remote, string levelId, int room)
    {
        if (!CoopParty.IsGuest(remote.Id)) return;
        var slot = OffLayer[remote.Id];
        if (room < 0 || currentLevel == null || levelId != currentLevel.map?.id?.ToString() ||
            !double.IsFinite(remote.X) || !double.IsFinite(remote.Y))
        {
            if (slot != null) slot.Seen = 0;
            return;
        }
        slot ??= OffLayer[remote.Id] = new RoomPlayer();
        slot.Room = room;
        slot.X = remote.X;
        slot.Y = remote.Y;
        slot.Riding = remote.RidingShaft > 0;
        slot.Dir = remote.Dir;
        slot.Seen = Environment.TickCount64;
    }

    // Only keep projectiles that already existed when native simulation
    // was suspended. Fresh projectiles are played by the clients via attack
    // events. Letting them accumulate here launches old volleys on re-entry.
    private static void ReconcileSuspendedRoom(Level layer, bool capture)
    {
        var entities = layer.entities;
        if (entities == null) return;
        if (!SuspendedShots.TryGetValue(layer, out var shots))
        {
            if (!capture) return;
            SuspendedShots[layer] = shots = new PausedProjectiles();
        }
        else if (shots.LastCount == entities.length) return;

        // A paused level normally has a stable entity list. Only rescan
        // when combat spawned something or a native entity was removed.
        shots.LastCount = entities.length;
        for (int i = entities.length - 1; i >= 0; i--)
        {
            var entity = entities.getDyn(i);
            // A constructor can register the entity before its Mob wrapper is
            // ready. A suspended room never runs the normal first preUpdate
            // that would discover it. Reuse this changed-list pass instead.
            if (entity is Mob { destroyed: false, life: > 0, maxLife: > 0 } child)
            {
                lock (Sync)
                {
                    if (MobToId.ContainsKey(child)) continue;
                }
                if (IsSyncMob(child) && IsMobHostileToPlayers(child))
                    EnsureMobTracked(child);
                continue;
            }
            if (entity is not Entity { destroyed: false, parent: Mob } shot ||
                shot is not (Bullet or Grenade)) continue;
            if (IsOwnedWeapon(shot)) continue;
            if (capture) shots.Existing.Add(shot);
            else if (!shots.Existing.Contains(shot)) shot.destroy();
        }
    }

    private static int RoomTargetSeat(Entity entity)
    {
        for (int id = 2; id < OffLayer.Length; id++)
            if (OffLayer[id]?.Actor is { } target && WorldSync.SameRuntimeObject(entity, target))
                return id;
        return 0;
    }

    private static void ReleaseRoomTarget(RoomPlayer slot)
    {
        var target = slot.Actor;
        slot.Actor = null;
        if (target == null || target.destroyed) return;
        GhostHero.DisposeKingRuntime(target);
    }

    internal static void ReleaseRoomTargets()
    {
        foreach (var slot in OffLayer)
            if (slot != null) ReleaseRoomTarget(slot);
        System.Array.Clear(OffLayer);
        s_hostRemoteActivationPlayers.Clear();
        RemoteInterest.Clear();
        SuspendedShots.Clear();
        RemoteRoomMobs.Clear();
        RemoteRoomBlasts.Clear();
        _lastRoomTime = _roomAccu = 0;
    }

    private static void UpdateRoomTargets()
    {
        var here = WorldSync.me?._level;
        if (here == null) return;
        var now = Environment.TickCount64;
        for (int id = 2; id < OffLayer.Length; id++)
        {
            if (OffLayer[id] is not { } slot) continue;
            var layer = slot.Seen == 0 || now - slot.Seen > 1500 || slot.Room == MobRoom(here) ||
                WorldSync.IsRemotePlayerDowned(id)
                ? null : LevelForMobRoom(slot.Room);
            if (layer == null || WorldSync.SameRuntimeObject(layer, here) ||
                slot.X < 0 || slot.X >= layer.map.wid * PixelsPerCase ||
                slot.Y < 0 || slot.Y >= layer.map.hei * PixelsPerCase)
            {
                ReleaseRoomTarget(slot);
                continue;
            }
            if (slot.Actor is not { destroyed: false } existing ||
                !WorldSync.SameRuntimeObject(existing._level, layer))
            {
                ReleaseRoomTarget(slot);
                var target = new GhostKing(layer, (int)(slot.X / PixelsPerCase), (int)(slot.Y / PixelsPerCase));
                slot.Actor = target;
                target.init();
                target.set_level(layer);
                target.set_team(layer.teamHero);
                target.initLife(100, 100);
                GhostHero.SetCombatTarget(target, true);
                target.visible = false;
                target.hasEntityTouchChecks = false;
            }
            var actor = slot.Actor!;
            GhostHero.PlaceRemoteFeet(actor, slot.X, slot.Y, slot.Riding);
            actor.dir = slot.Dir;
        }
    }

    // The owner needs its projectile back, even when the host is on another
    // floor. Only the exact live instance can advance with the remote mob.
    private static bool IsOwnedWeapon(Entity entity)
    {
        if (entity.destroyed) return false;
        Mob? owner = entity switch
        {
            Javelin { parent: JavelinSnake snake } when WorldSync.SameRuntimeObject(snake.currentJavelinBullet, entity) => snake,
            Anchor { owner: AnchorGuy sailor } when WorldSync.SameRuntimeObject(sailor.anchorBullet, entity) => sailor,
            AnchorAmmo { fromMob: { } sailor } when WorldSync.SameRuntimeObject(sailor.anchorAmmo, entity) => sailor,
            MobThrowingAxe { parent: AxeThrower thrower } when WorldSync.SameRuntimeObject(thrower.mainAxe, entity) => thrower,
            _ => null
        };
        return owner is { destroyed: false, life: > 0 } && WorldSync.SameRuntimeObject(owner._level, entity._level);
    }

    private static void StepRemoteWeapon(Mob owner, int steps)
    {
        Entity? weapon = owner switch
        {
            JavelinSnake snake => snake.currentJavelinBullet,
            AnchorGuy sailor => (Entity?)sailor.anchorBullet ?? sailor.anchorAmmo,
            AxeThrower thrower => thrower.mainAxe,
            _ => null
        };
        if (weapon == null || !IsOwnedWeapon(weapon)) return;
        StepRemoteEntity(weapon, steps);
    }

    private static void StepRemoteEntity(Entity entity, int steps)
    {
        PromoteMobToSyncVisibleState(entity);
        entity.preUpdate();
        for (int i = 0; i < steps && !entity.destroyed; i++)
            if (entity.canUpdate()) entity.fixedUpdate();
        if (!entity.destroyed) entity.postUpdate();
    }

    // Vanilla calls updateCulling part way through preUpdate and would undo
    // the preceding wake, interrupting AI and skills on every off-screen tick.
    private static void UpdateFightingMobCulling(Hook_Entity.orig_updateCulling orig, Entity entity)
    {
        // Vanilla discards off-screen debris. The inherited affix may
        // already have expired while the fragment's fuse is still ticking.
        if (entity is BodyPart { destroyed: false } && BlastOwners.ContainsKey(entity) ||
            _steppingRemoteRoom && IsOwnedWeapon(entity))
        {
            PromoteMobToSyncVisibleState(entity);
            return;
        }
        if (entity is Mob mob && LobbySession.NetRef is { IsHost: true, IsAlive: true, HasRemote: true } &&
            !mob.destroyed && mob.life > 0 && (_steppingRemoteRoom ||
                RemoteInterest.Count > 0 && RemoteInterest.Contains(HostCombatActor(mob))))
        {
            PromoteMobToSyncVisibleState(mob);
            return;
        }
        orig(entity);
    }

    // The game suspends Level.update for all but the hero's current layer.
    // Drive just the nearby hostile actors, at the same two-tmod fixed step.
    // Never resume the other floor's camera, interactions or cinematics.
    private static void RunRemoteRooms()
    {
        var here = WorldSync.me?._level;
        if (here == null || here.game.paused) return;
        // This layer is live again. The next departure needs a fresh snapshot
        // that includes projectiles fired during the host's current visit.
        SuspendedShots.Remove(here);
        var now = here.game.ftime;
        var elapsed = _lastRoomTime == 0 ? 0 : System.Math.Clamp(now - _lastRoomTime, 0, 4);
        _lastRoomTime = now;
        if (elapsed <= 0) return;
        _roomAccu += elapsed;
        var steps = (int)(_roomAccu / 2);
        _roomAccu -= 2 * steps;
        var occupied = false;
        foreach (var slot in OffLayer)
            if (slot?.Actor != null) { occupied = true; break; }
        if (!occupied) return;

        RemoteRoomMobs.Clear();
        // Only advance armed fragments on suspended layers with a living
        // teammate. Snapshot first, as a chain kill can add more fragments.
        RemoteRoomBlasts.Clear();
        foreach (var key in BlastOwners.Keys)
        {
            if (key is not BodyPart { destroyed: false, cd.fastCheck: not null, _level.fx: not null } part ||
                WorldSync.SameRuntimeObject(part._level, here)) continue;
            foreach (var slot in OffLayer)
                if (slot?.Actor is { destroyed: false } actor && WorldSync.SameRuntimeObject(actor._level, part._level))
                {
                    RemoteRoomBlasts.Add(part);
                    break;
                }
        }
        foreach (var mob in RemoteInterest)
        {
            if (mob.destroyed || mob.life <= 0 || WorldSync.SameRuntimeObject(mob._level, here) ||
                !IsMobNearAnyRemotePlayer(mob, s_hostRemoteActivationPlayers) ||
                !IsSyncMob(mob) || !IsMobHostileToPlayers(mob) || mob.spr == null || mob.cd == null)
                continue;
            if (!SuspendedShots.ContainsKey(mob._level)) ReconcileSuspendedRoom(mob._level, true);
            RemoteRoomMobs.Add(mob);
        }

        _steppingRemoteRoom = true;
        try
        {
            StepRemoteSouls(here);
            foreach (var mob in RemoteRoomMobs)
            {
                if (mob.destroyed || mob.life <= 0) continue;
                PromoteMobToSyncVisibleState(mob);
                mob.preUpdate();
                for (int i = 0; i < steps && !mob.destroyed && mob.life > 0; i++)
                    if (mob.canUpdate()) mob.fixedUpdate();
                if (!mob.destroyed && mob.life > 0) mob.postUpdate();
                if (!mob.destroyed && mob.life > 0) StepRemoteWeapon(mob, steps);
            }
            foreach (var part in RemoteRoomBlasts)
            {
                if (!part.destroyed) StepRemoteEntity(part, steps);
                // A suspended layer defers native dispose until revisited.
                if (part.destroyed) BlastOwners.Remove(part);
            }
        }
        finally
        {
            _steppingRemoteRoom = false;
            RemoteRoomMobs.Clear();
            RemoteRoomBlasts.Clear();
            foreach (var layer in SuspendedShots.Keys)
                if (!WorldSync.SameRuntimeObject(layer, here)) ReconcileSuspendedRoom(layer, false);
        }
    }
}

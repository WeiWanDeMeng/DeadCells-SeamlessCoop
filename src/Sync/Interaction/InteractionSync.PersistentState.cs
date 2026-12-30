using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using ModCore.Utilities;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private enum FixtureKind { Chest, Vine, Teleport, Ground, SecretWall, SecretFloor, ShowPortal, ClosePortal }

    private sealed class RoomChanges
    {
        internal readonly Dictionary<(string Kind, double X, double Y), InterPressurePlateEvent> Plates = new();
        internal readonly Dictionary<(double X, double Y), InterDoorEvent> Doors = new();
        internal readonly HashSet<(FixtureKind Kind, int X, int Y)> Cells = new();
    }

    // Never reuse a result for the same map in a later run. A native Level
    // survives walking through a side door, but not generating a new floor.
    private readonly ConditionalWeakTable<Level, RoomChanges> _waitingFixtures = new();
    private sealed record Address(int Generation, string Key);
    private static readonly ConditionalWeakTable<Level, Address> Addresses = new();

    private static string FixtureRoom(Level level)
    {
        var id = level.map?.id?.ToString();
        if (string.IsNullOrEmpty(id)) return string.Empty;
        var generation = MobSync.ComputeLevelIdentityToken(level);
        if (Addresses.TryGetValue(level, out var known) && known.Generation == generation)
            return known.Key;
        var room = level.isSubLevel ? WorldSync.Instance?.ComputeLevelBranchToken(level, id) ?? -1 : 0;
        if (room < 0 || level.isSubLevel && room == 0) return string.Empty;
        var key = FormattableString.Invariant($"{id}#{generation}@{room}");
        // A door graph under construction may still be using a provisional slot.
        if (room <= 0x40000000) Addresses.AddOrUpdate(level, new(generation, key));
        return key;
    }

    private static Level? FindFixtureLayer(Level here, string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (key == FixtureRoom(here)) return here;
        if (here.game?.subLevels is not { } layers) return null;
        for (int i = 0; i < layers.length; i++)
            if (layers.getDyn(i) is Level other && !WorldSync.SameRuntimeObject(other, here) &&
                key == FixtureRoom(other)) return other;
        return null;
    }

    private static bool ValidCell(Level level, double x, double y) =>
        x >= 0 && y >= 0 && x < level.map.wid && y < level.map.hei &&
        x == System.Math.Truncate(x) && y == System.Math.Truncate(y);

    private static T? FixtureAt<T>(Level level, int x, int y) where T : Entity
    {
        // Looking up a remote layer must not replace the active room's
        // interaction cache in the middle of a batch.
        if (!WorldSync.SameRuntimeObject(level, WorldSync.me?._level))
        {
            var entities = level.entities;
            for (int i = 0; entities != null && i < entities.length; i++)
                if (entities.getDyn(i) is T { destroyed: false } item && item.cx == x && item.cy == y)
                    return item;
            return null;
        }
        static T? Match(IReadOnlyList<T>? list, int x, int y)
        {
            if (list != null)
                foreach (var item in list)
                    if (!item.destroyed && item.cx == x && item.cy == y) return item;
            return null;
        }
        return Match(GetInteractionCandidates<T>(level), x, y) ??
               Match(GetInteractionTriggerCandidates<T>(level), x, y);
    }

    private void RememberDoorResult(Level here, InterDoorEvent ev)
    {
        // Only durable outcomes can be replayed after an arbitrary delay.
        // An old open/close animation cannot override a later scripted lock.
        bool broken = ev.Action is "die" or "state_broken" || ev.Action == "damage" && ev.Broken;
        bool keyUsed = ev.Action.StartsWith(KeyOpenPrefix, StringComparison.Ordinal);
        bool hostState = ev.UserId == WorldSync.MultiplayerHostAssignedId &&
                         ev.Action is PlateDoorOpen or EntryOpen or EntryClosed or TumulusOpen;
        if (!broken && !keyUsed && !hostState) return;
        if (!IsFinitePosition(ev.X, ev.Y) || FindFixtureLayer(here, ev.LevelId) is not { } other) return;
        var changes = _waitingFixtures.GetOrCreateValue(other).Doors;
        if (changes.Count < 256) changes[(ev.X, ev.Y)] = ev;
    }

    private void ApplyWaitingFixtures(Level? level)
    {
        if (level == null || !_waitingFixtures.TryGetValue(level, out var pending) ||
            WorldSync.IsRemoteKingTransitionActive || level.entities == null || level.entities.length == 0) return;
        _waitingFixtures.Remove(level);
        if (pending.Plates.Count != 0) ApplyRemotePressurePlateEvents(pending.Plates.Values.ToList());
        if (pending.Doors.Count != 0) ApplyRemoteDoorEvents(pending.Doors.Values.ToList());
        foreach (var cell in pending.Cells) ApplyFixture(level, cell.Kind, cell.X, cell.Y);
    }

    private Entity? _replayingFixture;
    private void PublishFixture(Entity entity, FixtureKind kind)
    {
        var net = LobbySession.NetRef;
        if (net == null || WorldSync.SameRuntimeObject(entity, _replayingFixture) ||
            entity._level is not { } level) return;
        if (!IsNetReadyForSend(net))
        {
            if (net.IsHost && !net.HasRemote && FixtureRoom(level) is { Length: > 0 } room)
                NoteResult(new(room, entity.cx, entity.cy, "", (int)kind));
            return;
        }
        var key = FixtureRoom(level);
        if (!string.IsNullOrEmpty(key)) SendFixture(net!, entity, kind, key);
    }

    private static void SendFixture(NetNode net, Entity entity, FixtureKind kind, string key)
    {
        int x = entity.cx, y = entity.cy;
        if (net.IsHost) NoteResult(new(key, x, y, "", (int)kind));
        switch (kind)
        {
            case FixtureKind.Chest: net.SendInterTreasureChest(x, y, key); break;
            case FixtureKind.Vine: net.SendInterVineLadder(x, y, key); break;
            case FixtureKind.Teleport: net.SendInterTeleport(x, y, key); break;
            case FixtureKind.Ground: net.SendInterBreakableGround(x, y, key); break;
            case FixtureKind.SecretWall: net.SendInterBreakableGround(x, y, key, BreakableKind.SecretWall); break;
            case FixtureKind.SecretFloor: net.SendInterBreakableGround(x, y, key, BreakableKind.SecretFloor); break;
            case FixtureKind.ShowPortal: net.SendInterPortal(x, y, "show", key); break;
            case FixtureKind.ClosePortal: net.SendInterPortal(x, y, "close", key); break;
        }
    }

    private void ReceiveFixture(FixtureKind kind, string key, double x, double y)
    {
        if (WorldSync.me?._level is not { } here ||
            FindFixtureLayer(here, key) is not { } layer || !ValidCell(layer, x, y)) return;
        NoteResult(new(key, x, y, "", (int)kind));
        if (WorldSync.SameRuntimeObject(here, layer) && !WorldSync.IsRemoteKingTransitionActive)
        {
            ApplyFixture(layer, kind, (int)x, (int)y);
            return;
        }
        var pending = _waitingFixtures.GetOrCreateValue(layer).Cells;
        if (pending.Count >= 256 || !pending.Add((kind, (int)x, (int)y))) return;
        if (kind == FixtureKind.Chest && LobbySession.NetRef is { IsHost: true } &&
            FixtureAt<TreasureChest>(layer, (int)x, (int)y) is { } chest)
            TrackAmbush(chest);
    }

    // A downed seat can receive the party's portal commit before SecretExitOpening
    // has revealed its local portal. The native activation tests visible, not the light.
    internal static void ApplyRiftPortal(Portal portal, bool close)
    {
        if (portal.destroyed) return;
        // A simultaneous local opening still owns the rune and will dispose it
        // itself. The portal must still be visible for a committed transition.
        if (portal.destMap?.id?.ToString() == "Challenge" &&
            portal._level.game?.curCine is not dc.cine.SecretExitOpening && portal._level.entities is { } actors)
        {
            for (int i = 0; i < actors.length; ++i)
                if (actors.getDyn(i) is SecretLever { destroyed: false } lever &&
                    WorldSync.SameRuntimeObject(lever.portal, portal))
                {
                    // isUsed hides the rune but Interactive.canBeActivated still
                    // gives it focus. Match the last step of SecretExitOpening
                    // so the next press can reach the portal on this seat too.
                    if (WorldSync.me is { destroyed: false } hero && WorldSync.SameRuntimeObject(hero.focused, lever))
                        hero.clearFocus();
                    lever.isUsed = true;
                    lever.runeShake = 0;
                    lever.destroy();
                }
        }
        if (close) portal.close();
        else if (!portal.visible || !portal.lightVisible) portal.show();
    }

    private void ApplyFixture(Level level, FixtureKind kind, int x, int y)
    {
        Entity? previous = _replayingFixture;
        try
        {
            _replayingFixture = kind switch
            {
                FixtureKind.Chest => FixtureAt<TreasureChest>(level, x, y),
                FixtureKind.Vine => FixtureAt<VineLadder>(level, x, y),
                FixtureKind.Teleport => FixtureAt<Teleport>(level, x, y),
                FixtureKind.Ground => FixtureAt<BreakableGround>(level, x, y),
                FixtureKind.SecretWall => FixtureAt<HiddenBlock>(level, x, y),
                FixtureKind.SecretFloor => FixtureAt<HiddenGroundBlock>(level, x, y),
                _ => FixtureAt<Portal>(level, x, y)
            };
            switch (_replayingFixture)
            {
                case TreasureChest { isOpen: false } chest: chest.open(WorldSync.me!); break;
                case VineLadder { used: false } vine: vine.activate(); break;
                case Teleport { opened: false } teleport: teleport.open(); break;
                case HiddenGroundBlock { life: > 0, item: not null, spr: not null } floor: floor.kill(); break;
                case HiddenBlock { life: > 0, item: not null, spr: not null } wall: wall.kill(); break;
                case BreakableGround { life: > 0 } block: block.kill(); break;
                case Portal portal:
                    ApplyRiftPortal(portal, kind == FixtureKind.ClosePortal);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Cannot apply {Kind} at {X},{Y}", kind, x, y);
        }
        finally { _replayingFixture = previous; }
    }

    // The host alone consumes an ambush. On a suspended layer only the
    // dropMob callback runs. Save the item's native open, sounds and rewards
    // for the host's visit. Each invocation removes one entry from mobContent.
    private sealed class Ambush(TreasureChest chest)
    {
        internal readonly TreasureChest Chest = chest;
        internal double Delay = 0.45;
    }
    private readonly List<Ambush> _ambushes = new();

    private void TrackAmbush(TreasureChest chest)
    {
        if (chest.mobContent is not { length: > 0 }) return;
        foreach (var entry in _ambushes)
            if (WorldSync.SameRuntimeObject(entry.Chest, chest)) return;
        _ambushes.Add(new(chest));
    }

    private void UpdateRemoteAmbushes(NetNode net)
    {
        if (_ambushes.Count == 0 || WorldSync.me?._level is not { } here || here.game.paused) return;
        for (int i = _ambushes.Count - 1; i >= 0; i--)
        {
            var entry = _ambushes[i];
            var chest = entry.Chest;
            if (!net.IsHost || chest.destroyed || chest.mobContent is not { length: > 0 } ||
                MobSync.ComputeLevelIdentityToken(chest._level) != MobSync.ComputeLevelIdentityToken(here))
            {
                _ambushes.RemoveAt(i);
                continue;
            }
            if (WorldSync.SameRuntimeObject(chest._level, here)) continue;
            entry.Delay -= here.game.tmod / chest.cd.baseFps;
            if (entry.Delay > 0) continue;
            entry.Delay = 0.16;
            chest.onCooldownEnd("dropMob".AsHaxeString(), 0);
        }
    }

    private readonly Dictionary<PressurePlate, long> _lastRemotePlateTriggerTickMs =
        new(ReferenceEqualityComparer.Instance);
    private const int RemotePlateRetriggerGuardMs = 1000;
    private long _lastPersistentInteractionHeartbeatMs;

    private void ClearPersistentInteractionStateForLevel()
    {
        _lastRemotePlateTriggerTickMs.Clear();
        _lastPersistentInteractionHeartbeatMs = 0;
    }

    private void BroadcastAuthoritativePersistentInteractions(NetNode net)
    {
        if (!net.IsHost || !net.HasRemote || !IsNetReadyForSend(net) ||
            WorldSync.me?._level is not { } level) return;
        var now = System.Environment.TickCount64;
        if (now - _lastPersistentInteractionHeartbeatMs < DoorStateHeartbeatMs) return;
        _lastPersistentInteractionHeartbeatMs = now;
        BroadcastTumulusDoors(net, level);
        var room = FixtureRoom(level);
        if (room.Length == 0) return;
        var cache = GetInteractionCache(level);
        foreach (var wall in cache.SecretWalls)
            if (!wall.destroyed && wall.life <= 0 && wall.item == null) SendFixture(net, wall, FixtureKind.SecretWall, room);
        foreach (var floor in cache.SecretFloors)
            if (!floor.destroyed && floor.life <= 0 && floor.item == null) SendFixture(net, floor, FixtureKind.SecretFloor, room);
        BroadcastLatchedButtons(cache.Buttons);
        BroadcastLatchedButtons(cache.TriggerButtons);
        foreach (var vine in cache.VineLadders)
            if (!vine.destroyed && vine.used) SendFixture(net, vine, FixtureKind.Vine, room);
        foreach (var point in cache.Teleports)
            if (!point.destroyed && point.opened) SendFixture(net, point, FixtureKind.Teleport, room);
        foreach (var chest in cache.TreasureChests)
            if (!chest.destroyed && chest.isOpen) SendFixture(net, chest, FixtureKind.Chest, room);
    }

    private void BroadcastLatchedButtons(IReadOnlyList<dc.en.inter.button.Button> buttons)
    {
        foreach (var button in buttons)
            if (!button.destroyed && button.isActivated()) TrySendActivatorEvent(button);
    }
}

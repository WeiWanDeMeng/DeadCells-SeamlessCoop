using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    // A moving barrel is addressed by its original map marker and release,
    // never by its current position. Cycle zero is a placed map object.
    private readonly record struct BarrelKey(int X, int Y, int Cycle);
    private sealed class SpawnerPhase(double delay)
    {
        internal readonly double Delay = delay;
        internal int Cycle = -1;
        internal double LastFrame = -1;
    }
    private sealed class BarrelTrack(ExplosiveBarrel barrel, BarrelKey key)
    {
        internal readonly ExplosiveBarrel Barrel = barrel;
        internal readonly BarrelKey Key = key;
        internal double LastHit = -1;
        internal int Seat;
    }
    private BarrelKey? _spawning;
    private int _placingBarrels;
    private bool _applyingBarrel;
    [ThreadStatic] private static ExplosiveBarrel? _guestMapBlast;

    // The native explosion destroys the source before iterating targets.
    // Bind its exact lifetime, including nested chain reactions, instead of
    // consulting the current actor list after a lethal damage callback.
    internal static bool IsReplicatedBarrelHit(Entity? source) =>
        _guestMapBlast != null && WorldSync.SameRuntimeObject(source, _guestMapBlast);

    private static bool HostSimulatingBarrels(NetNode net, Level level) =>
        WorldSync.SameRuntimeObject(level, WorldSync.me?._level) &&
        level.map?.id?.ToString() is { } id &&
        net.TryGetRemotePose(1, out _, out _, out var other, out var room) &&
        RoomVisibility.Matches(id, WorldSync.ActiveRoomToken, other, room);

    private void InstallBarrelHooks()
    {
        Hook_Level.spawnEntitiesFromMarkers += (orig, level, room, rng, entities) =>
        {
            _placingBarrels++;
            try { return orig(level, room, rng, entities); }
            finally { _placingBarrels--; }
        };
        Hook_BarrelSpawner.initGfx += (orig, spawner) =>
        {
            orig(spawner);
            PhaseFor(spawner);
        };
        Hook_BarrelSpawner._isOutOfGame += (orig, s) => orig(s) &&
            (!SharedDevice(s) || !RemoteInSpawnerRoom(s));
        Hook_BarrelSpawner.fixedUpdate += UpdateSpawner;
        Hook_ExplosiveBarrel.init += (orig, b) =>
        {
            orig(b);
            // Exclude player launchers, enemies throwing kegs, and cutscenes.
            if ((_spawning == null && _placingBarrels == 0) || b.GetType() != typeof(ExplosiveBarrel) ||
                b.destroyed || b._level == null) return;
            var key = _spawning ?? new BarrelKey(b.cx, b.cy, 0);
            var track = new BarrelTrack(b, key);
            var room = LayerDevices(b._level);
            if (room.Live.TryGetValue(key, out var previous)) room.ByActor.Remove(previous.Barrel);
            room.Live[key] = track;
            room.ByActor[b] = track;
        };
        Hook_ExplosiveBarrel.onDamage += (orig, b, attack) =>
        {
            if (!SharedDevice(b) || !LayerDevices(b._level).ByActor.TryGetValue(b, out var track))
            {
                orig(b, attack);
                return;
            }
            if (Ghost.KingWeaponSupport.IsInKingContext || Ghost.WeaponCamera.InRemoteImpact ||
                attack?.source is Ghost.GhostBase.GhostKing || attack?.carrier is Ghost.GhostBase.GhostKing) return;
            var before = Motion(b);
            orig(b, attack!);
            if (!b.destroyed && !b.haveExploded && before != Motion(b)) SendBarrel(track, DeviceKind.BarrelHit);
        };
        Hook_ExplosiveBarrel.onTouch += (orig, b, other) =>
        {
            if (!SharedDevice(b) || !LayerDevices(b._level).ByActor.TryGetValue(b, out var track))
            {
                orig(b, other);
                return;
            }
            if (other is Ghost.GhostBase.GhostKing) return;
            bool parry = other is Hero && WorldSync.SameRuntimeObject(other, WorldSync.me);
            var before = parry ? Motion(b) : default;
            orig(b, other);
            if (parry && !b.destroyed && b.activatedByHero && before != Motion(b))
                SendBarrel(track, DeviceKind.BarrelHit);
        };
        Hook_ExplosiveBarrel.explode += (orig, b) =>
        {
            // A native collision can already be queued when the peer's
            // terminal pulse runs. The terminal flag survives destroy().
            if (b._level is { } level && _deviceLayers.TryGetValue(level, out var room) &&
                room.ByActor.TryGetValue(b, out var track) && _deviceSession != null)
            {
                if (b.haveExploded) return;
                if (SharedDevice(b))
                {
                    SendBarrel(track, DeviceKind.BarrelEnd);
                    if (!_deviceSession.IsHost && (_applyingBarrel || HostSimulatingBarrels(_deviceSession, level)))
                    {
                        var parent = _guestMapBlast;
                        _guestMapBlast = b;
                        try { orig(b); }
                        finally { _guestMapBlast = parent; }
                        return;
                    }
                }
            }
            orig(b);
        };
    }

    private SpawnerPhase PhaseFor(BarrelSpawner s)
    {
        var phases = LayerDevices(s._level).Spawners;
        if (!phases.TryGetValue(s, out var phase))
            phases.Add(s, phase = new(System.Math.Max(0, s.cooldown - s.elapsedTime)));
        return phase;
    }

    private bool RemoteInSpawnerRoom(BarrelSpawner spawner)
    {
        // Extend the native same/parent/child room test to the other players.
        // Do not wake every spawner in a large map or an unrelated layer.
        var level = spawner._level;
        if (level.map is not { } map || map.getRoomAt(spawner.cx, spawner.cy) is not { } source ||
            map.id?.ToString() is not { } id) return false;
        var branch = level.isSubLevel ? WorldSync.Instance?.ComputeLevelBranchToken(level, id) ?? -1 : 0;
        var net = _deviceSession!;
        for (int seat = 1; seat <= CoopParty.Capacity; seat++)
        {
            if (seat == net.id || !net.TryGetRemotePose(seat, out var x, out var y, out var other, out var room) ||
                !RoomVisibility.Matches(id, branch, other, room) || WorldSync.IsRemotePlayerDowned(seat)) continue;
            int cx = (int)(x / TileSizePx), cy = (int)(y / TileSizePx);
            if (!ValidCell(level, cx, cy) || map.getRoomAt(cx, cy) is not { } visitor) continue;
            if (WorldSync.SameRuntimeObject(source, visitor) || WorldSync.SameRuntimeObject(source, visitor.parent) ||
                WorldSync.SameRuntimeObject(source.parent, visitor)) return true;
        }
        return false;
    }

    private void UpdateSpawner(Hook_BarrelSpawner.orig_fixedUpdate orig, BarrelSpawner s)
    {
        if (!SharedDevice(s) || s.cooldown <= 0 || s.isOutOfGame ||
            (!_deviceSession!.IsHost && !_deviceTime.Ready))
        {
            orig(s);
            return;
        }
        var state = PhaseFor(s);
        var now = s._level.game.ftime + _deviceTime.Shift;
        var (cycle, step) = DeviceTiming.BarrelPhase(now, state.Delay, s.cooldown);
        // On re-entry resume the current phase, without dumping old barrels.
        bool launch = DeviceTiming.ReleaseBarrel(cycle, step, state.Cycle, state.LastFrame, now);
        if (cycle > state.Cycle)
        {
            s.announced = false;
            state.Cycle = cycle;
        }
        state.LastFrame = now;
        s.elapsedTime = launch ? s.cooldown : cycle == 0 ? s.cooldown + step / 30d :
            System.Math.Min(s.cooldown - .00001, System.Math.Max(0, step - 1) / 30d);
        if (!launch) { orig(s); return; }

        var key = new BarrelKey(s.cx, s.cy, cycle);
        var previous = _spawning;
        _spawning = key;
        try { orig(s); }
        finally { _spawning = previous; }
        if (!_deviceLayers.TryGetValue(s._level, out var room)) return;
        if (room.Early.Remove(key, out var pending)) ApplyBarrel(s._level, pending, true);
        // Native culling may remove barrels without explode().
        if (room.Live.Count > 32)
            foreach (var pair in room.Live)
                if (pair.Value.Barrel.destroyed)
                {
                    room.ByActor.Remove(pair.Value.Barrel);
                    room.Live.Remove(pair.Key);
                }
        if (room.Early.Count > 0)
            foreach (var pair in room.Early)
                if (pair.Value.Frame < now - 60) room.Early.Remove(pair.Key);
    }

    private static BarrelMotion Motion(ExplosiveBarrel b) =>
        new(b.cx + b.xr, b.cy + b.yr, b.dx, b.dy, b.bdx, b.bdy, b.elapsedTime,
            (b.activated ? 1 : 0) | (b.bouncing ? 2 : 0) | (b.activatedByHero ? 4 : 0) | (b.dir < 0 ? 8 : 0));

    private void SendBarrel(BarrelTrack track, DeviceKind kind)
    {
        var b = track.Barrel;
        if (_applyingBarrel || FixtureRoom(b._level) is not { Length: > 0 } room) return;
        var net = _deviceSession!;
        track.LastHit = System.Math.Round(DeviceStamp(b._level), 2);
        track.Seat = net.id;
        net.SendDevice(new(net.id, kind, room, track.Key.X, track.Key.Y, track.LastHit, track.Key.Cycle, Motion(b)));
    }

    private void ApplyBarrel(Level level, DevicePulse p, bool live)
    {
        var m = p.Motion;
        if (m.X >= level.map.wid || m.Y >= level.map.hei) return;
        var key = new BarrelKey(p.X, p.Y, p.Cycle);
        var room = LayerDevices(level);
        if (!room.Live.TryGetValue(key, out var track))
        {
            // A nearby player's first hit can reach us just before the local
            // release. Never instantiate objects from a network packet.
            if (live && p.Cycle > 0 && room.Early.Count < 64 &&
                (!room.Early.TryGetValue(key, out var old) || old.Kind != DeviceKind.BarrelEnd && old.Frame <= p.Frame))
                room.Early[key] = p;
            return;
        }
        var b = track.Barrel;
        if (b.destroyed || b.haveExploded || !WorldSync.SameRuntimeObject(b._level, level)) return;
        if (!live)
        {
            if (p.Kind == DeviceKind.BarrelEnd)
            {
                b.haveExploded = true;
                b.destroy();
            }
            return;
        }
        if (p.Kind == DeviceKind.BarrelHit && p.Frame > 0 &&
            (p.Frame < track.LastHit || p.Frame == track.LastHit && p.Seat >= track.Seat)) return;

        // Reflect only the resulting motion/ownership. Each peer still
        // evaluates native wall collisions, hero contact and explosion damage.
        _applyingBarrel = true;
        try
        {
            track.Seat = p.Seat;
            track.LastHit = p.Frame;
            b.setPosPixel(m.X * TileSizePx, m.Y * TileSizePx);
            b.dir = (m.Flags & 8) != 0 ? -1 : 1;
            b.activated = (m.Flags & 1) != 0;
            b.bouncing = (m.Flags & 2) != 0;
            if (b.bouncing) b.bumpResistance = 0;
            b.setActivatedByHero((m.Flags & 4) != 0);
            b.elapsedTime = System.Math.Min(m.Elapsed, b.duration);
            b.dx = m.Dx;
            b.dy = m.Dy;
            b.bdx = m.Bdx;
            b.bdy = m.Bdy;
            if (p.Kind == DeviceKind.BarrelEnd) b.explode();
        }
        finally { _applyingBarrel = false; }
    }
}

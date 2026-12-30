using HaxeProxy.Runtime;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.ltrap;
using dc.pr;
using dc.tool._Cooldown;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private NetNode? _deviceSession;
    private Game? _deviceGame;
    private Level? _deviceMain;
    private int _deviceAttempt;
    private long _lastDeviceClock;
    private double _lastDeviceTime;
    private DeviceTiming _deviceTime = new();
    private sealed class TriggerState
    {
        internal long ArmedUntil;
        internal int Initiator;
        internal double HighWater = -1;
    }
    // The same HL entity can arrive through a fresh managed wrapper on the
    // next callback. Hold the actual proxy until its native level is disposed.
    private sealed class DeviceIdentity : IEqualityComparer<HaxeProxyBase>
    {
        public bool Equals(HaxeProxyBase? a, HaxeProxyBase? b) => WorldSync.SameRuntimeObject(a, b);
        public int GetHashCode(HaxeProxyBase key) => key.HashlinkPointer.GetHashCode();
    }
    private static readonly DeviceIdentity ByDevice = new();
    private sealed class DeviceLayer
    {
        internal readonly Dictionary<Entity, TriggerState> Triggers = new(ByDevice);
        internal readonly HashSet<TriggerTrapPressurePlate> Pressed = new(ByDevice);
        internal readonly Dictionary<LightningWallChallenge, double> FirstWallCycle = new(ByDevice);
        internal readonly Dictionary<BarrelSpawner, SpawnerPhase> Spawners = new(ByDevice);
        internal readonly Dictionary<ExplosiveBarrel, BarrelTrack> ByActor = new(ByDevice);
        internal readonly Dictionary<BarrelKey, BarrelTrack> Live = new();
        internal readonly Dictionary<BarrelKey, DevicePulse> Early = new();
    }
    private readonly Dictionary<Level, DeviceLayer> _deviceLayers = new(ByDevice);
    private DeviceLayer LayerDevices(Level level)
    {
        if (!_deviceLayers.TryGetValue(level, out var layer)) _deviceLayers.Add(level, layer = new());
        return layer;
    }

    private TriggerState TriggerFor(Entity entity)
    {
        var states = LayerDevices(entity._level).Triggers;
        if (!states.TryGetValue(entity, out var state)) states.Add(entity, state = new());
        return state;
    }

    // A side room can have a different map seed, but shares the Game
    // clock with the main level. Anchor the clock to that main level.
    private static Level DeviceMainLevel(Level level)
    {
        if (level.isSubLevel && level.game?.subLevels is { } layers)
            for (int i = 0; i < layers.length; i++)
                if (layers.getDyn(i) is Level { isSubLevel: false, destroyed: false } main) return main;
        return level;
    }

    private void UpdateDevices(NetNode net, Level? level)
    {
        if (level?.game is not { } game || !net.HasRemote || !IsNetReadyForSend(net))
        {
            _deviceSession = null;
            _deviceGame = null;
            _deviceMain = null;
            return;
        }
        var main = DeviceMainLevel(level);
        double now = game.ftime;
        if (net != _deviceSession || net.Attempt != _deviceAttempt ||
            !WorldSync.SameRuntimeObject(_deviceGame, game) || !WorldSync.SameRuntimeObject(main, _deviceMain) ||
            now < _lastDeviceTime)
        {
            _deviceTime = new();
            _deviceAttempt = net.Attempt;
            _deviceSession = net;
            _deviceGame = game;
            _deviceMain = main;
            _lastDeviceClock = 0;
        }
        _lastDeviceTime = now;
        _deviceTime.Advance(now);
        if (net.IsHost && Environment.TickCount64 - _lastDeviceClock >= 750 &&
            FixtureRoom(main) is { Length: > 0 } room)
        {
            net.SendDevice(new(net.id, DeviceKind.Clock, room, 0, 0, now));
            _lastDeviceClock = Environment.TickCount64;
        }
        if (net.TryReadDevices(out var pulses)) ApplyAndRelease(pulses, ApplyDevices);
    }

    private bool SharedDevice(Entity entity) => _deviceSession is { } net && net == LobbySession.NetRef &&
        net.Attempt == _deviceAttempt && !entity.destroyed &&
        WorldSync.SameRuntimeObject(entity._level?.game, _deviceGame);

    // Before the first host heartbeat local ftime belongs to another
    // player's process. Zero means this fresh event has no clock sample.
    private double DeviceStamp(Level level) =>
        _deviceSession!.IsHost || _deviceTime.Ready ? level.game.ftime + _deviceTime.Shift : 0;

    private void SendDevice(Entity entity, DeviceKind kind, int cycle = 0)
    {
        if (!SharedDevice(entity) || FixtureRoom(entity._level) is not { Length: > 0 } room) return;
        _deviceSession!.SendDevice(new(_deviceSession.id, kind, room, entity.cx, entity.cy,
            DeviceStamp(entity._level), cycle));
    }

    private void ApplyDevices(List<DevicePulse> pulses)
    {
        if (WorldSync.me?._level is not { } here) return;
        foreach (var p in pulses)
        {
            if (p.Kind == DeviceKind.Clock)
            {
                if (_deviceMain != null && p.Room == FixtureRoom(_deviceMain)) _deviceTime.Observe(p.Frame, here.game.ftime);
                continue;
            }
            if (FindFixtureLayer(here, p.Room) is not { } layer || !ValidCell(layer, p.X, p.Y)) continue;
            bool current = WorldSync.SameRuntimeObject(here, layer);
            var now = DeviceStamp(here);
            bool fresh = p.Frame == 0 || now == 0 || System.Math.Abs(now - p.Frame) < 60;
            if (p.Kind is DeviceKind.BarrelHit or DeviceKind.BarrelEnd)
            {
                ApplyBarrel(layer, p, current && fresh);
                continue;
            }
            if (p.Kind == DeviceKind.Spent)
            {
                if (FixtureAt<PressurePlate>(layer, p.X, p.Y) is TriggerTrapPressurePlate plate)
                    SettleSwing(plate);
                continue;
            }
            if (!current || !fresh || layer.entities is not { } entities) continue;
            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Entity { destroyed: false, isOutOfGame: false } entity ||
                    entity.cx != p.X || entity.cy != p.Y) continue;
                if (entity is RetractableSpikes { inGround: true } spikes && p.Kind == DeviceKind.Spikes &&
                    !spikes.cd.fastCheck.exists(SpikeOut))
                    TriggerFor(spikes).ArmedUntil = Environment.TickCount64 + 250;
                if (entity is BulletBomb { shootSkill: { } shoot } bomb && p.Kind == DeviceKind.Bomb &&
                    p.Cycle <= 628_001)
                {
                    var state = TriggerFor(bomb);
                    if (shoot.isReady() && shoot.prepare(null) ||
                        shoot.isCharging() && p.Seat < state.Initiator)
                    {
                        state.Initiator = p.Seat;
                        bomb.baseAng = p.Cycle / 100_000d;
                    }
                }
                if (entity is PullBomb { skill: { } pull } && p.Kind == DeviceKind.Pull && pull.isReady())
                    pull.prepare(null);
            }
        }
    }

    private static void SettleSwing(TriggerTrapPressurePlate plate)
    {
        if (!plate.active || plate.linkedTrap is not { destroyed: false, end: false } trap) return;
        // Inactive levels pause native cooldowns. Do not leave a delayed
        // press on the plate that would hit a player entering minutes later.
        plate.active = false;
        plate.lastTriggerer = null;
        plate.removeAllLights(false);
        trap.triggered = false;
        trap.ang = trap.endingAng;
        trap.end = true;
        if (trap.ball != null && trap.chains != null && trap._level?.scroller != null)
            trap.ArrowFunction_onCooldownEnd_L108_LC40();
    }

    private const int SpikeOut = 167772160;
    private const int SpikeIn = 165675008;
    private const int WallCycle = 788529152;
    private const int WallStartPreview = 989855744;

    private void InstallDeviceHooks()
    {
        Hook_Level.onDispose += (orig, level) =>
        {
            _deviceLayers.Remove(level);
            if (WorldSync.SameRuntimeObject(level, _deviceMain))
            {
                _deviceSession = null;
                _deviceMain = null;
                _deviceGame = null;
            }
            orig(level);
        };
        InstallBarrelHooks();

        Hook_LightningWall.init += (orig, wall) =>
        {
            orig(wall);
            if (wall is LightningWallChallenge { retractable: true } s &&
                s.cd?.fastCheck?.get(WallCycle) is CdInst timer)
                LayerDevices(s._level).FirstWallCycle.TryAdd(s, timer.initial);
        };
        Hook_LightningWallChallenge.onCooldownEnd += (orig, s, key, index) =>
        {
            orig(s, key, index);
            // The cooldown continues ticking off screen. Adjust only as
            // the native wall switches off, never once a preview has begun.
            if (!s.retractable || s.alive || key?.ToString() != "cycle" || !SharedDevice(s) ||
                (!_deviceSession!.IsHost && !_deviceTime.Ready) ||
                !LayerDevices(s._level).FirstWallCycle.TryGetValue(s, out var first) ||
                s.cd.fastCheck.get(WallCycle) is not CdInst cycle ||
                s.cd.fastCheck.get(WallStartPreview) is not CdInst preview) return;
            var frame = DeviceStamp(s._level) * s.cd.baseFps / 60;
            var shift = DeviceTiming.WallGapShift(frame, first, cycle.initial, preview.frames, s.isOutOfGame);
            if (shift == 0) return;
            preview.frames += shift;
            cycle.frames += shift;
        };
        Hook_TimedShooter.fixedUpdate += (orig, s) =>
        {
            if (!SharedDevice(s) || !_deviceTime.Ready) { orig(s); return; }
            var offset = s.offsetF;
            s.oldTime = PriorShotTime(s);
            s.offsetF = offset - _deviceTime.Shift;
            try { orig(s); }
            finally { s.offsetF = offset; }
        };
        Hook_TumulusTimedShooter.fixedUpdate += (orig, s) =>
        {
            if (!SharedDevice(s) || !_deviceTime.Ready) { orig(s); return; }
            var offset = s.offsetF;
            s.oldTime = PriorShotTime(s);
            s.offsetF = offset - _deviceTime.Shift;
            try { orig(s); }
            finally { s.offsetF = offset; }
        };
        Hook_Shooter.fixedUpdate += (orig, s) =>
        {
            // Wall saws have zero wind-up and share a pulse with adjacent
            // shooters. Preserve the native ready check and chain activation.
            if (!s.isOutOfGame && SharedDevice(s) &&
                s.sk is { active: true, chargeMaxF: <= 0, coolDownMaxF: > 4 } skill)
            {
                var frame = s._level.game.ftime + _deviceTime.Shift;
                var old = skill.coolDownF;
                var state = TriggerFor(s);
                var waking = state.HighWater < 0 || frame - state.HighWater > skill.coolDownMaxF;
                state.HighWater = frame;
                var synced = DeviceTiming.SawCooldown(frame, skill.coolDownMaxF, old, waking);
                if (synced != old) skill.coolDownF = synced;
            }
            orig(s);
        };
        Hook_RotatingBall.postUpdate += (orig, s) =>
        {
            if (!SharedDevice(s) || s._level.map is not { } map) { orig(s); return; }
            var offset = s.angOffset;
            s.angOffset = DeviceTiming.PivotOffset(map.seed, s.cx, s.cy, s.syncGroup) +
                s.dir * .035 * s.speed * _deviceTime.Shift *
                (Main.Class.ME.options.assistMode.easyTrap ? .75 : 1);
            try { orig(s); }
            finally { s.angOffset = offset; }
        };
        Hook_RotatingAxes.postUpdate += (orig, s) =>
        {
            if (!SharedDevice(s) || s._level.map is not { } map) { orig(s); return; }
            var offset = s.angOffset;
            s.angOffset = DeviceTiming.PivotOffset(map.seed, s.cx, s.cy, s.syncGroup) +
                s.dir * .035 * s.speed * _deviceTime.Shift;
            try { orig(s); }
            finally { s.angOffset = offset; }
        };
        Hook_Spikes.fixedUpdate += (orig, s) =>
        {
            if (s is AutoRetractableSpikes { isOutOfGame: false } timed && SharedDevice(timed))
                MatchSpikePhase(timed);
            orig(s);
        };
        Hook_RetractableSpikes.checkHeroPositionInCase += (orig, s) =>
        {
            bool pressed = orig(s);
            if (!SharedDevice(s) || !s.inGround || s.cd.fastCheck.exists(SpikeOut)) return pressed;
            if (LayerDevices(s._level).Triggers.TryGetValue(s, out var state) && state.ArmedUntil >= Environment.TickCount64)
            {
                state.ArmedUntil = 0;
                return true;
            }
            if (pressed && !WorldSync.IsLocalPlayerDowned()) SendDevice(s, DeviceKind.Spikes);
            return pressed;
        };
        Hook_BulletBomb.fixedUpdate += (orig, s) =>
        {
            bool ready = SharedDevice(s) && s.shootSkill?.isCharging() == false;
            orig(s);
            if (ready && !s.destroyed && s.shootSkill?.isCharging() == true)
            {
                TriggerFor(s).Initiator = _deviceSession!.id;
                SendDevice(s, DeviceKind.Bomb, (int)System.Math.Round(s.baseAng * 100_000));
            }
        };
        Hook_PullBomb.fixedUpdate += (orig, s) =>
        {
            bool ready = SharedDevice(s) && s.skill?.isCharging() == false;
            orig(s);
            if (ready && !s.destroyed && s.skill?.isCharging() == true) SendDevice(s, DeviceKind.Pull);
        };
    }

    // Keep the native comparison of successive tick numbers intact when
    // correcting an offset. Never replay missed volleys on clock acquisition.
    private double PriorShotTime(Entity shooter)
    {
        var state = TriggerFor(shooter);
        var shift = _deviceTime.Shift;
        return DeviceTiming.PriorShot(ref state.HighWater, shooter._level.game.ftime + shift) - shift;
    }

    private void MatchSpikePhase(AutoRetractableSpikes s)
    {
        if (s.cd?.fastCheck?.get(s.inGround ? SpikeOut : SpikeIn) is not CdInst timer) return;
        var game = s._level.game;
        var step = game.tmod;
        if (step <= 0) return;
        var speed = s.get_tmod() / step;
        var fps = s.cd.baseFps;
        var factor = fps * (Main.Class.ME.options.assistMode.easyTrap ? 1.5 : 1);
        var frame = (game.ftime + _deviceTime.Shift) * speed * fps / 60;
        var old = timer.frames;
        var desired = DeviceTiming.SpikeTimer(frame, s.tIn * factor, s.tOut * factor, s.inGround, old);
        if (desired != old) timer.frames = desired;
    }
}

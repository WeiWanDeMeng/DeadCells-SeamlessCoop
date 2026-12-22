using System.Diagnostics;
using dc.en;
using dc.pr;

namespace SeamlessCoop;

public partial class WorldSync
{
    // The body belongs to the level in which the lethal hit occurred. Switching
    // the displayed native level is a local operation and never moves that body.
    private Level? _bodyLevel;
    private int _bodyRoom = -1;
    private int _returnForRevive;
    private long _returnRequestedAt;
    private bool _switchingSpectatorRoom;
    private long _nextRoomSwitch;
    private bool WatchingAnotherRoom =>
        _bodyLevel != null && me != null && !SameRuntimeObject(me._level, _bodyLevel);

    private void ClearBodyRoom()
    {
        if (WatchingAnotherRoom) SetCoopHeroVisibility(me, true);
        _bodyLevel = null;
        _bodyRoom = -1;
        _returnForRevive = 0;
        _returnRequestedAt = 0;
        _nextRoomSwitch = 0;
    }

    private void HoldSpectator(Hero hero)
    {
        CaptureAndFreezeLocalHeroPhysics(hero);
        hero.lockControlsS(0.25);
        hero._targetable = false;
        SetCoopHeroVisibility(hero, false);
    }

    private bool CanSpectatePlayer(int id)
    {
        // A living player can only pan to an actor in the current room.
        // A downed player selects a seat first, before a ghost exists locally.
        if (!_localFakeDead) return TryResolveRemoteCameraTarget(id, out _);
        // Skip a fallen target immediately, even while the host is waiting for
        // repeated reports before counting that seat toward a wipe.
        if (_remoteDowned.TryGetValue(id, out var fallen) &&
            (fallen.LevelId == _localDownedLevelId || ChallengeRift.OtherSide(_bodyLevel, fallen.LevelId) != null))
            return false;
        return _net != null &&
            _net.TryGetRemotePose(id, out _, out _, out var level, out var room) &&
            room >= 0 && (level == _localDownedLevelId || ChallengeRift.OtherSide(_bodyLevel, level) != null);
    }

    private Level? FindSpectatorRoom(string levelId, int room)
    {
        if (levelId == _localDownedLevelId && room == _bodyRoom) return _bodyLevel;
        if (levelId != _localDownedLevelId && ChallengeRift.OtherSide(_bodyLevel, levelId) == null) return null;
        if (game?.subLevels is not { } layers) return null;
        for (int i = 0; i < layers.length; i++)
        {
            if (layers.getDyn(i) is Level { destroyed: false } layer &&
                layer.map?.id?.ToString() == levelId &&
                ComputeLevelBranchToken(layer, levelId) == room)
                return layer;
        }
        return null;
    }

    // Called after Boot.update, outside the native Hero/Level entity loop.
    // A rescue takes priority over both automatic and manual camera selection.
    private bool UpdateSpectatorRoom()
    {
        var net = _net;
        // Do not apply a queued return long after the rescuing player has
        // timed out or while another level transition owns the controller.
        if (_returnForRevive > 0 &&
            Stopwatch.GetElapsedTime(_returnRequestedAt).TotalSeconds >=
                Core.Constants.GameConstants.ReviveAttemptCooldownSeconds)
            _returnForRevive = 0;

        if (_bodyLevel is not { destroyed: false } || net == null || me == null || game == null ||
            _switchingSpectatorRoom || !SameRuntimeObject(game, _bodyLevel.game) ||
            game.paused || game.wasModalPause || _spectatorPause is { destroyed: false } ||
            (game.curCine is { destroyed: false } cine && !IsModFakeDeathCine(cine))) return true;

        var rescuer = _returnForRevive;
        int room = _bodyRoom;
        string? level = _localDownedLevelId;
        if (rescuer == 0 && (_spectatedRemoteCameraId <= 0 ||
            !net.TryGetRemotePose(_spectatedRemoteCameraId, out _, out _, out level, out room) ||
            room < 0 || string.IsNullOrEmpty(level))) return false;

        if (room == ActiveRoomToken && level == GetCurrentLevelId() && (rescuer == 0 || !WatchingAnotherRoom))
        {
            if (rescuer == 0) return false;
            ReviveLocalPlayer(net, rescuer);
            return true;
        }

        var now = Environment.TickCount64;
        if (rescuer == 0 && (now < _nextRoomSwitch ||
            Stopwatch.GetElapsedTime(_localFakeDeadStartedTicks).TotalSeconds < 0.65))
            return true;

        _nextRoomSwitch = now + 500;
        var destination = FindSpectatorRoom(level, room);
        if (destination == null || destination.destroyed || !SameRuntimeObject(destination.game, game)) return true;

        _switchingSpectatorRoom = true;
        try
        {
            // Never leave a cinematic referencing a ghost or sprite being
            // disposed. Use the normal render guard, without opening a door,
            // saving the spectator's position or playing a second transition.
            StopLocalDeadCine();
            DisposeAllRemoteDownedCines();
            bool save = false, animate = false;
            game.activateSubLevel(destination.map, null, ref save, ref animate);
            me = game.hero;
            RefreshRoomContext(force: true);
            if (WatchingAnotherRoom)
                HoldSpectator(me);
            else
            {
                SetCoopHeroVisibility(me, true);
                SnapHeroToDownedPosition(me, _localDownedX, _localDownedY);
                if (rescuer > 0) ReviveLocalPlayer(net, rescuer);
                else StartLocalDeadCine(me);
            }
            if (_localFakeDead) SendLocalDownedState(net, true, force: true);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "[Spectate] Failed to display room {Room}", room);
            _nextRoomSwitch = now + 2000;
        }
        finally { _switchingSpectatorRoom = false; }
        return true;
    }
}

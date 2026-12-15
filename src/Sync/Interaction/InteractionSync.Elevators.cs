using dc.pr;
using dc.en.inter;
using dc.en.inter.elevator;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private readonly List<(Elevator Lift, int Floor)> _pendingElevatorFloors = new();

    private long _nextMultiFloorSync;

    private void InstallElevatorHooks()
    {
        // onStep handles collisions during motion. Only an activation or a call
        // chooses a new destination, regardless of the number of riders.
        Hook_SimpleElevator.onActivate += (orig, lift, hero, forced) =>
        {
            orig(lift, hero, forced);
            if (lift is not PurpleElevator) SendElevatorTrip(lift);
        };
        Hook_PurpleElevator.onActivate += (orig, lift, hero, forced) =>
        {
            orig(lift, hero, forced);
            SendElevatorTrip(lift);
        };
        Hook_SimpleElevator.onDistantTrigger += (orig, lift, trigger, by) =>
        {
            orig(lift, trigger, by);
            SendElevatorTrip(lift);
        };
        Hook_MultiFloorElevator.onActivate += (orig, lift, hero, forced) =>
        {
            orig(lift, hero, forced);
            SendElevatorTrip(lift);
        };
        Hook_MultiFloorElevator.onDistantTrigger += (orig, lift, trigger, by) =>
        {
            orig(lift, trigger, by);
            SendElevatorTrip(lift);
        };
    }

    // X disambiguates side-by-side shafts. Encode the top row plus one so
    // zero always means free movement. No network packet can attach a local hero.
    internal static int RidingShaft(dc.en.Hero hero)
    {
        if (!ReferenceEquals(hero._level, _cachedInteractionLevel)) return 0;
        foreach (var lift in CachedInteractionLevelData.Elevators)
        {
            if (lift.destroyed || hero.cx < lift.xLeft || hero.cx > lift.xRight || hero.cy != lift.cy)
                continue;
            // The faster peer can already be at the stop while other platforms
            // are still moving. Keep the marker only while their feet are on deck.
            if (lift.isMoving() ? lift.isSnapping(hero) : Math.Abs(hero.yr - lift.yr) < 0.01)
                return lift.yTop + 1;
        }
        return 0;
    }

    internal static double RemoteRiderY(Level? level, NetNode.RemoteSnapshot player)
    {
        if (player.RidingShaft > 0 && level != null && ReferenceEquals(level, _cachedInteractionLevel))
        {
            var x = player.X / TileSizePx;
            foreach (var lift in CachedInteractionLevelData.Elevators)
            {
                if (lift.destroyed || player.RidingShaft != lift.yTop + 1 ||
                    x < lift.xLeft || x >= lift.xRight + 1) continue;
                return (lift.cy + lift.yr) * TileSizePx;
            }
        }
        return player.Y;
    }

    private static int FloorOf(Elevator lift) => (int)Math.Round(lift.ty / TileSizePx) - 1;

    // The Bank may call the platform to the entrance before a peer finishes
    // loading. Reannounce the stop, never the platform's in-flight position.
    private void SyncMultiFloorStops()
    {
        var now = Environment.TickCount64;
        if (now < _nextMultiFloorSync || WorldSync.me?._level is not { } level) return;
        _nextMultiFloorSync = now + 2000;
        foreach (var lift in GetInteractionCache(level).Elevators)
        {
            if (lift is MultiFloorElevator multi && !multi.destroyed && !multi.isMoving() &&
                HasLanding(multi, FloorOf(multi)))
                SendElevatorTrip(multi, confirm: true);
        }
    }

    private static bool HasLanding(MultiFloorElevator lift, int floor)
    {
        if (!lift.doorsInitDone || lift.elevatorDoors is not { } doors ||
            (uint)lift.currentFloor >= (uint)doors.length) return false;
        for (int i = 0; i < doors.length; i++)
            if (doors.getDyn(i) is dc.en.inter.door.ElevatorDoor { destroyed: false } door &&
                door.cy == floor) return true;
        return false;
    }

    private void SendElevatorTrip(Elevator lift, bool confirm = false)
    {
        if (_applyingRemoteElevatorEvents || WorldSync.IsMainLevelTransitionActive ||
            LobbySession.NetRef is not { IsAlive: true, HasRemote: true } net ||
            lift.destroyed || !WorldSync.SameRuntimeObject(lift._level, WorldSync.me?._level) ||
            (!confirm && !lift.isMoving())) return;

        net.SendInterElevator(new(net.id, ++_nextElevatorSequence, GetCurrentInteractionLevelId(),
            WorldSync.ActiveRoomToken, lift.xLeft, lift.xRight, lift.yTop, lift.yBottom, FloorOf(lift)));
    }

    private void ApplyRemoteElevatorEvents(List<InterElevatorEvent> events)
    {
        var level = WorldSync.me?._level;
        if (level == null || LobbySession.NetRef is not { } net) return;
        var lifts = GetInteractionCandidates<Elevator>(level);
        if (lifts == null) return;

        foreach (var trip in events)
        {
            if (trip.UserId == net.id || (!net.IsHost && trip.UserId != WorldSync.MultiplayerHostAssignedId) ||
                !IsInteractionEventForCurrentLevel(trip.LevelId) || trip.Room != WorldSync.ActiveRoomToken)
                continue;

            foreach (var lift in lifts)
            {
                if (lift.destroyed || !trip.Matches(lift.xLeft, lift.xRight, lift.yTop, lift.yBottom))
                    continue;
                var key = (lift, trip.UserId);
                if (_elevatorLastAppliedSequence.TryGetValue(key, out long last) && trip.Sequence <= last) break;
                _elevatorLastAppliedSequence[key] = trip.Sequence;

                // The client that called the lift is already travelling. A simultaneous
                // press must not toggle the destination or restart acceleration.
                _pendingElevatorFloors.RemoveAll(item => WorldSync.SameRuntimeObject(item.Lift, lift));
                if (trip.Destination != FloorOf(lift))
                {
                    if (!lift.isMoving())
                        StartElevatorTrip(lift, trip.Destination);
                    else if (!net.IsHost)
                        _pendingElevatorFloors.Add((lift, trip.Destination));
                }

                if (net.IsHost) SendElevatorTrip(lift, confirm: true);
                break;
            }
        }
    }

    private void ResumePendingElevators()
    {
        // A return trip can reach a slightly slower client before it has landed.
        for (int i = _pendingElevatorFloors.Count - 1; i >= 0; i--)
        {
            var (lift, floor) = _pendingElevatorFloors[i];
            if (!lift.destroyed && lift.isMoving()) continue;
            _pendingElevatorFloors.RemoveAt(i);
            if (!lift.destroyed && FloorOf(lift) != floor) StartElevatorTrip(lift, floor);
        }
    }

    private void StartElevatorTrip(Elevator lift, int floor)
    {
        if (WorldSync.me is not { } hero || !WorldSync.SameRuntimeObject(hero._level, lift._level))
            return;

        _applyingRemoteElevatorEvents = true;
        try
        {
            // Let fixedUpdate carry the local Hero and update the collision grid.
            // Never snap the moving platform or force a passenger onto it.
            if (lift is MultiFloorElevator multi)
            {
                if (HasLanding(multi, floor)) multi.callFromLevel(floor);
            }
            else if (lift is SimpleElevator simple &&
                (floor == lift.yTop || floor == lift.yBottom) &&
                (lift.cy == lift.yTop || lift.cy == lift.yBottom) && floor != lift.cy &&
                lift is not PurpleElevator { activated: false })
                simple.onActivate(hero, false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Cannot start elevator to floor {Floor}", floor);
        }
        finally { _applyingRemoteElevatorEvents = false; }
    }

}

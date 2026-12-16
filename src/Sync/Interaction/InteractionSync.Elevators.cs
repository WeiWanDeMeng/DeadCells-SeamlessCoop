using dc.pr;
using dc.en.inter;
using dc.en.inter.elevator;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private readonly List<(Elevator Lift, int Floor)> _pendingElevatorFloors = new();

    private long _nextElevatorStopSync;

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
            double previous = lift.ty;
            orig(lift, hero, forced);
            if (previous != lift.ty) SendElevatorTrip(lift, confirm: true);
        };
        // The tower's switches write the target directly. They never call
        // SimpleElevator.onDistantTrigger or the cabin's onActivate.
        Hook_PurpleElevatorButton.onActivate += (orig, button, hero, forced) =>
        {
            var target = button.elevatorTarget;
            orig(button, hero, forced);
            if (target is { destroyed: false } && target.isGoingTo(button.cy) &&
                GetCurrentInteractionLevelId() == InterElevatorEvent.Garden)
                SendElevatorTrip(target, confirm: true);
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

    // The garden tower grows upwards. Use its invariant bottom row so that
    // the rider still matches while an extension message is in flight.
    private static int ShaftMarker(Elevator lift) => (lift is PurpleElevator ? lift.yBottom : lift.yTop) + 1;

    // X disambiguates side-by-side shafts. Zero always means free movement.
    // No network packet can attach a local hero.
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
                return ShaftMarker(lift);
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
                if (lift.destroyed || player.RidingShaft != ShaftMarker(lift) ||
                    x < lift.xLeft || x >= lift.xRight + 1) continue;
                return (lift.cy + lift.yr) * TileSizePx;
            }
        }
        return player.Y;
    }

    private static int FloorOf(Elevator lift) => (int)Math.Round(lift.ty / TileSizePx) - 1;

    // A peer can finish loading or return from a side room after the last
    // call. Reannounce the stop, never the platform's in-flight position.
    private void SyncElevatorStops()
    {
        var now = Environment.TickCount64;
        if (now < _nextElevatorStopSync || WorldSync.me?._level is not { } level) return;
        _nextElevatorStopSync = now + 2000;
        foreach (var lift in GetInteractionCache(level).Elevators)
        {
            if (lift is MultiFloorElevator multi && !multi.destroyed && !multi.isMoving() &&
                HasLanding(multi, FloorOf(multi)))
                SendElevatorTrip(multi, confirm: true);
            else if (lift is PurpleElevator { destroyed: false } && !lift.isMoving() &&
                GetCurrentInteractionLevelId() == InterElevatorEvent.Garden)
                SendElevatorTrip(lift, confirm: true);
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
                if (lift.destroyed) continue;
                PurpleElevatorButton? call = null;
                bool garden = lift is PurpleElevator && trip.LevelId == InterElevatorEvent.Garden;
                if (garden ? !ResolveGardenTrip(lift, trip, out call) :
                    !trip.Matches(lift.xLeft, lift.xRight, lift.yTop, lift.yBottom)) continue;
                var key = (lift, trip.UserId);
                if (_elevatorLastAppliedSequence.TryGetValue(key, out long last) && trip.Sequence <= last) break;
                _elevatorLastAppliedSequence[key] = trip.Sequence;

                // The client that called the lift is already travelling. A simultaneous
                // press must not toggle the destination or restart acceleration.
                _pendingElevatorFloors.RemoveAll(item => WorldSync.SameRuntimeObject(item.Lift, lift));
                if (garden)
                    ApplyGardenTrip((PurpleElevator)lift, trip, call);
                else if (trip.Destination != FloorOf(lift))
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

    private static bool ResolveGardenTrip(Elevator lift, InterElevatorEvent trip, out PurpleElevatorButton? call)
    {
        call = null;
        if (trip.Left != lift.xLeft || trip.Right != lift.xRight || trip.Bottom != lift.yBottom) return false;
        bool linkedTop = false;
        foreach (var button in CachedInteractionLevelData.GardenLiftButtons)
        {
            if (button.destroyed || !WorldSync.SameRuntimeObject(button.elevatorTarget, lift) ||
                (trip.Top == lift.yTop && button.cy != trip.Destination)) continue;
            var room = lift._level.map.getRoomAt(button.cx, button.cy);
            if (room?.markers is not { } markers) continue;
            for (int i = 0; i < markers.length; i++)
            {
                if (markers.getDyn(i) is not dc.level.Marker marker ||
                    marker.kind?.ToString() != "SpecialEquipment") continue;
                int limit = InterElevatorEvent.GardenLimit(button.cy, room.y + marker.cy, marker.height);
                if (limit == trip.Top) linkedTop = true;
                if (button.cy == trip.Destination && limit >= Math.Min(trip.Top, lift.yTop)) call = button;
                break;
            }
        }
        return trip.MatchesGarden(lift.xLeft, lift.xRight, lift.yTop, lift.yBottom, call != null, linkedTop);
    }

    private void ApplyGardenTrip(PurpleElevator lift, InterElevatorEvent trip, PurpleElevatorButton? call)
    {
        if (WorldSync.me is not { } hero || !WorldSync.SameRuntimeObject(hero._level, lift._level)) return;
        _applyingRemoteElevatorEvents = true;
        try
        {
            // Only a locally verified tower marker can extend the track.
            // Never shrink it when a peer still has an older upper limit.
            if (trip.Top < lift.yTop) lift.setYTop(trip.Top);
            int floor = trip.Destination;
            if (floor == FloorOf(lift)) return;

            if (call != null) call.onActivate(hero, false);
            else if (lift.activated &&
                floor == InterElevatorEvent.GardenCabinTarget(lift.cy, FloorOf(lift), lift.yTop, lift.yBottom))
                lift.onActivate(hero, false);
            else
            {
                // Alucard may still block this peer's controls, or a reversal
                // may reach it before it has left the previous tile. Mirror
                // the native target only, keeping story flags and riders local.
                lift.ty = (floor + 1) * TileSizePx;
                lift.moveDir = (lift.cy + lift.yr) * TileSizePx < lift.ty ? 1 : -1;
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Cannot move garden elevator to floor {Floor}", trip.Destination);
        }
        finally { _applyingRemoteElevatorEvents = false; }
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

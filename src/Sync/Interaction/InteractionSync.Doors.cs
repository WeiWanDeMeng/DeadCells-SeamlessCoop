using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using SeamlessCoop.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Door, object> _plateDoors = new();
    private const string KeyOpenPrefix = "state_key_open/";
    private const string PlateDoorOpen = "state_plate_open";
    private const string EntryOpen = "state_entry_open";
    private const string EntryClosed = "state_entry_closed";

    // ClockTowerEntrance has a scripted trigger beside the starting position.
    // Its locked flag stays set in both positions. This is not a plate door.
    private static bool IsClockEntrance(Door door) =>
        door is dc.en.inter.door.TriggeredDoor && door._level?.map is { } map &&
        map.id?.ToString() == "ClockTower" &&
        map.getRoomAt(door.cx, door.cy)?.tplName?.ToString() == "ClockTowerEntrance";

    // Each player has a separate debt and must make their own decision to
    // repay or break the Bank exit. A remote open bypasses repayment, and a
    // remote onDie applies the curse and closes the local ATMs.
    private static bool IsPersonalDoor(Door door) =>
        door is dc.en.inter.door.BankMoneyCheckDoor ||
        door is dc.en.inter.door.BossDoor && door._level?.map?.id?.ToString() is "Swamp" or "DookuCastleHard";

    // HiddenTrigger closes the entrance on the local hero's crossing. Only
    // suppress a remote close. The Ossuary's release plate remains shared.
    private static bool IsEliteSeal(Door door) =>
        door is dc.en.inter.door.TriggeredDoor { markerCustomId: { } marker } seal &&
        Mobs.MobsSynchronization.EliteEntrance.IsScriptedSeal(
            seal._level?.map?.getRoomAt(seal.cx, seal.cy)?.tplName?.ToString(), marker.ToString());

    private const string BankCardOpen = KeyOpenPrefix + "BankFloor1Keycard";
    private static string? UnlockedKeyAction(Door door) =>
        door is dc.en.inter.door.BankNpcDoor { locked: false, broken: false } &&
        door._level.map.id?.ToString() == "Bank" ? BankCardOpen :
        door is dc.en.inter.door.LockedDoor { locked: false, _closed: false, broken: false } keyed &&
        keyed.keyKind?.ToString() is { Length: > 0 } kind ? KeyOpenPrefix + kind : null;

    private void ApplyKeyUnlock(Level level, InterDoorEvent ev)
    {
        // BankNpcDoor isn't a LockedDoor. Open just the matching gate without
        // replaying the banker's dialogue or giving a second card to anyone.
        if (ev.Action == BankCardOpen && level.map.id?.ToString() == "Bank" && ValidCell(level, ev.X, ev.Y) &&
            FixtureAt<Door>(level, (int)ev.X, (int)ev.Y) is dc.en.inter.door.BankNpcDoor { broken: false } bank)
        {
            if (bank.locked || bank._closed)
            {
                int duration = 1;
                bank.openAndUnlock(ref duration);
            }
            return;
        }
        if (!ValidCell(level, ev.X, ev.Y) ||
            FixtureAt<Door>(level, (int)ev.X, (int)ev.Y) is not dc.en.inter.door.LockedDoor { broken: false } door ||
            door.keyKind?.ToString() is not { Length: > 0 } kind ||
            ev.Action != KeyOpenPrefix + kind || (!door.locked && !door._closed)) return;

        // The opener already ran LockedDoorButton.onActivate. Replaying it
        // here would require and spend a second key. Update just this lock.
        door.locked = false;
        door.set_closed(false);
        door.openFactor = door.fxOpenFactor = 0.75;
        dc.ui.HUD.Class.ME?.minimap?.stopTracking(door);
    }

    private void Hook_Door_init(Hook_Door.orig_init orig, Door self)
    {
        if (SharedProgress.Borrows(VisitGates.DoorGate(self)))
            VisitGates.OpenDoor(self);
        orig(self);
        // Arena seals are controlled by each player's entrance and the local
        // end of the fight. They must keep their native auto-close behaviour.
        if (self == null || IsPersonalDoor(self))
            return;

        _doorStableAnchors[self] = ComputeDoorStableAnchor(self);
        var net = LobbySession.NetRef;
        if (net != null && net.IsAlive)
        {
            _doorHadAutoClose[self] = SafeRead(() => self.autoClose, false);
            self.autoClose = false;
        }
    }

    private void Hook_Door_open(Hook_Door.orig_open orig, Door self, int durationMs, int? finalRatio, double? _tween)
    {
        orig(self, durationMs, finalRatio, _tween);
        _openedDoors.Add(self);
        TrySendDoorEvent(self, "open");
    }

    private void Hook_Door_close(Hook_Door.orig_close orig, Door self, Ref<int> delayMs)
    {
        orig(self, delayMs);
        _openedDoors.Remove(self);
        TrySendDoorEvent(self, "close");
    }

    private void Hook_Door_onDamage(Hook_Door.orig_onDamage orig, Door self, AttackData a)
    {
        orig(self, a);
        TrySendDoorEvent(self, "damage");
    }

    private void Hook_Door_onDie(Hook_Door.orig_onDie orig, Door self)
    {
        orig(self);
        _openedDoors.Remove(self);
        TrySendDoorEvent(self, "die");
    }

    private void TrySendDoorEvent(Door self, string action)
    {
        if (_applyingRemoteDoorEvents || IsPersonalDoor(self) || action == "close" && IsEliteSeal(self) ||
            self is dc.en.inter.door.BossDoor && RunResume.WaitingForWorld)
            return;
        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net))
            return;
        try
        {
            var (x, y) = action.StartsWith(KeyOpenPrefix, StringComparison.Ordinal)
                ? ((double)self.cx, (double)self.cy) : GetDoorStableAnchor(self);
            var broken = action == "die" || SafeRead(() => self.broken, false);
            var room = FixtureRoom(self._level);
            if (room.Length > 0)
                net!.SendInterDoor(net.id, x, y, action, broken, room);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Door send failed");
        }
    }

    private (double X, double Y) GetDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        if (_doorStableAnchors.TryGetValue(door, out var anchor))
            return anchor;

        anchor = ComputeDoorStableAnchor(door);
        _doorStableAnchors[door] = anchor;
        return anchor;
    }

    private static bool IsAnyPlayerNearby(Level level, double doorX, double doorY)
    {
        var hero = WorldSync.me;
        if (hero != null && ReferenceEquals(hero._level, level))
        {
            if (IsEntityAliveForProximity(hero))
            {
                var (hx, hy) = GetEntityPixelPos(hero);
                var dx = hx - doorX;
                var dy = hy - doorY;
                if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                    return true;
            }
        }

        for (var i = 0; i < WorldSync.clients.Length; i++)
        {
            var client = WorldSync.clients[i];
            if (client == null)
                continue;
            if (!ReferenceEquals(client._level, level))
                continue;
            if (!IsEntityAliveForProximity(client))
                continue;

            var (cx, cy) = GetEntityPixelPos(client);
            var dx = cx - doorX;
            var dy = cy - doorY;
            if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Inline try/catch replacement for SafeRead(lambda) pairs: this runs per door per frame and
    /// each capturing lambda allocated a closure + delegate.
    /// </summary>
    private static bool IsEntityAliveForProximity(Entity entity)
    {
        try
        {
            return !entity.destroyed && entity.life > 0;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyDoorDie(Door door)
    {
        _openedDoors.Remove(door);
        if (!IsDoorBroken(door))
        {
            door.life = 0;
            door.onDie();
        }
    }

    /// <summary>Inline replacement for per-frame SafeRead(lambda) closure allocations.</summary>
    private static bool IsDoorBroken(Door door)
    {
        try
        {
            return door.broken;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDoorGone(Door door)
    {
        try
        {
            return door.destroyed || door.broken;
        }
        catch
        {
            return true;
        }
    }

    private void BroadcastAuthoritativeDoorStates(NetNode net)
    {
        var level = WorldSync.me?._level;
        if (level == null || !net.IsHost || !IsNetReadyForSend(net))
            return;

        var now = System.Environment.TickCount64;

        // Polling every door's native state costs several cached-reflection reads + boxed numeric
        // conversions per door per frame. Door transitions are seconds-long animations; a 100ms
        // poll is indistinguishable to the receiving client while cutting this to ~10% of the
        // per-frame cost. The 2s heartbeat below still guarantees convergence after packet loss.
        if (now - _lastDoorPollTickMs < DoorStatePollIntervalMs)
            return;
        _lastDoorPollTickMs = now;
        var room = FixtureRoom(level);
        if (room.Length == 0) return;

        var cache = GetInteractionCache(level);

        for (var i = 0; i < cache.Doors.Count; i++)
        {
            var door = cache.Doors[i];
            if (door == null || IsPersonalDoor(door))
                continue;

            var state = GetAuthoritativeDoorState(door);
            // An open scripted seal is neither permission to unlock it
            // elsewhere nor a reason to force the other side shut.
            if (state.Length == 0)
            {
                _lastAuthoritativeDoorState.Remove(door);
                continue;
            }
            var changed = !_lastAuthoritativeDoorState.TryGetValue(door, out var previous) ||
                          !string.Equals(previous, state, StringComparison.Ordinal);
            var activeHeartbeat = state != "state_closed" &&
                                  (!_lastDoorStateSentTickMs.TryGetValue(door, out var lastSent) ||
                                   now - lastSent >= DoorStateHeartbeatMs);
            if (!changed && !activeHeartbeat)
                continue;

            _lastAuthoritativeDoorState[door] = state;
            _lastDoorStateSentTickMs[door] = now;
            var (x, y) = state.StartsWith(KeyOpenPrefix, StringComparison.Ordinal)
                ? ((double)door.cx, (double)door.cy) : GetDoorStableAnchor(door);
            net.SendInterDoor(net.id, x, y, state, state == "state_broken", room);
        }
    }

    private const int DoorStatePollIntervalMs = 100;
    private long _lastDoorPollTickMs;

    private string GetAuthoritativeDoorState(Door door)
    {
        if (IsDoorBroken(door))
            return "state_broken";
        if (UnlockedKeyAction(door) is { } action)
            return action;
        if (IsClockEntrance(door))
            return door._closed ? EntryClosed : EntryOpen;

        // Only one-shot plates grant this permission. A scripted seal or
        // reversible switch must never be opened by this heartbeat.
        if (!door._closed && _plateDoors.TryGetValue(door, out _))
            return PlateDoorOpen;
        if (IsEliteSeal(door))
            return string.Empty;

        // Native story doors retain locked=true even when the constructor
        // has already removed their collision. Don't re-seal them by heartbeat.
        if (!door._closed && VisitGates.DoorGate(door) != WorldGate.None)
            return "state_open";

        // A locked door is script-controlled (boss arena seals). Never advertise it as open:
        // the stale _openedDoors entry from walking through it earlier otherwise made the 2s
        // heartbeat force the client's sealed door back open for the whole fight.
        if (TryReadBooleanMember(door, LockedMemberNames))
            return door._closed ? "state_closed" : string.Empty;

        if (TryReadBooleanMember(door, OpenedMemberNames))
            return "state_open";

        var ratio = TryReadNumericMember(door, RatioMemberNames);
        if (ratio.HasValue)
            return ratio.Value > 0.45 ? "state_open" : "state_closed";

        // Only when no native state is readable at all, fall back to the open-hook cache.
        return _openedDoors.Contains(door) ? "state_open" : "state_closed";
    }

    private bool ShouldRejectRemoteDoorOpen(Door door)
    {
        // Script-sealed doors (boss arena locks) must never be reopened by replayed remote
        // events or heartbeats; the local fight script owns them until the encounter ends.
        if (TryReadBooleanMember(door, LockedMemberNames))
            return true;

        return SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
    }

    // Per-frame host hot path: BroadcastAuthoritativeDoorStates re-reads every door's native
    // state (broken/locked/opened/ratio) once per frame. Raw Type.GetProperty/GetField would
    // re-run a full metadata scan per door per frame. Member names are fixed literals and the
    // resolved PropertyInfo/FieldInfo are stable for the runtime type, so cache resolution per
    // (Type, name). Not-found names are cached too so missing members are probed only once.
    // Main-thread only (IOnHeroUpdate.OnHeroUpdate).
    private readonly struct DoorMemberResolution
    {
        public readonly PropertyInfo? Property;
        public readonly FieldInfo? Field;

        public DoorMemberResolution(PropertyInfo? property, FieldInfo? field)
        {
            Property = property;
            Field = field;
        }
    }

    private static readonly Dictionary<(System.Type Type, string Name), DoorMemberResolution> s_doorMemberResolutions = new();

    // Fixed literal probe lists for GetAuthoritativeDoorState/ShouldRejectRemoteDoorOpen.
    // Passed to params helpers as pre-built arrays so the per-frame door broadcast does not
    // allocate a fresh params String[] per door per frame.
    private static readonly string[] LockedMemberNames = { "locked", "isLocked" };
    private static readonly string[] OpenedMemberNames = { "opened", "isOpen", "open" };
    private static readonly string[] RatioMemberNames = { "ratio", "openRatio", "openingRatio", "curRatio" };

    private static DoorMemberResolution ResolveDoorMember(System.Type type, string name)
    {
        var key = (type, name);
        if (s_doorMemberResolutions.TryGetValue(key, out var cached))
            return cached;

        PropertyInfo? property = null;
        FieldInfo? field = null;
        try
        {
            property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property?.CanRead != true)
                property = null;
            field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }
        catch
        {
            // Ignore optional/generated members that cannot be resolved in this game build.
        }

        var resolution = new DoorMemberResolution(property, field);
        s_doorMemberResolutions[key] = resolution;
        return resolution;
    }

    private static double? TryReadNumericMember(object instance, params string[] names)
    {
        if (instance == null)
            return null;

        var type = instance.GetType();
        foreach (var name in names)
        {
            try
            {
                var member = ResolveDoorMember(type, name);
                if (member.Property?.GetValue(instance) is { } pv)
                    return Convert.ToDouble(pv, System.Globalization.CultureInfo.InvariantCulture);

                if (member.Field?.GetValue(instance) is { } fv)
                    return Convert.ToDouble(fv, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                // Ignore optional/generated members that cannot be read in this game build.
            }
        }

        return null;
    }

    private void ApplyRemoteDoorEvents(List<InterDoorEvent> events)
    {
        var level = WorldSync.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        var room = FixtureRoom(level);
        if (room.Length == 0) return;
        _applyingRemoteDoorEvents = true;
        try
        {
            var localId = LobbySession.NetRef?.id ?? 0;
            foreach (var ev in events)
            {
                if (ev.UserId == localId)
                    continue;
                RecordDoor(ev.LevelId, ev.X, ev.Y, ev.Action, ev.Broken);
                if (ev.LevelId != room)
                {
                    RememberDoorResult(level, ev);
                    continue;
                }

                if (ev.Action == TumulusOpen)
                {
                    try { ApplyTumulusDoor(level, ev); }
                    catch (Exception ex) { _log.Warning(ex, "[InteractionSync] Cannot open guardian door at {X},{Y}", ev.X, ev.Y); }
                    continue;
                }

                if (ev.Action.StartsWith(KeyOpenPrefix, StringComparison.Ordinal))
                {
                    try { ApplyKeyUnlock(level, ev); }
                    catch (Exception ex) { _log.Warning(ex, "[InteractionSync] Cannot unlock door at {X},{Y}", ev.X, ev.Y); }
                    continue;
                }

                var door = FindDoorByPos(level, ev.X, ev.Y);
                if (door == null || IsPersonalDoor(door))
                    continue;

                try
                {
                    // A pre-unlock close snapshot can arrive after the key was spent.
                    if (door is (dc.en.inter.door.LockedDoor { locked: false } or dc.en.inter.door.BankNpcDoor { locked: false }) &&
                        ev.Action is "close" or "state_closed") continue;
                    if (ev.Action is EntryOpen or EntryClosed)
                    {
                        if (ev.UserId == WorldSync.MultiplayerHostAssignedId && !door.broken && IsClockEntrance(door))
                        {
                            if (ev.Action == EntryOpen && door._closed) door.openFast(1, null);
                            if (ev.Action == EntryClosed && !door._closed) door.closeFast(null);
                        }
                        continue;
                    }
                    if (ev.Action == PlateDoorOpen)
                    {
                        if (ev.UserId == WorldSync.MultiplayerHostAssignedId &&
                            door is dc.en.inter.door.TriggeredDoor && !door.broken)
                        {
                            if (door._closed)
                            {
                                door.openFast(1, null);
                                door.applyPermanentlyOpen();
                            }
                            _plateDoors.GetOrCreateValue(door);
                        }
                        continue;
                    }
                    if (ev.Action is "close" or "state_closed" &&
                        (_plateDoors.TryGetValue(door, out _) || IsEliteSeal(door)))
                        continue;
                    if (ev.Action is "close" or "state_closed" && SharedProgress.Borrows(VisitGates.DoorGate(door)))
                        continue;
                    switch (ev.Action)
                    {
                        case "open":
                            if (ShouldRejectRemoteDoorOpen(door))
                                break;
                            door.open(300, null, null);
                            break;
                        case "close":
                            if (SafeRead(() => door.broken, false))
                                break;
                            _openedDoors.Remove(door);
                            try
                            {
                                int delayMs = DoorCloseDelayMs;
                                door.close(Ref<int>.From(ref delayMs));
                            }
                            catch (Exception ex)
                            {
                                _log.Warning(ex, "[InteractionSync] close failed (door may be broken)");
                            }
                            break;
                        case "damage":
                            if (ev.Broken)
                                ApplyDoorDie(door);
                            break;
                        case "die":
                        case "state_broken":
                            ApplyDoorDie(door);
                            break;
                        case "state_open":
                            if (!SafeRead(() => door.broken, false) && !ShouldRejectRemoteDoorOpen(door))
                            {
                                door.open(180, null, null);
                                _openedDoors.Add(door);
                            }
                            break;
                        case "state_closed":
                            if (!SafeRead(() => door.broken, false))
                            {
                                _openedDoors.Remove(door);
                                int stateDelayMs = 0;
                                door.close(Ref<int>.From(ref stateDelayMs));
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply door event failed x={X} y={Y} action={Action}", ev.X, ev.Y, ev.Action);
                }
            }
        }
        finally
        {
            _applyingRemoteDoorEvents = false;
        }
    }

    private Door? FindDoorByPos(Level level, double x, double y)
    {
        var byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        // Doors can be attached or proxy-wrapped after the early level cache is created. Refresh
        // once on a miss so elevator cache changes cannot leave button doors permanently invisible
        // to the interaction synchronizer.
        RebuildInteractionCache(level);
        byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        var byPos = FindInteractByPos<Door>(level, x, y, DoorPosTolerance);
        if (byPos != null)
            return byPos;
        return FindNearestDoor(level, x, y);
    }

    private Door? FindDoorByStableAnchor(Level level, double x, double y)
    {
        var candidates = GetInteractionCandidates<Door>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        Door? nearest = null;
        var nearestSq = DoorPosTolerance * DoorPosTolerance * 4.0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var door = candidates[i];
            if (door == null)
                continue;

            try
            {
                if (!ReferenceEquals(door._level, level) || SafeRead(() => door.destroyed, true))
                    continue;
                var anchor = GetDoorStableAnchor(door);
                var dx = anchor.X - x;
                var dy = anchor.Y - y;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < nearestSq)
                {
                    nearestSq = distanceSq;
                    nearest = door;
                }
            }
            catch
            {
                // Keep searching other doors.
            }
        }

        return nearest;
    }

    private static Door? FindNearestDoor(Level level, double x, double y) =>
        FindNearestByPos<Door>(level, x, y, DoorPosTolerance * DoorPosTolerance * 4);




    private void CheckAndCloseDoorsWhenNoOneNearby()
    {
        var level = WorldSync.me?._level;
        if (level == null)
            return;

        _scratchDoorsToRemove.Clear();
        _scratchDoorsToClose.Clear();
        foreach (var door in _openedDoors)
        {
            try
            {
                if (door == null || IsPersonalDoor(door) || IsDoorGone(door))
                {
                    _scratchDoorsToRemove.Add(door!);
                    continue;
                }
                if (_plateDoors.TryGetValue(door, out _) || !_doorHadAutoClose.TryGetValue(door, out var hadAutoClose) || !hadAutoClose)
                    continue;
                if (!ReferenceEquals(door._level, level))
                    continue;

                var (doorX, doorY) = GetDoorStableAnchor(door);
                if (IsAnyPlayerNearby(level, doorX, doorY))
                    continue;
                if (IsDoorBroken(door))
                    continue;

                _scratchDoorsToClose.Add(door);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Door auto-close check failed");
            }
        }

        if (_scratchDoorsToClose.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToClose.Count; i++)
            {
                var door = _scratchDoorsToClose[i];
                _openedDoors.Remove(door);
                try
                {
                    int delayMs = DoorCloseDelayMs;
                    door.close(Ref<int>.From(ref delayMs));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] closeFast failed (door may be broken)");
                }
            }
        }

        if (_scratchDoorsToRemove.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToRemove.Count; i++)
                _openedDoors.Remove(_scratchDoorsToRemove[i]);
        }
    }

    private static (double X, double Y) ComputeDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        // Door sprites can shift, tween, disappear, or be replaced during opening. The logical
        // entity coordinates remain fixed at the doorway and are therefore safe to use as the
        // cross-machine identity for button-controlled and pressure-plate doors.
        try
        {
            var x = (door.cx + door.xr) * TileSizePx;
            var y = (door.cy + door.yr) * TileSizePx;
            if (IsFinitePosition(x, y))
                return (x, y);
        }
        catch
        {
            // Fall back to the render anchor for unusual scripted door variants.
        }

        return GetEntityPixelPos(door);
    }
    private static bool TryReadBooleanMember(object instance, params string[] names)
    {
        if (instance == null)
            return false;

        var type = instance.GetType();
        foreach (var name in names)
        {
            try
            {
                var member = ResolveDoorMember(type, name);
                if (member.Property?.GetValue(instance) is bool propertyValue)
                    return propertyValue;

                if (member.Field?.GetValue(instance) is bool fieldValue)
                    return fieldValue;
            }
            catch
            {
                // Ignore optional/generated members that cannot be read in this game build.
            }
        }

        return false;
    }
}

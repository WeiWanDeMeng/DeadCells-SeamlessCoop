using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.PortableCore;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private const double PosTolerance = 1.0;

    private const double DoorPosTolerance = 16.0;

    private const double SwitchBossRunePosTolerance = 32.0;


    private const double TileSizePx = 24.0;

    private const double DoorProximityRadiusPx = 100.0;

    private static readonly double DoorProximityRadiusSq = DoorProximityRadiusPx * DoorProximityRadiusPx;

    private const int DoorCloseDelayMs = 250;

    private const int DoorStateHeartbeatMs = 2000;

    private readonly ILogger _log;

    private readonly HashSet<Door> _openedDoors = new();

    private readonly Dictionary<Door, bool> _doorHadAutoClose = new();

    private readonly Dictionary<Door, (double X, double Y)> _doorStableAnchors = new();

    private readonly List<Door> _scratchDoorsToRemove = new();

    private readonly List<Door> _scratchDoorsToClose = new();

    private static readonly PropertyInfo? LevelTriggersProperty = typeof(Level).GetProperty("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? LevelTriggersField = typeof(Level).GetField("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly LevelInteractionCache CachedInteractionLevelData = new();

    private static Level? _cachedInteractionLevel;

    private static int _cachedInteractionEntityCount = -1;

    private static int _cachedInteractionTriggerCount = -1;

    private bool _applyingRemoteDoorEvents;

    private bool _applyingRemotePressurePlateEvents;

    /// <summary>
    /// Generated GameProxy builds do not expose Hook_Button/Hook_ATSwitch consistently. Track each
    /// button's activation edge from the hero update instead, which keeps this compatible with the
    /// proxy shipped by the current DCCM/game build.
    /// </summary>
    private readonly Dictionary<dc.en.inter.button.Button, bool> _buttonActivationState = new();

    private bool _applyingRemoteElevatorEvents;

    private readonly Dictionary<(Elevator Elevator, int UserId), long> _elevatorLastAppliedSequence = new();

    /// <summary>
    /// Keyed on Entity rather than PressurePlate: the same INTERPLATE pulse now also carries button
    /// activations, and a button is a different Interactive subclass.
    /// </summary>
    private readonly Dictionary<(Entity Activator, int UserId), long> _pressurePlateLastAppliedSequence = new();

    private readonly Dictionary<Door, string> _lastAuthoritativeDoorState = new();

    private readonly Dictionary<Door, long> _lastDoorStateSentTickMs = new();

    private Level? _interactionRuntimeLevel;

    private long _nextElevatorSequence;

    private long _nextPressurePlateSequence;

    public InteractionSync(WorldSync entry)
    {
        _instance = this;
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
    {
        entry.Logger.Information("\x1b[32m[[InteractionSync] Initializing InteractionSync...]\x1b[0m ");

        Hook_Door.init += Hook_Door_init;
        InstallTumulusHooks();
        InstallDeviceHooks();
        dc.en.inter.door.Hook_BankNpcDoor.openAndUnlock += (orig, door, duration) =>
        {
            var wasLocked = door.locked;
            orig(door, duration);
            if (wasLocked && UnlockedKeyAction(door) is { } action) TrySendDoorEvent(door, action);
        };
        dc.en.inter.door.Hook_LockedDoorButton.onActivate += (orig, button, hero, fromAuto) =>
        {
            var door = button.door;
            bool wasLocked = door is { _closed: true, locked: true };
            orig(button, hero, fromAuto);
            // Only the native interaction decides eligibility and consumes a key.
            if (wasLocked && door != null && UnlockedKeyAction(door) is { } action)
                TrySendDoorEvent(door, action);
        };
        Hook_Door.open += Hook_Door_open;
        Hook_Door.close += Hook_Door_close;
        Hook_Door.onDamage += Hook_Door_onDamage;
        Hook_Door.onDie += Hook_Door_onDie;
        InstallElevatorHooks();
        Hook_PressurePlate.trigger += Hook_PressurePlate_trigger;
        dc.en.inter.door.Hook_TriggeredDoor.onDistantTrigger += (orig, door, source, by) =>
        {
            if (source is not PressurePlate { multiUse: false } || LobbySession.NetRef is not { IsAlive: true })
            {
                orig(door, source, by);
                return;
            }
            // A late plate and an earlier door repair can arrive in either order.
            if (door._closed) orig(door, source, by);
            else door.applyPermanentlyOpen();
            if (!door._closed) _plateDoors.GetOrCreateValue(door);
        };
        // Button/ATSwitch generated hook classes are not present in every GameProxy build. Their
        // activation edges are detected in PollLocalButtonActivations from IOnHeroUpdate instead.
        // Don't hook executeOn - it fires every frame when standing, causing infinite event flood
        Hook_TreasureChest.open += Hook_TreasureChest_open;
        Hook_VineLadder.activate += Hook_VineLadder_activate;
        Hook_Teleport.open += Hook_Teleport_open;
        Hook_Portal.show += Hook_Portal_show;
        Hook_Portal.close += Hook_Portal_close;
        Hook_BreakableGround.onDie += Hook_BreakableGround_onDie;
        InstallSecretHooks();
        LegendaryAltars.Install();
        Hook_SwitchBossRune.canBeActivated += Hook_SwitchBossRune_canBeActivated;
        Hook_SwitchBossRune.close += Hook_SwitchBossRune_close;
        Hook_SwitchBossRune.updateCells += Hook_SwitchBossRune_updateCells;
    }

    private static (double x, double y) GetEntityPixelPos(Entity e)
    {
        if (e?.spr == null)
            return (0, 0);
        try
        {
            return (e.spr.x, e.spr.y);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static bool IsFinitePosition(double x, double y)
    {
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static string GetCurrentInteractionLevelId()
    {
        try
        {
            return WorldSync.me?._level?.map?.id?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsInteractionEventForCurrentLevel(string? eventLevelId)
    {
        if (string.IsNullOrWhiteSpace(eventLevelId))
            return true; // Backwards compatibility with older interaction packets.

        var currentLevelId = GetCurrentInteractionLevelId();
        return !string.IsNullOrWhiteSpace(currentLevelId) &&
               string.Equals(currentLevelId, eventLevelId.Trim(), StringComparison.Ordinal);
    }

    private static T SafeRead<T>(Func<T> fn, T fallback)
    {
        return NativeCall.Read(fn, fallback);
    }

    private static void ApplyAndRelease<T>(List<T> events, Action<List<T>> apply)
    {
        try
        {
            apply(events);
        }
        finally
        {
            NetNode.ReleaseConsumedList(events);
        }
    }

    private static bool IsNetReadyForSend(NetNode? net) =>
        net != null && net.IsAlive && net.id > 0;

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return;

        if (WorldSync.IsMainLevelTransitionActive)
            return;

        GameDataSync.PumpBossRuneHudRefresh();
        LegendaryAltars.Tick(net);

        EnsureInteractionRuntimeLevel(WorldSync.me?._level);
        UpdateDevices(net, WorldSync.me?._level);
        ApplyWaitingFixtures(WorldSync.me?._level);
        UpdateRemoteAmbushes(net);
        PollLocalButtonActivations(WorldSync.me?._level);

        if (net.TryConsumeInterDoorEvents(out var doorEvents))
            ApplyAndRelease(doorEvents, ApplyRemoteDoorEvents);

        if (net.TryConsumeInterElevatorEvents(out var elevEvents))
            ApplyAndRelease(elevEvents, ApplyRemoteElevatorEvents);

        ResumePendingElevators();
        if (net.IsHost && net.HasRemote) SyncElevatorStops();

        if (net.TryConsumeInterPressurePlateEvents(out var plateEvents))
            ApplyAndRelease(plateEvents, ApplyRemotePressurePlateEvents);

        if (net.TryConsumeInterTreasureChestEvents(out var chestEvents))
            ApplyAndRelease(chestEvents, ApplyRemoteTreasureChestEvents);

        if (net.TryConsumeInterVineLadderEvents(out var vineLadderEvents))
            ApplyAndRelease(vineLadderEvents, ApplyRemoteVineLadderEvents);

        if (net.TryConsumeInterTeleportEvents(out var teleportEvents))
            ApplyAndRelease(teleportEvents, ApplyRemoteTeleportEvents);

        if (net.TryConsumeInterPortalEvents(out var portalEvents))
            ApplyAndRelease(portalEvents, ApplyRemotePortalEvents);

        if (net.IsHost)
        {
            CheckAndCloseDoorsWhenNoOneNearby();
            BroadcastAuthoritativeDoorStates(net);
            // Same cadence, same reasoning as the door broadcast: keep re-asserting the mechanisms
            // that DRIVE those doors so a missed activation packet, a peer that was still loading,
            // or a late joiner all converge instead of staying permanently out of sync.
            BroadcastAuthoritativePersistentInteractions(net);
        }
        BroadcastSpentPlates(net);
        if (net.TryConsumeInterBreakableGroundEvents(out var breakableGroundEvents))
            ApplyAndRelease(breakableGroundEvents, ApplyRemoteBreakableGroundEvents);

        if (net.TryConsumeBossRuneUpdateCells(out var updateCellsEvents))
            ApplyAndRelease(updateCellsEvents, ApplyRemoteBossRuneUpdateCells);
    }

    private void EnsureInteractionRuntimeLevel(Level? level)
    {
        if (ReferenceEquals(_interactionRuntimeLevel, level))
            return;

        _interactionRuntimeLevel = level;

        // Leaving a side room suspends its doors. Retain the native auto-close
        // flag and anchor for every loaded layer, even across repeated visits.
        var loaded = new HashSet<Level>(ReferenceEqualityComparer.Instance);
        if (level != null)
        {
            loaded.Add(level);
            if (level.game?.subLevels is { } layers)
                for (int i = 0; i < layers.length; i++)
                    if (layers.getDyn(i) is Level other) loaded.Add(other);
        }

        _scratchDoorsToRemove.Clear();
        foreach (var door in _doorStableAnchors.Keys)
            if (!SafeRead(() => !door.destroyed && loaded.Contains(door._level), false))
                _scratchDoorsToRemove.Add(door);
        foreach (var door in _scratchDoorsToRemove)
        {
            _doorHadAutoClose.Remove(door);
            _doorStableAnchors.Remove(door);
            _openedDoors.Remove(door);
        }
        _openedDoors.RemoveWhere(door =>
            !SafeRead(() => !door.destroyed && loaded.Contains(door._level), false));

        ClearRuntimeStateForLevel();
    }

    private void ClearRuntimeStateForLevel()
    {
        _lastAuthoritativeDoorState.Clear();
        _lastDoorStateSentTickMs.Clear();
        _pendingElevatorFloors.Clear();
        _nextElevatorStopSync = 0;
        _elevatorLastAppliedSequence.Clear();
        _pressurePlateLastAppliedSequence.Clear();
        _buttonActivationState.Clear();
        CachedInteractionLevelData.Clear();
        _cachedInteractionLevel = null;
        _cachedInteractionEntityCount = -1;
        _cachedInteractionTriggerCount = -1;
        ClearPersistentInteractionStateForLevel();
    }

}

using System.Diagnostics;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;
using System.Globalization;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.exit;
using dc.h2d;
using dc.pr;
using dc.ui;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop.MultiplayerModUI.LevelExit;

public partial class LevelExitSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private sealed class DoorVisual
    {
        public Entity? Door;
        public string DoorKey = string.Empty;
        public Graphics? Circle;
        public dc.ui.Text? Counter;
        public bool? LastActive;
        public int LastTextWidth = -1;
        public int LastReadyCount = -1;
        public int LastExpectedCount = -1;
    }

    private sealed class PlayerExitState
    {
        public int UserId;
        public string DoorKey = string.Empty;
        public int DoorCx;
        public int DoorCy;
        public int Room;
        public bool Pressed;
        public bool InsideCircle;
        public bool IsOutOfGame;
        public bool IsOnScreen;
        public long LastTick;
        /// <summary>Level this readiness was reported for; empty means unknown/legacy.</summary>
        public string LevelId = string.Empty;
    }

    private const double ExitCircleRadiusPx = 84.0;
    private const double ExitCounterYOffsetPx = 100.0;
    private const double ExitStateResendSeconds = 0.20;
    private const double CounterScale = 1.10;
    private const int CounterColor = 0xFFFFFF;
    private const int MarkerColor = 0x68AD3D;
    private const int CircleColor = 0x59D5FF;
    private const double CircleAlphaIdle = 0.10;
    private const double CircleAlphaActive = 0.22;
    private const int PointerFxSuppressionKey = 188743680;

    private readonly ILogger _log;

    private readonly Dictionary<string, DoorVisual> _doorVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<int, PlayerExitState> _playerStates = new();
    private readonly HashSet<int> _activePlayerIds = new();
    private readonly HashSet<int> _activePlayerScratchIds = new();
    private readonly Dictionary<string, int> _readyPlayerCounts = new(StringComparer.Ordinal);
    private readonly List<int> _stalePlayerIds = new();
    private readonly List<string> _staleDoorVisualKeys = new();
    private readonly Dictionary<string, Entity> _exitTargetsByDoorKey = new(StringComparer.Ordinal);
    private Pointer? _exitPointer;
    private string _exitPointerDoorKey = string.Empty;

    private Level? _lastLevel;
    private string _localDoorKey = string.Empty;
    private int _localDoorCx;
    private int _localDoorCy;
    private bool _localPressed;
    private bool _localInsideCircle;
    private bool _localDoorOutOfGame;
    private bool _localDoorOnScreen;
    private bool _hasLastSentState;
    private int _lastSentDoorCx;
    private int _lastSentDoorCy;
    private byte _lastSentStateFlags;
    private long _lastLocalStateSendTick;
    private bool _suppressDoorActivateHook;
    private string _transitionDoorKey = string.Empty;
    private bool _timerPausedByExit;
    private string _downedExitFollowDoorKey = string.Empty;
    private long _downedExitFollowStartedTicks;
    private const double DownedExitFollowDelaySeconds = 0.35;

    // Protocol 17 Boss Rush launch barrier (non-blocking, polled per frame by the door coordinator).
    private string _bossRushGateDoorKey = string.Empty;
    private long _bossRushGateStartTicks;
    private const double BossRushLaunchGateTimeoutSeconds = 15.0;

    /// <summary>
    /// Diagnostics for a rendezvous that never completes. The exit is a mutual "everyone at the
    /// same door" gate with no timeout by design (leaving alone would strand the other player), so
    /// when it does not resolve the game simply appears frozen at the doorway with the run timer
    /// paused. The overwhelmingly common cause is a WORLD DESYNC: the peers generated different
    /// layouts, so their exits sit at different grid coordinates and the door keys can never match.
    /// Naming that out loud is the difference between an unexplained hang and an actionable report.
    /// </summary>
    private string _exitStallDoorKey = string.Empty;
    private long _exitStallStartedTicks;
    private long _nextExitStallLogTicks;
    private const double ExitStallReportAfterSeconds = 12.0;
    private const double ExitStallReportIntervalSeconds = 10.0;

    /// <summary>Refresh readiness while waiting for the host to commit the exit.</summary>
    private long _clientAwaitingCommitSinceTicks;
    private const double ClientTransitionCommitFallbackSeconds = 6.0;

    /// <summary>Exit/portal/boss-door entities only — avoids scanning <c>level.entities</c> every hero frame.</summary>
    private readonly List<Entity?> _exitTargetCandidates = new();

    private Level? _exitCandidatesLevel;
    private int _exitTargetCandidatesVersion;
    private Level? _nearestExitCacheLevel;
    private bool _nearestExitCacheHasValue;
    private double _nearestExitCacheHeroX = double.NaN;
    private double _nearestExitCacheHeroY = double.NaN;
    private bool _nearestExitCacheInsideCircle;
    private int _nearestExitCacheCandidatesVersion = -1;
    private Entity? _nearestExitCacheTarget;
    private bool _readyStateCacheDirty = true;
    private bool _watchedDoorCacheDirty = true;
    private bool _doorVisualRefreshDirty = true;
    private bool _exitPointerDirty = true;
    private int _cachedExpectedPlayerCount = 1;
    private string _cachedWatchedDoorKey = string.Empty;
    private int _cachedDownedSignature;
    private bool _hasCachedDownedSignature;

    private const double NearestExitCacheReuseDistancePx = 18.0;
    private const double NearestExitCacheReuseDistanceSq = NearestExitCacheReuseDistancePx * NearestExitCacheReuseDistancePx;

    public LevelExitSync(WorldSync entry)
    {
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
    {
        entry.Logger.Information("\x1b[32m[[WorldSync.LevelExitSync] Initializing LevelExitSync...]\x1b[0m ");
        Hook_Exit.postUpdate += Hook_Exit_postUpdate;
        Hook_Exit.onActivate += Hook_Exit_onActivate;
        Hook_BankEntrance.onActivate += ActivateBank;
        Hook_FallToLevelTrigger.trigger += (orig, gate, by) => HandlePassage(gate, by, () => orig(gate, by));
        Hook_ExitToDeathTrigger.trigger += (orig, gate, by) => HandlePassage(gate, by, () => orig(gate, by));
        Hook_ExitToDookuTrigger.trigger += (orig, gate, by) => HandlePassage(gate, by, () => orig(gate, by));
        HookQueenPulley();
        Hook_ExitToRichterCastle.onActivate += ActivateRichterPassage;
        Hook_ExitToRichterCastle.get_active += (orig, gate) => !RunResume.RichterGateSpent && orig(gate);
        Hook_Portal.onActivate += Hook_Portal_onActivate;
        Hook_BossRushDoor.onActivate += Hook_BossRushDoor_onActivate;
        Hook_Level.registerEntity += Hook_Level_registerEntity;
        Hook_Level.unregisterEntity += Hook_Level_unregisterEntity;
        Hook_Level.onDispose += Hook_Level_onDispose;
    }

    private void Hook_Exit_postUpdate(Hook_Exit.orig_postUpdate orig, Exit self)
    {
        orig(self);
        EnsureDoorVisual(self);
    }

    private void Hook_Exit_onActivate(Hook_Exit.orig_onActivate orig, Exit self, Hero by, bool inf)
    {
        if (self is RockDoorWithCultistStatues door && !_suppressDoorActivateHook &&
            LobbySession.NetRef is { IsAlive: true, HasRemote: true } &&
            (WorldSync.IsMainLevelTransitionActive || !IsEntityInsideExitCircle(by, door) ||
             !CliffPassage.PrepareInteraction(door, by))) return;

        // A locked Exit can be interacted with. Vanilla only plays its closed-door
        // cinematic in that case (e.g. the Cultist door to Undying Shores).
        HandleExitTargetActivate(self, by, () => orig(self, by, inf), static door => !door.locked);
    }

    private void ActivateRichterPassage(Hook_ExitToRichterCastle.orig_onActivate orig, ExitToRichterCastle gate, Hero by, bool auto)
    {
        if (_suppressDoorActivateHook || LobbySession.NetRef is not { IsAlive: true, HasRemote: true })
        {
            orig(gate, by, auto);
            return;
        }

        // Vanilla writes the save and starts a transition directly on activation.
        // Keep the native captive, death and completion checks on each live vote.
        if (!WorldSync.SameRuntimeObject(by, WorldSync.me) || !gate.get_active() ||
            _transitionDoorKey.Length != 0 || !IsEntityInsideExitCircle(by, gate)) return;
        InvalidateNearestExitCache();
        HandleExitTargetActivate(gate, by, () => orig(gate, by, auto), null);
    }

    private Entity? _waitingPassage;

    private static bool IsPassage(Entity? gate) =>
        gate is FallToLevelTrigger or ExitToDeathTrigger or ExitToDookuTrigger or ExitToQueenTrigger;

    private void HandlePassage(Entity gate, Entity by, Action activate)
    {
        var net = LobbySession.NetRef;
        if (_suppressDoorActivateHook || net is not { IsAlive: true, HasRemote: true } || net.id <= 0)
        {
            activate();
            return;
        }

        // Each trigger scans the whole hero team every frame. Only the local
        // hero can enter the passage. Defer the native one-shot 'used' flag
        // and cinematic until the same commit that carries downed teammates.
        if (_waitingPassage != null || WorldSync.IsMainLevelTransitionActive || _transitionDoorKey.Length != 0 ||
            WorldSync.me is not { } hero || !WorldSync.SameRuntimeObject(by, hero) ||
            WorldSync.IsLocalPlayerDowned() || !WorldSync.SameRuntimeObject(gate._level, hero._level) ||
            gate is ExitToDeathTrigger { used: true } or ExitToDookuTrigger { used: true } or ExitToQueenTrigger { used: true } ||
            gate is not FallToLevelTrigger && gate._level.game.hasCinematic() ||
            !net.IsHost && IsInBossFight())
            return;

        if (!WorldSync.SameRuntimeObject(_lastLevel, hero._level))
            ResetLevelState(hero._level);
        _waitingPassage = gate;
        HoldAtPassage(hero, gate);
        HandleExitTargetActivate(gate, hero, activate, null);
    }

    private static void HoldAtPassage(Hero hero, Entity gate)
    {
        hero.dx = hero.dy = 0;
        hero.setPosCase(gate.cx, gate.cy, null, null);
    }

    private void Hook_Portal_onActivate(Hook_Portal.orig_onActivate orig, Portal self, Hero by, bool lp)
    {
        // The lever can reveal a portal, or a fight can end, without moving the
        // player. Do not discard this vote next frame using a stale empty result.
        if (!_suppressDoorActivateHook && self.visible)
            InvalidateNearestExitCache();
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, lp),
            target => SafeRead(() => target.visible, false));
    }

    private void Hook_BossRushDoor_onActivate(Hook_BossRushDoor.orig_onActivate orig, BossRushDoor self, Hero by, bool cine)
    {
        HandleExitTargetActivate(
            self,
            by,
            () => orig(self, by, cine),
            target => !SafeRead(() => target.locked, true));
    }

    private void PrecommitBossRushEntranceSeed(BossRushDoor door)
    {
        var bossRushType = SafeRead(() => door.bossRushType?.ToString() ?? string.Empty, string.Empty);
        if (LobbySession.PrecommitHostBossRushRunSeed(
                bossRushType,
                door.cx,
                door.cy,
                out var seed,
                out var sequence))
        {
            _log.Information(
                "[ExitSync][BossRushSeed] Host armed Boss Rush door seq={Sequence} seed={Seed} type={BossRushType} door={DoorCx}:{DoorCy}",
                sequence,
                seed,
                string.IsNullOrWhiteSpace(bossRushType) ? "unknown" : bossRushType,
                door.cx,
                door.cy);
        }
    }

    private void Hook_Level_registerEntity(Hook_Level.orig_registerEntity orig, Level self, Entity clid)
    {
        orig(self, clid);
        TryTrackExitTargetCandidate(self, clid);
    }

    private void Hook_Level_unregisterEntity(Hook_Level.orig_unregisterEntity orig, Level self, Entity clid)
    {
        TryUntrackExitTargetCandidate(self, clid);
        orig(self, clid);
    }

    private void Hook_Level_onDispose(Hook_Level.orig_onDispose orig, Level self)
    {
        var localLevel = WorldSync.me?._level;
        if (WorldSync.SameRuntimeObject(localLevel, self))
            WorldSync.PrepareRemoteKingsForLevelTransition("level-onDispose-current");

        if (WorldSync.SameRuntimeObject(_exitCandidatesLevel, self))
        {
            _exitCandidatesLevel = null;
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            InvalidateNearestExitCache();
            _exitPointerDirty = true;
        }

        orig(self);
    }

    private void HandleExitTargetActivate<T>(T target, Hero by, Action origActivate, Func<T, bool>? canCoordinate)
        where T : Entity
    {
        if (_suppressDoorActivateHook)
        {
            origActivate();
            return;
        }

        if (WorldSync.IsMainLevelTransitionActive)
            return;

        if (target == null)
        {
            origActivate();
            return;
        }

        if (canCoordinate != null && !canCoordinate(target))
        {
            origActivate();
            return;
        }

        var localHero = WorldSync.me;
        if (by == null || localHero == null || !WorldSync.SameRuntimeObject(by, localHero))
        {
            origActivate();
            return;
        }

        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive || net.id <= 0)
        {
            origActivate();
            return;
        }

        // A spectator follows the surviving voters on commit and never casts a vote.
        if (WorldSync.IsLocalPlayerDowned())
            return;

        // An out-of-range activation (e.g. a moving exit or a stale prompt)
        // must never bypass the vote and transition just this instance.
        if (!IsPassage(target) && !IsEntityInsideExitCircle(localHero, target))
        {
            if (!net.HasRemote) origActivate();
            return;
        }

        // Prevent boss arena doors from opening for clients during active boss fights.
        // Block the activation outright: falling through to origActivate() here let the
        // client transition natively and ALONE while the host kept coordinating at the door.
        if (net != null && !net.IsHost && IsInBossFight())
        {
            MultiplayerUI.PushSystemMessage(
                FormatLocalized("The exit stays sealed until the boss falls."),
                4.0,
                1.0);
            return;
        }

        var cell = ExitCell(target);
        var targetDoorKey = BuildDoorKey(cell.X, cell.Y, MobSync.MobRoom(target._level));
        var wasReadyHere = _localPressed && _localInsideCircle &&
                           string.Equals(_localDoorKey, targetDoorKey, StringComparison.Ordinal);
        _localDoorKey = targetDoorKey;
        _localDoorCx = cell.X;
        _localDoorCy = cell.Y;
        var location = VoteLocation(target);
        _localDoorOutOfGame = SafeRead(() => location.isOutOfGame, false);
        _localDoorOnScreen = SafeRead(() => location.isOnScreen, false);
        _localInsideCircle = true;
        _localPressed = true;

        UpdateLocalPlayerState(net!, forceSend: true);
        if (!wasReadyHere)
            PushReachedExitMessage(net!.id, target, net!);

        if (AreAllPlayersReadyForDoor(_localDoorKey, net!) &&
            TryBeginCoordinatedTransition(net!, target, localHero))
        {
            ApplyLocalTimerPause(false);
            TriggerExitTransition(target, localHero, origActivate);
            return;
        }

        // Either a teammate is not here yet, or (on a client) the host has not committed the
        // transition. Deliberately do NOT call origActivate: letting the native activation run
        // would take this player through alone. The hero-update coordinator retries every frame
        // and performs the transition as soon as the commit lands.
        ApplyLocalTimerPause(true);
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        var hero = WorldSync.me;
        var net = LobbySession.NetRef;
        if (hero == null || net == null || !net.IsAlive || net.id <= 0)
        {
            if (_lastLevel != null || _doorVisuals.Count > 0 || _playerStates.Count > 0 || _exitPointer != null)
                ResetLevelState(null);
            ApplyLocalTimerPause(false);
            return;
        }

        // Leave commits queued until the loaded seat has its own body,
        // room and controls. Applying a rift vote in the native reader
        // would carry the hero first, then reinstate the old corpse.
        if (WorldSync.IsMainLevelTransitionActive || RunResume.WaitingForWorld)
            return;

        var currentLevel = hero._level;
        if (!WorldSync.SameRuntimeObject(_lastLevel, currentLevel))
            ResetLevelState(currentLevel);

        if (AscendingToQueen(hero)) return;

        if (ConsumeIncomingExitReadyStates(net))
            MarkExitUiStateDirty();

        if (RefreshActivePlayers(net))
            MarkExitUiStateDirty();

        if (PrunePlayerStates(net.id))
            MarkExitUiStateDirty();

        PruneDoorVisuals(currentLevel);

        if (RefreshDownedSignature(net.id))
            MarkExitUiStateDirty();

        if (_waitingPassage != null && (_waitingPassage.destroyed || WorldSync.IsLocalPlayerDowned() ||
            !WorldSync.SameRuntimeObject(currentLevel, _waitingPassage._level)))
            _waitingPassage = null;

        Entity? nearestTarget;
        bool insideCircle;
        if (_waitingPassage != null)
        {
            HoldAtPassage(hero, _waitingPassage);
            nearestTarget = _waitingPassage;
            insideCircle = true;
        }
        else
            nearestTarget = FindNearestExitTarget(hero, currentLevel, out insideCircle);
        var previousDoorKey = _localDoorKey;
        if (ApplyNearestExitSelection(nearestTarget, insideCircle))
            MarkExitUiStateDirty();
        if (nearestTarget != null)
            EnsureDoorVisual(nearestTarget);

        // A vote belongs only to the open door the local player actually pressed.
        if (_localPressed && (WorldSync.IsLocalPlayerDowned() || !_localInsideCircle || string.IsNullOrEmpty(_localDoorKey) ||
                              previousDoorKey != _localDoorKey || nearestTarget is Exit { locked: true } or BankEntrance { isLock: true }))
        {
            _localPressed = false;
            _transitionDoorKey = string.Empty;
            MarkExitUiStateDirty();
        }

        UpdateLocalPlayerState(net, forceSend: false);
        ApplyLocalTimerPause(_localPressed && _localInsideCircle);
        RefreshDoorVisuals(net);
        TryDelayedDownedExitFollow(hero, currentLevel, net);

        // A host-issued commit always wins over the local rendezvous evaluation.
        ConsumeExitTransitionCommits(net, hero, currentLevel);
        if (WorldSync.IsMainLevelTransitionActive || _queenAscentStarted != 0)
            return;

        if (_localPressed &&
            _localInsideCircle &&
            nearestTarget != null &&
            !string.IsNullOrEmpty(_localDoorKey) &&
            !string.Equals(_transitionDoorKey, _localDoorKey, StringComparison.Ordinal) &&
            AreAllPlayersReadyForDoor(_localDoorKey, net))
        {
            if (TryBeginCoordinatedTransition(net, nearestTarget, hero))
                TriggerExitTransition(nearestTarget, hero, null);
        }
        else
        {
            _clientAwaitingCommitSinceTicks = 0;
        }

        ReportStalledExitRendezvous(net);
        UpdateExitPointer(net);
    }

    private static bool PrepareAgreedExit(Entity target, string? replacement = null)
    {
        if (target is Portal portal)
        {
            if (portal.destroyed || portal.destMap == null) return false;
            // This runs only once the host has accepted the survivors' votes.
            // On a downed seat the reveal event may not yet have been applied.
            if (!portal.visible && (portal.destMap.id?.ToString() == "Challenge" ||
                portal._level.map.id?.ToString() == "Challenge"))
                Interaction.InteractionSync.ApplyRiftPortal(portal, close: false);
            return portal.visible;
        }
        if (target is BankEntrance chest)
            return PrepareBank(chest, replacement);
        if (target is RockDoorWithCultistStatues door && WorldSync.IsLocalPlayerDowned())
            return CliffPassage.Follow(door);
        return target is not Exit { locked: true };
    }

    /// <summary>
    /// Gate between "the rendezvous is satisfied" and "actually go through the door".
    /// </summary>
    /// <remarks>
    /// The host decides and publishes; the client waits for that decision. This is what makes the
    /// transition a transaction with an identity instead of two peers independently reacting to the
    /// same readiness state — which is what allowed a duplicated or replayed readiness burst to
    /// start a second transition. A connected client never falls back to an independent local
    /// transition; it re-announces readiness and waits for the authoritative host commit.
    /// </remarks>
    private bool TryBeginCoordinatedTransition(NetNode net, Entity target, Hero hero)
    {
        if (!net.IsAlive)
            return true;

        var levelId = SafeRead(() => hero._level?.map?.id?.ToString() ?? string.Empty, string.Empty);

        if (net.IsHost)
        {
            if (RunResume.ReturningToThisFloor(net)) return false;
            if (!PrepareAgreedExit(target))
                return false;
            if (target is ExitToRichterCastle && !RunResume.ReadyForRichterVisit(net)) return false;

            // Publish exactly one commit after every guest has the same executable seed.
            if (target is BossRushDoor door)
            {
                if (!TryPassBossRushLaunchGate(door)) return false;
            }
            else if (_bossRushGateDoorKey.Length > 0)
            {
                LobbySession.CancelPrecommittedHostRunSeed("boss_rush_entrance_abandoned");
                ClearBossRushGate();
            }

            var cell = ExitCell(target);
            var sequence = ++net.LastExitSequence;
            _clientAwaitingCommitSinceTicks = 0;
            try
            {
                net.SendExitTransitionCommit(
                    sequence,
                    cell.X,
                    cell.Y,
                    levelId,
                    ResolveExitDestinationLevelId(target),
                    MobSync.MobRoom(target._level),
                    target is BankEntrance ? target._level.game.data.bankReplacedLevel?.ToString() : null);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[ExitSync] Failed to publish transition commit");
            }
            return true;
        }

        // Client: hold for the host's decision.
        if (_clientAwaitingCommitSinceTicks == 0)
        {
            _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
            return false;
        }

        if (Stopwatch.GetElapsedTime(_clientAwaitingCommitSinceTicks).TotalSeconds < ClientTransitionCommitFallbackSeconds)
            return false;

        // Never let a connected client independently cross a passage just because a commit packet
        // is late. That fallback created exactly the reported "both used the passage, then ended up
        // desynced" failure: the host and client could invoke two independent native transitions.
        // Keep waiting, refresh our ready state, and let the host's transaction remain authoritative.
        _clientAwaitingCommitSinceTicks = Stopwatch.GetTimestamp();
        try { UpdateLocalPlayerState(net, forceSend: true); } catch { }
        _log.Warning(
            "[ExitSync] Still waiting for host transition commit after {Seconds:F0}s at door={DoorKey}; re-sent ready state and will not transition locally",
            ClientTransitionCommitFallbackSeconds,
            _localDoorKey);
        return false;
    }

    /// <summary>Client: apply the host's authoritative transition decision.</summary>
    private void ConsumeExitTransitionCommits(NetNode net, Hero hero, Level? currentLevel)
    {
        if (!net.TryConsumeExitTransitionCommits(out var commits))
            return;

        try
        {
            if (net.IsHost || currentLevel == null)
                return;

            var localLevelId = SafeRead(() => currentLevel.map?.id?.ToString() ?? string.Empty, string.Empty);

            // Act on the NEWEST valid commit in the batch, not the first. Applying a commit performs
            // a level transition, so acting on an older one and dropping a newer would send this
            // peer through a door the host has already superseded.
            var hasSelected = false;
            var selected = default(NetNode.ExitTransitionCommit);
            for (var i = 0; i < commits.Count; i++)
            {
                var candidate = commits[i];

                // Stale/duplicate rejection by identity, not by timing.
                if (candidate.Sequence <= net.LastExitSequence)
                    continue;

                // A downed spectator can still be changing views between a rift
                // and its parent when the survivors vote. Resolve the source in
                // the same loaded world. Never redirect a living player here.
                if (candidate.FromLevelId.Length > 0 &&
                    localLevelId.Length > 0 &&
                    !string.Equals(candidate.FromLevelId, localLevelId, StringComparison.Ordinal) &&
                    (!WorldSync.IsLocalPlayerDowned() ||
                     ChallengeRift.OtherSide(currentLevel, candidate.FromLevelId) == null))
                {
                    _log.Warning(
                        "[ExitSync] Ignoring transition commit seq={Sequence} for level={From} while in level={Local}",
                        candidate.Sequence,
                        candidate.FromLevelId,
                        localLevelId);
                    continue;
                }

                if (!hasSelected || candidate.Sequence > selected.Sequence)
                {
                    hasSelected = true;
                    selected = candidate;
                }
            }

            if (hasSelected)
            {
                var commit = selected;
                var source = string.IsNullOrEmpty(commit.FromLevelId) || commit.FromLevelId == localLevelId
                    ? currentLevel : ChallengeRift.OtherSide(currentLevel, commit.FromLevelId);
                var target = FindExitTargetByCoordinates(source == null ? null : ExitSearchLevel(source, commit.Room),
                    commit.DoorCx, commit.DoorCy);
                if (target != null && !string.IsNullOrEmpty(commit.DestinationLevelId) &&
                    !string.Equals(ResolveExitDestinationLevelId(target), commit.DestinationLevelId, StringComparison.Ordinal))
                    target = null;
                if (target == null)
                {
                    // The host committed to a door this peer does not have. That is a world
                    // divergence, and silently ignoring it would strand this player behind.
                    _log.Error(
                        "[ExitSync] WORLD DESYNC: host committed transition seq={Sequence} at door {DoorCx}:{DoorCy} in {Level}, " +
                        "but no exit exists there on this client",
                        commit.Sequence,
                        commit.DoorCx,
                        commit.DoorCy,
                        localLevelId);
                    MultiplayerUI.PushSystemMessage(
                        Localize("Level failed to synchronize with the host. Return to the menu and rejoin."),
                        8.0,
                        1.0);
                    // Consume the sequence anyway: the host has moved on, and re-evaluating this
                    // same unusable commit on every later batch would only repeat the error.
                    net.LastExitSequence = commit.Sequence;
                    return;
                }

                net.LastExitSequence = commit.Sequence;
                _clientAwaitingCommitSinceTicks = 0;
                if (!PrepareAgreedExit(target, commit.BankReplacedLevel))
                {
                    _log.Warning("[ExitSync] Rejected transition seq={Sequence} to a locked exit", commit.Sequence);
                    return;
                }
                _log.Information(
                    "[ExitSync] Applying host transition commit seq={Sequence} door={DoorCx}:{DoorCy} to={Dest}",
                    commit.Sequence,
                    commit.DoorCx,
                    commit.DoorCy,
                    commit.DestinationLevelId);

                // Ask immediately for the host-authored destination seed/graph. The host may still
                // be generating it; the LevelStruct/LevelGen gates will keep retrying while loading.
                // Doing this at commit time narrows the transition race substantially on Steam and
                // high-latency direct-IP links.
                if (!string.IsNullOrWhiteSpace(commit.DestinationLevelId))
                {
                    try { net.RequestLevelSeed(commit.DestinationLevelId); } catch { }
                    try { net.RequestLevelGraph(commit.DestinationLevelId); } catch { }
                }

                TriggerExitTransition(target, hero, null);
            }
        }
        finally
        {
            NetNode.ReleaseConsumedList(commits);
        }
    }

    /// <summary>Destination level id of an exit, for cross-peer validation. Empty when unknown.</summary>
    private static string ResolveExitDestinationLevelId(Entity? target)
    {
        if (target is BankEntrance) return "Bank";
        if (target is ExitToRichterCastle) return "RichterCastle";
        // The Death route's room metadata says DookuArena. The native trigger
        // explicitly passes DeathArena to ExitToAdele instead.
        if (target is ExitToDeathTrigger) return "DeathArena";
        if (target is ExitToDookuTrigger) return "DookuArena";
        if (target is ExitToQueenTrigger queen) return queen.levelId?.ToString() ?? string.Empty;
        if (target is FallToLevelTrigger shaft)
            return SafeRead(() => shaft.levelId?.ToString() ?? string.Empty, string.Empty);
        if (target is not Exit exit)
            return string.Empty;

        return SafeRead(() => exit.destLevel?.ToString() ?? string.Empty, string.Empty);
    }

    /// <summary>
    /// Emits a rate-limited explanation when the local player has been waiting at an exit far
    /// longer than a teammate could plausibly take to walk over. Reports every peer's door key so a
    /// coordinate mismatch (i.e. divergent world generation) is immediately visible in the log.
    /// </summary>
    private void ReportStalledExitRendezvous(NetNode net)
    {
        var waiting = _localPressed &&
                      _localInsideCircle &&
                      !string.IsNullOrEmpty(_localDoorKey) &&
                      !string.Equals(_transitionDoorKey, _localDoorKey, StringComparison.Ordinal);

        if (!waiting)
        {
            _exitStallDoorKey = string.Empty;
            _exitStallStartedTicks = 0;
            _nextExitStallLogTicks = 0;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (!string.Equals(_exitStallDoorKey, _localDoorKey, StringComparison.Ordinal))
        {
            _exitStallDoorKey = _localDoorKey;
            _exitStallStartedTicks = now;
            _nextExitStallLogTicks = 0;
            return;
        }

        if (Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds < ExitStallReportAfterSeconds)
            return;
        if (_nextExitStallLogTicks != 0 && now < _nextExitStallLogTicks)
            return;

        _nextExitStallLogTicks = now + (long)(Stopwatch.Frequency * ExitStallReportIntervalSeconds);

        var builder = new System.Text.StringBuilder();
        foreach (var state in _playerStates.Values)
        {
            if (state == null || state.UserId <= 0)
                continue;
            if (builder.Length > 0)
                builder.Append(", ");
            builder.Append(CultureInfo.InvariantCulture, $"#{state.UserId}");
            builder.Append(state.Pressed && state.InsideCircle ? "@" : "~");
            builder.Append(string.IsNullOrEmpty(state.DoorKey) ? "none" : state.DoorKey);
            if (!string.IsNullOrEmpty(state.LevelId))
                builder.Append(CultureInfo.InvariantCulture, $"[{state.LevelId}]");
            if (state.LastTick > 0)
                builder.Append(CultureInfo.InvariantCulture, $"(age={Stopwatch.GetElapsedTime(state.LastTick, now).TotalMilliseconds:F0}ms,pressed={state.Pressed},inside={state.InsideCircle})");
        }

        _log.Warning(
            "[ExitSync] Exit rendezvous stalled for {Seconds:F0}s at door={DoorKey} level={LevelId} expected={Expected} peers=[{Peers}]",
            Stopwatch.GetElapsedTime(_exitStallStartedTicks).TotalSeconds,
            _localDoorKey,
            SafeRead(() => WorldSync.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty),
            _cachedExpectedPlayerCount,
            builder.ToString());

        MultiplayerUI.PushSystemMessage(
            _waitingPassage == null && !WaitingOnQueenPulley
                ? Localize("Still waiting for your friend at this exit.") : PassageStatus(net),
            5.0,
            1.0);
    }


    // A route may start in a side room (e.g. StiltVillage -> T_Crypt).
    // Resolve the voters' layer without changing the spectating hero until commit.
    private static Level? ExitSearchLevel(Level current, int room)
    {
        if (room < 0) return null;
        if (MobSync.MobRoom(current) == room) return current;
        if (!WorldSync.IsLocalPlayerDowned() || current.game?.subLevels is not { } layers)
            return null;
        var id = current.map?.id?.ToString();
        for (int i = 0; i < layers.length; i++)
            if (layers.getDyn(i) is Level layer && layer.map?.id?.ToString() == id &&
                MobSync.MobRoom(layer) == room) return layer;
        return null;
    }

    private void TryDelayedDownedExitFollow(Hero hero, Level? level, NetNode net)
    {
        if (hero == null || level == null || net == null || !net.IsAlive)
            return;
        if (!net.IsHost || !WorldSync.IsLocalPlayerDowned() || (_localPressed && _localInsideCircle) ||
            _transitionDoorKey.Length > 0)
        {
            _downedExitFollowDoorKey = string.Empty;
            _downedExitFollowStartedTicks = 0;
            return;
        }

        string candidateKey = string.Empty;
        int candidateRoom = -1;
        foreach (var state in _playerStates.Values)
        {
            if (state == null || state.UserId <= 0)
                continue;
            if (!state.Pressed || !state.InsideCircle || string.IsNullOrWhiteSpace(state.DoorKey))
                continue;
            if (IsPlayerDownedForExit(state.UserId, net.id))
                continue;
            if (!AreAllPlayersReadyForDoor(state.DoorKey, net))
                continue;
            candidateKey = state.DoorKey;
            candidateRoom = state.Room;
            break;
        }

        if (string.IsNullOrWhiteSpace(candidateKey))
        {
            _downedExitFollowDoorKey = string.Empty;
            _downedExitFollowStartedTicks = 0;
            return;
        }

        var target = FindExitTargetByDoorKey(ExitSearchLevel(level, candidateRoom), candidateKey);
        if (target == null)
            return;

        if (!string.Equals(_downedExitFollowDoorKey, candidateKey, StringComparison.Ordinal))
        {
            _downedExitFollowDoorKey = candidateKey;
            _downedExitFollowStartedTicks = Stopwatch.GetTimestamp();
            // Briefly debounce the last survivor's ready message before committing.
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(_downedExitFollowStartedTicks).TotalSeconds;
        if (elapsed < DownedExitFollowDelaySeconds)
            return;

        try
        {
            // Downed follow still belongs to the same host-authored EXITCOMMIT transaction. The
            // previous timer path invoked the native door directly on every peer and could send a
            // downed client into an independently generated destination. Clients now wait; only
            // the host can authorize and activate this transition.
            if (TryBeginCoordinatedTransition(net, target, hero))
            {
                TriggerExitTransition(target, hero, null);
                _downedExitFollowStartedTicks = 0;
            }
        }
        catch (Exception ex)
        {
            _log.Warning("[ExitSync] Delayed downed-player exit follow failed: {Message}", ex.Message);
        }
    }

    private void TriggerExitTransition(Entity target, Hero hero, Action? origActivate)
    {
        if (target == null || hero == null)
            return;

        if (target is ExitToQueenTrigger queen && StartQueenAscent(queen, hero)) return;

        // Also check the client before invoking the native loader.
        if (target is BossRushDoor door && LobbySession.NetRef is { IsHost: false } && !TryPassBossRushLaunchGate(door))
            return;

        if (LobbySession.NetRef is { IsAlive: true } session)
        {
            WorldSync.PreparePartyForExit(target, session);
            if (target is ExitToRichterCastle)
                WorldSync.BeginRichterVisit(session, target._level.map.id.ToString());
            else if (target is dc.en.inter.exit.RichterCastleExit castle)
                WorldSync.BeginRichterReturn(session, castle.destLevel?.ToString());
            // activateSubLevel replaces the native hero.
            hero = WorldSync.me;
        }

        _waitingPassage = null;
        _transitionDoorKey = ExitKey(target);
        ApplyLocalTimerPause(false);

        // Hold mob packets until the destination registry is ready and the hero
        // is attached to the active level, including the native loading frames.
        SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();

        WorldSync.PrepareRemoteKingsForLevelTransition(
            string.Create(
                CultureInfo.InvariantCulture,
                $"exit-activate:{target.GetType().Name}:{_transitionDoorKey}"));
        _suppressDoorActivateHook = true;
        try
        {
            if (target is BankEntrance chest)
                EnterBank(chest, hero);
            else if (origActivate != null)
                origActivate();
            else
                InvokeExitTargetActivate(target, hero);
        }
        catch (Exception ex)
        {
            if (target is ExitToRichterCastle or dc.en.inter.exit.RichterCastleExit)
                WorldSync.ClearRichterReturn();
            _log.Warning("[ExitSync] Failed to trigger level exit transition: {Message}", ex.Message);
            _transitionDoorKey = string.Empty;
        }
        finally
        {
            _suppressDoorActivateHook = false;
        }
    }

    private static void InvokeExitTargetActivate(Entity target, Hero hero)
    {
        if (target is FallToLevelTrigger shaft)
            shaft.trigger(hero);
        else if (target is ExitToDeathTrigger death)
            death.trigger(hero);
        else if (target is ExitToDookuTrigger dooku)
            dooku.trigger(hero);
        else if (target is ExitToQueenTrigger queen)
            queen.trigger(hero);
        else if (target is dc.en.Interactive interactive)
            interactive.onActivate(hero, false);
    }

    /// <summary>
    /// Non-blocking gate for a fresh Boss Rush entry. Returns true when the authoritative launch is
    /// synchronized and this peer may invoke the native loader. While it returns false the door
    /// coordinator simply retries next frame; after a bounded timeout it cancels the launch cleanly
    /// (never falling back to a locally generated Boss Rush).
    /// </summary>
    private bool TryPassBossRushLaunchGate(BossRushDoor target)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return true;

        // Arena progression reuses the current run.
        if (SafeRead(() => WorldSync.me?._level?.game?.isBossRush() ?? false, false))
        {
            ClearBossRushGate();
            return true;
        }

        var key = BuildDoorKey(target.cx, target.cy, MobSync.MobRoom(target._level));
        if (net.IsHost)
        {
            // Only stage the door agreed upon by the survivors. A downed host follows
            // this path too, even though it never triggered the native door hook.
            if (SafeRead(() => target.locked, true)) return false;
            if (_bossRushGateDoorKey.Length > 0 && _bossRushGateDoorKey != key)
                LobbySession.CancelPrecommittedHostRunSeed("boss_rush_door_changed");
            if (!LobbySession.HasPrecommittedHostBossRushLaunch())
                PrecommitBossRushEntranceSeed(target);
        }
        if (LobbySession.TryBeginLocalBossRushLoad(out var reason))
        {
            // Validate the real, runtime-sourced Boss Rush variant (this door's bossRushType) against
            // the authoritative host Route before the client invokes the native loader. A mismatch is
            // a genuine divergence (different Boss Rush entry) and is surfaced in the logs.
            if (!net.IsHost)
            {
                var localVariant = SafeRead(() => target.bossRushType?.ToString() ?? string.Empty, string.Empty);
                LobbySession.ValidateClientBossRushVariant(localVariant);
            }
            if (!string.IsNullOrEmpty(_bossRushGateDoorKey))
                BossSyncDiag.Trace("launch gate cleared role={Role} door={Door}", BossSyncDiag.Role(net), _bossRushGateDoorKey);
            ClearBossRushGate();
            return true;
        }

        if (!string.Equals(_bossRushGateDoorKey, key, StringComparison.Ordinal))
        {
            _bossRushGateDoorKey = key;
            _bossRushGateStartTicks = Stopwatch.GetTimestamp();
            BossSyncDiag.Trace(
                "launch gate hold role={Role} door={Door} reason={Reason}",
                BossSyncDiag.Role(net),
                key,
                reason);
            return false;
        }

        if (Stopwatch.GetElapsedTime(_bossRushGateStartTicks).TotalSeconds >= BossRushLaunchGateTimeoutSeconds)
        {
            ClearBossRushGate();
            _localPressed = false;
            _transitionDoorKey = string.Empty;
            BossSyncDiag.Warn(
                "launch gate TIMEOUT role={Role} door={Door} reason={Reason}",
                BossSyncDiag.Role(net),
                key,
                reason);
            LobbySession.CancelBossRushLaunchGate($"boss rush launch sync timed out ({reason})");
            MultiplayerUI.PushSystemMessage(
                Localize("Boss Rush could not synchronize with your friend. Approach the door again to retry."),
                7.0,
                1.0);
        }

        return false;
    }

    private void ClearBossRushGate()
    {
        _bossRushGateDoorKey = string.Empty;
        _bossRushGateStartTicks = 0;
    }

    private bool ConsumeIncomingExitReadyStates(NetNode net)
    {
        if (!net.TryConsumeExitReadyStates(out var states))
            return false;

        try
        {
            var currentLevel = WorldSync.me?._level ?? _lastLevel;
            var localId = net.id;
            var anyChanged = false;
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                if (state.UserId <= 0 || state.UserId == localId)
                    continue;

                var wasReady = _playerStates.TryGetValue(state.UserId, out var prev) &&
                               prev.Pressed &&
                               prev.InsideCircle &&
                               prev.DoorCx == state.DoorCx &&
                               prev.DoorCy == state.DoorCy && prev.Room == state.Room;
                var isReady = state.Pressed && state.InsideCircle;

                // Level boundary: a door key is only meaningful inside the level it came from.
                // A peer that has already moved on (or has not arrived yet) must not be counted as
                // "ready at this door" just because the grid coordinates happen to collide.
                var reportedLevelId = state.LevelId ?? string.Empty;
                var localLevelId = SafeRead(() => currentLevel?.map?.id?.ToString() ?? string.Empty, string.Empty);
                if (reportedLevelId.Length > 0 &&
                    localLevelId.Length > 0 &&
                    !string.Equals(reportedLevelId, localLevelId, StringComparison.Ordinal))
                {
                    // Record presence (so the player still counts as connected) but never as ready.
                    var otherLevelState = GetOrCreatePlayerState(state.UserId);
                    anyChanged |= ApplyPlayerState(
                        otherLevelState,
                        string.Empty,
                        0,
                        0,
                        pressed: false,
                        insideCircle: false,
                        state.IsOutOfGame,
                        state.IsOnScreen);
                    otherLevelState.LevelId = reportedLevelId;
                    otherLevelState.LastTick = Stopwatch.GetTimestamp();
                    continue;
                }

                var trackedState = GetOrCreatePlayerState(state.UserId);
                anyChanged |= ApplyPlayerState(
                    trackedState,
                    BuildDoorKey(state.DoorCx, state.DoorCy, state.Room),
                    state.DoorCx,
                    state.DoorCy,
                    state.Pressed,
                    state.InsideCircle,
                    state.IsOutOfGame,
                    state.IsOnScreen);
                trackedState.Room = state.Room;
                trackedState.LevelId = reportedLevelId;
                trackedState.LastTick = Stopwatch.GetTimestamp();

                if (!wasReady && isReady)
                {
                    var target = MobSync.MobRoom(currentLevel) == state.Room
                        ? FindExitTargetByCoordinates(currentLevel, state.DoorCx, state.DoorCy) : null;
                    PushReachedExitMessage(state.UserId, target, net);
                }
            }

            return anyChanged;
        }
        finally
        {
            NetNode.ReleaseConsumedList(states);
        }
    }

    private bool RefreshActivePlayers(NetNode net)
    {
        _activePlayerScratchIds.Clear();
        if (net.id > 0)
            _activePlayerScratchIds.Add(net.id);

        net.CopyRemoteUserIdsTo(_activePlayerScratchIds);

        for (int i = 0; i < WorldSync.clientIds.Length; i++)
        {
            var id = WorldSync.clientIds[i];
            if (id > 0)
                _activePlayerScratchIds.Add(id);
        }
        if (net.IsHost)
            for (int id = 2; id <= CoopParty.Capacity; id++)
                if (net.WaitingForHero(id)) _activePlayerScratchIds.Remove(id);

        if (_activePlayerIds.SetEquals(_activePlayerScratchIds))
            return false;

        _activePlayerIds.Clear();
        _activePlayerIds.UnionWith(_activePlayerScratchIds);
        return true;
    }

    private bool PrunePlayerStates(int localId)
    {
        if (_playerStates.Count == 0)
            return false;

        _stalePlayerIds.Clear();
        foreach (var pair in _playerStates)
        {
            if (pair.Key == localId)
                continue;
            if (_activePlayerIds.Contains(pair.Key))
                continue;
            _stalePlayerIds.Add(pair.Key);
        }

        if (_stalePlayerIds.Count == 0)
            return false;

        for (int i = 0; i < _stalePlayerIds.Count; i++)
            _playerStates.Remove(_stalePlayerIds[i]);

        return true;
    }

    private void UpdateLocalPlayerState(NetNode net, bool forceSend)
    {
        var localId = net.id;
        if (localId <= 0)
            return;

        var trackedState = GetOrCreatePlayerState(localId);
        var localStateChanged = ApplyPlayerState(
            trackedState,
            _localDoorKey,
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen);
        trackedState.LastTick = Stopwatch.GetTimestamp();
        if (localStateChanged)
            MarkExitUiStateDirty();

        var now = Stopwatch.GetTimestamp();
        // Changes (including leaving the circle) are always sent immediately.
        var resendTicks = (long)(Stopwatch.Frequency * (_localInsideCircle ? ExitStateResendSeconds : 1.0));
        var stateFlags = BuildLocalStateFlags();
        var changed = !_hasLastSentState ||
                      _lastSentDoorCx != _localDoorCx ||
                      _lastSentDoorCy != _localDoorCy ||
                      _lastSentStateFlags != stateFlags;
        var timedOut = _lastLocalStateSendTick == 0 || now - _lastLocalStateSendTick >= resendTicks;
        if (!forceSend && !changed && !timedOut)
            return;

        net.SendExitReady(
            _localDoorCx,
            _localDoorCy,
            _localPressed,
            _localInsideCircle,
            _localDoorOutOfGame,
            _localDoorOnScreen,
            SafeRead(() => WorldSync.me?._level?.map?.id?.ToString() ?? string.Empty, string.Empty),
            System.Math.Max(0, MobSync.MobRoom(WorldSync.me?._level)));
        _hasLastSentState = true;
        _lastSentDoorCx = _localDoorCx;
        _lastSentDoorCy = _localDoorCy;
        _lastSentStateFlags = stateFlags;
        _lastLocalStateSendTick = now;
    }

    private bool AreAllPlayersReadyForDoor(string doorKey, NetNode net)
    {
        if (string.IsNullOrWhiteSpace(doorKey))
            return false;

        EnsureReadyStateCache(net);
        var expected = _cachedExpectedPlayerCount;
        if (expected <= 1)
            return true;

        _readyPlayerCounts.TryGetValue(doorKey, out var ready);
        return ready >= expected;
    }

    private int ComputeExpectedPlayerCount(NetNode net)
    {
        var localId = net.id;
        var expected = 0;

        foreach (var userId in _activePlayerIds)
        {
            if (userId <= 0)
                continue;
            if (IsPlayerDownedForExit(userId, localId))
                continue;
            expected++;
        }

        var aliveStates = 0;
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId <= 0)
                continue;
            if (IsPlayerDownedForExit(state.UserId, localId))
                continue;
            aliveStates++;
        }
        if (aliveStates > expected)
            expected = aliveStates;

        if (net.IsHost)
        {
            var hostExpected = 1 + NetNode.ConnectedClientCount;
            if (localId > 0 && IsPlayerDownedForExit(localId, localId))
                hostExpected--;

            foreach (var userId in _activePlayerIds)
            {
                if (userId <= 0 || userId == localId)
                    continue;
                if (IsPlayerDownedForExit(userId, localId))
                    hostExpected--;
            }

            if (hostExpected < 0)
                hostExpected = 0;
            if (hostExpected > expected)
                expected = hostExpected;
        }

        if (expected <= 0 && localId > 0 && !IsPlayerDownedForExit(localId, localId))
            expected = 1;

        return System.Math.Max(1, expected);
    }

    private static bool IsPlayerDownedForExit(int userId, int localId)
    {
        if (userId <= 0)
            return false;

        if (localId > 0 && userId == localId)
            return WorldSync.IsLocalPlayerDowned();

        return WorldSync.IsDownedForParty(userId);
    }

    private string PassageStatus(NetNode net)
    {
        EnsureReadyStateCache(net);
        _readyPlayerCounts.TryGetValue(_localDoorKey, out var ready);
        var count = BuildCounterLabel(ready, _cachedExpectedPlayerCount);
        if (_waitingPassage is FallToLevelTrigger)
            return Tr.Of($"等待队友跳下  {count}", $"Waiting for the party to jump  {count}", $"Ждем, пока все спрыгнут  {count}");
        if (WaitingOnQueenPulley)
            return Tr.Of($"等待队友踩下绳扣  {count}", $"Waiting for the party to step on the pulley  {count}", $"Ждем, пока все встанут на подъемник  {count}");
        return Tr.Of($"等待队友进入  {count}", $"Waiting for the party to enter  {count}", $"Ждем, пока все войдут  {count}");
    }

    private void PushReachedExitMessage(int userId, Entity? target, NetNode net)
    {
        if (IsPassage(target) && userId == net.id)
        {
            MultiplayerUI.PushSystemMessage(PassageStatus(net), 5.0, 1.0);
            return;
        }
        var playerName = ResolveUserDisplayName(userId, net);
        var destination = ResolveExitDestinationName(target);
        MultiplayerUI.PushSystemMessage(FormatLocalized("{0} reached the exit to {1}", playerName, destination));
    }

    private static string ResolveExitDestinationName(Entity? target)
    {
        if (target is BankEntrance) return Tr.Of("银行", "the Bank", "Банк");
        if (target is ExitToRichterCastle) return Tr.Of("里希特模式", "Richter Mode", "Режим Рихтера");
        if (target is ExitToDeathTrigger) return Tr.Of("死神", "Death", "Смерть");
        if (target is ExitToDookuTrigger) return Tr.Of("德古拉", "Dracula", "Дракула");
        if (target is ExitToQueenTrigger) return Tr.Of("王后", "the Queen", "Королева");
        if (target == null)
            return Localize("next area");

        if (target is Exit exit)
        {
            var byFunc = SafeRead(() => exit.getDestName()?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byFunc))
                return byFunc.Trim();

            var byField = SafeRead(() => exit.destName?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byField))
                return byField.Trim();

            var byLevel = SafeRead(() => exit.destLevel?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(byLevel))
                return byLevel.Trim();
        }

        if (target is Portal portal)
        {
            var mapId = SafeRead(() => portal.destMap?.id?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(mapId))
                return mapId.Trim();
        }

        if (target is BossRushDoor bossDoor)
        {
            var type = SafeRead(() => bossDoor.bossRushType?.ToString() ?? string.Empty, string.Empty);
            if (!string.IsNullOrWhiteSpace(type))
                return type.Trim();
            return Localize("Boss Rush");
        }

        return Localize("next area");
    }

    private static string ResolveUserDisplayName(int userId, NetNode net)
    {
        if (userId <= 0)
            return Localize("Guest");

        if (net.id > 0 && userId == net.id)
            return string.IsNullOrWhiteSpace(LobbySession.Username) ? Localize("Guest") : LobbySession.Username.Trim();

        if (net.TryGetRemoteUsername(userId, out var username))
        {
            var name = username?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }

        if (userId == 1 && !string.IsNullOrWhiteSpace(LobbySession.RemoteUsername))
            return LobbySession.RemoteUsername.Trim();

        return FormatLocalized("Player {0}", userId);
    }

    private static string Localize(string value)
    {
        try
        {
            var localized = Lang.Class.t.get(value.AsHaxeString(), null)?.ToString();
            if (!string.IsNullOrWhiteSpace(localized))
                return localized;
        }
        catch
        {
        }

        return value;
    }

    private static string FormatLocalized(string format, params object[] args)
    {
        var localizedFormat = Localize(format);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, localizedFormat, args);
        }
        catch
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
    }

    private static string BuildDoorKey(int cx, int cy, int room) =>
        string.Create(CultureInfo.InvariantCulture, $"{room}@{cx}:{cy}");

    private static bool TryParseDoorKey(string key, out int cx, out int cy)
    {
        cx = 0;
        cy = 0;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        int start = key.IndexOf('@') + 1;
        if (start <= 0) return false;
        var sep = key.IndexOf(':');
        if (sep <= start || sep >= key.Length - 1)
            return false;

        return int.TryParse(key.AsSpan(start, sep - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out cx) &&
               int.TryParse(key.AsSpan(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out cy);
    }

    private Entity? FindExitTargetByDoorKey(Level? level, string key)
    {
        if (level == null || string.IsNullOrWhiteSpace(key))
            return null;

        EnsureExitTargetCandidates(level);
        if (_exitTargetsByDoorKey.TryGetValue(key, out var direct))
        {
            if (IsTrackedExitTargetCandidate(level, direct))
                return direct;

            _exitTargetsByDoorKey.Remove(key);
        }

        if (!TryParseDoorKey(key, out var cx, out var cy) || key != BuildDoorKey(cx, cy, MobSync.MobRoom(level)))
            return null;
        return FindExitTargetByCoordinates(level, cx, cy);
    }

    private Entity? FindExitTargetByCoordinates(Level? level, int cx, int cy)
    {
        if (level == null)
            return null;

        EnsureExitTargetCandidates(level);
        var key = BuildDoorKey(cx, cy, MobSync.MobRoom(level));
        if (_exitTargetsByDoorKey.TryGetValue(key, out var direct))
        {
            if (IsTrackedExitTargetCandidate(level, direct))
                return direct;

            _exitTargetsByDoorKey.Remove(key);
        }

        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var entity = _exitTargetCandidates[i];
            if (!IsTrackedExitTargetCandidate(level, entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (ExitCell(entity!) == (cx, cy))
            {
                _exitTargetsByDoorKey[key] = entity!;
                if (removedCandidates > 0)
                    HandleRemovedExitTargetCandidates();
                return entity;
            }
        }

        if (removedCandidates > 0)
            HandleRemovedExitTargetCandidates();

        return null;
    }

    private static bool IsSupportedExitTarget(Entity? entity)
    {
        return entity is Exit or Portal or BossRushDoor or BankEntrance or ExitToRichterCastle || IsPassage(entity);
    }

    private static bool IsAvailableExitTarget(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return false;
        if (!SafeRead(() => entity!.visible, true))
            return false;
        if (entity is BankEntrance bank && (!bank.isOpen || bank.isLock))
            return false;
        if (entity is ExitToRichterCastle richter && !richter.get_active())
            return false;
        if (entity is BossRushDoor bossDoor && SafeRead(() => bossDoor.locked, false))
            return false;
        
        // Prevent boss arena doors from being available for clients during active boss fights
        var net = LobbySession.NetRef;
        if (net != null && !net.IsHost && IsInBossFight())
            return false;
            
        return true;
    }

    private static bool IsInBossFight()
    {
        try
        {
            var hero = WorldSync.me;
            if (hero == null || hero._level == null)
                return false;
            
            var level = hero._level;
            var boss = level.boss;
            if (boss != null && !boss.destroyed && boss.life > 0 &&
                (boss is not dc.en.mob.Medusa medusa || medusa.isReady()))
                return true;
            
            // The old level-id fallback kept this true for the whole boss level — including
            // after the kill — which permanently disabled the client's exit door and made the
            // activate hook fall through to an uncoordinated native transition (one player
            // forwards, one stuck). Use the live tracked boss registry instead: it goes false
            // the moment the encounter actually ends and also covers Boss Rush duo clones.
            return SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
        }
        catch
        {
        }
        return false;
    }

    private DoorVisual EnsureDoorVisual(Entity target)
    {
        var key = ExitKey(target);
        if (_doorVisuals.TryGetValue(key, out var existing))
        {
            existing.Door = target;
            existing.DoorKey = key;
            return existing;
        }

        var visual = new DoorVisual
        {
            Door = target,
            DoorKey = key
        };

        var parent = VoteLocation(target).spr;
        if (parent != null)
        {
            try
            {
                visual.Circle = new Graphics(parent);
                DrawDoorCircle(visual.Circle, false);
                visual.Circle.visible = true;
            }
            catch
            {
                visual.Circle = null;
            }

            try
            {
                var net = LobbySession.NetRef;
                if (net != null && net.IsAlive)
                    EnsureReadyStateCache(net);

                var expected = net != null && net.IsAlive ? _cachedExpectedPlayerCount : System.Math.Max(1, _activePlayerIds.Count);
                var initialLabel = BuildCounterLabel(0, expected);
                visual.Counter = Assets.Class.makeText(initialLabel.AsHaxeString(), dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()), false, parent);
                visual.Counter.customScale = CounterScale;
                visual.Counter.onResize();
                visual.Counter.textColor = CounterColor;
                visual.Counter.alpha = 1.0;
                visual.Counter.y = -ExitCounterYOffsetPx;
                visual.Counter.visible = true;
            }
            catch
            {
                visual.Counter = null;
            }
        }

        _doorVisuals[key] = visual;
        _doorVisualRefreshDirty = true;
        return visual;
    }

    private void UpdateDoorVisual(DoorVisual visual)
    {
        if (visual.Door == null)
            return;

        if (visual.Circle != null)
        {
            var isActive = !string.IsNullOrEmpty(_localDoorKey) &&
                           string.Equals(_localDoorKey, visual.DoorKey, StringComparison.Ordinal) &&
                           _localInsideCircle;
            if (!visual.LastActive.HasValue || visual.LastActive.Value != isActive)
            {
                DrawDoorCircle(visual.Circle, isActive);
                visual.LastActive = isActive;
            }
            visual.Circle.visible = true;
        }
    }

    private void RefreshDoorVisuals(NetNode? net)
    {
        if (_doorVisuals.Count == 0)
        {
            _doorVisualRefreshDirty = false;
            return;
        }

        if (!_doorVisualRefreshDirty)
            return;

        if (net != null && net.IsAlive)
            EnsureReadyStateCache(net);

        var expected = net != null && net.IsAlive ? _cachedExpectedPlayerCount : System.Math.Max(1, _activePlayerIds.Count);

        foreach (var visual in _doorVisuals.Values)
        {
            UpdateDoorVisual(visual);
            UpdateDoorCounterVisual(visual, expected);
        }

        _doorVisualRefreshDirty = false;
    }

    private void UpdateDoorCounterVisual(DoorVisual visual, int expected)
    {
        var counter = visual.Counter;
        if (counter == null)
            return;

        _readyPlayerCounts.TryGetValue(visual.DoorKey, out var ready);
        if (visual.LastReadyCount != ready || visual.LastExpectedCount != expected)
        {
            var label = BuildCounterLabel(ready, expected);
            counter.set_text(label.AsHaxeString());
            visual.LastReadyCount = ready;
            visual.LastExpectedCount = expected;
            visual.LastTextWidth = SafeRead(() => counter.textWidth, label.Length * 10);
            var textWidth = visual.LastTextWidth > 0 ? visual.LastTextWidth : label.Length * 10;
            counter.x = -(textWidth * counter.scaleX) * 0.5;
        }

        counter.visible = true;
    }

    private static string BuildCounterLabel(int ready, int expected)
    {
        if (ready < 0)
            ready = 0;
        if (expected < 1)
            expected = 1;
        if (ready > expected)
            ready = expected;
        return string.Create(CultureInfo.InvariantCulture, $"{ready}/{expected}");
    }

    private static void DrawDoorCircle(Graphics circle, bool active)
    {
        if (circle == null)
            return;

        try
        {
            Graphics g = circle;
            g.clear();
            int color = CircleColor;
            double alpha = active ? CircleAlphaActive : CircleAlphaIdle;
            g.beginFill(Ref<int>.From(ref color), Ref<double>.From(ref alpha));
            g.drawCircle(0.0, 0.0, ExitCircleRadiusPx, Ref<int>.Null);
            g.endFill();
        }
        catch
        {
        }
    }

    private void EnsureExitTargetCandidates(Level? level)
    {
        if (level == null || level.entities == null)
        {
            _exitTargetCandidates.Clear();
            _exitTargetsByDoorKey.Clear();
            _exitCandidatesLevel = null;
            InvalidateNearestExitCache();
            return;
        }

        if (WorldSync.SameRuntimeObject(_exitCandidatesLevel, level))
            return;

        _exitCandidatesLevel = level;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        _queenPlate = null;
        _queenGate = null;
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            var e = entities.getDyn(i) as Entity;
            if (IsSupportedExitTarget(e))
            {
                if (e is ExitToQueenTrigger gate) LocateQueenPulley(gate);
                _exitTargetCandidates.Add(e);
                IndexExitTargetCandidate(e);
            }
        }
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _exitPointerDirty = true;
    }

    private void TryTrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (!WorldSync.SameRuntimeObject(_exitCandidatesLevel, level) || !IsSupportedExitTarget(entity))
            return;

        if (_exitTargetCandidates.Contains(entity))
            return;

        _exitTargetCandidates.Add(entity);
        IndexExitTargetCandidate(entity);
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _exitPointerDirty = true;
    }

    private void TryUntrackExitTargetCandidate(Level? level, Entity? entity)
    {
        if (!WorldSync.SameRuntimeObject(_exitCandidatesLevel, level) || entity == null)
            return;

        var removed = false;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_exitTargetCandidates[i], entity))
            {
                UnindexExitTargetCandidate(entity);
                _exitTargetCandidates.RemoveAt(i);
                removed = true;
            }
        }

        if (removed)
        {
            _exitTargetCandidatesVersion++;
            InvalidateNearestExitCache();
            _exitPointerDirty = true;
        }
    }

    private static bool IsTrackedExitTargetCandidate(Level level, Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return false;
        if (!WorldSync.SameRuntimeObject(entity!._level, level))
            return false;
        if (SafeRead(() => entity.destroyed, false))
            return false;
        return true;
    }

    private Entity? FindNearestExitTarget(Hero hero, Level? level, out bool insideCircle)
    {
        insideCircle = false;
        if (hero == null || level == null)
            return null;

        EnsureExitTargetCandidates(level);
        if (TryGetCachedNearestExitTarget(hero, level, out var cachedTarget, out insideCircle))
            return cachedTarget;

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);

        Entity? best = null;
        var bestDistSq = double.MaxValue;
        var removedCandidates = 0;
        for (int i = _exitTargetCandidates.Count - 1; i >= 0; i--)
        {
            var target = _exitTargetCandidates[i];
            if (!IsTrackedExitTargetCandidate(level, target))
            {
                UnindexExitTargetCandidate(target);
                _exitTargetCandidates.RemoveAt(i);
                removedCandidates++;
                continue;
            }

            if (!IsAvailableExitTarget(target))
                continue;

            var location = VoteLocation(target!);
            var dx = GetEntityX(location) - heroX;
            var dy = GetEntityY(location) - heroY;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = target;
            }
        }

        if (best == null)
        {
            if (removedCandidates > 0)
                HandleRemovedExitTargetCandidates();
            CacheNearestExitTarget(level, hero, null, false);
            return null;
        }

        if (removedCandidates > 0)
            HandleRemovedExitTargetCandidates();
        insideCircle = bestDistSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
        CacheNearestExitTarget(level, hero, best, insideCircle);
        return best;
    }

    private static bool IsEntityInsideExitCircle(Entity entity, Entity target)
    {
        if (entity == null || target == null)
            return false;

        var dx = GetEntityX(entity) - GetEntityX(target);
        var dy = GetEntityY(entity) - GetEntityY(target);
        var distSq = dx * dx + dy * dy;
        return distSq <= ExitCircleRadiusPx * ExitCircleRadiusPx;
    }

    private void UpdateExitPointer(NetNode net)
    {
        if (_exitPointer != null && SafeRead(() => _exitPointer.destroyed, true))
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
            _exitPointerDirty = true;
        }

        if (!_exitPointerDirty && _exitPointer != null)
            return;

        var watchedDoor = ResolveWatchedDoorKey(net);
        if (string.IsNullOrWhiteSpace(watchedDoor))
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (net == null || !net.IsAlive || AreAllPlayersReadyForDoor(watchedDoor, net))
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        if (_exitPointer != null &&
            !SafeRead(() => _exitPointer.destroyed, true) &&
            string.Equals(_exitPointerDoorKey, watchedDoor, StringComparison.Ordinal))
        {
            _exitPointerDirty = false;
            return;
        }

        var level = WorldSync.me?._level ?? _lastLevel;
        var door = FindExitTargetByDoorKey(level, watchedDoor);
        if (door == null)
        {
            ClearExitPointer();
            _exitPointerDirty = false;
            return;
        }

        door = VoteLocation(door);
        if (_exitPointer != null && !SafeRead(() => _exitPointer.destroyed, true))
        {
            _exitPointer.e = door;
            _exitPointerDoorKey = watchedDoor;
            _exitPointerDirty = false;
            return;
        }

        try
        {
            _exitPointer = new Pointer(door, "".AsHaxeString(), 99999.0, MarkerColor);
            _exitPointerDoorKey = watchedDoor;
            PointerFxHelper.SuppressPointerFx(_exitPointer, PointerFxSuppressionKey);
        }
        catch
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
        }
        finally
        {
            _exitPointerDirty = false;
        }
    }

    private string ResolveWatchedDoorKey(NetNode? net)
    {
        if (!_watchedDoorCacheDirty)
            return _cachedWatchedDoorKey;

        if (net != null && net.IsAlive)
            EnsureReadyStateCache(net);

        var watchedDoor = string.Empty;
        if (_localPressed && _localInsideCircle && !string.IsNullOrWhiteSpace(_localDoorKey))
        {
            watchedDoor = _localDoorKey;
        }
        else
        {
            var localId = net?.id ?? 0;
            foreach (var pair in _playerStates)
            {
                var state = pair.Value;
                if (!state.Pressed || !state.InsideCircle)
                    continue;
                if (string.IsNullOrWhiteSpace(state.DoorKey))
                    continue;
                if (state.UserId > 0 && IsPlayerDownedForExit(state.UserId, localId))
                    continue;

                watchedDoor = state.DoorKey;
                break;
            }
        }

        _cachedWatchedDoorKey = watchedDoor;
        _watchedDoorCacheDirty = false;
        return watchedDoor;
    }

    private void ClearExitPointer()
    {
        if (_exitPointer == null)
            return;

        try
        {
            _exitPointer.destroy();
        }
        catch
        {
        }
        finally
        {
            _exitPointer = null;
            _exitPointerDoorKey = string.Empty;
        }
    }

    private void PruneDoorVisuals(Level? currentLevel)
    {
        if (_doorVisuals.Count == 0)
            return;

        _staleDoorVisualKeys.Clear();
        foreach (var pair in _doorVisuals)
        {
            var door = pair.Value.Door;
            var remove = door == null || currentLevel == null;
            if (!remove && door != null)
            {
                remove = !WorldSync.SameRuntimeObject(door._level, currentLevel) || SafeRead(() => door.destroyed, true);
            }

            if (!remove)
                continue;

            _staleDoorVisualKeys.Add(pair.Key);
        }

        if (_staleDoorVisualKeys.Count == 0)
            return;

        for (int i = 0; i < _staleDoorVisualKeys.Count; i++)
            RemoveDoorVisual(_staleDoorVisualKeys[i]);

        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

    private void RemoveDoorVisual(string key)
    {
        if (!_doorVisuals.TryGetValue(key, out var visual))
            return;

        try { visual.Circle?.remove(); } catch { }
        try { visual.Counter?.remove(); } catch { }
        _doorVisuals.Remove(key);
        _doorVisualRefreshDirty = true;
    }

    private void ResetLevelState(Level? newLevel)
    {
        _queenGate = null;
        _queenPlate = null;
        _queenAscentStarted = 0;
        _waitingPassage = null;
        _lastLevel = newLevel;
        _exitCandidatesLevel = null;
        _exitTargetCandidates.Clear();
        _exitTargetsByDoorKey.Clear();
        _exitTargetCandidatesVersion = 0;
        InvalidateNearestExitCache();
        _localDoorKey = string.Empty;
        _localDoorCx = 0;
        _localDoorCy = 0;
        _localPressed = false;
        _localInsideCircle = false;
        _localDoorOutOfGame = true;
        _localDoorOnScreen = false;
        _lastLocalStateSendTick = 0;
        _hasLastSentState = false;
        _lastSentDoorCx = 0;
        _lastSentDoorCy = 0;
        _lastSentStateFlags = 0;
        _transitionDoorKey = string.Empty;
        ClearBossRushGate();
        // Must reset per level. A stale non-zero value carried into the next biome would already be
        // older than the fallback window, so the client's very first rendezvous there would skip
        // waiting for the host commit entirely and transition on its own.
        _clientAwaitingCommitSinceTicks = 0;
        _exitStallDoorKey = string.Empty;
        _exitStallStartedTicks = 0;
        _nextExitStallLogTicks = 0;
        // NetNode owns the sequence across levels. A new lobby starts at zero.
        _downedExitFollowDoorKey = string.Empty;
        _downedExitFollowStartedTicks = 0;
        _readyStateCacheDirty = true;
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
        _cachedExpectedPlayerCount = 1;
        _cachedWatchedDoorKey = string.Empty;
        _hasCachedDownedSignature = false;
        _cachedDownedSignature = 0;
        _exitPointerDoorKey = string.Empty;

        _staleDoorVisualKeys.Clear();
        foreach (var key in _doorVisuals.Keys)
            _staleDoorVisualKeys.Add(key);
        for (int i = 0; i < _staleDoorVisualKeys.Count; i++)
            RemoveDoorVisual(_staleDoorVisualKeys[i]);

        _playerStates.Clear();
        _activePlayerIds.Clear();
        _activePlayerScratchIds.Clear();
        _readyPlayerCounts.Clear();
        ClearExitPointer();
        ApplyLocalTimerPause(false);
    }

    private void InvalidateNearestExitCache()
    {
        _nearestExitCacheLevel = null;
        _nearestExitCacheHasValue = false;
        _nearestExitCacheHeroX = double.NaN;
        _nearestExitCacheHeroY = double.NaN;
        _nearestExitCacheInsideCircle = false;
        _nearestExitCacheCandidatesVersion = -1;
        _nearestExitCacheTarget = null;
    }

    private bool TryGetCachedNearestExitTarget(Hero hero, Level level, out Entity? target, out bool insideCircle)
    {
        target = null;
        insideCircle = false;
        if (!_nearestExitCacheHasValue ||
            !ReferenceEquals(_nearestExitCacheLevel, level) ||
            _nearestExitCacheCandidatesVersion != _exitTargetCandidatesVersion)
        {
            return false;
        }

        var heroX = GetEntityX(hero);
        var heroY = GetEntityY(hero);
        var dx = heroX - _nearestExitCacheHeroX;
        var dy = heroY - _nearestExitCacheHeroY;
        if (dx * dx + dy * dy > NearestExitCacheReuseDistanceSq)
            return false;

        target = _nearestExitCacheTarget;
        if (target == null)
        {
            insideCircle = _nearestExitCacheInsideCircle;
            return true;
        }
        if (!IsTrackedExitTargetCandidate(level, target) || !IsAvailableExitTarget(target))
        {
            InvalidateNearestExitCache();
            target = null;
            return false;
        }

        insideCircle = IsEntityInsideExitCircle(hero, VoteLocation(target));
        _nearestExitCacheInsideCircle = insideCircle;
        return true;
    }

    private void CacheNearestExitTarget(Level level, Hero hero, Entity? target, bool insideCircle)
    {
        _nearestExitCacheLevel = level;
        _nearestExitCacheHasValue = true;
        _nearestExitCacheHeroX = GetEntityX(hero);
        _nearestExitCacheHeroY = GetEntityY(hero);
        _nearestExitCacheInsideCircle = insideCircle;
        _nearestExitCacheCandidatesVersion = _exitTargetCandidatesVersion;
        _nearestExitCacheTarget = target;
    }

    private void ApplyLocalTimerPause(bool paused)
    {
        if (_timerPausedByExit == paused)
            return;

        var game = WorldSync.Instance?.game;
        if (game?.data == null)
            return;

        try
        {
            game.data.stopGameTime = paused;
            _timerPausedByExit = paused;
        }
        catch
        {
        }
    }

    private static double GetEntityX(Entity e)
    {
        if (e == null)
            return 0.0;
        if (e.spr != null)
            return e.spr.x;
        return e.cx * 24.0;
    }

    private static double GetEntityY(Entity e)
    {
        if (e == null)
            return 0.0;
        if (e.spr != null)
            return e.spr.y;
        return e.cy * 24.0;
    }

    private static T SafeRead<T>(Func<T> getter, T fallback)
    {
        try { return getter(); } catch { return fallback; }
    }

    private void MarkExitUiStateDirty()
    {
        _readyStateCacheDirty = true;
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

    private bool RefreshDownedSignature(int localId)
    {
        unchecked
        {
            var signature = 17;
            foreach (var userId in _activePlayerIds)
            {
                var downed = IsPlayerDownedForExit(userId, localId) ? 1 : 0;
                var combined = (userId * 397) ^ downed;
                signature += combined;
                signature ^= combined;
            }

            if (_hasCachedDownedSignature && signature == _cachedDownedSignature)
                return false;

            _cachedDownedSignature = signature;
            _hasCachedDownedSignature = true;
            return true;
        }
    }

    private void EnsureReadyStateCache(NetNode net)
    {
        if (!_readyStateCacheDirty)
            return;

        _readyPlayerCounts.Clear();
        foreach (var state in _playerStates.Values)
        {
            if (state.UserId <= 0)
                continue;
            if (IsPlayerDownedForExit(state.UserId, net.id))
                continue;
            if (!state.Pressed || !state.InsideCircle)
                continue;
            if (string.IsNullOrWhiteSpace(state.DoorKey))
                continue;

            if (_readyPlayerCounts.TryGetValue(state.DoorKey, out var count))
                _readyPlayerCounts[state.DoorKey] = count + 1;
            else
                _readyPlayerCounts[state.DoorKey] = 1;
        }

        _cachedExpectedPlayerCount = ComputeExpectedPlayerCount(net);
        _readyStateCacheDirty = false;
    }

    private bool ApplyNearestExitSelection(Entity? nearestTarget, bool insideCircle)
    {
        var newDoorKey = nearestTarget != null ? ExitKey(nearestTarget) : string.Empty;
        var (newDoorCx, newDoorCy) = nearestTarget != null ? ExitCell(nearestTarget) : (0, 0);
        var location = nearestTarget == null ? null : VoteLocation(nearestTarget);
        var newDoorOutOfGame = location == null || SafeRead(() => location.isOutOfGame, false);
        var newDoorOnScreen = location != null && SafeRead(() => location.isOnScreen, false);
        var newInsideCircle = nearestTarget != null && insideCircle;

        if (string.Equals(_localDoorKey, newDoorKey, StringComparison.Ordinal) &&
            _localDoorCx == newDoorCx &&
            _localDoorCy == newDoorCy &&
            _localDoorOutOfGame == newDoorOutOfGame &&
            _localDoorOnScreen == newDoorOnScreen &&
            _localInsideCircle == newInsideCircle)
        {
            return false;
        }

        _localDoorKey = newDoorKey;
        _localDoorCx = newDoorCx;
        _localDoorCy = newDoorCy;
        _localDoorOutOfGame = newDoorOutOfGame;
        _localDoorOnScreen = newDoorOnScreen;
        _localInsideCircle = newInsideCircle;
        return true;
    }

    private static bool ApplyPlayerState(
        PlayerExitState trackedState,
        string doorKey,
        int doorCx,
        int doorCy,
        bool pressed,
        bool insideCircle,
        bool isOutOfGame,
        bool isOnScreen)
    {
        if (trackedState == null)
            return false;

        var changed =
            !string.Equals(trackedState.DoorKey, doorKey, StringComparison.Ordinal) ||
            trackedState.DoorCx != doorCx ||
            trackedState.DoorCy != doorCy ||
            trackedState.Pressed != pressed ||
            trackedState.InsideCircle != insideCircle ||
            trackedState.IsOutOfGame != isOutOfGame ||
            trackedState.IsOnScreen != isOnScreen;

        trackedState.DoorKey = doorKey;
        trackedState.DoorCx = doorCx;
        trackedState.DoorCy = doorCy;
        trackedState.Pressed = pressed;
        trackedState.InsideCircle = insideCircle;
        trackedState.IsOutOfGame = isOutOfGame;
        trackedState.IsOnScreen = isOnScreen;
        return changed;
    }

    private PlayerExitState GetOrCreatePlayerState(int userId)
    {
        if (!_playerStates.TryGetValue(userId, out var state))
        {
            state = new PlayerExitState
            {
                UserId = userId
            };
            _playerStates[userId] = state;
        }

        return state;
    }

    private byte BuildLocalStateFlags()
    {
        byte flags = 0;
        if (_localPressed)
            flags |= 1;
        if (_localInsideCircle)
            flags |= 2;
        if (_localDoorOutOfGame)
            flags |= 4;
        if (_localDoorOnScreen)
            flags |= 8;
        return flags;
    }

    private void IndexExitTargetCandidate(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return;

        var key = ExitKey(entity!);
        _exitTargetsByDoorKey[key] = entity!;
    }

    private void UnindexExitTargetCandidate(Entity? entity)
    {
        if (!IsSupportedExitTarget(entity))
            return;

        var key = ExitKey(entity!);
        if (_exitTargetsByDoorKey.TryGetValue(key, out var indexed) && ReferenceEquals(indexed, entity))
            _exitTargetsByDoorKey.Remove(key);
    }

    private void HandleRemovedExitTargetCandidates()
    {
        _exitTargetCandidatesVersion++;
        InvalidateNearestExitCache();
        _watchedDoorCacheDirty = true;
        _doorVisualRefreshDirty = true;
        _exitPointerDirty = true;
    }

}

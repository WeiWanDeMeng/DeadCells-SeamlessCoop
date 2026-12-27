using System.Runtime.InteropServices;
using System.Globalization;
using System.Reflection;
using dc.pr;
using dc.ui;
using Newtonsoft.Json;
using Serilog;
using SeamlessCoop.MultiplayerModUI.Connection;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using SeamlessCoop.PortableCore;
using SeamlessCoop.Tools;
using ModCore.Modules;


namespace SeamlessCoop
{
    internal static partial class LobbySession
    {
        public static void Initialize(ILogger logger)
        {
            logger.Information("\x1b[32m[[WorldSync.LobbySession] Initializing LobbySession...]\x1b[0m ");
            InitializeRunLaunchHandshake(logger);
            lock (Sync)
            {
                _log = logger;
                _role = NetRole.None;
                _inActualRun = false;
                _serverSeed = null;
                _remoteSeed = null;
                _pendingClientRestartSeed = null;
                _pendingClientRestartReason = string.Empty;
                _pendingAutoStart = false;
                _autoStartTriggered = false;
                _continueLaunchInProgress = false;
                _continueLaunchStartedAt = DateTime.MinValue;
                _genArrived = false;
                _seedArrived = false;
                _deathRestartCooldownUntil = DateTime.MinValue;
                _cachedLevelDescSync = null;
                _hostDisconnectCountdownActive = false;
                _hostDisconnectCountdownGameRef = null;
                _hostDisconnectCountdownUntil = DateTime.MinValue;
                _lastHostDisconnectCountdown = -1;
                _hostDisconnectSavePending = false;
                _hostDisconnectSaveRetryAt = DateTime.MinValue;
                _hostDisconnectSaveDeadline = DateTime.MinValue;
                _menuTransport = ConnectionTransport.Lan;
                _steamLobbyId = 0;
                _steamLobbyCode = string.Empty;
                _steamHostSteamId = 0UL;
                _steamFriendJoinPageActive = false;
                _steamFriendLobbyRefreshInFlight = false;
                _nextSteamFriendLobbyRefreshTicks = 0;
                _steamFriendLobbySignature = string.Empty;
                _steamFriendLobbies.Clear();
                _hasAuthoritativePendingNewGameLaunch = false;
                _authoritativePendingNewGameCustom = false;
                _authoritativePendingNewGameStreamEnabled = false;
                ResetRemoteCoopStateLocked();
                _receivedNewCoopWorldPrepared = false;
                ResetLobbyReadyStateLocked();
                InvalidateGeneratePayloadCacheLocked();
                ResetRunLaunchCompatStateLocked();
                MainThreadPump.ResetMainThreadQueuesLocked();
                ResetClientLaunchSessionLocked();
            }

            TitleMenuHooks.InitializeMenuUiHooks();
        }

        public static void MarkInRun()
        {
            if (_menuTransport == ConnectionTransport.Steam && _role == NetRole.Host && !_inActualRun)
            {
                try { SteamConnect.LockForRun(_steamLobbyId); }
                catch (Exception ex) { _log?.Warning(ex, "[Seamless] Failed to close lobby to new joins"); }
            }
            int consumeSequence = 0;
            lock (Sync)
            {
                _inActualRun = true;
                _continueLaunchInProgress = false;
                _continueLaunchStartedAt = DateTime.MinValue;
                _clientLevelGraphWaitStartedTicks = 0;
                _clientLevelGraphWaitExpired = false;
                MarkClientLaunchInRunLocked();

                // Belt-and-suspenders: once the hero is live, the current remote execute/seed
                // sequence is definitively consumed. Prevents late host rebroadcasts from
                // forcing unconsumed_host_launch restarts on an already-built world.
                consumeSequence = Math.Max(_structuredLaunchExecuteSequence, _remoteSeedSequence);
                if (consumeSequence > 0)
                    MarkRemoteLaunchSequenceConsumedLocked(consumeSequence);
            }
            ClearClientRestartPending();

            if (consumeSequence > 0)
            {
                _log?.Information(
                    "[NetMod][RunLaunch] Marked remote launch consumed seq={Sequence} (mark_in_run)",
                    consumeSequence);
            }

            // Terminal launch signal, outside the lock because it performs a network send.
            // On the client this also stops the host's launch beacon; on the host it publishes the
            // run-live state that a late joiner replays.
            Tools.GameTrace.Event("net", "mark in run (hero live) role={Role}", _role);
            SendRunReadyFromHero();
        }

        internal static bool IsClientInActualRun()
        {
            var state = ReadSessionSnapshot();
            return state.Role == NetRole.Client && state.InActualRun;
        }

        internal static bool IsInActualRun()
        {
            return ReadSessionSnapshot().InActualRun;
        }

        /// <summary>Read-only current session role, for diagnostics outside this class.</summary>
        internal static NetRole CurrentRole
        {
            get { return RunLaunchCoordinator.CurrentRole; }
        }

        public static void SetRole(NetRole role)
        {
            NetRole previous;
            lock (Sync)
            {
                // Read the previous role INSIDE the lock. Reading it outside let two concurrent
                // transitions observe the same "previous" value, so one of them reported a no-op
                // change to the coordinator and its launch state was never reset for the new role.
                previous = _role;
                _role = role;
                if (role == NetRole.None)
                    ClearStructuredLaunchFlagsLocked();
            }

            if (role != NetRole.Host)
                StopHostRunLaunchBeacon($"role_changed_to_{role}");

            if (previous != role)
                Tools.GameTrace.Event("net", "role changed {Previous} -> {Role}", previous, role);

            RunLaunchCoordinator.OnRoleChanged(previous, role);
            if (previous == NetRole.Client && role != NetRole.Client)
            {
                GameDataSync.SwapToLocalSerializerSync();
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:restore-original-user", () =>
                {
                    try
                    {
                        var main = dc.Main.Class.ME;
                        if (main?.user != null)
                            GameDataSync.RestoreOriginalUserState(main.user, true);
                    }
                    catch
                    {
                    }
                });
            }
        }

        internal static int NextWorldSeed(int previous)
        {
            // Select uniformly from the other 999,998 seeds, including at the boundaries.
            if (previous is < 1 or > MaxSeed) return Random.Shared.Next(1, MaxSeed + 1);
            int candidate = Random.Shared.Next(1, MaxSeed);
            return candidate >= previous ? candidate + 1 : candidate;
        }

        public static int ForceGenerateServerSeed(string reason, int? fixedSeed = null)
        {
            var seed = fixedSeed ?? NextWorldSeed(GameDataSync.Seed);
            lock (Sync)
            {
                _serverSeed = seed;
            }
            if (_role == NetRole.Host)
                MUser.UpdateCoopRunSeed(seed, _playerId);
            _log?.Information("[NetMod] Generated host seed {Seed} ({Reason})", seed, reason);
            return seed;
        }

        public static bool TryGetHostRunSeed(out int seed)
        {
            lock (Sync)
            {
                if (_serverSeed.HasValue)
                {
                    seed = _serverSeed.Value;
                    return true;
                }
            }

            seed = 0;
            return false;
        }

        public static void ReceiveHostRunRestart(int seed)
        {
            lock (Sync)
            {
                _remoteSeed = seed;
                _seedArrived = true;
                if (_role == NetRole.Client)
                {
                    _autoStartTriggered = false;
                    if (_pendingClientRestartSeed.HasValue)
                    {
                        _pendingClientRestartSeed = seed;
                        _pendingClientRestartReason = "host_same_run_restart";
                        _pendingAutoStart = false;
                    }
                    else if (_inActualRun)
                    {
                        _inActualRun = false;
                        _pendingAutoStart = false;
                        _pendingClientRestartSeed = seed;
                        _pendingClientRestartReason = "host_same_run_restart";
                    }
                    else
                    {
                        SignalClientLaunchProgressLocked();
                    }
                }
            }

            _log?.Information("[NetMod] Client received same-run restart {Seed}", seed);
        }

        internal static void QueueHostRestart(string reason)
        {
            var now = DateTime.UtcNow;
            lock (Sync)
            {
                if (_role != NetRole.Host)
                    return;
                if (now < _deathRestartCooldownUntil)
                    return;
                _deathRestartCooldownUntil = now.AddMilliseconds(DeathRestartCooldownMs);
            }

            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:host-restart", () =>
            {
                WorldSync.ResetDownedPlayersForRestart();

                var game = WorldSync.Instance?.game;
                if (game?.user == null)
                {
                    _log?.Warning("[NetMod] Skipping host restart ({Reason}): game not ready", reason);
                    return;
                }

                _log?.Information("[NetMod] Host restarting run ({Reason})", reason);
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.SendBossRune(game.user, NetRef);

                // Drop old generated-level cache before announcing the restart. Otherwise a client
                // revisiting PrisonStart could consume the PREVIOUS run's cached LSEED/LGRAPH while
                // the host was still generating the replacement.
                try { NetRef?.ClearCachedGeneratedLevelStateForRestart(); } catch { }
                GameDataSync.ResetGeneratedLevelSyncForRestart();
                var nextSeed = ForceGenerateServerSeed(reason);
                GameDataSync.BeginSameRunRestart(nextSeed);
                try { NetRef?.SendRunRestart(nextSeed); } catch { }

                var restartLaunch = GameDataSync.BuildSameRunRestartLaunchMode();
                try
                {
                    // Use Dead Cells' normal loading path on the host too. Manually destroying the
                    // Game and immediately calling User.newGame left skin/cine/runtime objects alive
                    // during teardown and was a major source of restart/quit crashes.
                    RestartCurrentWorldWithLoading(game, restartLaunch);
                }
                catch (Exception ex)
                {
                    GameDataSync.CancelSameRunRestart();
                    _log?.Warning("[NetMod] Host loading restart failed: {Message}", ex.Message);
                }
            });
        }

        internal static void RestartCurrentWorldWithLoading(dc.pr.Game game, dc.LaunchMode launchMode)
        {
            var main = dc.Main.Class.ME;
            if (main == null)
                throw new InvalidOperationException("Main is unavailable for restart launch.");

            PrepareCurrentWorldForRestartTransition(game);
            main.launchGame(launchMode, null, null);
        }

        internal static void PrepareCurrentWorldForRestartTransition(dc.pr.Game game)
        {
            // A restart tears the world down exactly like a biome transition does, so it needs the
            // same fence: freeze mob sync mutation before the old registries are destroyed, and let
            // the new level's registry commit reopen it. Without this, packets addressed to the
            // run being discarded were still applied while it was being disposed.
            try { SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition(); } catch { }

            WorldSync.PrepareRemoteKingsForLevelTransition("synchronized-restart");
            try { WorldSync.Instance?.DisposeCoopGhostRuntimeForWorldTeardown(game); } catch { }

            // Client same-run restart tears down PrisonStart via Level.onDispose. Pre-dispose
            // Homunculi / heal hero.controller here so the later native GC pass cannot hit
            // Homunculus.dispose's unconditional hero.controller.manualLock write.
            try { WorldSync.PrepareLevelProcessTeardown(game.curLevel, "client_restart_prepare"); } catch { }

            try
            {
                var cine = game.curCine;
                if (cine != null)
                {
                    try { WorldSync.TryAssignProcessController(cine, game); } catch { }
                    try { cine.destroyed = true; } catch { }
                    try { cine.disposeImmediately(); } catch { }
                    if (ReferenceEquals(game.curCine, cine))
                        game.curCine = null;
                }
            }
            catch
            {
            }

            try
            {
                if (game.controller != null)
                    game.controller.manualLock = false;
            }
            catch
            {
            }
        }

        internal static void QueueClientRestartFromHostSeed(int seed, string reason)
        {
            MarkClientRestartPending();
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:client-restart", () =>
            {
                WorldSync.ResetDownedPlayersForRestart();

                var game = WorldSync.Instance?.game;
                if (game?.user == null)
                {
                    ClearClientRestartPending();
                    _log?.Warning("[NetMod] Skipping client restart ({Reason}): game not ready", reason);
                    lock (Sync)
                    {
                        _seedArrived = true;
                        _autoStartTriggered = false;
                        SignalClientLaunchProgressLocked();
                    }
                    return;
                }

                _log?.Information("[NetMod] Client restarting run from host seed {Seed} ({Reason})", seed, reason);
                GameDataSync.ClearPendingBossRuneReloadState();
                GameDataSync.RestoreRemoteUserData(game.user);
                GameDataSync.ResetGeneratedLevelSyncForRestart();
                GameDataSync.BeginSameRunRestart(seed);
                var restartLaunch = GameDataSync.BuildSameRunRestartLaunchMode();
                try
                {
                    RestartCurrentWorldWithLoading(game, restartLaunch);
                }
                catch (Exception ex)
                {
                    GameDataSync.CancelSameRunRestart();
                    ClearClientRestartPending();
                    _log?.Warning("[NetMod] Client loading restart failed: {Message}", ex.Message);
                }
            });
        }

        internal static void TryProcessPendingClientRestart()
        {
            int seed;
            string reason;
            lock (Sync)
            {
                if (_role != NetRole.Client || !_pendingClientRestartSeed.HasValue)
                    return;

                if (!IsRemoteRunSyncReadyForLaunchLocked())
                    return;

                seed = _pendingClientRestartSeed.Value;
                reason = string.IsNullOrWhiteSpace(_pendingClientRestartReason)
                    ? "host_restart"
                    : _pendingClientRestartReason;
                _pendingClientRestartSeed = null;
                _pendingClientRestartReason = string.Empty;
                _pendingAutoStart = false;
                _autoStartTriggered = false;
            }

            QueueClientRestartFromHostSeed(seed, reason);
        }

        internal static bool HasPendingClientRestart()
        {
            lock (Sync)
            {
                return _role == NetRole.Client && _pendingClientRestartSeed.HasValue;
            }
        }

        public static bool TryGetRemoteSeed(out int seed)
        {
            lock (Sync)
            {
                if (_remoteSeed.HasValue)
                {
                    seed = _remoteSeed.Value;
                    return true;
                }
            }

            seed = 0;
            return false;
        }

        public static void ReceiveLevelDesc(string json)
        {
            try
            {
                var sync = JsonConvert.DeserializeObject<LevelDescSync>(json);
                if (sync == null) return;

                CacheLevelDescSync(sync);
                NotifyLevelDescReceived();
                _log?.Information("[NetMod] Client received LevelDesc");
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to parse LevelDesc: {Message}", ex.Message);
            }
        }

        public static void ReceiveRemoteUsername(string username)
        {
            var cleaned = CleanUsername(username);
            string previous;
            lock (Sync)
            {
                previous = _remoteUsername;
                if (string.Equals(previous, cleaned, StringComparison.Ordinal))
                    return;

                _remoteUsername = cleaned;
            }

            // Lobby heartbeats re-send the same name ~2/sec; only react on real changes.
            _log?.Information("[NetMod] Received remote username {Username}", cleaned);
            // Username can legitimately be re-announced by handshake replay, reconnect recovery
            // and lobby heartbeats. Treat it as identity state only; connection notifications are
            // emitted by the handshake lifecycle, not every time a name packet changes.
            RequestLobbyMenuRefresh();
        }

        internal static void SendCachedGeneratePayload()
        {
            var net = NetRef;
            if (net == null) return;

            LevelDescSync? levelDesc;
            lock (Sync)
            {
                levelDesc = _cachedLevelDescSync;
            }

            var json = BuildGeneratePayloadJson(levelDesc);
            SendCoopStateToRemote();
            net.SendGeneratePayload(json);
        }

        internal static void CacheLevelDescSync(LevelDescSync? sync)
        {
            lock (Sync)
            {
                _cachedLevelDescSync = sync;
            }
        }

        internal static LevelDescSync? GetCachedLevelDescSync()
        {
            lock (Sync)
            {
                return _cachedLevelDescSync;
            }
        }

        public static void TickMenu(double dt)
        {
            UpdateHostDisconnectCountdown();
            TryProcessPendingClientRestart();
            // The queued restart owns the launch through MarkInRun. Its seed
            // has left the queue, but the menu must not also start NewGame.
            if (_editor != null || IsClientRestartPending() || DateTime.UtcNow < _autoStartRetryAt)
                return;

            bool shouldStart = false;

            lock (Sync)
            {
                if (_role == NetRole.Client &&
                    !_inActualRun &&
                    !_pendingClientRestartSeed.HasValue)
                {
                    // Re-arm when late prereqs (LGRAPH / BOSSRUNE) arrive after seed/exec.
                    // Arming is sole-writer via Reevaluate; claim still requires full readiness.
                    ReevaluateClientLaunchArmLocked();
                    if (TryClaimClientAutoStartLocked())
                        shouldStart = true;
                }
            }

            if (!shouldStart)
                return;

            // A missing TitleScreen reference must not block the launch. TryAutoStartPendingLaunch
            // falls back to Main.launchGame, which is the same entry point the title screen would
            // reach anyway; refusing to start here left the client stranded in the menu holding a
            // complete, valid authoritative launch.
            var ts = GetTitleScreen();
            try
            {
                Mutex? mutex = null;
                bool hasHandle = false;
                try
                {
                    mutex = new Mutex(false, AutoStartMutexName);
                    try
                    {
                        hasHandle = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        hasHandle = true;
                    }

                    if (!hasHandle)
                    {
                        lock (Sync)
                        {
                            ReleaseClientAutoStartClaimLocked();
                        }
                        _autoStartRetryAt = DateTime.UtcNow.AddMilliseconds(250);
                        return;
                    }

                    TryAutoStartPendingLaunch(ts);
                }
                finally
                {
                    if (hasHandle)
                        mutex?.ReleaseMutex();
                    mutex?.Dispose();
                }
                _log?.Information(
                    "[NetMod][RunLaunch] Client auto-started the authoritative run (titleScreen={HasScreen})",
                    ts != null);
            }
            catch (IOException ioEx)
            {
                _log?.Warning("[NetMod][RunLaunch] Auto-start blocked by config lock: {Message}", ioEx.Message);
                lock (Sync)
                {
                    ReleaseClientAutoStartClaimLocked();
                }
                _autoStartRetryAt = DateTime.UtcNow.AddSeconds(1.5);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod][RunLaunch] Failed to auto-start new game: {Message}", ex.Message);
                lock (Sync)
                {
                    ReleaseClientAutoStartClaimLocked();
                }
            }
        }

        internal static void NotifyLevelDescReceived()
        {
            lock (Sync)
            {
                if (_role == NetRole.Client && !_inActualRun)
                    SignalClientLaunchProgressLocked();
            }
        }

        internal static void RequestSteamFriendLobbyRefresh(bool force)
        {
            if (!_steamFriendJoinPageActive || _steamFriendLobbyRefreshInFlight)
                return;

            var now = Environment.TickCount64;
            if (!force && now < _nextSteamFriendLobbyRefreshTicks)
                return;

            _steamFriendLobbyRefreshInFlight = true;
            _nextSteamFriendLobbyRefreshTicks = now + SteamFriendLobbyRefreshMs;
            try
            {
                // Keep Steam Friends discovery on the normal game/main-thread pump. The previous
                // background Task could outlive the title screen or process shutdown and call the
                // native Steam API while Hashlink/.NET teardown was already in progress. Friend
                // enumeration is tiny and runs only every 2.5 seconds while this page is visible.
                var lobbies = SteamConnect.GetJoinableFriendLobbies();
                if (!_steamFriendJoinPageActive)
                    return;

                var signature = string.Join(
                    ";",
                    lobbies.Select(x => $"{x.FriendSteamId}:{x.LobbyId}:{x.HostSteamId}:{x.PersonaName}"));

                var changed = !string.Equals(signature, _steamFriendLobbySignature, StringComparison.Ordinal);
                _steamFriendLobbySignature = signature;
                _steamFriendLobbies = lobbies;

                if (!changed)
                    return;

                var current = GetTitleScreen();
                if (current != null)
                    ShowJoinTransportMenu(current);
            }
            catch (Exception ex)
            {
                _log?.Debug("[NetMod][Steam] Friend lobby refresh failed: {Message}", ex.Message);
            }
            finally
            {
                _steamFriendLobbyRefreshInFlight = false;
            }
        }

        internal static void TickSteamFriendLobbyRefresh()
        {
            if (!_steamFriendJoinPageActive)
                return;

            RequestSteamFriendLobbyRefresh(force: false);
        }

        internal static void StartSteamHost(
            TitleScreen screen,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            _menuSelection = NetRole.Host;
            _menuTransport = ConnectionTransport.Steam;
            _steamLobbyVisibility = visibility;
            _steamLobbyId = 0;
            _steamLobbyCode = string.Empty;
            _steamHostSteamId = 0UL;
            ConnectionUI.NotifyConnectionsChanged();
            ApplySteamPersonaUsername();

            StartHostServerOnly(bindAnyAddress: true);
            if (NetRef == null || !NetRef.IsAlive || !NetRef.IsHost)
            {
                _log?.Warning("[NetMod][Steam] Host start failed: host server was not created");
                ShowConnectionErrorPopup(
                    screen,
                    GetText.Instance.GetString("Steam host failed"),
                    GetText.Instance.GetString("Could not start Steam host. Check console logs."),
                    () => ShowMultiplayerMenu(screen));
                return;
            }

            var lobby = NetRef.HostLobbyResult;
            if (lobby == null || !lobby.Success)
            {
                StopNetworkFromMenu();
                _log?.Warning("[NetMod][SteamWorkerError] {Error}", lobby?.Error ?? "Lobby creation failed");
                ShowConnectionErrorPopup(
                    screen,
                    GetText.Instance.GetString("Steam host failed"),
                    GetText.Instance.GetString("Steam lobby creation failed. Check console logs."),
                    () => ShowMultiplayerMenu(screen));
                return;
            }

            if (!string.IsNullOrWhiteSpace(lobby.PersonaName))
                ApplySteamPersonaUsername(lobby.PersonaName);

            _steamLobbyId = lobby.LobbyId;
            _steamLobbyCode = SteamConnect.BuildLobbyCodeFromLobbyId(_steamLobbyId);
            if (!NetRef.TrySetSteamHostRichPresence(_steamLobbyId))
                _log?.Warning("[NetMod][Steam] Lobby created, but Steam rich presence could not be published");
            ConnectionUI.NotifyConnectionsChanged();
            _log?.Information("[NetMod][Steam] Host lobby ready: id={LobbyId} code={LobbyCode}", _steamLobbyId, _steamLobbyCode);


            ShowHostStatusMenu(screen);
            screen.ShouldAutoHideConnectionUI(true);
        }

        internal static void OpenSteamFriendsJoinOverlay(TitleScreen screen)
        {
            if (SteamConnect.TryOpenFriendsOverlay(out var error))
            {
                MultiplayerUI.PushSystemMessage(Localize("Choose a friend playing this mod, then select Join Game"));
                return;
            }

            _log?.Warning("[NetMod][Steam] Could not open friends overlay: {Error}", error);
            ShowConnectionErrorPopup(
                screen,
                Localize("Steam join failed"),
                Localize("Could not open the Steam friends overlay. Check console logs."),
                () => ShowJoinTransportMenu(screen));
        }

        internal static void ApplySteamPersonaUsername(string? preferredPersona = null)
        {
            var candidate = string.IsNullOrWhiteSpace(preferredPersona)
                ? GetDefaultUsername()
                : preferredPersona;

            var cleaned = CleanUsername(candidate);
            if (string.IsNullOrWhiteSpace(cleaned))
                return;

            _username = cleaned;
            SaveConfig();
            SendUsernameToRemote();
        }

        /// <summary>Clears title menu and shows ConnectionUI while the Steam lobby is resolved off-thread.</summary>
        internal static void PrepareSteamJoinConnectionUiOnly(TitleScreen screen)
        {
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();
                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inClientWaitingMenu = false;
                _inHostStatusMenu = false;
                screen.ShouldAutoHideConnectionUI(true);
                UiLobby();
                ConnectionUI.NotifyConnectionsChanged();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to prepare Steam join UI: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void ApplySteamJoinResult(TitleScreen screen, bool ok, SteamConnect.JoinLobbyResult join, bool fromOverlay)
        {
            _steamJoinLobbyResolvePending = false;
            if (!CanUseLobbyTitle(screen) || NetRef is { IsAlive: true })
            {
                if (ok && join.LobbyId != _steamLobbyId) SteamConnect.LeaveLobby(join.LobbyId);
                return;
            }

            if (fromOverlay)
                _log?.Information("[NetMod][Steam] Overlay join result: ok={Ok} error={Error}", ok, join.Error ?? "(none)");

            if (!ok)
            {
                _log?.Warning("[NetMod][SteamWorkerError] {Error}", join.Error);
                ShowConnectionErrorPopup(
                    screen,
                    GetText.Instance.GetString("Steam join failed"),
                    join.Error ?? Tr.Of("Steam 连接失败", "Steam connection failed", "Нет связи со Steam"),
                    () => ShowJoinTransportMenu(screen));
                return;
            }

            if (!string.IsNullOrWhiteSpace(join.PersonaName))
                ApplySteamPersonaUsername(join.PersonaName);

            _steamLobbyId = join.LobbyId;
            _steamLobbyCode = SteamConnect.BuildLobbyCodeFromLobbyId(_steamLobbyId);
            _steamHostSteamId = join.HostSteamId;
            ConnectionUI.NotifyConnectionsChanged();
            _log?.Information("[NetMod][Steam] Joined lobby: id={LobbyId} code={LobbyCode} hostSteamId={HostSteamId}", _steamLobbyId, _steamLobbyCode, _steamHostSteamId);

            StartNetwork(NetRole.Client, screen);
            ShowClientWaitingMenu(screen);
            screen.ShouldAutoHideConnectionUI(true);
        }

        internal static void ShowConnectionErrorPopup(TitleScreen screen, string title, string details, Action onOk)
        {
            var prevSuppress = _suppressAutoButton;
            _suppressAutoButton = true;
            var prevIsMain = GetIsMainMenu(screen);
            try
            {
                SetIsMainMenu(screen, false);
                screen.clearMenu();

                UiBegin();
                UiInfo(title, 0xFF9090);
                if (!string.IsNullOrWhiteSpace(details))
                {
                    // One row shrinks its text to fit, so split long details into readable rows.
                    var line = "";
                    foreach (var word in details.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.Length > 0 && line.Length + word.Length >= 48) { UiInfo(line, 0xE0E0E0); line = ""; }
                        line = line.Length == 0 ? word : line + " " + word;
                    }
                    if (line.Length > 0) UiInfo(line, 0xE0E0E0);
                }

                UiButton(
                    GetText.Instance.GetString("OK"),
                    onOk,
                    GetText.Instance.GetString("Return to previous menu"));

                RemoveMenuItems(screen, "About Core Modding", GetText.Instance.GetString("Play multiplayer"));
                _inClientWaitingMenu = false;
                _inHostStatusMenu = false;
                UiCommit();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to open connection error popup: {Message}", ex.Message);
            }
            finally
            {
                SetIsMainMenu(screen, prevIsMain);
                _suppressAutoButton = prevSuppress;
            }
        }

        internal static void StartNetwork(NetRole role, TitleScreen screen)
        {
            try
            {
                if (WorldSync.Instance == null)
                {
                    _log?.Warning("[NetMod] WorldSync instance unavailable for network start");
                    return;
                }

                if (role == NetRole.Host)
                {
                    PrepareLobbyForNewNetworkSession(clearRemoteCoopState: true);
                    var streamEnabled = TryGetStreamEnabled(screen);
                    if (_menuTransport == ConnectionTransport.Steam)
                        WorldSync.Instance.StartSteamHostFromMenu(_mpPort, _steamLobbyVisibility);
                    else
                        WorldSync.Instance.StartHostFromMenu(_mpIp, _mpPort);


                    SetAuthoritativePendingNewGameLaunch(custom: false, streamEnabled);
                    RememberPendingLaunch(PendingLaunchAction.NewGame, custom: false, streamEnabled, sendToRemote: true);
                    TryLaunchNewGame(screen, custom: false, streamEnabled);
                }
                else if (role == NetRole.Client)
                {
                    PrepareLobbyForNewNetworkSession(clearRemoteCoopState: true);
                    if (_menuTransport == ConnectionTransport.Steam)
                    {
                        if (_steamHostSteamId == 0UL)
                        {
                            _log?.Warning("[NetMod][Steam] Client start aborted: host Steam id is missing");
                            ShowConnectionErrorPopup(
                                screen,
                                GetText.Instance.GetString("Steam join failed"),
                                GetText.Instance.GetString("Steam host id is missing. Check console logs."),
                                () => ShowJoinTransportMenu(screen));
                            return;
                        }
                    }

                    if (_menuTransport == ConnectionTransport.Steam)
                        WorldSync.Instance.StartSteamClientFromMenu(_steamHostSteamId);
                    else
                        WorldSync.Instance.StartClientFromMenu(_mpIp, _mpPort);
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to start network: {Message}", ex.Message);
            }
        }

        internal static void StartHostServerOnly(bool bindAnyAddress = false)
        {
            try
            {
                if (WorldSync.Instance == null)
                {
                    _log?.Warning("[NetMod] WorldSync instance unavailable for host start");
                    return;
                }

                if (NetRef != null && NetRef.IsAlive && NetRef.IsHost)
                {
                    PrepareLobbyForNewNetworkSession();
                    return;
                }

                PrepareLobbyForNewNetworkSession(clearRemoteCoopState: true);
                if (_menuTransport == ConnectionTransport.Steam)
                {
                    WorldSync.Instance.StartSteamHostFromMenu(_mpPort, _steamLobbyVisibility);
                }
                else
                {
                    var hostIp = bindAnyAddress ? "0.0.0.0" : _mpIp;
                    WorldSync.Instance.StartHostFromMenu(hostIp, _mpPort);
                }


            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Host start failed: {Message}", ex.Message);
            }
        }

        // internal static void GameDisposeHook(Hook_Game.orig_onDispose orig, Game self)
        // {
        //     try
        //     {
        //         HandleWorldExit(isDisposeHook: true);
        //     }
        //     catch (Exception ex)
        //     {
        //         _log?.Warning("[NetMod] onDispose hook error: {Message}", ex.Message);
        //     }

        //     orig(self);
        // }

        internal static void HandleWorldExit(bool isDisposeHook = false)
        {
            ResetHostDisconnectCountdown();
            lock (Sync)
            {
                if (_worldExitHandled) return;
                _worldExitHandled = true;
            }

            var roleBefore = _role;
            if (roleBefore == NetRole.Host)
            {
                try { NetRef?.SendControlAndFlush("KICK", 320); } catch { }
            }

            try
            {
                WorldSync.ReleaseNetworkSession(NetRef);
            }
            catch { }

            SetRole(NetRole.None);
            ResetClientConnectState();
            ResetLobbyReadyState();
            _menuSelection = NetRole.None;
            ResetSteamState();

            if (roleBefore == NetRole.Client)
            {
                ForceExitToMainMenu();
            }

            lock (Sync)
            {
                _worldExitHandled = false;
            }
        }
    }
}

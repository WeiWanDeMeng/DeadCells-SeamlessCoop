using System;
using dc;
using dc.pr;
using dc.tool;
using dc.ui;

namespace SeamlessCoop
{
    internal static partial class LobbySession
    {
        internal static bool _launchHooksAttached;
        internal static bool _hasAuthoritativePendingNewGameLaunch;
        internal static bool _authoritativePendingNewGameCustom;
        internal static bool _authoritativePendingNewGameStreamEnabled;
        internal static string _cachedGeneratePayloadSignature = string.Empty;
        internal static string? _cachedGeneratePayloadJson;
        internal static bool _remoteCustomGameDataReady;

        internal static void InitializeMultiplayerLaunchHooks()
        {
            if (_launchHooksAttached)
                return;

            InstallCustomMode();
            Hook_TitleScreen.startNewGame += Hook_TitleScreen_startNewGame;
            Hook_TitleScreen.confirmNewGame += Hook_TitleScreen_confirmNewGame;
            _launchHooksAttached = true;
        }

        internal static void Hook_TitleScreen_startNewGame(Hook_TitleScreen.orig_startNewGame orig, TitleScreen self, bool custom)
        {
            var streamEnabled = TryGetStreamEnabled(self);
            NormalizePendingNewGameLaunch(ref custom, ref streamEnabled);
            RememberPendingLaunch(PendingLaunchAction.NewGame, custom, streamEnabled, sendToRemote: _role == NetRole.Host);
            orig(self, custom);
        }

        internal static void Hook_TitleScreen_confirmNewGame(Hook_TitleScreen.orig_confirmNewGame orig, TitleScreen self, bool custom)
        {
            var streamEnabled = TryGetStreamEnabled(self);
            NormalizePendingNewGameLaunch(ref custom, ref streamEnabled);
            RememberPendingLaunch(PendingLaunchAction.NewGame, custom, streamEnabled, sendToRemote: _role == NetRole.Host);
            orig(self, custom);
        }

        internal static void RememberPendingLaunch(PendingLaunchAction action, bool custom, bool streamEnabled, bool sendToRemote, bool assignNewCoopWorld = true)
        {
            if (sendToRemote && (action != PendingLaunchAction.NewGame || assignNewCoopWorld))
                PrepareCoopIdentityForPendingLaunch(action);
            else if (sendToRemote)
                SendCoopStateToRemote();

            lock (Sync)
            {
                RunLaunchCoordinator.SetPendingLaunchIntent(action, custom, streamEnabled);
                if (action == PendingLaunchAction.NewGame && sendToRemote && !assignNewCoopWorld)
                    _pendingNewCoopWorldIdAssigned = false;
                InvalidateGeneratePayloadCacheLocked();
            }

            if (sendToRemote)
            {
                SendLaunchModeToRemote();
                SendCachedGeneratePayload();
            }
        }

        internal static void NormalizePendingNewGameLaunch(ref bool custom, ref bool streamEnabled)
        {
            lock (Sync)
            {
                if (_hasAuthoritativePendingNewGameLaunch)
                {
                    custom = _authoritativePendingNewGameCustom;
                    streamEnabled = _authoritativePendingNewGameStreamEnabled;
                }
            }
        }

        internal static void SetAuthoritativePendingNewGameLaunch(bool custom, bool streamEnabled)
        {
            lock (Sync)
            {
                _hasAuthoritativePendingNewGameLaunch = true;
                _authoritativePendingNewGameCustom = custom;
                _authoritativePendingNewGameStreamEnabled = streamEnabled;
            }
        }

        internal static void ClearAuthoritativePendingNewGameLaunch()
        {
            lock (Sync)
            {
                _hasAuthoritativePendingNewGameLaunch = false;
                _authoritativePendingNewGameCustom = false;
                _authoritativePendingNewGameStreamEnabled = false;
            }
        }

        internal static bool TryGetAuthoritativePendingNewGameLaunch(out bool custom, out bool streamEnabled)
        {
            lock (Sync)
            {
                if (_hasAuthoritativePendingNewGameLaunch)
                {
                    custom = _authoritativePendingNewGameCustom;
                    streamEnabled = _authoritativePendingNewGameStreamEnabled;
                    return true;
                }
            }

            custom = false;
            streamEnabled = false;
            return false;
        }

        internal static void InvalidateGeneratePayloadCacheLocked()
        {
            _cachedGeneratePayloadSignature = string.Empty;
            _cachedGeneratePayloadJson = null;
        }

        internal static bool TryGetStreamEnabled(TitleScreen? screen)
        {
            try
            {
                return screen != null && screen.isStreamEnable;
            }
            catch
            {
                return false;
            }
        }

        internal static string GetModeLabel(bool isCustom)
        {
            return isCustom ? "Custom Mode" : "Normal Mode";
        }

        internal static bool ResolveCurrentSaveIsCustom(TitleScreen? screen)
        {
            try
            {
                var mainGameData = screen?.user?.mainGameData;
                if (mainGameData != null)
                    return mainGameData.isCustom;
            }
            catch
            {
            }

            lock (Sync)
            {
                return RunLaunchCoordinator.GetPendingLaunchIntent().Custom;
            }
        }

        internal static string GetContinueButtonLabel(TitleScreen? screen)
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"Continue ({GetModeLabel(ResolveCurrentSaveIsCustom(screen))})");
        }

        internal static string GetStartNormalModeButtonLabel()
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{GetModeLabel(isCustom: false)}");
        }

        internal static void ContinueHostRun(TitleScreen screen)
        {
            if (!CanHostStartContinue(out var reason))
            {
                _log?.Warning("[NetMod] Continue Coop blocked on host: {Reason}", reason);
                return;
            }

            StartHostServerOnly();
            ClearAuthoritativePendingNewGameLaunch();
            TrySendContinueLaunchPrerequisites(screen);
            RememberPendingLaunch(
                PendingLaunchAction.LoadSave,
                ResolveCurrentSaveIsCustom(screen),
                TryGetStreamEnabled(screen),
                sendToRemote: true);
            TryLaunchContinue(screen);
        }

        internal static bool PrepareUserForCustomModeLaunch(User? user)
        {
            if (user == null) return false;
            // Never rerun the save migration on a live profile. It traverses
            // the previous run and is not reentrant when reopening the editor.
            if (user.itemMeta == null)
            {
                user.itemMeta = new ItemMetaManager(user);
                user.itemMeta.onReload();
            }
            if (user.mainGameData is { sUser: null } data) data.sUser = user;
            return user.itemMeta != null;
        }

        public static void ReceiveCustomGameData(string? payload)
        {
            if (NetRef is not { IsHost: false } net || string.IsNullOrWhiteSpace(payload) || payload.Length > 90000)
                return;

            try
            {
                var world = CustomRules.Read(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                lock (Sync)
                {
                    // The launch beacon can replay this packet. Do not change a
                    // running world's rules or touch a local file in response.
                    if (!ReferenceEquals(net, NetRef) || _inActualRun || _customWorld != null) return;
                    _customWorld = world;
                    _remoteCustomGameDataReady = true;
                    SignalClientLaunchProgressLocked();
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[Custom] Ignored invalid world settings: {Message}", ex.Message);
            }
        }

        internal static void StartHostRunNormalMode(TitleScreen screen)
        {
            if (!AllPlayersReady())
                return;

            StartHostServerOnly();
            SetAuthoritativePendingNewGameLaunch(
                custom: false,
                streamEnabled: TryGetStreamEnabled(screen));
            RememberPendingLaunch(
                PendingLaunchAction.NewGame,
                custom: false,
                TryGetStreamEnabled(screen),
                sendToRemote: true);
            TryLaunchNewGame(screen, custom: false, TryGetStreamEnabled(screen));
        }

        internal static void TryLaunchContinue(TitleScreen? screen)
        {
            if (!TryBeginContinueLaunch())
                return;

            try
            {
                WorldSync.Instance?.PrepareForContinueLaunch();

                var main = dc.Main.Class.ME;
                if (main != null)
                {
                    main.launchGame(new LaunchMode.LoadSave(), null, 0.8);
                    return;
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Continue launch failed: {Message}", ex.Message);
                ClearContinueLaunchGuard();
            }

            try
            {
                screen?.saveMenu();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Continue fallback failed: {Message}", ex.Message);
                ClearContinueLaunchGuard();
            }
        }

        internal static bool TryBeginContinueLaunch()
        {
            var now = DateTime.UtcNow;
            lock (Sync)
            {
                if (_continueLaunchInProgress &&
                    (now - _continueLaunchStartedAt).TotalMilliseconds < ContinueLaunchGuardMs)
                {
                    return false;
                }

                _continueLaunchInProgress = true;
                _continueLaunchStartedAt = now;
                return true;
            }
        }

        internal static void ClearContinueLaunchGuard()
        {
            lock (Sync)
            {
                _continueLaunchInProgress = false;
                _continueLaunchStartedAt = DateTime.MinValue;
            }
        }

        internal static void TrySendContinueLaunchPrerequisites(TitleScreen? screen)
        {
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.IsHost)
                return;

            var user = TryResolveContinueUser(screen);
            if (user == null)
                return;

            GameDataSync.SendBossRune(user, net);
            // The title's User can still contain the outfit from the last
            // native save, before this host played as a guest.
            if (LocalSlots.SelectedOutfit() is { } look)
            {
                net.SendHeroSkin(look.Body);
                net.SendHeroHeadSkin(look.Head);
            }
            else GameDataSync.SendCurrentHeroCosmetics(user, net, force: true);
        }

        internal static User? TryResolveContinueUser(TitleScreen? screen)
        {
            try
            {
                if (screen?.user != null)
                    return screen.user;
            }
            catch
            {
            }

            try
            {
                if (dc.Main.Class.ME?.user != null)
                    return dc.Main.Class.ME.user;
            }
            catch
            {
            }

            // Deliberately NOT falling back to Save.tryLoad() here. This resolver only feeds
            // boss-rune and cosmetics packets, but hxbit deserialization of an incompatible or
            // damaged save throws a HashlinkError that the C# catch below cannot actually contain:
            // the Haxe VM is left poisoned and the next mainLoop tick fatals with an unrelated
            // cast ("Can't cast level.SpotFlags to tool._Cooldown.CdInst"). A missing cosmetic
            // packet is a cosmetic problem; a poisoned VM takes down the host and force-drops the
            // client. If neither live user reference exists, do nothing.
            return null;
        }

        internal static void TryLaunchNewGame(TitleScreen? screen, bool custom, bool streamEnabled)
        {
            SetAuthoritativePendingNewGameLaunch(custom, streamEnabled);

            // Both sides have already completed editor/slot selection. Avoid
            // re-entering the title's optional mods panel on a custom launch.
            if (custom)
            {
                var main = dc.Main.Class.ME;
                if (main == null)
                {
                    _log?.Warning("[NetMod] Custom Mode launch aborted: Main is unavailable");
                    return;
                }

                try
                {
                    if (_role == NetRole.Client && _structuredLaunchExecuteSequence > 0)
                        NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);

                    _log?.Information(
                        "[NetMod] Launching NewGame custom={Custom} stream={Stream} role={Role}",
                        custom,
                        streamEnabled,
                        _role);
                    main.launchGame(new LaunchMode.NewGame(custom, streamEnabled), null, 0.8);
                }
                catch (Exception ex)
                {
                    _log?.Warning("[NetMod] Direct custom-mode launch failed: {Message}", ex.Message);
                }

                return;
            }

            if (screen != null)
            {
                try
                {
                    // Structured RunLaunch barrier: tell the host we are invoking the native loader now.
                    if (_role == NetRole.Client && _structuredLaunchExecuteSequence > 0)
                        NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);

                    _log?.Information(
                        "[NetMod] Launching NewGame custom={Custom} stream={Stream} role={Role}",
                        custom,
                        streamEnabled,
                        _role);
                    screen.startNewGame(custom);
                    return;
                }
                catch (Exception ex)
                {
                    _log?.Warning("[NetMod] startNewGame failed, falling back to direct launch: {Message}", ex.Message);
                }
            }

            var fallbackMain = dc.Main.Class.ME;
            if (fallbackMain == null)
                return;

            try
            {
                if (_role == NetRole.Client && _structuredLaunchExecuteSequence > 0)
                    NotifyClientLaunchQueued(_structuredLaunchExecuteSequence);

                fallbackMain.launchGame(new LaunchMode.NewGame(custom, streamEnabled), null, 0.8);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Direct new-game launch failed: {Message}", ex.Message);
            }
        }

        internal static string BuildGeneratePayloadJson(LevelDescSync? levelDesc)
        {
            PendingLaunchAction action;
            bool custom;
            bool streamEnabled;
            bool newCoopWorldPrepared;
            var coopId = MUser.GetCurrentCoopId() ?? string.Empty;
            var hostHasContinueSave = HasLocalContinueSaveState(out _);
            lock (Sync)
            {
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                action = intent.Action;
                custom = intent.Custom;
                streamEnabled = intent.StreamEnabled;
                newCoopWorldPrepared = _pendingNewCoopWorldIdAssigned;
            }

            var signature = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{levelDesc?.LevelId}|{levelDesc?.MapDepth}|{levelDesc?.Group}|{(int)action}|{(custom ? 1 : 0)}|{(streamEnabled ? 1 : 0)}|{(newCoopWorldPrepared ? 1 : 0)}|{coopId}|{(hostHasContinueSave ? 1 : 0)}");

            lock (Sync)
            {
                if (string.Equals(_cachedGeneratePayloadSignature, signature, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(_cachedGeneratePayloadJson))
                {
                    return _cachedGeneratePayloadJson!;
                }
            }

            var payload = new
            {
                levelDesc = levelDesc ?? new LevelDescSync(),
                rawDesc = string.Empty,
                launchAction = action.ToString(),
                launchCustom = custom,
                launchStreamEnabled = streamEnabled,
                newCoopWorldPrepared,
                coopId,
                hostHasContinueSave
            };
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(payload);

            lock (Sync)
            {
                _cachedGeneratePayloadSignature = signature;
                _cachedGeneratePayloadJson = json;
            }

            return json;
        }

        internal static void ApplyReceivedPendingLaunch(string? actionText, bool launchCustom, bool launchStreamEnabled)
        {
            PendingLaunchAction action;
            if (!Enum.TryParse(actionText, ignoreCase: true, out action))
                action = PendingLaunchAction.NewGame;

            lock (Sync)
            {
                _hasAuthoritativePendingNewGameLaunch = action == PendingLaunchAction.NewGame;
                _authoritativePendingNewGameCustom = action == PendingLaunchAction.NewGame && launchCustom;
                _authoritativePendingNewGameStreamEnabled = action == PendingLaunchAction.NewGame && launchStreamEnabled;
                RunLaunchCoordinator.SetPendingLaunchIntent(action, launchCustom, launchStreamEnabled);
                // Rules and launch intent travel independently. An ordinary
                // launch never waits for rules or reuses them in the loader.
                _remoteCustomGameDataReady = launchCustom && _customWorld != null;
            }
        }

        public static void ReceiveLaunchMode(
            int actionValue,
            bool launchCustom,
            bool launchStreamEnabled,
            bool newCoopWorldPrepared,
            string? coopId,
            bool hostHasContinueSave)
        {
            var action = Enum.IsDefined(typeof(PendingLaunchAction), actionValue)
                ? (PendingLaunchAction)actionValue
                : PendingLaunchAction.NewGame;

            ApplyReceivedPendingLaunch(action.ToString(), launchCustom, launchStreamEnabled);

            if (!string.IsNullOrWhiteSpace(coopId))
                ReceiveRemoteCoopState(1, coopId, hostHasContinueSave);

            lock (Sync)
            {
                _receivedLaunchPayload = true;
                _receivedNewCoopWorldPrepared = newCoopWorldPrepared;
            }

            TryStoreRemoteCoopIdForPendingNewGame();
            RequestLobbyMenuRefresh();
        }

        internal static void SendLaunchModeToRemote()
        {
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.IsHost)
                return;

            PendingLaunchAction action;
            bool custom;
            bool streamEnabled;
            bool newCoopWorldPrepared;
            lock (Sync)
            {
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                action = intent.Action;
                custom = intent.Custom;
                streamEnabled = intent.StreamEnabled;
                newCoopWorldPrepared = _pendingNewCoopWorldIdAssigned;
            }

            var coopId = MUser.GetCurrentCoopId() ?? string.Empty;
            var hostHasContinueSave = HasLocalContinueSaveState(out _);
            net.SendLaunchMode((int)action, custom, streamEnabled, newCoopWorldPrepared, coopId, hostHasContinueSave);
        }

        /// <summary>
        /// How long the client prefers to wait for the host's level graph before starting anyway.
        /// </summary>
        /// <remarks>
        /// Waiting for the graph in the LOBBY was a design inversion. The graph is consumed during
        /// the client's own LevelGen pass, which already blocks for it (see
        /// Hook_LevelGen_generateGraph), so gating the lobby on it only delayed the client's load
        /// without adding any guarantee — and turned "the graph for this exact level id never got
        /// cached" into "the client never leaves the main menu", with no error and no recovery.
        /// The gate is now a bounded preference: if the graph is already here we start immediately
        /// with everything in hand; if it is not, we still start and let the generation-time wait
        /// (which is where the data is actually needed) do its job.
        /// </remarks>
        internal const int ClientLevelGraphPreferenceGraceMs = 5000;
        internal static long _clientLevelGraphWaitStartedTicks;
        /// <summary>
        /// Sticky for the current launch once the grace window expires.
        /// </summary>
        /// <remarks>
        /// This predicate is evaluated at least twice per frame — once to arm
        /// (<see cref="ReevaluateClientLaunchArmLocked"/>) and once to claim
        /// (<see cref="TryClaimClientAutoStartLocked"/>) — so it MUST be idempotent. A
        /// non-sticky expiry would report "ready" to the arming call, restart its own timer, and
        /// then report "not ready" to the claim a microsecond later, arming and disarming forever
        /// on a 5s cycle without ever launching. Cleared with the rest of the launch state.
        /// </remarks>
        internal static bool _clientLevelGraphWaitExpired;
        internal static long _nextClientLaunchBlockLogTicks;
        internal const int ClientLaunchBlockLogIntervalMs = 5000;

        internal static bool IsPendingLaunchReadyForAutoStartLocked()
        {
            if (RunLaunchCoordinator.GetPendingLaunchIntent().Action == PendingLaunchAction.LoadSave)
            {
                if (!CanClientAcceptContinueLaunchLocked(out var reason))
                {
                    LogClientContinueBlockReasonLocked(reason);
                    return false;
                }

                if (_genArrived && GameDataSync.HasRemoteBossRune())
                    return true;

                LogClientLaunchBlockLocked(_genArrived ? "boss rune not received" : "generate payload not received");
                return false;
            }

            if (!_genArrived || !_seedArrived)
            {
                LogClientLaunchBlockLocked(_genArrived ? "run seed not received" : "generate payload not received");
                return false;
            }

            if (RunLaunchCoordinator.GetPendingLaunchIntent().Custom && !_remoteCustomGameDataReady)
            {
                LogClientLaunchBlockLocked("custom mode rules not received");
                return false;
            }

            return IsRemoteRunSyncReadyForLaunchLocked();
        }

        internal static bool IsRemoteRunSyncReadyForLaunchLocked()
        {
            if (!GameDataSync.HasRemoteBossRune())
            {
                LogClientLaunchBlockLocked("boss rune not received");
                return false;
            }

            var levelId = GetCachedLevelDescSync()?.LevelId;
            if (!string.IsNullOrWhiteSpace(levelId) && GameDataSync.HasPendingRemoteLevelGraph(levelId))
                return true;

            if (GameDataSync.HasPendingRemoteLevelGraph("PrisonStart"))
                return true;

            if (_clientLevelGraphWaitExpired)
                return true;

            var now = Environment.TickCount64;
            if (_clientLevelGraphWaitStartedTicks == 0)
            {
                _clientLevelGraphWaitStartedTicks = now;
                LogClientLaunchBlockLocked("waiting for the host level graph");
                return false;
            }

            var waited = now - _clientLevelGraphWaitStartedTicks;
            if (waited < ClientLevelGraphPreferenceGraceMs)
            {
                LogClientLaunchBlockLocked("waiting for the host level graph");
                return false;
            }

            _clientLevelGraphWaitExpired = true;
            _log?.Information(
                "[NetMod][RunLaunch] Starting without a pre-cached host level graph after {Ms}ms; " +
                "LevelGen will wait for the authoritative graph instead",
                waited);
            return true;
        }

        /// <summary>
        /// Rate-limited report of the single prerequisite currently blocking the client auto-start.
        /// Without this, "the client stayed in the lobby" produced no evidence at all.
        /// </summary>
        internal static void LogClientLaunchBlockLocked(string reason)
        {
            if (_role != NetRole.Client)
                return;

            var now = Environment.TickCount64;
            if (now < _nextClientLaunchBlockLogTicks)
                return;
            _nextClientLaunchBlockLogTicks = now + ClientLaunchBlockLogIntervalMs;

            _log?.Information(
                "[NetMod][RunLaunch] Client launch waiting: {Reason} " +
                "(phase={ClientPhase}/{PortablePhase} gen={Gen} seed={Seed} commit={Commit} exec={Exec} seedSeq={SeedSeq} bossRune={BossRune} custom={Custom})",
                reason,
                _clientLaunchPhase,
                RunLaunchCoordinator.MapClientLaunchPhaseToSessionPhase(_clientLaunchPhase),
                _genArrived,
                _seedArrived,
                _structuredLaunchCommitArrived,
                _structuredLaunchExecuteSequence,
                _remoteSeedSequence,
                GameDataSync.HasRemoteBossRune(),
                _remoteCustomGameDataReady);
        }

        /// <summary>
        /// <paramref name="screen"/> is optional: the title screen is only a convenience entry
        /// point. If the weak reference to it has been collected, the launch still has to happen —
        /// both branches below fall back to Main.launchGame — because the alternative is a client
        /// that holds a fully valid authoritative launch and never leaves the menu.
        /// </summary>
        internal static void TryAutoStartPendingLaunch(TitleScreen? screen)
        {
            PendingLaunchAction action;
            bool custom;
            bool streamEnabled;
            lock (Sync)
            {
                var intent = RunLaunchCoordinator.GetPendingLaunchIntent();
                action = intent.Action;
                custom = intent.Custom;
                streamEnabled = intent.StreamEnabled;
            }

            if (action == PendingLaunchAction.LoadSave)
            {
                TryLaunchContinue(screen);
                return;
            }

            TryLaunchNewGame(screen, custom, streamEnabled);
        }
    }
}

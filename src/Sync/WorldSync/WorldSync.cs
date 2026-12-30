
using ModCore.Events.Interfaces.Game;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Mods;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.level;
using dc.hl.types;
using dc;
using dc.libs.heaps.slib;
using Rand = dc.libs.Rand;
using dc.shader;
using Hashlink.Virtuals;
using dc.tool;
using dc.tool.mainSkills;
using HaxeProxy.Runtime;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using CineHookInitialize;

using SeamlessCoop.Ghost.GhostBase;
using ModCore.Events;
using SeamlessCoop.Mobs.MobsSynchronization;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using SeamlessCoop.MultiplayerModUI.LevelExit;
using SeamlessCoop.MultiplayerModUI.Connection;
using SeamlessCoop.Tools.ModLang;
using SeamlessCoop.Tools;
using SeamlessCoop.KingHead;
using SeamlessCoop.Mobs.Levelinit;
using dc.en.inter.door;
using SeamlessCoop.Interaction;
using SeamlessCoop.UI;



using SeamlessCoop.Core.Services;

namespace SeamlessCoop
{
    public partial class WorldSync(ModInfo info) : ModCore.Module,
        IOnGameEndInit,
        IOnGameExit,
        IOnHeroInit,
        IOnHeroUpdate,
        IOnFrameUpdate,
        IOnAfterLoadingCDB,
        IOnAdvancedModuleInitializing
    {
        public static WorldSync? Instance { get; private set; }
        private bool _ready;
        private static bool s_hooksInstalled;
        private static IDisposable? s_steamOverlayJoinCallback;
        private static IDisposable? s_steamRichPresenceJoinCallback;
        private static bool s_steamOverlayCallbackPending;
        private static Timer? s_steamCallbackPumpTimer;
        private static int s_steamOverlayCallbackRetryCount;
        private static bool s_steamApiReady;
        private static bool s_steamUnavailable;

        /// <summary>
        /// False only once we have POSITIVE evidence Steam cannot work here (native load failure,
        /// callback registration throwing, or repeated init failures) — e.g. no Steam client
        /// running, or a non-Steam install of the game. Optimistic before that so a working Steam
        /// setup is never downgraded just because init has not completed yet. When false, the
        /// menu uses the direct IP/LAN transport instead of the Steam lobby path.
        /// </summary>
        internal static bool IsSteamAvailable => !s_steamUnavailable;

        internal static void MarkSteamUnavailable(string reason)
        {
            if (s_steamUnavailable)
                return;

            s_steamUnavailable = true;
            Instance?.Logger.Information(
                "[NetMod][Steam] Steam features disabled ({Reason}). Direct IP/LAN hosting stays fully available.",
                reason);
        }
        private static string s_lastSteamLaunchCommand = string.Empty;
        private static string s_lastSteamLaunchConnectLobbyParam = string.Empty;
        private static ulong s_lastOverlayJoinLobbyId;
        private static long s_lastOverlayJoinTicks;
        private static long s_nextSteamLaunchPollTicks;
        private const int SteamOverlayCallbackMaxRetries = 600;
        private const int SteamOverlayLaunchPollIntervalMs = 500;
        private const int SteamOverlayJoinDedupMs = 3000;
        private NetRole _netRole = NetRole.None;
        public static NetNode? _net;

        public dc.pr.Game? game;

        // Main-thread-only per-slot projection of remote players for the in-world GhostKing
        // pipeline. Slot index is derived from remote id via TryGetClientIndex (compact 0..n-1
        // range, stable within a session). Compare with NetNode._remotes: that structure is the
        // network-layer RECEIVE buffer (id-keyed, network-thread-written under _sync, session
        // lifetime, feeds forwarding / late-join / snapshot building), whereas these arrays hold
        // the APPLIED render state (normalized skin/head, diffed labels/pos/anim/fx, recreatable
        // GhostKing/Kinghead objects). Same logical players, different projections + lifetimes;
        // keep-both is intentional (see comment on NetNode._remotes).
        public static GhostKing[] clients = new GhostKing[NetNode.MaxClientSlots];
        public static Kinghead?[] clientHeads = new Kinghead?[NetNode.MaxClientSlots];
        public static string?[] clientLabels = new string?[NetNode.MaxClientSlots];
        public static int[] clientIds = new int[NetNode.MaxClientSlots];
        public static string?[] clientSkins = new string?[NetNode.MaxClientSlots];
        public static string?[] clientHeadSkins = new string?[NetNode.MaxClientSlots];
        private static bool[] pendingClientHeadRecreate = new bool[NetNode.MaxClientSlots];
        private static string?[] clientLastHeadAnims = new string?[NetNode.MaxClientSlots];
        private static int[] clientLastDirs = new int[NetNode.MaxClientSlots];
        private static bool[] clientLastDownedOffsets = new bool[NetNode.MaxClientSlots];
        private static bool[] clientHeadDirty = new bool[NetNode.MaxClientSlots];
        private static long[] clientNextHeadFxTick = new long[NetNode.MaxClientSlots];
        private static long[] clientNextHeadRecreateTick = new long[NetNode.MaxClientSlots];
        public static Hero me = null!;
        public static GhostHero _ghost = null!;
        private Hero? _ghostOwnerHero;
        private dc.pr.Game? _ghostOwnerGame;
        private NetNode? _ghostBootstrapNet;

        private string? _lastAnimSent;
        private int? _lastAnimQueueSent;
        private bool? _lastAnimGSent;
        private bool _visualSyncFailureLogged;
        /// <summary>
        /// Flint/powered-feedback weapons intentionally skip remote Weapon runtime construction.
        /// During this short window their safe vanilla body animation is allowed through ANIM so
        /// peers still see the swing without instantiating the crash-prone detached controller.
        /// </summary>
        private long _visualOnlyWeaponAnimUntilTicks;
        private string? _lastSentHeroSkin;
        private string? _lastSentHeroHeadSkin;

        public static bool kingInitialized = false;

        public string levelId = string.Empty;
        // _LevelStruct.get is invoked from inside LevelGen.generateGraph. Some game builds leave
        // RoomNode.@struct null on the returned root even though the actual LevelStruct exists and
        // was populated by the generator. Keep the live struct reference from the nested hook so
        // host graph capture never silently disappears on those builds.
        private LevelStruct? _levelStructForGraphSync;
        private string _levelStructForGraphSyncLevelId = string.Empty;

        public static int remotePlayerId = -1;

        public string remoteSkin = string.Empty;
        public string remoteHeadSkin = string.Empty;

        public static ArrayDyn customHeads = null!;

        private bool _inventorySyncGuard;
        private bool _localFakeDead;
        private bool _localDeathConversionInProgress;
        private RescueHold _rescueHold;
        private long _localFakeDeadStartedTicks;
        private DeadBase? _localDeadCine;
        private double _localDownedX;
        private double _localDownedY;
        private double _localHeldX;
        private double _localHeldY;
        private string _localDownedLevelId = string.Empty;
        private long _nextDownedStateSendTicks;
        private long _postReviveLockUntilTicks;
        private double _postReviveLockX;
        private double _postReviveLockY;
        private const double ReviveUseDistancePx = 48.0;
        private const double ReviveHomunculusBodyMaxDistancePx = 64.0;
        private const double ReviveRemotePositionValidationPx = 96.0;
        private const double RemoteDownedStateStaleSeconds = 6.0;
        private const double DownedStateResendSeconds = 0.4;
        private const double DownedHeadStateResendSeconds = 1.0 / 30.0;
        private const double DownedGhostBodyYOffsetPx = 40.0;
        private const double LocalReviveBodyYOffsetPx = 0.5;
        private const double PostRevivePositionLockSeconds = 0.0;
        private dc.pr.Level? _roomContextLevel;
        private string _localLastDoorMarkerLevelId = string.Empty;
        private int _localLastDoorMarkerToken = int.MinValue;

        private sealed class RemoteDownedState
        {
            public int UserId;
            public double X;
            public double Y;
            public int BodyRoom = -1;
            public bool HasHeadPosition;
            public double HeadX;
            public double HeadY;
            public bool HasHeadAnim;
            public string HeadAnim = string.Empty;
            public string LevelId = string.Empty;
            public long FirstDownReportTicks;
            public long UpdatedAtTicks;
        }

        private sealed class RemoteDoorMarkerState
        {
            public int MarkerToken;
            public string LevelId = string.Empty;
            public long UpdatedAtTicks;
        }

        private readonly Dictionary<int, RemoteDownedState> _remoteDowned = new();
        private readonly Dictionary<int, RemoteDownedCorpse> _remoteDownedCines = new();
        private readonly HashSet<int> _downedAnnouncements = new();
        private readonly Dictionary<int, RemoteDoorMarkerState> _remoteLastDoorMarkers = new();
        private readonly Dictionary<int, long> _pendingClientDisposeTicks = new();
        private const double ClientDisposeTransitionSeconds = 0.28;
        private const double GhostHeadDormantUpdateSeconds = 0.20;
        private const double GhostHeadRecreateRetrySeconds = 0.25;

        private static readonly HashSet<string> BossLevelIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "BeholderPit", "Throne", "DeathArena", "DookuArena", "QueenArena", "Observatory",
            "SwampHeart", "CastleAlchemy", "Lighthouse", "LighthouseTop", "LighthouseBottom", "Giant",
            "DookuCastle", "RichterCastle", "BossRushZone", "Bridge", "TopClockTower", "GardenerStage"
        };

        internal static bool IsBossLevel(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;
            if (BossLevelIds.Contains(levelId))
                return true;

            // Do not make every boss/DLC update depend on a manually-maintained biome list. When
            // the current level contains a real boss Mob or one of the known boss-room triggers,
            // opt it into the same cinematic/downed protections. All Hashlink reads are contained.
            try
            {
                var level = me?._level;
                var currentLevelId = level?.map?.id?.ToString();
                if (level == null || !string.Equals(currentLevelId, levelId, StringComparison.OrdinalIgnoreCase))
                    return false;

                var entities = level.entities;
                if (entities != null)
                {
                    for (var i = 0; i < entities.length; i++)
                    {
                        if (entities.getDyn(i) is dc.en.Mob mob &&
                            global::SeamlessCoop.Mobs.Bosses.BossSyncHelpers.IsBossMob(mob))
                        {
                            return true;
                        }
                    }
                }

                var triggers = EntityBucket(level, HiddenTrigger.Class.__eclids);
                if (triggers != null)
                {
                    for (var i = 0; i < triggers.length; i++)
                    {
                        if (triggers.getDyn(i) is not HiddenTrigger trigger)
                            continue;
                        var eventId = trigger.genericEventId?.ToString();
                        if (!string.IsNullOrWhiteSpace(eventId) && BossRoomGenericEventIds.Contains(eventId))
                            return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        // entitiesByClass uses the concrete entity id (first in the list of
        // entity type ids). The serialization id __clid belongs to another table.
        internal static ArrayObj? EntityBucket(Level level, ArrayBytes_Int? ids) =>
            ids is { length: > 0 } ? level.entitiesByClass?.get(ids.getDyn(0)) as ArrayObj : null;

        /// <summary>Known boss-room genericEventIds from game's HiddenTrigger (set via marker.customId in level data).</summary>
        private static readonly HashSet<string> BossRoomGenericEventIds = new(StringComparer.Ordinal)
        {
            "roomDeath", "roomBeholder", "roomBerserk", "roomCollectorBoss", "roomDooku",
            "roomGardenerBoss", "roomGiant", "roomKingsHand", "roomQueen", "roomBehemoth",
            "roomMamaTick", "roomKingsHandAsKing"
        };

        private static bool IsBossRoomEventIdCandidate(string? eventId)
        {
            if (string.IsNullOrWhiteSpace(eventId))
                return false;
            if (BossRoomGenericEventIds.Contains(eventId))
                return true;

            // This broader fallback is used only while an actual recognized boss intro is active,
            // or after receiving that exact event id from the peer. It does not turn arbitrary
            // reward/story triggers into boss cinematics.
            return eventId.StartsWith("room", StringComparison.OrdinalIgnoreCase);
        }
        // Mid-fight transformations, NOT room intros. They get the sync quarantine and the
        // control-unlock watchdog like intros, but must NEVER be network-replayed with a hero
        // position snap: FakeKillDooku replay teleported the second player over the changing
        // DookuBeastArena with no ground clamp - instant fall-off deaths and arena-state split.
        private static readonly HashSet<string> BossPhaseTransitionCineTypeNames = new(StringComparer.Ordinal)
        {
            "FakeKillDooku"
        };

        private static readonly HashSet<string> BossIntroCineTypeNames = new(StringComparer.Ordinal)
        {
            "EnterRoomBoss", "EnterRoomDeathBoss", "EnterRoomGardenerBoss", "EnterRoomQueenBoss",
            "EnterThroneRoom", "EnterThroneBossRush", "EnterThroneRoomAsKing", "EnterGiantRoom",
            "EnterModifiedGiantRoom", "EnterDualBehemoth", "EnterDookuBossRoom", "StartCollectorFight", "StartCollectorFightAlt",
            "MeetCollectorEnd"
        };
        private string? _lastBossCineSentLevelId;
        private long _lastBossCineSentTick;
        private const double BossCineSendCooldownSeconds = 2.0;
        private readonly Dictionary<string, long> _pendingBossCineApplyByLevel = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _suppressBossCineEchoByLevel = new(StringComparer.OrdinalIgnoreCase);
        // Legacy boss presentation completion is level-scoped. Boss Rush explicitly clears this
        // marker when a fresh native room trigger starts the next encounter.
        private readonly HashSet<string> _completedBossCineLevels = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _appliedBossHeroTeleportLevels = new(StringComparer.OrdinalIgnoreCase);
        private const double BossCineApplyPendingTtlSeconds = 20.0;
        private const double BossCineEchoSuppressSeconds = 12.0;
        private const double BossHeroTeleportYOffsetPx = 20.0;
        private const double BossHeroTeleportEchoSuppressSeconds = 1.5;
        private int _suppressBossCineSendDepth;
        private long _suppressBossTriggerNetSendUntilTick;


        void IOnAfterLoadingCDB.OnAfterLoadingCDB(dc._Data_ cdb)
        {
            customHeads = cdb.customHead.all;
        }


        internal static void SetRemoteSkin(string? skin)
        {
            var instance = Instance;
            if (instance == null)
                return;

            instance.remoteSkin = string.IsNullOrWhiteSpace(skin)
                ? "PrisonerDefault"
                : skin.Replace("|", "/").Trim();
        }

        internal static void SetRemoteHeadSkin(string? skin)
        {
            var instance = Instance;
            if (instance == null)
                return;

            instance.remoteHeadSkin = NormalizeSkin(skin, "BaseFlame");
        }

        public static string GetClientLabel(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= clientLabels.Length)
                return string.Empty;

            return clientLabels[slotIndex] ?? string.Empty;
        }


        internal static GhostKing? GetPrimaryClient()
        {
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client != null && clientIds[i] > 0)
                    return client;
            }

            return clients.Length > 0 ? clients[0] : null;
        }

        internal static void ResetClientSlots()
        {
            for (int i = 0; i < clients.Length; i++)
            {
                var head = clientHeads[i];
                if (head != null)
                {
                    head.ReleaseRemote();
                    clientHeads[i] = null;
                }
                clients[i] = null!;
                clientLabels[i] = null;
                clientIds[i] = 0;
                clientSkins[i] = null;
                clientHeadSkins[i] = null;
                pendingClientHeadRecreate[i] = false;
                clientLastHeadAnims[i] = null;
                clientLastDirs[i] = 0;
                clientLastDownedOffsets[i] = false;
                rLastX[i] = 0;
                rLastY[i] = 0;
                ResetGhostHeadRuntimeState(i);
            }
        }

        private static string BuildRemoteLabel(int remoteId, string? username)
        {
            var clean = string.IsNullOrWhiteSpace(username) ? "Guest" : username.Trim();
            return clean;
        }


        public void OnGameEndInit()
        {
            _ready = true;
            EnsureSteamProcessExitHook();
            LobbySession.SetRole(NetRole.None);
            s_steamOverlayCallbackPending = true;
            s_steamOverlayCallbackRetryCount = 0;
            TryEnsureSteamApiInitialized("OnGameEndInit", logFailure: true);
            TryParseConnectLobbyFromCommandLine();
        }

        public ModInfo Info { get; } = info;
        internal void Attach() => Instance = this;

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
        {
            if (s_hooksInstalled)
                return;

            s_hooksInstalled = true;
            GameDataSync.ConfigureLogger(entry.Logger);
            entry.Logger.Information("\x1b[32m[[WorldSync] Initializing WorldSync...]\x1b[0m ");
            entry.Logger.Information("[NetMod] Source build: {SourceBuild}", BuildInfo.SourceMarker);
            entry.Logger.Information(
                "[NetMod][Protocol] version={ProtocolVersion} build={BuildVersion}",
                BuildInfo.NetworkProtocolVersion,
                BuildInfo.Version);
            Hook_Game.init += Hook_gameinit;
            Hook_Main.launchGame += GameDataSync.Hook_Main_launchGame;
            Hook_SpriteLib.destroy += Hook_SpriteLib_destroy;
            Hook_GlowKey.applyGlowData += Hook_GlowKey_applyGlowData;
            Hook_Hero.wakeup += hook_hero_wakeup;
            Hook_Hero.onLevelChanged += hook_level_changed;
            InstallBankChallengeHooks();
            Hook_Game.loadMainLevel += Hook_Game_loadMainLevel;
            Hook_Game.activateSubLevel += Hook_Game_activateSubLevel;
            Hook_Game.onReload += (orig, game) =>
            {
                using var loading = new LoadingScope(this);
                orig(game);
            };
            Hook_Level.onActivation += Hook_Level_onActivation_SubLevelRenderGuard;
            Hook_User.newGame += GameDataSync.user_hook_new_game;
            Hook_User.unserialize += Hook_User_unserialize;
            Hook_Game.onDispose += Hook_Game_onDispose;
            Hook__Save.save += Hook__Save_save;
            Hook_AnimManager.play += Hook_AnimManager_play;
            Hook__LevelStruct.get += Hook__LevelStruct_get;
            Hook_LevelGen.generate += (orig, generator, user, seed, info, reset) =>
            {
                // Vanilla recursively rolls a new map seed on generation failure. Sync this
                // before LevelGen derives room seeds. The later RNG/graph hook cannot fix
                // the seed stored on LevelMap or the seeds of its child maps.
                var parent = s_generating;
                using var loading = new LoadingScope(this);
                s_generating = generator;
                try
                {
                    if (_net is { IsAlive: true } net && s_levelGeneration?.Aborted != true)
                    {
                        var retry = SameRuntimeObject(parent, generator) ? generator.countTryWithDifferentSeed : 0;
                        seed = ResolveMapSeed(net, info.id.ToString(), retry, seed);
                    }
                    return orig(generator, user, seed, info, reset);
                }
                finally
                {
                    s_generating = parent;
                }
            };
            Hook_LevelGen.generateGraph += Hook_LevelGen_generateGraph;
            Hook_Boot.forceRender += Hook_Boot_forceRender;
            Hook_Boot.update += hook_boot_update;
            Hook_Boot.onExit += OnBootExit;
            Hook_Game.pause += Hook_Game_pause;
            EndingSync.Install();
            RunResume.Install();
            CoopAssist.Install();
            InstallRestartVote();
            InstallRescuePriority();
            Hook_Hero.checkContinueMode += Hook_Hero_checkContinueMode;
            Hook_Hero.kill += Hook_Hero_kill;
            Hook_Hero.onDie += Hook_Hero_onDie;
            Hook_Hero.onDamage += Hook_Hero_onDamage;
            Hook_Hero.checkCursedWeaponHit += Hook_Hero_checkCursedWeaponHit;
            Hook_Hero.startDeathCine += Hook_Hero_startDeathCine;
            Hook_Hero.onHeroDie += Hook_Hero_onHeroDie;
            Hook_Hero.canBeHitBy += Hook_Hero_canBeHitBy;
            Hook_Game.hasCinematic += Hook_Game_hasCinematic;
            Hook_GameCinematic.onDispose += FinishServantEntrance;
            Hook_ZDoor.onActivate += Hook_ZDoor_onActivate;
            Hook_BossRushDoor.initGfx += Hook_BossRushDoor_initGfx;
            Hook_Hero.applySkin += Hook_Hero_applySkin;
            // Particle-only heads such as BaseFlame skip initCustomHead.
            Hook_HeroHead.init += Hook_HeroHead_init;
            Hook_DiveAttack.onStart += Hook_DiveAttack_onStart;
            Hook_DiveAttack.onOwnerLand += Hook_DiveAttack_onOwnerLand;
            Hook_DiveAttack.onOwnerTouch += Hook_DiveAttack_onOwnerTouch;
            dc.en.Hook_Mob.canBeHitBy += CheckDiveHitTarget;
            Hook_HiddenTrigger.trigger += Hook_HiddenTrigger_trigger;
            Hook__HeroDeath.__constructor__ += Hook__HeroDeath__constructor__;
            Hook__HeroDeathBase.__constructor__ += Hook__HeroDeathBase__constructor__;
            Hook__HeroDeathContinue.__constructor__ += Hook__HeroDeathContinue__constructor__;
            Hook__HeroDeathRespawn.__constructor__ += Hook__HeroDeathRespawn__constructor__;
            Hook__HeroDeathDLCP.__constructor__ += Hook__HeroDeathDLCP__constructor__;
            RemoteDownedCorpse.InstallSkinResolver();
            Ghost.KingWeaponHooks.Install();
        }

        private static void Hook_GlowKey_applyGlowData(
            Hook_GlowKey.orig_applyGlowData orig,
            GlowKey self,
            int index,
            Hashlink.Virtuals.virtual_animationIntensity_animationScale_animationSpeed_animationTextureMask_inner_key_outer_power_ glowData)
        {
            // Custom head/body glow data can contain more entries than the shader has allocated.
            // Grow the count before the vanilla write instead of allowing an indexed native write
            // to address an unallocated color slot.
            if (index >= 0 && self.colorsCount__ <= index)
            {
                self.colorsCount__ = index + 1;
                self.constModified = true;
            }

            orig(self, index, glowData);
        }


        private void Hook_Hero_applySkin(Hook_Hero.orig_applySkin orig, Hero self, dc.String skinId)
        {
            orig(self, skinId);
            try
            {
                _ConnectionUI.RememberLocalHeroSkin(skinId?.ToString(), "applySkin");
                try
                {
                    var applyUser = dc.Main.Class.ME?.user ?? self?._level?.game?.user;
                    _ConnectionUI.RememberLocalHeroSkinFromUser(applyUser, "applySkin.user");
                }
                catch
                {
                }

                if (_netRole == NetRole.None)
                    return;

                var net = _net;
                if (net == null || !net.IsAlive || me == null || self == null || !SameRuntimeObject(self, me))
                    return;

                var rawSkin = dc.Main.Class.ME?.user?.heroSkin?.ToString();
                if (string.IsNullOrWhiteSpace(rawSkin))
                    rawSkin = self.getSkinInfo()?.item?.ToString();

                var skin = NormalizeSkin(rawSkin, "PrisonerDefault");

                if (string.Equals(_lastSentHeroSkin, skin, StringComparison.Ordinal))
                    return;

                net.SendHeroSkin(skin);
                _lastSentHeroSkin = skin;
            }
            catch (Exception ex)
            {
                LogVisualSyncFailureOnce("hero skin", ex);
            }
        }

        private void Hook_HeroHead_init(Hook_HeroHead.orig_init orig, HeroHead self, Level parent,
            dc.h2d.Object container, Ref<bool> fromUI)
        {
            orig(self, parent, container, fromUI);
            try
            {
                if (_netRole == NetRole.None)
                    return;

                var net = _net;
                if (net == null || !net.IsAlive || me == null || self == null)
                    return;

                var localHead = me.heroHead;
                if (!SameRuntimeObject(self, localHead))
                    return;

                var skin = NormalizeSkin(dc.Main.Class.ME?.user?.heroHeadSkin?.ToString(), "BaseFlame");
                _ConnectionUI.RememberLocalHeroHeadSkin(skin);
                if (string.Equals(_lastSentHeroHeadSkin, skin, StringComparison.Ordinal))
                    return;

                net.SendHeroHeadSkin(skin);
                _lastSentHeroHeadSkin = skin;
            }
            catch (Exception ex)
            {
                LogVisualSyncFailureOnce("hero head skin", ex);
            }
        }

        private void Hook_ZDoor_onActivate(Hook_ZDoor.orig_onActivate orig, ZDoor self, Hero lp, bool mob)
        {
            var localMultiplayerActivation =
                _netRole != NetRole.None &&
                _net != null &&
                _net.IsAlive &&
                me != null &&
                lp != null &&
                ReferenceEquals(lp, me);

            if (localMultiplayerActivation)
            {
                var doorKey = self == null
                    ? "unknown"
                    : string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{self.cx}:{self.cy}");
                // Keep the proven entry behavior: the strongly typed Game.activateSubLevel hook
                // owns the complete native transition window, including return-to-entrance paths.
                CheckRemoteKingRenderSafety($"zdoor-entry-preflight:{doorKey}");
            }

            orig(self, lp, mob);

            if (localMultiplayerActivation)
            {
                RefreshRoomContext(force: true);
                MainThreadPump.EnqueueMainThreadCoalesced("ghost:receive-coords", ReceiveGhostCoords);
            }
        }

        /// <summary>
        /// Client often lacks Boss Rush door animation frames until assets settle; HL throws "Unknown frame: bossRushDoor*".
        /// Only swallow those — rethrow everything else so unrelated bugs are not masked (and to avoid odd door state).
        /// </summary>
        private static bool IsBossRushDoorMissingFrameException(Exception ex)
        {
            for (var cur = ex; cur != null; cur = cur.InnerException)
            {
                var msg = cur.Message;
                if (string.IsNullOrWhiteSpace(msg))
                    continue;
                if (msg.IndexOf("Unknown frame", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (msg.IndexOf("bossRushDoor", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                return true;
            }

            return false;
        }

        /// <summary>
        /// At most one deferred <see cref="MainThreadPump.EnqueueMainThread"/> <c>orig(self)</c> per door instance.
        /// </summary>
        private static readonly ConditionalWeakTable<BossRushDoor, object> s_bossRushDoorGfxDeferredPending = new();

        /// <summary>
        /// Missing boss-rush door anim frames ("Unknown frame: bossRushDoor*") are an asset
        /// settling race, not a client-only one: a HOST loading a continue-save that contains a
        /// BossRushDoor hits the identical failure inside User.activateMainGame -> Level.onReload,
        /// and the uncaught HashlinkError is a Fatal Error (observed live with an imported
        /// completed single-player save). Guard both roles; the deferred retry re-runs orig on the
        /// next main-thread pump once assets have settled, and the last resort clears spr.
        /// Do not call <see cref="Assets.Class.lib.getLevel"/> for BossRushZone from this hook —
        /// it can run during level/entity init and corrupt unrelated HL state (casts such as
        /// <c>tool.CPoint</c> vs <c>level.LevelMap</c>).
        /// </summary>
        private void Hook_BossRushDoor_initGfx(Hook_BossRushDoor.orig_initGfx orig, BossRushDoor self)
        {
            try
            {
                orig(self);
            }
            catch (Exception ex)
            {
                if (_netRole == NetRole.None || self == null || !IsBossRushDoorMissingFrameException(ex))
                    throw;

                string? bossRushType = null;
                try { bossRushType = self.bossRushType?.ToString(); } catch { }

                Logger.Warning("[NetMod] BossRushDoor.initGfx failed role={Role} level={LevelId}: type={Type} ({Msg})",
                    _netRole,
                    levelId,
                    bossRushType ?? "null",
                    ex.Message);

                if (s_bossRushDoorGfxDeferredPending.TryGetValue(self, out _))
                {
                    Logger.Warning("[NetMod] BossRushDoor.initGfx second sync failure before deferred retry; clearing spr level={LevelId}", levelId);
                    try { self.spr = null; } catch (Exception ex2) { Logger.Warning(ex2, "[NetMod] BossRushDoor spr=null failed"); }
                    return;
                }

                s_bossRushDoorGfxDeferredPending.Add(self, new object());
                var localOrig = orig;
                var localSelf = self;
                MainThreadPump.EnqueueMainThread(() =>
                {
                    try
                    {
                        localOrig(localSelf);
                    }
                    catch (Exception ex2)
                    {
                        if (_netRole == NetRole.None || !IsBossRushDoorMissingFrameException(ex2))
                        {
                            Logger.Warning(ex2, "[NetMod] BossRushDoor.initGfx deferred retry unexpected error");
                            return;
                        }

                        string? t = null;
                        try { t = localSelf.bossRushType?.ToString(); } catch { }
                        Logger.Warning("[NetMod] BossRushDoor.initGfx deferred retry still missing frames level={LevelId}: type={Type} ({Msg})",
                            levelId,
                            t ?? "null",
                            ex2.Message);
                        try { localSelf.spr = null; } catch (Exception ex3) { Logger.Warning(ex3, "[NetMod] BossRushDoor spr=null failed"); }
                    }
                    finally
                    {
                        // "Pending" is transient. Keeping this entry forever prevented a later
                        // legitimate room/asset rebuild from receiving its own safe retry.
                        s_bossRushDoorGfxDeferredPending.Remove(localSelf);
                    }
                });
            }
        }

        private void Hook_HiddenTrigger_trigger(Hook_HiddenTrigger.orig_trigger orig, HiddenTrigger self, Entity dh)
        {
            var senderLevelId = string.IsNullOrWhiteSpace(levelId) ? string.Empty : levelId.Trim();
            string? senderGenericEventId = null;
            double? senderPreX = null;
            double? senderPreY = null;
            int? senderPreDir = null;
            double? senderPostX = null;
            double? senderPostY = null;
            int? senderPostDir = null;
            var senderWasUsed = false;

            if (self != null)
            {
                senderGenericEventId = self.genericEventId?.ToString()?.Trim();
                try { senderWasUsed = self.used; } catch { }
                // A local marker can fire before the queued fall return, just
                // like a peer's entrance. The cutscene reads the hero's room
                // again later when it computes the sisters' landing sites.
                if (senderLevelId == "Lighthouse" && !senderWasUsed && dh is Hero climber &&
                    ServantStage.IsArenaTrigger(senderGenericEventId) && _net is { IsAlive: true, HasRemote: true } &&
                    Ghost.FatalFallRecovery.HasPendingReturn(climber))
                    return;
                if (senderGenericEventId == "roomMedusa" && dh is Hero hero &&
                    JoinActiveMedusa(self, hero)) return;
                if (dh is Hero player && EndingSync.HandleClockTrigger(senderGenericEventId, self, player, orig))
                    return;
            }

            if (dh != null && me != null && ReferenceEquals(dh, me))
                TryCaptureBossCineHeroPosition(me, out senderPreX, out senderPreY, out senderPreDir);

            bool personalIntro = IsPersonalIntro(senderLevelId, senderGenericEventId) &&
                LobbySession.NetRef is { IsAlive: true, HasRemote: true } && dh is Hero &&
                !EndingSync.Started;
            if (personalIntro && senderLevelId == "Throne" && dh is Hero actor)
            {
                if (self == null || self.used || !StartThroneIntro(actor, orig)) return;
            }
            else if (IsBossLevel(senderLevelId) && dh is Hero && LobbySession.NetRef is { IsHost: false })
                StoryView.ForScene(() => orig(self, dh));
            else orig(self, dh);

            if (_suppressBossCineSendDepth > 0)
                return;
            if (_suppressBossTriggerNetSendUntilTick != 0 &&
                Stopwatch.GetTimestamp() < _suppressBossTriggerNetSendUntilTick)
                return;
            if (_netRole == NetRole.None || _net == null || !_net.IsAlive)
                return;
            if (self == null || dh == null || me == null || !ReferenceEquals(dh, me))
                return;

            if (!BossLevelIds.Contains(senderLevelId))
                return;

            // Boss Rush can reuse one level for multiple native room triggers. Clear only the
            // legacy presentation marker for a genuinely fresh Boss Rush trigger; do not add a
            // sequence barrier, AI pause, forced victory, or client-side re-entry.
            if (!senderWasUsed && string.Equals(senderLevelId, "BossRushZone", StringComparison.OrdinalIgnoreCase))
            {
                ClearBossCineCompleted(senderLevelId);
                _appliedBossHeroTeleportLevels.Remove(senderLevelId);
                _lastBossCineSentLevelId = null;
                _lastBossCineSentTick = 0;
            }

            if (IsBossCineCompleted(senderLevelId) ||
                IsBossCineSendSuppressed(senderLevelId) ||
                HasAppliedBossHeroTeleport(senderLevelId))
                return;
            if (string.IsNullOrWhiteSpace(senderGenericEventId))
                return;
            if (!BossRoomGenericEventIds.Contains(senderGenericEventId))
                return;
            if (!DidBossTriggerStart(dc.pr.Game.Class.ME, self))
                return;

            TryCaptureBossCineHeroPosition(me, out senderPostX, out senderPostY, out senderPostDir);
            // Personal scenes have their own local staging positions. Sending
            // a raw teleport too would pull a guest back mid-dialogue.
            if (!personalIntro && senderPreX.HasValue && senderPreY.HasValue)
                _net.SendBossHeroTeleport(senderPreX.Value, senderPreY.Value, senderPreDir ?? 0);

            if (TrySendBossCinePayload(BuildBossCinePayload(
                senderLevelId,
                senderGenericEventId,
                senderPreX,
                senderPreY,
                senderPreDir,
                senderPostX,
                senderPostY,
                senderPostDir)))
                MarkBossCineCompleted(senderLevelId);
        }

        private void Hook_User_unserialize(Hook_User.orig_unserialize orig, User self, dc.hxbit.Serializer v)
        {
            orig(self, v);
            try { _ConnectionUI.RememberLocalHeroSkinFromUser(self, "unserialize"); } catch { }
            if (_netRole == NetRole.Client)
                GameDataSync.CaptureOriginalUserData(self);
        }

        private void Hook_Game_onDispose(Hook_Game.orig_onDispose orig, dc.pr.Game self)
        {
            SharedProgress.Checkpoint(self?.user);
            if (_netRole == NetRole.Client)
            {
                var user = self?.user;
                if (user != null)
                    GameDataSync.SwapToOriginalUserData(user);
                GameDataSync.SwapToLocalSerializerSync();
            }

            // The level and its hero are already disposed here. Returning to the
            // title and joining another lobby can both reset the network before
            // the next Game.init. Only detach references owned by this run.
            if (SameRuntimeObject(me, self?.hero))
                me = null!;
            if (SameRuntimeObject(game, self))
                game = null;
            if (SameRuntimeObject(_ghostOwnerGame, self))
                ClearCoopGhostRuntimeRefs();

            orig(self);
        }

        private void Hook__Save_save(Hook__Save.orig_save orig, User u, bool onlyGameData)
        {
            if (RunResume.Restoring) return;
            // A connected client is rendering a host-authored world assembled from remote graph,
            // entity and serializer state. Persisting that reconstruction locally is unsafe: the
            // client does not own the authoritative run and transient remote identities can be
            // serialized into MSave. The host remains the only writer while the session is live;
            // normal local saving resumes after disconnect/role reset.
            SharedProgress.Checkpoint(u);
            var menuRole = LobbySession.CurrentRole;
            var checkpoint = !onlyGameData && NeedsRichterCheckpoint(u);
            if (!checkpoint && (_netRole == NetRole.Client || menuRole == NetRole.Client || SharedProgress.IsRemoteWorld(u)))
            {
                Logger.Debug(
                    "[NetMod][SaveGuard] blocked non-authoritative client save onlyGameData={OnlyGameData} entryRole={EntryRole} menuRole={MenuRole}",
                    onlyGameData,
                    _netRole,
                    menuRole);
                return;
            }

            // Never let multiplayer GhostKing / KingSkin avatars enter MSave. A persisted GhostKing
            // reloads through KingSkin.initGfx with a null cooldown map and fatals the game.
            //
            // IMPORTANT: PurgeGhostKingsFromCurrentGame destroys the runtime GhostKing. Keep the
            // slot table in sync with that destruction or clients[slot] remains non-null and the
            // renderer will never create a replacement after save-triggering sublevel transitions
            // (notably entering/leaving the Giant door).
            try
            {
                var purged = GhostHero.PurgeGhostKingsFromCurrentGame();
                if (purged > 0)
                {
                    Logger.Information("[NetMod] Purged {Count} GhostKing(s) before save", purged);
                    InvalidateRemoteKingRuntimeSlotsAfterSavePurge("save");
                }
            }
            catch (Exception ex)
            {
                Logger.Warning("[NetMod] GhostKing pre-save purge failed: {Message}", ex.Message);
            }

            // The serializer scope is entered for EVERY role, not only NetRole.Client.
            //
            // TryApplyRemoteSerializerSync installs the host's hxbit SEQ/UID globally on each client
            // level generation, and that is global state which outlives role bookkeeping: LobbySession's
            // _role and this class's _netRole are separate fields, SetRole only swaps back when it
            // observes a Client->other transition, and SwapToLocalSerializerSync silently returns
            // false if the serializer class is unavailable. Any of those divergences used to send the
            // save down the unguarded fall-through below and persist the local user file using the
            // host's object-id/class-index space - which is what makes a reload resolve the wrong
            // class index and produce a nonsense cast such as
            // "Can't cast tool._Cooldown.CdInst to level.SpotFlags".
            //
            // The scope decides from the live serializer values rather than from role, so stale role
            // state cannot bypass it, and it is inert whenever the local identity is already active.
            using (GameDataSync.BeginLocalSerializerSaveScope("Save.save"))
            {
                if (checkpoint) CaptureRichterReturn(u);
                else orig(u, onlyGameData);
            }
        }



        private void Hook_Game_pause(Hook_Game.orig_pause orig, dc.pr.Game self)
        {
            // A live co-op session cannot pause only one simulation. Outside co-op, preserve the
            // normal single-player pause behavior instead of disabling pause just because the mod
            // is installed.
            var net = _net;
            if (_netRole == NetRole.None || net == null || !net.IsAlive)
                orig(self);
        }


        private void hook_boot_update(Hook_Boot.orig_update orig, Boot self, double dt)
        {
            orig(self, dt);
            PumpSteamCallbacksForOverlay();
            MainThreadPump.ProcessMainThreadQueue();
            LobbySession.HandleTextInputClipboardShortcuts();
            if (!IsRemoteKingTransitionActive && !IsRemoteKingCreationBlocked)
            {
                _ghost?.UpdateLabels();
                ProcessCameraSpectateInput();
            }
            TickRemoteKingSubLevelTransitionGuard();
        }



        [ThreadStatic] private static LevelGen? s_generating;

        private int ResolveMapSeed(NetNode net, string level, int retry, int seed)
        {
            if (EndingSync.LocalEpilogue(level)) return seed;
            // Keep generation retries separate from party restarts and from the
            // LevelStruct RNG for this same biome. LSEED already supports resends.
            var key = FormattableString.Invariant($"@map:{net.Attempt}:{retry}:{level}");
            if (net.IsHost)
                net.SendLevelSeed(key, seed);
            else if (GameDataSync.TryWaitRemoteLevelSeed(key, 15000, out var hostSeed) &&
                hostSeed is >= int.MinValue and <= int.MaxValue && hostSeed == System.Math.Truncate(hostSeed))
                seed = (int)hostSeed;
            else
            {
                AbortLevelGeneration($"map seed timeout: {level}");
                return seed;
            }
            Logger.Information("[LevelSync] Map seed level={Level} retry={Retry} seed={Seed}", level, retry, seed);
            return seed;
        }

        private LevelStruct Hook__LevelStruct_get(Hook__LevelStruct.orig_get orig,
        User user,
        virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ l,
        Rand rng)
        {
            levelId = l.id.ToString();
            if (s_levelGeneration?.Aborted == true || EndingSync.LocalEpilogue(levelId))
                return orig(user, l, rng);
            var net = _net;
            Logger.Information("[NetMod] _LevelStruct.get hook role={Role} level={LevelId}", _netRole, levelId);
            // Generation can visit side rooms (e.g. Challenge) after the main map.
            // They need seeds/graphs, but do not announce a player changing rooms.
            if (!IsMainLevelTransitionActive)
                SendLevel(levelId);

            if (_netRole == NetRole.Host)
                GameDataSync.SendLevelSeed(levelId, rng, net);
            else if (_netRole == NetRole.Client)
            {
                GameDataSync.TryApplyRemoteSerializerSync();

                // Level RNG is host-authoritative. Applying it "if already cached" was not enough
                // over real Steam/IP latency: a client could enter the generator a frame before the
                // seed packet and permanently diverge even though the later run seed matched.
                const int levelSeedSyncWaitMs = 15000;
                if (!GameDataSync.TryWaitApplyRemoteLevelSeed(levelId, rng, levelSeedSyncWaitMs))
                {
                    Logger.Error(
                        "[NetMod][LevelSync] authoritative level seed for {LevelId} was not received within {Timeout}ms",
                        levelId,
                        levelSeedSyncWaitMs);
                    AbortLevelGeneration($"level seed timeout: {levelId}");
                }
            }

            var result = orig(user, l, rng);

            if (_netRole != NetRole.None && result != null)
            {
                _levelStructForGraphSync = result;
                _levelStructForGraphSyncLevelId = levelId;
            }

            return result!;
        }

        private RoomNode Hook_LevelGen_generateGraph(Hook_LevelGen.orig_generateGraph orig,
        LevelGen self,
        User user,
        virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ l,
        Rand rng)
        {
            var graphLevelId = l?.id?.ToString() ?? levelId ?? string.Empty;
            if (EndingSync.LocalEpilogue(graphLevelId)) return orig(self, user, l, rng);
            Logger.Information("[NetMod] LevelGen.generateGraph hook role={Role} level={LevelId}", _netRole, graphLevelId);

            var root = orig(self, user, l, rng);
            if (s_levelGeneration?.Aborted == true) return root;
            var graph = root?.@struct;
            if (graph == null &&
                _levelStructForGraphSync != null &&
                string.Equals(_levelStructForGraphSyncLevelId, graphLevelId, StringComparison.Ordinal))
            {
                graph = _levelStructForGraphSync;
                Logger.Debug(
                    "[NetMod][LevelSync] Using LevelStruct captured from _LevelStruct.get for graph sync level={LevelId}",
                    graphLevelId);
            }

            if (_netRole == NetRole.Host)
            {
                GameDataSync.SendLevelGraph(graphLevelId, root, graph, rng, _net);
                var activeUser = user ?? game?.user ?? dc.Main.Class.ME?.user;
                if (activeUser != null)
                {
                    var currentRune = GameDataSync.GetBossRuneInt(activeUser);
                    if (!GameDataSync.TryGetHostBossRune(out var lastSent) || lastSent != currentRune)
                        GameDataSync.SendBossRune(activeUser, _net);
                }
            }
            else if (_netRole == NetRole.Client)
            {
                // The host's graph is the authoritative description of the generated world. This
                // wait is the ONLY place the client can still receive it before committing to a
                // layout, so it is sized for real online conditions (host still generating, a
                // 1MB payload crossing a slow link) rather than for localhost. Waiting here shows
                // the normal loading screen; failing here silently produces a different map.
                const int graphSyncWaitMs = 25000;
                if (GameDataSync.TryApplyRemoteLevelGraph(graphLevelId, graph, rng, graphSyncWaitMs, out var remoteRoot, out var reason))
                {
                    Logger.Information("[NetMod][LevelSync] Applied remote level graph+rand for {LevelId}", graphLevelId);
                    if (remoteRoot != null)
                        root = remoteRoot;
                }
                else
                {
                    // Not a warning: the client is about to build a world the host does not have.
                    // Every downstream symptom (missing passages, exits that lead elsewhere, a
                    // teammate standing in a wall) originates here, so name it explicitly.
                    Logger.Error(
                        "[NetMod][LevelSync] WORLD DESYNC: host level graph for {LevelId} was not applied ({Reason}); " +
                        "this client is generating its own layout and will not match the host",
                        graphLevelId,
                        reason);
                    try
                    {
                        MultiplayerUI.PushSystemMessage(
                            LobbySession.Localize("Level failed to synchronize with the host. Return to the menu and rejoin."),
                            8.0,
                            1.0);
                    }
                    catch
                    {
                    }

                    // If the payload DID arrive but binding failed, ReceiveLevelGraph already
                    // queued an in-level authoritative reload and TryApplyRemoteLevelGraph keeps
                    // that payload cached for the retry. If no payload exists at all, there is no
                    // safe recovery path: leave rather than knowingly continue on a different map.
                    if (!GameDataSync.HasPendingRemoteLevelGraph(graphLevelId))
                        AbortLevelGeneration($"level graph unavailable: {graphLevelId} ({reason})");
                }
            }

            return root!;
        }


        private AnimManager Hook_AnimManager_play(Hook_AnimManager.orig_play orig, AnimManager self, dc.String plays, int? queueAnim, bool? g)
        {
            // Vanilla animation must always run even if optional network/ghost state is temporarily
            // invalid. Running the mod-side sync first allowed a managed/Hashlink read failure to
            // suppress the real animation and escape from one of the game's hottest hooks.
            var result = orig(self, plays, queueAnim, g);
            if (plays == null)
                return result;

            // This hook fires for EVERY animation of EVERY entity in the game (all mobs included).
            // Identity checks are cheap proxy reads; the dc.String -> managed string conversion and
            // the attack-name scan are not. Only pay them for the local hero's body/head managers.
            var meRef = me;
            if (meRef == null)
                return result;

            bool isHeroBody = false;
            bool isHeroHead = false;
            try
            {
                isHeroBody = meRef.spr?._animManager != null && ReferenceEquals(self, meRef.spr._animManager);
                isHeroHead = !isHeroBody &&
                             meRef.heroHead?.customHeadSpr?._animManager != null &&
                             ReferenceEquals(self, meRef.heroHead.customHeadSpr._animManager);
            }
            catch
            {
                return result;
            }

            if (!isHeroBody && !isHeroHead)
                return result;

            try
            {
                var play = plays.ToString();
                if (string.IsNullOrWhiteSpace(play))
                    return result;

                if (isHeroBody)
                {
                    var isAttackAnim = IsAttackAnim(play);
                    var allowVisualOnlyWeaponAnim =
                        isAttackAnim &&
                        (Stopwatch.GetTimestamp() <= _visualOnlyWeaponAnimUntilTicks ||
                         SeamlessCoop.Ghost.RemoteWeaponReplay.IsShieldPose(play)) &&
                        !SeamlessCoop.Ghost.KingWeaponSupport.IsUnsafeRemoteGhostAnimation(play);

                    if (!SeamlessCoop.Ghost.KingWeaponSupport.IsInKingContext &&
                        (!isAttackAnim || allowVisualOnlyWeaponAnim))
                    {
                        SendHeroAnim(play, queueAnim, g);
                    }
                }
                else
                {
                    SendHeadAnim(play);
                }
            }
            catch (Exception ex)
            {
                LogVisualSyncFailureOnce("animation", ex);
            }

            return result;
        }

        private void LogVisualSyncFailureOnce(string context, Exception ex)
        {
            if (_visualSyncFailureLogged)
                return;

            _visualSyncFailureLogged = true;
            Logger.Warning("[NetMod] Optional {Context} sync failed safely: {Message}", context, ex.Message);
        }

        private static string SafeTrace(Func<string?> fn)
        {
            try { return fn() ?? "<null>"; } catch { return "<error>"; }
        }


        // Memoized: hero anim names come from a small fixed vocabulary, but the 13 substring scans
        // ran on every single anim play of the hero (attack combos fire several per second).
        private static readonly Dictionary<string, bool> s_attackAnimCache = new(StringComparer.Ordinal);

        internal static bool IsAttackAnim(string anim)
        {
            if (string.IsNullOrWhiteSpace(anim)) return false;

            if (s_attackAnimCache.TryGetValue(anim, out var cached))
                return cached;

            var verdict = IsAttackAnimCore(anim);
            // Bounded: hero anim vocabulary is tiny; a clear-at-limit keeps a hostile/mismatched
            // string flood from growing the dictionary.
            if (s_attackAnimCache.Count >= 512)
                s_attackAnimCache.Clear();
            s_attackAnimCache[anim] = verdict;
            return verdict;
        }

        private static bool IsAttackAnimCore(string anim)
        {
            var a = anim.Trim();
            if (a.StartsWith("w_", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("attack", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("atk", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.IndexOf("shoot", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("charge", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("hold", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("bow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("crossbow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("xbow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("shield", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("block", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("parry", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("whip", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        public void hook_level_changed(Hook_Hero.orig_onLevelChanged orig, Hero self, Level oldLevel)
        {
            kingInitialized = false;
            if (IsMainLevelTransitionActive)
            {
                _medusaGeneration = 0;
                _medusaIntroSeen = _medusaActive = false;
            }
            _pendingBossCineApplyByLevel.Clear();
            _suppressBossCineEchoByLevel.Clear();
            _completedBossCineLevels.Clear();
            _appliedBossHeroTeleportLevels.Clear();
            _lastBossCineSentLevelId = null;
            _lastBossCineSentTick = 0;
            if (!_switchingSpectatorRoom)
                ResetFakeDeathState(unlockLocalHero: _localFakeDead || !IsMainLevelTransitionActive, sendNetworkUpState: false, clearRemoteDownedTracking: false, clearDownedAnnouncements: false);
            me = self;
            me._targetable = !_localFakeDead;
            if (IsMainLevelTransitionActive)
                Logger.Information("[LevelSync] entering native hero change");
            orig(self, oldLevel);
            if (IsMainLevelTransitionActive)
            {
                s_pendingMainLevelReady = true;
                Logger.Information("[LevelSync] hero attached, deferring co-op setup until the world is active");
                return;
            }
            CompleteHeroLevelChange();
        }

        private void CompleteHeroLevelChange()
        {
            var currentLevelId = GetCurrentLevelId();
            if (_netRole != NetRole.None && currentLevelId is { Length: > 0 } and not "Bank" &&
                me is { destroyed: false })
                RepairBankChallengeLocks(me);
            if (!string.IsNullOrWhiteSpace(currentLevelId))
                levelId = currentLevelId;
            Tools.GameTrace.Event("level", "onLevelChanged -> {LevelId} role={Role}", currentLevelId, _netRole);
            if (!string.IsNullOrWhiteSpace(currentLevelId))
                SendLevel(currentLevelId);
            // A mid-run joiner's first level is where the host-approved spawn applies.
            ArmJoinSpawnForCurrentLevel(currentLevelId);
            RefreshRoomContext(force: true);
            // Do not clear again after vanilla onLevelChanged: by this point the host may already
            // have sent the first valid bootstrap chunks for the new level. Generation fencing
            // rejects old-level traffic without deleting the new-level state.
            EnsureHeroVisibilityAfterRoomChange(me);
            var keepRemoteRenderGuardHeld = IsRemoteKingTransitionGuardArmed;
            if (!keepRemoteRenderGuardHeld)
            {
                if (_netRole != NetRole.None && IsRemoteKingTransitionActive)
                    DelayRemoteKingCreationAfterNativeRender();
                FinishRemoteKingLevelTransition();
            }
            if (_netRole == NetRole.None) return;
            EnsureHeroTeamMembership(me);
            var net = _net;
            var localId = net?.id ?? 0;
            _ghost = new GhostHero(localId, game!, me, Logger, this);
            _ghost.SetLabel(me, LobbySession.Username);
            _ghostOwnerHero = me;
            _ghostOwnerGame = game;
            _ghostBootstrapNet = net;
            if (!keepRemoteRenderGuardHeld)
            {
                for (int i = 0; i < clients.Length; i++)
                {
                    DisposeClientSlot(i, clearIdentity: false);
                    rLastX[i] = 0;
                    rLastY[i] = 0;
                    ResetGhostHeadRuntimeState(i);
                }

                MainThreadPump.EnqueueMainThreadCoalesced("ghost:receive-coords", ReceiveGhostCoords);
            }
            else
            {
                Logger.Information(
                    "[NetMod][RenderTransition] Hero.onLevelChanged kept remote shell quarantined until native Level.onActivation completed");
            }

            DrainRemoteCombatQueuesAfterLevelChange();
            MarkDiveNetGuardAfterSpawnOrRoomChange();



        }


        public void hook_hero_wakeup(Hook_Hero.orig_wakeup orig, Hero self, Level lvl, int cx, int cy)
        {
            me = self;
            me._targetable = true;
            Tools.GameTrace.Event("hero", "wakeup cell={CX},{CY} level={Level}", cx, cy, SafeTrace(() => lvl?.map?.id?.ToString()));

            orig(self, lvl, cx, cy);
            if (_netRole != NetRole.None) EnsureHeroTeamMembership(self);
            if (IsMainLevelTransitionActive)
            {
                s_pendingMainLevelReady = true;
                return;
            }
            EnsureHeroVisibilityAfterRoomChange(me);
            // Either entry point can be the joiner's first level; arming is one-shot, so whichever
            // runs first claims it.
            ArmJoinSpawnForCurrentLevel(GetCurrentLevelId());
            RefreshRoomContext(force: true);
            SendEquippedWeapons(self.inventory);
            MarkDiveNetGuardAfterSpawnOrRoomChange();
        }


        public void Hook_gameinit(Hook_Game.orig_init orig, dc.pr.Game self)
        {
            game = self;
            orig(self);
        }

        public void OnHeroInit()
        {
            var localGame = game ?? dc.pr.Game.Class.ME;
            var hero = localGame?.hero ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localGame != null && hero != null && IsHeroRuntimeReadyForCoop(localGame, hero))
            {
                me = hero;
                me._targetable = true;

            }

            LobbySession.MarkInRun();
            SharedProgress.StartPlaying(localGame?.user);

        }

        public void OnFrameUpdate(double dt)
        {
            if (!_ready) return;
            var hitchStart = RuntimeHitchWatch.Start();
            GameKeyboard.Tick();
            PumpSteamCallbacksForOverlay();
            MainThreadPump.ProcessMainThreadQueue();
            PlayPopupWindowGuard.Tick();
            CoopAssist.Tick();
            CheckRemoteKingRenderSafety("frame");
            LobbySession.TickMenu(dt);
            TickPartyDefeat();
            RunVotes.Tick();
            SteamConnect.Tick();
            SharedProgress.Tick();
            SharedDrops.Tick();
            RunResume.Tick();
            if (IsMainLevelTransitionActive || PartyDefeatActive)
            {
                _pendingShieldPose = null;
                _pendingLocalSwing = null;
                return;
            }
            FlushLocalSwing();
            FlushShieldPose();
            UpdateInteractionVisuals();
            DetectAndSendBossCine();
            ApplyReceivedBossHeroTeleport();
            ApplyReceivedBossCine();
            UpdateSpectatorMenu();
            EnforceBossIntroCineControlUnlock();
            TraceActiveCineTypeChange();

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if (RuntimeHitchWatch.Enabled && hitchMs >= RuntimeHitchWatch.ModFrameSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Logger,
                    "WorldSync.OnFrameUpdate",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"role={_netRole} ready={(_ready ? 1 : 0)} remoteDowned={_remoteDowned.Count} pendingDispose={_pendingClientDisposeTicks.Count}"));
            }
        }
        void IOnHeroUpdate.OnHeroUpdate(double dt)
        {
            if (PartyDefeatActive || IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked ||
                !TryGetReadyLocalHero(out _, out var localHero))
                return;

            me = localHero;
            var hitchStart = RuntimeHitchWatch.Start();
            var stepStart = RuntimeHitchWatch.Start();



            stepStart = RuntimeHitchWatch.Start();
            TryRecoverMissedFakeDeathFromLife();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.TryRecoverMissedFakeDeathFromLife", stepStart, null);

            if (_netRole == NetRole.None || _net == null)
                return;

            SeamlessCoop.Ghost.FatalFallRecovery.Tick(localHero);

            stepStart = RuntimeHitchWatch.Start();
            EnsureCoopRuntimeBootstrap();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.EnsureCoopRuntimeBootstrap", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            TrySendCurrentDiveSkillInfoSnapshot();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.TrySendCurrentDiveSkillInfoSnapshot", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            RefreshRoomContext(force: false);
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.RefreshRoomContext", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            PublishHostSpawnAnchor();
            TryApplyHostApprovedJoinSpawn();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.JoinSpawn", stepStart, null);

            if (!_localFakeDead)
            {
                stepStart = RuntimeHitchWatch.Start();
                SendHeroCoords();
                LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.SendHeroCoords", stepStart, null);
            }

            stepStart = RuntimeHitchWatch.Start();
            ReceiveGhostCoords();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.ReceiveGhostCoords", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            UpdateFakeDeathFlow(dt);
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.UpdateFakeDeathFlow", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            MaintainPostRevivePositionLock();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.MaintainPostRevivePositionLock", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            ReceiveGhostWeapons();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.ReceiveGhostWeapons", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            ReceiveGhostAttacks();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.ReceiveGhostAttacks", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            UpdateGhostWeapons();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.UpdateGhostWeapons", stepStart, null);

            stepStart = RuntimeHitchWatch.Start();
            UpdateGhostHeads();
            LogHeroUpdateStepIfSlow("WorldSync.OnHeroUpdate.UpdateGhostHeads", stepStart, null);

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if (RuntimeHitchWatch.Enabled && hitchMs >= RuntimeHitchWatch.ModHeroSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Logger,
                    "WorldSync.OnHeroUpdate",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"role={_netRole} localFakeDead={(_localFakeDead ? 1 : 0)} remoteDowned={_remoteDowned.Count} clients={clients.Length}"));
            }
        }

        private void LogHeroUpdateStepIfSlow(string key, long stepStart, string? details)
        {
            var stepMs = RuntimeHitchWatch.GetElapsedMilliseconds(stepStart);
            if (stepMs < RuntimeHitchWatch.ModHeroStepSlowThresholdMs)
                return;

            RuntimeHitchWatch.LogSlow(Logger, key, stepMs, details);
        }

        private bool Hook_Game_hasCinematic(Hook_Game.orig_hasCinematic orig, dc.pr.Game self)
        {
            if (IsModFakeDeathCine(self?.curCine))
                return false;

            return orig(self);
        }

        private bool Hook_Hero_canBeHitBy(Hook_Hero.orig_canBeHitBy orig, Hero self, dc.Entity by)
        {
            if (_netRole != NetRole.None && self != null)
            {
                try
                {
                    if (_net?.WaitingForBossScene == true && by is dc.en.mob.Boss) return false;
                    if (IsEntityDownedForCombat(self))
                        return false;
                    if (self.destroyed || self.life <= 0 || !self._targetable)
                        return false;
                }
                catch
                {
                    return false;
                }
            }

            return orig(self, by);
        }

        private static bool IsModFakeDeathCine(dc.GameCinematic? cine)
        {
            if (cine == null || cine.destroyed)
                return false;

            var type = cine.GetType();
            return type == typeof(DeadBase) || type == typeof(RemoteDownedCorpse);
        }

        internal void PrepareForContinueLaunch()
        {
            DisposeCoopGhostRuntime();
            // Continue keeps the live net session; discard old-world remote combat work
            // before the next load so stale dive/attack packets cannot replay into it.
            DrainRemoteCombatQueuesAfterLevelChange();
            ResetDoorMarkerState();
            FinishRemoteKingLevelTransition();
            s_remoteKingCreationBlockedUntilTicks = 0;
            s_subLevelRenderGuardArmed = false;
            try { _net?.ClearRemoteRoomMarkers(); } catch { }
            me = null!;
            game = null;
            kingInitialized = false;
            ResetHeroCosmeticSendCache();
            GameDataSync.ClearPendingBossRuneReloadState();
        }

        /// <summary>
        /// After Continue/LoadSave (and any path that clears <see cref="_ghost"/>), recreate the
        /// GhostHero factory and wait for remote coords to spawn a fresh GhostKing on the live level.
        /// </summary>
        private void EnsureCoopRuntimeBootstrap()
        {
            if (_netRole == NetRole.None)
                return;

            var net = _net;
            if (net == null || !TryGetReadyLocalHero(out var localGame, out var localHero))
                return;

            me = localHero;
            me._targetable = !_localFakeDead;
            game = localGame;

            if (_ghost != null &&
                (!SameRuntimeObject(_ghostOwnerHero, me) ||
                 !SameRuntimeObject(_ghostOwnerGame, localGame)))
            {
                DisposeCoopGhostRuntime();
            }

            if (_ghost == null)
            {
                _ghost = new GhostHero(net.id, localGame, me, Logger, this);
                _ghost.SetLabel(me, LobbySession.Username);
                _ghostOwnerHero = me;
                _ghostOwnerGame = localGame;
                _ghostBootstrapNet = null;
                ResetDoorMarkerState();
                FinishRemoteKingLevelTransition();
                s_remoteKingCreationBlockedUntilTicks = 0;
                try { net.ClearRemoteRoomMarkers(); } catch { }
                Logger.Information(
                    "[NetMod] Coop ghost runtime bootstrapped for continue/level hero={HeroUid} level={LevelId}",
                    me.__uid,
                    me._level?.map?.id?.ToString() ?? "?");
            }

            if (ReferenceEquals(_ghostBootstrapNet, net))
                return;

            _ghostBootstrapNet = net;
            EnsureHeroVisibilityAfterRoomChange(me);
            var currentLevelId = GetCurrentLevelId();
            if (!string.IsNullOrWhiteSpace(currentLevelId))
                SendLevel(currentLevelId);
            RefreshRoomContext(force: true);
            ResetLocalHeroPositionSendCache();
            SendHeroCoords();
            if (me.inventory != null)
                SendEquippedWeapons(me.inventory);
            if (net.IsHost)
                GameDataSync.SendBossRune(localGame.user, net);
            GameDataSync.SendCurrentHeroCosmetics(localGame.user, net);
            MarkDiveNetGuardAfterSpawnOrRoomChange();

            // Immediately rebuild remote kings from any already-buffered peer poses so Continue
            // does not wait for the next movement packet after a still-standing player loads in.
            try { ReceiveGhostCoords(); } catch { }
        }

        private bool TryGetReadyLocalHero(out dc.pr.Game localGame, out Hero localHero)
        {
            localGame = null!;
            localHero = null!;

            var candidateGame = game ?? dc.pr.Game.Class.ME;
            var candidateHero = candidateGame?.hero ?? ModCore.Modules.Game.Instance?.HeroInstance ?? me;
            if (candidateGame == null || candidateHero == null)
                return false;

            if (!IsHeroRuntimeReadyForCoop(candidateGame, candidateHero))
                return false;

            localGame = candidateGame;
            localHero = candidateHero;
            return true;
        }

        // A HashLink object can have more than one managed proxy after a GC.
        // Compare live objects directly, never a cached pointer from a past level.
        internal static bool SameRuntimeObject(HaxeProxyBase? left, HaxeProxyBase? right) =>
            left != null && right != null &&
            (ReferenceEquals(left, right) ||
             (left.HashlinkPointer != IntPtr.Zero && left.HashlinkPointer == right.HashlinkPointer));

        // During teardown a managed hero proxy can outlive its native cooldown.
        // Calling even cancelSkillControlLock then faults inside the game VM.
        internal static Hero? GetLiveLocalHero()
        {
            if (dc.pr.Game.Class.ME is not { destroyed: false, hero: { destroyed: false } hero } ||
                !SameRuntimeObject(me, hero) || hero.cd?.fastCheck == null)
                return null;
            return hero;
        }

        private static bool IsHeroRuntimeReadyForCoop(dc.pr.Game localGame, Hero hero, bool allowCinematic = false)
        {
            try
            {
                if (localGame == null || hero == null || hero.destroyed)
                    return false;

                if (localGame.user == null || localGame.data == null || localGame.controller == null)
                    return false;

                var gameHero = localGame.hero;
                if (gameHero != null && !SameRuntimeObject(gameHero, hero))
                    return false;

                var level = hero._level;
                if (level == null || level.map == null)
                    return false;

                if (level.game != null && !SameRuntimeObject(level.game, localGame))
                    return false;

                // A reload can reuse the map id before the old level is disposed.
                if (!SameRuntimeObject(localGame.curLevel, level))
                    return false;

                if (!HasHeroEntityRuntimeInitialized(hero))
                    return false;

                var cooldown = hero.cd;
                if (cooldown == null || cooldown.fastCheck == null)
                    return false;

                return localGame.curCine == null || allowCinematic;
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasHeroEntityRuntimeInitialized(Hero? hero)
        {
            try
            {
                return hero != null && hero.awake && hero.initDone;
            }
            catch
            {
                return false;
            }
        }

        internal static void ResetHeroCosmeticSendCache()
        {
            try
            {
                Instance?.ResetLocalSkinSendCache();
            }
            catch
            {
            }
        }

    }
}

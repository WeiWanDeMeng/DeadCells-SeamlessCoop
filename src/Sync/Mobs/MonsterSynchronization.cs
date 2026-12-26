using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using SeamlessCoop.Ghost;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.PortableCore;
using SeamlessCoop.Tools;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {

        private readonly WorldSync modEntry;
        private static bool s_eventReceiverInstalled;
        private static bool s_hooksInstalled;
        private static long s_lastFrameRecoveryLogTicks;

        private static readonly object Sync = new();
        private static readonly List<Mob> trackedMobs = new();
        private static readonly Dictionary<Mob, int> trackedMobIndices = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<int, Mob> IdToMob = new();
        private static readonly Dictionary<Mob, int> MobToId = new(ReferenceEqualityComparer.Instance);
        private sealed class MobSyncAlias
        {
            public int SyncId;
            public int Generation;
        }
        private static ConditionalWeakTable<Mob, MobSyncAlias> s_mobSyncAliases = new();
        /// <summary>
        /// Host NetId allocator. Starts at 1 so wire Index 0 stays a reserved "none/invalid" sentinel
        /// and cannot be reintroduced by ghost-echo / hit-fallback rebinds after the owning mob dies.
        /// </summary>
        private static int nextRuntimeSyncId = 1;

        private static readonly Dictionary<Mob, ClientMobState> clientMobTargets = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, Entity?> clientCachedAttackTargetByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, int> hostLastSentContactTargetUserIdByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, string> clientQueuedOldSkillMarkers = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, ClientMobHealth> clientMobHealth = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, MobBarPreview> clientBarPreviews = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<int, string> clientLastSentAffectPayloadBySyncId = new();
        private static readonly Dictionary<int, ClientDrawSentState> clientLastSentDrawStateBySyncId = new();
        private static readonly Dictionary<int, string> clientLastAppliedHostAffectPayloadBySyncId = new();
        private static readonly Dictionary<int, Mob> clientLastAppliedHostAffectMobBySyncId = new();
        private static readonly Dictionary<int, string> hostLastAppliedClientAffectPayloadBySyncId = new();
        // Affect payloads repeat heavily between state packets. Keep a small immutable-by-convention
        // cache; callers only enumerate the returned sets and never mutate them.
        private const int AffectPayloadParseCacheLimit = 256;
        private static readonly Dictionary<string, HashSet<int>> s_affectPayloadParseCache = new(StringComparer.Ordinal);
        private static readonly Queue<string> s_affectPayloadParseCacheOrder = new();
        // Affect ids that were actually created on the host from a client report. This prevents
        // a later client empty payload from pruning unrelated host/elite affects.
        private static readonly Dictionary<Mob, HashSet<int>> hostClientOwnedAffectIdsByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, string> clientLastAppliedAnimPayloadByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, (string Group, double Frame)> clientLastForcedBossAnimByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, double> clientLastAnimationApplyFrameByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, double> clientNetworkAttackStartFrame = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<string, ParsedAnimPayload> parsedAnimPayloadCache = new(StringComparer.Ordinal);
        private static readonly Dictionary<int, string> hostMobTypeBySyncId = new();
        private static readonly Dictionary<int, HashSet<int>> hostClientInterestUsersBySyncId = new();
        private static readonly Dictionary<int, HostMobSentState> hostLastSentMobStatesBySyncId = new();
        // Latest host simulation frame accepted for each client mob position. Steam move packets are
        // intentionally unreliable and may arrive out of order; older coordinates must never rewind
        // a mob after a newer state has already been applied. Guarded by Sync.
        private static readonly Dictionary<int, double> clientLastAcceptedHostPositionFrameBySyncId = new();
        private static double s_lastHostActiveReliableKeyframeFrame = -99999.0;
        private static int s_lastHostActiveReliableKeyframeToken;
        private static double s_lastHostBossReliableKeyframeFrame = -99999.0;
        private static int s_lastHostBossReliableKeyframeToken;
        private static double s_lastHostAuthoritativeFullResyncFrame = -99999.0;
        private static int s_lastHostAuthoritativeFullResyncToken;
        private static int s_hostAuthoritativeBootstrapResyncsRemaining;
        private static readonly List<Entity> hostDetectedTargets = new();
        private static readonly List<Entity> s_clientDetectedTargetsScratch = new();
        private static readonly List<Mob> s_batchMobsScratch = new();
        private static readonly List<NetNode.MobStateSnapshot> s_batchSnapshotsScratch = new();
        private static readonly List<PendingClientAffectApply> s_clientAffectAppliesScratch = new();
        private static readonly List<PendingHostStateApply> s_hostStateAppliesScratch = new();
        private static readonly List<PendingMobHitApply> s_pendingMobHitAppliesScratch = new();
        private static readonly List<ReplicaDeath<Mob>> s_pendingReplicaDeathsScratch = new();
        private static readonly List<NetNode.MobHit> s_mobHitMergeScratch = new();
        private static readonly Queue<(int Id, Mob Actor)> s_pendingSpawnHealth = new();
        private static readonly List<PendingClientBossAttack> clientPendingBossAttacks = new();
        private static readonly List<ResolvedClientBossAttack> s_resolvedClientBossAttacksScratch = new();
        private static readonly List<NetNode.MobDraw> s_drawsScratch = new();
        private static readonly List<NetNode.MobMoveSnapshot> s_moveSnapshotsScratch = new();
        private static readonly List<Mob> s_dieVictimsScratch = new();
        private static readonly HashSet<Mob> s_dieVictimDedupScratch = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<Mob> s_usedTrackedMobsScratch = new(ReferenceEqualityComparer.Instance);
        // Incoming state/move lines can be chunked and several snapshots for the same sync id
        // may accumulate before one main-thread consume. Walk newest-to-oldest and use this set
        // so stale snapshots cannot overwrite a newer authoritative state. Guarded by Sync.
        private static readonly HashSet<int> s_latestPacketSyncIdsScratch = new();

        // A host death is terminal for replication. Its local rewards still need
        // the native onDie callback, potentially through a different HL proxy.
        private static readonly Dictionary<int, ReplicaDeath<Mob>> s_pendingReplicaDeaths = new();

        // entitiesPostCreate can run for several maps while Game.curLevel and the
        // hero are still null. Build the registry then, but keep packets queued
        // until the game has actually attached the hero to the new map.
        private static long s_syncQuiescedUntilTicks;
        private static bool s_registryAwaitingActivation;

        internal static void QuiesceForLevelTransition()
        {
            s_registryAwaitingActivation = false;
            s_syncQuiescedUntilTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                + (long)(System.Diagnostics.Stopwatch.Frequency * 8.0);
            Log.Information("[MobSync] quiesced for level transition");
        }

        private static bool IsSyncQuiescedForTransition() =>
            s_registryAwaitingActivation || s_syncQuiescedUntilTicks != 0 ||
            WorldSync.IsRemoteKingTransitionActive || WorldSync.IsRemoteKingCreationBlocked;

        private static bool TryBeginActiveMobFrame()
        {
            if (WorldSync.IsRemoteKingTransitionActive || WorldSync.IsRemoteKingCreationBlocked ||
                currentLevel == null || !s_levelIdentityReady)
                return false;

            var game = Game.Class.ME;
            var level = game?.curLevel;
            var hero = game?.hero;
            if (game == null || level == null || hero == null || hero.destroyed || !WorldSync.SameRuntimeObject(hero._level, level) ||
                game.curCine is dc.cine.LevelTransition or dc.cine.ExitLevelStairs)
                return false;

            if (!s_registryAwaitingActivation && s_syncQuiescedUntilTicks == 0)
                return true;

            // An aborted exit can recover on the original live level. A slow
            // load must never reopen sync merely because eight seconds elapsed.
            if (!s_registryAwaitingActivation &&
                System.Diagnostics.Stopwatch.GetTimestamp() < s_syncQuiescedUntilTicks)
                return false;

            lock (Sync)
            {
                // Empty transition rooms can have multiple Level objects sharing
                // one identity. The hero and the active Level must still match.
                if (!DoesLevelMatchCurrentIdentityLocked(level))
                    return false;
                IndexFloorLayers(level);
                CaptureInitialSpawnsLocked();
                s_registryAwaitingActivation = false;
                s_syncQuiescedUntilTicks = 0;
            }
            Log.Information("[MobSync] resumed on active level={Level} generation={Generation}",
                GetLevelTraceIdSafe(level), s_levelIdentityGeneration);
            return true;
        }

        private static int suppressMobDieSendDepth;
        private static int suppressMobHitSendDepth;

        // Host-side rate limit for republishing authoritative state after an unresolvable client
        // hit (see RequestAuthoritativeHitReconcileLocked). Guarded by Sync.
        private static readonly Dictionary<int, long> s_lastHitReconcileTicksBySyncId = new();
        private const double HitReconcileMinIntervalSeconds = 1.0;

        private sealed class HostDeathTombstone
        {
            public int KillerSeat;
            public int WeaponStrike;
            public int SyncId;
            public int Generation;
            public double X;
            public double Y;
            public int Dir;
            public int MaxLife;
            public string Type = string.Empty;
            public string StatePayload = string.Empty;
            public double CreatedFrame;
            public double LastSentFrame = -99999.0;
            public int SendsRemaining;
        }

        private static readonly Dictionary<int, HostDeathTombstone> s_hostDeathTombstonesBySyncId = new();
        private static readonly List<HostDeathTombstone> s_hostDeathTombstoneScratch = new();
        private static readonly List<NetNode.MobStateSnapshot> s_hostDeathTombstoneStateScratch = new();
        private static readonly List<int> s_hostDeathTombstoneRemoveScratch = new();
        /// <summary>
        /// Client-side dormant tombstone: metadata-only memory of a host-owned sync id whose local
        /// replica was removed WITHOUT a host-confirmed death. Kept only on the client. When a later
        /// host packet (state/hit) misses every resolver, the tombstone lets the client recreate the
        /// replica from the host's own push data instead of silently dropping it forever. Never holds
        /// a Mob reference; never survives an authoritative MOBDIE, level reset, or generation change.
        /// </summary>
        private sealed class ClientMobTombstone
        {
            public int SyncId;
            public int Generation;
            public string Type = string.Empty;
            public double X;
            public double Y;
            public double CreatedFrame;
            public double LastSeenFrame;
            public double LastRecreateAttemptFrame = -99999.0;
            public int RecreateFailCount;
        }
        private static readonly Dictionary<int, ClientMobTombstone> s_clientMobTombstonesBySyncId = new();
        /// <summary>Phase 20.1 temporary focus id for the original Rampager regression. Remove after the audit.</summary>
        public const int ClientFocusDesyncSyncId = 43;
        private static int s_diagTombstoneLookups;
        private static int s_diagTombstoneHits;
        private static int s_diagResolveFails;
        private static int s_diagHitResolveFails;
        private static int s_diagMissingSyncPackets;
        private static long s_nextDiagPerfMs;
        private static long s_nextResolveFailDetailMs;

        private static Level? currentLevel;
        private static bool s_levelIdentityReady;
        private static int s_levelIdentityGeneration;
        private static int s_levelIdentityToken;
        private static WeakReference<Level>? s_lastResetLevelRef;
        private static string s_lastResetLevelId = string.Empty;
        private static int s_lastResetIdentityToken;
        private static int s_lastResetTrackedCount;
        private static WeakReference<Level>? s_lastCommittedLevelRef;
        private static string s_lastCommittedLevelId = string.Empty;
        private static int s_lastCommittedIdentityToken;
        private static int s_lastCommittedTrackedCount;
        private static string s_lastIgnoredDuplicateLevelId = string.Empty;
        private static int s_lastIgnoredDuplicateIdentityToken;
        private static string s_lastResetReason = string.Empty;
        private static int forceExactNemesisTargetDepth;
        private static int clientNetworkQueuedAttackDepth;
        private static Mob? clientNetworkQueuedAttackMob;
        private static int clientNetworkAttackReplayDepth;
        private static Mob? clientNetworkAttackReplayMob;
        private static readonly HashSet<Mob> clientActiveNetworkAttackMobs = new(ReferenceEqualityComparer.Instance);
        // Direct boss skill callbacks are allowed only while an attack packet or an accepted host
        // boss animation has opened this presentation lease. Guarded by Sync.
        private static readonly HashSet<Mob> clientBossSkillCallbackLeaseMobs = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<Mob> clientAiLockedMobs = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<Mob> clientPendingSuppressedBossDies = new(ReferenceEqualityComparer.Instance);
        // Prevent repeated typed tombstones from running a native
        // final boss onDie twice and duplicating rewards/cinematics. Guarded by Sync.
        private static readonly HashSet<Mob> clientCompletedAuthoritativeBossDeaths = new(ReferenceEqualityComparer.Instance);
        private static readonly MobLifecycleLedger s_clientMobLifecycle = new();
        // Local client lethal damage is suppressed until the host confirms death. Track that
        // suppression explicitly so Hook_Mob_applyAttackResult can report hit|0 instead of the
        // temporary life=1 recovery value.
        private static readonly HashSet<Mob> clientPendingSuppressedMobDies = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<int> clientAuthoritativeStateSeenSyncIds = new();
        private static readonly HashSet<Mob> s_validationSeenMobsScratch = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<int> s_validationSeenSyncIdsScratch = new();
        private static int authoritativeClientBossDieDepth;
        // Allows host-confirmed deaths to execute vanilla onDie on clients. Without this, the
        // generic client death guard also blocked authoritative non-boss/elite deaths, leaving
        // half-dead AI and 0-HP ghosts.
        private static int authoritativeClientMobDieDepth;
        private static int suppressClientAffectDirtyDepth;
        private const string MobSyncWorkerDisableEnv = "DCCM_MOB_SYNC_WORKER";
        private const string MobSyncAsyncInProcEnv = "DCCM_MOB_SYNC_ASYNC_INPROC";
        private static bool s_trackedMobValidationPending = true;
        private const string ExplicitEmptyStatePayloadMarker = "~";

        /// <summary>Per-type eligibility cache so IsSyncMob never allocates a string on the hot per-frame path.</summary>
        private static readonly ConcurrentDictionary<System.Type, bool> s_syncMobTypeCache = new();

        /// <summary>Thread-local reuse buffer for single-element string[] event arrays; avoids per-event GC allocation.</summary>
        [ThreadStatic]
        private static string[]? s_singleEventBuf;

        /// <summary>Thread-local reuse buffer for single-element MobEventUpdate[] arrays; avoids per-send GC allocation.</summary>
        [ThreadStatic]
        private static NetNode.MobEventUpdate[]? s_singleUpdateBuf;

        private static string[] SingleEvent(string ev)
        {
            var buf = s_singleEventBuf ??= new string[1];
            buf[0] = ev;
            return buf;
        }

        private static NetNode.MobEventUpdate[] SingleUpdate(NetNode.MobEventUpdate update)
        {
            var buf = s_singleUpdateBuf ??= new NetNode.MobEventUpdate[1];
            buf[0] = update;
            return buf;
        }

        private readonly struct PendingClientBossAttack
        {
            public readonly NetNode.MobAttack Attack;
            public readonly double ExpiresAtFrame;

            public PendingClientBossAttack(NetNode.MobAttack attack, double expiresAtFrame)
            {
                Attack = attack;
                ExpiresAtFrame = expiresAtFrame;
            }
        }

        private readonly struct ResolvedClientBossAttack
        {
            public readonly Mob Mob;
            public readonly NetNode.MobAttack Attack;

            public ResolvedClientBossAttack(Mob mob, NetNode.MobAttack attack)
            {
                Mob = mob;
                Attack = attack;
            }
        }

        private readonly struct ClientMobAttackIntent
        {
            public readonly string SkillId;
            public readonly bool RequiresTargetInArea;
            public readonly int? Data;
            public readonly int TargetUserId;
            public readonly int AttackDir;
            public int ReleaseSequence { get; init; }

            public ClientMobAttackIntent(string skillId, bool requiresTargetInArea, int? data, int targetUserId, int attackDir)
            {
                SkillId = skillId ?? string.Empty;
                RequiresTargetInArea = requiresTargetInArea;
                Data = data;
                TargetUserId = targetUserId;
                AttackDir = attackDir;
            }
        }

        private readonly struct ClientMobState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public NetNode.MobAnimation Animation { get; init; }
            public string AnimPayload => Animation.Payload ?? string.Empty;
            public string StatePayload { get; init; }
            public readonly double Time;
            public readonly double ReceivedFrame;
            public readonly double Dx;
            public readonly double Dy;
            public readonly bool ForcePositionSnap;
            public readonly bool ForceVerticalPositionSnap;

            public ClientMobState(
                double x,
                double y,
                int dir,
                NetNode.MobAnimation animation,
                string statePayload,
                double time = 0.0,
                double dx = 0.0,
                double dy = 0.0,
                double receivedFrame = 0.0,
                bool forcePositionSnap = false,
                bool forceVerticalPositionSnap = false)
            {
                X = x;
                Y = y;
                Dir = dir;
                Animation = animation;
                StatePayload = statePayload ?? string.Empty;
                Time = time;
                ReceivedFrame = receivedFrame;
                Dx = dx;
                Dy = dy;
                ForcePositionSnap = forcePositionSnap;
                ForceVerticalPositionSnap = forceVerticalPositionSnap;
            }
        }

        private readonly struct HostMobSentState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly string Type;
            public readonly string StatePayload;

            public HostMobSentState(double x, double y, int dir, int life, int maxLife, string animPayload, string type, string statePayload)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                Type = type ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingClientAffectApply
        {
            public readonly int SyncId;
            public readonly Mob Mob;
            public readonly string StatePayload;

            public PendingClientAffectApply(int syncId, Mob mob, string statePayload)
            {
                SyncId = syncId;
                Mob = mob;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingHostStateApply
        {
            public readonly int SyncId;
            public readonly Mob Mob;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly int Dir;
            public readonly string StatePayload;

            public PendingHostStateApply(int syncId, Mob mob, int life, int maxLife, int dir, string statePayload)
            {
                SyncId = syncId;
                Mob = mob;
                Life = life;
                MaxLife = maxLife;
                Dir = dir;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingMobHitApply
        {
            public NetNode.MobControl Control { get; init; }
            public readonly Mob Mob;
            public readonly int SourceUserId;
            public readonly int PreviousLife;
            public readonly int TargetLife;
            public readonly int TargetMaxLife;
            public readonly bool ForceDie;
            public readonly int SyncId;
            public readonly bool IsBoss;
            public readonly bool ReplaySpecialHit;
            public readonly double DamageHint;
            public bool GuardOnly { get; init; }
            public NetNode.ExecutionPerks Perks { get; init; }
            public NetNode.HitSource Source { get; init; }

            public PendingMobHitApply(Mob mob, int sourceUserId, int previousLife, int targetLife, int targetMaxLife, bool forceDie, int syncId, bool isBoss, bool replaySpecialHit, double damageHint)
            {
                Mob = mob;
                SourceUserId = sourceUserId;
                PreviousLife = previousLife;
                TargetLife = targetLife;
                TargetMaxLife = targetMaxLife;
                ForceDie = forceDie;
                SyncId = syncId;
                IsBoss = isBoss;
                ReplaySpecialHit = replaySpecialHit;
                DamageHint = double.IsFinite(damageHint) && damageHint > 0.0 ? damageHint : 0.0;
            }
        }

        private enum HostMobSyncPriority
        {
            Active,
            MidRange,
            Dormant
        }

        private readonly struct ClientDrawSentState
        {
            public readonly bool IsOutOfGame;
            public readonly bool IsOnScreen;

            public ClientDrawSentState(bool isOutOfGame, bool isOnScreen)
            {
                IsOutOfGame = isOutOfGame;
                IsOnScreen = isOnScreen;
            }
        }

        public MobsSynchronization(WorldSync entry)
        {
            modEntry = entry;
            if (!s_eventReceiverInstalled)
            {
                EventSystem.AddReceiver(this);
                s_eventReceiverInstalled = true;
            }
        }

        public static void ClearTrackingForLevelChange()
        {
            var trackedBeforeReset = 0;
            var levelId = string.Empty;
            lock (Sync)
            {
                trackedBeforeReset = trackedMobs.Count;
                levelId = GetLevelTraceIdSafe(currentLevel);
                ResetMobTrackingLocked("level_change_external");
            }
            try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
            MobSyncTrace.LogLevelReset("external", levelId, trackedBeforeReset);
        }

        public void OnAdvancedModuleInitializing(WorldSync entry)
        {
            if (s_hooksInstalled)
                return;

            s_hooksInstalled = true;
            entry.Logger.Information("\x1b[32m[[WorldSync.MobsSynchronization] Initializing MobsSynchronization...]\x1b[0m ");
            try
            {
                // Keep mob encoding in-process by default; worker process can increase overhead under heavy mob counts.
                Environment.SetEnvironmentVariable(MobSyncWorkerDisableEnv, "0");
                Environment.SetEnvironmentVariable(MobSyncAsyncInProcEnv, "0");
            }
            catch
            {
            }

            Hook_Level.entitiesPostCreate += Hook_Level_entitiesPostCreate;
            InstallShrineHooks();
            InstallPylonHooks();
            InstallWorldSummons();
            InstallHunterHooks();
            InstallEvolutionHooks();
            Hook_Level.registerEntity += Hook_Level_registerEntity;
            Hook_Level.unregisterEntity += Hook_Level_unregisterEntity;
            Hook_Level.onDispose += Hook_Level_onDispose;

            InstallBossAimHooks();
            InstallBossContact();
            InstallBossLevels();
            InstallTickEntrances();
            dc.en.deco.Hook_CollectorAddDoor.open += OpenCollectorAddDoor;
            Hook_Mob.updateThreat += OnThreatUpdated;
            Hook_Mob.setAttackTarget += Hook_Mob_setAttackTarget;
            Hook_Mob.setNemesisTarget += Hook_Mob_setNemesisTarget;
            Hook_Entity.updateCulling += UpdateFightingMobCulling;
            Hook_Mob.preUpdate += Hook_Mob_preUpdate;
            InstallSummonHooks();
            Hook_Mob.fixedUpdate += Hook_Mob_fixedupdate;
            Hook_Mob.postUpdate += Hook_Mob_postUpdate;
            Hook_Mob.applyAttackResult += Hook_Mob_applyAttackResult;
            InstallImpactHooks();
            InstallExecutionHooks();
            InstallAttackWarningHooks();
            InstallControlHooks();
            InstallBossOutros();
            dc.en.mob.Hook_S_Fly.tryToFlee += (orig, fly) =>
            {
                // A nearby fly can be in its native disposal frame during a group hit.
                if (fly.destroyed || fly.life <= 0 || fly.cd?.fastCheck == null ||
                    fly.flee == null || IsPendingReplicaDeath(fly)) return false;
                return orig(fly);
            };
            Hook_Mob.onDie += Hook_Mob_onDie;
            InstallRoomDeathHooks();
            Hook_Mob.contactAttack += Hook_Mob_contactAttack;
            Hook_Mob.onTouch += Hook_Mob_onTouch;
            Hook_Mob.queueAttack += Hook_Mob_queueAttack;
            Hook_OldMobSkill.update += (orig, skill) =>
            {
                if (CanTickAttack(skill, skill.owner)) orig(skill);
            };
            Hook_MobSkill.update += (orig, skill) =>
            {
                if (CanTickAttack(skill, skill.owner)) orig(skill);
            };
            Hook_MobSkill.prepare += (orig, skill, data) =>
                CanUseAttack(skill, skill.owner) && orig(skill, data);
            Hook_Skill.interrupt += (orig, skill) =>
            {
                if (skill is MobSkill && !CanUseAttack(skill, skill.owner))
                {
                    skill.resetCharge();
                    return;
                }
                orig(skill);
            };
            Hook_OldSkill.prepare += Hook_OldSkill_prepare;
            Hook_OldSkill.execute += Hook_OldSkill_execute;
            InstallCombatViewHooks();
            dc.en.mob.Hook_HauntedArmor.awake += BeginArmorWake;
            dc.en.mob.Hook_Golem.setAttackTarget += SetGolemTarget;
            dc.en.mob.Hook_Golem.initSkills += InstallGolemPull;
            dc.en.mob.Hook_JavelinSnake.initSkills += InstallJavelinSkills;
            dc.en.mob.Hook_JavelinSnake.postUpdate += TrackJavelinFlight;
            dc.en.mob.Hook_AnchorGuy.initSkills += InstallAnchorSkills;
            dc.en.mob.Hook_AnchorGuy.postUpdate += TrackAnchor;
            dc.en.mob.Hook_OrbLauncher.initSkills += InstallOrbLaunch;
            dc.en.mob.Hook_Blobby.initSkills += InstallBurrow;
            dc.tool.skill.mobSkill.Hook_TeleJump.updateJump += TrackJumpLanding;
            Hook_OldMobSkill.prepareOnOwnerTarget += Hook_OldMobSkill_prepareOnOwnerTarget;
            Hook_OldMobSkill.execute += Hook_OldMobSkill_execute;
            Hook_MobSkill.execute += Hook_MobSkill_execute;
            Hook_Entity.setAffectS += Hook_Entity_setAffectS_MobSync;
            Hook_Entity.addTimeToAffect += Hook_Entity_addTimeToAffect_MobSync;
            Hook_Entity.removeAffects += Hook_Entity_removeAffects_MobSync;
            Hook_Entity.removeAllAffects += Hook_Entity_removeAllAffects_MobSync;

            // Boss-specific adapters for state the generic mob/boss pipeline structurally cannot
            // carry (see BeholderArenaSync). Installed last and self-guarded, so a binding mismatch
            // for one boss cannot prevent the generic hooks above from being active.
            BeholderArenaSync.InstallHooks();
        }

        // Skills are children of Game, so they can still tick while a room is
        // hidden. Both mob skill implementations read owner.cd.fastCheck BEFORE
        // the base skill checks owner.destroyed. A despawn can leave life > 0.
        private static bool CanTickAttack(dc.libs.Process skill, Entity? owner)
        {
            if (skill.destroyed || owner == null || owner.destroyed)
            {
                // A later cinematic calls interruptSkills even for entries still
                // in the mob's list after Process.dispose cleared their callbacks.
                // Reset the wind-up without firing any of those callbacks.
                if (skill is OldMobSkill old) old.resetCharge();
                else if (skill is MobSkill current) current.resetCharge();
                skill.destroyed = true;
                return false;
            }
            // During initialization the cooldown may only become ready later.
            return owner.cd?.fastCheck != null && !(LobbySession._hostDisconnectCountdownActive && owner is Mob);
        }

        private static bool CanUseAttack(dc.libs.Process? skill, Entity? owner, Mob? expected = null) =>
            skill is { destroyed: false } && owner is { destroyed: false, cd.fastCheck: not null } &&
            !(LobbySession._hostDisconnectCountdownActive && owner is Mob) &&
            (expected == null || WorldSync.SameRuntimeObject(owner, expected));

        void IOnFrameUpdate.OnFrameUpdate(double dt)
        {
            try
            {
                OnFrameUpdateCore(dt);
            }
            catch (Exception ex)
            {
                // A malformed/stale packet or a weapon-specific Hashlink wrapper exception must not
                // escape the frame receiver and close the entire game. Preserve the mob registry,
                // discard only transient network work, and let the periodic host full-resync heal it.
                try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }

                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var minTicks = System.Diagnostics.Stopwatch.Frequency * 3L;
                if (s_lastFrameRecoveryLogTicks == 0 || now - s_lastFrameRecoveryLogTicks >= minTicks)
                {
                    s_lastFrameRecoveryLogTicks = now;
                    modEntry.Logger.Warning(ex, "[MobSync] frame exception contained; transient queues cleared for recovery");
                }
            }
        }

        private void OnFrameUpdateCore(double dt)
        {
            if (!MultiplayerSettingsStorage.EnableMobsSync)
            {
                lock (Sync)
                {
                    if (trackedMobs.Count > 0 || currentLevel != null)
                        ResetMobTrackingLocked("frame_update_sync_disabled");
                }
                return;
            }

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || !TryBeginActiveMobFrame())
                return;

            var generation = TryGetCurrentLevelIdentityToken(out var token) ? token : 0;
            var stage = WorldSync.Instance?.SyncServantEntrance(net.PendingServantStage(generation)) ?? 0;
            var medusa = WorldSync.Instance?.SyncMedusaEntrance(generation, net) ?? false;
            net.TickBossScene(generation, WorldSync.IsLocalBossIntroCineActive(), stage, medusa);

            if (IsHost(net))
            {
                UpdateRoomTargets();
                ApplyPendingSpawnHealth();
                // Clear stale player targets before processing and sending mob state.
                RunHostPlayerCombatStateRepairIfPending();

                var consumeStart = RuntimeHitchWatch.Start();
                RunHostIncomingFrameConsume(net);
                UpdatePylons(net, generation);
                var consumeMs = RuntimeHitchWatch.GetElapsedMilliseconds(consumeStart);
                if (consumeMs >= RuntimeHitchWatch.MobSyncConsumeSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.HostConsume", consumeMs, BuildRuntimeQueueDetails());

                // Must run before the dirty flush: vanilla culls enemies against the HOST's hero, so
                // this is the only thing that keeps a mob standing next to the second player awake
                // and able to acquire it. Anything it activates streams out on this same frame.
                RunHostRemotePlayerActivationPass(net);
                RunRemoteRooms();
                // Include spawns created by this frame's remote combat before
                // their first registry entry and HP snapshot leave the host.
                ApplyPendingSpawnHealth();

                var flushStart = RuntimeHitchWatch.Start();
                // Announce new NetIds before the first snapshots for those ids.
                FlushHostRemovals(net);
                FlushHostMobRegistry(net);
                FlushHostDirtyMobQueue(net);
                ScanHostBossPartDespawns(net);
                FlushHostPriorityResync(net);
                FlushHostDeathTombstoneResends(net);
                var flushMs = RuntimeHitchWatch.GetElapsedMilliseconds(flushStart);
                if (flushMs >= RuntimeHitchWatch.MobSyncFlushSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.HostFlush", flushMs, BuildRuntimeQueueDetails());

                MobSyncTrace.FlushPerformance("host");

                return;
            }

            if (IsClient(net))
            {
                var consumeStart = RuntimeHitchWatch.Start();
                RunClientIncomingFrameConsume(net);
                UpdatePylons(net, generation);
                FlushPendingClientAuthoritativeDeaths();
                var consumeMs = RuntimeHitchWatch.GetElapsedMilliseconds(consumeStart);
                if (consumeMs >= RuntimeHitchWatch.MobSyncConsumeSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.ClientConsume", consumeMs, BuildRuntimeQueueDetails());

                var flushStart = RuntimeHitchWatch.Start();
                FlushClientDirtyMobQueue(net);
                var flushMs = RuntimeHitchWatch.GetElapsedMilliseconds(flushStart);
                if (flushMs >= RuntimeHitchWatch.MobSyncFlushSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.ClientFlush", flushMs, BuildRuntimeQueueDetails());

                MobSyncTrace.FlushPerformance("client");
            }
        }

        private static bool IsHost(NetNode? net) => net != null && net.IsAlive && net.IsHost;
        private static bool IsClient(NetNode? net) => net != null && net.IsAlive && !net.IsHost;

        private static string GetLevelTraceIdSafe(Level? level)
        {
            if (level == null)
                return string.Empty;

            try
            {
                return level.map?.id?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int GetEntityCountSafe(Level? level)
        {
            try
            {
                return level?.entities?.length ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        private static string GetLevelRuntimeKey(Level? level)
        {
            if (level == null)
                return string.Empty;

            try
            {
                return RuntimeHelpers.GetHashCode(level).ToString("X8", CultureInfo.InvariantCulture);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool TryGetAuthoritativeGameplayLevel(out Level? level, out string source)
        {
            level = null;
            source = string.Empty;

            try
            {
                var localHero = WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                var heroLevel = localHero?._level;
                if (heroLevel != null)
                {
                    level = heroLevel;
                    source = "hero";
                    return true;
                }
            }
            catch
            {
            }

            try
            {
                var game = dc.pr.Game.Class.ME;
                var currentGameLevel = game?.curLevel;
                if (currentGameLevel != null)
                {
                    level = currentGameLevel;
                    source = "game";
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool DoesLevelMatchIdentity(Level? candidateLevel, int candidateIdentityToken, Level? authoritativeLevel)
        {
            if (candidateLevel == null || authoritativeLevel == null || candidateIdentityToken <= 0)
                return false;

            if (ReferenceEquals(candidateLevel, authoritativeLevel))
                return true;

            var candidateLevelId = GetLevelTraceIdSafe(candidateLevel);
            var authoritativeLevelId = GetLevelTraceIdSafe(authoritativeLevel);
            if (!string.IsNullOrEmpty(candidateLevelId) &&
                !string.IsNullOrEmpty(authoritativeLevelId) &&
                !string.Equals(candidateLevelId, authoritativeLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var authoritativeIdentityToken = ComputeLevelIdentityToken(authoritativeLevel);
            return authoritativeIdentityToken > 0 && authoritativeIdentityToken == candidateIdentityToken;
        }

        private static bool DoesStoredIdentityMatchLevel(string storedLevelId, int storedIdentityToken, Level? authoritativeLevel)
        {
            if (authoritativeLevel == null ||
                storedIdentityToken <= 0 ||
                string.IsNullOrEmpty(storedLevelId))
            {
                return false;
            }

            var authoritativeLevelId = GetLevelTraceIdSafe(authoritativeLevel);
            if (string.IsNullOrEmpty(authoritativeLevelId) ||
                !string.Equals(storedLevelId, authoritativeLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var authoritativeIdentityToken = ComputeLevelIdentityToken(authoritativeLevel);
            return authoritativeIdentityToken > 0 && authoritativeIdentityToken == storedIdentityToken;
        }

        private static bool TryGetTrackedWeakReferenceTargetLocked(WeakReference<Level>? reference, out Level? level)
        {
            level = null;
            return reference != null &&
                   reference.TryGetTarget(out level) &&
                   level != null;
        }

        private static string GetLastResetLevelRuntimeKeyLocked()
        {
            return TryGetTrackedWeakReferenceTargetLocked(s_lastResetLevelRef, out var level)
                ? GetLevelRuntimeKey(level)
                : string.Empty;
        }

        private static string GetLastCommittedLevelRuntimeKeyLocked()
        {
            return TryGetTrackedWeakReferenceTargetLocked(s_lastCommittedLevelRef, out var level)
                ? GetLevelRuntimeKey(level)
                : string.Empty;
        }

        private static void RememberCommittedRebuildLocked(Level? level, int identityToken, int trackedCount)
        {
            s_lastCommittedLevelRef = level == null ? null : new WeakReference<Level>(level);
            s_lastCommittedLevelId = GetLevelTraceIdSafe(level);
            s_lastCommittedIdentityToken = identityToken;
            s_lastCommittedTrackedCount = trackedCount;
            s_lastIgnoredDuplicateLevelId = string.Empty;
            s_lastIgnoredDuplicateIdentityToken = 0;
        }

        private static bool ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(Level? level, int candidateIdentityToken)
        {
            if (level == null ||
                candidateIdentityToken <= 0 ||
                !s_levelIdentityReady ||
                currentLevel == null ||
                trackedMobs.Count <= 0)
            {
                return false;
            }

            var candidateLevelId = GetLevelTraceIdSafe(level);
            if (string.IsNullOrEmpty(candidateLevelId))
                return false;

            var currentLevelId = GetLevelTraceIdSafe(currentLevel);
            if (!string.Equals(currentLevelId, candidateLevelId, StringComparison.Ordinal))
                return false;

            if (s_levelIdentityToken != candidateIdentityToken)
                return false;

            return s_lastCommittedIdentityToken == candidateIdentityToken &&
                   s_lastCommittedTrackedCount > 0 &&
                   string.Equals(s_lastCommittedLevelId, candidateLevelId, StringComparison.Ordinal);
        }

        private static bool TryIgnoreCommittedIdentityEntitiesPostCreate(Level? level)
        {
            var candidateIdentityToken = ComputeLevelIdentityToken(level);
            var levelId = GetLevelTraceIdSafe(level);
            var levelKey = GetLevelRuntimeKey(level);
            var entityCount = GetEntityCountSafe(level);
            var role = MobSyncNetRoleForTrace(LobbySession.NetRef);
            var trackedCurrent = 0;
            var currentLevelKey = string.Empty;
            var shouldLog = false;

            lock (Sync)
            {
                if (!ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(level, candidateIdentityToken))
                    return false;

                trackedCurrent = trackedMobs.Count;
                currentLevelKey = GetLevelRuntimeKey(currentLevel);
                shouldLog = s_lastIgnoredDuplicateIdentityToken != candidateIdentityToken ||
                            !string.Equals(s_lastIgnoredDuplicateLevelId, levelId, StringComparison.Ordinal);
                if (shouldLog)
                {
                    s_lastIgnoredDuplicateIdentityToken = candidateIdentityToken;
                    s_lastIgnoredDuplicateLevelId = levelId;
                }
            }

            if (shouldLog)
            {
                MobSyncTrace.LogEntitiesPostCreateDuplicateIgnored(
                    role,
                    levelId,
                    levelKey,
                    entityCount,
                    trackedCurrent,
                    candidateIdentityToken,
                    currentLevelKey);
            }

            return true;
        }

        private static bool TryGetCurrentLevelIdentityToken(out int identityToken)
        {
            lock (Sync)
            {
                return TryGetCurrentLevelIdentityTokenLocked(out identityToken);
            }
        }

        private static bool TryGetCurrentLevelIdentityTokenLocked(out int identityToken)
        {
            identityToken = s_levelIdentityToken;
            return s_levelIdentityReady &&
                   currentLevel != null &&
                   identityToken > 0;
        }

        private static bool IsPacketGenerationCurrentLocked(int packetGeneration)
        {
            return packetGeneration > 0 &&
                   TryGetCurrentLevelIdentityTokenLocked(out var currentGeneration) &&
                   packetGeneration == currentGeneration;
        }

        private static bool ShouldAcceptPacketGenerationLocked(int packetGeneration, ref int rejectedCount, ref int rejectedGeneration)
        {
            if (IsPacketGenerationCurrentLocked(packetGeneration))
                return true;

            rejectedCount++;
            if (rejectedGeneration == 0)
                rejectedGeneration = packetGeneration;
            return false;
        }

        private static void LogRejectedPacketGeneration(string context, int rejectedCount, int rejectedGeneration)
        {
            if (rejectedCount <= 0)
                return;

            int currentGeneration;
            lock (Sync)
            {
                currentGeneration = s_levelIdentityToken;
            }

            MobSyncTrace.LogPacketGenerationRejected(context, rejectedGeneration, currentGeneration, rejectedCount);
        }

        internal static int ComputeLevelIdentityToken(Level? level)
        {
            if (level == null)
                return 0;

            const uint offset = 2166136261;
            const uint prime = 16777619;
            var hash = offset;

            try
            {
                AppendStableHash(ref hash, level.map?.id?.ToString());
            }
            catch
            {
            }

            try
            {
                var mapSeed = level.map?.seed ?? 0.0;
                var seedBits = BitConverter.DoubleToInt64Bits(mapSeed);
                hash ^= (uint)(seedBits & uint.MaxValue);
                hash *= prime;
                hash ^= (uint)((seedBits >> 32) & uint.MaxValue);
                hash *= prime;
            }
            catch
            {
            }

            // A retry reuses the same map seed and NetIds. Fence delayed death,
            // attack and movement packets from the previous attempt as well.
            hash = unchecked((hash ^ (uint)(LobbySession.NetRef?.Attempt ?? 0)) * prime);
            var token = (int)(hash & 0x7fffffff);
            return token == 0 ? 1 : token;
        }

        private static void AppendStableHash(ref uint hash, string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            const uint prime = 16777619;
            for (int i = 0; i < value.Length; i++)
            {
                hash ^= value[i];
                hash *= prime;
            }
        }

        private static void Hook_Level_entitiesPostCreate(Hook_Level.orig_entitiesPostCreate orig, Level self)
        {
            var levelId = GetLevelTraceIdSafe(self);
            var levelKey = GetLevelRuntimeKey(self);
            var entityCount = GetEntityCountSafe(self);
            var net = LobbySession.NetRef;
            var role = MobSyncNetRoleForTrace(net);
            var trackedBefore = 0;
            var currentLevelKey = string.Empty;
            var currentIdentityToken = 0;
            var identityReady = false;
            var lastResetReason = string.Empty;
            var shouldSuppressEnteredLog = false;
            lock (Sync)
            {
                trackedBefore = trackedMobs.Count;
                currentLevelKey = GetLevelRuntimeKey(currentLevel);
                currentIdentityToken = s_levelIdentityToken;
                identityReady = s_levelIdentityReady;
                lastResetReason = s_lastResetReason;
                shouldSuppressEnteredLog = ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(
                    self,
                    ComputeLevelIdentityToken(self));
            }

            if (!shouldSuppressEnteredLog)
            {
                MobSyncTrace.LogEntitiesPostCreateHookEntered(
                    role,
                    levelId,
                    levelKey,
                    entityCount,
                    trackedBefore,
                    currentLevelKey,
                    identityReady,
                    currentIdentityToken,
                    lastResetReason);
            }

            orig(self);

            if (TryIgnoreCommittedIdentityEntitiesPostCreate(self))
            {
                lock (Sync) IndexedLayers.Remove(self);
                s_registryAwaitingActivation = true;
                return;
            }

            // Level disposal already clears the previous level's queues, and every mob packet is
            // fenced by the committed level-generation token. Clearing here used to discard the
            // first valid bootstrap chunks that arrived while a client was finishing level load.
            RebuildMobArray(self);

            // Use the final native baseline after difficulty and affixes are applied.
            ApplyHpMultiplierToTrackedMobs();
        }

        private static void Hook_Level_registerEntity(Hook_Level.orig_registerEntity orig, Level self, Entity clid)
        {
            orig(self, clid);

            // A removal and spawn in the same step can leave the count unchanged.
            if (SuspendedShots.TryGetValue(self, out var suspended))
                suspended.LastCount = -1;

            // Do not write an empty groupName into every vanilla entity. The current game build
            // can legitimately register sprites before their animation group is assigned. Only
            // validate the multiplayer-created KingSkin, and repair it through the animation API.
            if (clid is SeamlessCoop.Ghost.GhostBase.GhostKing registeredKing)
                WorldSync.EnsureGhostKingRenderSafe(registeredKing, "Level.registerEntity", detachForTransition: false);

            if (clid is not Mob mob)
                return;

            if (!IsSyncMob(mob))
                return;

            var registerSyncId = -1;
            var registerLocalIndex = -1;
            var shouldQueueInitialSync = false;
            var registerDeferred = false;

            lock (Sync)
            {
                if (!IsLevelIdentityReadyLocked(self))
                {
                    registerDeferred = true;
                }
                else
                {
                    if (FindTrackedMobIndexLocked(mob) >= 0)
                        return;

                    if (!TryGetMobSyncId(mob, out registerSyncId))
                    {
                        // A sublevel shares the main generation, so its post-create
                        // hook does not rebuild the registry. Retain native enemies
                        // for their own room's MOBREG instead of creating duplicates.
                        if (self.isSubLevel && IsClient(LobbySession.NetRef))
                            AddTrackedMobLocked(mob);
                        return;
                    }

                    registerLocalIndex = AddTrackedMobLocked(mob);
                    shouldQueueInitialSync = registerLocalIndex >= 0;
                }
            }

            if (registerDeferred)
            {
                MobSyncTrace.LogDeferredMobRegistration(
                    LobbySession.NetRef?.IsHost == true ? "host" : (LobbySession.NetRef?.IsAlive == true ? "client" : "none"),
                    GetLevelTraceIdSafe(self),
                    BuildMobStateTypeSignature(mob));
                return;
            }

            var regNet = LobbySession.NetRef;
            var regRole = regNet == null || !regNet.IsAlive ? "none" : (regNet.IsHost ? "host" : "client");
            if (registerLocalIndex >= 0)
                MobSyncTrace.LogRegisterTracked(regRole, registerSyncId, registerLocalIndex, BuildMobStateTypeSignature(mob));

            if (shouldQueueInitialSync)
            {
                MobSyncTrace.LogMobSpawnRegistered(regRole, registerSyncId, BuildMobStateTypeSignature(mob));
                QueueInitialMobSync(mob);
            }
        }

        private static void Hook_Level_unregisterEntity(Hook_Level.orig_unregisterEntity orig, Level self, Entity clid)
        {
            var mob = clid as Mob;
            if (mob != null)
            {
                lock (Sync)
                {
                    if (ShouldRetainMobSyncIdOnTemporaryUnregisterLocked(self, mob))
                    {
                        if (MobToId.TryGetValue(mob, out var retainedSyncId))
                            LogFocusSyncLifecycleLocked(retainedSyncId, "UNREGISTER_RETAINED", "temporary_unregister");
                        DetachTrackedMobForTemporaryUnregisterLocked(mob);
                    }
                    else
                    {
                        // The full removal path wipes MobToId/IdToMob. Capture the sync id and, when
                        // the removal is NOT a host-confirmed death, remember it as a dormant
                        // client tombstone so a later host state/hit can still recreate the replica.
                        if (!MobToId.ContainsKey(mob))
                            LogFocusUnregisterWithoutMappingLocked(mob);
                        RemoveTrackedMobLocked(mob, "unregister_entity");
                    }
                }
            }

            orig(self, clid);
        }

        private static void Hook_Level_onDispose(Hook_Level.orig_onDispose orig, Level self)
        {
            CastleRooms.RemoveAll(fight => WorldSync.SameRuntimeObject(fight.Level, self));
            // Supplemental levels are disposed independently. They must not
            // clear the active registry or discard a newer map's first packets.
            var trackedBeforeReset = 0;
            var reset = false;
            lock (Sync)
            {
                if (WorldSync.SameRuntimeObject(currentLevel, self) ||
                    (currentLevel != null && WorldSync.SameRuntimeObject(WorldSync.me?._level, self) &&
                     DoesLevelMatchCurrentIdentityLocked(self)))
                {
                    trackedBeforeReset = trackedMobs.Count;
                    ResetMobTrackingLocked("level_dispose_before_orig");
                    reset = true;
                }
            }
            if (reset)
            {
                try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
                MobSyncTrace.LogLevelReset("dispose", GetLevelTraceIdSafe(self), trackedBeforeReset);
            }
            // Homunculus.dispose writes hero.controller.manualLock with no null check. Heal and
            // pre-dispose Homunculi before the native Level.onDispose → runEntitiesGC path.
            try { WorldSync.PrepareLevelProcessTeardown(self, "level_dispose_before"); } catch { }

            orig(self);

            lock (Sync)
            {
                if (WorldSync.SameRuntimeObject(currentLevel, self))
                    ResetMobTrackingLocked("level_dispose_after_orig");
            }
        }

        private void Hook_Mob_preUpdate(Hook_Mob.orig_preUpdate orig, Mob self)
        {
            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            var isClient = IsClient(net);
            
            if (!isHost && !isClient)
            {
                lock (Sync)
                {
                    if ((trackedMobs.Count > 0 || currentLevel != null) && !RunResume.SavingDepartingClient(net))
                        ResetMobTrackingLocked("pre_update_net_unavailable");
                }
                orig(self);
                return;
            }

            if (isClient && IsPendingReplicaDeath(self))
            {
                // Native preUpdate maintains visibility and wakes dormant actors.
                orig(self);
                return;
            }
            if (isHost && net!.WaitingForBossScene && self is (dc.en.mob.Boss { ready: true } or dc.en.mob.AmazonBase) &&
                !self.destroyed && self.life > 0 && !OwnsOutro(self) && !WorldSync.IsLocalBossIntroCineActive())
                self.lockAiS(0.12);
            if (isClient && net!.HasRemote && DiscardLocalSummon(self))
                return;
            var isSyncMob = IsSyncMob(self);
            if (isClient && isSyncMob)
            {
                Mob actor;
                lock (Sync) actor = ClientReplicaLocked(self);
                EnsureMobTracked(actor);
                if (actor is dc.en.mob.Boss replica) AdvanceReplicaLevel(replica);
                UpdateClientMobAiAuthority(actor);
            }
            else if (isHost && isSyncMob)
            {
                EnsureMobTracked(self);
                TryApplyHostClientVisibilityInterest(self);
            }

            orig(self);

            // Reconcile player focus after native preparation and again after updateThreat.
            if (isHost && isSyncMob)
                TryAssignHostAttackTarget(self);

        }

        private void Hook_Mob_fixedupdate(Hook_Mob.orig_fixedUpdate orig, Mob self)
        {
            if (self.destroyed || self.cd?.fastCheck == null) return;
            var net = LobbySession.NetRef;
            if (IsClient(net) && IsSyncMob(self))
            {
                if (IsPendingReplicaDeath(self)) return;
                RunEnemyFixedUpdate(orig, self);
                ApplyInterpolatedState(self);
                return;
            }

            RunEnemyFixedUpdate(orig, self);
            if (self is dc.en.mob.AmazonBase && _servantUpdate.Actor is { } sister &&
                WorldSync.SameRuntimeObject(sister, self))
                _servantUpdate.AfterAi = true;
        }

        private void Hook_Mob_postUpdate(Hook_Mob.orig_postUpdate orig, Mob self)
        {
            if (self.destroyed || self.cd?.fastCheck == null) return;
            var net = LobbySession.NetRef;
            var isHost = IsHost(net);

            // Entity.postUpdate draws with the bar's cached maximum, even on frames
            // with no HP change. A late or rebuilt bar must not await the next hit.
            if ((isHost || IsClient(net)) && self.lifeBar is { } bar &&
                self.maxLife is > 0 and var maximum && bar.max != maximum)
                bar.max = maximum;

            // Set the replica's facing before the native sprite update. A
            // late change used to leave the spikes on the opposite side.
            var satyr = self as dc.en.mob.SpikedSatyr;
            bool trackFacing = satyr != null && net is { IsAlive: true, HasRemote: true } && IsSyncMob(self);
            if (trackFacing && !isHost && !IsPendingReplicaDeath(self))
                ApplyClientAnimationStateBeforeUpdate(self);
            orig(self);
            if (trackFacing) RecordSatyrView(satyr!);
            if (!self.destroyed && BossVisuals.TryGetValue(self, out var visuals))
                visuals.Update(self, IsClient(net) && self.life > 0 && !OwnsOutro(self));

            if (!isHost)
            {
                if (IsClient(net) && IsSyncMob(self))
                {
                    if (IsPendingReplicaDeath(self))
                        return;

                    lock (Sync) self = ClientReplicaLocked(self);
                    if (self is dc.en.mob.AnchorGuy or dc.en.mob.OrbLauncher or dc.en.mob.AxeThrower or
                        dc.en.mob.Spiker or dc.en.mob.U28_VacuumCleaner or dc.en.mob.Earthquaker or dc.en.mob.Stomper)
                        ReplayWeaponOnWake(self);
                    if (self is dc.en.mob.boss.Collector or dc.en.mob.Spiker or dc.en.mob.U28_VacuumCleaner)
                        UpdateSpikeWarning(self);
                    DrawPendingHit(self);
                    ObserveClientMobForDirtyQueue(self);
                    if (!trackFacing) ApplyClientAnimationStateBeforeUpdate(self);
                    if (IsClientNetworkAttackActive(self))
                        TryRepairClientMobAttackTarget(self);
                }

                return;
            }

            if (IsSyncMob(self))
            {
                ObserveHostContact(self);
                if (self.elite) KeepEliteGuardInside(self);
                if (self is dc.en.mob.boss.Beholder eye && BeholderArenaSync.ObserveVulnerability(eye))
                    ForceEnemyState(eye);
                // The host is the authoritative vanilla simulation. Observe what vanilla produced,
                // but never unlock/wake/move the mob merely because a network watchdog thinks it is
                // stationary. That kind of recovery can corrupt legitimate elite/teleport/skill
                // phases and makes enemy behavior depend on synchronization timing.
                ObserveHostMobForDirtyQueue(self);
            }
        }

        private static string MobSyncNetRoleForTrace(NetNode? net) =>
            net == null || !net.IsAlive ? "none" : (net.IsHost ? "host" : "client");

        private static double ReadAttackIntentDamage(AttackData? attack)
        {
            if (attack == null)
                return 0.0;

            try
            {
                // baseDmg is Haxe Dynamic on the proxy; bind it statically before converting.
                object? rawBaseDmg = attack.baseDmg;
                if (TryConvertAttackDamageScalar(rawBaseDmg, out var baseDmg))
                    return baseDmg;
            }
            catch
            {
            }

            // Dots, environmental relays and a few scripted sources build the attack without a
            // baseDmg. rawFinalDmg is the rolled attacker-side figure; unlike inflictedDmg it is not
            // the post-mitigation result, but it is computed with the target known, so treat it only
            // as an approximation used to keep the hit alive instead of reporting "no damage".
            try
            {
                if (TryConvertAttackDamageScalar(attack.rawFinalDmg, out var rawFinalDmg))
                    return rawFinalDmg;
            }
            catch
            {
            }

            return 0.0;
        }

        private static bool TryConvertAttackDamageScalar(object? raw, out double value)
        {
            value = 0.0;
            if (raw == null)
                return false;

            try
            {
                value = System.Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return false;
            }

            if (!double.IsFinite(value) || value <= 0.0)
            {
                value = 0.0;
                return false;
            }

            return true;
        }

        private static double EstimateClientAttackDamageHint(double attackIntentDamage, int previousLife, int reportedLife, bool suppressedLethal)
        {
            // The attack's own construction input is the authoritative intent: it does not depend on
            // what this replica happened to absorb, so it stays correct even while the host stream is
            // continuously rewriting local HP. Preferring it over the observed delta is what stops a
            // client hit from being reported as "no damage" and dropped by the host.
            //
            // No upper bound is applied here on purpose. Clamping against this replica's HP would
            // put the client's own (frequently stale) life back into a value whose whole point is to
            // be independent of it, and would silently under-report every hit landed while the
            // replica showed less HP than the host. The sanity bound belongs on the authority:
            // TryReplayIncomingSpecialHitReaction already clamps against the host mob's real life.
            if (attackIntentDamage > 0.0)
                return System.Math.Max(1.0, attackIntentDamage);

            // Last resort for attacks that expose no readable input. A local delta has already passed
            // through this replica's mitigation, so it is a lower bound on the real intent, never the
            // truth - the host still resolves it natively against its own mob.
            var observedDelta = System.Math.Max(0, previousLife - reportedLife);
            if (suppressedLethal && previousLife > 0)
                observedDelta = System.Math.Max(observedDelta, previousLife);

            return observedDelta > 0 ? observedDelta : 0.0;
        }

        private static bool IsDamageFromLocalPlayer(AttackData attack)
        {
            if (attack == null)
                return false;

            var localHero = (Entity?)(WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance);
            var gameHero = (Entity?)ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero == null && gameHero == null)
                return false;

            try
            {
                var source = attack.source;
                if (IsLocalPlayerDamageSource(source, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                var carrier = attack.carrier;
                if (IsLocalPlayerDamageSource(carrier, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                var sourceWeapon = attack.sourceWeapon;
                if (sourceWeapon == null)
                    return false;

                var owner = (Entity?)sourceWeapon.owner;
                if (IsLocalPlayerDamageSource(owner, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                InventItem sourceItem;
                try
                {
                    sourceItem = attack.sourceItem;
                }
                catch
                {
                    sourceItem = null!;
                }

                if (sourceItem != null &&
                    KingWeaponSupport.TryGetSourceByItem(sourceItem, out var kingSkin) &&
                    kingSkin != null &&
                    !IsKnownRemoteClientEntity(kingSkin))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        // The native attack source for a bite, a familiar's projectile or a
        // grenade worm can be the companion itself. Enemy escorts also count
        // as sidekicks, so never attribute a hit by isSideKick() or team alone.
        private static bool IsCompanion(Entity? source) =>
            source is dc.en.Pet or dc.en.pet.PetMob or dc.en.pet.AdeleScytheGhost or
                dc.en.mob.S_HeroWorm or dc.en.mob.S_HeroChicken or dc.en.mob.Decoy;

        // Grenades and deployed traps can be the source themselves, with
        // neither a weapon nor a hero carrier. Never infer ownership from
        // a generic grenade: enemy projectiles share that base class.
        private static bool IsPlayerDevice(Entity? source) =>
            source is dc.en.gr.GrenadeSkill or dc.en.Active or dc.en.CaltropBase;

        private static bool IsLocalPlayerDamageSource(Entity? source, Entity? localHero, Entity? gameHero)
        {
            if (source == null)
                return false;

            if (IsCompanion(source) || IsPlayerDevice(source))
                return (source is dc.en.CaltropBase trap ? trap.hero : source.parent) is Hero { destroyed: false } owner &&
                       (WorldSync.SameRuntimeObject(owner, localHero) || WorldSync.SameRuntimeObject(owner, gameHero)) &&
                       WorldSync.SameRuntimeObject(source._level, owner._level);

            if (localHero != null && IsSameEntityForDamage(source, localHero))
                return true;

            if (gameHero != null && IsSameEntityForDamage(source, gameHero))
                return true;

            try
            {
                if ((source is Hero || source is KingSkin) && !IsKnownRemoteClientEntity(source))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static bool IsKnownRemoteClientEntity(Entity? source)
        {
            if (source == null)
                return false;

            for (int i = 0; i < WorldSync.clients.Length; i++)
            {
                var client = WorldSync.clients[i];
                if (client != null && IsSameEntityForDamage(source, client))
                    return true;
            }

            return false;
        }

        private static bool IsSameEntityForDamage(Entity? left, Entity? right)
        {
            if (left == null || right == null)
                return false;

            if (ReferenceEquals(left, right))
                return true;

            try
            {
                var leftUid = left.__uid;
                var rightUid = right.__uid;
                if (leftUid > 0 && rightUid > 0 && leftUid == rightUid)
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static string BuildRuntimeQueueDetails()
        {
            lock (Sync)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"tracked={trackedMobs.Count} hostDirty={hostDirtyMobQueue.Count}/{hostDirtyFlagsBySyncId.Count} clientDirty={clientDirtyMobQueue.Count}/{clientDirtyFlagsBySyncId.Count} moves={s_moveSnapshotsScratch.Count} states={s_batchSnapshotsScratch.Count}");
            }
        }

        /// <summary>
        /// Diagnostic snapshot of local mobsync state for the game-control API and for comparing
        /// the two players' views after a session (sync-health diff). Event-driven only; iterates
        /// tracked mobs under Sync so it must not be called per frame.
        /// </summary>
        internal static object? BuildSyncHealthSnapshot()
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return null;

            var entries = new List<object>();
            lock (Sync)
            {
                for (var i = 0; i < trackedMobs.Count && entries.Count < 512; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob == null)
                        continue;

                    var syncId = MobToId.TryGetValue(mob, out var id) ? id : -1;
                    int life = 0, maxLife = 0;
                    double x = 0, y = 0;
                    var destroyed = false;
                    try
                    {
                        life = mob.life;
                        maxLife = mob.maxLife;
                        x = GetWorldX(mob);
                        y = GetWorldY(mob);
                        destroyed = mob.destroyed;
                    }
                    catch
                    {
                    }

                    string typeName;
                    try { typeName = mob.GetType().Name; } catch { typeName = "?"; }

                    entries.Add(new
                    {
                        syncId,
                        type = typeName,
                        x = System.Math.Round(x, 1),
                        y = System.Math.Round(y, 1),
                        life,
                        maxLife,
                        destroyed,
                        boss = Bosses.BossSyncHelpers.IsBossMob(mob),
                        aiLocked = clientAiLockedMobs.Contains(mob),
                        attacking = clientActiveNetworkAttackMobs.Contains(mob),
                    });
                }

                return new
                {
                    ok = true,
                    role = net.IsHost ? "host" : "client",
                    generation = s_levelIdentityToken,
                    trackedCount = trackedMobs.Count,
                    nextSyncId = nextRuntimeSyncId,
                    hostDirtyQueue = hostDirtyMobQueue.Count,
                    clientDirtyQueue = clientDirtyMobQueue.Count,
                    hostTombstones = s_hostDeathTombstonesBySyncId.Count,
                    clientTombstones = s_clientMobTombstonesBySyncId.Count,
                    pendingBossAttacks = clientPendingBossAttacks.Count,
                    poisonedSkillReplays = s_poisonedOldSkillReplays.Count,
                    diagResolveFails = s_diagResolveFails,
                    diagHitResolveFails = s_diagHitResolveFails,
                    diagMissingSyncPackets = s_diagMissingSyncPackets,
                    quiesced = IsSyncQuiescedForTransition(),
                    mobs = entries,
                };
            }
        }

        /// <summary>
        /// Kills a mob through the normal host-authoritative pipeline: native kill() on the host
        /// (Hook_Mob_onDie then emits the reliable MOBDIE + tombstone), or a lethal hit report on
        /// the client (host applies damage, confirms the death, client applies it back). Returns
        /// false when the mob cannot be killed in the current role/state.
        /// </summary>
        /// <summary>Diagnostics accessor for the game-control API: the mob's bound NetId, or 0/-1.</summary>
        internal static int ApiTryGetSyncId(Mob mob)
        {
            if (mob == null)
                return 0;
            try
            {
                lock (Sync)
                    return MobToId.TryGetValue(mob, out var id) ? id : 0;
            }
            catch
            {
                return 0;
            }
        }

        internal static bool TryApiKillMob(Mob mob)
        {
            if (mob == null)
                return false;

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return false;

            try
            {
                if (mob.destroyed || mob.life <= 0)
                    return false;

                if (IsHost(net))
                {
                    mob.kill();
                    Tools.GameTrace.Event("control", "api kill (host) type={Type}", mob.GetType().Name);
                    return true;
                }

                // Client: report a lethal hit through the authoritative MOBEVENT hit path — the
                // same channel a real client kill uses (hit|life|damageHint with damageHint sized
                // to finish the mob).
                if (!IsClient(net))
                    return false;

                if (!TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                    return false;
                if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                    return false;

                int life;
                int maxLife;
                try
                {
                    life = mob.life;
                    maxLife = mob.maxLife;
                }
                catch
                {
                    return false;
                }

                var damageHint = System.Math.Max(1.0, maxLife > 0 ? maxLife : life) * 4.0;
                var x = GetWorldX(mob);
                var y = GetWorldY(mob);
                var mobType = BuildMobStateTypeSignature(mob);
                var hitEvent = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"hit|0|{damageHint:R}");
                var update = new NetNode.MobEventUpdate(syncId, x, y, 0, SingleEvent(hitEvent), mobType, identityToken);
                net.SendMobEvents(SingleUpdate(update));
                Tools.GameTrace.Event("control", "api kill (client hit-report) syncId={SyncId} type={Type}", syncId, mob.GetType().Name);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyPendingSpawnHealth()
        {
            // Runtime spawns can acquire an ID through visibility or preUpdate without
            // registerEntity ever seeing an initialized Mob. Apply health scaling outside
            // the registry lock, before applying remote damage or publishing health.
            while (true)
            {
                Mob mob;
                lock (Sync)
                {
                    if (!s_pendingSpawnHealth.TryDequeue(out var spawn))
                        return;
                    mob = spawn.Actor;
                    if (!IdToMob.TryGetValue(spawn.Id, out var current) || !ReferenceEquals(mob, current))
                        continue;
                }

                if (mob.destroyed || mob.life <= 0 || mob.maxLife <= 0)
                    continue;

                BossHpScaling.ScaleForMultiplayer(mob);
                QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            }
        }

        private static void ApplyHpMultiplierToTrackedMobs()
        {
            if (!MultiplayerSettingsStorage.EnableMobsSync)
                return;

            try
            {
                List<Mob> snapshot;
                lock (Sync)
                {
                    if (trackedMobs.Count == 0)
                        return;
                    snapshot = new List<Mob>(trackedMobs);
                }

                for (var i = 0; i < snapshot.Count; i++)
                {
                    try
                    {
                        BossHpScaling.ScaleForMultiplayer(snapshot[i]);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

    }
}

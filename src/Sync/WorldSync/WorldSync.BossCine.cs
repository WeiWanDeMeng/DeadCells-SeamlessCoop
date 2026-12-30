using System.Diagnostics;
using dc.en;
using dc.en.inter;
using dc.pr;
using ModCore.Utilities;
using dc;
using HaxeProxy.Runtime;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using dc.en.mob.boss;
using SeamlessCoop.Core.Constants;
using ServantStage = SeamlessCoop.Mobs.MobsSynchronization.ServantStage;

namespace SeamlessCoop
{
    public partial class WorldSync
    {
        private static string? PersonalIntroMarker(string level) => level switch
        {
            "Throne" => "roomKingsHand",
            "Observatory" => "roomCollectorBoss",
            "QueenArena" => "roomQueen",
            "DookuArena" => "roomDooku",
            _ => null
        };

        private static bool IsPersonalIntro(string level, string? trigger) =>
            PersonalIntroMarker(level) is { } id &&
            (trigger == id || (level == "Throne" && trigger == "roomKingsHandAsKing"));

        private static HiddenTrigger? LocalIntroMarker(Level level, Hero hero)
        {
            if (PersonalIntroMarker(level.map.id.ToString()) is not { } id) return null;
            if (id == "roomKingsHand" && StoryView.AsKing(hero)) id = "roomKingsHandAsKing";
            // Some arenas only register the trigger in the level's entity list.
            var markers = EntityBucket(level, HiddenTrigger.Class.__eclids) ?? level.entities;
            if (markers == null) return null;
            for (int i = 0; i < markers.length; i++)
                if (markers.getDyn(i) is HiddenTrigger { destroyed: false } marker &&
                    marker.genericEventId?.ToString() == id) return marker;
            return null;
        }

        private static void StageIntro(Hero hero, HiddenTrigger marker)
        {
            hero.cancelVelocities();
            hero.setPosCase(marker.cx, marker.cy, marker.xr, marker.yr);
            hero.dir = 1;
        }

        // The ordinary and King scripts expect two different starting points.
        // Crossing either marker starts exactly one native script per player.
        private static bool StartThroneIntro(Hero hero, Hook_HiddenTrigger.orig_trigger native)
        {
            var level = hero._level;
            if (level == null || GameHasAnyCinematic(level.game) ||
                LocalIntroMarker(level, hero) is not { used: false } marker) return false;
            StageIntro(hero, marker);
            native(marker, hero);
            if (level.game.curCine is not (EnterThroneRoom or EnterThroneRoomAsKing)) return false;
            MarkBossRoomHiddenTriggersUsed(level, "roomKingsHand");
            MarkBossRoomHiddenTriggersUsed(level, "roomKingsHandAsKing");
            return true;
        }

        private bool JoinPersonalIntro(string levelId)
        {
            if (EndingSync.Started) return true;
            var game = dc.pr.Game.Class.ME;
            if (game?.hero is not { destroyed: false } hero || hero._level is not { } level ||
                level.map?.id?.ToString() != levelId || IsMainLevelTransitionActive) return false;
            var marker = LocalIntroMarker(level, hero);
            if (marker == null) return false;
            // A guest can reach the room and even finish the intro before
            // receiving the host's cue. Never rerun it or rewind their pose.
            if (marker.used || IsBossIntroCinematic(game.curCine)) return true;
            if (GameHasAnyCinematic(game) || IsLocalPlayerDowned()) return false;
            // Dracula tracks a parallax actor. Starting the film while the camera
            // is still at the entrance leaves that actor offscreen, so its get-up
            // animation never signals completion. Let the room update first.
            if (levelId == "DookuArena" && (System.Math.Abs(hero.cx - marker.cx) > 1 ||
                System.Math.Abs(hero.cy - marker.cy) > 1 || !hero.isOnScreen || hero.isOutOfGame))
            {
                StageIntro(hero, marker);
                level.viewport?.track(hero, true);
                return false;
            }
            // The throne hook stages its two variants itself. In the other
            // arenas the local trigger selects the dialogue and skip rules.
            if (levelId != "Throne") StageIntro(hero, marker);
            RunWithSuppressedBossCineSend(() => marker.trigger(hero));
            return marker.used || IsBossIntroCinematic(game.curCine);
        }

        internal static int ServantEntrance(GameCinematic cine) => cine switch
        {
            EnterLighthouse => ServantStage.Entrance,
            StartAmazonSurvivalBossFight => ServantStage.First,
            IntroduceAmazonTactic => ServantStage.Archer,
            StartAmazonTacticBossFight => ServantStage.Second,
            IntroduceAmazonBrutal => ServantStage.Blades,
            StartAmazonBrutalBossFight => ServantStage.Third,
            _ => 0
        };

        private static HiddenTrigger? ServantMarker(Level level, int stage)
        {
            // Lighthouse doesn't populate entitiesByClass for HiddenTrigger.
            if (ServantStage.Trigger(stage) is not { } eventId || level.entities is not { } entities) return null;
            HiddenTrigger? marker = null;
            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not HiddenTrigger { destroyed: false } trigger ||
                    trigger.genericEventId?.ToString() != eventId) continue;
                if (trigger.used) return trigger;
                // The lower of the two entrance markers is on the pier.
                if (marker == null || trigger.cy > marker.cy) marker = trigger;
            }
            return marker;
        }

        private void StageServantEntrance(Hero hero, HiddenTrigger marker)
        {
            hero.cancelVelocities();
            hero.setPosCase(marker.cx, marker.cy, .5, 1);
            // Move the rescue point on the same frame, or the spectator tick
            // will pull the host and the servants back to the previous floor.
            ResetArenaAnchor(hero);
            hero._level.viewport?.track(hero, true);
        }

        // EnterLighthouse initializes the fire, chase AI and camera. Replaying
        // just the first fight can strand the camera at the pier.
        internal int SyncServantEntrance(int requested)
        {
            if (levelId != "Lighthouse" || RunResume.WaitingForWorld) return 0;
            var game = Game.Class.ME;
            if (game?.curCine is { destroyed: false } cine)
            {
                int stage = ServantEntrance(cine);
                if (stage is ServantStage.First or ServantStage.Second or ServantStage.Third)
                    CheckServantLanding(cine, stage, finishing: false);
                return stage;
            }
            if (requested == 0 || game?.hero is not { destroyed: false } hero ||
                PartyDefeatActive || IsMainLevelTransitionActive || GameHasAnyCinematic(game) ||
                !SameRuntimeObject(hero._level, game.curLevel) || game.curLevel.map?.id?.ToString() != "Lighthouse" ||
                ServantMarker(game.curLevel, requested) is not { } marker) return 0;
            if (marker.used) return requested;
            if (Ghost.FatalFallRecovery.HasPendingReturn(hero)) return 0;
            if (requested is ServantStage.Archer or ServantStage.Blades)
            {
                // The short introductions use the native grounded check at
                // each player's position. Neither pulls a player up the shaft.
                marker.trigger(hero);
                return marker.used ? requested : 0;
            }
            // A long pull can outlive the control lock. Moving to the arena
            // then unloads the pulley before it restores normal collision.
            // Spectating refreshes this same lock every tick. The body must
            // follow a party entrance without releasing the spectator's lock.
            if (!_localFakeDead && (hero.collisionMode is CollisionMode.Pully ||
                hero.cd?.fastCheck?.exists(GameConstants.HeroControlLockCooldownKey) == true)) return 0;
            // The fight constructor reads bossRoomFireStop from the manager's
            // current room. Multiple network frames can precede a fixed update.
            // Let the level activate the marker after updating that room.
            if (hero.cx != marker.cx || hero.cy != marker.cy) StageServantEntrance(hero, marker);
            return 0;
        }

        private void FinishServantEntrance(Hook_GameCinematic.orig_onDispose orig, GameCinematic cine)
        {
            try { CheckServantLanding(cine, ServantEntrance(cine), finishing: true); }
            finally { orig(cine); }
        }

        private void CheckServantLanding(GameCinematic cine, int stage, bool finishing)
        {
            if (!ServantStage.BringsParty(stage) || levelId != "Lighthouse" || IsMainLevelTransitionActive ||
                PartyDefeatActive || _net is not { IsAlive: true, HasRemote: true } ||
                Game.Class.ME is not { hero: { destroyed: false } hero } game ||
                !SameRuntimeObject(game.curCine, cine) || !SameRuntimeObject(hero._level, game.curLevel) ||
                game.curLevel?.map is not { } map || map.id?.ToString() != "Lighthouse") return;
            if (stage != ServantStage.Entrance)
            {
                // A return to the shaft can also occur AFTER the intro starts.
                // Let the fall finish, then correct it before the next camera
                // cue calculates a landing using the hero's current room.
                var here = map.getRoomAt(hero.cx, hero.cy);
                if (!finishing && (here?.rType?.ToString() == "Boss" || Ghost.FatalFallRecovery.HasPendingReturn(hero)))
                    return;
                if (ServantMarker(game.curLevel, stage) is not { used: true } marker ||
                    map.getRoomAt(marker.cx, marker.cy) is not { } arena) return;
                if (!SameRuntimeObject(arena, here) && (finishing ||
                    ServantStage.FarOutside(hero.cx, hero.cy, arena.x, arena.y, arena.wid, arena.hei)))
                {
                    StageServantEntrance(hero, marker);
                    return;
                }
            }
            // The pier and second fight scripts both move the rescue point.
            if (finishing && _localFakeDead) ResetArenaAnchor(hero);
        }

        private int _medusaGeneration;
        private bool _medusaIntroSeen, _medusaActive;

        // Medusa is an optional room in the castle. The first player to finish
        // the intro starts combat. Never snap a hero who is elsewhere on the map.
        internal bool SyncMedusaEntrance(int generation, NetNode net)
        {
            if (generation <= 0 || levelId != "DookuCastleHard") return false;
            if (generation != _medusaGeneration)
            {
                _medusaGeneration = generation;
                _medusaIntroSeen = _medusaActive = false;
            }
            if (_medusaActive) return true;
            var game = dc.pr.Game.Class.ME;
            if (game?.curCine is EnterRoomMedusa { destroyed: false })
            {
                _medusaIntroSeen = true;
                return false;
            }
            if (!_medusaIntroSeen && !net.MedusaStarted(generation)) return false;
            // The host may be in a ZDoor while both guests fight on the main
            // floor. game.curLevel would then refer to the wrong entity list.
            var level = Mobs.MobsSynchronization.MobsSynchronization.LevelForMobRoom(0);
            if (level?.map?.id?.ToString() != "DookuCastleHard" || level.entities is not { } entities)
                return false;
            bool hasTrigger = false;
            for (int i = 0; i < entities.length; i++)
            {
                var entity = entities.getDyn(i);
                if (entity is HiddenTrigger marker && marker.genericEventId?.ToString() == "roomMedusa")
                    hasTrigger = true;
                if (entity is not dc.en.mob.Medusa { destroyed: false, life: > 0 } boss)
                    continue;
                if (!boss.isReady())
                {
                    if (!net.MedusaStarted(generation)) return false;
                    // Apply the combat portion of EnterRoomMedusa without
                    // stealing the local camera, moving the hero or closing the door.
                    boss.unlockAi();
                    boss.setReady();
                }
                _medusaActive = true;
                if (!_medusaIntroSeen) SetMedusaSeal(level, false);
                return true;
            }
            // Returning after a victory leaves only the trigger on this floor.
            _medusaActive = hasTrigger && net.MedusaStarted(generation);
            return _medusaActive;
        }

        private bool JoinActiveMedusa(HiddenTrigger trigger, Hero hero)
        {
            if (levelId != "DookuCastleHard" || !SameRuntimeObject(hero, me) ||
                !SameRuntimeObject(hero._level, trigger._level) || LobbySession.NetRef is not { IsAlive: true } net ||
                !net.MedusaStarted(_medusaGeneration)) return false;
            if (trigger.used) return true;
            trigger.used = true;
            // The boss may have died before this hero reached the room.
            var entities = trigger._level.entities;
            for (int i = 0; i < entities.length; ++i)
            {
                if (entities.getDyn(i) is not dc.en.mob.Medusa { destroyed: false, life: > 0, onDieDone: false }) continue;
                SetMedusaSeal(trigger._level, true);
                break;
            }
            return true;
        }

        private static void SetMedusaSeal(Level level, bool close)
        {
            var actors = level.entities;
            for (int i = 0; i < actors.length; i++)
            {
                if (actors.getDyn(i) is not dc.en.inter.door.BossDoor { destroyed: false } door) continue;
                if (close)
                {
                    if (!door.locked || !door._closed) door.closeAndLock(null!);
                }
                else if (door.locked || door._closed)
                {
                    int direction = 1;
                    door.openAndUnlock(ref direction);
                }
            }
        }

        private void DetectAndSendBossCine()
        {
            if (_netRole == NetRole.None || _net == null || !_net.IsAlive)
                return;

            var currentLevelId = string.IsNullOrWhiteSpace(levelId) ? null : levelId.Trim();
            if (string.IsNullOrEmpty(currentLevelId) || !BossLevelIds.Contains(currentLevelId))
                return;
            if (IsBossCineCompleted(currentLevelId))
                return;

            var game = dc.pr.Game.Class.ME;
            var cine = game?.curCine;
            if (cine == null || cine.destroyed)
                return;

            // A level entrance or mid-fight cutscene must not consume the one-shot room
            // trigger or teleport the other player before the arena actually opens.
            if (!IsBossIntroCinematic(cine))
                return;

            if (TrySendBossCinePayload(BuildBossCinePayload(currentLevelId, null)))
                MarkBossCineCompleted(currentLevelId);
        }

        private bool TrySendBossCinePayload(string payload)
        {
            if (_netRole == NetRole.None || _net == null || !_net.IsAlive)
                return false;

            if (!TryParseBossCinePayload(payload, out var levelId, out var _, out var _, out var _, out var _, out var _, out var _, out var _))
                return false;

            if (IsBossCineCompleted(levelId))
                return false;

            if (IsBossCineSendSuppressed(levelId))
                return false;

            var now = Stopwatch.GetTimestamp();
            var cooldownTicks = (long)(Stopwatch.Frequency * BossCineSendCooldownSeconds);
            if (_lastBossCineSentLevelId == levelId && now - _lastBossCineSentTick < cooldownTicks)
                return false;

            _lastBossCineSentLevelId = levelId;
            _lastBossCineSentTick = now;
            _net.SendBossCine(payload);
            return true;
        }

        private string BuildBossCinePayload(string levelId, string? genericEventId)
        {
            double? x = null;
            double? y = null;
            int? dir = null;
            if (me != null)
            {
                TryCaptureBossCineHeroPosition(me, out x, out y, out dir);
            }

            return BuildBossCinePayload(levelId, genericEventId, x, y, dir, null, null, null);
        }

        private string BuildBossCinePayload(string levelId, string? genericEventId, double? x, double? y, int? dir)
        {
            return BuildBossCinePayload(levelId, genericEventId, x, y, dir, null, null, null);
        }

        private string BuildBossCinePayload(
            string levelId,
            string? genericEventId,
            double? x,
            double? y,
            int? dir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            var safeLevelId = string.IsNullOrWhiteSpace(levelId)
                ? string.Empty
                : levelId.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();
            if (string.IsNullOrEmpty(safeLevelId))
                return string.Empty;

            var safeEventId = string.IsNullOrWhiteSpace(genericEventId)
                ? string.Empty
                : genericEventId.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();

            if (!x.HasValue || !y.HasValue)
                return string.IsNullOrEmpty(safeEventId) ? safeLevelId : $"{safeLevelId}|{safeEventId}";

            var resolvedFinalX = finalX ?? x.Value;
            var resolvedFinalY = finalY ?? y.Value;
            var resolvedFinalDir = finalDir ?? dir ?? 0;

            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{safeLevelId}|{safeEventId}|{x.Value}|{y.Value}|{dir ?? 0}|{resolvedFinalX}|{resolvedFinalY}|{resolvedFinalDir}");
        }

        private static bool TryParseBossCinePayload(
            string? payload,
            out string levelId,
            out string? genericEventId,
            out double? snapX,
            out double? snapY,
            out int? snapDir,
            out double? finalX,
            out double? finalY,
            out int? finalDir)
        {
            levelId = string.Empty;
            genericEventId = null;
            snapX = null;
            snapY = null;
            snapDir = null;
            finalX = null;
            finalY = null;
            finalDir = null;

            if (string.IsNullOrWhiteSpace(payload))
                return false;

            var normalized = payload
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal)
                .Trim();
            if (normalized.Length == 0)
                return false;

            var parts = normalized.Split('|');
            if (parts.Length == 0)
                return false;

            levelId = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            if (parts.Length >= 2)
            {
                var eventId = parts[1].Trim();
                if (eventId.Length > 0)
                    genericEventId = eventId;
            }

            if (parts.Length >= 4)
            {
                if (double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedX))
                    snapX = parsedX;
                if (double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedY))
                    snapY = parsedY;
            }

            if (parts.Length >= 5 &&
                int.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedDir))
            {
                snapDir = parsedDir;
            }

            if (parts.Length >= 7)
            {
                if (double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalX))
                    finalX = parsedFinalX;
                if (double.TryParse(parts[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalY))
                    finalY = parsedFinalY;
            }

            if (parts.Length >= 8 &&
                int.TryParse(parts[7], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalDir))
            {
                finalDir = parsedFinalDir;
            }

            return true;
        }

        private static void TryCaptureBossCineHeroPosition(Hero? hero, out double? x, out double? y, out int? dir)
        {
            x = null;
            y = null;
            dir = null;

            if (hero == null)
                return;

            if (hero.spr != null)
            {
                x = hero.spr.x;
                y = hero.spr.y;
            }
            else
            {
                x = hero.get_targetSprPosX();
                y = hero.get_targetSprPosY();
            }

            dir = hero.dir;
        }

        private void ApplyReceivedBossCine()
        {
            var net = _net;
            if (net == null || !net.IsAlive)
            {
                _pendingBossCineApplyByLevel.Clear();
                _suppressBossCineEchoByLevel.Clear();
                _completedBossCineLevels.Clear();
                _appliedBossHeroTeleportLevels.Clear();
                return;
            }

            if (net.TryConsumeBossCineLevelIds(out var levelIds) && levelIds.Count > 0)
            {
                try
                {
                    var defaultExpiry = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossCineApplyPendingTtlSeconds);
                    for (int i = 0; i < levelIds.Count; i++)
                    {
                        var receivedPayload = levelIds[i];
                        if (!TryParseBossCinePayload(receivedPayload, out var receivedLevelId, out var receivedGenericEventId, out var receivedSnapX, out var receivedSnapY, out var _, out var _, out var _, out var _))
                            continue;

                        ClearBossCineCompleted(receivedLevelId);
                        if (!string.IsNullOrWhiteSpace(receivedGenericEventId) && receivedSnapX.HasValue && receivedSnapY.HasValue)
                            SuppressBossCineSend(receivedLevelId);

                        var normalized = receivedPayload
                            .Replace("\r", string.Empty, StringComparison.Ordinal)
                            .Replace("\n", string.Empty, StringComparison.Ordinal)
                            .Trim();

                        var expiry = defaultExpiry;
                        if (_pendingBossCineApplyByLevel.TryGetValue(normalized, out var oldExpiry) && oldExpiry > expiry)
                            expiry = oldExpiry;

                        _pendingBossCineApplyByLevel[normalized] = expiry;
                    }
                }
                finally
                {
                    NetNode.ReleaseConsumedList(levelIds);
                }
            }

            if (_pendingBossCineApplyByLevel.Count == 0)
                return;

            var now = Stopwatch.GetTimestamp();
            var currentLevelId = string.IsNullOrWhiteSpace(levelId) ? string.Empty : levelId.Trim();
            List<string>? remove = null;
            foreach (var kv in _pendingBossCineApplyByLevel)
            {
                var pendingPayload = kv.Key;
                var expiryTicks = kv.Value;
                if (now >= expiryTicks)
                {
                    (remove ??= new List<string>()).Add(pendingPayload);
                    continue;
                }

                if (!TryParseBossCinePayload(pendingPayload, out var pendingLevelId, out var genericEventId, out var snapX, out var snapY, out var snapDir, out var finalX, out var finalY, out var finalDir))
                {
                    (remove ??= new List<string>()).Add(pendingPayload);
                    continue;
                }

                if (string.IsNullOrEmpty(currentLevelId) ||
                    !string.Equals(pendingLevelId, currentLevelId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var triggered = IsPersonalIntro(pendingLevelId, genericEventId) ||
                    (string.IsNullOrEmpty(genericEventId) && PersonalIntroMarker(pendingLevelId) != null)
                    ? JoinPersonalIntro(pendingLevelId)
                    : !string.IsNullOrWhiteSpace(genericEventId) &&
                    snapX.HasValue &&
                    snapY.HasValue
                        ? TrySyncBossCinematicFromLocalTrigger(pendingLevelId, genericEventId)
                        : TryTriggerBossCinematic(pendingLevelId, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir);

                if (triggered)
                {
                    MarkBossCineCompleted(pendingLevelId);
                    SuppressBossCineSend(pendingLevelId);
                    (remove ??= new List<string>()).Add(pendingPayload);
                }
            }

            if (remove == null || remove.Count == 0)
                return;

            for (int i = 0; i < remove.Count; i++)
                _pendingBossCineApplyByLevel.Remove(remove[i]);
        }

        private void ApplyReceivedBossHeroTeleport()
        {
            var net = _net;
            if (net == null || !net.IsAlive)
                return;

            if (!net.TryConsumeBossHeroTeleportEvents(out var teleports) || teleports.Count == 0)
                return;

            try
            {
                var localHero = me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                if (localHero == null)
                    return;

                var localId = net.id;
                var currentLevelId = GetCurrentLevelId();
                foreach (var teleport in teleports)
                {
                    if (teleport.UserId > 0 && teleport.UserId == localId)
                        continue;
                    if (HasAppliedBossHeroTeleport(currentLevelId))
                        continue;

                    MarkBossHeroTeleportApplied(currentLevelId);
                    SuppressBossCineSend(currentLevelId);
                    _suppressBossTriggerNetSendUntilTick =
                        Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossHeroTeleportEchoSuppressSeconds);
                    localHero.cancelVelocities();
                    localHero.setPosPixel(teleport.X, teleport.Y - BossHeroTeleportYOffsetPx);
                    localHero.dir = teleport.Dir;
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(teleports);
            }
        }

        private bool TrySyncBossCinematicFromLocalTrigger(
            string levelId,
            string? genericEventId)
        {
            if (string.IsNullOrWhiteSpace(levelId) || !BossLevelIds.Contains(levelId))
                return false;

            var game = dc.pr.Game.Class.ME;
            var hero = game?.hero ?? me;
            var level = hero?._level;
            if (game == null || hero == null || level == null)
                return false;

            var currentCine = game.curCine;
            if (currentCine != null && !currentCine.destroyed)
                return IsBossIntroCinematic(currentCine);

            if (GameHasAnyCinematic(game))
                return false;

            if (!DidBossHiddenTriggerStart(level, genericEventId))
                return false;

            _lastBossCineSentLevelId = levelId;
            _lastBossCineSentTick = Stopwatch.GetTimestamp();
            return true;
        }

        private static bool DidBossHiddenTriggerStart(Level level, string? genericEventId)
        {
            if (level == null || string.IsNullOrWhiteSpace(genericEventId))
                return false;

            var entitiesByClass = level.entitiesByClass;
            var triggerClid = HiddenTrigger.Class.__clid;
            var entries = entitiesByClass?.get(triggerClid) as dc.hl.types.ArrayObj;
            if (entries == null)
                return false;

            for (var i = 0; i < entries.length; i++)
            {
                if (entries.getDyn(i) is not HiddenTrigger ht)
                    continue;

                var evId = ht.genericEventId?.ToString();
                if (!string.Equals(evId, genericEventId, StringComparison.Ordinal))
                    continue;

                if (ht.used)
                    return true;
            }

            return false;
        }

        private bool TryTriggerBossCinematic(
            string levelId,
            string? genericEventId,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(levelId))
                    return false;

                if (!BossLevelIds.Contains(levelId))
                    return false;

                var game = dc.pr.Game.Class.ME;
                var hero = game?.hero ?? me;
                var level = hero?._level;
                if (game == null || level == null || hero == null)
                    return false;

                var currentCine = game.curCine;
                if (currentCine != null && !currentCine.destroyed)
                    return IsBossIntroCinematic(currentCine);

                var entitiesByClass = level.entitiesByClass;
                if (entitiesByClass != null)
                {
                    var triggerClid = HiddenTrigger.Class.__clid;
                    var entries = entitiesByClass.get(triggerClid) as dc.hl.types.ArrayObj;
                    if (entries != null)
                    {
                        HiddenTrigger? usedReplayCandidate = null;
                        for (var i = 0; i < entries.length; i++)
                        {
                            if (entries.getDyn(i) is not HiddenTrigger ht)
                                continue;

                            var evId = ht.genericEventId?.ToString();
                            if (string.IsNullOrEmpty(evId))
                                continue;
                            if (!string.IsNullOrWhiteSpace(genericEventId))
                            {
                                if (!string.Equals(evId, genericEventId, StringComparison.Ordinal))
                                    continue;
                            }
                            else if (!BossRoomGenericEventIds.Contains(evId))
                            {
                                continue;
                            }

                            if (ht.used)
                            {
                                usedReplayCandidate ??= ht;
                                continue;
                            }

                            if (GameHasAnyCinematic(game))
                                return false;

                            TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                            RunWithSuppressedBossCineSend(() => ht.trigger(hero));
                            if (DidBossTriggerStart(game, ht))
                            {
                                TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                                _lastBossCineSentLevelId = levelId;
                                _lastBossCineSentTick = Stopwatch.GetTimestamp();
                                return true;
                            }

                            return false;
                        }

                        if (usedReplayCandidate != null && TryReplayBossHiddenTrigger(usedReplayCandidate, hero, snapX, snapY, snapDir, finalX, finalY, finalDir))
                        {
                            _lastBossCineSentLevelId = levelId;
                            _lastBossCineSentTick = Stopwatch.GetTimestamp();
                            return true;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(genericEventId) &&
                    TryCreateBossCinematicDirectly(level, hero, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir))
                {
                    MarkBossRoomHiddenTriggersUsed(level, genericEventId);
                    _lastBossCineSentLevelId = levelId;
                    _lastBossCineSentTick = Stopwatch.GetTimestamp();
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private bool TryReplayBossHiddenTrigger(
            HiddenTrigger trigger,
            Hero hero,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            if (trigger == null || hero == null)
                return false;

            try
            {
                var wasUsed = trigger.used;
                var game = dc.pr.Game.Class.ME;
                if (GameHasAnyCinematic(game))
                    return false;

                trigger.used = false;
                TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                RunWithSuppressedBossCineSend(() => trigger.trigger(hero));

                if (DidBossTriggerStart(game, trigger))
                {
                    TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                    return true;
                }

                trigger.used = wasUsed;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool DidBossTriggerStart(dc.pr.Game? game, HiddenTrigger trigger)
        {
            if (trigger != null)
            {
                try
                {
                    if (trigger.used)
                        return true;
                }
                catch
                {
                }
            }

            var currentCine = game?.curCine;
            return currentCine != null && !currentCine.destroyed && IsBossIntroCinematic(currentCine);
        }

        private static bool GameHasAnyCinematic(dc.pr.Game? game)
        {
            if (game == null)
                return false;

            try
            {
                return game.hasCinematic();
            }
            catch
            {
                var currentCine = game.curCine;
                return currentCine != null && !currentCine.destroyed;
            }
        }

        private void TrySnapHeroToBossCinePosition(Hero hero, double? snapX, double? snapY, int? snapDir)
        {
            if (hero == null || !snapX.HasValue || !snapY.HasValue)
                return;

            try { hero.cancelVelocities(); } catch { }
            SnapHeroToDownedPosition(hero, snapX.Value, snapY.Value, clampToGround: false);
            if (snapDir.HasValue)
            {
                try { hero.dir = snapDir.Value; } catch { }
            }
        }

        private static bool IsBossIntroCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;

            try
            {
                var typeName = cine.GetType().Name ?? string.Empty;
                return cine is dc.cine.EnterDookuBRCineBase || BossIntroCineTypeNames.Contains(typeName);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsBossPhaseTransitionCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;

            try
            {
                return BossPhaseTransitionCineTypeNames.Contains(cine.GetType().Name ?? string.Empty) ||
                       Mobs.MobsSynchronization.MobsSynchronization.IsKeeperTransition(cine);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Intro OR mid-fight transformation: cines during which the local cine script owns the boss.</summary>
        private static bool IsBossOwnedCinematic(dc.GameCinematic? cine)
            // The Clock Room epilogue waits on the Keeper's own animation callback.
            // Restoring the host's idle frame cancels it on slower peers.
            => cine is EnterRoomMedusa or FakeHeroDeath or EnterTimeKeeperRoomFirst ||
               IsBossIntroCinematic(cine) || IsBossPhaseTransitionCinematic(cine) ||
               cine != null && Mobs.MobsSynchronization.MobsSynchronization.IsServantTransition(cine);

        private bool TryCreateBossCinematicDirectly(
            Level level,
            Hero hero,
            string genericEventId,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            if (level == null || hero == null || string.IsNullOrWhiteSpace(genericEventId))
                return false;

            try
            {
                TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                switch (genericEventId.Trim())
                {
                    case "roomDeath":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomDeathBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomBeholder":
                    case "roomBerserk":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomCollectorBoss":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            var story = level.game?.user?.story;
                            var counters = story?.counters;
                            var key = "collectorMet".AsHaxeString();
                            var collectorMet = 0;
                            if (counters != null && counters.exists(key))
                            {
                                var rawValue = counters.get(key)?.ToString();
                                int.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out collectorMet);
                            }
                            if (collectorMet == 1)
                                _ = new StartCollectorFightAlt(hero);
                            else
                                _ = new MeetCollectorEnd(null);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomDooku":
                        RunWithSuppressedBossCineSend(() => _ = new EnterDookuBossRoom(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomGardenerBoss":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomGardenerBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomGiant":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.boss is Giant giant)
                            {
                                var modifiers = giant.bossRushModifiers;
                                if (modifiers != null && modifiers.enabled)
                                {
                                    _ = new EnterModifiedGiantRoom(hero);
                                    return;
                                }
                            }

                            _ = new EnterGiantRoom(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomKingsHand":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.game.isBossRush())
                            {
                                _ = new EnterThroneBossRush(hero);
                                return;
                            }

                            if (StoryView.AsKing(hero))
                                return;

                            _ = new EnterThroneRoom(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomKingsHandAsKing":
                        if (!StoryView.AsKing(hero))
                            return false;

                        RunWithSuppressedBossCineSend(() => _ = new EnterThroneRoomAsKing(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomMamaTick":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            var storyProgress = 0;
                            try
                            {
                                var ug = level.game?.user;
                                if (ug != null)
                                {
                                    var sp = ug.story.getNpcProgress(new NpcId.TickPriest());
                                    storyProgress = sp ?? 0;
                                }
                            }
                            catch { }

                            if (StoryView.TickRitual(storyProgress) && level.boss is MamaTick mamaTick)
                            {
                                mamaTick.publicEmerge();
                                return;
                            }

                            _ = new EnterRoomBoss(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomQueen":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomQueenBoss());
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomBehemoth":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.boss is Behemoth behemoth)
                            {
                                var modifiers = behemoth.bossRushModifiers;
                                if (modifiers != null && modifiers.bossRushClone != null)
                                {
                                    _ = new EnterDualBehemoth(hero);
                                    return;
                                }
                            }

                            _ = new EnterRoomBoss(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static void MarkBossRoomHiddenTriggersUsed(Level level, string genericEventId)
        {
            if (level == null || string.IsNullOrWhiteSpace(genericEventId))
                return;

            try
            {
                var entries = EntityBucket(level, HiddenTrigger.Class.__eclids);
                if (entries == null)
                    return;

                for (var i = 0; i < entries.length; i++)
                {
                    if (entries.getDyn(i) is not HiddenTrigger ht)
                        continue;

                    var eventId = ht.genericEventId?.ToString();
                    if (!string.Equals(eventId, genericEventId, StringComparison.Ordinal))
                        continue;

                    ht.used = true;
                }
            }
            catch
            {
            }
        }

        private bool IsBossCineSendSuppressed(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            var normalized = levelId.Trim();
            if (normalized.Length == 0)
                return false;

            if (!_suppressBossCineEchoByLevel.TryGetValue(normalized, out var expiry))
                return false;

            var now = Stopwatch.GetTimestamp();
            if (now < expiry)
                return true;

            _suppressBossCineEchoByLevel.Remove(normalized);
            return false;
        }

        private void SuppressBossCineSend(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            var normalized = levelId.Trim();
            if (normalized.Length == 0)
                return;

            _suppressBossCineEchoByLevel[normalized] =
                Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossCineEchoSuppressSeconds);
        }

        private bool IsBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            return _completedBossCineLevels.Contains(levelId.Trim());
        }

        private void MarkBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _completedBossCineLevels.Add(levelId.Trim());
        }

        private void ClearBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _completedBossCineLevels.Remove(levelId.Trim());
        }

        private void RunWithSuppressedBossCineSend(Action action)
        {
            if (action == null)
                return;

            _suppressBossCineSendDepth++;
            try
            {
                action();
            }
            finally
            {
                _suppressBossCineSendDepth--;
            }
        }

        private bool HasAppliedBossHeroTeleport(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            return _appliedBossHeroTeleportLevels.Contains(levelId.Trim());
        }

        private void MarkBossHeroTeleportApplied(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _appliedBossHeroTeleportLevels.Add(levelId.Trim());
        }

        private void ReleaseStalledBossIntro(dc.GameCinematic? cine)
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                if (game != null && cine != null && ReferenceEquals(game.curCine, cine))
                    game.curCine = null;
            }
            catch
            {
            }

            try { cine?.destroy(); } catch { }
            try { cine?.disposeImmediately(); } catch { }
            try { me?.cancelSkillControlLock(); } catch { }
            try { me?.unlockControls(); } catch { }
            EnsureHeroVisibilityAfterRoomChange(me);
        }

        /// <summary>
        /// True while a boss-intro cinematic (letterbox room entrance) is running locally. The
        /// mob sync layer consults this to leave the boss alone while the cine script owns it.
        /// </summary>
        internal static bool IsLocalBossIntroCineActive()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                return cine != null && !cine.destroyed && IsBossOwnedCinematic(cine);
            }
            catch
            {
                return false;
            }
        }

        internal void PrepareTimeKeeperOutro(dc.GameCinematic cine)
        {
            if (_net is not { IsAlive: true } || cine.destroyed ||
                IsMainLevelTransitionActive || PartyDefeatActive ||
                dc.pr.Game.Class.ME is not { } game || !SameRuntimeObject(game.curCine, cine) ||
                Mobs.MobsSynchronization.MobsSynchronization.KeeperExitingIn(cine) is not
                    { destroyed: false, isBeaten: true, onDieDone: false, life: 1 } boss ||
                !SameRuntimeObject(game.curLevel, boss._level) ||
                game.hero is not { destroyed: false, spr: not null } hero) return;

            // Even late in the outro the native queue reads nemesisTarget.spr
            // again, just before kill(). Repair any combat retarget or disconnect
            // immediately before the queued callbacks run on this peer.
            if (!SameRuntimeObject(boss.nemesisTarget, hero)) boss.nemesisTarget = hero;

            // Even a live, unlocked client can miss the dialogue input. Use the
            // cinematic clock (pause-safe), then let vanilla play the escape,
            // call kill and pay out the victory. Never skip a timed queue step.
            if (game.paused || cine.framesToSec(cine.ftime) < 8 ||
                cine.cm?.curQueue is not { length: > 0 } queue) return;
            var head = queue.getDyn(0);
            var step = head as Hashlink.Virtuals.virtual_f_s_t_ ??
                (head as HaxeDynObj)?.ToVirtual<Hashlink.Virtuals.virtual_f_s_t_>();
            if (step?.s?.ToString() is not ("" or "next")) return;
            cine.cm.signal("next".AsHaxeString());
            Logger.Information("[Outro] Advanced waiting Time Keeper dialogue for player {Seat}", _net.id);
        }

        private dc.GameCinematic? _watchedBossIntroCine;
        private long _watchedBossIntroCineStartTick;
        private const double BossIntroCineHardCapSeconds = 30.0;

        /// <summary>
        /// Prefer the game's skip callback so room changes and battle initialization run.
        /// Dialogue-driven encounters may legitimately wait for player input.
        /// </summary>
        private void EnforceBossIntroCineControlUnlock()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                var isIntro = cine != null && !cine.destroyed && IsBossOwnedCinematic(cine);
                if (!isIntro)
                {
                    _watchedBossIntroCine = null;
                    _watchedBossIntroCineStartTick = 0;
                    return;
                }

                if (!ReferenceEquals(_watchedBossIntroCine, cine))
                {
                    _watchedBossIntroCine = cine;
                    _watchedBossIntroCineStartTick = Stopwatch.GetTimestamp();
                    return;
                }

                if (_watchedBossIntroCineStartTick == 0)
                    return;

                var elapsed = Stopwatch.GetElapsedTime(_watchedBossIntroCineStartTick).TotalSeconds;
                if (elapsed < BossIntroCineHardCapSeconds)
                    return;

                // A dialogue can wait as long as a player needs. Only protect
                // the non-interactive transition that constructs the next arena.
                if (!IsBossPhaseTransitionCinematic(cine)) return;
                if (cine!.onSkip is { } skip)
                {
                    _watchedBossIntroCineStartTick = 0;
                    skip.Invoke();
                    cine.destroyed = true;
                    return;
                }

                _watchedBossIntroCine = null;
                _watchedBossIntroCineStartTick = 0;
                ReleaseStalledBossIntro(cine);
                RestoreViewportToLocalHero();
                SeamlessCoop.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                    Tr.Of("转阶段动画已恢复，继续战斗。", "Phase cutscene recovered, keep fighting.", "Заставка босса прервана, бой продолжается."),
                    4.0,
                    1.0);
            }
            catch
            {
            }
        }

        private string _lastTracedCineTypeName = string.Empty;

        /// <summary>
        /// Diagnostic (boss-trace gated): logs every active-cinematic type change so cines the
        /// mod does not yet classify (e.g. the TimeKeeper phase transition) can be identified
        /// from a session log and then sorted into the intro/transition/death sets.
        /// </summary>
        private void TraceActiveCineTypeChange()
        {
            if (!BossSyncDiag.Enabled)
                return;

            try
            {
                var cine = dc.pr.Game.Class.ME?.curCine;
                var name = cine != null && !cine.destroyed ? (cine.GetType().Name ?? string.Empty) : string.Empty;
                if (string.Equals(name, _lastTracedCineTypeName, StringComparison.Ordinal))
                    return;

                _lastTracedCineTypeName = name;
                if (name.Length > 0)
                    BossSyncDiag.Trace("active cinematic type={Type}", name);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Re-target the level viewport at the local hero. A force-released cinematic can leave
        /// the camera parked on its cine focus for the rest of the fight otherwise.
        /// </summary>
        private void RestoreViewportToLocalHero()
        {
            try
            {
                var hero = me;
                if (hero == null || hero.destroyed)
                    return;

                var viewport = hero._level?.viewport;
                if (viewport != null && !ReferenceEquals(viewport.tracked, hero))
                    viewport.track(hero, true);
            }
            catch
            {
            }
        }

    }
}

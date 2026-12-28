using System;
using System.Diagnostics;
using dc.en;
using dc.tool.atk;
using SeamlessCoop.Ghost.GhostBase;
using LevelTerrain = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.LevelTerrain;

namespace SeamlessCoop
{
    public partial class WorldSync
    {
        // Keep enough grounded history to recover a corpse even after a long pit fall or a
        // several-second trap sequence. The old 18-sample buffer only covered about two seconds,
        // which was too short for many off-map deaths.
        private const int SafeReviveAnchorHistorySize = 96;
        private const double SafeReviveAnchorSampleSeconds = 0.12;
        private const double SafeReviveAnchorMaxAgeSeconds = 12.0;
        private const double EnvironmentalDamageContextSeconds = 2.5;
        // A sample recorded immediately before or during contact with spikes/lava is not safe.
        // Quarantine new samples briefly after environmental damage and remove the recent tail.
        private const double SafeAnchorEnvironmentalQuarantineSeconds = 2.5;
        private const double SafeAnchorEnvironmentalPurgeSeconds = 2.25;
        private const double HazardRecoveryMinDistancePx = 144.0;

        private readonly record struct SafeReviveAnchorSample(double X, double Y, long Ticks);

        private readonly SafeReviveAnchorSample[] _safeReviveAnchors = new SafeReviveAnchorSample[SafeReviveAnchorHistorySize];
        private int _safeReviveAnchorCount;
        private int _safeReviveAnchorWriteIndex;
        private long _nextSafeReviveAnchorSampleTicks;
        private string _safeReviveAnchorLevelId = string.Empty;
        private int _safeReviveAnchorRoom = -1;
        private bool _lastLocalDamageWasEnvironmental;
        private long _lastLocalDamageContextTicks;

        private void RecordLocalDamageContext(AttackData? attack)
        {
            if (_localFakeDead) return;
            var now = Stopwatch.GetTimestamp();
            _lastLocalDamageContextTicks = now;
            _lastLocalDamageWasEnvironmental = IsEnvironmentalDamageSource(attack);
            if (_lastLocalDamageWasEnvironmental)
                InvalidateRecentSafeReviveAnchors(now, SafeAnchorEnvironmentalPurgeSeconds);
        }

        private void InvalidateRecentSafeReviveAnchors(long now, double seconds)
        {
            if (_safeReviveAnchorCount <= 0 || seconds <= 0.0)
                return;

            var cutoffTicks = now - (long)(Stopwatch.Frequency * seconds);
            for (var i = 0; i < _safeReviveAnchors.Length; i++)
            {
                var sample = _safeReviveAnchors[i];
                if (sample.Ticks > 0 && sample.Ticks >= cutoffTicks)
                    _safeReviveAnchors[i] = default;
            }
        }

        private static bool IsEnvironmentalDamageSource(AttackData? attack)
        {
            try
            {
                var source = attack?.source;
                return source != null && source is not Mob && source is not Hero && source is not GhostKing &&
                       DownedAnchor.IsHazard(source.GetType().FullName);
            }
            catch { return false; }
        }

        // Use the same bounds-checked collision and height arrays as mob placement.
        // Never call the unstable LevelMap.getGroundYr bridge or retain a map between frames.
        private static LevelTerrain CurrentTerrain(Hero hero)
        {
            try { return hero._level?.map is { } map ? new LevelTerrain(map) : default; }
            catch { return default; }
        }

        private static bool IsLiftRider(Hero hero)
        {
            try { return Interaction.InteractionSync.RidingShaft(hero) > 0; }
            catch { return false; }
        }

        private void UpdateLocalSafeReviveAnchor(Hero? hero)
        {
            if (hero == null || _localFakeDead || _localDeathConversionInProgress)
                return;

            try
            {
                if (hero.destroyed || hero.life <= 0 || hero._level == null || hero.spr == null)
                    return;
                if (hero.isOutOfGame)
                    return;
            }
            catch
            {
                return;
            }

            var level = GetCurrentLevelId();
            if (string.IsNullOrWhiteSpace(level) || ActiveRoomToken < 0)
                return;
            if (_safeReviveAnchorRoom != ActiveRoomToken || !string.Equals(_safeReviveAnchorLevelId, level, StringComparison.Ordinal))
                ResetSafeReviveAnchorHistory(level);

            var now = Stopwatch.GetTimestamp();
            if (_lastLocalDamageWasEnvironmental && _lastLocalDamageContextTicks > 0 &&
                now - _lastLocalDamageContextTicks <
                (long)(Stopwatch.Frequency * SafeAnchorEnvironmentalQuarantineSeconds))
            {
                return;
            }

            if (_nextSafeReviveAnchorSampleTicks != 0 && now < _nextSafeReviveAnchorSampleTicks)
                return;
            _nextSafeReviveAnchorSampleTicks = now +
                (long)(Stopwatch.Frequency * SafeReviveAnchorSampleSeconds);

            // Only remember real support, never the apex of a jump or a moving deck.
            // Verify it again when the sample is used in case a floor has collapsed.
            if (!TryGetHeroLogicalPixelPosition(hero, out var x, out var y) || IsLiftRider(hero) ||
                !DownedAnchor.TryFloor(CurrentTerrain(hero), x, y, false, out _))
                return;

            _safeReviveAnchors[_safeReviveAnchorWriteIndex] = new(x, y, now);
            _safeReviveAnchorWriteIndex = (_safeReviveAnchorWriteIndex + 1) % SafeReviveAnchorHistorySize;
            if (_safeReviveAnchorCount < SafeReviveAnchorHistorySize)
                _safeReviveAnchorCount++;
        }

        // A Collector teleport keeps the same map ID. Old floor samples and a revive
        // position lock would otherwise pull players back behind a closed room.
        internal void OnCollectorRoomChanged(dc.en.mob.boss.Collector collector)
        {
            if (me == null || collector.destroyed || !SameRuntimeObject(me._level, collector._level)) return;
            ResetArenaAnchor(me);
        }

        // Both Dracula arenas share one level. The spawn is high in the air
        // and a spectating hero has no gravity, so land the old body on the
        // first real floor below it. Leave deaths in the lower arena alone.
        private void CarryBodyToBeastArena(Hero hero)
        {
            if (_localDownedLevelId != "DookuArena" ||
                _bodyLevel is not { boss: dc.en.mob.boss.DookuBeast { destroyed: false, ready: true } } level ||
                !SameRuntimeObject(hero._level, level) || !_hasLocalDownedAnchor) return;
            var body = Mobs.MobsSynchronization.MobFoot.FromPixels(_localDownedX, _localDownedY);
            if (level.map.getRoomAt(body.Cx, body.Cy)?.name?.ToString() == "boss2" ||
                BeastArrival(level) is not { } arrival) return;
            var terrain = CurrentTerrain(hero);
            for (int y = arrival.Top; y < arrival.Bottom; y++)
            {
                if (!DownedAnchor.TryFallReturn(terrain, arrival.X, y, out var floor)) continue;
                DownedPlacement.Place(hero, floor.X, floor.Y);
                ResetArenaAnchor(hero);
                return;
            }
        }

        private static (double X, double Y)? BeastRevivePoint(Hero hero, double x)
        {
            if (hero._level is not { boss: dc.en.mob.boss.DookuBeast
                    { destroyed: false, ready: true, floatingPlatforms: { } platforms } } level ||
                level.map?.id?.ToString() != "DookuArena") return null;

            var terrain = CurrentTerrain(hero);
            var landing = new DownedAnchor.BeastLanding(x);
            for (int i = 0; i < platforms.length; i++)
            {
                if (platforms.getDyn(i) is not dc.en.inter.DookuBreakableFloor
                    { destroyed: false, enabled: true } floor) continue;
                landing.Consider(terrain, floor.get_leftX(), floor.get_rightX(),
                    floor.get_floorY(), floor.targetedOrBroken());
            }
            return landing.Floor is { } foot ? (foot.X, foot.Y - LocalReviveBodyYOffsetPx) : null;
        }

        private void ResetArenaAnchor(Hero hero)
        {
            if (!TryGetHeroLogicalPixelPosition(hero, out var x, out var y)) return;
            ResetSafeReviveAnchorHistory(GetCurrentLevelId());
            _postReviveLockUntilTicks = 0;
            if (!_localFakeDead) return;

            // Use the exact hero spawn selected by the native arena script. Keep
            // the existing corpse, downed status and cost of a normal rescue.
            _localDownedX = _localDownedAnchorX = _localHeldX = x;
            _localDownedY = _localDownedAnchorY = _localHeldY = y;
            _hasLocalDownedAnchor = true;
            _nextDownedStateSendTicks = 0;
        }

        private void ResetSafeReviveAnchorHistory(string levelId)
        {
            Array.Clear(_safeReviveAnchors, 0, _safeReviveAnchors.Length);
            _safeReviveAnchorCount = 0;
            _safeReviveAnchorWriteIndex = 0;
            _nextSafeReviveAnchorSampleTicks = 0;
            _safeReviveAnchorLevelId = levelId ?? string.Empty;
            _safeReviveAnchorRoom = ActiveRoomToken;
        }

        private bool TryGetDownedHistoryAnchor(
            LevelTerrain terrain, long now, bool hazard, double deathX, double deathY,
            out double x, out double y)
        {
            x = y = 0;
            SafeReviveAnchorSample? nearestInTime = null;
            for (var i = 0; i < _safeReviveAnchorCount; i++)
            {
                var index = (_safeReviveAnchorWriteIndex - 1 - i + SafeReviveAnchorHistorySize) %
                            SafeReviveAnchorHistorySize;
                var sample = _safeReviveAnchors[index];
                if (sample.Ticks <= 0) continue;
                var age = (now - sample.Ticks) / (double)Stopwatch.Frequency;
                if (age < 0 || age > SafeReviveAnchorMaxAgeSeconds ||
                    !DownedAnchor.TryFloor(terrain, sample.X, sample.Y, false, out _))
                    continue;

                // For a pit use the last safe foothold, for a trap prefer one clear of it.
                nearestInTime ??= sample;
                double dx = sample.X - deathX, dy = sample.Y - deathY;
                if (hazard && dx * dx + dy * dy < HazardRecoveryMinDistancePx * HazardRecoveryMinDistancePx)
                    continue;
                x = sample.X;
                y = sample.Y;
                return true;
            }

            if (nearestInTime is not { } fallback) return false;
            x = fallback.X;
            y = fallback.Y;
            return true;
        }

        private bool TryGetLivingTeammateSafeAnchor(Hero hero, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;
            if (hero == null)
                return false;

            var net = _net;
            var localId = net?.id ?? 0;
            for (var i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client == null)
                    continue;

                try
                {
                    if (client.destroyed || client.spr == null || client._level == null ||
                        !SameRuntimeObject(client._level, hero._level))
                        continue;
                }
                catch
                {
                    continue;
                }

                var remoteId = clientIds[i];
                if (remoteId <= 0 || (localId > 0 && remoteId == localId) || IsRemotePlayerDowned(remoteId) || !IsInLocalRoom(remoteId))
                    continue;

                double remoteX;
                double remoteY;
                if (!TryGetGhostLogicalPixelPosition(client, out remoteX, out remoteY))
                {
                    try
                    {
                        remoteX = client.get_targetSprPosX();
                        remoteY = client.get_targetSprPosY();
                    }
                    catch
                    {
                        try
                        {
                            remoteX = client.spr?.x ?? 0.0;
                            remoteY = client.spr?.y ?? 0.0;
                        }
                        catch
                        {
                            continue;
                        }
                    }
                }

                if (DownedAnchor.TryAtDeath(CurrentTerrain(hero), remoteX, remoteY, false, false, out var landingY))
                {
                    x = remoteX;
                    y = landingY;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetHeroLogicalPixelPosition(Hero hero, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;
            if (hero == null)
                return false;

            try
            {
                x = (hero.cx + hero.xr) * 24.0;
                y = (hero.cy + hero.yr) * 24.0;
                return double.IsFinite(x) && double.IsFinite(y);
            }
            catch
            {
                x = 0.0;
                y = 0.0;
                return false;
            }
        }

        private static bool TryGetGhostLogicalPixelPosition(GhostKing king, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;
            if (king == null)
                return false;

            try
            {
                x = (king.cx + king.xr) * 24.0;
                y = (king.cy + king.yr) * 24.0;
                return double.IsFinite(x) && double.IsFinite(y);
            }
            catch
            {
                x = 0.0;
                y = 0.0;
                return false;
            }
        }

        private void ResolveLocalDownedAnchor(Hero hero, double deathX, double deathY, out double downedX, out double downedY)
        {
            downedX = deathX;
            downedY = deathY;

            var now = Stopwatch.GetTimestamp();
            var level = GetCurrentLevelId();
            var hazard = _lastLocalDamageWasEnvironmental && _lastLocalDamageContextTicks > 0 &&
                now - _lastLocalDamageContextTicks <=
                (long)(Stopwatch.Frequency * EnvironmentalDamageContextSeconds);

            // Do not recover across a room boundary, including doors sharing the same map ID.
            if (_safeReviveAnchorRoom != ActiveRoomToken || ActiveRoomToken < 0 ||
                !SameRuntimeObject(hero._level, _roomContextLevel) ||
                !string.Equals(_safeReviveAnchorLevelId, level, StringComparison.Ordinal))
                ResetSafeReviveAnchorHistory(level);

            var terrain = CurrentTerrain(hero);
            var map = hero._level?.map;
            var reason = "death";
            // The delayed pit hit can land many cells below the playable area.
            // Use the platform vanilla chose at the lip of this fall.
            bool falling = Ghost.FatalFallRecovery.IsFalling(hero);
            hazard |= falling;
            if (falling && hero.lastStablePt is { } point &&
                DownedAnchor.TryFallReturn(terrain, point.cx, point.cy, out var platform))
            {
                downedX = platform.X;
                downedY = platform.Y;
                reason = "fall-return";
            }
            // A normal lethal hit owns its location even on the very first frame in a room.
            else if (DownedAnchor.TryAtDeath(terrain, deathX, deathY, hazard, IsLiftRider(hero), out var floorY))
            {
                downedY = floorY;
                if (floorY != deathY) reason = "landing";
            }
            else if (TryGetDownedHistoryAnchor(terrain, now, hazard, deathX, deathY, out var safeX, out var safeY))
            {
                downedX = safeX;
                downedY = safeY;
                reason = "history";
            }
            else if (DownedAnchor.NeedsRescueFallback(hazard, deathX, deathY, map?.wid ?? 0, map?.hei ?? 0) &&
                     TryGetLivingTeammateSafeAnchor(hero, out safeX, out safeY))
            {
                // Last resort for traps/off-map deaths with no usable personal history.
                downedX = safeX;
                downedY = safeY;
                reason = "teammate";
            }

            Logger.Information(
                "[NetMod][ReviveAnchor] source={Source} hazard={Hazard} deathX={DeathX:0.0} deathY={DeathY:0.0} x={X:0.0} y={Y:0.0}",
                reason, hazard, deathX, deathY, downedX, downedY);
            _lastLocalDamageWasEnvironmental = false;
            _lastLocalDamageContextTicks = 0;
        }
    }
}

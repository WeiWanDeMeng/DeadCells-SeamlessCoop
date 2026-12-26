using dc.en;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal static class TowerFire
{
    // AmazonManager.fixedUpdate, build 23762174. Distances are measured
    // from the centre of the hero to the fire in world pixels. At more
    // than 12 cells the catch-up term becomes quadratic.
    internal static double Speed(double distance, bool slow)
    {
        double t = Math.Max(0, (distance - 120) / 168);
        return (1.2 + 2.8 * (t > 1 ? t * t : t)) * (slow ? 0.5 : 1);
    }

    internal static double Step(double y, double centre, double stop, bool slow) =>
        Math.Min(y, Math.Max(stop, y - Speed(y - centre, slow)));

    // The next climb only starts above a cleared arena. AmazonManager.phase
    // is an attack pattern chosen from the boss HP and Boss Cell difficulty.
    internal static bool LeftArena(int chase, bool fighting, double entryY, double feetY, string? room) =>
        chase is 1 or 2 && !fighting && feetY < entryY && room is not (null or "" or "Boss");
}

public partial class MobsSynchronization
{
    private static AmazonManager? _tower;
    private static long _nextFireSend, _lastFireFrame;
    private static double _previousSpeed, _sharedFireY;
    private static int _fireSteps;
    private static (int X, int Y, bool Slow) _towerZone;

    private static void InstallTowerFire() => Hook_AmazonManager.fixedUpdate += UpdateTowerFire;

    private static void UpdateTowerFire(Hook_AmazonManager.orig_fixedUpdate orig, AmazonManager tower)
    {
        // A returning player can be several floors below the current fire
        // until their personal save and the host's tower have been paired.
        if (RunResume.WaitingForWorld && !tower.destroyed && tower._level?.map?.id?.ToString() == "Lighthouse") return;
        if (WorldSession is not { } net || tower.destroyed || tower._level?.map?.id?.ToString() != "Lighthouse" ||
            tower._level.game is not { } game || game.isBossRush() ||
            !TryGetCurrentLevelIdentityToken(out int generation))
        {
            orig(tower);
            return;
        }
        if (!WorldSync.SameRuntimeObject(_tower, tower))
        {
            _tower = tower;
            _nextFireSend = _lastFireFrame = _fireSteps = 0;
            _previousSpeed = _sharedFireY = -1;
            _towerZone = (-1, -1, false);
        }

        // Damage and the fatal-fall threshold are both tested before
        // vanilla advances the fire. Use the same surface for both tests.
        var sample = net.IsHost ? default : net.LatestTowerFire();
        bool incoming = sample.Generation == generation && sample.Stage == tower.chasePhase &&
            sample.Sequence > 0 && tower.fireStarted && tower.fireInitDone;
        if (incoming)
        {
            if (_lastFireFrame != sample.Sequence)
            {
                _lastFireFrame = sample.Sequence;
                _fireSteps = 0;
                _sharedFireY = sample.Y;
            }
            tower.fireTargetY = _sharedFireY;
            tower.currentFireSpeed = sample.Speed;
        }
        double before = tower.fireTargetY;
        int chasePhase = tower.chasePhase;
        bool spectating = WorldSync.IsLocalPlayerDowned();
        dc.Entity? survivor = null;
        bool climbing = false;
        if (spectating && tower.fireStarted && tower.fireInitDone)
        {
            survivor = LowestClimber(tower, net.id, null);
            // The native exit test uses the hero's room and feet. A spectator
            // stays in the previous arena after the other players climb out.
            if (survivor != null && chasePhase is 1 or 2 && tower.fireScroll &&
                !net.WaitingForBossScene && !game.hasCinematic())
            {
                bool fighting = (tower.amazonSurvival is { destroyed: false } flail && InServantFight(flail)) ||
                    (tower.amazonTactic is { destroyed: false } bow && InServantFight(bow));
                climbing = TowerFire.LeftArena(chasePhase, fighting, tower.heroYOnBossRoomStart, GetWorldY(survivor),
                    tower._level.map.getRoomAt(survivor.cx, survivor.cy)?.rType?.ToString());
            }
            if (climbing && !tower.playerQuitedLastBossFight)
            {
                tower.playerQuitedLastBossFight = true;
                tower.onBossFightRoomLeft?.Invoke();
            }
        }
        // The manager stops the fire immediately after requesting a fatal
        // fall. A hidden spectator never runs the recovery that restarts it.
        // Only skip that threshold check for the spectator's own body.
        if (spectating)
        {
            int offset = tower.fireFatalFallOffsetCase;
            tower.fireFatalFallOffsetCase = tower._level.map.hei;
            try { orig(tower); }
            finally { if (!tower.destroyed) tower.fireFatalFallOffsetCase = offset; }
        }
        else orig(tower);
        if (tower.destroyed || !tower.fireStarted || !tower.fireInitDone || tower.fireTargetY <= 0 ||
            !ReferenceEquals(net, WorldSession) || !WorldSync.SameRuntimeObject(tower, _tower)) return;
        // Vanilla skips the chase rotation if the local body is in a boss
        // room, even after the exit callback. Run only that missed step.
        if (climbing && chasePhase == tower.chasePhase && !tower.noChase && !game.hasCinematic() &&
            tower.currentHeroRoom?.rType?.ToString() == "Boss")
            tower.activateDeactivateAmazons();
        if (!net.IsHost)
        {
            if (chasePhase != tower.chasePhase || before <= 0) return;
            // During packet loss never let a fast guest's own camera pull
            // the fire ahead. Smooth at most three fixed steps between samples.
            if (incoming)
            {
                if (_fireSteps++ < 3 && sample.Speed is > 0 and < 6)
                    _sharedFireY = Math.Max(_sharedFireY - sample.Speed,
                        Math.Min(_sharedFireY, tower.getFireStopBeforeBossSpotY()));
                tower.fireTargetY = _sharedFireY;
                tower.currentFireSpeed = sample.Speed;
            }
            else if (tower.currentFireSpeed > 0)
            {
                tower.fireTargetY = before;
                tower.currentFireSpeed = 0;
            }
            return;
        }

        // Only replace the chase step. Native arena stops, introduction,
        // regrouping, recovery and victory still belong to the manager.
        if (chasePhase == tower.chasePhase && before > 0 && tower.fireScroll && tower.currentFireSpeed > 0 &&
            tower.fireTargetY < before && tower.hero is { destroyed: false } local)
        {
            var lowest = spectating ? survivor : LowestClimber(tower, net.id, local.life > 0 ? local : null);
            if (lowest != null && !WorldSync.SameRuntimeObject(lowest, local))
            {
                var y = TowerFire.Step(before, GetWorldY(lowest) - local.hei * 0.5,
                    tower.getFireStopBeforeBossSpotY(), SlowTowerSection(lowest));
                tower.currentFireSpeed = before - y;
                tower.fireTargetY = y;
            }
        }
        long now = Environment.TickCount64;
        double speed = tower.currentFireSpeed;
        if (now < _nextFireSend && (speed > 0) == (_previousSpeed > 0) &&
            Math.Abs(_sharedFireY - tower.fireTargetY) < 20 && chasePhase == tower.chasePhase) return;
        _nextFireSend = now + (speed > 0 ? 70 : 300);
        _previousSpeed = speed;
        _sharedFireY = tower.fireTargetY;
        net.SendTowerFire(generation, tower.chasePhase, tower.fireTargetY, speed);
    }

    private static dc.Entity? LowestClimber(AmazonManager tower, int localId, dc.Entity? lowest,
        double below = double.PositiveInfinity)
    {
        if (lowest != null && GetWorldY(lowest) >= below) lowest = null;
        for (int seat = 1; seat <= CoopParty.Capacity; seat++)
        {
            // Invulnerability and temporary loss of aggro do not take a
            // living climber out of the chase.
            if (seat == localId || !WorldSync.TryGetClientIndex(localId, seat, out int index) ||
                WorldSync.clients[index] is not { destroyed: false, life: > 0 } actor ||
                WorldSync.IsRemotePlayerDowned(seat) ||
                !WorldSync.SameRuntimeObject(actor._level, tower._level) || actor.cy <= 0 ||
                actor.cy >= tower._level.map.hei || GetWorldY(actor) >= below ||
                lowest != null && GetWorldY(actor) <= GetWorldY(lowest))
                continue;
            lowest = actor;
        }
        return lowest;
    }

    internal static dc.Entity? TowerRendezvous(AmazonManager tower, int localId)
    {
        // The slowest climber still sets the chase speed, even in the flames.
        // Only a landing for a returning player needs a safe alternative.
        var local = WorldSync.IsLocalPlayerDowned() ? null : tower.hero;
        if (tower.fireStarted && tower.fireTargetY > 0 &&
            LowestClimber(tower, localId, local, tower.fireTargetY - MobFoot.Cell) is { } safe)
            return safe;
        return LowestClimber(tower, localId, local);
    }

    private static bool SlowTowerSection(dc.Entity player)
    {
        if (_towerZone.X == player.cx && _towerZone.Y == player.cy) return _towerZone.Slow;
        _towerZone = (player.cx, player.cy, false);
        var room = player._level.map.getRoomAt(player.cx, player.cy);
        var zones = room?.getMarkerRects("CustomEntity".AsHaxeString(), "slowScroll".AsHaxeString());
        if (zones == null) return false;
        for (int i = 0; i < zones.length; i++)
            if (zones.getDyn(i) is dc.tool.CRect rect &&
                player.cx >= rect.cx && player.cx < rect.cx + rect.wid &&
                player.cy >= rect.cy && player.cy < rect.cy + rect.hei)
            {
                _towerZone.Slow = true;
                return true;
            }
        return false;
    }
}

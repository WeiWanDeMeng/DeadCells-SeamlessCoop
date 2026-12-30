using dc.en.inter;
using dc.en.mob.boss;
using dc.tool._Cooldown;
using dc.tool.skill;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string FloorWarning = "@beast:floor-warn", FloorBreak = "@beast:floor-break",
        FloorReturn = "@beast:floor-return";
    private const int RespawnFloor = 834666496;
    private sealed class FlightPath { public DookuBreakableFloor? Selected; }
    private static readonly BossStateTable<DookuBeast, FlightPath> Flights = new();
    [ThreadStatic] private static (DookuBeast? Boss, DookuBreakableFloor? Floor) _flightPreview;
    [ThreadStatic] private static DookuBreakableFloor? _applyingFloor;

    private static bool PrepareFlight(Hook_OldMobSkill.orig_prepare orig, DookuBeast beast,
        OldMobSkill skill, int? data, NetNode net)
    {
        // The charge registers an animation callback that closes over the
        // platform below game.hero. Pin that lookup during this charge only.
        if (beast._level?.game?.hero is not { destroyed: false } hero) return false;
        var path = Flights.GetOrCreateValue(beast);
        if (net.IsHost)
        {
            var target = RemoteAim(beast) ?? ScriptTarget(beast) ?? hero;
            path.Selected = beast.getPfOnXPos(target.cx, Ref<bool>.Null, Ref<bool>.Null, Ref<double>.Null);
        }
        if (!net.IsHost && path.Selected is not { destroyed: false, enabled: true }) return false;
        var previous = _flightPreview;
        _flightPreview = (beast, path.Selected);
        try
        {
            bool prepared = orig(skill, data);
            if (prepared && net.IsHost && path.Selected != null)
                TrySendHostMobAttack(beast, OldSkillPreparePacketPrefix + "screenFlight", false, null);
            return prepared;
        }
        finally { _flightPreview = previous; }
    }

    private static DookuBeast? ActiveFloorBoss(DookuBreakableFloor floor) =>
        WorldSession != null && !floor.destroyed && !WorldSync.SameRuntimeObject(_applyingFloor, floor) &&
        floor._level?.boss is DookuBeast { destroyed: false, ready: true, life: > 0 } boss &&
        boss._level?.game?.hasCinematic() == false && !OwnsOutro(boss) &&
        !IsSyncQuiescedForTransition() ? boss : null;

    private static void InstallBeastFloors()
    {
        Hook_DookuBeast.getPfOnXPos += (orig, boss, x, a, b, margin) =>
            _flightPreview.Floor is { destroyed: false } chosen && WorldSync.SameRuntimeObject(_flightPreview.Boss, boss)
                ? chosen : orig(boss, x, a, b, margin);
        Hook_DookuBreakableFloor.target += (orig, floor, seconds) =>
        {
            var boss = ActiveFloorBoss(floor);
            if (boss != null && WorldSession is { IsHost: false }) return;
            orig(floor, seconds);
            if (boss != null && seconds > 0)
                SendFloor(boss, floor, FloorWarning, seconds);
        };
        Hook_DookuBreakableFloor.killPf += (orig, floor, duration, spread, force) =>
        {
            var boss = ActiveFloorBoss(floor);
            if (boss != null && WorldSession is { IsHost: false }) return;
            bool wasEnabled = floor.enabled;
            orig(floor, duration, spread, force);
            if (boss != null && wasEnabled && !floor.destroyed && !floor.enabled &&
                floor.cd?.fastCheck?.get(RespawnFloor) is CdInst timer)
                SendFloor(boss, floor, FloorBreak, timer.frames / floor.cd.baseFps);
        };
        Hook_DookuBreakableFloor.respawn += (orig, floor) =>
        {
            var boss = ActiveFloorBoss(floor);
            if (boss != null && WorldSession is { IsHost: false } &&
                floor.cd?.fastCheck?.exists(RespawnFloor) == true) return;
            bool wasEnabled = floor.enabled;
            orig(floor);
            if (boss != null && WorldSession is { IsHost: true } && !wasEnabled && floor.enabled)
                SendFloor(boss, floor, FloorReturn, 0);
        };
    }

    private static void SendFloor(DookuBeast beast, DookuBreakableFloor floor, string action, double seconds)
    {
        // The platforms oscillate vertically. Their left edges are stable.
        int data = SkillCell(floor.get_leftX(), Math.Clamp((int)Math.Round(seconds * 1000), 0, 65535));
        if (data > 0) TrySendHostMobAttack(beast, action, false, data);
    }

    private static void ReceiveFloor(DookuBeast boss, NetNode.MobAttack cue)
    {
        if (boss.floatingPlatforms is not { } floors || cue.Data is not (> 0)) return;
        int x = cue.Data.Value >> 16;
        double seconds = (cue.Data.Value & 65535) / 1000d;
        for (int i = 0; i < floors.length; i++)
        {
            if (floors.getDyn(i) is not DookuBreakableFloor { destroyed: false } floor || floor.get_leftX() != x)
                continue;
            var prior = _applyingFloor;
            _applyingFloor = floor;
            try
            {
                if (cue.SkillId == FloorReturn)
                {
                    if (!floor.enabled) floor.respawn();
                }
                else if (floor.enabled && seconds > 0)
                {
                    if (cue.SkillId == FloorWarning) floor.target(seconds);
                    else
                    {
                        // killPf adds random(spread) to the requested time.
                        int spread = 1;
                        bool force = false;
                        floor.killPf(seconds, ref spread, ref force);
                    }
                }
            }
            finally { _applyingFloor = prior; }
            return;
        }
    }
}

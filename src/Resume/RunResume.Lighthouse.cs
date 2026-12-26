using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.mob;
using dc.pr;
using SeamlessCoop.Mobs.MobsSynchronization;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

// A single generation covers the entire tower. A native save contains one
// player's doors and room, while WATCH only transmits the next entrance.
// Neither can advance a returning player across an arbitrary number of floors.
internal sealed record TowerCheckpoint(int Stage, double Y, double Speed, bool Started, bool Scroll,
    bool Track, bool Left, bool Open, bool Smog, double FightY, int StopX, int StopY,
    double X, double Feet, TowerCheckpoint.Sister? Flail, TowerCheckpoint.Sister? Bow,
    TowerCheckpoint.Sister? Blades, TowerCheckpoint.TowerDoor[] Doors)
{
    internal bool Valid => Stage is >= 1 and <= ServantStage.Third &&
        Y is >= -1 and < 1_000_000 && Speed is >= -10000 and <= 10000 &&
        FightY is >= -1 and < 1_000_000 && StopX is >= -1 and < 32768 && StopY is >= -1 and < 32768 &&
        X is >= 0 and < 1_000_000 && Feet is >= 0 and < 1_000_000 &&
        Flail is not { Valid: false } && Bow is not { Valid: false } && Blades is not { Valid: false } &&
        Doors is { Length: <= 16 } && Doors.All(d => d is { X: >= 0, Y: >= 0 });

    internal static int StageOf(AmazonManager tower) => tower.chasePhase switch
    {
        >= 3 => ServantStage.Third,
        2 => tower.amazonBrutal?.didIntroduce == true ? ServantStage.Blades : ServantStage.Second,
        1 => tower.amazonTactic?.didIntroduce == true ? ServantStage.Archer : ServantStage.First,
        _ => tower.chaseStarted && tower.fireInitDone ? ServantStage.Entrance : 0
    };

    internal static AmazonManager? Manager(Game? game)
    {
        if (game?.curLevel?.map?.id?.ToString() != "Lighthouse" ||
            game.curLevel.entities is not { } entities) return null;
        for (int i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is AmazonManager { destroyed: false } m) return m;
        return null;
    }

    internal static TowerCheckpoint? Capture(Game? game, NetNode net)
    {
        if (Manager(game) is not { } tower || StageOf(tower) is not (> 0 and var stage)) return null;
        var doors = new List<TowerDoor>();
        var entities = tower._level.entities;
        for (int i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is BossDoor { destroyed: false } door)
                doors.Add(new(door.cx, door.cy, door.locked) { Closed = door._closed });
        var anchor = MobSync.TowerRendezvous(tower, net.id) ?? tower.hero;
        var stop = tower.fireStopDuringBossSpot;
        var saved = new TowerCheckpoint(stage, tower.fireTargetY, tower.currentFireSpeed, tower.fireStarted,
            tower.fireScroll, tower.canTrackHeroOutOfBossRoom, tower.playerQuitedLastBossFight,
            tower.openedDoors, tower.smogGradientInBossFightMode, tower.heroYOnBossRoomStart,
            stop?.cx ?? -1, stop?.cy ?? -1, (anchor.cx + anchor.xr) * MobFoot.Cell, (anchor.cy + anchor.yr) * MobFoot.Cell,
            Sister.Save(tower.amazonSurvival), Sister.Save(tower.amazonTactic), Sister.Save(tower.amazonBrutal),
            doors.ToArray());
        return saved.Valid ? saved : null;
    }

    internal bool Fighting => Flail is { Fight: > 0 } || Bow is { Fight: > 0 } || Blades is { Fight: > 0 };

    internal bool InFlames(double feet) => Started && Y > 0 && feet >= Y - MobFoot.Cell;

    internal bool UnsafeFloor(int previous, double feet, bool inArena) =>
        previous / 2 != Stage / 2 || previous == 0 || Fighting && !inArena || InFlames(feet);

    internal sealed record TowerDoor(int X, int Y, bool Locked)
    {
        public bool Closed { get; init; } = Locked;
    }

    // The first knockdown in arena two is not a death. The other sister's
    // native death script looks up this cooldown to start their joint retreat.
    internal sealed record Sister(int Fight, bool Intro, bool Fled, bool Door, bool Fought, bool End,
        bool Protected, bool Resistant, bool Visible, double Down, int X, int Y, int RoomX, int RoomY)
    {
        private const int DownKey = -1746927616;
        internal bool Valid => Fight is >= 0 and <= 3 && Down is >= 0 and <= 100_000_000 &&
            RoomX is >= -1 and < 32768 && RoomY is >= -1 and < 32768;
        internal static Sister? Save(AmazonBase? s)
        {
            if (s == null || s.destroyed || s.onDieDone) return null;
            var r = s.currentBossRoom;
            return new(s.inThirdBossFight ? 3 : s.inSecondBossFight ? 2 : s.inFirstBossFight ? 1 : 0,
                s.didIntroduce, s.fledChase, s.didTriggerDoor, s.hasFight, s.endBossFightBool,
                s.invicibleOutsideBossRoom, s.hasDotsResistance, s.spr?.visible == true,
                (s.cd.fastCheck.get(DownKey) as dc.tool._Cooldown.CdInst)?.frames ?? 0,
                s.cx, s.cy, r == null ? -1 : r.x + r.wid / 2, r == null ? -1 : r.y + r.hei / 2);
        }

        internal void Restore(AmazonBase? s)
        {
            if (s == null || s.destroyed || s.onDieDone) return;
            var map = s._level.map;
            if (RoomX >= 0 && RoomX < map.wid && RoomY >= 0 && RoomY < map.hei &&
                map.getRoomAt(RoomX, RoomY) is { } room && room.rType?.ToString() == "Boss")
                s.currentBossRoom = room;
            if (Intro && (!s.didIntroduce || Fight > 0 && (s.endBossFightBool || s.fledChase)))
            {
                s.removeAllAffects(27);
                s.removeAllAffects(25);
                s.removeAllAffects(5);
            }
            s.inFirstBossFight = Fight == 1;
            s.inSecondBossFight = Fight == 2;
            s.inThirdBossFight = Fight == 3;
            s.didIntroduce = Intro;
            s.fledChase = Fled;
            s.didTriggerDoor = Door;
            s.hasFight = Fought;
            s.endBossFightBool = End;
            s.invicibleOutsideBossRoom = Protected;
            if (s.hasDotsResistance != Resistant) s.setDotsResistance(Resistant);
            if (s.spr != null) s.spr.visible = Visible;
            if (Intro && X >= 0 && X < map.wid && Y >= 0 && Y < map.hei && Math.Abs(s.cy - Y) > 15)
                s.setPosCase(X, Y, .5, 1);
            var cd = s.cd;
            if (cd.fastCheck.get(DownKey) is dc.tool._Cooldown.CdInst old)
            {
                if (Down > 0) return;
                cd.cdList.remove(old);
                old.frames = 0;
                cd.fastCheck.remove(DownKey);
            }
            else if (Down > 0)
            {
                var timer = new dc.tool._Cooldown.CdInst(DownKey, Down);
                cd.fastCheck.set(DownKey, timer);
                cd.cdList.push(timer);
            }
        }
    }
}

public partial class WorldSync
{
    internal void RestoreTower(Game game, NetNode net, int map, TowerCheckpoint? saved)
    {
        if (TowerCheckpoint.Manager(game) is not { } tower) return;
        int previous = TowerCheckpoint.StageOf(tower);
        int stage = saved?.Stage ?? previous;
        if (stage == 0 || previous > stage || game.curCine is { destroyed: false } cine &&
            ServantEntrance(cine) > 0) return;
        net.TickBossScene(map, false, stage);
        if (saved == null) return;
        // openedDoors is reset during the native reactivation callbacks.
        tower.openedDoors = saved.Open;
        var level = game.curLevel;
        var hero = game.hero;
        if (net.IsHost)
        {
            if (!saved.Fighting && saved.InFlames((hero.cy + hero.yr) * MobFoot.Cell) && !saved.InFlames(saved.Feet))
                RestoreClimber(hero, level, saved);
            return;
        }
        tower.chasePhase = stage / 2;
        tower.fireTargetY = saved.Y;
        tower.currentFireSpeed = saved.Speed;
        tower.chaseStarted = tower.fireInitDone = true;
        tower.fireStarted = saved.Started;
        tower.fireScroll = saved.Scroll;
        tower.canTrackHeroOutOfBossRoom = saved.Track;
        tower.playerQuitedLastBossFight = saved.Left;
        tower.smogGradientInBossFightMode = saved.Smog;
        tower.heroYOnBossRoomStart = saved.FightY;
        if (saved.StopX < 0) tower.fireStopDuringBossSpot = null!;
        else if (saved.StopX < level.map.wid && saved.StopY >= 0 && saved.StopY < level.map.hei)
            tower.fireStopDuringBossSpot = new dc.tool.CPoint(saved.StopX, saved.StopY);

        for (int i = 0; i < level.entities.length; i++)
        {
            var e = level.entities.getDyn(i);
            if (e is HiddenTrigger { destroyed: false, used: false } t && t.genericEventId?.ToString() is { } id)
            {
                for (int n = 1; n <= stage; n++)
                    if (id == ServantStage.Trigger(n)) t.used = true;
            }
            if (e is not BossDoor { destroyed: false } door ||
                saved.Doors.FirstOrDefault(d => d.X == door.cx && d.Y == door.cy) is not { } d) continue;
            NativeCheckpoint.RestoreDoor(door, d.Closed, d.Locked);
        }

        saved.Flail?.Restore(tower.amazonSurvival);
        saved.Bow?.Restore(tower.amazonTactic);
        saved.Blades?.Restore(tower.amazonBrutal);
        var marker = ServantMarker(level, stage / 2 * 2);
        var room = level.map.getRoomAt(hero.cx, hero.cy);
        bool inArena = room != null && marker != null &&
            SameRuntimeObject(room, level.map.getRoomAt(marker.cx, marker.cy));
        if (saved.UnsafeFloor(previous, (hero.cy + hero.yr) * MobFoot.Cell, inArena))
        {
            if (saved.Fighting && marker != null) StageServantEntrance(hero, marker);
            else RestoreClimber(hero, level, saved);
        }
        tower.updateCurrentRoom();
        tower.checkActiveAmazon();
    }

    private void RestoreClimber(Hero hero, Level level, TowerCheckpoint saved)
    {
        if (saved.X >= level.map.wid * MobFoot.Cell || saved.Feet >= level.map.hei * MobFoot.Cell) return;
        hero.cancelVelocities();
        if (DownedAnchor.TryFloor(new MobSync.LevelTerrain(level.map), saved.X, saved.Feet, true, out var floor)
            && !saved.InFlames(floor.Y))
            DownedPlacement.Place(hero, floor.X, floor.Y);
        else DownedPlacement.Place(hero, saved.X, saved.Feet);
        ResetArenaAnchor(hero);
        level.viewport?.track(hero, true);
    }
}

using dc.en.mob.boss;
using dc.en.mob.boss.gardener;
using dc.tool.skill;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string SporeLaunch = "@gardener:spore";
    private const string MushroomPlant = "@gardener:plant";
    private const string MushroomArm = "@gardener:arm";
    private const string MushroomToss = "@gardener:toss";
    private const int MushroomId = 1 << 29;
    private sealed class GardenFloor
    {
        public int Last;
        public readonly List<(int Number, Mushroom Plant)> Live = new();
        public void Add(int number, Mushroom plant)
        {
            Live.RemoveAll(item => item.Plant.destroyed);
            Live.Add((number, plant));
            Last = number;
        }
    }
    private static readonly BossStateTable<GardenerBoss, GardenFloor> Floors = new();
    [ThreadStatic] private static Mushroom? _replayingPlant;

    private static bool IsGardenerCast(string id) => id is
        "hoe" or "shovel" or "shovelUp" or "pitchForkAtk" or "sporeAtk" or
        "sickleAtkA" or "sickleAtkB" or "vineAtk" or "stomp";

    private static int CaptureGardenerCast(GardenerBoss boss, OldMobSkill skill) =>
        new GardenerCast(boss.plantAMush, boss.spawnCarn, boss.leftCarn, boss.rightCarn,
            boss.currentHoeNbHit, boss.nbHoe, boss.currentNbLoop, boss.currentSpeed, skill.speedMod).Encode();

    private static bool ApplyGardenerCast(GardenerBoss boss, NetNode.MobAttack cue, ref int? data)
    {
        string id = OldSkillAction(cue.SkillId);
        if (!IsGardenerCast(id) || data is null or 0) return true;
        if (!GardenerCast.TryDecode(data, out var cast) || !boss.ready || boss.isBeaten ||
            !TryGetMobOldSkill(boss, id, out var skill) || skill is not OldMobSkill attack ||
            !IsInHeroRoom(boss) || !DoesLevelMatchCurrentIdentityLocked(boss._level) ||
            !ValidSkillOrigin(boss, cue)) return false;
        data = null;
        boss.currentSpeed = cast.Speed;
        boss.currentNbLoop = cast.Loop;
        attack.speedMod = cast.SkillSpeed;
        if (id != "hoe") return true;

        // The second hit can already be faster than the first. The release
        // decrements currentHoeNbHit and may toggle one side of the room.
        boss.currentHoeNbHit = cast.Hits;
        boss.nbHoe = cast.Hoes;
        boss.plantAMush = cast.Plant;
        boss.spawnCarn = cast.Side;
        boss.leftCarn = cast.Left;
        boss.rightCarn = cast.Right;
        if (cue.SkillId == OldSkillChargeCompletePacketPrefix + "hoe")
        {
            var foot = MobFoot.FromPixels(cue.X, cue.Y);
            boss.setPosCase(foot.Cx, foot.Cy, foot.Xr, foot.Yr);
        }
        return true;
    }

    private static void InstallGardenerSpores()
    {
        Hook_GardenerBoss.corruptOrExplodeMushroom += (orig, boss, distance) =>
        {
            // A dash uses the interpolated boss position. Share which
            // mushrooms actually armed instead of checking a second radius.
            if (GetClientBossReplica(boss) == null) orig(boss, distance);
        };
        Hook_Mushroom.willExplode += (orig, plant) =>
        {
            bool wasArmed = plant.excited;
            orig(plant);
            if (wasArmed || !plant.excited || plant.thrown || plant.destroyed ||
                WorldSession is not { } net || plant.coll is not { destroyed: false, life: > 0 } boss ||
                WorldSync.SameRuntimeObject(plant, _replayingPlant))
                return;
            int number = FindPlant(boss, plant);
            if (number == 0) return;
            if (net.IsHost) TrySendHostMobAttack(boss, MushroomArm, false, number);
            else if (IsInHeroRoom(boss) && !IsSyncQuiescedForTransition() &&
                     TryGetCurrentLevelIdentityToken(out int generation) && TryGetMobSyncId(boss, out int owner))
            {
                // A player landing on a mushroom or hitting it keeps their
                // native bounce. The other peers only need the fuse.
                int room = MobRoom(boss._level);
                if (room >= 0) net.SendPylonHit(new(net.id, generation, room, owner, MushroomId | number, ++NextPylonHit, 1));
            }
        };
        Hook_Mushroom.popUp += (orig, plant, targetX) =>
        {
            // shovelUp aims this throw at game.hero, which differs per peer.
            if (plant.coll is not { } boss || WorldSession is not { } net ||
                WorldSync.SameRuntimeObject(plant, _replayingPlant))
            {
                orig(plant, targetX);
                return;
            }
            int number = FindPlant(boss, plant);
            if (number > 0 && !net.IsHost) return;
            bool first = !plant.thrown;
            bool left = targetX < plant.cx + plant.xr;
            orig(plant, targetX);
            if (number > 0 && first && plant.thrown)
                TrySendHostMobAttack(boss, MushroomToss, false, (number << 1) | (left ? 1 : 0));
        };
        Hook_GardenerBoss.createSpores += (orig, boss) =>
        {
            if (WorldSession is not { } net || !IsSyncMob(boss))
            {
                orig(boss);
                return;
            }
            // Only the host rolls the number of seeds, free cells and arcs.
            if (!net.IsHost) return;
            int first = boss.seeds.length;
            orig(boss);
            if (!net.HasRemote || boss.destroyed) return;
            for (int i = first; i < boss.seeds.length; ++i)
            {
                if (boss.seeds.getDyn(i) is not GardenerSeed { destroyed: false } seed) continue;
                int payload = SkillCell(seed.pickedCx, (int)Math.Round(-seed.bdy * 10000));
                if (payload > 0) TrySendHostMobAttack(boss, SporeLaunch, false, payload);
            }
        };
    }

    private static void ReceiveGardenerSpore(GardenerBoss boss, NetNode.MobAttack cue)
    {
        if (boss.isBeaten || boss.life <= 0 || boss.seeds == null || boss.mushesCx == null ||
            !IsInHeroRoom(boss) || !DoesLevelMatchCurrentIdentityLocked(boss._level) ||
            !ValidSkillOrigin(boss, cue) || cue.Data is not (> 0)) return;
        int x = cue.Data.Value >> 16, velocity = cue.Data.Value & 65535;
        var foot = MobFoot.FromPixels(cue.X, cue.Y);
        if (x < boss.mainRoomLeftX + 3 || x > boss.mainRoomRightX - 3 ||
            foot.Cy < 3 || velocity == 0) return;

        // Mirror createSpores' bookkeeping. A separate landing cue selects
        // the floor mushroom or the native Boss Rush summon.
        var seed = new GardenerSeed(boss, foot.Cx, foot.Cy - 3);
        seed.init();
        seed.startLaunch(x);
        seed.bdy = -velocity / 10000d;
        boss.mushesCx.push(x - 1);
        boss.mushesCx.push(x);
        boss.mushesCx.push(x + 1);
        boss.seeds.push(seed);
    }

    private static int FindPlant(GardenerBoss boss, Mushroom plant)
    {
        if (Floors.TryGetValue(boss, out var floor))
            foreach (var item in floor.Live)
                if (WorldSync.SameRuntimeObject(item.Plant, plant)) return item.Number;
        return 0;
    }

    private static void PublishFloorMushroom(GardenerBoss boss, Mushroom plant)
    {
        if (plant.destroyed || plant.sideOfTheRoom != 0 || (uint)plant.cx >= 1024 || (uint)plant.cy >= 1024) return;
        var floor = Floors.GetOrCreateValue(boss);
        int number = floor.Last % 2047 + 1;
        floor.Add(number, plant);
        TrySendHostMobAttack(boss, MushroomPlant, false, (number << 20) | (plant.cx << 10) | plant.cy);
    }

    private static void ApplyMushroomHit(PylonHit hit, int generation)
    {
        GardenerBoss? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(hit.Owner) as GardenerBoss;
        if (boss is not { ready: true, destroyed: false, life: > 0, isBeaten: false } || OwnsOutro(boss) ||
            !Floors.TryGetValue(boss, out var floor)) return;
        foreach (var (number, plant) in floor.Live)
            if (hit.Targets(generation, MobRoom(boss._level), hit.Owner, MushroomId | number) &&
                !plant.destroyed && !plant.excited && !plant.thrown)
            {
                plant.willExplode();
                return;
            }
    }

    private static void ReceiveFloorMushroom(GardenerBoss boss, NetNode.MobAttack cue)
    {
        if (boss.life <= 0 || boss.isBeaten || boss.mushes == null || !IsInHeroRoom(boss) ||
            !DoesLevelMatchCurrentIdentityLocked(boss._level) || cue.Data is not (> 0)) return;
        int raw = cue.Data.Value;
        var floor = Floors.GetOrCreateValue(boss);
        if (cue.SkillId == MushroomPlant)
        {
            int number = raw >> 20, x = (raw >> 10) & 1023, y = raw & 1023;
            if (number == 0 || floor.Last == number || boss._level.map is not { } map ||
                x >= map.wid || y >= map.hei) return;
            var plant = new Mushroom(boss._level, x, y, boss, 0);
            plant.init();
            boss.mushes.push(plant);
            floor.Add(number, plant);
            return;
        }
        bool toss = cue.SkillId == MushroomToss;
        foreach (var (number, plant) in floor.Live)
        {
            if (number != (toss ? raw >> 1 : raw) || plant.destroyed || plant.thrown) continue;
            var previous = _replayingPlant;
            _replayingPlant = plant;
            try
            {
                if (toss) plant.popUp(plant.cx + ((raw & 1) != 0 ? -1 : 2));
                else if (!plant.excited) plant.willExplode();
            }
            finally { _replayingPlant = previous; }
            return;
        }
    }
}

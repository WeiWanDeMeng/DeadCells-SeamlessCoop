using dc;
using dc.hl.types;
using dc.tool.bossRush;
using Hashlink.Virtuals;
using ModCore.Utilities;
using Route = Hashlink.Virtuals.virtual_from_to_<dc.String, dc.String>;

namespace SeamlessCoop;

// The scribe, training selections and boss unlocks read the native lifetime
// statistics. Never serialize a client's current game, equipment or modifiers.
internal sealed class PersonalRecords
{
    private readonly record struct Counter(Func<UserStats, int> Read, Action<UserStats, int> Write);
    private static readonly Dictionary<string, Counter> Counters = new(StringComparer.Ordinal)
    {
        ["w:stat.greaterQuantityGold"] = new(s => s.greaterQuantityGold, (s, n) => s.greaterQuantityGold = n),
        ["w:stat.greaterQuantityCell"] = new(s => s.greaterQuantityCell, (s, n) => s.greaterQuantityCell = n),
        ["w:stat.teleportation"] = new(s => s.teleportation, (s, n) => s.teleportation = n),
        ["w:stat.goldEarned"] = new(s => s.goldEarned, (s, n) => s.goldEarned = n),
        ["w:stat.goldSpent"] = new(s => s.goldSpent, (s, n) => s.goldSpent = n),
        ["w:stat.cellsEarned"] = new(s => s.cellsEarned, (s, n) => s.cellsEarned = n),
        ["w:stat.cellsSpent"] = new(s => s.cellsSpent, (s, n) => s.cellsSpent = n),
        ["w:stat.cellsLost"] = new(s => s.cellsLost, (s, n) => s.cellsLost = n),
        ["w:stat.healUsed"] = new(s => s.healUsed, (s, n) => s.healUsed = n),
        ["w:stat.curseSurvived"] = new(s => s.curseSurvived, (s, n) => s.curseSurvived = n),
        ["w:stat.weaponBlueprintBring"] = new(s => s.weaponBlueprintBring, (s, n) => s.weaponBlueprintBring = n),
        ["w:stat.activeBlueprintBring"] = new(s => s.activeBlueprintBring, (s, n) => s.activeBlueprintBring = n),
        ["w:stat.perksBlueprintBring"] = new(s => s.perksBlueprintBring, (s, n) => s.perksBlueprintBring = n),
        ["w:stat.normalChestOpened"] = new(s => s.normalChestOpened, (s, n) => s.normalChestOpened = n),
        ["w:stat.cursedChestOpened"] = new(s => s.cursedChestOpened, (s, n) => s.cursedChestOpened = n),
        ["w:stat.secretPortalOpened"] = new(s => s.secretPortalOpened, (s, n) => s.secretPortalOpened = n),
        ["w:stat.challengeSucceded"] = new(s => s.challengeSucceded, (s, n) => s.challengeSucceded = n),
        ["w:stat.challengeFailed"] = new(s => s.challengeFailed, (s, n) => s.challengeFailed = n),
        ["w:stat.perfectKillsChallSucceeded"] = new(s => s.perfectKillsChallSucceeded, (s, n) => s.perfectKillsChallSucceeded = n),
        ["w:stat.perfectKillsChallFailed"] = new(s => s.perfectKillsChallFailed, (s, n) => s.perfectKillsChallFailed = n),
        ["w:stat.timedDoorChallSucceeded"] = new(s => s.timedDoorChallSucceeded, (s, n) => s.timedDoorChallSucceeded = n),
        ["w:stat.timedDoorChallFailed"] = new(s => s.timedDoorChallFailed, (s, n) => s.timedDoorChallFailed = n),
        ["w:stat.deathByTrap"] = new(s => s.deathByTrap, (s, n) => s.deathByTrap = n),
        ["w:stat.deathByTrapCL"] = new(s => s.deathByTrapCL, (s, n) => s.deathByTrapCL = n),
        ["w:stat.deathByFatalFall"] = new(s => s.deathByFatalFall, (s, n) => s.deathByFatalFall = n),
        ["w:stat.deathByInfection"] = new(s => s.deathByInfection, (s, n) => s.deathByInfection = n),
        ["w:stat.deathBySuicide"] = new(s => s.deathBySuicide, (s, n) => s.deathBySuicide = n),
    };

    private static IEnumerable<(string Name, ArrayObj? Items)> RushParts(BossRushData br)
    {
        yield return ("mode", br.unlockedGameMode);
        yield return ("basement", br.basementUnlock);
        yield return ("cap", br.capUnlock);
        yield return ("pant", br.pantUnlock);
        yield return ("skirt", br.skirtUnlock);
        yield return ("skull", br.skullUnlock);
        yield return ("top", br.topUnlock);
        yield return ("weapon", br.weaponUnlock);
        yield return ("material", br.materialUnlock);
    }

    private static IEnumerable<T> Rows<T>(ArrayObj? list) where T : class
    {
        if (list == null) yield break;
        for (int i = 0, n = list.length; i < n; i++)
            if (list.getDyn(i) is T item) yield return item;
    }

    private static Unlocks Read(UserStats stats, Unlocks? restore = null)
    {
        var entries = new Unlocks();
        foreach (var (key, counter) in Counters)
        {
            int value = counter.Read(stats);
            if (restore != null && restore.TryGetValue(key, out var saved) && saved > value)
                counter.Write(stats, value = saved);
            entries.Raise(key, value);
        }
        foreach (var mob in Rows<MonsterStat>(stats.monsters))
        {
            if (mob.id == null) continue;
            var id = mob.id.ToString();
            entries.Raise("w:kill." + id, mob.killed);
            entries.Raise("w:slain." + id, mob.killedBy);
            entries.Raise("w:elite." + id, mob.elites);
        }
        foreach (var biome in Rows<BiomeStat>(stats.biomes))
            if (biome.id != null) entries.Raise("w:level." + biome.id, biome.reached);
        foreach (var route in Rows<Route>(stats.biomesTransitions))
            if (route.from != null && route.to != null)
                entries.Raise($"w:path.{route.from}>{route.to}", 1);
        if (stats.bossRushData is { } br)
            foreach (var (name, items) in RushParts(br))
                foreach (var part in Rows<virtual_idx_unlock_>(items))
                {
                    string key = $"w:rush.{name}.{part.idx}";
                    if (!part.unlock && restore?.ContainsKey(key) == true) part.unlock = true;
                    if (part.unlock) entries.Raise(key, 1);
                }
        return entries;
    }

    private Unlocks? _previous;
    private long _nextRead;

    internal void Restore(User user, Unlocks saved)
    {
        if (user.userStats is not { } stats) return;
        // Compare against this slot before newGame counts the starting level.
        var prior = Read(stats, saved);
        _previous = prior;
        var mobs = new Dictionary<string, MonsterStat>(StringComparer.Ordinal);
        var levels = new Dictionary<string, BiomeStat>(StringComparer.Ordinal);
        foreach (var mob in Rows<MonsterStat>(stats.monsters))
            if (mob.id != null) mobs.TryAdd(mob.id.ToString(), mob);
        foreach (var level in Rows<BiomeStat>(stats.biomes))
            if (level.id != null) levels.TryAdd(level.id.ToString(), level);
        foreach (var (key, total) in saved)
        {
            if (!key.StartsWith("w:", StringComparison.Ordinal) || total <= prior.GetValueOrDefault(key)) continue;
            int dot = key.IndexOf('.');
            if (dot < 3) continue;
            var kind = key[2..dot];
            var id = key[(dot + 1)..];
            switch (kind)
            {
                case "kill": case "elite": case "slain":
                    if (stats.monsters == null) continue;
                    if (!mobs.TryGetValue(id, out var mob))
                    {
                        var name = id.AsHaxeString();
                        if (Data.Class.mob?.resolve(name, true) == null) continue;
                        mobs[id] = mob = new MonsterStat(name, 0, 0, 0);
                        stats.monsters.push(mob);
                    }
                    if (kind == "kill") mob.killed = total;
                    else if (kind == "slain") mob.killedBy = total;
                    else mob.elites = total;
                    break;
                case "level":
                    if (stats.biomes == null) continue;
                    if (levels.TryGetValue(id, out var level)) level.reached = total;
                    else
                    {
                        var name = id.AsHaxeString();
                        if (Data.Class.level?.resolve(name, true) == null) continue;
                        stats.biomes.push(new BiomeStat(name, total));
                    }
                    break;
                case "path":
                    var split = id.IndexOf('>');
                    var from = id[..split].AsHaxeString();
                    var to = id[(split + 1)..].AsHaxeString();
                    if (Data.Class.level is not { } table || table.resolve(from, true) is null ||
                        table.resolve(to, true) is null) continue;
                    stats.biomesTransitions?.push(new Route { from = from, to = to });
                    break;
                case "lore":
                    user.story?.markLoreRoomAsVisited(id.AsHaxeString());
                    break;
                case "tutorial":
                    user.tutorial?.dones?.set(id.AsHaxeString(), true);
                    break;
                default: continue;
            }
            prior.Raise(key, total);
        }
    }

    // Batch ordinary statistics. A checkpoint at save, transition or exit
    // bypasses the timer. Recording only changed entries keeps the journal small.
    internal void Observe(User user, ProgressBook book, long now, bool checkpoint)
    {
        if (_previous == null || (!checkpoint && now < _nextRead) || user.userStats is not { } stats) return;
        _nextRead = now + 5000;
        foreach (var (key, value) in Read(stats))
            if (_previous.Raise(key, value)) book.Remember(key, value);
    }
}

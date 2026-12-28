using dc;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using ItemRow = Hashlink.Virtuals.virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_;

namespace SeamlessCoop;

internal sealed class GameProfile(User user)
{
    private readonly NpcId[] _actors =
    [
        new NpcId.Knight(), new NpcId.GlitchedKnight(), new NpcId.Collector(), new NpcId.CollectorIntern(),
        new NpcId.SewerCreature(), new NpcId.Fisherfish(), new NpcId.AlucardNpc(), new NpcId.RichterNpc(),
        new NpcId.Maria(), new NpcId.Blacksmith(), new NpcId.Berserk(), new NpcId.CryptDemon()
    ];
    public User User { get; } = user;
    internal WorldGate EntryEvents { get; set; }
    internal PersonalRecords Records { get; } = new();

    internal Unlocks Read()
    {
        var meta = User.itemMeta;
        var story = User.story;
        var items = meta?.itemProgress;
        var permanent = meta?.permanentItems;
        if (story?.counters == null || story.npcProgresses == null || items == null || permanent == null)
            throw new InvalidOperationException("User progression has not loaded yet.");
        var result = new Unlocks();
        for (int i = 0, n = items.length; i < n; i++)
            if (items.getDyn(i) is ItemProgress item && item.itemId != null)
            {
                var id = item.itemId.ToString();
                result.Raise("i:" + id, item.unlocked ? 2 : 1);
                if (!item.unlocked && item.investedCells > 0)
                    result.Raise("c:" + id, item.investedCells);
            }
        for (int i = 0, n = permanent.length; i < n; i++)
            if (permanent.getDyn(i) is dc.String id)
                result.Raise("p:" + id.ToString(), 1);
        if (meta?.forgeInvestedCells != null)
            for (int tier = 1; tier <= 3; tier++)
                result.Raise(PersonalKeys.Forge[tier], (int)meta.f_getInvestedCells(tier));
        ReadStory(result);
        foreach (var id in PersonalKeys.FirstEncounters)
        {
            var key = id.AsHaxeString();
            if (story.counters.exists(key) && story.counters.get(key) is int value)
                result.Raise("w:event." + id, value);
        }
        foreach (var id in PersonalKeys.Pending)
        {
            var key = id.AsHaxeString();
            if (story.counters.exists(key) && story.counters.get(key) is int value && value is 0 or 1)
                result.Raise("w:pending." + id, value == 1 ? 1 : 2);
        }
        var flags = User.flags?.value ?? 0;
        if ((flags & 1) != 0) result.Raise("f:met", 1);
        if ((flags & 2) != 0) result.Raise("f:left", 1);
        if (User.userStats?.runs > 0) result.Raise("w:runs", User.userStats.runs);
        if (User.userStats?.runsCompleted > 0) result.Raise("w:clears", User.userStats.runsCompleted);
        if (User.consecutiveCompletedRuns is >= 0 and < int.MaxValue)
            result.Raise("w:streak", User.consecutiveCompletedRuns + 1);
        return result;
    }

    internal WorldGate StartingGates()
    {
        var story = new Unlocks();
        ReadStory(story);
        return WorldAccess.FromStory(story) | EntryEvents;
    }

    private void ReadStory(Unlocks result)
    {
        var story = User.story;
        foreach (var id in ProgressRules.Story)
        {
            var key = id.AsHaxeString();
            if (story.counters.exists(key) && story.counters.get(key)?.ToString() == "1")
                result.Raise("s:" + id, 1);
        }
        for (int i = 0; i < _actors.Length; ++i)
            result.Raise("n:" + ProgressRules.Actors[i], story.getNpcProgress(_actors[i]) ?? 0);
    }

    // The game database, including the DLC installation mask, is the authority on item IDs.
    internal static bool SharePermanent(string id)
    {
        if (ProgressRules.RichterArtifact(id)) return false;
        var row = (Data.Class.item?.resolve(id.AsHaxeString(), true) as HaxeDynObj)?.ToVirtual<ItemRow>();
        return row != null && row.cellCost <= 0;
    }

    private bool ApplyItem(string id, char kind, int stage)
    {
        var k = id.AsHaxeString();
        var meta = User.itemMeta;
        var row = (Data.Class.item?.resolve(k, true) as HaxeDynObj)?.ToVirtual<ItemRow>();
        // Group 9 contains both runes and upgrades like Flask1. Only addPermanentItem
        // requires that group. ItemProgress independently tracks the collector upgrades.
        if (row?.id == null || row.id.ToString() != id || (kind == 'p' && row.group != 9)) return false;
        if (row.dlc != null && !string.IsNullOrEmpty(row.dlc.ToString()))
        {
            var dlc = _DLC.s_getEnumFromCdbId(row.dlc);
            if (dlc == null || (DLC.Class.installMask & (1 << dlc.RawIndex)) == 0) return false;
        }
        if (kind == 'p') return meta.hasPermanentItem(k) || meta.addPermanentItem(k);
        if (meta.hasUnlockedItem(k)) return true;
        if (kind == 'b')
        {
            if (meta.hasRevealedItem(k)) return true;
            var hero = WorldSync.me;
            if (hero?.blueprints == null || !WorldSync.SameRuntimeObject(hero._level?.game?.user, User)) return false;
            // Use the carried list directly. pickBlueprint can auto-unlock some
            // special items, and is also our local pickup notification.
            if (!hero.hasBlueprint(k)) hero.blueprints.push(k);
            return true;
        }
        if (kind == 'c')
        {
            // Restore a total, never spend another cell or simulate the final unlock.
            if (!meta.hasRevealedItem(k) || row.cellCost <= 1) return false;
            var entry = meta.getItemProgress(k);
            if (entry == null || entry.unlocked || entry.itemId?.ToString() != id) return false;
            entry.investedCells = System.Math.Max(entry.investedCells, System.Math.Min(stage, row.cellCost - 1));
            return true;
        }
        if (stage == 1) return meta.hasRevealedItem(k) || meta.revealItem(k, true);
        return meta.unlockItem(k) || meta.hasUnlockedItem(k);
    }

    public bool Apply(string key, int stage)
    {
        if (!ProgressRules.Valid(key, stage)) return false;
        var id = key[2..];
        switch (key[0])
        {
            case 'p':
            case 'i':
            case 'b':
            case 'c':
                return ApplyItem(id, key[0], stage);
            case 'n':
                var actor = _actors[Array.IndexOf(ProgressRules.Actors, id)];
                if ((User.story.getNpcProgress(actor) ?? 0) < stage)
                    User.story.setNpcProgress(actor, stage);
                return true;
            case 's':
                // Vanilla grants the pet before marking the fisherman scene as seen.
                // A teammate outside the room can receive the flag and never visit
                // the room again. This is a scripted reward, with no cell purchase.
                if (id == "seenStaphyCine" && !ApplyItem("SpawnLilStaphy", 'i', 2)) return false;
                var name = id.AsHaxeString();
                if (!User.story.counters.exists(name) || User.story.counters.get(name)?.ToString() == "0")
                    User.story.counters.set(name, 1);
                return true;
            case 'w' when id == "streak":
                User.consecutiveCompletedRuns = stage - 1;
                return true;
            case 'w' when id.StartsWith("event.", StringComparison.Ordinal):
                var flag = id[6..].AsHaxeString();
                if (!User.story.counters.exists(flag) || User.story.counters.get(flag) is int old && old < stage)
                    User.story.counters.set(flag, stage);
                return true;
            case 'w' when id.StartsWith("pending.", StringComparison.Ordinal):
                User.story.counters.set(id[8..].AsHaxeString(), stage == 1 ? 1 : 0);
                return true;
            case 'w' when PersonalKeys.ForgeTier(key) is > 0 and var tier:
                var meta = User.itemMeta;
                if (meta?.forgeInvestedCells == null) return false;
                // The active BC only limits new investments. Loading a lower
                // difficulty must not erase previously earned higher tiers.
                var current = (int)meta.f_getInvestedCells(tier);
                var total = PersonalKeys.RestoreForge(current, stage, (int)meta.f_getMaxCells(tier));
                if (total > current) meta.forgeInvestedCells.set(tier, total);
                return true;
            case 'w' when id == "runs":
                if (User.userStats.runs < stage) User.userStats.runs = stage;
                return true;
            case 'w' when id == "clears":
                if (User.userStats.runsCompleted < stage) User.userStats.runsCompleted = stage;
                return true;
            case 'f' when id == "win":
                if (User.userStats.runsCompleted == 0) User.userStats.runsCompleted = 1;
                return true;
            case 'f':
                User.flags.value |= id == "met" ? 1 : 2;
                return true;
        }
        return false;
    }
}

using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.zdoor;
using dc.pr;
using dc.tool;
using dc.tool.mainSkills;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Interaction;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

internal static partial class RunResume
{
    // Queen.setReady grants this to the local hero. tryToPreventDeath
    // consumes it before the fake death scene, independently on each seat.
    private const int QueenRescue = 1063256064;
    private static bool SpentQueenRescue(Game game) =>
        game.curLevel.boss is dc.en.mob.boss.Queen { ready: true, destroyed: false } &&
        game.hero.cd?.fastCheck?.exists(QueenRescue) == false;

    internal static void RestoreQueenRescue(Game game, RunCharacter? player, int map)
    {
        if (player is not { QueenRescueSpent: true } || player.Map != map ||
            game.curLevel.boss is not dc.en.mob.boss.Queen { ready: true, destroyed: false } ||
            game.hero.cd is not { } cd || cd.fastCheck.get(QueenRescue) is not dc.tool._Cooldown.CdInst timer) return;
        cd.cdList.remove(timer);
        timer.frames = 0;
        cd.fastCheck.remove(QueenRescue);
    }

    private sealed class CharacterJournal
    {
        internal long Next;
        internal long MovedAt;
        internal Task<bool>? Write;
        internal long RetryAt;
        internal int Failures;
        internal int Fingerprint;
        internal readonly List<dc.Entity> Fixtures = [];
        internal int FixtureStamp;
        internal int X, Y;
        internal double Malaise;
        internal int[] Remaining = [];
        internal int[] Consumed = [];
        internal RewardGate[] Gates = [];
        internal CellPayout[] Payouts = [];
        internal Market? Shops;
        internal LooseGear[] Loose = [];
        internal GroundPrize[] Prizes = [];
        internal string[] Blueprints = [];
        internal BankTrial? Trial;
        internal BankLoan? Loan;
        internal byte[]? Bytes;
    }

    private static IEnumerable<dc.Entity> SavedActors(Game game)
    {
        foreach (var layer in NativeCheckpoint.Layers(game))
        {
            if (layer?.savedEntities is not { } entities) continue;
            for (int i = 0; i < entities.length; i++)
                if (entities.getDyn(i) is dc.Entity { destroyed: false } e && e.__uid != 0) yield return e;
        }
    }

    private static void RecordPersonalRewards(Game game, CharacterJournal journal)
    {
        List<int> used = [], remaining = [];
        List<RewardGate> gates = [];
        List<CellPayout> payouts = [];
        var shops = new ShopJournal();
        List<LooseGear> loose = [];
        List<GroundPrize> prizes = [];
        dc.en.MIChallengeRoom? trial = null;
        BankATMButton? atm = null;
        BankMoneyCheckDoor? bankDoor = null;
        int planChest = 0;
        journal.Fixtures.Clear();
        foreach (var actor in SavedActors(game))
        {
            shops.Observe(actor);
            if (actor is Fountain or ArmoryButton or BankATMButton or ShopReroll or ShopBooth or CursedChest
                or dc.en.ShopMimicManager or ShopCategory or OldShopCategory)
                journal.Fixtures.Add(actor);
            if (actor is dc.en.MIChallengeRoom room) trial = room;
            if (actor is BankATMButton button) atm ??= button;
            if (actor is BankMoneyCheckDoor repayment) bankDoor = repayment;
            if (actor is TreasureChest { isOpen: false, blueprint: { } plan } chest &&
                plan.ToString() == "Banker") planChest = chest.__uid;
            if (actor is dc.en.Loot loot && SnapshotPrize(loot) is { Valid: true } prize)
                prizes.Add(prize);
            // Both success and failure count towards the player's statistics.
            // The Undying Shores puzzle uses its own persistent unlock rules.
            if (actor is ChallengeZDoor { state: 1 or 2 } gate && actor is not CliffEnigmaZDoor)
                gates.Add(new(gate.__uid, gate.isOpen));
            // The native shrine releases the reward in waves. Emitted
            // cells already belong to either the hero or the ground list.
            if (actor is CellShrine { spouting: true } shrine)
                payouts.Add(new(shrine.__uid, shrine.cells));
            if (actor is TreasureChest { isOpen: true, contents.length: 0 }
                or CursedChest { isOpen: true, contents.length: 0 } or UpgradeShrine { item: null }
                or ItemAltar { isEnabled: false } and not VaniaAltar or Fountain { used: true }
                or ArmoryButton { isActivated: true }
                or HiddenBlock { item: null } or HiddenGroundBlock { item: null })
                used.Add(actor.__uid);
            if (actor is not ItemDrop d || SharedDrops.IsShared(d)) continue;
            remaining.Add(d.__uid);
            if (d.item == null) continue;
            bool treasure = d.item.kind is InventItemKind.PreciousLoot;
            bool bagItem = d.item.kind is InventItemKind.BagItem;
            if (d.inArmory || d.pickLocked || d.item.permanentId < 0 || d._level?.map == null) continue;
            if (!treasure && !SharedDrops.IsPaidFood(d) && !IsLooseScroll(d.item) &&
                (d.pickOnTouch || (!bagItem && !GearItems.Equipment(d.item)))) continue;
            var gear = GearItems.Capture(d);
            if (gear.Valid()) loose.Add(new(d.__uid, d.item.permanentId, MobSync.MobRoom(d._level),
                d.cx + d.xr, d.cy + d.yr, gear, treasure, NativeCheckpoint.InRift(d._level), bagItem));
        }
        List<string> plans = [];
        if (game.hero.blueprints is { } blueprints)
            for (int i = 0; i < blueprints.length; i++)
                if (((object?)blueprints.getDyn(i))?.ToString() is { Length: > 0 } key) plans.Add(key);
        journal.Blueprints = plans.ToArray();
        journal.Trial = trial == null ? null : new(trial.__uid, trial.active, trial.retryCount,
            trial.mainDoor?.__uid ?? 0, trial.mainDoor?._closed == true, trial.mainDoor?.locked == true, planChest);
        // The native ATM debits every terminal in this level at once.
        journal.Loan = atm == null || bankDoor == null ? null : new(bankDoor.__uid, game.data.debt,
            bankDoor.totalRepaidAmount, atm.useLeft, atm.locked, bankDoor.broken);
        // The merchant's temporary ItemDrop only exists for the eating
        // animation. The enhanced item is already the mimic's reward.
        if (shops.Eaten.Count != 0)
        {
            remaining.RemoveAll(shops.Eaten.Contains);
            loose.RemoveAll(d => shops.Eaten.Contains(d.Uid));
        }
        journal.Remaining = remaining.ToArray();
        journal.Consumed = used.ToArray();
        journal.Gates = gates.ToArray();
        journal.Payouts = payouts.ToArray();
        journal.Shops = shops.Snapshot();
        journal.FixtureStamp = FixtureSignature(journal.Fixtures);
        journal.Loose = loose.ToArray();
        journal.Prizes = prizes.ToArray();
    }

    // Mark the original objects before initGfx chooses their sprite. Calling
    // open/kill/breakIt would award loot, curse, score and statistics again.
    private static void RestoreConsumed(Game game, RunImage image, bool beforeGraphics)
    {
        if (image.Character is not { } p || p.Map != image.Map ||
            p.Consumed.Length == 0 && p.Gates.Length == 0 && p.Payouts.Length == 0 &&
            !p.LegendaryAltarClaimed && p.Loan is not { Broken: true }) return;
        if (p.LegendaryAltarClaimed) LegendaryAltars.RememberClaim(game, image.Map);
        var used = p.Consumed.ToHashSet();
        foreach (var e in SavedActors(game))
        {
            if (p.LegendaryAltarClaimed && e is LegendaryAltar legend)
            {
                legend.item = null!;
                legend.locked = false;
            }
            if (e is BankMoneyCheckDoor door && p.Loan is { Broken: true } loan && door.__uid == loan.Door)
                door.broken = true;
            if (e is ChallengeZDoor gate && e is not CliffEnigmaZDoor &&
                p.Gates.FirstOrDefault(g => g.Uid == gate.__uid) is { } saved)
            {
                gate.state = saved.Open ? 1 : 2;
                gate.isOpen = saved.Open;
            }
            if (e is CellShrine cells && p.Payouts.FirstOrDefault(s => s.Uid == e.__uid) is { } payout)
            {
                // Do not release any new cells during the native reload,
                // before the inventory and the previous wave are restored.
                cells.cells = payout.Remaining;
                cells.spouting = !beforeGraphics;
                if (!beforeGraphics) RestoreShrineAppearance(cells);
            }
            if (!used.Contains(e.__uid)) continue;
            switch (e)
            {
                case CursedChest cursed:
                    // Each player opens their own chest. Restore the completed
                    // reveal before initGfx, without replaying its curse or loot.
                    cursed.isOpen = true;
                    cursed._targetable = false;
                    cursed.baseWeight = 0;
                    cursed.contents?.resize(0);
                    break;
                case TreasureChest chest:
                    chest.isOpen = true;
                    chest._targetable = false;
                    chest.baseWeight = 0;
                    chest.contents?.resize(0);
                    chest.mobContent?.resize(0);
                    chest.blueprint = null!;
                    break;
                case UpgradeShrine shrine: shrine.item = null!; break;
                case Fountain fountain:
                    fountain.used = true;
                    fountain.darkPow = 1;
                    break;
                case ArmoryButton button:
                    button.isActivated = true;
                    if (!beforeGraphics && button.spr != null) button.deactivate();
                    break;
                case ItemAltar altar when altar is not VaniaAltar: altar.isEnabled = false; break;
                case HiddenGroundBlock floor: floor.item = null!; floor.life = 0; break;
                case HiddenBlock wall: wall.item = null!; wall.life = 0; break;
            }
        }
    }

    private static void RestoreShrineAppearance(CellShrine shrine)
    {
        if (shrine.spr is not { lib: { } lib } sprite || sprite.groupName?.ToString() != "steleCell") return;
        sprite.set(lib, "steleCellBroken".AsHaxeString(), Ref<int>.Null, Ref<bool>.Null);
        if (shrine.cells != 0) return;
        shrine.pText?.set_text("".AsHaxeString());
        shrine.removeAllLights(false);
    }

    private static bool IsLooseScroll(InventItem item) =>
        item.kind is InventItemKind.Consumable && LooseGear.IsScroll(item.getItemKind()?.ToString());

    // Keys, gems and scrolls can drop after the native image was written.
    // Recreate only the original personal pickup, never a shared item.
    private static InventItem? RestoreLoose(LooseGear prize)
    {
        var roll = prize.Gear.Main;
        if (!prize.Treasure && !prize.BagItem && !LooseGear.IsScroll(roll.Kind))
            return GearItems.Restore(prize.Gear);
        var key = roll.Kind.AsHaxeString();
        if (dc.Data.Class.item?.resolve(key, true) == null || prize.Gear.Offhand != null) return null;
        var item = _InventItem.s_fromItem(key, roll.Level);
        if (prize.BagItem) return item?.kind is InventItemKind.BagItem ? item : null;
        if (!prize.Treasure) return item != null && IsLooseScroll(item) ? item : null;
        if (item?.kind is not InventItemKind.PreciousLoot) return null;
        item.overridedMoneyValue = roll.Value;
        return item;
    }

    private static void RestorePersonalDrops(Game game, RunCharacter p)
    {
        var keep = p.Remaining.ToHashSet();
        var existing = new HashSet<int>();
        var usedRacks = SavedActors(game).OfType<ArmoryButton>().Where(b => b.isActivated).ToArray();
        foreach (var d in SavedActors(game).OfType<ItemDrop>().ToArray())
        {
            if (SharedDrops.IsShared(d)) continue;
            if (!keep.Contains(d.__uid)) { d.destroy(); continue; }
            if (d.inArmory && usedRacks.Any(b => WorldSync.SameRuntimeObject(b._level, d._level) &&
                WorldSync.SameRuntimeObject(d._level.map.getRoomAt(b.cx, b.cy), d._level.map.getRoomAt(d.cx, d.cy))))
            {
                // The native armory releases one column immediately and
                // destroys the others on delayed callbacks. Never reopen
                // the selector or retain another column during that delay.
                var released = p.Loose.FirstOrDefault(x => x.Uid == d.__uid && x.Permanent == d.item?.permanentId);
                if (released == null) { d.destroy(); continue; }
                d.inArmory = false;
                d.hasGravity = true;
                d.deinterlaceBumpStrength = 0.5;
                d.allowSale = released.Gear.AllowSale;
                d.setPosCase((int)released.X, (int)released.Y, released.X % 1, released.Y % 1);
            }
            if (d.item != null) existing.Add(d.item.permanentId);
        }
        var items = game.hero.inventory.items;
        for (int i = 0; i < items.length; i++)
            if (items.getDyn(i) is InventItem item) existing.Add(item.permanentId);
        foreach (var prize in p.Loose)
        {
            if (!keep.Contains(prize.Uid) || prize.Permanent < 0 || !existing.Add(prize.Permanent)) continue;
            var layer = NativeCheckpoint.Layers(game).FirstOrDefault(l => l?.map != null &&
                NativeCheckpoint.InRift(l) == prize.InRift && MobSync.MobRoom(l) == prize.Room);
            if (layer == null || prize.X < 0 || prize.Y < 0 || prize.X >= layer.map.wid ||
                prize.Y >= layer.map.hei || RestoreLoose(prize) is not { } restored) continue;
            restored.permanentId = prize.Permanent;
            bool armory = false;
            var drop = new ItemDrop(layer, (int)prize.X, (int)prize.Y, restored, false, ref armory);
            drop.init();
            if (drop.destroyed) continue;
            if (prize.Gear.Healing) SharedDrops.MarkPaidFood(drop);
            drop.allowSale = prize.Gear.AllowSale;
            drop.setPosCase((int)prize.X, (int)prize.Y, prize.X % 1, prize.Y % 1);
        }
    }

    private static int Flasks(Game g) =>
        g.hero.mainSkillsManager?.getMainSkill(Heal.Class) is Heal h ? h.get_healings() : -1;

    private static byte[] InventoryBytes(Inventory inventory)
    {
        // A standalone object graph has no User, Game, level, save header or
        // global serializer sequence. Never swap the live session's UID counter.
        var writer = new dc.hxbit.Serializer();
        writer.beginSave();
        writer.addKnownRef(inventory.ToVirtual<virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_>());
        return writer.endSave(Ref<int>.Null).AsSpan().ToArray();
    }

    private static RecentHero ReadCharacter(Active a, Game g, bool inventoryChanged)
    {
        var hero = g.hero;
        var journal = a.Journal;
        if (inventoryChanged || journal.Bytes == null)
        {
            journal.Bytes = InventoryBytes(hero.inventory);
            RecordPersonalRewards(g, journal);
        }
        journal.X = hero.cx;
        journal.Y = hero.cy;
        journal.Malaise = g.data.heroInfection;
        journal.MovedAt = Now + 2400;
        var body = WorldSync.ResumeBody(g);
        // A spectator's last stable platform belongs to their camera target.
        if (body == null && !WorldSync.IsLocalPlayerDowned() && hero.lastStablePt is { } stable &&
            DownedAnchor.UsePreviousPlatform(new MobSync.LevelTerrain(g.curLevel.map),
                (hero.cx + hero.xr) * 24, (hero.cy + hero.yr) * 24, Ghost.FatalFallRecovery.IsFalling(hero),
                stable.cx, stable.cy, out var platform))
            body = new(MobSync.MobRoom(g.curLevel), platform.X, platform.Y, NativeCheckpoint.InRift(g.curLevel));
        var p = new RunCharacter(a.Map, body?.Room ?? MobSync.MobRoom(g.curLevel),
            body?.X ?? (hero.cx + hero.xr) * 24, body?.Y ?? (hero.cy + hero.yr) * 24, WorldSync.IsLocalPlayerDowned(),
            hero.life, hero.maxLife, hero.cells, Math.Max(0, g.user.userStats?.cellsSpent ?? 0),
            g.data.money, g.data.killCount, g.data.maxKillCount, hero.curseCounter, Flasks(g), g.data.itemPermaId,
            journal.Bytes, journal.Remaining)
        {
            Consumed = journal.Consumed, Gates = journal.Gates, Payouts = journal.Payouts, Loose = journal.Loose,
            LegendaryAltarClaimed = LegendaryAltars.Claimed(g, a.Map),
            Shops = journal.Shops,
            Blueprints = journal.Blueprints, Prizes = journal.Prizes,
            Deferred = MobSync.DeferredDeaths(a.Map, a.Net.id),
            InRift = body?.InRift ?? NativeCheckpoint.InRift(g.curLevel),
            ExitSequence = a.Net.LastExitSequence,
            Trial = journal.Trial,
            Loan = journal.Loan, PerkResets = g.data.perkResetCount,
            CursePeak = hero.curCurseMaxReached,
            QueenRescueSpent = SpentQueenRescue(g),
            ThroneCleared = g.curLevel.map?.id?.ToString() == "Throne" && EncounterRules.ThroneCleared(a.Encounter(g.curLevel)),
            UsedElixir = CollectorRecovery.Empowered(g),
            Malaise = journal.Malaise,
            Hearts = (hero.activeSkillsManager as dc.tool.hero.activeSkills.RichterActiveSkillsManager)?.hearts,
            Flawless = hero.noDamageDuringBossBattle
        };
        return new(a.Net.Account, a.Host, a.Slot, a.Stamp, a.Incarnation, DateTime.UtcNow.Ticks, p);
    }

    private static RunCopy? WithCharacter(Active a, Game g, Guid point)
    {
        var basis = a.Staged ?? a.Anchor;
        if (basis == null || basis.Image.Map != a.Map || g.hero?.inventory == null || g.hero.life <= 0 ||
            !WorldSync.SameRuntimeObject(g.hero, WorldSync.me) || a.Slot != Slot ||
            MobSync.ChoosingScroll(g)) return null;
        var patch = ReadCharacter(a, g, true);
        var updated = patch.Apply(basis);
        return updated with
        {
            Image = updated.Image with
            {
                Point = point, Party = [new(a.Net.Account, a.Slot, a.Net.id, point)]
            }
        };
    }

    private static void TrackCharacter(Active a, Game g)
    {
        var state = a.Journal;
        if (Now < state.Next || a.Incarnation == Guid.Empty ||
            (a.Staged ?? a.Anchor)?.Image.Map != a.Map && g.hero is not dc.en.hero.Richter) return;
        state.Next = Now + 400;
        // A write attempt is not a durable change. After a temporary file
        // lock, retry even if the player stands still. Sample the latest
        // stable hero rather than publishing a stale purchase or pickup.
        bool retry = state.Write is { IsCompletedSuccessfully: true } done && !done.Result;
        if (retry && Now < state.RetryAt) return;
        if (g.hero is not { destroyed: false, life: > 0, inventory.items: { } items } h ||
            !WorldSync.SameRuntimeObject(h, WorldSync.me) || g.data == null || g.user == null ||
            g.curCine != null && !WorldSync.IsLocalPlayerDowned() || MobSync.ChoosingScroll(g) ||
            !SharedDrops.CanCheckpoint(a.Net)) return;
        var fingerprint = new HashCode();
        fingerprint.Add(HashCode.Combine(h.life, h.maxLife, h.cells, h.curseCounter, g.data.money,
            g.data.killCount, WorldSync.IsLocalPlayerDowned(), Flasks(g)));
        fingerprint.Add(g.user.userStats?.cellsSpent);
        fingerprint.Add(g.user.userStats?.normalChestOpened);
        fingerprint.Add(g.user.userStats?.cursedChestOpened);
        fingerprint.Add(g.data.maxKillCount);
        fingerprint.Add(h.curCurseMaxReached);
        if (g.user.userStats is { } stats)
            fingerprint.Add((stats.timedDoorChallSucceeded, stats.timedDoorChallFailed,
                stats.perfectKillsChallSucceeded, stats.perfectKillsChallFailed));
        fingerprint.Add(h.blueprints?.length);
        fingerprint.Add(MobSync.PendingCount);
        foreach (var layer in NativeCheckpoint.Layers(g))
            fingerprint.Add(layer.savedEntities?.length);
        fingerprint.Add(g.data.itemPermaId);
        fingerprint.Add(a.Map);
        fingerprint.Add(a.Net.LastExitSequence);
        // MIChallengeRoom is in savedEntities but has no per-class bucket.
        // Native start/end always toggle this flag along with both lock lists.
        // Re-read the trial in RecordPersonalRewards on either edge.
        fingerprint.Add(h.pauseInfection);
        fingerprint.Add(g.data.perkResetCount);
        fingerprint.Add(g.data.debt);
        fingerprint.Add(SpentQueenRescue(g));
        fingerprint.Add(LegendaryAltars.Claimed(g, a.Map));
        fingerprint.Add(CollectorRecovery.Empowered(g));
        if (h.activeSkillsManager is dc.tool.hero.activeSkills.RichterActiveSkillsManager richter)
            fingerprint.Add(richter.hearts);
        fingerprint.Add(NativeCheckpoint.InRift(g.curLevel));
        fingerprint.Add(MobSync.MobRoom(g.curLevel));
        for (int i = 0; i < items.length; i++)
        {
            if (items.getDyn(i) is not InventItem item) continue;
            fingerprint.Add(HashCode.Combine(item.__uid, item.posID, item.permanentId, item.ammo,
                item.getRawItemLevel(), item.affixes?.length));
        }
        int signature = fingerprint.ToHashCode();
        bool changed = retry || signature != state.Fingerprint || FixtureSignature(state.Fixtures) != state.FixtureStamp;
        // Do not serialize inventory on every 5 BC infection tick. Record
        // cures promptly and sample passive drift at the position rate.
        double malaise = g.data.heroInfection;
        bool cured = malaise < state.Malaise && (malaise == 0 || state.Malaise - malaise >= 5);
        if (!changed && !cured && (Now < state.MovedAt ||
            state.X == h.cx && state.Y == h.cy && malaise == state.Malaise)) return;
        var hero = ReadCharacter(a, g, changed);
        state.Write = RunFiles.WriteRecent(a.File, hero);
        state.Failures = retry ? Math.Min(4, state.Failures + 1) : 0;
        state.RetryAt = Now + (500L << state.Failures);
        state.Fingerprint = signature;
    }

    private static void RestoreCharacter(Game game, RunImage image)
    {
        // The native loader shows the balance for any positive debt. Breaking
        // the exit keeps that number, but its penalty is already settled.
        if (image.Level == "Bank" && image.Character?.Loan == null && game.data.debt > 0 &&
            game.hud is { } hud && SavedActors(game).OfType<BankMoneyCheckDoor>().Any(d => d.broken))
        {
            bool visible = false;
            hud.setDebtCountVisibility(ref visible);
        }
        if (image.Character is not { } p)
        {
            foreach (var e in SavedActors(game))
            {
                if (e is CellShrine { spouting: true } shrine) RestoreShrineAppearance(shrine);
                if (e is dc.en.ShopMimicManager mimic) SharedDrops.RestoreMimicPurchase(mimic);
            }
            return;
        }
        var h = game.hero;
        var inv = h.inventory;
        if (!p.Valid || p.Hearts.HasValue != (h is dc.en.hero.Richter))
            throw new InvalidDataException("Invalid personal recovery record");
        var reader = new dc.hxbit.Serializer();
        reader.beginLoad(dc.haxe.io.Bytes.Create((byte[])p.Inventory.Clone()), Ref<int>.Null);
        var saved = reader.getRef(Inventory.Class, inv.getCLID()) as Inventory;
        reader.endLoad();
        if (saved?.items == null) throw new InvalidDataException("Missing inventory");
        // Use the native paired-weapon clone. Object ids in the standalone
        // stream may already be in use elsewhere in this floor's object graph.
        game.data.itemPermaId = Math.Max(game.data.itemPermaId, p.NextItemId);
        var copy = saved.clone();
        // InventItem.clone filters affixes through the current generation
        // rules, which can strip a purchased item's modifiers. Keep the
        // clone's fresh object identities and native pairing, but restore
        // the actual lists in their original order, including duplicates.
        for (int i = 0; i < saved.items.length && i < copy.items.length; i++)
        {
            if (saved.items.getDyn(i) is not InventItem original ||
                copy.items.getDyn(i) is not InventItem restored) continue;
            restored.affixes = original.affixes.copy();
            restored.inactiveAffixes = original.inactiveAffixes.copy();
            restored.ammo = original.ammo;
            restored.overridedMoneyValue = original.overridedMoneyValue;
        }
        inv.items = copy.items;
        // Capacity belongs to the initialized hero, not the item stream.
        // An unattached Inventory has a sentinel capacity of 99999, which
        // also makes getBackpackWeapon look at the wrong slot.
        inv.onReload();
        if (h.blueprints is { } plans)
        {
            plans.resize(0);
            foreach (var plan in p.Blueprints) plans.push(plan.AsHaxeString());
        }
        h.onEquipedItemsChange(Ref<bool>.Null, Ref<bool>.Null, Ref<bool>.Null);
        game.data.cells = h.cells = p.Cells;
        game.data.money = p.Money;
        if (p.PerkResets is int resets) game.data.perkResetCount = resets;
        game.data.killCount = p.Kills;
        game.data.maxKillCount = p.MaxKills;
        if (p.Flasks >= 0 && h.mainSkillsManager?.getMainSkill(Heal.Class) is Heal heal)
            heal.set_healings(p.Flasks);
        // The journal can be newer than the level save. HUD.initItems reads
        // flasks, money and both kill counters, including no-hit door thresholds.
        h.hudInitItems();
        h.hudSetCells(p.Cells);
        RestoreCurse(game, p);
        if (p.Malaise is double value && value != game.data.heroInfection)
            h.setInfection(value, false);
        h.oldLife = h.life = Math.Clamp(p.Life, 1, Math.Max(1, h.maxLife));
        if (p.Hearts is int hearts && h.activeSkillsManager is dc.tool.hero.activeSkills.RichterActiveSkillsManager manager)
        {
            manager.set_hearts(Math.Min(hearts, dc.tool.hero.activeSkills.RichterActiveSkillsManager.Class.MAX_HEARTS));
            foreach (var altar in SavedActors(game).OfType<VaniaAltar>().ToArray())
            {
                if (altar is not { isEnabled: true, item: { } item }) continue;
                for (int i = 0; i < inv.items.length; i++)
                    if (inv.items.getDyn(i) is InventItem key && key.getItemKind().ToString() == item.getItemKind().ToString())
                    {
                        altar.disable(false);
                        break;
                    }
            }
            return; // The temporary map was regenerated, not read from disk.
        }
        if (p.Map != image.Map) return;
        RestoreConsumed(game, image, beforeGraphics: false);
        if (p.Shops != null) RestoreMarket(game, p.Shops);
        if (p.Trial != null && image.Level == "Bank") RestoreBankTrial(game, p.Trial);
        if (p.Loan != null && image.Level == "Bank") RestoreBankLoan(game, p.Loan);
        RestorePersonalDrops(game, p);
        RestoreGroundPrizes(game, p);
    }

    // Hero.init and initGfx have already restored the older checkpoint.
    // Death prevention checks the affect, not the number displayed by the tip.
    private static void RestoreCurse(Game game, RunCharacter p)
    {
        const int cursed = 32;
        var hero = game.hero;
        game.data.curseCounter = hero.curseCounter = p.Curse;
        hero.curCurseMaxReached = p.Curse == 0 ? 0 : p.CursePeak ?? p.Curse;
        if (p.Curse == 0)
        {
            // endCurse would grant credit and possibly heal a second time.
            if (hero.hasAffect(cursed)) hero.removeAllAffects(cursed);
            if (hero.curseLabel is { } tip)
            {
                tip.destroyed = true;
                hero.curseLabel = null;
            }
            return;
        }

        // Match Hero.init without reapplying curse multipliers or the popup.
        if (!hero.hasAffect(cursed)) hero.setAffectS(cursed, 99999, Ref<double>.Null, null);
        if (hero.curseLabel is { destroyed: true }) hero.curseLabel = null;
        hero.reduceCurse(0); // A positive count only rebuilds the native tip.
    }

    // Repayment and breaking the door both retire the terminals, even if
    // debt is still positive. Restore the result without charging or cursing
    // the player a second time.
    private static void RestoreBankLoan(Game game, BankLoan loan)
    {
        var door = SavedActors(game).OfType<BankMoneyCheckDoor>().FirstOrDefault(d => d.__uid == loan.Door);
        if (door == null) return;
        game.data.debt = loan.Debt;
        door.totalRepaidAmount = loan.Repaid;
        foreach (var atm in SavedActors(game).OfType<BankATMButton>())
        {
            if (!WorldSync.SameRuntimeObject(atm._level, door._level)) continue;
            atm.useLeft = loan.Remaining;
            atm.locked = loan.Locked;
        }
        if (loan.Locked)
        {
            door.locked = false;
            if (door._closed) door.openFast(1, null);
            if (loan.Broken) door.applyPermanentlyOpen();
            door.disableBar();
        }
        if (game.hud is not { debtCount: { } count } hud) return;
        bool show = !loan.Locked && loan.Debt > 0, immediate = true;
        count.setValue(loan.Debt, ref immediate);
        hud.setDebtCountVisibility(ref show);
    }

    // A process crash only leaves the last floor save plus a personal journal.
    // Restore the restrictions that belong to that position without starting
    // another challenge, awarding its chest again or teleporting the hero.
    private static void RestoreBankTrial(Game game, BankTrial saved)
    {
        var room = SavedActors(game).OfType<dc.en.MIChallengeRoom>().FirstOrDefault(r => r.__uid == saved.Uid);
        if (room == null || !WorldSync.SameRuntimeObject(room.hero, game.hero)) return;
        room.retryCount = saved.Retries;
        if (saved.Active != room.active)
        {
            if (saved.Active) room.lockHeroInventory();
            else room.unlockHeroInventory();
            game.hero.setPauseInfection(saved.Active);
            room.active = saved.Active;
        }
        // The original closeDoor searches the hero's current room. At this
        // point the hero can still be at the bank entrance or spectating.
        if (saved.Door != 0 && SavedActors(game).OfType<dc.en.inter.door.BossDoor>()
            .FirstOrDefault(d => d.__uid == saved.Door && WorldSync.SameRuntimeObject(d._level, room._level)) is { } door)
        {
            room.mainDoor = door;
            NativeCheckpoint.RestoreDoor(door, saved.Closed, saved.Locked);
        }
        if (saved.PlanChest != 0 && SavedActors(game).OfType<TreasureChest>()
            .FirstOrDefault(c => c.__uid == saved.PlanChest) is { isOpen: false, blueprint: null } chest)
            chest.addBlueprint("Banker".AsHaxeString());
    }

    // Following a teammate changes game.curLevel. The actual body stays in
    // the room where it fell. Use the native spectator switch without opening
    // a door, saving the camera position or replaying an interaction.
    private static void RestorePosition(Game game, RunImage image, ResumeNotice go)
    {
        bool transfer = NativeCheckpoint.Rift(game.curLevel) != go.Rift;
        if (transfer)
        {
            // This door was already voted through. Use the locally loaded
            // paired sublevel, never generate a new Challenge as a biome.
            var destination = go.Rift == 0 ? NativeCheckpoint.Floor(game.curLevel) :
                ChallengeRift.OtherSide(game.curLevel, "Challenge");
            if (destination == null || NativeCheckpoint.Rift(destination) != go.Rift ||
                MobSync.ComputeLevelIdentityToken(NativeCheckpoint.Floor(destination)) != go.Map)
                throw new InvalidDataException("Rift does not belong to this floor");
            bool save = false, animate = false;
            game.activateSubLevel(destination.map, null, ref save, ref animate);
            if (!WorldSync.SameRuntimeObject(game.curLevel, destination))
                throw new InvalidDataException("Rift transfer did not complete");
        }
        bool same = image.SameSide(go.Map, go.Rift, go.ExitSequence, go.RichterReturn);
        RunPosition? pos;
        if (!same && image.IsDown && image.Map == go.Map && go.Rift == 0 &&
            go.RichterReturn > 0 && go.RichterReturn == go.ExitSequence)
        {
            // A missed Richter visit ends at the cage, not the nearest
            // challenge rift (which can be elsewhere in this same castle).
            if (SavedActors(game).OfType<ExitToRichterCastle>().FirstOrDefault() is not { } gate) return;
            pos = new(MobSync.MobRoom(gate._level), (gate.cx + .5) * 24, (gate.cy + 1) * 24);
        }
        else
        {
            if (go.Rift != 0 || transfer || !same && image.Map == go.Map)
                RestoreRiftReturn(game, go.Rift == 0);
            if (!same) return;
            pos = image.Character is { } p
                ? new RunPosition(p.Room, p.X, p.Y, p.InRift) : image.Body;
        }
        if (pos is not { Valid: true }) return;
        var layer = NativeCheckpoint.Layers(game).FirstOrDefault(l => l is { destroyed: false, map: not null } &&
            MobSync.ComputeLevelIdentityToken(l) == (go.Rift > 0 ? go.Rift : go.Map) && MobSync.MobRoom(l) == pos.Room);
        if (layer == null) return;
        var terrain = new MobSync.LevelTerrain(layer.map);
        bool supported = DownedAnchor.TryFloor(terrain, pos.X, pos.Y, true, out var floor);
        if (image.Character?.Trial is { Active: true } trial && layer.map.id.ToString() == "Bank")
        {
            var start = SavedActors(game).OfType<HiddenTrigger>().FirstOrDefault(t =>
                WorldSync.SameRuntimeObject(t._level, layer) && t.genericEventId?.ToString() == "bank_entranceMIChallenge");
            var room = supported ? layer.map.getRoomAt(floor.Cx, floor.Cy) : null;
            bool inside = room?.tplName?.ToString()?.StartsWith("MI_", StringComparison.Ordinal) == true;
            // Jumping across the start can leave lastStablePt on the locked
            // side of the door. Both sides share the same entrance room.
            if (inside && start != null && trial.Closed &&
                WorldSync.SameRuntimeObject(room, layer.map.getRoomAt(start.cx, start.cy)) &&
                SavedActors(game).OfType<dc.en.inter.door.BossDoor>().FirstOrDefault(d =>
                    d.__uid == trial.Door && WorldSync.SameRuntimeObject(d._level, layer)) is { } gate)
                inside = Math.Sign(floor.Cx - gate.cx) == Math.Sign(start.cx - gate.cx);
            // Place the hero inside without re-triggering a retry or
            // returning to the bank entrance with weapons still disabled.
            if (!inside && start != null)
                supported = DownedAnchor.TryFallReturn(terrain, start.cx, start.cy, out floor);
        }
        if (!supported) return;
        if (!WorldSync.SameRuntimeObject(game.curLevel, layer))
        {
            bool save = false, animate = false;
            game.activateSubLevel(layer.map, null, ref save, ref animate);
            if (!WorldSync.SameRuntimeObject(game.curLevel, layer)) return;
        }
        game.hero.cancelVelocities();
        DownedPlacement.Place(game.hero, floor.X, floor.Y);
    }

    private static void RestoreRiftReturn(Game game, bool returning)
    {
        // Level.hide records the position *before* a layer swap. A guest
        // who missed the vote may have been on the other side of the map.
        // Use the local portal, just as if they had entered on that tile.
        var parent = NativeCheckpoint.Floor(game.curLevel);
        if (parent.entities is not { } list) return;
        for (int i = 0; i < list.length; i++)
        {
            if (list.getDyn(i) is not Portal { destroyed: false } portal ||
                portal.destMap?.id?.ToString() != "Challenge") continue;
            parent.lastHeroCX = portal.cx;
            parent.lastHeroCY = portal.cy;
            if (returning)
            {
                game.hero.cancelVelocities();
                game.hero.setPosCase(portal.cx, portal.cy, .5, 1);
                parent.viewport?.track(game.hero, true);
            }
            return;
        }
    }
}

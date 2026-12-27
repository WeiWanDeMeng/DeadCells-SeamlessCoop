using dc.en.inter;
using dc.level;
using dc.pr;
using dc.tool;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Mobs.Bosses;
using MimicHost = dc.en.ShopMimicManager;

namespace SeamlessCoop;

internal static partial class RunResume
{
    // Several classes (including Fountain) have no entitiesByClass entry.
    // Remember just these fixtures on the usual savedEntities pass. A free
    // restock need not change the actor count, and a fountain can end at
    // exactly the previous HP and flask count.
    private static int FixtureSignature(List<dc.Entity> fixtures)
    {
        var signature = new HashCode();
        foreach (var e in fixtures)
        {
            if (e.destroyed) continue;
            signature.Add(e.__uid);
            switch (e)
            {
                case Fountain f: signature.Add(f.used); break;
                case CursedChest c: signature.Add((c.isOpen, c.contents?.length)); break;
                case ArmoryButton b: signature.Add(b.isActivated); break;
                case BankATMButton t: signature.Add((t.useLeft, t.locked)); break;
                case ShopReroll r: signature.Add((r.remainUses, r.visible)); break;
                case ShopBooth b: signature.Add(b.item?.__uid); break;
                case MimicHost s: signature.Add((s.rewards?.length, s.mob?.life, s.mob?.hasShot)); break;
            }
        }
        return signature.ToHashCode();
    }

    private static MerchantData? MerchantAt(dc.Entity e) =>
        e._level?.map?.getRoomAt(e.cx, e.cy)?.merchant;

    private sealed class ShopJournal
    {
        private readonly List<int> _categories = [];
        private readonly List<ShopRefresh> _rolls = [];
        private readonly List<ShopWare> _wares = [];
        private readonly List<int> _sellers = [];
        private readonly List<MimicSale> _mimics = [];
        internal readonly HashSet<int> Eaten = [];

        internal void Observe(dc.Entity actor)
        {
            switch (actor)
            {
                case Merchant:
                    _sellers.Add(actor.__uid);
                    break;
                case MimicHost s:
                    if (s.itemToEat is { } prop) Eaten.Add(prop.__uid);
                    if (s.mob is { destroyed: true } or { life: <= 0 }) break;
                    _sellers.Add(s.__uid);
                    if (s.rewards is { length: 1 or 2 } loot && loot.getDyn(0) is InventItem prize)
                        _mimics.Add(new(s.__uid, prize.__uid, loot.length, s.mob?.cx ?? s.cx,
                            s.mob?.cy ?? s.cy, s.mob?.life ?? 0, s.mob?.maxLife ?? 0, s.mob?.hasShot == true,
                            GearItems.ReadRoll(prize), prize.get_pairedItem() is { } off ? GearItems.ReadRoll(off) : null));
                    break;
                case ShopCategory or OldShopCategory: _categories.Add(actor.__uid); break;
                case ShopReroll r:
                    _rolls.Add(new(r.__uid, r.remainUses, r.visible, r.cat?.ToString(), r.oldCat,
                        MerchantAt(r)?.items?.length ?? 0));
                    break;
                case ShopBooth { item: { } item } b:
                    _wares.Add(new(b.__uid, MerchantAt(b)?.__uid ?? 0, b.cx, b.cy, item.__uid,
                        b.price, GearItems.ReadRoll(item)));
                    break;
            }
        }

        // Empty means sold out. Null is reserved for older local records.
        internal Market Snapshot() => new(_categories.ToArray(), _rolls.ToArray(), _wares.ToArray())
        {
            Sellers = _sellers.ToArray(), Mimics = _mimics.ToArray()
        };
    }

    private static virtual_cat_i_oldCat_p_? StockItem(object? row) =>
        row as virtual_cat_i_oldCat_p_ ?? (row as HaxeDynObj)?.ToVirtual<virtual_cat_i_oldCat_p_>();

    // The level already contains the complete pre-generated stock. Recover
    // the exact original objects, including the pairing of two-handed gear.
    // Never call onActivate/buy: that would charge, grant or trigger a mimic.
    private static void RestoreMarket(Game game, Market market)
    {
        var original = new Dictionary<int, (Level Layer, MerchantData Shop)>();
        var shown = new HashSet<int>();
        var counters = new List<(ShopReroll Button, ShopRefresh Saved)>();
        var actors = SavedActors(game).Where(e => e is ShopBooth or ShopReroll or ShopCategory
            or OldShopCategory or Merchant or MimicHost).ToArray();
        foreach (var actor in actors)
        {
            if (MerchantAt(actor) is { } m) original.TryAdd(m.__uid, (actor._level, m));
            switch (actor)
            {
                case Merchant when market.Sellers != null && !market.Sellers.Contains(actor.__uid):
                    actor.destroy();
                    break;
                case MimicHost s when market.Sellers != null && !market.Sellers.Contains(s.__uid):
                    // The reward is already accounted for in the journal.
                    // Remove a stale native enemy without replaying onDie.
                    if (s.mob is { destroyed: false, life: > 0 } old) old.destroy();
                    s.destroy();
                    break;
                case ShopCategory or OldShopCategory:
                    if (!market.Categories.Contains(actor.__uid)) actor.destroy();
                    break;
                case ShopReroll b:
                    if (market.Refreshes.FirstOrDefault(r => r.Uid == b.__uid) is not { } r)
                    {
                        b.destroy();
                        break;
                    }
                    b.cat = r.Category?.AsHaxeString()!;
                    b.oldCat = r.OldCategory;
                    b.remainUses = r.Uses;
                    b.visible = r.Visible;
                    counters.Add((b, r));
                    break;
                case ShopBooth b:
                    // Booth entity ids change after a previous restoration.
                    // The underlying local item id stays the same.
                    if (market.Wares.FirstOrDefault(w => w.Item == b.item?.__uid &&
                        w.X == b.cx && w.Y == b.cy && (w.Merchant != 0
                            ? MerchantAt(b)?.__uid == w.Merchant : b.__uid == w.Uid)) is { } keep)
                        shown.Add(keep.Uid);
                    else b.destroy();
                    break;
            }
        }

        foreach (var sale in market.Mimics)
            if (actors.OfType<MimicHost>().FirstOrDefault(s => s.__uid == sale.Manager) is { destroyed: false } s)
                RestoreMimic(game, s, sale, actors);

        foreach (var w in market.Wares)
        {
            if (shown.Contains(w.Uid) || !original.TryGetValue(w.Merchant, out var data) ||
                data.Shop.items is not { } pool || data.Layer.map.getRoomAt(w.X, w.Y)?.merchant?.__uid != w.Merchant)
                continue;
            for (int j = 0; j < pool.length; ++j)
            {
                if (StockItem((object?)pool.getDyn(j))?.i is not { } item || item.__uid != w.Item ||
                    item.getItemKind()?.ToString() != w.Roll.Kind) continue;
                GearItems.ApplyRoll(item, w.Roll);
                var booth = new ShopBooth(data.Layer, w.X, w.Y, item, w.Price);
                booth.init();
                break;
            }
        }
        foreach (var (b, r) in counters)
        {
            if (MerchantAt(b)?.items is not { } pool) continue;
            // A single key can appear in several categories. Remove only
            // the rows the native selector would have consumed, in order.
            for (int index = 0; index < pool.length && pool.length > r.Stock;)
            {
                if (StockItem((object?)pool.getDyn(index)) is { } row && b.isValidItem(row))
                    pool.splice(index, 1);
                else ++index;
            }
        }
    }

    private static void RestoreMimic(Game game, MimicHost s, MimicSale sale, dc.Entity[] actors)
    {
        var merchant = MerchantAt(s);
        var seller = actors.OfType<Merchant>().FirstOrDefault(e =>
            merchant != null && MerchantAt(e)?.__uid == merchant.__uid);
        if (s.mob is not { destroyed: false, life: > 0 })
        {
            // initMob needs the actual enhanced reward and may inspect its
            // weapon kind. Reuse a local stock object, never an inventory
            // item or the animation prop. setItemReward would upgrade twice.
            InventItem? reward = s.rewards?.length > 0 ? s.rewards.getDyn(0) as InventItem : null;
            reward ??= actors.OfType<ShopBooth>().FirstOrDefault(b => b.item?.__uid == sale.Item)?.item;
            if (reward == null && merchant?.items is { } stock)
                for (int j = 0; j < stock.length; ++j)
                    if (StockItem((object?)stock.getDyn(j))?.i is { } item && item.__uid == sale.Item)
                    {
                        reward = item;
                        break;
                    }
            if (reward == null || reward.getItemKind()?.ToString() != sale.Reward.Kind)
                throw new InvalidDataException("Missing original mimic purchase");
            reward.setItemLevel(sale.Reward.Level);
            GearItems.ApplyRoll(reward, sale.Reward);
            if (sale.Pair != null && reward.get_pairedItem() is { } other)
            {
                other.setItemLevel(sale.Pair.Level);
                GearItems.ApplyRoll(other, sale.Pair);
            }
            s.hero = game.hero;
            s.itemToEat = null!;
            s.rewards!.resize(0);
            for (int i = 0; i < sale.Count; i++) s.rewards.push(reward);
            if (sale.MaxLife == 0 && seller != null) s.initMob(seller.cx, seller.cy);
            else s.initMob(sale.X, sale.Y);
        }
        if (seller is { destroyed: false }) seller.destroy();
        SharedDrops.RestoreMimicPurchase(s);
        if (s.mob is not { destroyed: false } mob || sale.MaxLife == 0) return;
        mob.hasShot = sale.Shot;
        // This is a personal encounter. Its native constructor randomizes
        // maximum HP on each spawn, even with the same difficulty and seed.
        BossHpScaling.SetMaximum(mob, sale.MaxLife);
        mob.oldLife = mob.life = Math.Min(sale.Life, sale.MaxLife);
    }
}

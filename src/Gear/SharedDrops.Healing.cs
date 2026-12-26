using System.Runtime.CompilerServices;
using dc.en.inter;
using dc.pr;
using dc.tool;
using SeamlessCoop.Mobs.MobsSynchronization;
using Serilog;

namespace SeamlessCoop;

internal sealed partial class SharedDrops
{
    // Level creation can precede the first multiplayer tick, including in a
    // side room. Only native drops enter the queue, never our replica actors.
    private sealed class HealingQueue
    {
        internal readonly List<ItemDrop> Pending = [];
        internal readonly List<InventItem> Purchases = [];
        internal readonly HashSet<int> PrivateDrops = [];
    }

    private static readonly ConditionalWeakTable<Level, HealingQueue> HealingByLevel = new();
    [ThreadStatic] private static ShopBooth? _shop;

    // The mimic drops the same item reference twice. Only one copy is
    // personal. After a load there was no shop activation in this process.
    internal static void RestoreMimicPurchase(dc.en.ShopMimicManager manager)
    {
        if (manager.mob is not { destroyed: false, life: > 0 } || manager.rewards is not { length: 2 } rewards ||
            rewards.getDyn(0) is not InventItem item || !GearItems.Healing(item)) return;
        var queue = HealingByLevel.GetOrCreateValue(manager._level);
        if (!queue.Purchases.Any(p => Same(p, item))) queue.Purchases.Add(item);
    }

    internal static bool IsPaidFood(ItemDrop drop) => drop._level != null &&
        HealingByLevel.TryGetValue(drop._level, out var queue) && queue.PrivateDrops.Contains(drop.__uid);

    internal static void MarkPaidFood(ItemDrop drop) =>
        HealingByLevel.GetOrCreateValue(drop._level).PrivateDrops.Add(drop.__uid);

    private static void InstallHealingDrops()
    {
        // Ordinary wares live on ShopBooth. A mimic also makes a temporary
        // ItemDrop for its eating animation when the customer pays.
        Hook_ShopBooth.onActivate += (orig, booth, hero, held) =>
        {
            var previous = _shop;
            _shop = booth;
            try { orig(booth, hero, held); }
            finally { _shop = previous; }
        };
        Hook_ItemDrop.replaceItem += (orig, drop, item) =>
        {
            try
            {
                if (_shop == null && LobbySession.NetRef is { IsAlive: true, HasRemote: true } &&
                    !drop.destroyed && drop.item != null && item != null)
                    GearItems.KeepFoodProperties(drop.item, item);
            }
            catch (Exception ex) { Log.Warning(ex, "[Drops] preserving food properties"); }
            orig(drop, item);
        };
        Hook_ItemDrop.init += (orig, drop) =>
        {
            orig(drop);
            if (RunResume.Restoring || _current?._creating == true || drop.destroyed || drop.inArmory ||
                LobbySession.NetRef is not { IsAlive: true, HasRemote: true } || drop._level is not { } level) return;
            try
            {
                if (!GearItems.Healing(drop.item)) return;
                var queue = HealingByLevel.GetOrCreateValue(level);
                if (_shop != null)
                {
                    // A mimic pays out the original InventItem twice. Keep the
                    // purchased portion private and share only the bonus.
                    if (_shop.item != null) queue.Purchases.Add(_shop.item);
                    return;
                }
                int paid = queue.Purchases.FindIndex(item => Same(item, drop.item));
                if (paid >= 0)
                {
                    queue.Purchases.RemoveAt(paid);
                    queue.PrivateDrops.Add(drop.__uid);
                    return;
                }
                // Loot from a delayed kill can land after we left the room.
                if (Live is { _level: not null } s && s._map == MobsSynchronization.ComputeLevelIdentityToken(level))
                    s._candidates.Add(drop);
                else queue.Pending.Add(drop);
            }
            catch (Exception ex) { Log.Warning(ex, "[Drops] tracking healing item"); }
        };
    }

    private void DrainHealingDrops(Level level)
    {
        if (!HealingByLevel.TryGetValue(level, out var queue) || queue.Pending.Count == 0) return;
        _candidates.AddRange(queue.Pending);
        queue.Pending.Clear();
    }
}

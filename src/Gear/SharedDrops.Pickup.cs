using dc.en;
using dc.en.inter;
using dc.ui;
using dc.ui.pause;
using HaxeProxy.Runtime;
using Serilog;

namespace SeamlessCoop;

internal sealed partial class SharedDrops
{
    private DropEvent? _pending;
    private long _retryAt;
    private readonly DropSettlements _settlements = new();
    private bool _longPress;
    private ItemDrop? _executing;
    private (DefaultPause Menu, ItemDrop Drop)? _backpackSwap;
    private PickChoice? _choice;

    // The pause menu reuses the ground pickup dialog for a private swap.
    // Only items already published to the party have a reservation ticket.
    private sealed class PickChoice(ItemDrop source, Guid? ticket)
    {
        internal readonly ItemDrop Source = source;
        internal readonly Guid? Ticket = ticket;
        internal HlAction<bool>? Callback;
        internal bool CancelRequested;
    }

    private static void InstallPickup()
    {
        Hook_DefaultPause.startSwapBackpack += (orig, menu) =>
        {
            // Vanilla temporarily drops the backpack weapon, then activates
            // it when the pause menu closes. Do not let another player take
            // that temporary actor while its owner is choosing a hand.
            var s = Live;
            int before = s?._candidates.Count ?? 0;
            orig(menu);
            if (s == null || s._candidates.Count <= before ||
                !GearItems.Equipment(s._candidates[^1].item)) return;
            s._backpackSwap = (menu, s._candidates[^1]);
            s._candidates.RemoveAt(s._candidates.Count - 1);
        };
        Hook_DefaultPause.onDispose += (orig, menu) =>
        {
            var s = Live;
            try { orig(menu); }
            finally
            {
                // If vanilla refused to open the swap dialog the item
                // really did land on the floor.
                if (s?._backpackSwap is { } swap && Same(menu, swap.Menu))
                    s.EndBackpackSwap(swap.Drop);
            }
        };
        Hook__ReplaceSingleItem.__constructor__ += (orig, dialog, source, item, old, callback, backpack) =>
        {
            orig(dialog, source, item, old, callback, backpack);
            // Both ReplaceItem and ReplaceItemWithDual call endCb(false)
            // immediately BEFORE opening this confirmation with the same
            // source and callback. That first false is not a cancellation.
            if (dialog.isBackpack && Live?._choice is { } choice && Same(choice.Source, source))
                choice.CancelRequested = false;
        };
        Hook_ItemDrop.onActivate += (orig, drop, hero, longPress) =>
        {
            var s = Live;
            if (s == null || !Same(hero, WorldSync.me) || Same(s._executing, drop) ||
                s.Find(drop) is not { } shared)
            {
                orig(drop, hero, longPress);
                return;
            }
            if (s._exchanges.Count > 0 || !shared.Offer.InRoom(s._map, s._room) || !Same(drop._level, hero._level) ||
                s._pending != null || s._choice != null || s._settlements.Contains(shared.Offer.Id) ||
                WorldSync.IsLocalPlayerDowned() || drop.destroyed ||
                !longPress && drop.longPressPickup) return;
            s._longPress = longPress;
            s._pending = shared.Offer with { Op = DropOp.Request, Seat = s._net.id, Ticket = Guid.NewGuid(), Gear = null };
            s._retryAt = 0;
            s.RetryPendingRequest(Environment.TickCount64);
        };
        Hook_Hero.pickItem += (orig, hero, from, item, onComplete) =>
        {
            var s = Live;
            var drop = s?._backpackSwap?.Drop ?? s?._executing;
            if (s == null || drop == null || !Same(drop, from) || !Same(WorldSync.me, hero))
            {
                orig(hero, from, item, onComplete);
                return;
            }
            var choice = new PickChoice(drop, s._backpackSwap == null ? s._pending?.Ticket : null);
            s._choice = choice;
            choice.Callback = new HlAction<bool>(ok =>
            {
                try { onComplete?.Invoke(ok); }
                finally
                {
                    if (ReferenceEquals(s, _current) && ReferenceEquals(s._choice, choice))
                    {
                        if (ok) s.FinishChoice(choice, true);
                        else choice.CancelRequested = true;
                    }
                }
            });
            orig(hero, from, item, choice.Callback);
        };
    }

    private void EndBackpackSwap(ItemDrop drop)
    {
        _backpackSwap = null;
        if (!drop.destroyed && !Same(_choice?.Source, drop)) _candidates.Add(drop);
    }

    private void ForgetBackpack(dc.pr.Level level)
    {
        if (_backpackSwap is { } swap && Same(swap.Drop._level, level)) _backpackSwap = null;
        if (_choice is { Ticket: null } local && Same(local.Source._level, level)) _choice = null;
    }

    private void FinishChoice(PickChoice choice, bool taken)
    {
        _choice = null;
        if (choice.Ticket is { } ticket)
        {
            if (_pending?.Ticket == ticket) Finish(taken);
        }
        else if (!taken && !choice.Source.destroyed)
            _candidates.Add(choice.Source);
    }

    private void RetryPendingRequest(long now)
    {
        if (_backpackSwap is { } swap && (swap.Drop.destroyed || !Same(swap.Drop._level, _level)))
            EndBackpackSwap(swap.Drop);
        // A genuine cancel survives the synchronous handoff to the next
        // dialog. Only then return the reservation or publish a dropped swap.
        if (_choice is { } choice && (choice.CancelRequested ||
            choice.Ticket == null && (choice.Source.destroyed || !Same(choice.Source._level, _level))))
            FinishChoice(choice, false);
        if (_settlements.HasPending) _settlements.Retry(now, Submit);
        // A full send queue can reject even a reliable Steam write. Retry the
        // same reservation only while awaiting a decision, never a live dialog.
        if (_pending == null || _executing != null || _choice != null || now < _retryAt) return;
        if (WorldSync.IsLocalPlayerDowned() || !_items.TryGetValue(_pending.Id, out var ground) ||
            ground.Actor is not { destroyed: false })
        {
            Finish(false);
            return;
        }
        // A quick pickup of our own drop may precede its registration on the host.
        if (!_net.IsHost && ground.Delivery?.Pending == true) return;
        _retryAt = now + 1500;
        Submit(_pending);
    }

    private void Activate(DropEvent e)
    {
        if (_choice != null || _executing != null || _backpackSwap != null) return;
        var hero = WorldSync.me;
        try
        {
            if (!e.InRoom(_map, _room) || WorldSync.IsLocalPlayerDowned() ||
                !_items.TryGetValue(e.Id, out var item) || item.Actor is not { destroyed: false } d ||
                hero == null || !Same(hero._level, d._level) || !d.canBeActivated(hero))
            {
                Finish(false);
                return;
            }
            _executing = d;
            d.onActivate(hero, _longPress);
            // Recycling destroys the drop directly, without a pickItem callback.
            if (_pending != null && _choice == null) Finish(d.destroyed);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Drops] pickup failed");
            Finish(_executing?.destroyed == true);
        }
        finally { _executing = null; }
    }

    private void Finish(bool taken)
    {
        if (_pending == null) return;
        var reply = _pending with { Op = taken ? DropOp.Take : DropOp.Release };
        // Keep the result independent of the open dialog. Other items can be used while
        // this ticket is waiting for confirmation from the host.
        ClearPending();
        if (taken && _items.TryGetValue(reply.Id, out var item) &&
            item.Offer.Gear is { Healing: false } && HoldExchange(reply)) return;
        Publish(reply);
    }

    private void ClearPending()
    {
        if (_choice?.Ticket != null) _choice = null;
        _pending = null;
        _longPress = false;
    }
}

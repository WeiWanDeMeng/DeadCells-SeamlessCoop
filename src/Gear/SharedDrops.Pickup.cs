using dc.en;
using dc.en.inter;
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
    private HlAction<bool>? _callback;

    private static void InstallPickup()
    {
        Hook_ItemDrop.onActivate += (orig, drop, hero, longPress) =>
        {
            var s = Live;
            if (s == null || !Same(hero, WorldSync.me) || Same(s._executing, drop) ||
                s.Find(drop) is not { } shared)
            {
                orig(drop, hero, longPress);
                return;
            }
            if (!shared.Offer.InRoom(s._map, s._room) || !Same(drop._level, hero._level) ||
                s._pending != null || s._settlements.Contains(shared.Offer.Id) ||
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
            if (s?._pending is not { } ticket || !Same(s._executing, from) || !Same(WorldSync.me, hero))
            {
                orig(hero, from, item, onComplete);
                return;
            }
            // The game's callback runs for immediate picks, acceptance and cancel
            // in each of the single, dual-slot and backpack replacement dialogs.
            s._callback = new HlAction<bool>(ok =>
            {
                try { onComplete?.Invoke(ok); }
                finally
                {
                    if (ReferenceEquals(s, _current) && s._pending?.Ticket == ticket.Ticket) s.Finish(ok);
                }
            });
            orig(hero, from, item, s._callback);
        };
    }

    private void RetryPendingRequest(long now)
    {
        if (_settlements.HasPending) _settlements.Retry(now, Submit);
        // A full send queue can reject even a reliable Steam write. Retry the
        // same reservation only while awaiting a decision, never a live dialog.
        if (_pending == null || _executing != null || _callback != null || now < _retryAt) return;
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
        if (_callback != null || _executing != null) return;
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
            if (_pending != null && _callback == null) Finish(d.destroyed);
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
        if (!_net.IsHost) _settlements.Track(reply, Environment.TickCount64);
        ClearPending();
        Submit(reply);
    }

    private void ClearPending()
    {
        _callback = null;
        _pending = null;
        _longPress = false;
    }
}

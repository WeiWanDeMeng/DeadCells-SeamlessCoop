using dc.en;
using dc.en.inter;
using dc.tool;
using SeamlessCoop.Mobs.MobsSynchronization;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using Serilog;

namespace SeamlessCoop;

// All entity/hero access is on the game thread. Only the bounded wire inbox is
// touched by the transport. Keep drops in their map across a visit to a sub-room.
internal sealed partial class SharedDrops(NetNode net, Guid session, long run)
{
    private static SharedDrops? _current;
    private readonly NetNode _net = net;
    private readonly Guid _session = session;
    private readonly long _run = run;
    private readonly int _attempt = net.Attempt;
    private readonly DropAuthority _authority = new();
    private readonly Queue<DropEvent> _local = new();
    private readonly List<DropEvent> _exchanges = new();
    private long _exchangeStarted, _exchangeRetry;
    private bool _savingExchange;
    private readonly HashSet<int> _connected = new();
    private readonly Dictionary<Guid, GroundItem> _items = new();
    private readonly HashSet<Guid> _gone = new();
    private readonly List<InventItem> _removed = new();
    private readonly List<ItemDrop> _candidates = new();
    private int _map;
    private int _room = -1;
    private dc.pr.Level? _level;
    private bool _creating;

    private sealed class GroundItem(DropEvent offer, ItemDrop? actor)
    {
        public DropEvent Offer = offer;
        public ItemDrop? Actor = actor;
        public DropDelivery? Delivery;
        public bool FromSave;
        public bool Failed;
        public bool Landed;
        public bool MoveWhenActive;
        public long CheckAt = Environment.TickCount64 + 600;
    }

    private static bool Same(HaxeProxy.Runtime.HaxeProxyBase? a, HaxeProxy.Runtime.HaxeProxyBase? b) =>
        WorldSync.SameRuntimeObject(a, b);

    private static SharedDrops? Live => _current is { _net.IsAlive: true, _creating: false } s &&
        !WorldSync.IsMainLevelTransitionActive && ReferenceEquals(s._net, LobbySession.NetRef) ? s : null;

    internal static void Install()
    {
        Hook_Hero.dropAndUpdateItem += (orig, hero, item) =>
        {
            var actual = orig(hero, item);
            if (Live is { } s && Same(hero, WorldSync.me) && GearItems.Equipment(actual))
                s._removed.Add(actual);
            return actual;
        };
        Hook_Inventory.remove += (orig, inv, item) =>
        {
            if (Live is { } s && Same(inv, WorldSync.me?.inventory) && GearItems.Equipment(item) && Held(item))
                s._removed.Add(item);
            orig(inv, item);
        };
        Hook_ItemDrop.initItem += (orig, actor, item) =>
        {
            // Match the input before the game converts legendary variants. Some
            // forced swaps construct the drop first, then remove the inventory item.
            var s = Live;
            bool candidate = s != null && GearItems.Equipment(item) &&
                (s._removed.Any(x => Same(x, item)) || Held(item));
            var result = orig(actor, item);
            if (candidate) s!._candidates.Add(actor);
            return result;
        };
        dc.pr.Hook_Level.onDispose += (orig, level) =>
        {
            try { _current?.ForgetLevel(level); }
            catch (Exception ex) { Log.Debug(ex, "[Drops] level cleanup"); }
            orig(level);
        };
        InstallPickup();
        InstallHealingDrops();
    }

    private void ForgetLevel(dc.pr.Level level)
    {
        ForgetBackpack(level);
        HealingByLevel.Remove(level);
        // A sub-room can be disposed while a different room is active. Only
        // release its own entities and any offers still awaiting our first visit.
        var map = MobsSynchronization.ComputeLevelIdentityToken(level);
        var room = MobsSynchronization.MobRoom(level);
        _candidates.RemoveAll(d => Same(d._level, level));
        foreach (var (id, ground) in _items.ToArray())
        {
            if (ground.Actor != null ? !Same(ground.Actor._level, level) : !ground.Offer.InRoom(map, room)) continue;
            if (_pending?.Id == id) Finish(false);
            _items.Remove(id);
            _gone.Add(id);
            _authority.Retire(id);
        }
        if (Same(_level, level)) _level = null;
    }

    private static bool Held(InventItem item)
    {
        var items = WorldSync.me?.inventory?.items;
        if (items == null) return false;
        for (int i = 0; i < items.length; i++)
            if (items.getDyn(i) is InventItem owned && Same(owned, item)) return true;
        return false;
    }

    internal static void Tick()
    {
        try
        {
            var node = LobbySession.NetRef;
            if (node is not { IsAlive: true } || !LobbySession.IsInActualRun())
            {
                if (!RunResume.SavingDepartingClient(node)) _current = null;
                return;
            }
            if (WorldSync.IsMainLevelTransitionActive || WorldSync.me?._level is not { } level) return;
            var launch = node.IsHost ? RunLaunchCoordinator.GetCurrentHostDescriptor()
                                     : RunLaunchCoordinator.GetCurrentRemoteDescriptor();
            if (launch == null || !CoopParty.IsPlayer(node.id)) return;
            if (_current == null || !ReferenceEquals(_current._net, node) ||
                _current._session != launch.SessionId || _current._run != launch.RunId || _current._attempt != node.Attempt)
                _current = new(node, launch.SessionId, launch.RunId);
            _current.Update(level);
        }
        catch (Exception ex) { Log.Warning(ex, "[Drops] skipped frame"); }
    }

    private void Update(dc.pr.Level level)
    {
        DrainHealingDrops(level);
        if (!Same(_level, level))
        {
            if (_pending != null) Finish(false);
            _level = level;
            _map = MobsSynchronization.ComputeLevelIdentityToken(level);
            _room = MobsSynchronization.MobRoom(level);
        }
        // An early activation can precede completion of the ZDoor graph.
        // Refresh provisional slots only while there is work for this layer.
        else if ((_room is < 0 or > 0x40000000) && (_items.Count != 0 || _candidates.Count != 0))
            _room = MobsSynchronization.MobRoom(level);
        _removed.Clear();
        int deferred = 0;
        for (int i = 0; i < _candidates.Count; i++)
        {
            var d = _candidates[i];
            try
            {
                if (d.destroyed || d._level is not { } origin || (!GearItems.Equipment(d.item) && !GearItems.Healing(d.item)) ||
                    Held(d.item) || Find(d) != null || !_net.HasRemote) continue;
                // A swap can finish on the same frame the hero leaves through a door.
                if (MobsSynchronization.ComputeLevelIdentityToken(origin) != _map) continue;
                var room = MobsSynchronization.MobRoom(origin);
                if (room is < 0 or > 0x40000000)
                {
                    _candidates[deferred++] = d;
                    continue;
                }
                // One kill can award food separately to each player. Only
                // replicas and retries reuse a ticket, even on the same tile.
                var offer = new DropEvent(_session, _run, _map, Guid.NewGuid(), DropOp.Offer, _net.id,
                    X: d.cx + d.xr, Y: d.cy + d.yr, Gear: GearItems.Capture(d), Attempt: _attempt, Room: room);
                if (!offer.Valid()) continue;
                Offer(offer, d);
            }
            catch (Exception ex) { Log.Warning(ex, "[Drops] ground item skipped"); }
        }
        _candidates.RemoveRange(deferred, _candidates.Count - deferred);

        long now = Environment.TickCount64;
        for (int i = 0; i < 128 && _net.TryReadDrop(out var packet); i++)
        {
            var e = DropEvent.Parse(packet.Wire);
            if (e == null || e.Session != _session || e.Run != _run || e.Attempt != _attempt) continue;
            if (_net.IsHost) Decide(packet.Sender, e);
            else Apply(e);
        }
        RetryPendingRequest(now);
        FlushExchanges(now);
        while (_local.TryDequeue(out var request)) Decide(_net.id, request);
        foreach (var ground in _items.Values)
        {
            var e = ground.Offer;
            // Relay even if the host has not entered the side room or cannot use
            // the owner's DLC. Retiring or collecting the drop removes this timer.
            if (ground.Delivery is { Pending: true } delivery && ground.Actor is not { destroyed: true } &&
                delivery.Retry(now, _net.IsHost ? _net.IsHostClientHandshakeComplete : null))
                _net.SendDrop(e);
            if (!e.InRoom(_map, _room) || ground.Failed) continue;
            if (ground.Actor == null) Spawn(ground, level);
            if (ground.Actor is not { destroyed: false } actor || !Same(actor._level, level)) continue;
            if (ground.MoveWhenActive)
            {
                if (Inside(level, e)) Move(actor, e);
                ground.MoveWhenActive = false;
            }
            if (now < ground.CheckAt || e.Seat != _net.id) continue;
            if (!_net.IsHost && ground.Delivery?.Pending == true) continue;
            // Another item landing on top can make the original jump again.
            // Only its owner reports the new resting tile, never a replica.
            ground.CheckAt = now + (ground.Landed ? 650 : 200);
            if (!actor.landed || Math.Abs(actor.dy) > 0.001 || Math.Abs(actor.dx) > 0.01) continue;
            if (ground.Landed && (int)e.X == actor.cx && LandingRow(e.Y) == actor.cy) continue;
            ground.Landed = true;
            ground.Offer = e with { X = actor.cx + actor.xr, Y = actor.cy + actor.yr };
            Submit(ground.Offer with { Op = DropOp.Land, Gear = null });
        }
    }

    private void Offer(DropEvent offer, ItemDrop drop)
    {
        _items[offer.Id] = new(offer, drop);
        if (offer.Gear is { Healing: false } && HoldExchange(offer)) return;
        Publish(offer);
    }

    private bool HoldExchange(DropEvent e)
    {
        if (!RunResume.NeedsReceipt(_net)) return false;
        if (_exchanges.Count == 0) _exchangeStarted = Environment.TickCount64;
        _exchanges.Add(e);
        return true;
    }

    // A swap can both take an item and offer its replacement. Wait for the
    // native dialog and disposal queue to finish and save both changes once.
    private void FlushExchanges(long now)
    {
        if (_exchanges.Count == 0 || now < _exchangeRetry) return;
        Guid receipt;
        _savingExchange = true;
        try
        {
            if (!RunResume.TryRecordExchange(_net, out receipt))
            {
                _exchangeRetry = now + 150;
                if (now - _exchangeStarted < 350) return;
                // If the disk or native writer failed, an invalid reference
                // blocks rollback to the old inventory until a group save.
                receipt = Guid.NewGuid();
                Log.Warning("[Drops] Exchange could not be saved, awaiting next joint save");
            }
        }
        finally { _savingExchange = false; }
        foreach (var e in _exchanges) Publish(e with { Exchange = receipt });
        _exchanges.Clear();
    }

    private void Publish(DropEvent e)
    {
        if (!_net.IsHost)
        {
            if (e.Op == DropOp.Offer)
            {
                if (!_items.TryGetValue(e.Id, out var item)) return;
                item.Offer = e;
                item.Delivery = new(e, Environment.TickCount64, [1]);
            }
            else _settlements.Track(e, Environment.TickCount64);
        }
        Submit(e);
    }

    private GroundItem? Find(ItemDrop drop)
    {
        foreach (var item in _items.Values)
            if (Same(item.Actor, drop)) return item;
        return null;
    }

    internal static bool IsShared(ItemDrop drop) => _current?.Find(drop) != null;

    internal static bool CanCheckpoint(NetNode net)
    {
        if (_current is not { } s || !ReferenceEquals(s._net, net)) return true;
        return s._pending == null && s._choice == null && s._backpackSwap == null && s._executing == null &&
            (s._savingExchange || s._exchanges.Count == 0) &&
            s._candidates.Count == 0 && s._local.Count == 0 && !s._settlements.HasPending &&
            !s._authority.ClaimInProgress && !s._creating &&
            (net.IsHost || !s._items.Values.Any(item => item.Delivery?.Pending == true));
    }

    // Shared actors were omitted from the native save. Keep the authoritative
    // offer id, including distinct food rolls made at identical coordinates.
    internal static string[] OpenOffers(NetNode net, int map)
    {
        var rift = NativeCheckpoint.PairedRift(map);
        return _current is { } s && ReferenceEquals(s._net, net)
            ? s._items.Values.Where(g => NativeCheckpoint.OnFloor(g.Offer.Map, map, rift) &&
                    g.Actor is not { destroyed: true })
                .Select(g => g.Offer.Pack()).ToArray() : [];
    }

    internal static void RestoreOffers(NetNode net, RunStamp stamp, int map, string[] offers)
    {
        var s = _current = new(net, stamp.Session, stamp.Run);
        var rift = NativeCheckpoint.PairedRift(map);
        foreach (var wire in offers)
        {
            if (DropEvent.Parse(wire) is not { Op: DropOp.Offer } e || !NativeCheckpoint.OnFloor(e.Map, map, rift) ||
                e.Session != stamp.Session || e.Run != stamp.Run || e.Attempt != stamp.Attempt) continue;
            if (net.IsHost) s._authority.Handle(e.Seat, e);
            s._items.TryAdd(e.Id, new(e, null) { FromSave = true, Landed = true });
        }
    }

    internal static void ReconcileOffers(NetNode net, RunStamp stamp, int map, string[] offers)
    {
        if (_current is not { } s || s._net != net || net.IsHost) return;
        var rift = NativeCheckpoint.PairedRift(map);
        var open = new HashSet<Guid>();
        foreach (var wire in offers)
        {
            if (DropEvent.Parse(wire) is not { Op: DropOp.Offer } e || !NativeCheckpoint.OnFloor(e.Map, map, rift) ||
                e.Session != stamp.Session || e.Run != stamp.Run || e.Attempt != stamp.Attempt) continue;
            open.Add(e.Id);
            s.Apply(e);
        }
        foreach (var (id, item) in s._items.ToArray())
            if (item.FromSave && NativeCheckpoint.OnFloor(item.Offer.Map, map, rift) &&
                !open.Contains(id) && s._pending?.Id != id)
                s.Apply(item.Offer with { Op = DropOp.Gone });
    }

    private void Submit(DropEvent e)
    {
        if (_net.IsHost) _local.Enqueue(e);
        else _net.SendDrop(e);
    }

    private void Decide(int sender, DropEvent e)
    {
        if (e.Op == DropOp.Seen)
        {
            if (_items.TryGetValue(e.Id, out var item)) item.Delivery?.Confirm(sender, e);
            return;
        }
        if (e.Op is DropOp.Request or DropOp.Offer)
        {
            // Check at the decision, even on the first frame after a disconnect.
            // Periodic polling can incorrectly refuse the next player's pickup.
            _connected.Clear();
            _net.CopyConnectedClientIdsTo(_connected);
            _authority.ReleaseDeparted(_connected);
            if (sender != _net.id && !_connected.Contains(sender)) return;
        }
        if (_authority.Handle(sender, e) is not { } decision) return;
        if (decision.Op == DropOp.Offer ||
            decision.Op == DropOp.Gone && e.Op == DropOp.Take && _items.ContainsKey(e.Id))
            RunResume.GroundChanged(_net, sender, e.Exchange);
        decision = decision with { Exchange = default };
        _net.SendDrop(decision);
        Apply(decision);
        if (decision.Op == DropOp.Offer && _items.TryGetValue(decision.Id, out var offered))
            offered.Delivery = new(decision, Environment.TickCount64, _connected);
    }

    private void Apply(DropEvent e)
    {
        // Acknowledgements may arrive after we have already unloaded the item's room.
        if (e.Op is DropOp.Gone or DropOp.Released) _settlements.Confirm(e);
        if (e.Op == DropOp.Released) return;
        if (e.Op == DropOp.Gone)
        {
            _gone.Add(e.Id);
            if (_pending?.Id == e.Id) ClearPending();
            if (_items.Remove(e.Id, out var gone) && gone.Actor is { destroyed: false } actor)
                actor.destroy();
            return;
        }
        if (e.Op == DropOp.Offer && !_net.IsHost)
        {
            // Acknowledge duplicates as well, including ones retired locally.
            if (_items.TryGetValue(e.Id, out var own)) own.Delivery?.Confirm(1, e);
            Submit(e with { Op = DropOp.Seen, Seat = _net.id, Gear = null });
        }
        if (_gone.Contains(e.Id)) return;
        if (e.Op == DropOp.Offer)
        {
            _items.TryAdd(e.Id, new(e, null));
            return;
        }
        if (e.Op == DropOp.Land && _items.TryGetValue(e.Id, out var ground))
        {
            if (e.Seat == _net.id || !e.InRoom(ground.Offer.Map, ground.Offer.Room)) return;
            ground.Offer = ground.Offer with { X = e.X, Y = e.Y };
            ground.Landed = true;
            // A delayed landing may arrive after this room has been suspended.
            // Spawn handles a first visit. Existing actors move when we return.
            ground.MoveWhenActive = ground.Actor != null;
            return;
        }
        if (e.Seat != _net.id || _pending?.Ticket != e.Ticket || _pending.Id != e.Id) return;
        if (e.Op == DropOp.Grant) Activate(e);
        if (e.Op == DropOp.Busy)
        {
            ClearPending();
            bool healing = _items.TryGetValue(e.Id, out var other) && other.Offer.Gear is { Healing: true };
            MultiplayerUI.PushSystemMessage(healing ? Tr.Of("队友正在拾取这份补给", "A teammate is already picking this up", "Напарник уже берет это") : Tr.Of("队友正在选择这件装备", "A teammate is already choosing this item", "Напарник уже выбирает этот предмет"), 2, 0.5);
        }
    }

    private static bool Inside(dc.pr.Level level, DropEvent e) =>
        e.X >= 0 && e.Y >= 0 && e.X < level.map.wid && e.Y < level.map.hei;

    // At rest yr is 1. The cell below that position is solid.
    private static int LandingRow(double y) => Math.Max(0, (int)Math.Ceiling(y) - 1);

    private static void Move(ItemDrop d, DropEvent e)
    {
        int row = LandingRow(e.Y);
        d.setPosCase((int)e.X, row, e.X - (int)e.X, e.Y - row);
        d.cancelVelocities();
        // ItemDrop.fixedUpdate uses this cooldown only to separate overlapping
        // drops with a random horizontal bump. Let each native item do that on
        // its originating machine, without rolling again on the other seats.
        const int separate = 467664896;
        if (d.cd is not { fastCheck: { } timers, cdList: { } list } cd) return;
        double duration = 99999 * cd.baseFps;
        if (timers.get(separate) is dc.tool._Cooldown.CdInst timer) timer.frames = duration;
        else
        {
            var entry = new dc.tool._Cooldown.CdInst(separate, duration);
            timers.set(separate, entry);
            list.push(entry);
        }
    }

    private void Spawn(GroundItem ground, dc.pr.Level level)
    {
        var e = ground.Offer;
        ground.Failed = true;
        if (!Inside(level, e)) return;
        _creating = true;
        ItemDrop? d = null;
        try
        {
            if (GearItems.Restore(e.Gear!) is not { } item)
            {
                Log.Warning("[Drops] unknown or unavailable item {Kind}", e.Gear!.Main.Kind);
                return;
            }
            bool armory = false;
            d = new ItemDrop(level, (int)e.X, (int)e.Y, item, false, ref armory);
            d.init();
            if (d.destroyed) return;
            d.allowSale = e.Gear!.AllowSale;
            if (ground.Landed) Move(d, e);
            else d.setPosCase((int)e.X, (int)e.Y, e.X - (int)e.X, e.Y - (int)e.Y);
            ground.Actor = d;
            ground.Failed = false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Drops] could not materialize {Kind}", e.Gear!.Main.Kind);
            if (d is { destroyed: false }) d.destroy();
        }
        finally { _creating = false; }
    }
}

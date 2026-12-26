using System.Text.Json;

namespace SeamlessCoop;

// Only scalar item data crosses the network. Permanent IDs, pointers, callbacks and
// the owning inventory always belong to the receiving game's own item instance.
internal sealed record GearRoll(string Kind, int Level, int Ammo, int? Value,
    string[] Affixes, string[] Inactive)
{
    private static bool Identifier(string? value) => value is { Length: > 0 and <= 100 } &&
        value.AsSpan().IndexOfAnyExcept("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_-.") < 0;

    internal bool Valid() => Identifier(Kind) && Level is >= 0 and <= 1024 &&
        Ammo is >= -1 and <= 100000 && Value is null or >= -1 and <= 100000000 &&
        Affixes is { Length: <= 64 } && Inactive is { Length: <= 64 } &&
        Affixes.All(Identifier) && Inactive.All(Identifier);
}

// A two-handed weapon is one offer with two independent rolls, never two claims.
internal sealed record GearData(GearRoll Main, bool AllowSale, GearRoll? Offhand = null, bool Healing = false)
{
    internal bool Valid() => Main?.Valid() == true && (Offhand == null || !Healing &&
        Offhand.Valid() && Main.Kind != Offhand.Kind &&
        // Keep the original combined identifier budget within DropEvent.MaxWire.
        Main.Affixes.Length + Main.Inactive.Length + Offhand.Affixes.Length + Offhand.Inactive.Length <= 128);
}

internal enum DropOp { Offer, Land, Request, Release, Take, Grant, Busy, Gone, Released, Seen }

internal sealed record DropEvent(Guid Session, long Run, int Map, Guid Id, DropOp Op, int Seat,
    Guid Ticket = default, double X = 0, double Y = 0, GearData? Gear = null, int Attempt = 0, int Room = 0)
{
    internal const int MaxWire = 16384;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid Exchange { get; init; }
    // ZDoor layers on the same floor can share the map seed and coordinates.
    internal bool InRoom(int map, int room) => Map == map && Room == room && room >= 0;
    internal bool Valid() => Session != Guid.Empty && Run > 0 && Attempt >= 0 && Map > 0 && Room >= 0 && Id != Guid.Empty &&
        CoopParty.IsPlayer(Seat) && X is >= 0 and <= 65536 && Y is >= 0 and <= 65536 &&
        Op switch
        {
            DropOp.Offer => Gear?.Valid() == true && Ticket == Guid.Empty,
            DropOp.Land or DropOp.Seen => Gear == null && Ticket == Guid.Empty,
            DropOp.Gone => Gear == null, // No ticket when answering a late offer for a retired item.
            DropOp.Request or DropOp.Release or DropOp.Take or DropOp.Grant or DropOp.Busy or DropOp.Released =>
                Gear == null && Ticket != Guid.Empty,
            _ => false
        };

    internal string Pack() => JsonSerializer.Serialize(this);

    internal static DropEvent? Parse(string wire)
    {
        if (wire.Length is 0 or > MaxWire) return null;
        try
        {
            var e = JsonSerializer.Deserialize<DropEvent>(wire);
            return e?.Valid() == true ? e : null;
        }
        catch (JsonException) { return null; }
    }
}

// Lives only as long as the ground item. The owner waits for the host's echo,
// the host waits for each recipient even if it is currently in another room.
internal sealed class DropDelivery(DropEvent offer, long now, IEnumerable<int> seats)
{
    private readonly HashSet<int> _waiting = new(seats);
    private long _due = now + 1500;
    private int _delay = 1500;
    internal bool Pending => _waiting.Count != 0;

    internal void Confirm(int sender, DropEvent receipt)
    {
        if (receipt.Id != offer.Id || receipt.Session != offer.Session || receipt.Run != offer.Run ||
            receipt.Attempt != offer.Attempt || !receipt.InRoom(offer.Map, offer.Room)) return;
        if (sender == 1 ? receipt.Op == DropOp.Offer && receipt.Seat == offer.Seat
                        : receipt.Op == DropOp.Seen && receipt.Seat == sender)
            _waiting.Remove(sender);
    }

    internal bool Retry(long now, Func<int, bool>? connected)
    {
        if (!Pending || now < _due) return false;
        if (connected != null) _waiting.RemoveWhere(seat => !connected(seat));
        _delay = Math.Min(12000, _delay * 2);
        _due = now + _delay;
        return Pending;
    }
}

// Single writer on the host's game thread. The host's own actions go through the
// same reservation as a remote player. A modal replacement can stay open indefinitely.
internal sealed class DropAuthority
{
    private sealed class Entry(int owner, int map, int room)
    {
        internal readonly int Owner = owner, Map = map, Room = room;
        internal int Holder;
        internal Guid Ticket;
        private Dictionary<(int Seat, Guid Ticket), DropOp>? _finished;
        internal DropOp? Finished(int seat, Guid ticket) =>
            _finished != null && _finished.TryGetValue((seat, ticket), out var result) ? result : null;
        internal void Finish(int seat, Guid ticket, DropOp result) => (_finished ??= new())[(seat, ticket)] = result;
        internal void Cancel(int seat, Guid ticket)
        {
            Finish(seat, ticket, DropOp.Released);
            if (Holder != seat || Ticket != ticket) return;
            Holder = 0;
            Ticket = default;
        }
    }

    private readonly Dictionary<Guid, Entry> _active = new();
    internal bool ClaimInProgress => _active.Values.Any(item => item.Holder > 0);
    private readonly HashSet<Guid> _closed = new();

    internal DropEvent? Handle(int sender, DropEvent e)
    {
        if (sender != e.Seat || !e.Valid()) return null;
        if (e.Op == DropOp.Offer)
        {
            if (_closed.Contains(e.Id)) return e with { Op = DropOp.Gone, Gear = null };
            if (_active.Count >= 1024 || !_active.TryAdd(e.Id, new(sender, e.Map, e.Room))) return null;
            return e;
        }
        if (!_active.TryGetValue(e.Id, out var item) || !e.InRoom(item.Map, item.Room))
        {
            // A release is also final if the request never reached us or the map was retired.
            if (e.Op == DropOp.Release) return e with { Op = DropOp.Released };
            if (_closed.Contains(e.Id) && e.Op is DropOp.Take or DropOp.Request)
                return e with { Op = DropOp.Gone };
            return e.Op == DropOp.Request ? e with { Op = DropOp.Busy } : null;
        }
        if (e.Op == DropOp.Land) return sender == item.Owner ? e : null;
        if (e.Op == DropOp.Request)
        {
            if (item.Finished(sender, e.Ticket) is { } previous)
                return e with { Op = previous };
            // A retry can race the first grant. Re-issue only the original ticket.
            if (item.Holder == sender && item.Ticket == e.Ticket)
                return e with { Op = DropOp.Grant };
            if (item.Holder != 0)
            {
                // A delayed retry of a denied ticket must not acquire the item
                // after the original holder cancels and the requester has left.
                item.Finish(sender, e.Ticket, DropOp.Busy);
                return e with { Op = DropOp.Busy };
            }
            item.Holder = sender;
            item.Ticket = e.Ticket;
            return e with { Op = DropOp.Grant };
        }
        if (e.Op == DropOp.Release)
        {
            // Duplicate cancellation must acknowledge the old ticket without evicting a new holder.
            item.Cancel(sender, e.Ticket);
            return e with { Op = DropOp.Released };
        }
        if (e.Op == DropOp.Take && item.Holder == sender && item.Ticket == e.Ticket)
        {
            _active.Remove(e.Id);
            _closed.Add(e.Id);
            return e with { Op = DropOp.Gone };
        }
        return null;
    }

    internal void Retire(Guid id)
    {
        if (_active.Remove(id)) _closed.Add(id);
    }

    internal void ReleaseDeparted(HashSet<int> connected)
    {
        foreach (var item in _active.Values)
            if (item.Holder > 1 && !connected.Contains(item.Holder))
            {
                item.Cancel(item.Holder, item.Ticket);
            }
    }
}

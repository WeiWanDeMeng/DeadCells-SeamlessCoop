namespace SeamlessCoop.Mobs.MobsSynchronization;

// Each intent is one real hit, including multiple identical hits on one frame.
// Never infer a NetId from position/type or send against an unbound id.
internal readonly record struct ClientHitIntent(int Life, double Damage, double X, double Y, string Type, int Room = 0,
    bool GuardOnly = false, NetNode.ExecutionPerks Perks = NetNode.ExecutionPerks.None,
    NetNode.HitSource Source = default)
{
    internal NetNode.MobControl Control { get; init; }
    internal bool PushOnly => Damage == 0 && Source.Push.CanStandAlone && Source.Push.Valid;
    internal NetNode.MobEventUpdate ToEvent(int id, int generation)
    {
        if (Control.Valid)
        {
            var control = Control.Payload(Room);
            if (Control.Id == NetNode.MobControl.Petrify && Perks != 0)
                control += "|p" + (byte)Perks;
            return new(id, X, Y, 0, [control], Type, generation);
        }
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var tag = GuardOnly ? "guard" : Perks == NetNode.ExecutionPerks.None
            ? null : "p" + ((byte)Perks).ToString(culture);
        var push = Source.Push;
        if (PushOnly) return new(id, X, Y, 0, [string.Create(culture,
            $"control|{Room}|b{(byte)push.Kind}|{push.X:R}|{push.Y:R}|{push.WallPower:R}|{(byte)Perks}")], Type, generation);
        bool hasPush = !GuardOnly && !Source.ExtraDamage && Source.ScissorSwing == 0 && push.Valid;
        if (hasPush) tag ??= "strike";
        if (!GuardOnly && !Source.ExtraDamage && Source.OnDeath != NetNode.DeathControl.None)
            tag = "a" + ((byte)Source.OnDeath).ToString("x", culture) + (tag ?? "strike");
        // Sore Loser kills need a receipt even for damage-only hits and
        // scissors, whose origin field already carries the swing number.
        if (!GuardOnly && !Source.ExtraDamage && Source.WeaponStrike > 0 && (!Source.Valid || Source.ScissorSwing != 0))
            tag = "k" + Source.WeaponStrike.ToString(culture) + "." + (tag ?? "strike");
        var origin = Source.ExtraDamage ? "x" : Source.Direct ? (Source.HeroScaling ? "d1" : "d0") : Source.HeroScaling ? "1" : "0";
        if (Source.ScissorSwing != 0) origin = NetNode.ScissorOrigin(Source);
        else if (Source.WeaponStrike > 0 && !Source.ExtraDamage)
            origin += (Source.BatStun ? "b" : "k") + Source.WeaponStrike.ToString(culture);
        if (!Source.ExtraDamage) origin = Source.Element.Encode(origin);
        if (!Source.ExtraDamage && Source.QueenAttack != NetNode.QueenSource.None)
            origin = "q" + (char)('0' + (byte)Source.QueenAttack) + origin;
        var payload = !GuardOnly && Source.Valid ? string.Create(culture,
            $"hit|{Life}|{Damage:R}|{Room}|{tag ?? "strike"}|{Source.Tier}|{origin}|{Source.Bonus:R}|{Source.Extra:R}|{Source.Add:R}")
            : tag != null ? string.Create(culture, $"hit|{Life}|{Damage:R}|{Room}|{tag}")
            : Room != 0 ? string.Create(culture, $"hit|{Life}|{Damage:R}|{Room}")
            : string.Create(culture, $"hit|{Life}|{Damage:R}");
        if (hasPush)
            payload = string.Create(culture, $"{payload}|b{(byte)push.Kind}|{push.X:R}|{push.Y:R}|{push.WallPower:R}");
        return new(id, X, Y, GuardOnly || Source.ExtraDamage ? 0 : Source.Contact.Wire, [payload], Type, generation);
    }
}

internal sealed class UnboundMobHits<T> where T : class
{
    private const int Capacity = 128;
    private const long ExpiryMs = 2000;
    private readonly Queue<(T Target, int Generation, long At, ClientHitIntent Hit)> _pending = new();
    internal int Count => _pending.Count;
    internal void Clear() => _pending.Clear();

    internal void Add(T target, int generation, long now, ClientHitIntent hit)
    {
        if (generation <= 0 || !double.IsFinite(hit.Damage) || hit.Damage <= 0 && !hit.Control.Valid && !hit.PushOnly) return;
        if (_pending.Count == Capacity) _pending.Dequeue();
        _pending.Enqueue((target, generation, now, hit));
    }

    // Resolve returns -1 for a retired target, 0 while waiting for the registry.
    internal void Drain(int generation, long now, Func<T, int> resolve, Action<int, ClientHitIntent> send)
    {
        for (int i = _pending.Count; i > 0; i--)
        {
            var entry = _pending.Dequeue();
            if (entry.Generation != generation || now - entry.At > ExpiryMs) continue;
            int id = resolve(entry.Target);
            if (id > 0) send(id, entry.Hit);
            else if (id == 0) _pending.Enqueue(entry);
        }
    }
}

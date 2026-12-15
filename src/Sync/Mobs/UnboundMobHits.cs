namespace SeamlessCoop.Mobs.MobsSynchronization;

// Each intent is one real hit, including multiple identical hits on one frame.
// Never infer a NetId from position/type or send against an unbound id.
internal readonly record struct ClientHitIntent(int Life, double Damage, double X, double Y, string Type, int Room = 0,
    bool GuardOnly = false)
{
    internal NetNode.MobEventUpdate ToEvent(int id, int generation) =>
        new(id, X, Y, 0, [GuardOnly
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"hit|{Life}|{Damage:R}|{Room}|guard")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"hit|{Life}|{Damage:R}") + (Room == 0 ? string.Empty : "|" + Room.ToString(System.Globalization.CultureInfo.InvariantCulture))], Type, generation);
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
        if (generation <= 0 || !double.IsFinite(hit.Damage) || hit.Damage <= 0) return;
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

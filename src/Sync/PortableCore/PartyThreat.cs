namespace SeamlessCoop.PortableCore;

internal readonly record struct ThreatCandidate(int Id, double Tiles);

// Per enemy, owned by the host. Only seat numbers survive between decisions.
// Times are simulation seconds so menus and pauses do not consume a target lock.
internal sealed class PartyThreat
{
    private readonly double[] _damage = new double[CoopParty.Capacity + 1];
    private readonly double[] _hitAt = new double[CoopParty.Capacity + 1];
    private readonly double[] _leftAt = new double[CoopParty.Capacity + 1];
    private double _since;
    public int Current { get; private set; }
    public double NextCheck { get; set; }

    public void Hit(int seat, int loss, int maxLife, double now)
    {
        if (!CoopParty.IsPlayer(seat) || loss <= 0 || maxLife <= 0) return;
        double added = 12 + Math.Min(60, 220d * loss / maxLife);
        _damage[seat] = Math.Min(95, Recent(seat, now) + added);
        _hitAt[seat] = now;
        NextCheck = 0;
    }

    public double Recent(int seat, double now) =>
        _damage[seat] == 0 || now < _hitAt[seat] ? 0 :
        _damage[seat] * Math.Pow(0.5, (now - _hitAt[seat]) / 2.5);

    public int Choose(ReadOnlySpan<ThreatCandidate> options, bool boss, double now, int native)
    {
        double bestScore = double.NegativeInfinity;
        int best = 0;
        bool keeping = false;
        double held = Math.Max(0, now - _since);
        foreach (var player in options)
        {
            int id = player.Id;
            if (!CoopParty.IsPlayer(id) || !double.IsFinite(player.Tiles) || player.Tiles < 0) continue;
            double score = 42 / (1 + player.Tiles / 6) + Recent(id, now);
            if (id == Current)
            {
                keeping = true;
                score += boss ? 8 : 6;
            }
            else if (boss)
            {
                // After a long focus, let a different participant draw the next attack.
                // Give the most recently released seat a brief respite in a larger party.
                // The bonus must eventually exceed even point-blank sustained damage
                // (42 + 95 + 8). Wait for an interruptible attack boundary to rotate.
                score += Math.Clamp((held - 4) * 8, 0, 64) + Math.Clamp((held - 12) * 24, 0, 96);
                if (_leftAt[id] > 0) score -= Math.Clamp(12 - (now - _leftAt[id]), 0, 12);
            }
            if (Current == 0 && id == native) score += 3;
            if (score > bestScore) { best = id; bestScore = score; }
        }
        if (keeping && held < (boss ? 2.5 : 1.25)) return Current;
        if (best != Current)
        {
            if (Current > 0)
            {
                _leftAt[Current] = now;
                if (!keeping) _damage[Current] = 0;
            }
            _since = now;
            Current = best;
        }
        return Current;
    }
}

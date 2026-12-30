using System;
using System.Collections.Generic;

namespace SeamlessCoop.Mobs.MobsSynchronization;

/// <summary>
/// Joins a reliable death with its spawn evidence in either order. A registry
/// entry alone is never permission to kill, and the death's sprite position is
/// never used as a spawn position. Caller owns the level registry lock.
/// </summary>
internal sealed class EarlyMobDeaths<T> where T : class
{
    internal const string Marker = "!dead:";
    private const int RetainMs = 3000;
    private const int Capacity = 128;
    internal readonly record struct Candidate(T Mob, double X, double Y, int Room = 0, bool InitialElite = false);

    private sealed class Pending(string type, long now)
    {
        internal readonly string Type = type;
        internal readonly long Expires = now + RetainMs;
        internal NetNode.MobRegistryEntry? Spawn;
        internal List<Candidate>? AtDeath;
    }

    private readonly Dictionary<(int Generation, int Id), Pending> pending = new();

    internal bool Contains(int generation, int id) => pending.Count != 0 && pending.ContainsKey((generation, id));
    internal void Clear() => pending.Clear();

    internal void Expire(long now)
    {
        if (pending.Count == 0) return;
        foreach (var pair in pending)
            if (now >= pair.Value.Expires)
                pending.Remove(pair.Key);
    }

    // true means the entry must bypass both normal nearest-neighbour binding
    // and replica creation, even for a duplicate or malformed marker.
    internal bool Intercept(NetNode.MobRegistryEntry entry, bool dead, long now)
    {
        var marked = entry.Type?.StartsWith(Marker, StringComparison.Ordinal) == true;
        // A host-only summon has no matching unbound local. If it dies before
        // its first announcement, even an exact spawn match is a different enemy.
        if (entry.RequiresReplica && (marked || dead))
        {
            pending.Remove((entry.Generation, entry.NetId));
            return true;
        }
        if (!marked && pending.Count == 0) return false;
        var key = (entry.Generation, entry.NetId);
        if (!pending.TryGetValue(key, out var item) && (!marked || dead))
            return marked;

        var type = marked ? entry.Type![Marker.Length..] : entry.Type;
        if (entry.Generation <= 0 || entry.NetId <= 0 || string.IsNullOrWhiteSpace(type) ||
            !double.IsFinite(entry.X) || !double.IsFinite(entry.Y))
            return true;

        if (item == null)
        {
            if (pending.Count >= Capacity) return true;
            pending[key] = item = new(type, now);
        }
        if (item.Type == type && now < item.Expires)
            item.Spawn ??= entry;
        return true;
    }

    internal void Confirm(NetNode.MobDie die, List<Candidate> candidates, long now)
    {
        if (die.Generation <= 0 || die.MobIndex <= 0 || string.IsNullOrWhiteSpace(die.Type))
            return;
        var key = (die.Generation, die.MobIndex);
        if (candidates.Count == 0)
        {
            pending.Remove(key);
            return;
        }
        if (!pending.TryGetValue(key, out var item))
        {
            if (pending.Count >= Capacity) return;
            pending[key] = item = new(die.Type, now);
        }
        if (item.Type == die.Type && now < item.Expires)
            item.AtDeath ??= candidates;
    }

    internal void Resolve(int generation, long now, Func<T, bool> boundElsewhere, Action<int, T, string> queue)
    {
        if (pending.Count == 0) return;
        Expire(now);
        foreach (var (key, item) in pending)
        {
            if (key.Generation != generation || item.Spawn is not { } entry || item.AtDeath == null)
                continue;

            T? unique = null;
            foreach (var candidate in item.AtDeath)
            {
                // Subpixel rounding only. Sharing a tile or being closest is insufficient.
                if ((candidate.InitialElite && !entry.Elite) || candidate.Room != entry.Room ||
                    !(Math.Abs(candidate.X - entry.X) <= 0.01 && Math.Abs(candidate.Y - entry.Y) <= 0.01) ||
                    boundElsewhere(candidate.Mob))
                    continue;
                if (unique != null)
                {
                    // Only a confirmed binding disambiguates twins. A missing
                    // or destroyed twin does not implicate its survivor.
                    unique = null;
                    break;
                }
                unique = candidate.Mob;
            }
            if (unique == null) continue;
            pending.Remove(key);
            queue(key.Id, unique, item.Type);
        }
    }
}

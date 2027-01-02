using System.Globalization;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal enum WorldSpawnKind
{
    Egg = 1, Statue, CastleRoom, ImpAltar, DarkCamp, ImpAltarPlacement, MushroomRoom,
    ImpAltarAbsent, CastleCleared, RequestSites, TempleSwitch
}

// Level.registerEntity runs inside Entity.set_level, before the level, skills
// or final spawn point exist. Publish only after the outer factory returns.
internal struct WorldWave<T> where T : class
{
    private int _depth;
    private List<T>? _children;

    internal void Begin() => _depth++;

    internal void Capture(T child)
    {
        if (_depth != 0) (_children ??= []).Add(child);
    }

    internal List<T>? End()
    {
        if (--_depth != 0) return null;
        var batch = _children;
        _children = null;
        return batch;
    }
}

// The fixed map cell survives a statue's release animation, an egg's launch
// velocity and the first teleport by an elite. Actor coordinates do not.
internal readonly record struct WorldSpawn(WorldSpawnKind Kind, int X, int Y, int Ordinal = 0)
{
    internal const string Marker = "!world:";

    // The host may have rolled an altar while this guest rolled none. An
    // activation can arrive before placement. Neither may move an ambiguous
    // or spent altar, or cause the host to create one for a guest request.
    internal bool CanPlaceAltar(bool host, int localCount, bool activated, int width, int height) =>
        !host && localCount is 0 or 1 && !activated && Kind is WorldSpawnKind.ImpAltarPlacement or WorldSpawnKind.ImpAltar &&
        X >= 0 && X < width && Y >= 0 && Y < height;

    internal string KindToken => Ordinal == 0 ? ((int)Kind).ToString(CultureInfo.InvariantCulture) :
        FormattableString.Invariant($"{(int)Kind}.{Ordinal}");

    internal string Tag(string type) => FormattableString.Invariant($"{Marker}{KindToken}:{X}:{Y}:{type}");

    internal static bool TryRead(string tag, out WorldSpawn spawn, out string type)
    {
        spawn = default;
        type = "";
        if (!tag.StartsWith(Marker, StringComparison.Ordinal)) return false;
        var fields = tag[Marker.Length..].Split(':', 4);
        if (fields.Length != 4 || !TryCell(fields[0], fields[1], fields[2], out spawn) ||
            spawn.Kind is not (WorldSpawnKind.Egg or WorldSpawnKind.Statue)) return false;
        var name = fields[3];
        if (name.StartsWith(EarlyMobDeaths<object>.Marker, StringComparison.Ordinal))
            name = name[EarlyMobDeaths<object>.Marker.Length..];
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('!')) return false;
        type = fields[3];
        return true;
    }

    internal static bool TryCell(string kind, string x, string y, out WorldSpawn spawn)
    {
        spawn = default;
        ushort ordinal = 0;
        int dot = kind.IndexOf('.');
        if (dot >= 0)
        {
            if (!ushort.TryParse(kind.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ordinal)
                || ordinal == 0) return false;
            kind = kind[..dot];
        }
        if (!int.TryParse(kind, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            !Enum.IsDefined((WorldSpawnKind)id) || !ShrineCell.TryCell(x, y, out var cell)) return false;
        if (ordinal > 0 && (WorldSpawnKind)id is not (WorldSpawnKind.Egg or WorldSpawnKind.Statue)) return false;
        spawn = new((WorldSpawnKind)id, cell.X, cell.Y, ordinal);
        return true;
    }
}

internal readonly record struct WorldSpawnPulse(int Generation, WorldSpawn Cell, int Room = 0)
{
    internal string Pack() =>
        FormattableString.Invariant($"SCWORLD|{Generation}|{Cell.KindToken}|{Cell.X}|{Cell.Y}|{Room}");

    internal static bool TryParse(string payload, out WorldSpawnPulse pulse)
    {
        pulse = default;
        if (payload.Length > 44) return false;
        var fields = payload.Split('|');
        if (fields.Length != 5 ||
            !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out int room) ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int generation) ||
            generation <= 0 || !WorldSpawn.TryCell(fields[1], fields[2], fields[3], out var cell)) return false;
        if (cell.Kind == WorldSpawnKind.RequestSites && (room != 0 || cell.X != 0 || cell.Y != 0) ||
            cell.Kind == WorldSpawnKind.TempleSwitch && room != 0) return false;
        pulse = new(generation, cell, room);
        return true;
    }
}

// A statue's final release callback can trail both MOBREG and MOBDIE.
// An early-death marker reserves the site, but can never create a live actor.
internal sealed class WorldVisit<T> where T : class
{
    internal T? Actor;
    internal int NetId { get; private set; }
    internal bool Started;
    internal bool DeathOnly { get; private set; }
    internal readonly ShrineVisit Requests = new();

    internal bool Register(int id, bool deathOnly)
    {
        if (id <= 0 || NetId > 0 && NetId != id) return false;
        NetId = id;
        DeathOnly |= deathOnly;
        return true;
    }

    internal bool CanBind(bool dead) => Actor != null && NetId > 0 && (!DeathOnly || dead);
}

// A switch or release animation can trail the host's first HP snapshot.
// Reserve only IDs from a live world registration. Until attachMob runs, a
// nearby same-kind monster must not take this actor's state or hit instead.
internal sealed class WorldSpawnHealth
{
    private readonly Dictionary<int, ClientMobHealth> waiting = new();

    internal void Clear() => waiting.Clear();
    internal void Reserve(int id) => waiting.TryAdd(id, default);
    internal ClientMobHealth Take(int id) => waiting.Remove(id, out var value) ? value : default;

    internal bool Hold(in NetNode.MobStateSnapshot state)
    {
        if (waiting.Count == 0 || !waiting.TryGetValue(state.Index, out var previous)) return false;
        waiting[state.Index] = previous.WithState(state);
        return true;
    }

    internal bool Hold(in NetNode.MobHit hit)
    {
        if (waiting.Count == 0 || !waiting.TryGetValue(hit.MobIndex, out var previous)) return false;
        if (!hit.GuardOnly && !hit.Control.Valid && !(hit.DamageHint == 0 && hit.Source.Push.Valid) &&
            (hit.HostMaxLife > 0 || previous.MaxLife > 0) && previous.TryHit(hit, 0, out var health))
            waiting[hit.MobIndex] = health;
        return true;
    }
}

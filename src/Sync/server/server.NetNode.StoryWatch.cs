using System.Globalization;
using SeamlessCoop;

// The two intro mushrooms are a single scripted encounter in their room.
// A Screamer is identified by its individual MOBREG ID, not by its species.
internal readonly record struct StoryWatch(int Attempt, int Generation, int Seat, int Room, int Actor)
{
    internal const int MushroomPair = -1;

    internal string Pack() => FormattableString.Invariant(
        $"SCSTORY|{Attempt}|{Generation}|{Seat}|{Room}|{Actor}\n");

    internal static bool TryRead(string line, bool host, int? sender, out StoryWatch watch)
    {
        watch = default;
        if (line.Length > 64) return false;
        var p = line.Split('|');
        if (p.Length != 6 || p[0] != "SCSTORY" ||
            !int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out int attempt) ||
            !int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out int generation) || generation <= 0 ||
            !int.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out int seat) ||
            (host ? !CoopParty.IsGuest(seat) || seat != sender : !CoopParty.IsPlayer(seat) || sender is not (null or 1)) ||
            !int.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out int room) ||
            !int.TryParse(p[5], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int actor) ||
            actor < MushroomPair) return false;
        watch = new(attempt, generation, seat, room, actor);
        return true;
    }
}

internal sealed class StoryAudience
{
    private readonly (StoryWatch Watch, long Until)[] _seats = new (StoryWatch, long)[CoopParty.Capacity];

    internal void Report(StoryWatch watch, long now) => _seats[watch.Seat - 1] = (watch, now + 3000);

    internal bool Protects(int attempt, int generation, int room, int actor, long now)
    {
        if (actor == 0) return false;
        foreach (var (watch, until) in _seats)
            if (now < until && watch.Attempt == attempt && watch.Generation == generation &&
                watch.Room == room && watch.Actor == actor) return true;
        return false;
    }
}

public sealed partial class NetNode
{
    private readonly StoryAudience _storyViewers = new();
    private StoryWatch _lastStoryWatch;
    private long _nextStoryWatch;

    internal bool StoryActorBusy(int generation, int room, int actor) =>
        _storyViewers.Protects(Attempt, generation, room, actor, Environment.TickCount64);

    internal void TickStoryWatch(int generation, int room, int actor)
    {
        if (generation <= 0 || !CoopParty.IsPlayer(id)) return;
        var watch = new StoryWatch(Attempt, generation, id, room, actor);
        long now = Environment.TickCount64;
        if (actor == 0 && _lastStoryWatch.Actor == 0 || watch == _lastStoryWatch && now < _nextStoryWatch)
            return;
        _lastStoryWatch = watch;
        _nextStoryWatch = now + 650;
        _storyViewers.Report(watch, now);
        _ = SendLineSafe(watch.Pack());
    }

    private void ReceiveStoryWatch(string line, int? sender)
    {
        if (!StoryWatch.TryRead(line, IsHost, sender, out var watch) || watch.Attempt != Attempt ||
            watch.Seat == id) return;
        MainThreadPump.EnqueueCriticalMainThreadCoalesced($"story:{watch.Attempt}:{watch.Generation}:{watch.Seat}", () =>
        {
            if (!ReferenceEquals(LobbySession.NetRef, this) || !IsAlive || Attempt != watch.Attempt ||
                _cineGeneration != watch.Generation ||
                IsHost && (RunSeats() & (1 << (watch.Seat - 1))) == 0) return;
            _storyViewers.Report(watch, Environment.TickCount64);
            if (IsHost) _ = SendLineSafe(watch.Pack());
        });
    }
}

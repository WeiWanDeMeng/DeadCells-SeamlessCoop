using System.Globalization;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop;

[Flags]
internal enum WorldGate : byte
{
    None = 0,
    GardenBridge = 1,
    GiantDoor = 2,
    Cavern = 4,
    Cliff = 8,
    Shipwreck = 16,
    Richter = 32,
    FisherTeleport = 64,
    SpireKeys = 128,
    All = GardenBridge | GiantDoor | Cavern | Cliff | Shipwreck | Richter | FisherTeleport | SpireKeys
}

// A host's existing progress grants access to this run. This message is
// deliberately separate from SCDELTA, which describes new, durable progress.
internal readonly record struct WorldAccess(Guid Session, long Run, int Attempt, WorldGate Gates, string Runes, int Story = 0)
{
    internal string Pack() => FormattableString.Invariant(
        $"v4:{(byte)Gates}:{Session:N}:{Run}:{Attempt}:{Runes}:{Story}");

    internal bool BridgeOpen => Allows(WorldGate.GardenBridge);
    internal bool Allows(WorldGate gate) => (Gates & gate) != 0;
    internal WorldGate BorrowedGates(WorldGate owned) => Gates & ~owned;

    internal bool AllowsRune(string id)
    {
        if (!RuneCheck.UsingMovement || string.IsNullOrEmpty(Runes) || !ProgressRules.Traversal.Contains(id))
            return false;
        var list = Runes.AsSpan();
        foreach (var part in list.Split(','))
            if (list[part].SequenceEqual(id)) return true;
        return false;
    }

    internal static WorldGate FromStory(Unlocks story)
    {
        var flags = WorldGate.None;
        foreach (var (key, stage) in story)
            flags |= ForEvent(key, stage);
        return flags;
    }

    internal static WorldGate ForEvent(string key, int stage) => (key, stage) switch
    {
        (GardenBridge.StoryKey, 1) => WorldGate.GardenBridge,
        ("s:kingKilled" or "s:kickedBackByBerserk", 1) => WorldGate.GiantDoor,
        ("s:cavernDoorOpened", 1) => WorldGate.Cavern,
        (CliffPassage.StoryKey, 1) => WorldGate.Cliff,
        ("s:unlockKeyDoors-ShipwreckKey", 1) => WorldGate.Shipwreck,
        ("n:RichterNpc", >= 2) => WorldGate.Richter,
        ("n:Fisherfish", >= 3) => WorldGate.FisherTeleport,
        _ => WorldGate.None
    };

    internal bool Matches(RunLaunchDescriptor? launch, int attempt) =>
        launch != null && Session == launch.SessionId && Run == launch.RunId && Attempt == attempt;

    internal bool IsOlderThan(WorldAccess other) => Session == other.Session &&
        (Run < other.Run || (Run == other.Run && Attempt < other.Attempt));

    internal static bool TryParse(string wire, out WorldAccess value)
    {
        value = default;
        if (wire.Length > 160) return false;
        var fields = wire.Split(':');
        if (fields.Length != 7 || fields[0] != "v4" ||
            !int.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out int story) ||
            (story & ~StoryView.All) != 0 ||
            !byte.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mask) ||
            ((WorldGate)mask & ~WorldGate.All) != 0 ||
            !Guid.TryParseExact(fields[2], "N", out var session) || session == Guid.Empty ||
            !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var run) || run <= 0 ||
            !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) ||
            (fields[5].Length > 0 && fields[5].Split(',').Any(id => !ProgressRules.Traversal.Contains(id))))
            return false;
        value = new WorldAccess(session, run, attempt, (WorldGate)mask, fields[5], story);
        return true;
    }
}

// Only the native movement/interaction queries see a loan. In particular a
// nested pickup, achievement check or save must still see the personal record.
internal readonly ref struct RuneCheck
{
    [ThreadStatic] private static bool _movement;
    private readonly bool _previous;
    private RuneCheck(bool movement)
    {
        _previous = _movement;
        _movement = movement;
    }

    internal static bool UsingMovement => _movement;
    internal static RuneCheck Movement() => new(true);
    internal static RuneCheck Personal() => new(false);
    public void Dispose() => _movement = _previous;
}

using System.Text.Json;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private static InteractionSync? _instance;
    private sealed record Result(string Room, double X, double Y, string Action, int Kind)
    {
        internal string Key => FormattableString.Invariant($"{Room}:{X}:{Y}:{Kind}");
    }

    private static void NoteResult(Result value)
    {
        if (LobbySession.NetRef is { IsHost: true } && !RunResume.Restoring)
            RunResume.Remember(value.Key, JsonSerializer.Serialize(value));
    }

    private static bool DurableDoor(string action) =>
        action is "state_broken" or PlateDoorOpen or EntryOpen or EntryClosed or TumulusOpen ||
        action.StartsWith(KeyOpenPrefix, StringComparison.Ordinal);

    internal static void RecordDoor(string room, double x, double y, string action, bool broken)
    {
        if (action == "die" || broken) action = "state_broken";
        if (DurableDoor(action)) NoteResult(new(room, x, y, action, -1));
    }

    internal static bool ReadPersistent(string wire, int map, out string key, bool apply, int rift = 0)
    {
        key = "";
        if (_instance == null) return false;
        Result? r;
        try { r = JsonSerializer.Deserialize<Result>(wire); }
        catch (JsonException) { return false; }
        if (r?.Room == null || r.Action == null ||
            !r.Room.Contains("#" + map + "@", StringComparison.Ordinal) &&
                (rift <= 0 || r.Room != "Challenge#" + rift + "@0") ||
            !IsFinitePosition(r.X, r.Y)) return false;
        key = r.Key;
        if (r.Kind == -1)
        {
            if (!DurableDoor(r.Action)) return false;
            if (apply) _instance.ApplyRemoteDoorEvents([new(1, r.X, r.Y, r.Action, r.Action == "state_broken", r.Room)]);
            return true;
        }
        if (!Enum.IsDefined((FixtureKind)r.Kind)) return false;
        if (apply) _instance.ReceiveFixture((FixtureKind)r.Kind, r.Room, r.X, r.Y);
        return true;
    }
}

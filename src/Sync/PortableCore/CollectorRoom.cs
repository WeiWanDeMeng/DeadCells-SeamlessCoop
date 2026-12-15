namespace SeamlessCoop.PortableCore;

// switchRoom increments phase itself. Capture the fields it reads *before* that
// increment, never the post-teleport room from a newer state snapshot.
internal readonly record struct CollectorRoom(int Phase, int Drinks)
{
    private const int Rooms = 4;

    public int Encode() => Phase is >= 1 and <= Rooms && Drinks is >= 0 and <= 4
        ? Drinks * Rooms + Phase : 0;

    public static bool TryDecode(int? value, out CollectorRoom room)
    {
        room = default;
        if (value is not (>= 1 and <= Rooms * 5)) return false;
        int index = value.Value - 1;
        room = new(index % Rooms + 1, index / Rooms);
        return true;
    }
}

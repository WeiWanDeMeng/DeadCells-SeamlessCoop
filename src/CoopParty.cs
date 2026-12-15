namespace SeamlessCoop;

internal static class CoopParty
{
    // Seat 1 belongs to the host. Every peer omits its own seat from its local ghost slots.
    internal const int Capacity = 6;
    internal static bool IsPlayer(int id) => id is >= 1 and <= Capacity;
    internal static bool IsGuest(int id) => id is >= 2 and <= Capacity;

    internal static bool TryGetRemoteSlot(int local, int remote, out int slot)
    {
        slot = -1;
        if (!IsPlayer(local) || !IsPlayer(remote) || local == remote)
            return false;
        slot = remote < local ? remote - 1 : remote - 2;
        return true;
    }

    // Fixed by player ID so the same teammate has the same color on every screen.
    internal static int Color(int id) => id switch
    {
        1 => 0xFFD36B,
        2 => 0x6FE4FF,
        3 => 0xFF97BB,
        4 => 0x94F399,
        5 => 0xC3A2FF,
        6 => 0xFF985C,
        _ => 0xFFFFFF
    };

    internal static bool CanStart(int connectedGuests, int displayedPlayers, int readyPlayers) =>
        connectedGuests is >= 1 and < Capacity &&
        displayedPlayers == connectedGuests + 1 && readyPlayers == displayedPlayers;
}

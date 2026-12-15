using System.Globalization;

namespace SeamlessCoop.Interaction;

// Absolute destination in cells. The shaft stays fixed even as the platform moves.
public readonly record struct InterElevatorEvent(int UserId, long Sequence, string LevelId,
    int Room, int Left, int Right, int Top, int Bottom, int Destination)
{
    internal bool Valid => CoopParty.IsPlayer(UserId) && Sequence > 0 &&
        !string.IsNullOrWhiteSpace(LevelId) && LevelId.Length <= 128 &&
        !LevelId.Contains('|') && !LevelId.Contains('\r') && !LevelId.Contains('\n') &&
        Room >= 0 && Left >= 0 && Left <= Right && Top >= 0 && Top < Bottom &&
        Destination >= Top && Destination <= Bottom;

    internal bool Matches(int left, int right, int top, int bottom) =>
        Left == left && Right == right && Top == top && Bottom == bottom;

    internal string Payload() => string.Create(CultureInfo.InvariantCulture,
        $"{UserId}|{Sequence}|{LevelId}|{Room}|{Left}|{Right}|{Top}|{Bottom}|{Destination}");

    internal static bool TryRead(string payload, int? sender, out InterElevatorEvent trip)
    {
        trip = default;
        var p = payload.Split('|');
        if (p.Length != 9 || !Number(p[0], out int user) ||
            !long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) ||
            !Number(p[3], out int room) || !Number(p[4], out int left) ||
            !Number(p[5], out int right) || !Number(p[6], out int top) ||
            !Number(p[7], out int bottom) || !Number(p[8], out int dest))
            return false;
        trip = new(sender ?? user, sequence, p[2], room, left, right, top, bottom, dest);
        return trip.Valid;
    }

    private static bool Number(string s, out int n) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
}

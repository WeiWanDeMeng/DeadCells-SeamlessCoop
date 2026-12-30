using System.Globalization;

namespace SeamlessCoop.PortableCore;

// MobAttack carries the release sequence and the exact launch position.
// Non-final mega rows also carry the next native dash destination, in cells.
internal readonly record struct EyeBurst(int Phase, int Remaining, int X, int Y)
{
    internal const string Prefix = "@eye:burst:";

    internal string Encode() => FormattableString.Invariant($"{Prefix}{Phase}:{Remaining}:{X}:{Y}");

    internal static bool TryRead(string packet, int? sequence, int cast, int phase, int pending, out EyeBurst row,
        bool mega = true)
    {
        row = default;
        if (cast <= 0 || sequence != cast || pending < 1 || pending > (mega ? 20 : 3) || phase is < 1 or > 7 ||
            !packet.StartsWith(Prefix, StringComparison.Ordinal) || packet.Length > Prefix.Length + 18) return false;
        var parts = packet[Prefix.Length..].Split(':');
        if (parts.Length != 4 || !Number(parts[0], out int p) || p != phase ||
            !Number(parts[1], out int left) || left != pending - 1 ||
            !Number(parts[2], out int x) || !Number(parts[3], out int y) ||
            (!mega || left == 0 ? x != 0 || y != 0 : x == 0 || y == 0)) return false;
        row = new(p, left, x, y);
        return true;
    }

    private static bool Number(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
}

using System.Globalization;

namespace SeamlessCoop.PortableCore;

// The cast sequence travels in MobAttack.Data. Only the bat pattern also
// needs coordinates: vanilla shuffles the rows and jitters each bat's X.
internal readonly record struct DraculaRow(int Index, int First = 0, int Second = 0)
{
    internal const string Prefix = "@dooku:row:";
    internal string Encode() => FormattableString.Invariant($"{Prefix}{Index}:{First}:{Second}");

    internal static bool TryRead(string packet, int? sequence, int expected, int previous, int count, out DraculaRow row)
    {
        row = default;
        if (expected <= 0 || sequence != expected || count <= 0 ||
            !packet.StartsWith(Prefix, StringComparison.Ordinal) || packet.Length > Prefix.Length + 32) return false;
        var parts = packet[Prefix.Length..].Split(':');
        if (parts.Length != 3 || !Number(parts[0], out int index) || index <= previous || index >= count ||
            !Number(parts[1], out int first) || !Number(parts[2], out int second) ||
            (first == 0) != (second == 0)) return false;
        row = new(index, first, second);
        return true;
    }

    private static bool Number(string value, out int n) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out n);
}

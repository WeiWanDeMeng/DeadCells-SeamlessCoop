using System.Globalization;

namespace SeamlessCoop.PortableCore;

// A line is used again by every later slash in this phase. Keep the native
// doubles through the round trip, including a line right on the dodge boundary.
internal readonly record struct QueenSlice(double X, double Y, double Angle)
{
    internal const string Prefix = "@queen:cut:";

    public string Encode() => FormattableString.Invariant($"{Prefix}{X:R}:{Y:R}:{Angle:R}");

    public static bool TryRead(string packet, int? phase, int current, out QueenSlice cut)
    {
        cut = default;
        if (phase is not (2 or 4 or 6) || phase != current || packet.Length > 96 ||
            !packet.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var fields = packet[Prefix.Length..].Split(':');
        if (fields.Length != 3 || !Number(fields[0], out double x) || !Number(fields[1], out double y) ||
            !Number(fields[2], out double angle) || angle <= 0 || angle >= Math.PI) return false;
        cut = new(x, y, angle);
        return true;
    }

    private static bool Number(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}

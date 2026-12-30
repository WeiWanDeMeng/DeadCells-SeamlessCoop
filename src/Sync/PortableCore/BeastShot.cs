using System.Globalization;

namespace SeamlessCoop.PortableCore;

// One reliable launch per actual projectile. Positions are in eighths of a
// pixel, velocities in 1/100000 of a grid cell per tick.
internal readonly record struct BeastShot(char Kind, double Vx, double Vy, double Value)
{
    public const string Prefix = "@beast:shot:";
    public const char Rock = 'r', Boulder = 'b', Flame = 'f', Rain = 's';
    private const int Scale = 100000;

    public string Encode() => FormattableString.Invariant(
        $"{Prefix}{Kind}:{Math.Round(Vx * Scale)}:{Math.Round(Vy * Scale)}:{Math.Round(Value * Scale)}");

    public static bool TryRead(string packet, out BeastShot shot)
    {
        shot = default;
        if (!packet.StartsWith(Prefix, StringComparison.Ordinal) || packet.Length > 56) return false;
        var parts = packet[Prefix.Length..].Split(':');
        if (parts.Length != 4 || parts[0].Length != 1 || !Read(parts[1], out double vx) ||
            !Read(parts[2], out double vy) || !Read(parts[3], out double value) ||
            Math.Abs(vx) > 5 || Math.Abs(vy) > 5) return false;
        char kind = parts[0][0];
        if (kind is Rock or Boulder)
        {
            if (value is < 1 or > 1000 || Math.Truncate(value) != value) return false;
        }
        else if (kind is not (Rain or Flame) || value is <= 0 or > 6) return false;
        shot = new(kind, vx, vy, value);
        return true;
    }

    private static bool Read(string s, out double number)
    {
        bool ok = int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int scaled);
        number = (double)scaled / Scale;
        return ok;
    }
}

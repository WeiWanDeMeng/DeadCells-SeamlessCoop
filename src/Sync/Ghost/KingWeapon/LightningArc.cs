using System.Globalization;

namespace SeamlessCoop;

internal enum LightningEffect { Beam, Whip, WhipFront, ThunderShield, AreaShield }

// A single particle burst, never a persistent attack. Offsets are relative to
// the caster's feet so the effect follows the rendered ghost under latency.
internal readonly record struct LightningArc(int X, int Y, int EndX, int EndY, int Curve, int Color, int Fade,
    LightningEffect Effect = LightningEffect.Beam)
{
    internal const string Prefix = "__sc_arc,";

    internal static bool IsBeam(string? kind) =>
        string.Equals(kind, "Lightning", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(kind, "LightningBolt", StringComparison.OrdinalIgnoreCase);

    // Chained segments can start on a second target, far from the caster.
    internal bool Valid => Effect is >= LightningEffect.Beam and <= LightningEffect.AreaShield &&
        X is >= -720 and <= 720 && Y is >= -720 and <= 720 &&
        (Effect != LightningEffect.Beam || X is >= -96 and <= 96 && Y is >= -96 and <= 96) &&
        EndX is >= -720 and <= 720 && EndY is >= -720 and <= 720 &&
        Curve is >= -64 and <= 64 && (X != EndX || Y != EndY);

    internal string Pack() => Effect == LightningEffect.Beam
        ? string.Create(CultureInfo.InvariantCulture, $"{Prefix}{X},{Y},{EndX},{EndY},{Curve},{Color},{Fade}")
        : string.Create(CultureInfo.InvariantCulture, $"{Prefix}{X},{Y},{EndX},{EndY},{Curve},{Color},{Fade},{(int)Effect}");

    internal static bool TryRead(NetNode.RemoteAttack attack, int map, int room, out LightningArc arc)
    {
        arc = default;
        if (map <= 0 || room < 0 || attack.Slot != -1 || attack.PermanentId != map ||
            attack.Ammo != room || attack.Action != RemoteAttackAction.Attack ||
            attack.Kind is not { Length: <= 96 } text || !text.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var fields = text.AsSpan(Prefix.Length);
        var effect = LightningEffect.Beam;
        if (fields.Length >= 2 && fields[^2] == ',' && fields[^1] is >= '1' and <= '4' &&
            fields.Count(',') == 7)
        {
            effect = (LightningEffect)(fields[^1] - '0');
            fields = fields[..^2];
        }
        Span<int> data = stackalloc int[7];
        for (int i = 0; i < data.Length; i++)
        {
            int end = i == data.Length - 1 ? fields.Length : fields.IndexOf(',');
            if (end < 1 || !int.TryParse(fields[..end], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out data[i])) return false;
            if (i < data.Length - 1) fields = fields[(end + 1)..];
        }
        arc = new(data[0], data[1], data[2], data[3], data[4], data[5], data[6], effect);
        return arc.Valid;
    }
}

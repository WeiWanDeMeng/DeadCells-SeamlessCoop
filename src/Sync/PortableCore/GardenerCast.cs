namespace SeamlessCoop.PortableCore;

// The Scarecrow chooses these values in its AI, before prepare or execute.
// Keep them on the cast rather than on a later, independently timed snapshot.
internal readonly record struct GardenerCast(
    bool Plant, bool Side, bool Left, bool Right, int Hits, int Hoes, int Loop,
    double Speed, double SkillSpeed)
{
    private const int Tag = 1 << 30;
    private const int SpeedMask = 511;

    public int Encode()
    {
        if (Hits is < 0 or > 2 || Hoes is < 0 or > 7 || Loop is < 0 or > 7 ||
            Speed is not (>= .01 and <= 5.11) || SkillSpeed is not (>= .01 and <= 5.11)) return 0;
        return Tag | (Plant ? 1 : 0) | (Side ? 2 : 0) | (Left ? 4 : 0) | (Right ? 8 : 0) |
            (Hits << 4) | (Hoes << 6) | (Loop << 9) |
            ((int)Math.Round(Speed * 100) << 12) | ((int)Math.Round(SkillSpeed * 100) << 21);
    }

    public static bool TryDecode(int? data, out GardenerCast cast)
    {
        cast = default;
        if (data is not (>= Tag)) return false;
        int n = data.Value;
        cast = new((n & 1) != 0, (n & 2) != 0, (n & 4) != 0, (n & 8) != 0,
            (n >> 4) & 3, (n >> 6) & 7, (n >> 9) & 7,
            ((n >> 12) & SpeedMask) / 100d, ((n >> 21) & SpeedMask) / 100d);
        return cast.Hits <= 2 && cast.Speed > 0 && cast.SkillSpeed > 0;
    }
}

namespace SeamlessCoop.PortableCore;

// The Hand throws a pair. The first target is an integer cell. The second
// is 3..4 cells to either side, 0..2 cells above the first. Preserve the
// fractional offset without adding a second release to the skill queue.
internal readonly record struct ThroneVolley(int X, int Y, double SideX, int SideY)
{
    public int Encode()
    {
        double offset = Math.Abs(SideX - X);
        if (X is < 0 or > 511 || Y is < 0 or > 511 || SideY < 0 ||
            Y - SideY is < 0 or > 2 || offset is not (>= 3 and <= 4)) return 0;
        int fraction = (int)Math.Round((offset - 3) * 1000);
        return X | (Y << 9) | ((Y - SideY) << 18) | (SideX < X ? 1 << 20 : 0) | (fraction << 21);
    }

    public static bool TryDecode(int? data, out ThroneVolley volley)
    {
        volley = default;
        if (data is not (> 0)) return false;
        int n = data.Value, x = n & 511, y = (n >> 9) & 511;
        int dy = (n >> 18) & 3, fraction = n >> 21;
        if (dy > 2 || dy > y || fraction > 1000) return false;
        double dx = (3 + fraction / 1000d) * ((n & (1 << 20)) == 0 ? 1 : -1);
        volley = new(x, y, x + dx, y - dy);
        return true;
    }
}

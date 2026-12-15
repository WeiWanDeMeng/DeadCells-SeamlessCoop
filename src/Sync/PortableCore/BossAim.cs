namespace SeamlessCoop.PortableCore;

internal static class BossAim
{
    // Replace only this tick's acceleration. Preserve existing momentum,
    // difficulty-dependent speed and the native arrival radius.
    internal static (double X, double Y) Redirect(double vx, double vy, double nextX, double nextY,
        double x, double y, double stop)
    {
        double distance = Math.Sqrt(x * x + y * y);
        if (!double.IsFinite(distance)) return (nextX, nextY);
        if (distance <= 0 || distance < stop) return (vx, vy);
        double ax = nextX - vx, ay = nextY - vy;
        double step = Math.Sqrt(ax * ax + ay * ay) / distance;
        return (vx + x * step, vy + y * step);
    }

    internal static double Approach(double from, double target, double gap, double left, double right)
    {
        var offset = from < target ? -gap : gap;
        var preferred = target + offset;
        if (left >= right) return from;
        return preferred >= left && preferred <= right ? preferred : Math.Clamp(target - offset, left, right);
    }
}

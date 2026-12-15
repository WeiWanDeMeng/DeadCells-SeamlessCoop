using System.Diagnostics;

namespace SeamlessCoop.PortableCore;

// Smooth the step between network samples. Keep the original coordinates in
// NetNode for range checks and never extrapolate into an unknown platform.
internal struct RemoteMotion
{
    private long _sequence, _arrival;
    private int? _room;
    private string? _level;
    private double _x, _y, _offsetX, _offsetY, _durationMs;

    internal (double X, double Y) Sample(double x, double y, long sequence, string? level,
        int? room, bool immediate, long now)
    {
        if (immediate)
        {
            this = default;
            return (x, y);
        }

        if (sequence != _sequence)
        {
            var gapMs = Stopwatch.GetElapsedTime(_arrival, now).TotalMilliseconds;
            var dx = _x - x;
            var dy = _y - y;
            var distanceSq = dx * dx + dy * dy;
            _durationMs = 0;
            if (_sequence > 0 && sequence > _sequence && _room == room && _level == level &&
                gapMs is > 22 and <= 250 && distanceSq is > 1 and < 72 * 72)
            {
                // Spread a normal 30 Hz step over two render frames. Never
                // extrapolate a lost frame past a platform or a room boundary.
                var scale = Math.Min(0.5, 18 / Math.Sqrt(distanceSq));
                _offsetX = dx * scale;
                _offsetY = dy * scale;
                _durationMs = Math.Min(50, gapMs / 2);
            }
            _sequence = sequence;
            _arrival = now;
            _room = room;
            _level = level;
        }

        var remaining = _durationMs == 0 ? 0 :
            Math.Clamp(1 - Stopwatch.GetElapsedTime(_arrival, now).TotalMilliseconds / _durationMs, 0, 1);
        _x = x + _offsetX * remaining;
        _y = y + _offsetY * remaining;
        return (_x, _y);
    }
}

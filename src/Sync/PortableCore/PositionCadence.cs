using System.Diagnostics;

namespace SeamlessCoop.PortableCore;

// Render rate can exceed 200 Hz. One pose is fanned out to every other player.
// Keep periodically correcting stationary ghosts, even after a lost final pose.
internal struct PositionCadence
{
    private static readonly long Moving = Stopwatch.Frequency / 30;
    private static readonly long Stationary = Stopwatch.Frequency / 8;
    private long _nextMove, _lastSent;
    private double _x, _y;
    private int _dir, _room, _shaft, _attempt;
    private bool _homunculus;
    private string? _level;

    internal bool ShouldSend(long now, double x, double y, int dir, string level, int room, int shaft, int attempt,
        bool homunculus = false)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || string.IsNullOrEmpty(level) || room < 0) return false;
        double dx = x - _x, dy = y - _y;
        var distanceSq = dx * dx + dy * dy;
        bool immediate = level != _level || room != _room || shaft != _shaft || homunculus != _homunculus ||
                         attempt != _attempt || dir != _dir || distanceSq >= 72 * 72;
        if (!immediate)
        {
            if (now < _nextMove) return false;
            // The head can move even when the body is completely stationary.
            if (!homunculus && distanceSq < 0.25 * 0.25 && now - _lastSent < Stationary) return false;
        }

        // Account for fractional render frames without catching up after a stall.
        _nextMove = immediate || now - _nextMove > Moving / 2 ? now + Moving : _nextMove + Moving;
        _lastSent = now;
        _homunculus = homunculus;
        (_x, _y, _dir, _level, _room, _shaft, _attempt) = (x, y, dir, level, room, shaft, attempt);
        return true;
    }
}

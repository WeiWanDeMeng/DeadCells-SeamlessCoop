using System;

namespace SeamlessCoop.Interaction;

// Game.ftime counts sixty units per second. Keep its offset private to
// environmental devices. Never move a level, animation, or combat clock.
internal sealed class DeviceTiming
{
    private double _last = -1, _offset, _previous, _target, _local;
    internal double Shift { get; private set; }
    internal bool Ready => _last >= 0;

    internal void Advance(double local)
    {
        if (!Ready || local <= _local) return;
        // Even a batch of old heartbeats received together cannot wind back
        // a swing or sweep the same collision arc twice.
        double limit = Math.Min((local - _local) * .25, 2);
        Shift += Math.Clamp(_target - Shift, -limit, limit);
        _local = local;
    }

    internal void Observe(double host, double local)
    {
        if (host <= _last) return;
        var sample = host - local;
        if (!Ready || local < _local)
        {
            _local = local;
            _offset = _previous = _target = Shift = sample;
        }
        else
        {
            Advance(local);
            // A queued heartbeat can be old. Use the freshest of three
            // deliveries and slew only the drift between the two game clocks.
            var best = Math.Max(sample, Math.Max(_offset, _previous));
            _target = Math.Abs(best - Shift) > 12 ? best : Shift + Math.Clamp((best - Shift) * .25, -1, 1);
            _previous = _offset;
            _offset = sample;
        }
        _last = host;
    }

    internal static double PriorShot(ref double highWater, double now)
    {
        var previous = highWater;
        if (previous >= now) return now;
        highWater = now;
        return previous < 0 || now - previous > 12 ? now : previous;
    }

    internal static double SawCooldown(double frame, double period, double remaining, bool waking = false)
    {
        if (period <= 4 || frame < 0) return remaining;
        var phase = frame % period;
        // The first local activation otherwise fires an extra blade whenever
        // another player enters the room. Join the next shared volley instead.
        if (waking && remaining <= 0) return phase < 2 ? 0 : period - phase;
        if (remaining <= 2) return remaining;
        var delta = period - phase - remaining;
        // Take the shortest way around the phase. A newly activated saw
        // must not fire a second volley immediately before a clock boundary.
        if (delta > period * .5) delta -= period;
        if (delta < -period * .5) delta += period;
        return Math.Abs(delta) > 2 ? remaining + Math.Clamp(delta, -.4, .4) : remaining;
    }

    // Both rotating trap constructors add a local random offset of ±0.2
    // radians. Derive the same small variation per pivot, without touching
    // the run's RNG, the direction or the spacing of the trap groups.
    internal static double PivotOffset(int seed, int x, int y, int group)
    {
        unchecked
        {
            uint value = (uint)seed;
            value = value * 16777619u ^ (uint)x;
            value = value * 16777619u ^ (uint)y;
            value = value * 16777619u ^ (uint)group;
            value = (value ^ (value >> 16)) * 2654435761u;
            return (value / (double)uint.MaxValue - .5) * .4;
        }
    }

    internal static double SpikeTimer(double frame, double tIn, double tOut, bool inGround, double remaining)
    {
        if (tIn <= 0 || tOut <= 0 || frame < 0) return remaining;
        var phase = frame % (tIn + tOut);
        bool hidden = phase < tIn;
        var age = hidden ? phase : phase - tIn;
        var desired = (hidden ? tIn : tOut) - age;
        // Leave the native transition in charge of the animation and damage.
        // One update of hysteresis prevents a second transition at a boundary.
        if (hidden != inGround) return age > 2 && desired > 2 ? .001 : remaining;
        return Math.Abs(desired - remaining) > 2 ? desired : remaining;
    }

    // The first deactivation includes the marker's offset. Later ones are
    // two full half-periods apart. Correct only the quiet part of the next
    // gap, leaving both the warning and the dangerous phase at full length.
    internal static double WallGapShift(double frame, double first, double half, double quiet, bool distant)
    {
        if (half <= 0 || first <= 0 || frame < 0 || quiet <= 2) return 0;
        double error = Math.IEEERemainder(first - frame, 2 * half);
        if (Math.Abs(error) <= 1) return 0;
        double limit = quiet * (distant ? .5 : .15);
        return Math.Clamp(error, -limit, limit);
    }

    internal static bool ReleaseBarrel(int cycle, int step, int previous, double last, double now) =>
        cycle > 0 && cycle > previous &&
        (step == 0 || previous == cycle - 1 && last >= 0 && now - last is >= 0 and < 10);

    internal static (int Cycle, int Step) BarrelPhase(double frame, double initialDelay, double repeat)
    {
        // BarrelSpawner increments by 1/30 on non-launch ticks and resets
        // to zero on the launch tick. Preserve its extra reset tick.
        int period = Math.Max(1, (int)Math.Ceiling(repeat * 30 - 1e-6)) + 1;
        int step = (int)Math.Floor((frame - initialDelay * 60) * .5);
        return step < 0 ? (0, step) : (1 + step / period, step % period);
    }
}

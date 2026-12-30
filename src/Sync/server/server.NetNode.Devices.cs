using System.Globalization;
using SeamlessCoop;
using SeamlessCoop.Interaction;

public sealed partial class NetNode
{
    private readonly PendingQueue<DevicePulse> _pendingDevices = new(PendingInteractionLimit);

    internal bool TryReadDevices(out List<DevicePulse> pulses) => TryConsumePending(_pendingDevices, out pulses);

    internal void SendDevice(DevicePulse pulse)
    {
        if (HasAnyConnection()) SendRaw(pulse.Pack(Attempt, ID));
    }

    // Guest activations must reach the other guests even while the host is
    // inside an unrelated sublevel. Only the host supplies the clock.
    private bool TryQueueDevice(string line, int? senderId, out string? forwardLine)
    {
        forwardLine = null;
        const string prefix = "SCTRAP|";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (line.Length > 320 || !TryReadAttempt(line, prefix.Length, out var payload) ||
            !DevicePulse.TryRead(payload, out var pulse)) return true;
        if (IsHost)
        {
            if (senderId is not > 1 || !CoopParty.IsPlayer(senderId.Value) || pulse.Kind == DeviceKind.Clock)
                return true;
            pulse = pulse with { Seat = senderId.Value };
            forwardLine = pulse.Pack(Attempt, pulse.Seat) + "\n";
        }
        else if (senderId is not (null or 1) || pulse.Seat == ID ||
                 pulse.Kind == DeviceKind.Clock && pulse.Seat != 1) return true;

        lock (_sync) AddBoundedLocked(_pendingDevices, pulse, PendingInteractionLimit);
        return true;
    }
}

namespace SeamlessCoop.Interaction
{
    internal enum DeviceKind { Clock, Spent, Spikes, Bomb, Pull, BarrelHit, BarrelEnd }

    internal readonly record struct BarrelMotion(double X, double Y, double Dx, double Dy, double Bdx, double Bdy,
        double Elapsed, int Flags);

    internal readonly record struct DevicePulse(int Seat, DeviceKind Kind, string Room, int X, int Y, double Frame,
        int Cycle = 0, BarrelMotion Motion = default)
    {
        internal string Pack(int attempt, int seat)
        {
            var line = FormattableString.Invariant($"SCTRAP|{attempt}|{seat}|{(int)Kind}|{Room}|{X}|{Y}|{Frame:F2}|{Cycle}");
            if (Kind is not (DeviceKind.BarrelHit or DeviceKind.BarrelEnd)) return line;
            var m = Motion;
            return line + FormattableString.Invariant($"|{m.X:F4}|{m.Y:F4}|{m.Dx:F5}|{m.Dy:F5}|{m.Bdx:F5}|{m.Bdy:F5}|{m.Elapsed:F4}|{m.Flags}");
        }

        internal static bool TryRead(string payload, out DevicePulse pulse)
        {
            pulse = default;
            var p = payload.Split('|');
            static bool Int(string raw, int max, out int result) =>
                int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result <= max;
            static bool Num(string raw, double min, double max, out double result) =>
                double.TryParse(raw, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out result) && result >= min && result <= max;

            if (p.Length is not (7 or 15) || !Int(p[0], CoopParty.Capacity, out var seat) ||
                !CoopParty.IsPlayer(seat) || !Int(p[1], (int)DeviceKind.BarrelEnd, out var kind) ||
                p[2].Length is 0 or > 112 || !p[2].Contains('#') || !p[2].Contains('@') ||
                p[2].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('#' or '@' or '_' or '-' or '.')) ||
                !Int(p[3], 32767, out var x) || !Int(p[4], 32767, out var y) ||
                !Num(p[5], 0, 1e10, out var frame) || !Int(p[6], 100_000_000, out var cycle)) return false;
            var motion = default(BarrelMotion);
            if ((DeviceKind)kind is DeviceKind.BarrelHit or DeviceKind.BarrelEnd)
            {
                if (p.Length != 15 || !Num(p[7], 0, 32768, out var px) || !Num(p[8], 0, 32768, out var py) ||
                    !Num(p[9], -5, 5, out var dx) || !Num(p[10], -5, 5, out var dy) ||
                    !Num(p[11], -5, 5, out var bx) || !Num(p[12], -5, 5, out var by) ||
                    !Num(p[13], -10, 1e5, out var elapsed) || !Int(p[14], 15, out var flags)) return false;
                motion = new(px, py, dx, dy, bx, by, elapsed, flags);
            }
            else if (p.Length != 7) return false;
            pulse = new(seat, (DeviceKind)kind, p[2], x, y, frame, cycle, motion);
            return true;
        }
    }
}

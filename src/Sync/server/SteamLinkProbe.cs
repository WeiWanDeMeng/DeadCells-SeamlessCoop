using System.Diagnostics;
using System.Globalization;
using System.Text;
using Steamworks;

namespace SeamlessCoop.Network;

// One pair every three seconds per peer. The reliable half also serves as the
// existing keep-alive. Echo at the reader, before the game-thread handoff.
internal sealed class SteamLinkProbe
{
    private readonly object _sync = new();
    private long _stamp;
    private double? _reliable, _datagram;
    private long _lastRequestR, _lastRequestU;

    internal readonly record struct Reading(bool HasPrevious, double? ReliableMs, double? DatagramMs);
    internal Reading Begin(long now)
    {
        lock (_sync)
        {
            var reading = new Reading(_stamp != 0, _reliable, _datagram);
            _stamp = now;
            _reliable = _datagram = null;
            return reading;
        }
    }

    internal static byte[] Packet(long stamp, bool reliable, bool echo) =>
        Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{(echo ? "SPONG" : "SPING")}|{(reliable ? 'R' : 'U')}|{stamp}\n"));

    internal bool Handle(string line, long now, out byte[]? reply, out EP2PSend mode)
    {
        reply = null;
        mode = EP2PSend.k_EP2PSendUnreliable;
        var echo = line.StartsWith("SPONG|", StringComparison.Ordinal);
        if (!echo && !line.StartsWith("SPING|", StringComparison.Ordinal)) return false;
        if (line.Length is < 9 or > 27 || line[7] != '|' || line[6] is not ('R' or 'U') ||
            !long.TryParse(line.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) ||
            stamp <= 0) return true;
        var reliable = line[6] == 'R';
        if (reliable) mode = EP2PSend.k_EP2PSendReliable;
        lock (_sync)
        {
            if (echo)
            {
                if (stamp != _stamp || now < stamp) return true;
                var elapsed = Stopwatch.GetElapsedTime(stamp, now).TotalMilliseconds;
                if (reliable) _reliable ??= elapsed;
                else _datagram ??= elapsed;
            }
            else
            {
                ref var last = ref (reliable ? ref _lastRequestR : ref _lastRequestU);
                if (last != 0 && now - last < Stopwatch.Frequency / 4) return true;
                last = now;
                reply = Packet(stamp, reliable, true);
            }
        }
        return true;
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace SeamlessCoop;

/// <summary>Wire encoder for mob sync protocol lines (in-process only).</summary>
internal static class MobWireCodec
{
    private const char EntrySep = ';';
    private const char EventSep = '\u00A7';

    private static readonly ThreadLocal<StringBuilder> MobLineBuilder = new(() => new StringBuilder(4096));

    public static string BuildMobStatesLine(IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBSTATE|");
        AppendJoinedStates(sb, states);
        sb.Append('\n');
        return sb.ToString();
    }

    public static string BuildMobMovesLine(IReadOnlyList<NetNode.MobMoveSnapshot> moves)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBMOVE|");
        if (moves != null)
        {
            for (int i = 0; i < moves.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var m = moves[i];
                AppendInvariant(sb, m.Index);
                sb.Append(',');
                AppendInvariant(sb, m.X);
                sb.Append(',');
                AppendInvariant(sb, m.Y);
                sb.Append(',');
                AppendInvariant(sb, m.Dir);
                sb.Append(',');
                AppendInvariant(sb, m.Generation);
                sb.Append(',');
                sb.Append(m.AnimPayload ?? string.Empty);
                sb.Append(',');
                AppendInvariant(sb, m.Time);
                sb.Append(',');
                AppendInvariant(sb, m.Dx);
                sb.Append(',');
                AppendInvariant(sb, m.Dy);
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    public static string BuildMobAttackLine(NetNode.MobAttack attack)
    {
        string encodedSkill;
        try
        {
            encodedSkill = System.Uri.EscapeDataString(attack.SkillId ?? string.Empty);
        }
        catch
        {
            encodedSkill = attack.SkillId ?? string.Empty;
        }

        var hasData = attack.Data.HasValue ? "1" : "0";
        var data = attack.Data.HasValue
            ? attack.Data.Value.ToString(CultureInfo.InvariantCulture)
            : "0";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"MOBATK|{attack.Index},{encodedSkill},{(attack.RequiresTargetInArea ? 1 : 0)},{hasData},{data},{attack.X},{attack.Y},{attack.TargetUserId},{attack.Dir},{attack.Generation}\n");
    }

    // A host hit may be the first reliable HP sample after a spawn or
    // promotion. Mark the maximum explicitly to distinguish it from damage.
    internal static string HostHit(int life, int maxLife)
    {
        int max = Math.Max(1, maxLife);
        return string.Create(CultureInfo.InvariantCulture, $"hit|{Math.Clamp(life, 0, max)}|m{max}");
    }

    public static string BuildMobEventsLine(IReadOnlyList<NetNode.MobEventUpdate> updates)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBEVENT|");
        if (updates != null)
        {
            for (int i = 0; i < updates.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var u = updates[i];
                AppendInvariant(sb, u.Index);
                sb.Append(',');
                AppendInvariant(sb, u.X);
                sb.Append(',');
                AppendInvariant(sb, u.Y);
                sb.Append(',');
                AppendInvariant(sb, u.Dir);
                sb.Append(',');
                AppendInvariant(sb, u.Generation);
                if (!string.IsNullOrWhiteSpace(u.Type))
                {
                    sb.Append(',');
                    sb.Append(u.Type);
                }

                if (u.Events != null && u.Events.Count > 0)
                {
                    for (int j = 0; j < u.Events.Count; j++)
                    {
                        sb.Append(EventSep);
                        sb.Append(u.Events[j] ?? string.Empty);
                    }
                }
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    public static string BuildMobDrawLine(int userId, int mobIndex, bool isOutOfGame, bool isOnScreen, int generation = 0)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"MOBDRAW|{userId}|{mobIndex}|{(isOutOfGame ? 1 : 0)}|{(isOnScreen ? 1 : 0)}|{generation}\n");
    }

    public static string BuildMobDrawLine(IReadOnlyList<NetNode.MobDraw> draws)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBDRAW|");
        if (draws != null)
        {
            for (int i = 0; i < draws.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var d = draws[i];
                AppendInvariant(sb, d.UserId);
                sb.Append('|');
                AppendInvariant(sb, d.MobIndex);
                sb.Append('|');
                sb.Append(d.IsOutOfGame ? '1' : '0');
                sb.Append('|');
                sb.Append(d.IsOnScreen ? '1' : '0');
                sb.Append('|');
                AppendInvariant(sb, d.Generation);
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// MOBREG|&lt;generation&gt;|&lt;netId&gt;,&lt;escapedType&gt;,&lt;x&gt;,&lt;y&gt;[,&lt;summonerId&gt;[,&lt;flags&gt;]];...
    /// Complete snapshots prefix the table with #count|. Runtime adds and
    /// individual records sent with a death have no such prefix.
    /// Type is Uri-escaped so commas/pipes in signatures cannot break the table.
    /// </summary>
    public static string BuildMobRegistryLine(int generation, IReadOnlyList<NetNode.MobRegistryEntry> entries, bool complete = false)
    {
        var sb = MobLineBuilder.Value!;
        sb.Clear();
        sb.Append("MOBREG|");
        AppendInvariant(sb, generation);
        sb.Append('|');
        if (entries != null)
        {
            if (complete && entries.Count > 0)
            {
                sb.Append('#');
                AppendInvariant(sb, entries.Count);
                sb.Append('|');
            }
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0)
                    sb.Append(EntrySep);

                var e = entries[i];
                AppendInvariant(sb, e.NetId);
                sb.Append(',');
                string encodedType;
                try
                {
                    encodedType = Uri.EscapeDataString(e.Type ?? string.Empty);
                }
                catch
                {
                    encodedType = e.Type ?? string.Empty;
                }

                sb.Append(encodedType);
                sb.Append(',');
                AppendInvariant(sb, e.X);
                sb.Append(',');
                AppendInvariant(sb, e.Y);
                var flags = (e.Elite ? 1 : 0) | (e.HostSpawn ? 2 : 0) | (e.CampCells << 2);
                if (e.SummonerId > 0 || flags != 0 || e.Room > 0)
                {
                    sb.Append(',');
                    AppendInvariant(sb, e.SummonerId);
                    if (flags != 0 || e.Room > 0)
                    {
                        sb.Append(',');
                        AppendInvariant(sb, flags);
                        if (e.Room > 0)
                        {
                            sb.Append(',');
                            AppendInvariant(sb, e.Room);
                        }
                    }
                }
            }
        }
        sb.Append('\n');
        return sb.ToString();
    }

    public static string BuildMobDieLine(NetNode.MobDie die)
    {
        var encodedType = string.IsNullOrWhiteSpace(die.Type)
            ? string.Empty
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(die.Type));
        var tail = die.Despawn
            ? die.PromotedTo > 0 ? "|remove|" + die.PromotedTo.ToString(CultureInfo.InvariantCulture) : "|remove"
            : die.WeaponStrike > 0 ? FormattableString.Invariant($"|kill|{die.KillerSeat}|{die.WeaponStrike}")
            : die.KillerSeat > 0 ? FormattableString.Invariant($"|by|{die.KillerSeat}") : "";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"MOBDIE|{die.UserId}|{die.MobIndex}|{die.X}|{die.Y}|{die.Generation}|{encodedType}{tail}\n");
    }

    private static void AppendJoinedStates(StringBuilder sb, IReadOnlyList<NetNode.MobStateSnapshot>? states)
    {
        if (states == null)
            return;

        for (int i = 0; i < states.Count; i++)
        {
            if (i > 0)
                sb.Append(EntrySep);

            var s = states[i];
            AppendInvariant(sb, s.Index);
            sb.Append(',');
            AppendInvariant(sb, s.X);
            sb.Append(',');
            AppendInvariant(sb, s.Y);
            sb.Append(',');
            AppendInvariant(sb, s.Dir);
            sb.Append(',');
            AppendInvariant(sb, s.Life);
            sb.Append(',');
            AppendInvariant(sb, s.MaxLife);
            sb.Append(',');
            AppendInvariant(sb, s.Generation);
            sb.Append(',');
            sb.Append(s.AnimPayload ?? string.Empty);
            sb.Append(',');
            sb.Append(s.Type ?? string.Empty);
            sb.Append(',');
            sb.Append(s.StatePayload ?? string.Empty);
            sb.Append(',');
            AppendInvariant(sb, s.Time);
            sb.Append(',');
            AppendInvariant(sb, s.Dx);
            sb.Append(',');
            AppendInvariant(sb, s.Dy);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendInvariant(StringBuilder sb, int value)
    {
        Span<char> buffer = stackalloc char[16];
        if (value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture))
        {
            sb.Append(buffer[..written]);
            return;
        }

        sb.Append(value.ToString(CultureInfo.InvariantCulture));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendInvariant(StringBuilder sb, double value)
    {
        Span<char> buffer = stackalloc char[32];
        if (value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture))
        {
            sb.Append(buffer[..written]);
            return;
        }

        sb.Append(value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>Compact binary wire for MOBSTATE batches (opt-out via DCCM_MOB_WIRE_TEXT=1).</summary>
internal static class MobWireBinary
{
    public const byte WireVersion = 3;

    public static bool UseBinaryWire =>
        !string.Equals(Environment.GetEnvironmentVariable("DCCM_MOB_WIRE_TEXT"), "1", StringComparison.Ordinal);

    public static bool TryBuildMobStatesBinary(IReadOnlyList<NetNode.MobStateSnapshot> states, out byte[]? bytes)
    {
        bytes = null;
        if (states == null || states.Count == 0)
            return false;

        try
        {
            var n = states.Count;
            if (n > ushort.MaxValue)
                return false;

            using var ms = new MemoryStream(64 + n * 120);
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(WireVersion);
            bw.Write((ushort)n);
            for (int i = 0; i < n; i++)
            {
                var s = states[i];
                bw.Write(s.Index);
                bw.Write(s.Generation);
                bw.Write(s.X);
                bw.Write(s.Y);
                bw.Write(s.Dir);
                bw.Write(s.Life);
                bw.Write(s.MaxLife);
                bw.Write(s.Time);
                bw.Write(s.Dx);
                bw.Write(s.Dy);
                WriteUtf8(bw, s.AnimPayload ?? string.Empty);
                WriteUtf8(bw, s.Type ?? string.Empty);
                WriteUtf8(bw, s.StatePayload ?? string.Empty);
            }

            bytes = ms.ToArray();
            return true;
        }
        catch
        {
            bytes = null;
            return false;
        }
    }

    private static void WriteUtf8(BinaryWriter bw, string s)
    {
        var buf = Encoding.UTF8.GetBytes(s);
        if (buf.Length > ushort.MaxValue)
            throw new InvalidOperationException("Mob wire UTF-8 segment too long.");
        bw.Write((ushort)buf.Length);
        bw.Write(buf);
    }

    private const int MaxMobStateBase64Chars = 512 * 1024;

    public static bool TryParseMobStatesBase64(string base64Payload, List<NetNode.MobStateSnapshot> destination)
    {
        destination.Clear();
        if (string.IsNullOrWhiteSpace(base64Payload) || base64Payload.Length > MaxMobStateBase64Chars)
            return false;

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(base64Payload.Trim());
        }
        catch
        {
            return false;
        }

        return TryParseMobStatesBinary(raw.AsSpan(), destination);
    }

    public static bool TryParseMobStatesBinary(ReadOnlySpan<byte> raw, List<NetNode.MobStateSnapshot> destination)
    {
        destination.Clear();
        if (raw.Length < 3)
            return false;

        var ver = raw[0];
        if (ver != WireVersion)
            return false;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(1, 2));
        var offset = 3;
        for (int i = 0; i < count; i++)
        {
            if (offset + 60 > raw.Length)
                return false;

            var index = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var generation = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var x = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            var y = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            var dir = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var life = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;
            var maxLife = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(offset, 4));
            offset += 4;

            var time = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            var dx = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            var dy = BitConverter.ToDouble(raw.Slice(offset, 8));
            offset += 8;
            if (index <= 0 || generation <= 0 || !double.IsFinite(x) || !double.IsFinite(y) ||
                !double.IsFinite(time) || !double.IsFinite(dx) || !double.IsFinite(dy))
                return false;

            if (!TryReadUtf8Segment(raw, ref offset, out var anim) ||
                !TryReadUtf8Segment(raw, ref offset, out var type) ||
                !TryReadUtf8Segment(raw, ref offset, out var state))
                return false;

            destination.Add(new NetNode.MobStateSnapshot(index, x, y, dir, life, maxLife, anim, type, state, generation, time, dx, dy));
        }

        return destination.Count > 0 && offset == raw.Length;
    }

    private static bool TryReadUtf8Segment(ReadOnlySpan<byte> raw, ref int offset, out string text)
    {
        text = string.Empty;
        if (offset + 2 > raw.Length)
            return false;

        var len = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(offset, 2));
        offset += 2;
        if (offset + len > raw.Length)
            return false;

        text = len == 0 ? string.Empty : Encoding.UTF8.GetString(raw.Slice(offset, len));
        offset += len;
        return true;
    }
}

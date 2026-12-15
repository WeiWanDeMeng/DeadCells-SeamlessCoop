using System.Text;

namespace SeamlessCoop.Network;

internal enum ProtocolErrorCode
{
    None,
    EmptyInput,
    InvalidLimit,
    Oversized,
    EncodingFailed
}

internal readonly record struct ProtocolEncodeResult(
    bool Success,
    byte[] Bytes,
    ProtocolErrorCode Error);

/// <summary>Shared framing and token rules for the line protocol.</summary>
internal static class ProtocolWire
{
    // ISteamNetworking.SendP2PPacket, EP2PSendUnreliable. Include the tag and trailing LF.
    internal const int SteamDatagramLimit = 1200;

    // Split only at whole record boundaries. One exceptional oversized record goes
    // through the reliable path, without delaying the other mobs in the batch.
    internal static IEnumerable<string> SplitMobMoves(string line)
    {
        const string tag = "MOBMOVE|";
        var start = tag.Length;
        var used = tag.Length + 1;
        for (int pos = start; pos < line.Length;)
        {
            var end = line.IndexOf(';', pos);
            if (end < 0) end = line.Length - 1; // LF
            var size = Encoding.UTF8.GetByteCount(line.AsSpan(pos, end - pos));
            if (pos > start && used + 1 + size > SteamDatagramLimit)
            {
                yield return string.Concat(tag, line.AsSpan(start, pos - 1 - start), "\n");
                start = pos;
                used = tag.Length + 1;
            }
            used += size + (pos == start ? 0 : 1);
            pos = end + 1;
        }
        if (start < line.Length - 1)
            yield return string.Concat(tag, line.AsSpan(start));
    }

    public static bool TryEncode(string? line, int maxBytes, out byte[] bytes)
    {
        var result = Encode(line, maxBytes);
        bytes = result.Bytes;
        return result.Success;
    }

    public static ProtocolEncodeResult Encode(string? line, int maxBytes)
    {
        if (string.IsNullOrEmpty(line))
            return new(false, Array.Empty<byte>(), ProtocolErrorCode.EmptyInput);
        if (maxBytes <= 0)
            return new(false, Array.Empty<byte>(), ProtocolErrorCode.InvalidLimit);

        try
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            return bytes.Length <= maxBytes
                ? new(true, bytes, ProtocolErrorCode.None)
                : new(false, Array.Empty<byte>(), ProtocolErrorCode.Oversized);
        }
        catch
        {
            return new(false, Array.Empty<byte>(), ProtocolErrorCode.EncodingFailed);
        }
    }

    public static string SanitizeToken(string? value, int maxLength)
    {
        var safe = (value ?? string.Empty)
            .Replace("|", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();

        return safe.Length > maxLength ? safe[..maxLength] : safe;
    }
}

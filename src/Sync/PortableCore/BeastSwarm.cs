using System.Buffers.Binary;
using System.Globalization;

namespace SeamlessCoop.PortableCore;

// The game shuffles the previous permutation in place. A seed alone will
// produce the wrong lanes after a missed or interrupted wave or a rejoin.
internal static class BeastSwarm
{
    internal const string Prefix = "@beast:bats:";
    internal const int MaxRows = 512;

    internal static string? Encode(int cast, ReadOnlySpan<int> order)
    {
        if (cast <= 0 || order.Length is <= 0 or > MaxRows) return null;
        var bytes = new byte[2 * order.Length];
        for (int i = 0; i < order.Length; i++)
        {
            if ((uint)order[i] >= order.Length) return null;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * i), (ushort)order[i]);
        }
        return Prefix + cast.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToBase64String(bytes);
    }

    internal static bool TryRead(string packet, int cast, int size, out int[] order)
    {
        order = [];
        if (cast <= 0 || size is <= 0 or > MaxRows || !packet.StartsWith(Prefix, StringComparison.Ordinal) ||
            packet.Length > Prefix.Length + 11 + (MaxRows * 2 + 2) / 3 * 4) return false;
        var span = packet.AsSpan(Prefix.Length);
        int split = span.IndexOf(':');
        if (split < 1 || !int.TryParse(span[..split], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
            id != cast) return false;
        Span<byte> bytes = stackalloc byte[2 * size];
        if (!Convert.TryFromBase64Chars(span[(split + 1)..], bytes, out int used) || used != bytes.Length)
            return false;
        Span<bool> seen = stackalloc bool[size];
        seen.Clear();
        var result = new int[size];
        for (int i = 0; i < size; i++)
        {
            int value = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(2 * i)..]);
            if (value >= size || seen[value]) return false;
            seen[value] = true;
            result[i] = value;
        }
        order = result;
        return true;
    }
}

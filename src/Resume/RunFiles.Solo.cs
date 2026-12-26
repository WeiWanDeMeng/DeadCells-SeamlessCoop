using System.Security.Cryptography;
using System.Text.Json;

namespace SeamlessCoop;

// cellsSpent is a lifetime counter. While a team is away a different solo
// adventure may advance it in the same slot. Record disjoint intervals in
// that counter, never a second copy of the wallet or an unlock.
internal readonly record struct SoloInvestment(int Seed, int Run, int Before, int After)
{
    internal bool Valid => Seed > 0 && Run >= 0 && Before >= 0 && After > Before;
}

internal static partial class RunFiles
{
    internal const string Solo = ".solo";

    internal static SoloInvestment[] ReadSolo(string file)
    {
        try
        {
            var path = file + Solo;
            if (!File.Exists(path) || new FileInfo(path).Length is < 34 or > 524288) return [];
            var bytes = File.ReadAllBytes(path).AsSpan();
            if (!bytes[..32].SequenceEqual(SHA256.HashData(bytes[32..]))) return [];
            var entries = JsonSerializer.Deserialize<SoloInvestment[]>(bytes[32..]);
            if (entries is not { Length: <= 4096 }) return [];
            int last = 0;
            foreach (var row in entries)
            {
                if (!row.Valid || row.Before < last) return [];
                last = row.After;
            }
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return [];
        }
    }

    internal static void RememberSolo(string file, SoloInvestment change)
    {
        if (!change.Valid || !File.Exists(file) && !File.Exists(file + Pending) && !File.Exists(file + Live)) return;
        var rows = ReadSolo(file).ToList();
        if (rows.Count > 0)
        {
            var last = rows[^1];
            if (last.After >= change.After) return;
            if (last.Seed == change.Seed && last.Run == change.Run && last.After >= change.Before)
            {
                rows.RemoveAt(rows.Count - 1);
                change = change with { Before = last.Before };
            }
            else if (last.After > change.Before) change = change with { Before = last.After };
        }
        if (rows.Count == 4096) rows.RemoveAt(0);
        rows.Add(change);
        var data = JsonSerializer.SerializeToUtf8Bytes(rows);
        var blob = new byte[32 + data.Length];
        SHA256.HashData(data, blob.AsSpan(0, 32));
        data.CopyTo(blob, 32);
        AtomicWrite(file + Solo, blob);
    }
}

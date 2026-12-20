using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SeamlessCoop;

// Both numbers are percentages of the unscaled pool per additional player.
// The revision belongs to the current room, never to a player's save slot.
internal sealed record EnemyHealthRules(int Regular, int Boss, int Revision = 0)
{
    internal static readonly EnemyHealthRules Default = new(80, 150);
    internal const int Limit = 200;
    internal bool Valid => Regular is >= 0 and <= Limit && Boss is >= 0 and <= Limit && Revision >= 0;

    internal int Percent(bool boss, int players) =>
        100 + (Math.Clamp(players, 1, CoopParty.Capacity) - 1) * (boss ? Boss : Regular);

    internal static bool TryPercent(string input, out int value)
    {
        var text = input.Trim().AsSpan();
        if (!text.IsEmpty && text[^1] is '%' or '％') text = text[..^1].TrimEnd();
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value is >= 0 and <= Limit;
    }

    internal string Payload => FormattableString.Invariant($"{Revision}|{Regular}|{Boss}");
    internal static bool TryRead(string payload, out EnemyHealthRules rules)
    {
        rules = Default;
        var parts = payload.Split('|');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var regular) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var boss)) return false;
        var parsed = new EnemyHealthRules(regular, boss, revision);
        if (!parsed.Valid || revision == 0) return false;
        rules = parsed;
        return true;
    }
}

internal static class HostHealthPreference
{
    private sealed record Preference(int? Regular, int? Boss);

    internal static EnemyHealthRules Load(string path)
    {
        if (!File.Exists(path)) return EnemyHealthRules.Default;
        try
        {
            if (JsonSerializer.Deserialize<Preference>(File.ReadAllText(path, Encoding.UTF8)) is
                { Regular: int regular, Boss: int boss })
            {
                var rules = new EnemyHealthRules(regular, boss);
                if (rules.Valid) return rules;
            }
        }
        catch (JsonException) { }
        return EnemyHealthRules.Default;
    }

    internal static void Save(string path, EnemyHealthRules rules)
    {
        if (!rules.Valid) throw new ArgumentOutOfRangeException(nameof(rules));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new Preference(rules.Regular, rules.Boss)),
                new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

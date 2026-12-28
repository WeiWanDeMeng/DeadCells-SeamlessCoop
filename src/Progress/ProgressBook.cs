using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SeamlessCoop;

// b: carried blueprint, v: temporary passage. Neither belongs in the journal.
// c: partial Collector investment, private to this save slot. Never sent over the wire.
// i: 1 = deposited blueprint, 2 = usable item. p: permanent ability / boss cell.
// s: plot event. n: highest NPC conversation. f: first completion or collector flag.
internal static class ProgressRules
{
    // These select a first meeting or unlock skipping just one costume's film.
    // Keep the original counter names so existing journals still load.
    private static readonly string[] PersonalScenes =
    [
        "queenMetKing", "queenMetNormal", "hasSeenDookuCine", "hasSeenDookuDookuCine",
        "hasSeenDookuAdeleCine", "hasSeenDookuRichterCine", "hasSeenDookuSimonCine",
        "hasSeenDookuTrevorCine", "hasSeenDookuHMCine", "hasSeenDookuSyphaCine",
        "hasSeenDookuMariaCine", "hasSeenDookuHectorCine", "hasSeenDookuAlucardCine"
    ];

    public static readonly string[] Story =
    [
        "metHotK", "kingKilled", "collectorMet", "collectorKilled", "kickedBackByBerserk",
        "giantKilled", "heardGiantNoise", "sawGiantDisapeared", "sawGiantEscaped",
        "cavernDoorOpened", CliffPassage.Counter, "greenhouseReached", "metGardener", "sawForge",
        "talkedToFisherman", "seenStaphyCine", "hasUnlockedShipwreck", "unlockKeyDoors-ShipwreckKey",
        "DLCPUnlockCineDone", "activatedBloodFountain", "activatedGardenBridge", "mariaFree",
        "killedDookuBeast", "alucardInClockTowerWithoutDoor", "hasTeleportKeyBeforeNPC",
        "richterCastleComplete", .. PersonalScenes
    ];
    public static readonly string[] Actors =
    [
        "Knight", "GlitchedKnight", "Collector", "CollectorIntern", "SewerCreature", "Fisherfish",
        "AlucardNpc", "RichterNpc", "Maria", "Blacksmith", "Berserk", "CryptDemon"
    ];
    public static readonly string[] Traversal =
    [
        "LadderKey", "TeleportKey", "BreakableGroundKey", "WallJumpKey", "HomKey", "ExploKey"
    ];

    // These two Meta items belong to the temporary Richter inventory.
    // They are not permanent traversal runes or rewards for finishing the visit.
    internal static bool RichterArtifact(ReadOnlySpan<char> id) =>
        id is "RichterDashKey" or "RichterUppercutKey";

    public static bool Shared(string key, int stage) =>
        // The Giant's fifth cell is a personal drop. The other four stay shareable.
        Valid(key, stage) && key[0] is not ('c' or 'w') &&
        key is not ("f:win" or "p:BossRune5" or CliffPassage.StoryKey) &&
        (key[0] != 's' || !PersonalScenes.Contains(key[2..])) &&
        (key[0] != 'i' || stage == 1);

    public static bool Valid(string key, int stage)
    {
        if (key.Length is < 3 or > 100 || key[1] != ':' || stage <= 0) return false;
        return key[0] switch
        {
            's' => stage == 1 && Story.Contains(key[2..]),
            'v' => stage == 1 && key == CliffPassage.VisitKey,
            'n' => stage <= 255 && Actors.Contains(key[2..]),
            'w' when key == "w:runs" => stage < int.MaxValue,
            'w' => key is "w:clears" or "w:streak" || PersonalKeys.Valid(key, stage),
            'f' => stage == 1 && key is "f:win" or "f:met" or "f:left",
            'p' when RichterArtifact(key.AsSpan(2)) => false,
            'p' or 'b' or 'i' or 'c' => stage <= (key[0] switch { 'i' => 2, 'c' => 65535, _ => 1 }) &&
                key.AsSpan(2).IndexOfAnyExcept("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_-.") < 0,
            _ => false
        };
    }
}

internal sealed class Unlocks : Dictionary<string, int>
{
    internal bool Raise(string key, int stage)
    {
        if (stage <= this.GetValueOrDefault(key) || !ProgressRules.Valid(key, stage)) return false;
        this[key] = stage;
        return true;
    }

    internal string Pack() => string.Join(',', this.OrderBy(x => x.Key, StringComparer.Ordinal)
        .Select(x => $"{x.Key}={x.Value.ToString(CultureInfo.InvariantCulture)}"));

    internal static Unlocks? Parse(string payload, bool localFile = false)
    {
        if (payload.Length > 196608) return null;
        var set = new Unlocks();
        if (payload.Length == 0) return set;
        foreach (var field in payload.Split(','))
        {
            var i = field.IndexOf('=');
            if (i < 3 || i > 100 || set.Count >= (localFile ? 8192 : 2048) || (localFile && field[0] is 'b' or 'v') ||
                !int.TryParse(field.AsSpan(i + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var stage)) return null;
            // Older journals may contain either temporary key. Keep the other
            // entries from the same verified generation, including investments.
            if (localFile && field[0] == 'p' && field[1] == ':' && stage == 1 &&
                ProgressRules.RichterArtifact(field.AsSpan(2, i - 2)))
                continue;
            if ((!localFile && !ProgressRules.Shared(field[..i], stage)) || !set.Raise(field[..i], stage)) return null;
        }
        return set;
    }
}

internal readonly record struct RunKey(Guid Session, long Run, int Seed, int Attempt = 0)
{
    internal string Encode(Unlocks changes) => FormattableString.Invariant($"{Session:N}|{Run}|{Seed}|{Attempt}|{changes.Pack()}");

    internal Unlocks? Decode(string wire)
    {
        if (wire.Length > 196680 || Session == Guid.Empty || Run <= 0) return null;
        var prefix = FormattableString.Invariant($"{Session:N}|{Run}|{Seed}|{Attempt}|");
        return wire.StartsWith(prefix, StringComparison.Ordinal) ? Unlocks.Parse(wire[prefix.Length..]) : null;
    }
}

internal sealed class ProgressBook(Unlocks saved, Unlocks baseline)
{
    public Unlocks Saved { get; } = saved;
    public Unlocks Outgoing { get; } = new();
    private readonly Unlocks _received = new();
    public bool HasCliffPass => _received.ContainsKey(CliffPassage.VisitKey);
    public bool Dirty { get; private set; }
    public void MarkWritten() => Dirty = false;

    // Gameplay callbacks can precede the next frame's scan, or a disconnect.
    // These totals belong to one slot and never enter the outgoing delta.
    internal void Remember(string key, int value)
    {
        if (key.StartsWith("w:", StringComparison.Ordinal) && key != "w:streak")
            Dirty |= Saved.Raise(key, value);
    }

    // A pickup must survive snapshot coalescing until delivery, but cannot survive
    // a failed run. A delivered blueprint remains public after its owner's purchase.
    public void ShareBlueprint(string id, bool delivered)
    {
        if (delivered)
        {
            Outgoing.Remove("b:" + id);
            Outgoing.Raise("i:" + id, 1);
        }
        else if (!Outgoing.ContainsKey("i:" + id))
            Outgoing.Raise("b:" + id, 1);
    }

    public void Observe(Unlocks current, bool paired, Func<string, bool>? sharePermanent = null)
    {
        foreach (var (key, stage) in current)
        {
            // User.newGame increments this before the first sample. A guest
            // never writes the running world, so even the initial value must
            // reach the personal journal to count across separate sessions.
            if (key == "w:runs" || PersonalKeys.ForgeTier(key) != 0 ||
                key.StartsWith("w:event.", StringComparison.Ordinal))
            {
                Remember(key, stage);
                continue;
            }
            // A pending notification or Richter reward can be consumed between
            // loading a slot and the first sample. Preserve an explicit clear so
            // an older native guest slot cannot keep granting the same reward.
            if (key.StartsWith("w:pending.", StringComparison.Ordinal))
            {
                if (Saved.GetValueOrDefault(key) != stage)
                {
                    Saved[key] = stage;
                    Dirty = true;
                }
                if (key == "w:pending.richterCastleTpSword" && stage == 2 && current.TryGetValue("i:TPSword", out int itemStage))
                    Dirty |= Saved.Raise("i:TPSword", itemStage);
                continue;
            }
            // Native consecutive wins reset after a failed attempt. Unlike
            // lifetime clears this local statistic can decrease. Encode zero as 1.
            if (key == "w:streak")
            {
                if (stage > 0 && baseline.GetValueOrDefault(key) != stage)
                {
                    baseline[key] = Saved[key] = stage;
                    Dirty = true;
                }
                continue;
            }
            if (!baseline.Raise(key, stage)) continue;
            if (key[0] == 'c')
            {
                // A pre-existing blueprint may only exist in the native save. Journal it
                // too, so restoring a previous native save still preserves the investment.
                var item = "i:" + key[2..];
                if (current.GetValueOrDefault(item) == 1 && Saved.GetValueOrDefault(item) < 2)
                {
                    Dirty |= Saved.Raise(item, 1);
                    Dirty |= Saved.Raise(key, stage);
                }
                continue;
            }
            if (key[0] == 'i' && stage == 2) Dirty |= Saved.Remove("c:" + key[2..]);
            Dirty |= Saved.Raise(key, stage);
            // Only a new local solve grants passage to the team. Old personal
            // records were already in baseline and never reach this branch.
            if (paired && key == CliffPassage.StoryKey)
                Outgoing.Raise(CliffPassage.VisitKey, 1);
            if (!paired || !ProgressRules.Shared(key, stage)) continue;
            if (key[0] == 'i') ShareBlueprint(key[2..], delivered: true);
            else if (key[0] != 'p' || sharePermanent == null || sharePermanent(key[2..]))
                Outgoing.Raise(key, stage);
        }
        // Native story logic consumes these flags on the next loop. Do not resurrect them.
        foreach (var id in ProgressRules.Story)
        {
            var key = "s:" + id;
            if (!current.ContainsKey(key) && baseline.Remove(key))
            {
                Dirty |= Saved.Remove(key);
                Outgoing.Remove(key);
            }
        }
    }

    public int Apply(Unlocks incoming, Func<string, int, bool> apply)
    {
        int changed = 0;
        foreach (var (key, stage) in incoming)
        {
            if (stage <= _received.GetValueOrDefault(key) || !ProgressRules.Shared(key, stage)) continue;
            if (key == CliffPassage.VisitKey)
            {
                // Never touch the personal baseline. A late visitor can still
                // solve the puzzle and earn their own unlock on this run.
                _received.Raise(key, stage);
                continue;
            }
            if (!apply(key, stage)) continue;
            _received.Raise(key, stage);
            if (key[0] == 'b') continue;
            if (key[0] == 'i') Outgoing.Remove("b:" + key[2..]);
            if (baseline.Raise(key, stage)) changed++;
            Dirty |= Saved.Raise(key, stage);
        }
        return changed;
    }

    public void ReconcileStory(Unlocks afterLoad)
    {
        foreach (var id in ProgressRules.Story)
            if (!afterLoad.ContainsKey("s:" + id)) Dirty |= Saved.Remove("s:" + id);
    }
}

// A client must never serialize the host's in-memory world. Keep its own progress per local slot.
// The previous known-good generation survives interrupted writes, including the recovery write.
internal static class SlotJournal
{
    private static string Digest(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));

    public static Unlocks Load(string file)
    {
        if (!File.Exists(file) && !File.Exists(file + ".bak")) return new();
        return Read(file) ?? Read(file + ".bak") ?? throw new InvalidDataException("No intact co-op progress record.");
    }

    private static Unlocks? Read(string file)
    {
        if (!File.Exists(file) || new FileInfo(file).Length > 200000) return null;
        var lines = File.ReadAllLines(file, Encoding.UTF8);
        if (lines.Length != 3 || lines[0] != "SC1" || lines[2] != Digest(lines[1])) return null;
        return Unlocks.Parse(lines[1], localFile: true);
    }

    public static void Save(string file, Unlocks saved)
    {
        string data = saved.Pack();
        if (Unlocks.Parse(data, localFile: true) == null) throw new InvalidDataException("Invalid unlock journal.");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        var bytes = Encoding.UTF8.GetBytes($"SC1\n{data}\n{Digest(data)}\n");
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        if (Read(file) != null) File.Replace(temp, file, file + ".bak");
        else File.Move(temp, file, true);
    }

    public static void Clear(string file)
    {
        foreach (var ext in new[] { ".tmp", ".bak", "" }) File.Delete(file + ext);
    }
}

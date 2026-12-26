using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop;

// A vote to restart keeps the launch descriptor, but changes the attempt and the seed.
internal readonly record struct RunStamp(Guid Session, long Run, int Attempt, int Seed)
{
    [JsonIgnore]
    internal bool Valid => Session != Guid.Empty && Run > 0 && Attempt >= 0 && Seed > 0;
}

internal sealed record RunMember(ulong Account, int Slot, int Seat, Guid Point)
{
    // Not the session currently being loaded. Only a host that committed
    // while this member was offline may authorize that world's final tail.
    public Guid OfflineWorld { get; init; }
    public Guid OfflinePoint { get; init; }
}

internal sealed record RunPosition(int Room, double X, double Y, bool InRift = false)
{
    internal bool Valid => Room >= 0 && double.IsFinite(X) && double.IsFinite(Y);
}

// UIDs only have meaning inside the host's own native save.
internal sealed record CastleGuardSite(int Uid, int X, int Y);

// An off-screen death can be confirmed but still be waiting for the local
// player to approach. Preserve the original attribution across seat changes.
internal sealed record DeferredDeath(int Uid, int Id, int HeroRoom, bool Cursed, int X, int Y, bool OtherKill)
{
    internal bool Valid => Uid != 0 && Id > 0 && HeroRoom >= -1 && X >= -1 && Y >= -1;
}

internal sealed record RunImage(
    RunStamp Stamp, Guid Point, ulong Host, ulong Owner, int Slot, string Level, int Map,
    RunLaunchDescriptor Launch, RunMember[] Party, bool Custom, int BossCells, bool Downed, long SavedAt)
{
    internal bool Hosted => Owner == Host;
    // The native hero can still be frozen in spectator mode when a newer
    // journal entry reports a completed rescue. Keep both facts.
    internal bool IsDown => Character?.Down ?? Downed;
    public Guid Incarnation { get; init; }
    public Guid SealedFor { get; init; }
    public string? CustomWorld { get; init; }
    public string[] LevelSeeds { get; init; } = [];
    public Dictionary<string, string> LevelGraphs { get; init; } = new(StringComparer.Ordinal);
    public long GraphSequence { get; init; }
    public int PersonalBossCells { get; init; }
    public int CellsSpent { get; init; }
    public int RunOrdinal { get; init; }
    public long ExitSequence { get; init; }
    public long RichterReturn { get; init; }
    public int Players { get; init; }
    public int Revision { get; init; }
    public double? ElapsedSeconds { get; init; }
    public string Encounter { get; init; } = "";
    public int[] MobBindings { get; init; } = [];
    public DeferredDeath[] Deferred { get; init; } = [];
    public RunCharacter? Character { get; init; }
    // An empty journal queue means all previously deferred kills were paid.
    // The native image still needs the old UIDs for silent actor removal.
    internal DeferredDeath[] WaitingDeaths => Character?.Deferred ?? Deferred;
    public RunPosition? Body { get; init; }
    public int Rift { get; init; }
    // A final victory revives the downed party. A new knockdown after
    // it happened does not grant another revive on the next reconnect.
    internal bool MissedThroneVictory(ResumeNotice go) =>
        !Hosted && Level == "Throne" && go.Level == Level && go.Map == Map &&
        EncounterRules.ThroneCleared(go.Encounter) && !EncounterRules.ThroneCleared(Encounter) &&
        Character?.ThroneCleared != true;

    // Lobby admission and spawning must agree if an absent hero was
    // carried through a portal or revived by a final victory.
    internal bool ArrivesDowned(ResumeNotice target) =>
        IsDown && SameSide(target.Map, target.Rift, target.ExitSequence, target.RichterReturn) &&
        !MissedThroneVictory(target);

    internal bool SameSide(int map, int rift, long sequence = 0, long richterReturn = 0)
    {
        // The most recent record may be a spectator. A party portal vote
        // carries and revives a fallen hero. Changing a ZDoor never does.
        // Two commits can take us out of, and back to, the very same floor.
        // RichterDeath reloads the castle, without an exit vote. A later
        // knockdown in the castle has already observed that return.
        long last = Character?.ExitSequence ?? ExitSequence;
        if (IsDown && rift == 0 && (sequence - last >= 2 || last < richterReturn))
            return false;
        if (Character is { } p) return p.Map == map && p.InRift == (rift != 0);
        return Map == map && (Body?.InRift ?? (Rift != 0)) == (rift != 0);
    }
    public TowerCheckpoint? Tower { get; init; }
    public GiantWindow? Giant { get; init; }
    public CastleGuardSite[]? CastleGuards { get; init; }
    public string[] Fixtures { get; init; } = [];
    public string[] Ground { get; init; } = [];

    internal bool ValidFor(ulong owner, int slot) =>
        Stamp.Valid && Point != Guid.Empty && Incarnation != Guid.Empty &&
        Launch != null && Launch.TryValidate(out _) && Launch.ProtocolVersion == BuildInfo.NetworkProtocolVersion &&
        Launch.SessionId == Stamp.Session && Launch.RunId == Stamp.Run && !Launch.BossRush &&
        Owner == owner && owner != 0 && Host != 0 && Slot == slot && Slot is >= 0 and <= 999 &&
        SavedAt > 0 && SavedAt <= DateTime.MaxValue.Ticks && CellsSpent >= 0 &&
        (ElapsedSeconds == null || Hosted && ElapsedSeconds is >= 0 and < int.MaxValue) &&
        BossCells is >= 0 and <= 5 && PersonalBossCells is >= 0 and <= 5 &&
        !string.IsNullOrWhiteSpace(Level) && Level.Length <= 100 && Level != "Challenge" && Map > 0 &&
        ExitSequence >= 0 && Rift >= 0 && (Rift == 0 || Rift != Map && Tower == null) &&
        (RichterReturn == 0 || Hosted && RichterReturn > 0 && RichterReturn <= ExitSequence &&
            Level is "DookuCastle" or "DookuCastleHard") &&
        LevelSeeds is { Length: <= 12 } && LevelSeeds.All(s => s is { Length: > 0 and <= 256 }) &&
        LevelGraphs is { Count: <= 12 } && LevelGraphs.All(x => x.Key.Length is > 0 and <= 128 &&
            x.Value is { Length: > 0 and <= 1000000 }) && GraphSequence >= 0 &&
        (!Custom || CustomWorld is { Length: > 0 and <= 65536 }) && Encounter is { Length: <= 64 } &&
        Party is { Length: >= 1 and <= CoopParty.Capacity } && Party.All(m =>
            m != null && m.Account != 0 && m.Slot is >= 0 and <= 999 && CoopParty.IsPlayer(m.Seat) &&
            (m.Seat == 1) == (m.Account == Host)) &&
        Party.Select(m => m.Account).Distinct().Count() == Party.Length &&
        Party.Select(m => m.Seat).Distinct().Count() == Party.Length &&
        Party.Any(m => m.Account == owner && m.Slot == slot && m.Point == Point) &&
        (!Hosted || Party.Any(m => m.Seat == 1)) &&
        MobBindings is { Length: > 0 and <= 65535 } && MobBindings.Length % 2 == 1 && MobBindings[0] >= 1 &&
        Deferred is { Length: <= 2048 } && Deferred.All(d => d is { Valid: true }) && (!Hosted || Deferred.Length == 0) &&
        (Character == null || Character.Valid && Character.Hearts == null && Character.Map == Map && !Hosted) &&
        (Body == null || Downed && Body.Valid) &&
        (Tower == null || Hosted && Level == "Lighthouse" && Tower.Valid) &&
        (Giant == null || Hosted && Level == "Giant" && Rift == 0 && Giant.Valid) &&
        (CastleGuards == null || Hosted && Level == "Castle" && CastleGuards.Length <= 24 &&
            CastleGuards.All(g => g is { Uid: not 0, X: >= 0 and < 32768, Y: >= 0 and < 32768 }) &&
            CastleGuards.DistinctBy(g => g.Uid).Count() == CastleGuards.Length) &&
        Fixtures is { Length: <= 1000 } && Fixtures.All(f => f is { Length: > 0 and <= 512 }) &&
        Ground is { Length: <= 1024 } && Ground.All(g => g is { Length: > 0 and <= DropEvent.MaxWire });

    // Permanent purchases can outlive a crash before the next world save.
    // Reconcile against the balance in this immutable image exactly once.
    internal int AvailableCells(int saved, int totalSpent, IEnumerable<SoloInvestment>? solo = null)
    {
        int paid = Math.Max(0, totalSpent - CellsSpent);
        if (paid > 0 && solo != null)
            foreach (var other in solo)
            {
                // A host may use Play -> Continue on their native copy of
                // this very run. It contains the same unspent cells. A guest's
                // solo save, or a different attempt with a fixed seed, does not.
                if (Hosted && other.Seed == Stamp.Seed && other.Run == RunOrdinal) continue;
                int from = Math.Max(CellsSpent, other.Before);
                int to = Math.Min(totalSpent, other.After);
                if (to > from) paid = Math.Max(0, paid - (to - from));
            }
        return Math.Max(0, saved - paid);
    }
}

internal sealed record RunCopy(RunImage Image, byte[] Native);

// Never send, receive, or install a serialized game over the network. The host
// records references to locally prepared guest copies. Only change the guest's
// committed copy after the host has atomically committed those references.
internal static partial class RunFiles
{
    internal const int MaxNative = 32 * 1024 * 1024;
    private const int MaxInfo = 8 * 1024 * 1024;
    private const int Header = 8 + 32 + 4;
    private static ReadOnlySpan<byte> Magic => "DCCORUN1"u8;
    internal const string Pending = ".next";
    internal const string Live = ".live";
    internal const string Castle = ".castle";
    internal const string Offline = ".offline";
    private static string Receipt(Guid point) => "." + point.ToString("N") + ".swap";

    internal static string PathFor(int slot) =>
        Path.ChangeExtension(LobbySession.GetMultiplayerSaveLivePath(slot), ".resume");

    internal static void Write(string file, RunCopy copy)
    {
        var image = copy.Image;
        if (!image.ValidFor(image.Owner, image.Slot) || copy.Native.Length is < 59 or > MaxNative)
            throw new InvalidDataException("Invalid co-op checkpoint");
        var info = JsonSerializer.SerializeToUtf8Bytes(image);
        if (info.Length > MaxInfo) throw new InvalidDataException("Checkpoint metadata too large");
        byte[] raw = new byte[Header + info.Length + copy.Native.Length];
        Magic.CopyTo(raw);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(40), info.Length);
        info.CopyTo(raw, Header);
        copy.Native.CopyTo(raw, Header + info.Length);
        SHA256.HashData(raw.AsSpan(40), raw.AsSpan(8, 32));
        AtomicWrite(file, raw);
    }

    internal static void AtomicWrite(string path, ReadOnlySpan<byte> bytes)
    {
        var temp = path + ".tmp";
        WriteTemporary(temp, bytes);
        File.Move(temp, path, true);
    }

    // A process can disappear during the title fade, before the reader even
    // sees the file. Only an explicit reader failure quarantines the copy.
    // An interrupted attempt can be retried by hand after normal validation.
    internal static bool BlockedLoad(string path, Guid point, bool automatic)
    {
        string marker = path + ".loading";
        if (!File.Exists(marker)) return false;
        string value = File.ReadAllText(marker, System.Text.Encoding.UTF8);
        string id = point.ToString("N");
        return value == "failed:" + id || automatic && value == id;
    }

    // Check writability before this seat announces Ready. Once Go is sent
    // no player should need a successful disk write to begin loading.
    internal static void MarkLoading(string path, Guid point) =>
        AtomicWrite(path + ".loading", System.Text.Encoding.UTF8.GetBytes(point.ToString("N")));

    internal static void CancelLoading(string path, Guid point)
    {
        string marker = path + ".loading";
        if (File.Exists(marker) && File.ReadAllText(marker, System.Text.Encoding.UTF8) == point.ToString("N"))
            File.Delete(marker);
    }

    private static void WriteTemporary(string temp, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
    }

    internal static RunCopy? Read(string file, ulong account, int slot) =>
        ReadCopy(file, account, slot, retiring: false);

    private static RunCopy? ReadCopy(string file, ulong account, int slot, bool retiring)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < Header + 60 or > MaxInfo + MaxNative + Header) return null;
            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            var span = data.AsSpan();
            if (!span[..8].SequenceEqual(Magic) ||
                !span.Slice(8, 32).SequenceEqual(SHA256.HashData(span[40..]))) return null;
            int size = BinaryPrimitives.ReadInt32LittleEndian(span[40..]);
            if (size is <= 0 or > MaxInfo || span.Length - Header - size is < 59 or > MaxNative) return null;
            var image = JsonSerializer.Deserialize<RunImage>(span.Slice(Header, size));
            if (image?.ValidFor(account, slot) != true) return null;
            if (!retiring && File.Exists(EndMarker(file, account, slot, image.Stamp))) return null;
            return new RunCopy(image, span[(Header + size)..].ToArray());
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException ||
            !retiring && ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static RunCopy? Match(string file, ulong account, int slot, RunStamp stamp, Guid point)
    {
        if (!stamp.Valid || point == Guid.Empty) return null;
        foreach (var candidate in new[] { file, file + Pending, file + Live, file + Receipt(point) })
            if (Read(candidate, account, slot) is { } copy &&
                copy.Image.Stamp == stamp && copy.Image.Point == point) return copy;
        return null;
    }

    internal static RunCopy? ForReturn(string file, ulong account, int slot, ResumeNotice check)
    {
        var agreed = Match(file, account, slot, check.Stamp, check.Point);
        if (check.Point != Guid.Empty && agreed == null || agreed != null && agreed.Image.Host != check.Host)
            return null;
        if (check.Rejoin && check.Level == "RichterCastle")
        {
            // A gate vote carries spectators *after* the agreed save. Only
            // the guest's own, post-carry return image belongs to this visit.
            var visit = Read(file + Castle, account, slot);
            return agreed != null && visit is { Image: var entry } && !entry.Hosted &&
                entry.Level is "DookuCastle" or "DookuCastleHard" && entry.Host == check.Host &&
                entry.Stamp == check.Stamp && entry.Incarnation == check.Incarnation &&
                entry.ExitSequence == check.ExitSequence && entry.Point == check.Point &&
                entry.Map == agreed.Image.Map && !entry.Downed && entry.Character == null ? visit : null;
        }
        var tail = Read(file + Live, account, slot);
        var staged = Read(file + Pending, account, slot);
        var recent = ReadRecent(file);
        RunCopy? Newer(RunCopy? basis, Guid world)
        {
            if (world == Guid.Empty) return basis;
            if (staged != null && staged.Image.Host == check.Host && staged.Image.Stamp == check.Stamp &&
                staged.Image.Incarnation == world && (basis == null || staged.Image.SavedAt > basis.Image.SavedAt))
                basis = staged;
            if (tail != null && tail.Image.Host == check.Host && tail.Image.Stamp == check.Stamp &&
                tail.Image.Incarnation == world && (basis == null || tail.Image.SavedAt > basis.Image.SavedAt))
                basis = tail;
            if (basis != null && recent != null && recent.Stamp == check.Stamp && recent.Incarnation == world &&
                recent.Host == check.Host && recent.Owner == account && recent.Slot == slot &&
                recent.Character.Hearts == null && recent.Character.Map == basis.Image.Map &&
                recent.SavedAt > basis.Image.SavedAt)
                return recent.Apply(basis);
            return basis;
        }

        // Preserve a disconnected hero when the host subsequently saves and
        // quits without them. Freeze that exact tail before a second lobby
        // can overwrite .recent or .live. A host crash without a new commit
        // must still resolve the same character on the next attempt.
        if (agreed != null && check.OfflineWorld != Guid.Empty)
        {
            var group = check.OfflinePoint == Guid.Empty ? check.Point : check.OfflinePoint;
            var frozen = Read(file + Offline, account, slot);
            if (frozen != null && frozen.Image.Host == check.Host && frozen.Image.Stamp == check.Stamp &&
                frozen.Image.Incarnation == check.OfflineWorld && frozen.Image.Point == check.Point &&
                frozen.Image.SealedFor == group)
                agreed = frozen;
            else if (Newer(agreed, check.OfflineWorld) is { } updated)
            {
                // Seal even an unchanged departure before the guest can play
                // again. Otherwise a later crash could attach new loot to
                // the old checkpoint within the same host process.
                agreed = updated with { Image = updated.Image with
                {
                    Point = check.Point, Party = agreed.Image.Party,
                    Incarnation = check.OfflineWorld, SealedFor = group
                } };
                Write(file + Offline, agreed);
            }
        }
        return check.Rejoin ? Newer(agreed, check.Incarnation) : agreed;
    }

    // A commit acknowledgement can be lost even on a reliable transport if
    // one process exits immediately. The host's next request names its last
    // durable reference, which we must protect before reusing the staging file.
    internal static bool Promote(string file, ulong account, int slot, RunStamp stamp, Guid point)
    {
        if (point == Guid.Empty) return true;
        foreach (var suffix in new[] { "", Pending, Live, Receipt(point) })
        {
            if (Read(file + suffix, account, slot) is not { } copy ||
                copy.Image.Stamp != stamp || copy.Image.Point != point) continue;
            if (suffix != "") File.Move(file + suffix, file, true);
            RetireReceipts(file, copy.Image);
            return true;
        }
        return false;
    }

    // A player can complete a second trade while the host is committing
    // the first. A single overwritten 'last trade' file would orphan it.
    internal static void RecordExchange(string file, RunCopy copy) =>
        Write(file + Receipt(copy.Image.Point), copy);

    private static IEnumerable<string> Receipts(string file, string suffix = ".swap")
    {
        var dir = Path.GetDirectoryName(file)!;
        if (!Directory.Exists(dir)) yield break;
        var name = Path.GetFileName(file);
        foreach (string path in Directory.EnumerateFiles(dir, name + ".*" + suffix))
        {
            var candidate = Path.GetFileName(path);
            if (candidate.Length != name.Length + 33 + suffix.Length ||
                !Guid.TryParseExact(candidate.AsSpan(name.Length + 1, 32), "N", out _)) continue;
            yield return path;
        }
    }

    // A scanner or backup program can temporarily deny deletion of one
    // checkpoint. One small marker must then cover all copies of exactly
    // this attempt, including receipts, without hiding another team's save.
    private static string EndMarker(string path, ulong account, int slot, RunStamp stamp)
    {
        var id = JsonSerializer.SerializeToUtf8Bytes(new { account, slot, stamp });
        var key = Convert.ToHexString(SHA256.HashData(id).AsSpan(0, 16));
        return Path.Combine(Path.GetDirectoryName(path)!, $"user_{slot}.resume.{key}.ended");
    }

    private static void RetireReceipts(string file, RunImage committed)
    {
        foreach (string path in Receipts(file))
        {
            if (Read(path, committed.Owner, committed.Slot) is not { } prior ||
                prior.Image.SavedAt >= committed.SavedAt) continue;
            File.Delete(path);
        }
    }

    // A new attempt can end before the first successful team save. Its
    // staged files may coexist with another team's committed run in this
    // slot. Only an explicit slot deletion / import owns the whole slot.
    internal static void Retire(string file, ulong account, int slot, RunStamp stamp)
    {
        if (!stamp.Valid || account == 0) return;
        bool blocked = false;
        try
        {
            foreach (var path in new[] { file, file + Pending, file + Live, file + Offline, file + Castle }
                .Concat(Receipts(file)))
            {
                try
                {
                    if (ReadCopy(path, account, slot, retiring: true)?.Image.Stamp == stamp)
                        File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { blocked = true; }
            }
            if (ReadRecent(file) is { } recent && recent.Owner == account && recent.Slot == slot && recent.Stamp == stamp)
                ForgetRecent(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { blocked = true; }
        var marker = EndMarker(file, account, slot, stamp);
        if (blocked) AtomicWrite(marker, []);
        else if (File.Exists(marker)) File.Delete(marker);
    }
}

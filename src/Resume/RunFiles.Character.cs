using System.Security.Cryptography;
using System.Text.Json;

namespace SeamlessCoop;

internal sealed record LooseGear(int Uid, int Permanent, int Room, double X, double Y, GearData Gear,
    bool Treasure = false, bool InRift = false, bool BagItem = false)
{
    // Only ground scrolls go through ItemDrop. Points already spent on a
    // stat live in the inventory and must never become a second pickup.
    internal static bool IsScroll(string? kind) => kind is "AnyUp" or "BTUp" or "BSUp" or "TSUp" or "AllUp";
}

internal sealed record BankTrial(int Uid, bool Active, int Retries, int Door, bool Closed, bool Locked, int PlanChest);

internal sealed record RewardGate(int Uid, bool Open);
internal sealed record CellPayout(int Uid, int Remaining);

// These are local object ids within the saved floor. A shop is private to
// its customer, including its chosen category and the unrolled stock.
internal sealed record ShopWare(int Uid, int Merchant, int X, int Y, int Item, int Price, GearRoll Roll);
internal sealed record ShopRefresh(int Uid, int Uses, bool Visible, string? Category, int? OldCategory, int Stock);
internal sealed record MimicSale(int Manager, int Item, int Count, int X, int Y, int Life, int MaxLife,
    bool Shot, GearRoll Reward, GearRoll? Pair)
{
    internal bool Valid => Manager != 0 && Item != 0 && Count is 1 or 2 && X is >= 0 and < 32768 &&
        Y is >= 0 and < 32768 && Life >= 0 && MaxLife >= Life && (Life == 0) == (MaxLife == 0) &&
        Reward?.Valid() == true && (Pair == null || Pair.Valid() && Pair.Kind != Reward.Kind);
}
internal sealed record Market(int[] Categories, ShopRefresh[] Refreshes, ShopWare[] Wares)
{
    public int[]? Sellers { get; init; }
    public MimicSale[] Mimics { get; init; } = [];
    internal bool Valid => (Sellers == null || Sellers.Length <= 512 && Sellers.All(id => id != 0) &&
            Sellers.Distinct().Count() == Sellers.Length) &&
        Mimics is { Length: <= 64 } && Mimics.All(m => m is { Valid: true } && Sellers?.Contains(m.Manager) == true) &&
        Mimics.DistinctBy(m => m.Manager).Count() == Mimics.Length &&
        Categories is { Length: <= 512 } && Categories.All(id => id != 0) &&
        Categories.Distinct().Count() == Categories.Length &&
        Refreshes is { Length: <= 128 } && Refreshes.All(r => r is { Uid: not 0, Uses: >= 0 and <= 1000,
            Stock: >= 0 and <= 8192 } && r.Category is null or { Length: <= 128 }) &&
        Refreshes.DistinctBy(r => r.Uid).Count() == Refreshes.Length &&
        Wares is { Length: <= 512 } && Wares.All(w => w is { Uid: not 0, X: >= 0 and < 32768,
            Y: >= 0 and < 32768, Item: not 0, Price: >= 0 } && w.Roll?.Valid() == true) &&
        Wares.DistinctBy(w => w.Uid).Count() == Wares.Length;
}

internal sealed record BankLoan(int Door, int Debt, int Repaid, int Remaining, bool Locked, bool Broken)
{
    internal bool Valid => Door != 0 && Debt >= 0 && Repaid >= 0 && Remaining is >= 0 and <= 1000 &&
        (!Locked || Remaining == 0) && (!Broken || Locked);
}

// Coins, cells and plans are native Loot, not ItemDrop. A guest's wallet and
// the outstanding pickups must describe the same instant, even after a crash.
internal enum PrizeKind { Gem, Ore, Cell, Blueprint }
internal sealed record GroundPrize(int Uid, int Room, int X, int Y, double Xr, double Yr, PrizeKind Kind,
    int Amount, bool Combo = false, string? Plan = null, bool DisableStats = false, double Scale = 1, bool InRift = false)
{
    internal bool Valid => Uid != 0 && double.IsFinite(Xr) && double.IsFinite(Yr) &&
        (Kind == PrizeKind.Blueprint ? Plan is { Length: > 0 and <= 128 } && Amount == 0 :
            Kind is PrizeKind.Gem or PrizeKind.Ore or PrizeKind.Cell && Amount > 0 && Scale is > 0 and <= 32);
}

// A small, local-only journal for a guest whose game process terminates.
// It may update a character in a running world, never roll a saved world
// forward to a later point in a different lobby.
internal sealed record RunCharacter(int Map, int Room, double X, double Y, bool Down, int Life, int MaxLife,
    int Cells, int Spent, int Money, int Kills, int MaxKills, int Curse, int Flasks, int NextItemId,
    byte[] Inventory, int[] Remaining)
{
    // Never replay an interaction just to reconstruct its appearance.
    // The local prize may be in the inventory, sold, traded or still on the floor.
    public int[] Consumed { get; init; } = [];
    public bool LegendaryAltarClaimed { get; init; }
    public RewardGate[] Gates { get; init; } = [];
    public CellPayout[] Payouts { get; init; } = [];
    public Market? Shops { get; init; }
    public LooseGear[] Loose { get; init; } = [];
    public GroundPrize[]? Prizes { get; init; }
    public string[] Blueprints { get; init; } = [];
    public DeferredDeath[] Deferred { get; init; } = [];
    public bool? Flawless { get; init; }
    public bool InRift { get; init; }
    public long ExitSequence { get; init; }
    public BankTrial? Trial { get; init; }
    public BankLoan? Loan { get; init; }
    public int? PerkResets { get; init; }
    public int? Hearts { get; init; }
    public int? CursePeak { get; init; }
    public bool QueenRescueSpent { get; init; }
    public bool ThroneCleared { get; init; }
    public bool UsedElixir { get; init; }
    public double? Malaise { get; init; }

    internal bool Valid => Map > 0 && ExitSequence >= 0 && Life > 0 && MaxLife > 0 && double.IsFinite(X) && double.IsFinite(Y) &&
        (Trial == null || Trial is { Uid: not 0, Retries: >= 0 }) &&
        (Shops == null || Shops.Valid) &&
        (Loan == null || Loan.Valid && Hearts == null) && (PerkResets == null || PerkResets >= 0) &&
        Curse >= 0 && (CursePeak == null || CursePeak >= 0) &&
        (Malaise == null || Malaise is >= 0 and <= 1_000_000) &&
        (Hearts == null || Hearts is >= 0 and <= 1000 && Trial == null) &&
        Cells >= 0 && Spent >= 0 && Inventory is { Length: > 0 and <= 262144 } &&
        Remaining is { Length: <= 4096 } && Consumed is { Length: <= 4096 } &&
        Gates is { Length: <= 128 } && Gates.All(g => g is { Uid: not 0 }) &&
        Gates.DistinctBy(g => g.Uid).Count() == Gates.Length &&
        Payouts is { Length: <= 128 } && Payouts.All(p => p is { Uid: not 0, Remaining: >= 0 and <= 10000 }) &&
        Payouts.DistinctBy(p => p.Uid).Count() == Payouts.Length &&
        (Prizes == null || Prizes.Length <= 2048 && Prizes.All(p => p is { Valid: true }) &&
            Prizes.DistinctBy(p => p.Uid).Count() == Prizes.Length) &&
        Deferred is { Length: <= 2048 } && Deferred.All(d => d is { Valid: true }) &&
        Blueprints is { Length: <= 1024 } && Blueprints.All(b => b is { Length: > 0 and <= 128 }) &&
        Loose is { Length: <= 512 } && Loose.All(d => d != null && d.Uid != 0 &&
            !(d.Treasure && d.BagItem) && (!d.BagItem || d.Gear?.Offhand == null) &&
            double.IsFinite(d.X) && double.IsFinite(d.Y) && d.Gear != null && d.Gear.Valid() &&
            (!d.Gear.Healing || !d.BagItem && !d.Treasure && d.Permanent >= 0 && Remaining.Contains(d.Uid)));
}

internal sealed record RecentHero(ulong Owner, ulong Host, int Slot, RunStamp Stamp, Guid Incarnation,
    long SavedAt, RunCharacter Character)
{
    internal RunCopy Apply(RunCopy basis) => basis with
    {
        Image = basis.Image with
        {
            Incarnation = Incarnation, SavedAt = SavedAt,
            CellsSpent = Character.Spent, Character = Character, Body = null
        }
    };
}

internal static partial class RunFiles
{
    internal const string Recent = ".recent";
    private static readonly object RecentLock = new();
    private sealed class Writer(RecentHero latest)
    {
        internal RecentHero Pending = latest;
        internal readonly TaskCompletionSource<bool> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly Dictionary<string, Writer> LatestWrites = new();

    // At most one writer per slot. Background work sees immutable managed
    // data only. A slot replacement drains the last writer before committing.
    internal static Task<bool> WriteRecent(string file, RecentHero value)
    {
        if (!value.Character.Valid) return Task.FromResult(false);
        Writer task;
        lock (RecentLock)
        {
            if (LatestWrites.TryGetValue(file, out var active))
            {
                active.Pending = value;
                return active.Finished.Task;
            }
            LatestWrites.Add(file, task = new(value));
        }
        _ = Task.Run(() =>
        {
            // Never hold a lock that the game thread needs while flushing
            // the disk. A deleted/reimported slot gets a new writer identity.
            var path = file + Recent;
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool saved = false;
            try
            {
                while (true)
                {
                    var info = JsonSerializer.SerializeToUtf8Bytes(value);
                    byte[] blob = new byte[32 + info.Length];
                    SHA256.HashData(info, blob.AsSpan(0, 32));
                    info.CopyTo(blob, 32);
                    if (blob.Length > 524288) throw new InvalidDataException("Character record too large");
                    WriteTemporary(temp, blob);
                    lock (RecentLock)
                    {
                        if (LatestWrites.GetValueOrDefault(file) != task) return;
                        File.Move(temp, path, true);
                        if (ReferenceEquals(task.Pending, value))
                        {
                            saved = true;
                            LatestWrites.Remove(file);
                            return;
                        }
                        value = task.Pending;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (RecentLock)
                    if (LatestWrites.GetValueOrDefault(file) == task) LatestWrites.Remove(file);
                Serilog.Log.Warning(ex, "[Resume] Local character journal unavailable");
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                finally { task.Finished.TrySetResult(saved); }
            }
        });
        return task.Finished.Task;
    }

    internal static RunImage? VisitingHero(string file, RunImage castle, ResumeNotice go)
    {
        if (go.Level != "RichterCastle" || !go.Rejoin || castle.Hosted ||
            castle.Level is not ("DookuCastle" or "DookuCastleHard") || castle.Stamp != go.Stamp ||
            castle.Incarnation != go.Incarnation || castle.ExitSequence != go.ExitSequence ||
            ReadRecent(file) is not { Character.Hearts: not null } visit || visit.Owner != castle.Owner ||
            visit.Slot != castle.Slot || visit.Host != castle.Host || visit.Stamp != castle.Stamp ||
            visit.Incarnation != castle.Incarnation || visit.SavedAt <= castle.SavedAt ||
            visit.Character.Map != go.Map || visit.Character.ExitSequence != go.ExitSequence) return null;
        // Only used once the native transition has replaced the main hero.
        // Never attach this inventory to the return point or team save.
        return castle with { Character = visit.Character, Body = null };
    }

    internal static RecentHero? ReadRecent(string file)
    {
        lock (RecentLock)
        {
            if (LatestWrites.TryGetValue(file, out var current)) return current.Pending;
            try
            {
                string path = file + Recent;
                if (!File.Exists(path) || new FileInfo(path).Length is < 33 or > 524288) return null;
                var payload = File.ReadAllBytes(path).AsSpan();
                if (!payload[..32].SequenceEqual(SHA256.HashData(payload[32..]))) return null;
                return JsonSerializer.Deserialize<RecentHero>(payload[32..]) is { Character.Valid: true } saved
                    ? saved : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                return null;
            }
        }
    }

    internal static void ForgetRecent(string file)
    {
        Writer? retired;
        lock (RecentLock)
        {
            LatestWrites.Remove(file, out retired);
            File.Delete(file + Recent);
            File.Delete(file + Recent + ".tmp");
        }
        // Only slot removal / retirement waits for an outstanding write.
        // The game thread never waits for this in ordinary character updates.
        retired?.Finished.Task.Wait(TimeSpan.FromSeconds(2));
    }
}

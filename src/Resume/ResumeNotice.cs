using SeamlessCoop.PortableCore;

namespace SeamlessCoop;

internal sealed record CastleSeal(int Room, int X, int Y, bool Cleared);

// Control messages only. A checkpoint reference names a local file, never
// a network-supplied filename, object graph or serialized native game.
internal enum ResumeOp
{
    Slot, Prepare, Prepared, Commit, Check, Ready, Go, Loaded, Refuse, Cancel, Closed, CatchUp, Depart, Departed,
    DiscardStage
}

internal sealed record ResumeNotice(ResumeOp Kind, RunStamp Stamp, Guid Token)
{
    public Guid Point { get; init; }
    public RunStamp Committed { get; init; }
    public Guid Incarnation { get; init; }
    public Guid OfflineWorld { get; init; }
    public Guid OfflinePoint { get; init; }
    public ulong Host { get; init; }
    public int Slot { get; init; }
    public bool Rejoin { get; init; }
    public bool Closing { get; init; }
    public bool Downed { get; init; }
    public int Map { get; init; }
    public int Rift { get; init; }
    public string Level { get; init; } = "";
    public long ExitSequence { get; init; }
    public long RichterReturn { get; init; }
    public int Revision { get; init; }
    public double? ElapsedSeconds { get; init; }
    public string Encounter { get; init; } = "";
    public TowerCheckpoint? Tower { get; init; }
    public CollectorArena? Collector { get; init; }
    public int? HandWave { get; init; }
    public CastleSeal[]? Castle { get; init; }
    public int[]? Living { get; init; }
    public string[]? Ground { get; init; }
    public string[]? Fixtures { get; init; }
    public int BossCells { get; init; }

    internal bool Allowed(bool host)
    {
        if (Kind == ResumeOp.Slot)
            return host && Slot is >= 0 and <= 999 && (Stamp == default || Stamp.Valid) &&
                (Committed == default || Committed.Valid);
        if (!Stamp.Valid || Token == Guid.Empty || Slot is < 0 or > 999 || Level == null ||
            ExitSequence < 0 || Level.Length > 100 || BossCells is < 0 or > 5 || Encounter is not { Length: <= 64 }) return false;
        if (ElapsedSeconds != null && (host || Kind is not (ResumeOp.Go or ResumeOp.CatchUp) ||
            Map <= 0 || ElapsedSeconds is not (>= 0 and < int.MaxValue))) return false;
        if (Encounter == WorldSync.BeastEncounter && (host || Kind is not (ResumeOp.Go or ResumeOp.CatchUp) ||
            Level != "DookuArena" || Map <= 0 || Rift != 0)) return false;
        if (Tower != null && (host || Kind is not (ResumeOp.Go or ResumeOp.CatchUp) ||
            Level != "Lighthouse" || !Tower.Valid)) return false;
        if (Collector != null && (host || Kind != ResumeOp.CatchUp || Level != "Observatory" ||
            Map <= 0 || Rift != 0 || !Collector.Valid)) return false;
        if (HandWave != null && (host || Kind != ResumeOp.CatchUp || Level != "Throne" ||
            Map <= 0 || Rift != 0 || HandWave is not (0 or 1))) return false;
        if (Castle != null && (host || Kind != ResumeOp.CatchUp || Level != "Castle" || Map <= 0 ||
            Castle.Length > 12 || Castle.Any(s => s is not { Room: >= 0 and <= 0x40000000,
                X: >= 0 and < 32768, Y: >= 0 and < 32768 }) ||
            Castle.DistinctBy(s => (s.Room, s.X, s.Y)).Count() != Castle.Length)) return false;
        if (RichterReturn != 0 && (host || Kind is not (ResumeOp.Check or ResumeOp.Go) ||
            RichterReturn < 0 || RichterReturn > ExitSequence || Level is not ("DookuCastle" or "DookuCastleHard")))
            return false;
        if (Rift != 0 && (host || Kind is not (ResumeOp.Check or ResumeOp.Go or ResumeOp.CatchUp) ||
            Rift < 0 || Map <= 0 || Rift == Map || Level == "Challenge" || Tower != null)) return false;
        return host
            ? Kind is ResumeOp.Prepared or ResumeOp.Ready or ResumeOp.Loaded or ResumeOp.Refuse or ResumeOp.Depart
            : Kind is ResumeOp.Prepare or ResumeOp.Commit or ResumeOp.Check or ResumeOp.Go or ResumeOp.Cancel
                or ResumeOp.Closed or ResumeOp.CatchUp or ResumeOp.Departed or ResumeOp.DiscardStage;
    }
}

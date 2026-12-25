namespace SeamlessCoop.Interaction;

public readonly struct InterDoorEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly string Action;
    public readonly bool Broken;
    public readonly string LevelId;

    public InterDoorEvent(int userId, double x, double y, string action, bool broken, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Action = action ?? string.Empty;
        Broken = broken;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterPressurePlateEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly long Sequence;
    public readonly string LevelId;

    public InterPressurePlateEvent(int userId, double x, double y, long sequence, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Sequence = sequence;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterTreasureChestEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterTreasureChestEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterVineLadderEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterVineLadderEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterTeleportEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterTeleportEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct BossHeroTeleportEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly int Dir;

    public BossHeroTeleportEvent(int userId, double x, double y, int dir)
    {
        UserId = userId;
        X = x;
        Y = y;
        Dir = dir;
    }
}

public enum BreakableKind : byte { Ground, SecretWall, SecretFloor }

public readonly struct InterBreakableGroundEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public readonly BreakableKind Kind;
    public readonly int UserId;
    public readonly int WallHits;

    public InterBreakableGroundEvent(double x, double y, string levelId = "", BreakableKind kind = BreakableKind.Ground,
        int userId = 0, int wallHits = 0)
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
        Kind = kind;
        UserId = userId;
        WallHits = wallHits;
    }
}

public readonly struct InterBossRuneUpdateCellsEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly bool Add;
    public readonly string LevelId;

    public InterBossRuneUpdateCellsEvent(double x, double y, bool add, string levelId = "")
    {
        X = x;
        Y = y;
        Add = add;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterPortalEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string Action;
    public readonly string LevelId;

    public InterPortalEvent(double x, double y, string action, string levelId = "")
    {
        X = x;
        Y = y;
        Action = action ?? string.Empty;
        LevelId = levelId ?? string.Empty;
    }
}

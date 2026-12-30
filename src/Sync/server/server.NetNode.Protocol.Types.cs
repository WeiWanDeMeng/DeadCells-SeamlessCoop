using System;
using System.Collections.Generic;
using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    public readonly struct RemoteSnapshot
    {
        public readonly int Id;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly string? LevelId;
        public readonly string? RoomLevelId;
        public readonly int? RoomId;
        public readonly bool HasRoom;
        public readonly int RidingShaft;
        internal bool Downed { get; init; }
        internal SeamlessCoop.PortableCore.HomunculusPose? Homunculus { get; init; }
        internal SeamlessCoop.Ghost.GhostBase.PetPose[]? Pets { get; init; }
        internal long PetSequence { get; init; }
        public readonly long PositionSequence;
        public readonly string? Anim;
        public readonly int? AnimQueue;
        public readonly bool? AnimG;
        public readonly bool HasAnim;
        public readonly long AnimRevision;
        public readonly int ConsecutiveAnims;
        public readonly string? Username;
        public readonly string? HeadAnim;
        public readonly bool HasHeadAnim;

        public RemoteSnapshot(
            int id,
            double x,
            double y,
            int dir,
            string? levelId,
            string? roomLevelId,
            int? roomId,
            bool hasRoom,
            int ridingShaft,
            long positionSequence,
            string? anim,
            int? animQueue,
            bool? animG,
            bool hasAnim,
            long animRevision,
            int consecutiveAnims,
            string? username,
            string? headAnim,
            bool hasHeadAnim)
        {
            Id = id;
            X = x;
            Y = y;
            Dir = dir;
            LevelId = levelId;
            RoomLevelId = roomLevelId;
            RoomId = roomId;
            HasRoom = hasRoom;
            RidingShaft = ridingShaft;
            PositionSequence = positionSequence;
            Anim = anim;
            AnimQueue = animQueue;
            AnimG = animG;
            HasAnim = hasAnim;
            AnimRevision = animRevision;
            ConsecutiveAnims = consecutiveAnims;
            Username = username;
            HeadAnim = headAnim;
            HasHeadAnim = hasHeadAnim;
        }
    }

    public readonly struct RemoteWeaponSnapshot
    {
        public readonly int Id;
        public readonly string? Kind;
        public readonly int Slot;
        public readonly int PermanentId;
        public readonly int? Ammo;

        public RemoteWeaponSnapshot(int id, string? kind, int slot, int permanentId, int? ammo)
        {
            Id = id;
            Kind = kind;
            Slot = slot;
            PermanentId = permanentId;
            Ammo = ammo;
        }
    }

    // Only trajectory modifiers required by a detached weapon replay.
    [Flags]
    public enum ShotVisual : byte
    {
        None = 0,
        Pierce = 1,
        SuperPierce = 2,
        DoubleStars = 4
    }

    public readonly struct RemoteAttack
    {
        public readonly int Id;
        public readonly string? Kind;
        public readonly int Slot;
        public readonly int PermanentId;
        public readonly int? Ammo;
        public readonly RemoteAttackAction Action;
        internal ShotVisual Shot { get; init; }

        internal bool IsWeapon => Slot is 0 or 1 && PermanentId >= -1 &&
                                  Kind is { Length: <= 160 } && !string.IsNullOrWhiteSpace(Kind);

        internal bool MatchesItem(int slot, string? kind, int permanentId) =>
            Slot == slot && string.Equals(Kind, kind, StringComparison.Ordinal) &&
            (PermanentId == permanentId || (PermanentId <= 0 && permanentId <= 0));

        public RemoteAttack(int id, string? kind, int slot, int permanentId, int? ammo, RemoteAttackAction action)
        {
            Id = id;
            Kind = kind;
            Slot = slot;
            PermanentId = permanentId;
            Ammo = ammo;
            Action = action;
        }
    }

    public readonly struct RemoteHpSnapshot
    {
        public readonly int Id;
        public readonly int Life;
        public readonly int MaxLife;
        public readonly int Lif;
        public readonly int BonusLife;
        public readonly int Recover;
        public readonly string? Username;
        public readonly bool Downed;

        public RemoteHpSnapshot(int id, int life, int maxLife, int lif, int bonusLife, int recover, string? username, bool downed = false)
        {
            Id = id;
            Downed = downed;
            Life = downed ? 0 : life;
            MaxLife = maxLife;
            Lif = downed ? 0 : lif;
            BonusLife = downed ? 0 : bonusLife;
            Recover = downed ? 0 : recover;
            Username = username;
        }
    }

    public readonly struct RemoteUserSnapshot
    {
        public readonly int Id;
        public readonly string? Username;

        public RemoteUserSnapshot(int id, string? username)
        {
            Id = id;
            Username = username;
        }
    }

    public readonly struct MobStateSnapshot
    {
        internal long HealthOrder { get; init; }
        public readonly int Index;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly int Life;
        public readonly int MaxLife;
        public readonly string AnimPayload;
        public string Type { get; init; }
        public string StatePayload { get; init; }
        public readonly double Time;
        public readonly double Dx;
        public readonly double Dy;

        public MobStateSnapshot(int index, double x, double y, int dir, int life, int maxLife, string animPayload, string type, string statePayload = "", int generation = 0, double time = 0.0, double dx = 0.0, double dy = 0.0)
        {
            Index = index;
            Generation = generation;
            X = x;
            Y = y;
            Dir = dir;
            Life = life;
            MaxLife = maxLife;
            AnimPayload = animPayload ?? string.Empty;
            Type = type ?? string.Empty;
            StatePayload = statePayload ?? string.Empty;
            Time = time;
            Dx = dx;
            Dy = dy;
        }
    }

    // Position-only updates must not advance the clock of an older explicit pose.
    internal readonly record struct MobAnimation(string Payload, double Time)
    {
        internal MobAnimation Merge(MobAnimation delta) =>
            !string.IsNullOrEmpty(delta.Payload) && (string.IsNullOrEmpty(Payload) || delta.Time >= Time)
                ? delta : this;
    }

    public readonly struct MobMoveSnapshot
    {
        public readonly int Index;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        internal MobAnimation Animation { get; init; }
        public string AnimPayload => Animation.Payload ?? string.Empty;
        public readonly double Time;
        public readonly double Dx;
        public readonly double Dy;

        public MobMoveSnapshot(int index, double x, double y, int dir, string animPayload, int generation = 0, double time = 0.0, double dx = 0.0, double dy = 0.0)
        {
            Index = index;
            Generation = generation;
            X = x;
            Y = y;
            Dir = dir;
            Animation = new MobAnimation(animPayload ?? string.Empty, string.IsNullOrEmpty(animPayload) ? 0 : time);
            Time = time;
            Dx = dx;
            Dy = dy;
        }
    }

    [Flags]
    internal enum ExecutionPerks : byte
    {
        None = 0,
        NoMercy = 1,
        Assassin = 2,
        CollectorDirect = 4,
        CollectorBuff = 8,
        VampireKiller = 16
    }

    // A mark, collision or explosion can execute, but is never a fresh
    // strike with the whip or a direct hit on the Collector's flask.
    internal static ExecutionPerks IndirectPerks(ExecutionPerks perks) =>
        perks & (ExecutionPerks.NoMercy | ExecutionPerks.Assassin);

    internal static bool IsDookuBeastType(string? type) =>
        type is "DookuBeast" or "DookuBeast|DookuBeast";

    internal enum HitReaction { None, SatyrFacingLeft, SatyrFacingRight, NinjaCrawl }

    // A hit event owns its contact information, including while waiting for a
    // spawn binding. The sign records the impact side. A projectile can reach
    // a target from the opposite side to the attacker who provoked a turn.
    internal readonly record struct HitContact(int Side, HitReaction Reaction = HitReaction.None)
    {
        internal int Wire => Side * (1 + (int)Reaction);
        internal static HitContact Read(int value) => value is >= -4 and <= 4 and not 0
            ? new(Math.Sign(value), (HitReaction)(Math.Abs(value) - 1)) : default;

        internal bool AllowsTurn(int facing) => facing == -1 && Reaction == HitReaction.SatyrFacingLeft ||
                                                facing == 1 && Reaction == HitReaction.SatyrFacingRight;
    }

    internal enum QueenSource : byte { None, Melee, Ranged, Other, Turret, Pet, Grenade }

    // Only shared, monster-side death effects. Never send inventory
    // affixes or personal rewards such as speed and shields to the host.
    [Flags]
    internal enum DeathControl : byte { None = 0, Root = 1, Freeze = 2, Slow = 4, Explosion = 8 }

    // Native weapon roll and bonuses at the point of contact, including
    // affix conditions on that victim. Target mitigation stays on the host.
    internal readonly record struct HitSource(int Tier, bool HeroScaling, double Bonus, double Extra, double Add,
        bool ExtraDamage = false, bool Direct = false, int ScissorSwing = 0, WeaponPush Push = default)
    {
        internal ElementalHit Element { get; init; }
        internal DeathControl OnDeath { get; init; }
        internal QueenSource QueenAttack { get; init; }
        internal HitContact Contact { get; init; }
        internal int WeaponStrike { get; init; }
        internal bool BatStun { get; init; }
        internal bool Valid => Tier is >= 0 and <= 255 &&
            Bonus is >= -1 and <= 1000 && Extra is > 0 and <= 1000 && Add is >= 0 and <= 100000000;
    }

    // Raw Entity.bump arguments, before the target's resistance. Never send
    // a destination, an absolute velocity or permission to bypass resistance.
    internal enum PushKind : byte { Normal, Comb, Kick, MultiKick, Mushroom, Pan, HeavyBow, Wave, Spear, Hook, Launch }
    internal readonly record struct WeaponPush(double X, double Y, PushKind Kind = PushKind.Normal, double WallPower = 0)
    {
        // A shield counter or a delayed pull can occur outside the original
        // hit. A movement-only message must never be treated as zero HP.
        internal bool CanStandAlone => Kind is PushKind.MultiKick or PushKind.HeavyBow or PushKind.Hook or PushKind.Spear or PushKind.Launch;

        internal static bool TryRead(string[] parts, int index, out WeaponPush result)
        {
            result = default;
            var code = parts[index];
            if (code.Length is < 2 or > 3 || code[0] != 'b' || code.Length == 3 && code[1] == '0' ||
                !byte.TryParse(code.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var kind) ||
                !double.TryParse(parts[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(parts[index + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                !double.TryParse(parts[index + 3], NumberStyles.Float, CultureInfo.InvariantCulture, out var power)) return false;
            result = new(x, y, (PushKind)kind, power);
            return result.Valid;
        }

        // The strongest standard kick is 2.0, or 2.6 with SuperBump.
        internal bool Valid => X is >= -3 and <= 3 && Y is >= -3 and <= 3 && Kind switch
        {
            PushKind.Normal => WallPower == 0 && (X != 0 || Y != 0),
            PushKind.Comb => WallPower == 0 && X is >= -1 and <= 1 && Y is >= -1 and <= 0,
            PushKind.Launch => WallPower == 0 && X != 0 && Y is >= -0.25 and <= 0,
            >= PushKind.Kick and <= PushKind.Hook => WallPower is > 0 and <= 100000000 && (X != 0 || Y != 0),
            _ => false
        };
    }

    public readonly struct MobHit
    {
        internal MobControl Control { get; init; }
        internal long HealthOrder { get; init; }
        internal int HostMaxLife { get; init; }
        public readonly int UserId;
        public readonly int MobIndex;
        public readonly int Generation;
        public readonly int Hp;
        public readonly double X;
        public readonly double Y;
        public readonly string Type;
        public readonly double DamageHint;
        public bool GuardOnly { get; init; }
        internal ExecutionPerks Perks { get; init; }
        internal HitSource Source { get; init; }
        public readonly int Room;

        public MobHit(int userId, int mobIndex, int hp, double x, double y, string type = "", int generation = 0, double damageHint = 0.0, int room = 0)
        {
            UserId = userId;
            MobIndex = mobIndex;
            Generation = generation;
            Hp = hp;
            X = x;
            Y = y;
            Type = type ?? string.Empty;
            Room = room;
            DamageHint = double.IsFinite(damageHint) && damageHint > 0.0 ? damageHint : 0.0;
        }
    }

    public readonly struct MobDie
    {
        public readonly int UserId;
        public readonly int MobIndex;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly string Type;

        public readonly bool Despawn;
        public readonly int PromotedTo;
        public readonly int KillerSeat;
        public readonly int WeaponStrike;

        public MobDie(int userId, int mobIndex, double x, double y, int generation = 0, string type = "",
            bool despawn = false, int promotedTo = 0, int killerSeat = 0, int weaponStrike = 0)
        {
            UserId = userId;
            MobIndex = mobIndex;
            X = x;
            Y = y;
            Generation = generation;
            Type = type ?? string.Empty;
            Despawn = despawn;
            PromotedTo = despawn && promotedTo > 0 && promotedTo != mobIndex ? promotedTo : 0;
            KillerSeat = !despawn && CoopParty.IsPlayer(killerSeat) ? killerSeat : 0;
            WeaponStrike = CoopParty.IsGuest(KillerSeat) && weaponStrike > 0 ? weaponStrike : 0;
        }
    }

    public readonly struct MobRegistryEntry
    {
        public readonly int NetId;
        public readonly int Generation;
        public readonly string Type;
        public readonly double X;
        public readonly double Y;

        public readonly int SummonerId;
        public readonly bool Elite;
        public readonly bool HostSpawn;
        public readonly int CampCells;
        internal const int MaxCampCells = 75;
        public readonly int Room;
        // Only the first entry of a validated, full packet carries its size.
        // Dropping the head of a bounded queue also drops the completeness claim.
        internal readonly int FullCount;
        public bool RequiresReplica => HostSpawn || SummonerId > 0;

        public MobRegistryEntry(int netId, int generation, string type, double x, double y, int summonerId = 0,
            bool elite = false, bool hostSpawn = false, int room = 0, int fullCount = 0, int campCells = 0)
        {
            FullCount = fullCount;
            NetId = netId;
            Generation = generation;
            Type = type ?? string.Empty;
            X = x;
            Y = y;
            SummonerId = summonerId > 0 && summonerId != netId ? summonerId : 0;
            Elite = elite;
            HostSpawn = hostSpawn;
            CampCells = hostSpawn && campCells is > 0 and <= MaxCampCells ? campCells : 0;
            Room = room;
        }
    }

    public readonly struct MobAttack
    {
        public readonly int Index;
        public readonly int Generation;
        public readonly string SkillId;
        public readonly bool RequiresTargetInArea;
        public readonly int? Data;
        public readonly double X;
        public readonly double Y;
        public readonly int TargetUserId;
        public readonly int Dir;
        public readonly double BlockSeconds;
        public readonly double ForcedDirSeconds;
        public readonly string Type;
        public readonly int AttackSeq;

        public MobAttack(int index, string skillId, bool requiresTargetInArea, int? data, double x, double y, int targetUserId, int dir = 0, double blockSeconds = 0, double forcedDirSeconds = 0, string type = "", int generation = 0, int attackSeq = 0)
        {
            Index = index;
            Generation = generation;
            SkillId = skillId ?? string.Empty;
            RequiresTargetInArea = requiresTargetInArea;
            Data = data;
            X = x;
            Y = y;
            TargetUserId = targetUserId;
            Dir = dir;
            BlockSeconds = blockSeconds;
            ForcedDirSeconds = forcedDirSeconds;
            Type = type ?? string.Empty;
            AttackSeq = attackSeq;
        }
    }

    public readonly struct MobEventUpdate
    {
        public readonly int Index;
        public readonly int Generation;
        public readonly double X;
        public readonly double Y;
        public readonly int Dir;
        public readonly IReadOnlyList<string> Events;
        public readonly string Type;

        public MobEventUpdate(int index, double x, double y, int dir, IReadOnlyList<string> events, string type = "", int generation = 0)
        {
            Index = index;
            Generation = generation;
            X = x;
            Y = y;
            Dir = dir;
            Events = events ?? Array.Empty<string>();
            Type = type ?? string.Empty;
        }
    }

    public readonly struct MobDraw
    {
        public readonly int UserId;
        public readonly int MobIndex;
        public readonly int Generation;
        public readonly bool IsOutOfGame;
        public readonly bool IsOnScreen;

        public MobDraw(int userId, int mobIndex, bool isOutOfGame, bool isOnScreen, int generation = 0)
        {
            UserId = userId;
            MobIndex = mobIndex;
            Generation = generation;
            IsOutOfGame = isOutOfGame;
            IsOnScreen = isOnScreen;
        }
    }

    public readonly struct ExitReadyState
    {
        // The Bank is unique per transition. Its moving chest is addressed by
        // this out-of-map cell for both readiness and the host's commit.
        internal static readonly (int X, int Y) BankVoteCell = (-2, -2);

        public readonly int UserId;
        public readonly long Sequence;
        public readonly int DoorCx;
        public readonly int DoorCy;
        public readonly bool Pressed;
        public readonly bool InsideCircle;
        public readonly bool IsOutOfGame;
        public readonly bool IsOnScreen;
        public readonly string LevelId;

        public readonly int Room;

        public ExitReadyState(int userId, int doorCx, int doorCy, bool pressed, bool insideCircle, bool isOutOfGame, bool isOnScreen, string? levelId = null, long sequence = 0, int room = 0)
        {
            Room = room;
            UserId = userId;
            Sequence = sequence;
            DoorCx = doorCx;
            DoorCy = doorCy;
            Pressed = pressed;
            InsideCircle = insideCircle;
            IsOutOfGame = isOutOfGame;
            IsOnScreen = isOnScreen;
            LevelId = levelId ?? string.Empty;
        }
    }

    public readonly struct PlayerDownState
    {
        public readonly int UserId;
        public readonly bool IsDowned;
        public readonly double X;
        public readonly double Y;
        public readonly string LevelId;
        public readonly bool HasHeadPosition;
        public readonly double HeadX;
        public readonly double HeadY;
        public readonly bool HasHeadAnim;
        public readonly string? HeadAnim;

        public readonly int RevivedBy;
        public readonly int BodyRoom;

        public PlayerDownState(int userId, bool isDowned, double x, double y, string levelId, bool hasHeadPosition = false, double headX = 0, double headY = 0, bool hasHeadAnim = false, string? headAnim = null, int revivedBy = 0, int bodyRoom = -1)
        {
            BodyRoom = bodyRoom;
            RevivedBy = !isDowned && SeamlessCoop.CoopParty.IsPlayer(revivedBy) && revivedBy != userId ? revivedBy : 0;
            UserId = userId;
            IsDowned = isDowned;
            X = x;
            Y = y;
            LevelId = levelId ?? string.Empty;
            HasHeadPosition = hasHeadPosition;
            HeadX = headX;
            HeadY = headY;
            HasHeadAnim = hasHeadAnim;
            HeadAnim = hasHeadAnim ? (headAnim ?? string.Empty) : null;
        }
    }

    public readonly struct HostSpawnAnchor
    {
        public readonly int Cx;
        public readonly int Cy;
        public readonly string LevelId;

        public HostSpawnAnchor(int cx, int cy, string? levelId)
        {
            Cx = cx;
            Cy = cy;
            LevelId = levelId ?? string.Empty;
        }
    }

    public readonly struct ExitTransitionCommit
    {
        public readonly long Sequence;
        public readonly int DoorCx;
        public readonly int DoorCy;
        public readonly string FromLevelId;
        public readonly string DestinationLevelId;
        public readonly string BankReplacedLevel;

        public readonly int Room;

        public ExitTransitionCommit(long sequence, int doorCx, int doorCy, string? fromLevelId, string? destinationLevelId,
            int room = 0, string? bankReplacedLevel = null)
        {
            Room = room;
            Sequence = sequence;
            DoorCx = doorCx;
            DoorCy = doorCy;
            FromLevelId = fromLevelId ?? string.Empty;
            DestinationLevelId = destinationLevelId ?? string.Empty;
            BankReplacedLevel = bankReplacedLevel ?? string.Empty;
        }
    }

    public readonly struct PlayerReviveRequest
    {
        public readonly int ReviverId;
        public readonly int TargetId;

        public PlayerReviveRequest(int reviverId, int targetId)
        {
            ReviverId = reviverId;
            TargetId = targetId;
        }
    }
}

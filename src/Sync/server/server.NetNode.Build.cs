using System.Globalization;
using SeamlessCoop.Network;
using SeamlessCoop.PortableCore;


public sealed partial class NetNode
{
    private static string BuildTaggedLine(string tag, int id, string payload)
    {
        return $"{tag}|{id}|{payload}\n";
    }

    private static string BuildReadyLine(int id, bool ready)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"READY|{id}|{(ready ? 1 : 0)}\n");
    }

    private static string BuildCoopStateLine(int id, string? coopId, bool hasContinueSave)
    {
        var safeCoopId = SanitizeProtocolToken(coopId, 128);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"COOPID|{id}|{safeCoopId}|{(hasContinueSave ? 1 : 0)}\n");
    }

    private static string BuildAnimLine(int id, string animName, int? queue, bool? gFlag)
    {
        var queuePart = queue.HasValue ? queue.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var gPart = gFlag.HasValue ? (gFlag.Value ? "1" : "0") : string.Empty;
        return $"ANIM|{id}|{animName}|{queuePart}|{gPart}\n";
    }

    private static string BuildHeadAnimLine(int id, string animName)
    {
        return $"HEADANIM|{id}|{animName}\n";
    }

    private static string BuildWeaponLine(string tag, int id, string kind, int slot, int permanentId, int? ammo)
    {
        if (ammo.HasValue)
            return $"{tag}|{id}|{kind}|{slot}|{permanentId}|{ammo.Value}\n";
        return $"{tag}|{id}|{kind}|{slot}|{permanentId}\n";
    }

    private static ShotVisual ValidShot(string kind, int slot, RemoteAttackAction action, ShotVisual shot)
    {
        if (slot is not (0 or 1) || action != RemoteAttackAction.Attack || (byte)shot > 7)
            return ShotVisual.None;
        return kind == "Starfury" ? shot : shot & ~ShotVisual.DoubleStars;
    }

    private static string BuildAttackLine(int id, string kind, int slot, int permanentId, int? ammo,
        RemoteAttackAction action, ShotVisual shot)
    {
        var idPart = id > 0 ? $"{id}|" : string.Empty;
        var actionToken = action == RemoteAttackAction.Interrupt ? "INT" : "ATK";
        shot = ValidShot(kind, slot, action, shot);
        if (shot != ShotVisual.None) actionToken += $"|{(byte)shot}";
        if (ammo.HasValue)
            return $"ATK|{idPart}{kind}|{slot}|{permanentId}|{ammo.Value}|{actionToken}\n";
        return $"ATK|{idPart}{kind}|{slot}|{permanentId}|{actionToken}\n";
    }

    private static string BuildHpLine(int id, int life, int maxLife, int lif, int bonusLife, int recover)
    {
        return $"HP|{id}|{life}|{maxLife}|{lif}|{bonusLife}|{recover}\n";
    }

    private static string SanitizeProtocolToken(string? value, int maxLength)
    {
        return ProtocolWire.SanitizeToken(value, maxLength);
    }

    internal bool TryBuildLocalHpLine(out string line)
    {
        lock (_sync)
        {
            if (!_hasLocalHpSnapshot)
            {
                line = string.Empty;
                return false;
            }

            var senderId = ID > 0 ? ID : 1;
            line = BuildHpLine(senderId, _localHpLife, _localHpMaxLife, _localHpLif, _localHpBonusLife, _localHpRecover);
            return true;
        }
    }

    internal string BuildExitCommitLine(ExitTransitionCommit commit)
    {
        static string Safe(string? value) => (value ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

        var bank = string.IsNullOrEmpty(commit.BankReplacedLevel) ? "" : "|" + Safe(commit.BankReplacedLevel);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"EXITCOMMIT|{Attempt}|{commit.Sequence}|{commit.DoorCx}|{commit.DoorCy}|{Safe(commit.FromLevelId)}|{Safe(commit.DestinationLevelId)}|{commit.Room}{bank}\n");
    }

    private long _nextExitVoteSequence;
    internal string BuildExitReadyLine(ExitReadyState state)
    {
        var sequence = state.Sequence > 0 ? state.Sequence : Interlocked.Increment(ref _nextExitVoteSequence);
        var safeLevelId = (state.LevelId ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"EXITREADY|{Attempt}|{state.UserId}|{state.DoorCx}|{state.DoorCy}|{(state.Pressed ? 1 : 0)}|{(state.InsideCircle ? 1 : 0)}|{(state.IsOutOfGame ? 1 : 0)}|{(state.IsOnScreen ? 1 : 0)}|{safeLevelId}|{sequence}|{state.Room}\n");
    }

    internal string BuildPlayerDownLine(PlayerDownState state)
    {
        var safeLevelId = (state.LevelId ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        var safeHeadAnim = (state.HeadAnim ?? string.Empty)
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

        if (state.RevivedBy > 0)
            return FormattableString.Invariant($"PDOWN|{Attempt}|{state.UserId}|0|{state.X}|{state.Y}|{safeLevelId}|{state.BodyRoom}|{state.RevivedBy}\n");

        if (state.HasHeadPosition)
        {
            if (state.HasHeadAnim && !string.IsNullOrWhiteSpace(safeHeadAnim))
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"PDOWN|{Attempt}|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}|{state.BodyRoom}|{state.HeadX}|{state.HeadY}|{safeHeadAnim}\n");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"PDOWN|{Attempt}|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}|{state.BodyRoom}|{state.HeadX}|{state.HeadY}\n");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"PDOWN|{Attempt}|{state.UserId}|{(state.IsDowned ? 1 : 0)}|{state.X}|{state.Y}|{safeLevelId}|{state.BodyRoom}\n");
    }

    internal string BuildPlayerReviveLine(PlayerReviveRequest request)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"PREVIVE|{Attempt}|{request.ReviverId}|{request.TargetId}\n");
    }
    internal static string BuildPosLine(int id, double cx, double cy, int dir, string? levelId, long positionSequence, int room, int ridingShaft, int attempt,
        HomunculusPose? head = null)
    {
        string extra = head == null ? string.Empty : "|" + head.Pack();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{id}|{cx}|{cy}|{dir}|{SanitizeWireToken(levelId)}|{positionSequence}|{room}|{ridingShaft}|{attempt}{extra}\n");
    }

    /// <summary>
    /// Level ids never contain | \r \n in practice, but the protocol needs the guarantee. Checking
    /// for the characters first keeps the position path (one send per hero per frame) allocation
    /// free for the normal case instead of paying three Replace scans per packet.
    /// </summary>
    private static string SanitizeWireToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.IndexOf('|') < 0 && value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0)
            return value;

        return value
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
    }
}

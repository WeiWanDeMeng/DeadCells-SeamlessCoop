using System.Globalization;
using System.Text;
using SeamlessCoop;
using SeamlessCoop.Interaction;
using SeamlessCoop.PortableCore;
using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private static void ParseAnimPayload(string payload, out int? parsedId, out string animName, out int? queue, out bool? gFlag)
    {
        parsedId = null;
        animName = string.Empty;
        queue = null;
        gFlag = null;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            animName = parts[startIndex];

        if (parts.Length > startIndex + 1 &&
            int.TryParse(parts[startIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedQ))
            queue = parsedQ;

        if (parts.Length > startIndex + 2 && TryParseBool(parts[startIndex + 2], out var parsedBool))
            gFlag = parsedBool;
    }

    private static void ParseHeadAnimPayload(string payload, out int? parsedId, out string animName)
    {
        parsedId = null;
        animName = string.Empty;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            animName = parts[startIndex];
    }

    private static void ParseWeaponPayload(string payload, out int? parsedId, out string kind, out int slot, out int permanentId, out int? ammo)
    {
        parsedId = null;
        kind = string.Empty;
        slot = -1;
        permanentId = 0;
        ammo = null;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            kind = parts[startIndex];

        if (parts.Length > startIndex + 1 &&
            int.TryParse(parts[startIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSlot))
            slot = parsedSlot;

        if (parts.Length > startIndex + 2 &&
            int.TryParse(parts[startIndex + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPermanent))
            permanentId = parsedPermanent;

        if (parts.Length > startIndex + 3 &&
            int.TryParse(parts[startIndex + 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAmmo))
            ammo = parsedAmmo;
    }

    private static void ParseAttackPayload(
        string payload,
        out int? parsedId,
        out string kind,
        out int slot,
        out int permanentId,
        out int? ammo,
        out RemoteAttackAction action,
        out ShotVisual shot)
    {
        ParseWeaponPayload(payload, out parsedId, out kind, out slot, out permanentId, out ammo);
        action = RemoteAttackAction.Attack;
        shot = ShotVisual.None;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            startIndex = 1;
        }

        var firstOptionalIndex = startIndex + 3;
        var actionIndex = -1;
        if (parts.Length > firstOptionalIndex)
        {
            if (int.TryParse(parts[firstOptionalIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                actionIndex = firstOptionalIndex + 1;
            else
                actionIndex = firstOptionalIndex;
        }

        if (actionIndex >= 0 && parts.Length > actionIndex)
        {
            action = ParseAttackActionToken(parts[actionIndex]);
            if (parts.Length == actionIndex + 2 && parts[actionIndex] == "ATK" &&
                parts[actionIndex + 1] is [>= '1' and <= '7'] flag)
                shot = ValidShot(kind, slot, action, (ShotVisual)(flag[0] - '0'));
        }
    }

    private static RemoteAttackAction ParseAttackActionToken(string? rawAction)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            return RemoteAttackAction.Attack;

        var action = rawAction.Trim();
        if (action.Equals("INT", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("INTERRUPT", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("I", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("1", StringComparison.OrdinalIgnoreCase))
        {
            return RemoteAttackAction.Interrupt;
        }

        return RemoteAttackAction.Attack;
    }

    private static bool TryParseHpPayload(string payload, out int id, out int life, out int maxLife,
        out int lif, out int bonusLife, out int recover)
    {
        id = life = maxLife = lif = bonusLife = recover = 0;
        var parts = payload.Split('|');
        return parts.Length == 6 &&
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out id) && CoopParty.IsPlayer(id) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out life) &&
            int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxLife) && maxLife > 0 &&
            int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out lif) &&
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out bonusLife) &&
            int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out recover);
    }

    private static void ParseCoopStatePayload(string payload, out string coopId, out bool hasContinueSave)
    {
        coopId = string.Empty;
        hasContinueSave = false;
        if (string.IsNullOrWhiteSpace(payload))
            return;

        var parts = payload.Split(new[] { '|' }, 2);
        coopId = SanitizeProtocolToken(parts[0], 128);
        if (parts.Length >= 2)
            hasContinueSave = string.Equals(parts[1], "1", StringComparison.Ordinal) ||
                              string.Equals(parts[1], "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// MOBREG payload: generation|netId,escapedType,x,y[,summonerId,flags,room];...
    /// </summary>
    private static bool TryParseMobRegistryPayload(string payload, out List<MobRegistryEntry> entries)
    {
        entries = new List<MobRegistryEntry>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var genSep = payload.IndexOf('|');
        if (genSep <= 0)
            return false;

        if (!int.TryParse(payload.AsSpan(0, genSep), NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
            return false;

        var table = payload[(genSep + 1)..];
        if (string.IsNullOrWhiteSpace(table))
            return true;

        int expected = 0;
        if (table.StartsWith('#'))
        {
            int end = table.IndexOf('|');
            if (end < 2 || generation <= 0 ||
                !int.TryParse(table.AsSpan(1, end - 1), NumberStyles.None, CultureInfo.InvariantCulture, out expected) ||
                expected is <= 0 or > PendingMobStateLimit) return false;
            table = table[(end + 1)..];
        }
        var chunks = table.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (expected > 0 && chunks.Length != expected) return false;
        var ids = expected > 0 ? new HashSet<int>(expected) : null;
        for (var i = 0; i < chunks.Length; i++)
        {
            var parts = chunks[i].Split(',');
            if (parts.Length < 4)
                continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var netId))
                continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
                continue;
            if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                continue;

            string type;
            try
            {
                type = Uri.UnescapeDataString(parts[1] ?? string.Empty);
            }
            catch
            {
                type = parts[1] ?? string.Empty;
            }

            var summonerId = 0;
            if (parts.Length > 4 &&
                (!int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out summonerId) ||
                 summonerId == netId))
                summonerId = 0;
            int flags = 0;
            if (parts.Length > 5 && (!int.TryParse(parts[5], NumberStyles.None,
                CultureInfo.InvariantCulture, out flags) || flags >> 2 > MobRegistryEntry.MaxCampCells ||
                (flags > 3 && (flags & 2) == 0))) continue;
            int room = 0;
            if (parts.Length > 6 && !int.TryParse(parts[6], NumberStyles.None,
                CultureInfo.InvariantCulture, out room)) continue;
            if (ids != null && (netId <= 0 || !ids.Add(netId) || string.IsNullOrWhiteSpace(type) ||
                !double.IsFinite(x) || !double.IsFinite(y) || parts.Length > 7)) return false;
            entries.Add(new MobRegistryEntry(netId, generation, type, x, y, summonerId,
                (flags & 1) != 0, (flags & 2) != 0, room, i == 0 ? expected : 0, flags >> 2));
        }

        return expected == 0 || entries.Count == expected;
    }

    private static List<MobStateSnapshot> ParseMobStatesPayload(string payload)
    {
        var states = new List<MobStateSnapshot>();
        if (string.IsNullOrWhiteSpace(payload))
            return states;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length != 13)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
                continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                continue;
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var life))
                continue;
            if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLife))
                continue;
            if (!int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
                continue;

            var animPayload = parts[7];
            var type = parts.Length > 8 ? parts[8] : string.Empty;
            var statePayload = parts.Length > 9 ? parts[9] : string.Empty;
            var time = parts.Length > 10 && double.TryParse(parts[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) ? pt : 0.0;
            var dx = parts.Length > 11 && double.TryParse(parts[11], NumberStyles.Float, CultureInfo.InvariantCulture, out var pdx) ? pdx : 0.0;
            var dy = parts.Length > 12 && double.TryParse(parts[12], NumberStyles.Float, CultureInfo.InvariantCulture, out var pdy) ? pdy : 0.0;

            if (index > 0 && generation > 0 && double.IsFinite(x) && double.IsFinite(y) &&
                double.IsFinite(time) && double.IsFinite(dx) && double.IsFinite(dy))
                states.Add(new MobStateSnapshot(index, x, y, dir, life, maxLife, animPayload, type, statePayload, generation, time, dx, dy));
        }

        return states;
    }

    private static List<MobMoveSnapshot> ParseMobMovesPayload(string payload)
    {
        var moves = new List<MobMoveSnapshot>();
        if (string.IsNullOrWhiteSpace(payload))
            return moves;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length != 9 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) || index <= 0 ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) || !double.IsFinite(x) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) || !double.IsFinite(y) ||
                !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir) ||
                !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation) || generation <= 0 ||
                !double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) || !double.IsFinite(time) || time < 0 ||
                !double.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var dx) || !double.IsFinite(dx) ||
                !double.TryParse(parts[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var dy) || !double.IsFinite(dy))
                continue;

            var animPayload = parts[5];

            moves.Add(new MobMoveSnapshot(index, x, y, dir, animPayload, generation, time, dx, dy));
        }

        return moves;
    }

    private static bool TryParseMobHitPayload(string payload, int? senderId, bool forceSenderId, out MobHit hit)
    {
        hit = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp))
            return false;
        if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var generation = 0;
        var typeIndex = 5;
        if (parts.Length > 5 &&
            int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGeneration))
        {
            generation = parsedGeneration;
            typeIndex = 6;
        }

        var type = parts.Length > typeIndex ? parts[typeIndex] : string.Empty;
        hit = new MobHit(parsedUserId, mobIndex, hp, x, y, type, generation);
        return true;
    }

    private static bool TryParseMobDiePayload(string payload, int? senderId, bool forceSenderId, out MobDie die)
    {
        die = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var generation = 0;
        if (parts.Length > 4)
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        var type = string.Empty;
        if (parts.Length > 5 && !string.IsNullOrWhiteSpace(parts[5]))
        {
            try
            {
                type = Encoding.UTF8.GetString(Convert.FromBase64String(parts[5]));
            }
            catch
            {
                type = string.Empty;
            }
        }

        if (parts.Length == 8 && parts[6] == "by" && generation > 0 && mobIndex > 0 &&
            int.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out var killer) &&
            CoopParty.IsPlayer(killer))
        {
            die = new MobDie(parsedUserId, mobIndex, x, y, generation, type, killerSeat: killer);
            return true;
        }
        if (parts.Length == 9 && parts[6] == "kill" && generation > 0 && mobIndex > 0 &&
            int.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out var seat) &&
            CoopParty.IsGuest(seat) &&
            int.TryParse(parts[8], NumberStyles.None, CultureInfo.InvariantCulture, out var strike) && strike > 0)
        {
            die = new MobDie(parsedUserId, mobIndex, x, y, generation, type, killerSeat: seat, weaponStrike: strike);
            return true;
        }
        if (parts.Length > 6 && (parts.Length > 8 || parts[6] != "remove")) return false;
        int promotedTo = 0;
        if (parts.Length == 8 && (!int.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out promotedTo)
            || promotedTo <= 0 || promotedTo == mobIndex || generation <= 0)) return false;
        die = new MobDie(parsedUserId, mobIndex, x, y, generation, type, parts.Length >= 7, promotedTo);
        return true;
    }

    private static bool TryParseMobAttackPayload(string payload, out MobAttack attack)
    {
        attack = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split(',');
        if (parts.Length < 7)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;

        string skillId;
        try
        {
            skillId = Uri.UnescapeDataString(parts[1]);
        }
        catch
        {
            skillId = parts[1];
        }

        if (string.IsNullOrWhiteSpace(skillId))
            return false;

        var requiresTargetInArea = parts[2] == "1";
        var hasData = parts[3] == "1";

        int? data = null;
        if (hasData)
        {
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedData))
                return false;
            data = parsedData;
        }

        if (!double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var targetUserId = 0;
        if (parts.Length > 7)
            int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetUserId);

        var dir = 0;
        if (parts.Length > 8)
            int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out dir);

        var generation = 0;
        if (parts.Length > 9)
            int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        attack = new MobAttack(mobIndex, skillId, requiresTargetInArea, data, x, y, targetUserId, dir, generation: generation);
        return true;
    }

    /// <summary>Parse attack event: attack|skillId|blockSec|forcedDirSec|reqTarget|data|targetUid|dir[|attackSeq] (8-9 parts)</summary>
    private static bool TryParseMobAttackEvent(string ev, int index, double x, double y, int dir, string type, int generation, out MobAttack attack)
    {
        attack = default;
        if (string.IsNullOrEmpty(ev) || !ev.StartsWith("attack|", StringComparison.Ordinal))
            return false;

        var parts = ev.Split('|');
        if (parts.Length < 8)
            return false;

        string skillId;
        try
        {
            skillId = Uri.UnescapeDataString(parts[1]);
        }
        catch
        {
            skillId = parts[1];
        }

        if (string.IsNullOrWhiteSpace(skillId))
            return false;

        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var blockSec))
            blockSec = 0;
        if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var forcedDirSec))
            forcedDirSec = 0;
        var requiresTargetInArea = parts[4] == "1";
        var dataVal = 0;
        int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out dataVal);
        int? data = dataVal != 0 ? dataVal : null;
        var targetUserId = 0;
        int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetUserId);
        var attackDir = 0;
        if (parts.Length > 7)
            int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out attackDir);

        // Phase 3 (optional): per-boss monotonic attack sequence for deterministic replay/reorder drop.
        var attackSeq = 0;
        if (parts.Length > 8)
            int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out attackSeq);

        attack = new MobAttack(index, skillId, requiresTargetInArea, data, x, y, targetUserId, attackDir != 0 ? attackDir : dir, blockSec, forcedDirSec, type ?? string.Empty, generation, attackSeq);
        return true;
    }

    /// <summary>Parse HP snapshots, shield wear and individual guest strikes.</summary>
    private static bool TryParseMobHitEvent(string ev, int index, double x, double y, int userId, string? mobType, int generation, out MobHit hit)
    {
        hit = default;
        if (string.IsNullOrEmpty(ev) || !ev.StartsWith("hit|", StringComparison.Ordinal))
            return false;

        var parts = ev.Split('|');
        if (parts.Length < 2)
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var life))
            return false;

        if (parts.Length >= 3 && parts[2].StartsWith('m'))
        {
            if (parts.Length != 3 ||
                !int.TryParse(parts[2].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var max) ||
                max <= 0 || life < 0 || life > max) return false;
            hit = new MobHit(userId, index, life, x, y, mobType ?? string.Empty, generation)
                { HostMaxLife = max };
            return true;
        }

        var damageHint = 0.0;
        if (parts.Length > 2)
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out damageHint);

        int room = 0;
        if (parts.Length > 3 && !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out room))
            return false;
        // An optional movement tail belongs to this one reliable strike.
        // It may accompany either a rolled source or a damage-only fallback.
        bool hasPush = parts.Length is 9 or 14;
        int fields = hasPush ? parts.Length - 4 : parts.Length;
        if (fields > 5 && fields != 10) return false;
        bool guardOnly = false;
        var perks = ExecutionPerks.None;
        var onDeath = DeathControl.None;
        int indirectStrike = 0;
        HitSource source = default;
        if (parts.Length >= 5)
        {
            if (!double.IsFinite(damageHint) || damageHint <= 0) return false;
            if (parts[4].StartsWith('k'))
            {
                int end = parts[4].IndexOf('.');
                if (mobType is not ("SoreLooser" or "SoreLooser|SoreLooser") || end < 2 ||
                    !int.TryParse(parts[4].AsSpan(1, end - 1), NumberStyles.None, CultureInfo.InvariantCulture,
                        out indirectStrike) || indirectStrike <= 0) return false;
                parts[4] = parts[4][(end + 1)..];
            }
            if (parts[4].StartsWith('a'))
            {
                if (parts[4].Length < 3 || !byte.TryParse(parts[4].AsSpan(1, 1),
                        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var mask) || mask == 0)
                    return false;
                onDeath = (DeathControl)mask;
                parts[4] = parts[4][2..];
            }
            switch (parts[4])
            {
                case "guard" when parts.Length == 5 && onDeath == DeathControl.None: guardOnly = true; break;
                case "strike" when fields == 10 || hasPush || onDeath != DeathControl.None || indirectStrike > 0: break;
                case { Length: 2 or 3 } tag when tag[0] == 'p':
                    if (!byte.TryParse(tag.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ||
                        flags is 0 or > 19) return false;
                    perks = (ExecutionPerks)flags;
                    // The whip flag can accompany the two execution perks, never Collector flags.
                    if ((perks & ExecutionPerks.VampireKiller) != 0 && !IsDookuBeastType(mobType)) return false;
                    if ((perks & (ExecutionPerks.CollectorDirect | ExecutionPerks.CollectorBuff)) == ExecutionPerks.CollectorBuff)
                        return false;
                    break;
                default: return false;
            }
        }
        if (fields == 10)
        {
            var culture = CultureInfo.InvariantCulture;
            QueenSource queenAttack = default;
            if (parts[6].StartsWith('q'))
            {
                if (parts[6].Length < 3 || parts[6][1] is < '1' or > '6' || parts[6][2] == 'x') return false;
                queenAttack = (QueenSource)(parts[6][1] - '0');
                parts[6] = parts[6][2..];
            }
            if (!ElementalHit.TryRead(ref parts[6], out var element)) return false;
            int weaponStrike = 0;
            int marker = parts[6].AsSpan().IndexOfAny('k', 'b');
            bool batStun = marker >= 0 && parts[6][marker] == 'b';
            if (marker >= 0)
            {
                if (marker is not (1 or 2) || parts[6][0] == 'x' ||
                    !int.TryParse(parts[6].AsSpan(marker + 1), NumberStyles.None, culture, out weaponStrike) ||
                    weaponStrike <= 0) return false;
                parts[6] = parts[6][..marker];
            }
            if (!TryReadScissorOrigin(ref parts[6], out int scissorSwing)) return false;
            if (!int.TryParse(parts[5], NumberStyles.None, culture, out var tier) ||
                parts[6] is not ("0" or "1" or "x" or "d0" or "d1") ||
                !double.TryParse(parts[7], NumberStyles.Float, culture, out var bonus) ||
                !double.TryParse(parts[8], NumberStyles.Float, culture, out var extra) ||
                !double.TryParse(parts[9], NumberStyles.Float, culture, out var add)) return false;
            source = new(tier, parts[6] is "1" or "d1" or "x", bonus, extra, add,
                ExtraDamage: parts[6] == "x", Direct: parts[6] is "d0" or "d1", ScissorSwing: scissorSwing)
                { WeaponStrike = weaponStrike, BatStun = batStun, Element = element, QueenAttack = queenAttack };
            if (!source.Valid) return false;
        }
        if (hasPush)
        {
            if (guardOnly || source.ExtraDamage || source.ScissorSwing != 0 ||
                !WeaponPush.TryRead(parts, fields, out var push))
                return false;
            source = source with { Push = push };
        }
        if (source.ExtraDamage && onDeath != DeathControl.None) return false;
        if (indirectStrike > 0)
        {
            if (guardOnly || source.WeaponStrike != 0 || source.Valid && source.ScissorSwing == 0)
                return false;
            source = source with { WeaponStrike = indirectStrike };
        }
        hit = new MobHit(userId, index, life, x, y, mobType ?? string.Empty, generation, damageHint, room)
            { GuardOnly = guardOnly, Perks = perks, Source = source with { OnDeath = onDeath } };
        return true;
    }

    /// <summary>Parse MOBEVENT payload. Format: idx,x,y,dir[,type]§event1§event2;idx2,x2,y2,dir2[,type2]§event1. Events use § separator (they contain |).</summary>
    private static List<MobEventUpdate> ParseMobEventsPayload(string payload)
    {
        const char EventSep = '\u00A7';
        var result = new List<MobEventUpdate>();
        if (string.IsNullOrWhiteSpace(payload))
            return result;

        var mobEntries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in mobEntries)
        {
            var sepIndex = entry.IndexOf(EventSep);
            var basePart = sepIndex >= 0 ? entry[..sepIndex] : entry;
            var eventsPart = sepIndex >= 0 && sepIndex + 1 < entry.Length ? entry[(sepIndex + 1)..] : string.Empty;

            var baseParts = basePart.Split(',');
            if (baseParts.Length < 4)
                continue;

            if (!int.TryParse(baseParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!double.TryParse(baseParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
                continue;
            if (!double.TryParse(baseParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                continue;
            if (!int.TryParse(baseParts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;

            var generation = 0;
            var typeStart = 4;
            if (baseParts.Length >= 5 &&
                int.TryParse(baseParts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGeneration))
            {
                generation = parsedGeneration;
                typeStart = 5;
            }

            var type = baseParts.Length > typeStart ? string.Join(",", baseParts.Skip(typeStart)) : string.Empty;

            var events = new List<string>();
            foreach (var ev in eventsPart.Split(EventSep, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrEmpty(ev))
                    events.Add(ev);
            }

            result.Add(new MobEventUpdate(index, x, y, dir, events, type, generation));
        }

        return result;
    }

    private static bool TryParseMobDrawPayload(string payload, int? senderId, bool forceSenderId, out List<MobDraw> draws)
    {
        draws = new List<MobDraw>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length == 0)
            entries = new[] { payload };

        for (int i = 0; i < entries.Length; i++)
        {
            if (!TryParseSingleMobDrawPayload(entries[i], senderId, forceSenderId, out var draw))
                continue;

            draws.Add(draw);
        }

        return draws.Count > 0;
    }

    private static bool TryParseSingleMobDrawPayload(string payload, int? senderId, bool forceSenderId, out MobDraw draw)
    {
        draw = default;
        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!TryParseBool(parts[2], out var isOutOfGame))
            return false;
        if (!TryParseBool(parts[3], out var isOnScreen))
            return false;

        var generation = 0;
        if (parts.Length > 4)
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        draw = new MobDraw(parsedUserId, mobIndex, isOutOfGame, isOnScreen, generation);
        return true;
    }

    private bool TryReadAttempt(string line, int start, out string payload)
    {
        payload = string.Empty;
        var end = line.IndexOf('|', start);
        if (end <= start || !int.TryParse(line.AsSpan(start, end - start), NumberStyles.None,
                CultureInfo.InvariantCulture, out var attempt) || attempt != Attempt)
            return false;
        payload = line[(end + 1)..];
        return true;
    }

    private static bool TryParseExitCommitPayload(string payload, out ExitTransitionCommit commit)
    {
        commit = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length is not (6 or 7) || !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var room))
            return false;

        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) || sequence <= 0)
            return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCx))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCy))
            return false;

        // payload = sequence | doorCx | doorCy | fromLevelId | destinationLevelId | room [| bankReplacedLevel]
        var fromLevelId = ClampProtocolText(parts[3], MaxIdentityFieldChars);
        var destLevelId = ClampProtocolText(parts[4], MaxIdentityFieldChars);

        var bank = parts.Length == 7 ? parts[6] : "";
        if (parts.Length == 7 && (destLevelId != "Bank" || bank.Length is 0 or > MaxIdentityFieldChars ||
            bank.Any(c => c != '_' && !char.IsAsciiLetterOrDigit(c)))) return false;
        commit = new ExitTransitionCommit(sequence, doorCx, doorCy, fromLevelId, destLevelId, room, bank);
        return true;
    }

    private static bool TryParseExitReadyPayload(string payload, int? senderId, bool forceSenderId, out ExitReadyState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length != 10 || !int.TryParse(parts[9], NumberStyles.None, CultureInfo.InvariantCulture, out var room)
            || !long.TryParse(parts[8], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            || sequence <= 0 || parts[7].Length > MaxIdentityFieldChars)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;
        if (!CoopParty.IsPlayer(parsedUserId))
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCx))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCy))
            return false;
        if (!TryParseBool(parts[3], out var pressed))
            return false;
        if (!TryParseBool(parts[4], out var insideCircle))
            return false;
        if (!TryParseBool(parts[5], out var isOutOfGame))
            return false;
        if (!TryParseBool(parts[6], out var isOnScreen))
            return false;

        state = new ExitReadyState(parsedUserId, doorCx, doorCy, pressed, insideCircle, isOutOfGame, isOnScreen, parts[7], sequence, room);
        return true;
    }

    private static bool TryParsePlayerDownPayload(string payload, int? senderId, bool forceSenderId, out PlayerDownState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int parsedUserId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;
        if (!CoopParty.IsPlayer(parsedUserId))
            return false;

        if (!TryParseBool(parts[1], out var isDowned))
            return false;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) || !double.IsFinite(x))
            return false;
        if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) || !double.IsFinite(y))
            return false;

        var levelId = parts[4] ?? string.Empty;
        levelId = levelId.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        if (levelId.Length == 0)
            levelId = string.Empty;

        var hasHeadPosition = false;
        var headX = 0d;
        var headY = 0d;
        var hasHeadAnim = false;
        string? headAnim = null;
        if (parts.Length < 6 || !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bodyRoom) ||
            bodyRoom < -1) return false;

        if (isDowned && parts.Length >= 8 &&
            double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedHeadX) &&
            double.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedHeadY) &&
            double.IsFinite(parsedHeadX) && double.IsFinite(parsedHeadY))
        {
            hasHeadPosition = true;
            headX = parsedHeadX;
            headY = parsedHeadY;

            if (parts.Length >= 9)
            {
                var parsedAnim = (parts[8] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(parsedAnim))
                {
                    hasHeadAnim = true;
                    headAnim = parsedAnim;
                }
            }
        }

        int revivedBy = 0;
        if (!isDowned && parts.Length == 7)
            int.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out revivedBy);
        state = new PlayerDownState(parsedUserId, isDowned, x, y, levelId, hasHeadPosition, headX, headY, hasHeadAnim, headAnim, revivedBy, bodyRoom);
        return true;
    }

    private static bool TryParsePlayerRevivePayload(string payload, int? senderId, bool forceSenderId, out PlayerReviveRequest request)
    {
        request = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        int reviverId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out reviverId))
            reviverId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            reviverId = senderId.Value;
        if (!CoopParty.IsPlayer(reviverId))
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetId))
            return false;
        if (!CoopParty.IsPlayer(targetId) || targetId == reviverId)
            return false;

        request = new PlayerReviveRequest(reviverId, targetId);
        return true;
    }

    private static bool TryParseInterDoorPayload(string payload, int? senderId, bool forceSenderId, out InterDoorEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int userId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var action = (parts[3] ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(action))
            return false;

        if (!TryParseBool(parts[4], out var broken))
            return false;

        var levelId = parts.Length >= 6
            ? (parts[5] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        ev = new InterDoorEvent(userId, x, y, action, broken, levelId);
        return true;
    }

    private static bool TryParseInterPressurePlatePayload(
        string payload,
        int? senderId,
        bool forceSenderId,
        out InterPressurePlateEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        // Backwards compatibility: old packets were simply X|Y.
        if (parts.Length == 2)
        {
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var legacyX) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var legacyY))
            {
                return false;
            }

            ev = new InterPressurePlateEvent(senderId ?? 0, legacyX, legacyY, 0, string.Empty);
            return true;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
        {
            return false;
        }

        long sequence = 0;
        if (parts.Length >= 4)
            long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence);

        var levelId = parts.Length >= 5
            ? (parts[4] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        ev = new InterPressurePlateEvent(userId, x, y, sequence, levelId);
        return true;
    }

    private static bool TryParseInterTreasureChestPayload(string payload, out InterTreasureChestEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterTreasureChestEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseInterVineLadderPayload(string payload, out InterVineLadderEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterVineLadderEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseInterTeleportPayload(string payload, out InterTeleportEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterTeleportEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseBossHeroTeleportPayload(string payload, int? senderId, bool forceSenderId, out BossHeroTeleportEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int userId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;
        if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
            return false;

        ev = new BossHeroTeleportEvent(userId, x, y, dir);
        return true;
    }

    private static bool TryParseInterBreakableGroundPayload(string payload, int? sender, out InterBreakableGroundEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length is not (3 or 4 or 6) || string.IsNullOrWhiteSpace(parts[2]))
            return false;

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var y))
            return false;

        byte kind = 0;
        if (parts.Length >= 4 &&
            (!byte.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out kind) ||
             kind > (byte)BreakableKind.SecretFloor))
            return false;
        int user = 0, hits = 0;
        if (parts.Length == 6)
        {
            if (kind != (byte)BreakableKind.SecretWall ||
                !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out user) ||
                !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out hits) || hits <= 0)
                return false;
            user = sender ?? user;
            if (!CoopParty.IsPlayer(user)) return false;
        }
        ev = new InterBreakableGroundEvent(x, y, parts[2], (BreakableKind)kind, user, hits);
        return true;
    }

    private static bool TryParseInterPortalPayload(string payload, out InterPortalEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 3)
            return false;

        var action = parts[0]?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(action) || (action != "show" && action != "close"))
            return false;

        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        var levelId = parts.Length >= 4 ? (parts[3] ?? string.Empty) : string.Empty;
        ev = new InterPortalEvent(x, y, action, levelId);
        return true;
    }

    private static bool TryParseInterBossRuneUpdateCellsPayload(string payload, out InterBossRuneUpdateCellsEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 3)
            return false;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var addInt))
            return false;

        var levelId = parts.Length >= 4 ? (parts[3] ?? string.Empty) : string.Empty;
        ev = new InterBossRuneUpdateCellsEvent(x, y, addInt != 0, levelId);
        return true;
    }

    private bool TryParsePositionLine(string line, out int remoteId, out double x, out double y, out int dir,
        out string levelId, out long sequence, out int room, out int ridingShaft, out HomunculusPose? head)
    {
        head = null;
        remoteId = dir = room = ridingShaft = 0;
        x = y = 0;
        sequence = 0;
        levelId = string.Empty;
        var parts = line.Split('|');
        if (parts.Length is not (9 or 10) ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out remoteId) || !CoopParty.IsPlayer(remoteId) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out x) || !double.IsFinite(x) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out y) || !double.IsFinite(y) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out dir) ||
            string.IsNullOrWhiteSpace(parts[4]) || parts[4].Length > MaxIdentityFieldChars ||
            !long.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) || sequence <= 0 ||
            !int.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out room) ||
            !int.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out ridingShaft) ||
            !int.TryParse(parts[8], NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) || attempt != Attempt ||
            (parts.Length == 10 && !HomunculusPose.TryParse(parts[9], out head)))
            return false;
        dir = Math.Sign(dir);
        levelId = parts[4];
        return true;
    }

    private static bool TryParseBool(string text, out bool value)
    {
        if (string.Equals(text, "1", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }
        if (string.Equals(text, "0", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }
}

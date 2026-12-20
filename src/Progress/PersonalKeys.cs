using System.Globalization;

namespace SeamlessCoop;

// All w: entries are local to one slot. ProgressRules.Shared rejects this
// whole namespace on both send and receive, including for a listen server.
internal static class PersonalKeys
{
    internal static readonly string[] Forge = ["", "w:forge.1", "w:forge.2", "w:forge.3"];
    internal static int ForgeTier(string key) => key switch
    {
        "w:forge.1" => 1, "w:forge.2" => 2, "w:forge.3" => 3, _ => 0
    };

    internal static int RestoreForge(int current, int saved, int fullCost) =>
        Math.Max(current, Math.Min(saved, fullCost));

    internal static readonly string[] FirstEncounters =
    [
        "BankUnlockPopUp", "BRUnlockPopUp", "BankAtmFirstTimeInteract", "BankFirstTimeGoldenSkin",
        "cursedLevelDoorSurprise", "purpleElevatorFirstStop", "hasMetCastleScreamer"
    ];
    internal static readonly string[] Pending = ["richterCastleTpSword", "1BCPopUp"];

    internal static bool IsRecord(string key) => key.StartsWith("w:", StringComparison.Ordinal) &&
        key.Contains('.') && ForgeTier(key) == 0 && !key.StartsWith("w:event.", StringComparison.Ordinal) &&
        !key.StartsWith("w:pending.", StringComparison.Ordinal);

    private static bool Id(ReadOnlySpan<char> value) => !value.IsEmpty &&
        value.IndexOfAnyExcept("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_-.") < 0;

    internal static bool Valid(string key, int value)
    {
        if (value <= 0 || value == int.MaxValue) return false;
        if (ForgeTier(key) != 0) return value <= 65535;
        int dot = key.IndexOf('.');
        if (dot < 3) return false;
        var id = key.AsSpan(dot + 1);
        switch (key.AsSpan(2, dot - 2))
        {
            case "event": return FirstEncounters.Contains(id.ToString()) && (value == 1 || id is "hasMetCastleScreamer");
            case "pending": return value <= 2 && Pending.Contains(id.ToString());
            case "level": case "kill": case "elite": case "slain": return Id(id);
            case "lore": case "tutorial": return value == 1 && Id(id);
            case "path":
                var sep = id.IndexOf('>');
                return value == 1 && sep > 0 && Id(id[..sep]) && Id(id[(sep + 1)..]);
            case "rush":
                int split = id.IndexOf('.');
                return value == 1 && split > 0 &&
                    id[..split] is "mode" or "basement" or "cap" or "pant" or "skirt" or "skull" or "top" or "weapon" or "material" &&
                    byte.TryParse(id[(split + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _);
            case "stat":
                return id is "greaterQuantityGold" or "greaterQuantityCell" or "teleportation" or
                    "goldEarned" or "goldSpent" or "cellsEarned" or "cellsSpent" or "cellsLost" or
                    "healUsed" or "curseSurvived" or "weaponBlueprintBring" or "activeBlueprintBring" or
                    "perksBlueprintBring" or "normalChestOpened" or "cursedChestOpened" or "secretPortalOpened" or
                    "challengeSucceded" or "challengeFailed" or "perfectKillsChallSucceeded" or "perfectKillsChallFailed" or
                    "timedDoorChallSucceeded" or "timedDoorChallFailed" or "deathByTrap" or "deathByTrapCL" or
                    "deathByFatalFall" or "deathByInfection" or "deathBySuicide";
            default: return false;
        }
    }
}

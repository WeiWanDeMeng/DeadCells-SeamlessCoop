using dc.en;
using dc.tool;
using dc.tool.atk;
using ModCore.Utilities;
using Perks = NetNode.ExecutionPerks;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string MercyId = "P_Execute_LowHealth";
    private const string AssassinId = "ASP_Assassin";

    // Capture at impact. A queued or unbound hit can arrive after the
    // attacker has changed equipment, moved rooms or stopped attacking.
    private static Perks ReadExecutionPerks()
    {
        var inventory = dc.pr.Game.Class.ME?.hero?.inventory;
        if (inventory == null) return Perks.None;
        return (inventory.hasItem(MercyId.AsHaxeString()) ? Perks.NoMercy : Perks.None) |
               (inventory.hasItem(AssassinId.AsHaxeString()) ? Perks.Assassin : Perks.None);
    }

    [ThreadStatic] private static (Mob? Target, AttackData? Attack, Perks Perks, NetNode.HitSource Source, int AttackerId) _guestImpact;
    [ThreadStatic] private static Perks? _executionQuery;

    private static void ResolveGuestImpact(AttackData attack, Mob mob, Perks perks, NetNode.HitSource source, int attackerId)
    {
        var previous = _guestImpact;
        _guestImpact = (mob, attack, perks, source, attackerId);
        try { AttackUtils.Class.hit(attack, mob); }
        finally { _guestImpact = previous; }
    }

    private static void InstallExecutionHooks()
    {
        InstallScissorHooks();
        InstallWeaponKillHooks();
        InstallHitSourceHooks();
        // Native checkForExecute always reads Game.ME.hero.inventory. Scope
        // the two answers to the exact replay, including an unequipped guest.
        // Preserve native boss tags, Collector restrictions and death scripts.
        Hook_Mob.checkForExecute += (orig, target, attack) =>
        {
            var previous = _executionQuery;
            var impact = _guestImpact;
            _executionQuery = WorldSync.SameRuntimeObject(impact.Target, target) &&
                              WorldSync.SameRuntimeObject(impact.Attack, attack) ? impact.Perks : null;
            try { orig(target, attack); }
            finally { _executionQuery = previous; }
        };
        Hook_Inventory.hasItem += (orig, inventory, key) =>
        {
            if (_executionQuery is { } perks &&
                WorldSync.SameRuntimeObject(inventory, dc.pr.Game.Class.ME?.hero?.inventory))
            {
                if (key?.ToString() == MercyId) return (perks & Perks.NoMercy) != 0;
                if (key?.ToString() == AssassinId) return (perks & Perks.Assassin) != 0;
            }
            return orig(inventory, key!);
        };
    }
}

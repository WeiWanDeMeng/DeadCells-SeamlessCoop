using dc;
using dc.en;
using dc.tool;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Only scoped to the original Mob.onDie. Scripts may chain a second
    // death, so each invocation saves and restores its caller's credit.
    [ThreadStatic] private static DeathCredit _deathCredit;

    private static void InstallRoomDeathHooks()
    {
        // Keep the original level's loot, remaining-enemy count, elite doors
        // and death scripts. A later visitor did not earn a personal kill.
        Hook_UserStats.mobKilled += (orig, stats, kind, elite) =>
        {
            if (_deathCredit != DeathCredit.WorldOnly) orig(stats, kind, elite);
        };
        Hook_Mob.notifyHeroOfDeath += (orig, mob) =>
        {
            if (_deathCredit != DeathCredit.WorldOnly) orig(mob);
        };
        Hook_Hero.reduceCurse += (orig, hero, amount) =>
        {
            if (_deathCredit == DeathCredit.Personal) orig(hero, amount);
        };
        Hook_Mob.reduceHeroInfection += (orig, mob) =>
        {
            if (_deathCredit != DeathCredit.WorldOnly) orig(mob);
        };
        Hook_Hero.reduceDarkness += (orig, hero, amount) =>
        {
            if (_deathCredit != DeathCredit.WorldOnly) orig(hero, amount);
        };

        // These branches of Mob.onDie consult game.hero directly, bypassing
        // notifyHeroOfDeath even if the host is simulating another room.
        Hook_Inventory.hasItem += (orig, inventory, key) =>
        {
            if (_deathCredit == DeathCredit.WorldOnly && key?.ToString() is
                "P_U28_PerkGoldSpeed" or "P_DeathShield" or "P_HealOnKill" or
                "P_CDR_Kill" or "P_CDR_Distance" or "ASP_Grenadier" or "P_DeathBomb")
                return false;
            return orig(inventory, key!);
        };
        Hook_Inventory.countItemKind += (orig, inventory, key) =>
            _deathCredit == DeathCredit.WorldOnly && key?.ToString() == "P_InvisibilityOnKill"
                ? 0 : orig(inventory, key!);
        Hook_Entity.hasReceivedAffix += (orig, entity, key) =>
            _deathCredit == DeathCredit.WorldOnly && key?.ToString() is "RunSpeedOnKill" or "GlobalShieldOnKill"
                ? false : orig(entity, key!);
    }
}

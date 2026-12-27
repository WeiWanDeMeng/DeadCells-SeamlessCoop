using dc;
using dc.en;
using dc.en.mob;
using dc.tool;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Only scoped to the original Mob.onDie. Scripts may chain a second
    // death, so each invocation saves and restores its caller's credit.
    [ThreadStatic] private static DeathCredit _deathCredit;
    [ThreadStatic] private static Mob? _hostPlayerImpact;
    [ThreadStatic] private static bool _otherPlayersKill;
    [ThreadStatic] private static (Mob? Mob, bool Paid) _heroNotification;
    [ThreadStatic] private static bool _deferSoreCurse;

    private static void InstallRoomDeathHooks()
    {
        // SoreLooser curses game.hero before onDie. Keep native death
        // prevention and effects, but leave the penalty to the actual killer.
        Hook_SoreLooser.tryToPreventDeath += (orig, mob, attack, life) =>
        {
            bool previous = _deferSoreCurse;
            _deferSoreCurse = WorldSession is { IsHost: false } && IsSyncMob(mob) ||
                WorldSync.SameRuntimeObject(_guestImpact.Target, mob);
            try { return orig(mob, attack, life); }
            finally { _deferSoreCurse = previous; }
        };
        Hook_Hero.curse += (orig, hero, amount, reason, silent, weapon) =>
        {
            if (!_deferSoreCurse || amount != 3) orig(hero, amount, reason, silent, weapon);
        };
        // Keep the original level's loot, remaining-enemy count, elite doors
        // and death scripts. A later visitor did not earn a personal kill.
        Hook_UserStats.mobKilled += (orig, stats, kind, elite) =>
        {
            if (_deathCredit != DeathCredit.WorldOnly) orig(stats, kind, elite);
        };
        Hook_Mob.notifyHeroOfDeath += (orig, mob) =>
        {
            if (_deathCredit == DeathCredit.WorldOnly) return;
            var previous = _heroNotification;
            _heroNotification = (mob, false);
            try { orig(mob); }
            finally { _heroNotification = previous; }
        };
        Hook_Hero.onMobDeath += (orig, hero, mob) =>
        {
            // Vanilla notifies every live Hero in the level, but all those
            // entries increment the same GameData.killCount. Credit the
            // local hero once. Explicit bonus addKillCount(null) calls from
            // legendary scissors are deliberately outside this path.
            if (WorldSession is { HasRemote: true } && WorldSync.me is { } local &&
                WorldSync.SameRuntimeObject(mob, _heroNotification.Mob))
            {
                if (_heroNotification.Paid || !WorldSync.SameRuntimeObject(hero, local)) return;
                _heroNotification.Paid = true;
            }
            orig(hero, mob);
        };
        Hook_Hero.reduceCurse += (orig, hero, amount) =>
        {
            if (_deathCredit == DeathCredit.Personal) orig(hero, amount);
        };
        Hook_Hero.endCurse += (orig, hero) =>
        {
            if (WorldSync.SameRuntimeObject(hero, WorldSync.me))
            {
                lock (Sync)
                    DeathObservation.EndCurse(s_pendingReplicaDeaths, UnboundDeathObservations);
            }
            orig(hero);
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
            // Local hit timers and lastAtkData can describe a losing hit made
            // after another player had already killed this mob on the host.
            if (_otherPlayersKill && key?.ToString() is
                "P_DeathShield" or "P_CDR_Kill" or "P_CDR_Distance" or "P_DeathBomb")
                return false;
            if (_deathCredit == DeathCredit.WorldOnly && key?.ToString() is
                "P_U28_PerkGoldSpeed" or "P_DeathShield" or "P_HealOnKill" or
                "P_CDR_Kill" or "P_CDR_Distance" or "ASP_Grenadier" or "P_DeathBomb")
                return false;
            return orig(inventory, key!);
        };
        Hook_Inventory.countItemKind += (orig, inventory, key) =>
            (_deathCredit == DeathCredit.WorldOnly || _otherPlayersKill) && key?.ToString() == "P_InvisibilityOnKill"
                ? 0 : orig(inventory, key!);
        Hook_Entity.hasReceivedAffix += (orig, entity, key) =>
        {
            // The host has already selected the victims of the aura. A
            // replica may finish dying after the first timer arrives or
            // even on a later visit. Do not root or freeze new targets,
            // restart the timer or add another stack of slow here.
            if (entity is Mob mob && IsClientDeathOwner(mob) &&
                key?.ToString() is "DeathRoot" or "DeathFreeze" or "HeavyDeathThaw") return false;
            if (_deathCredit == DeathCredit.WorldOnly &&
                key?.ToString() is "RunSpeedOnKill" or "GlobalShieldOnKill") return false;
            return orig(entity, key!);
        };
    }
}

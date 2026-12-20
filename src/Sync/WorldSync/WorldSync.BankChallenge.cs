using dc.en;
using ModCore.Utilities;

namespace SeamlessCoop;

public partial class WorldSync
{
    private static void InstallBankChallengeHooks()
    {
        // The challenge's traps call endChallenge directly. A spectator still
        // has positive HP, so the native death check can start a retry cinematic
        // and pull the hidden hero to the start while we hold the corpse in place.
        Hook_MIChallengeRoom.startChallenge += (orig, room) =>
        {
            if (!IsLocalPlayerDowned()) orig(room);
        };
        Hook_MIChallengeRoom.endChallenge += (orig, room, won) =>
        {
            if (!IsLocalPlayerDowned()) orig(room, won);
        };
    }

    private void LeaveBankChallenge(Hero hero)
    {
        var level = _bodyLevel ?? hero._level;
        if (level is not { destroyed: false } || level.map?.id?.ToString() != "Bank" ||
            level.entities is not { } actors) return;
        for (int i = 0; i < actors.length; i++)
        {
            if (actors.getDyn(i) is not MIChallengeRoom { destroyed: false, active: true } room ||
                !SameRuntimeObject(room.hero, hero)) continue;
            // Reproduce just the common cleanup at the end of endChallenge.
            // Its normal loss and win paths move the hero, replay a cutscene
            // or close the door. None of them belongs in an exit transaction.
            hero.setPauseInfection(false);
            room.unlockHeroInventory();
            room.active = false;
            return;
        }
    }

    private static void RepairBankChallengeLocks(Hero hero)
    {
        // The two lock lists and pauseInfection are serialized. A saved run
        // can already be past T_Bank and have no challenge entity to unlock it.
        // cancelSkillControlLock only clears a different timer.
        const string reason = "bankChallenge";
        static bool Contains(object? list)
        {
            if (list is not dc.hl.types.ArrayObj locks) return false;
            for (int i = 0; i < locks.length; i++)
                if (locks.getDyn(i)?.ToString() == reason) return true;
            return false;
        }
        if (hero.weaponsManager is not { weaponControlLocks: { } weapons } wm ||
            hero.activeSkillsManager is not { skillControlLocks: { } skills } sm ||
            dc.ui.HUD.Class.ME == null || !(Contains(weapons.get(0)) || Contains(weapons.get(1)) ||
            Contains(skills.get(0)) || Contains(skills.get(1)))) return;
        hero.setPauseInfection(false);
        // Both native helpers default to -1 (all slots) and reuse their
        // parameter as an iterator. Pass an independent value to each.
        int weaponSlot = -1, skillSlot = -1;
        wm.removeWeaponLock(reason.AsHaxeString(), ref weaponSlot);
        sm.removeSkillLock(reason.AsHaxeString(), ref skillSlot);
        hero.applyHudLockFade();
    }
}

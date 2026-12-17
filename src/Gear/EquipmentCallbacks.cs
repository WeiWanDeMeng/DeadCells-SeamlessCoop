using dc.en;
using dc.pow;
using dc.pr;
using dc.tool;
using dc.tool.hero;
using dc.tool.hero.activeSkills;
using dc.tool.weap;
using dc.ui;
using SeamlessCoop.Ghost;

namespace SeamlessCoop;

internal static class EquipmentCallbacks
{
    internal static void Install()
    {
        // The torch writes fire directly into the level after the weapon
        // callback, even on a miss. An old controller can outlive a swap.
        Hook_Burner.onExecute += (orig, weapon) =>
            IsHeld(weapon, allowBackpack: true) && weapon.owner._level?.viewport != null &&
            weapon.owner._level.fx != null && orig(weapon);

        // Flint and Hattori's Katana bind onExecute to a skill timer. The
        // inventory can change both before release and before the timer fires.
        Hook_BehemothHammer.onExecute += (orig, weapon) =>
            IsHeld(weapon) && HUD.Class.ME?.skillWeapons != null &&
            weapon.get_hudSkill() != null && orig(weapon);
        Hook_Katana.dynamicChargeExecute += (orig, weapon) =>
        {
            if (CanExecuteKatana(weapon)) orig(weapon);
        };
        Hook_Katana.onExecute += (orig, weapon) => CanExecuteKatana(weapon) && orig(weapon);
        Hook_Katana.fixedUpdate += (orig, weapon) =>
        {
            if (IsHeld(weapon, allowBackpack: true)) orig(weapon);
        };
        dc.Hook_Fx.katanaLine += DrawKatanaLine;

        // Both forms of Gold Digger call Inventory.replace from fixedUpdate.
        // A backpack item can also evolve and has no weapon icon.
        Hook_GoldDigger.fixedUpdate += (orig, weapon) =>
        {
            if (IsHeld(weapon, allowBackpack: true) && HUD.Class.ME?.skillWeapons != null)
                orig(weapon);
        };
        Hook_GoldDigger.onExecute += (orig, weapon) =>
            IsHeld(weapon, allowBackpack: true) && weapon.owner._level?.viewport != null && orig(weapon);

        // onActiveSkill starts the cooldown before dispatching useSkillItem.
        // Check again at dispatch, where a stale request still has its old item.
        Hook_HeroActiveSkillsManager.onActiveSkill += (orig, manager, slot, charge) =>
        {
            var inventory = manager.hero?.inventory;
            var item = inventory != null && (uint)slot < (uint)inventory.nbActives
                ? inventory.getActiveOn(slot) : null;
            if (CanUseSkill(manager, slot, item))
                orig(manager, slot, charge);
        };
        Hook_BeheadedActiveSkillsManager.useSkillItem += (orig, manager, slot, item) =>
        {
            if (CanUseSkill(manager, slot, item)) orig(manager, slot, item);
        };
        // endDash restores movement before calling onEnd. The latter still
        // reads the hero's sprite and cooldowns after Power.onEnd returns,
        // even if the hero has been disposed during the hit.
        Hook_Dash.onEnd += (orig, dash) =>
        {
            if (dash.owner is Hero { destroyed: false, spr: not null, cd.fastCheck: not null,
                inventory: not null, activeSkillsManager: not null } && dash.item != null)
                orig(dash);
        };
        // Tonic's onEnd saves the cooldown even for an unequipped item. Let
        // it finish and only skip its optional icon restore during HUD teardown.
        Hook_ExtraHeal.get_hudSkill += (orig, power) =>
            HUD.Class.ME?.skillPowers != null && power.owner is Hero { destroyed: false, inventory: not null }
                ? orig(power) : null!;
    }

    private static void DrawKatanaLine(dc.Hook_Fx.orig_katanaLine orig, dc.Fx fx,
        double x1, double y1, double x2, double y2, int startColor, int endColor, bool? additive, double? delay)
    {
        // The first slash may use the mob batch even though its line lives in
        // fxCommon. Use the second slash's native batch if that texture is absent.
        if (additive != true && dc.Assets.Class.fxTile?._fxLineWhite is { length: 1 } lines &&
            lines.getDyn(0) is FxTile line && line.tile?.innerTex is { } texture &&
            fx.midAddSb?.tile?.innerTex?.id == texture.id &&
            fx.mobNormalSbGroup?.objectsByTextureId?.exists(texture.id) != true)
            additive = true;
        orig(fx, x1, y1, x2, y2, startColor, endColor, additive, delay);
    }

    private static bool CanExecuteKatana(Katana weapon)
    {
        if (IsHeld(weapon) && weapon.owner._level?.viewport != null)
            return true;
        if (!weapon.destroyed)
        {
            weapon.nextIsChargeAtk = false;
            weapon.katanaChargeF = 0;
        }
        return false;
    }

    private static bool IsHeld(Weapon weapon, bool allowBackpack = false)
    {
        if (weapon.destroyed || KingWeaponSupport.IsKingWeapon(weapon) ||
            weapon.owner is not { destroyed: false, inventory: { } inventory } hero ||
            !WorldSync.SameRuntimeObject(hero, Game.Class.ME?.hero) || hero._level?.game?.data == null ||
            weapon.item is not { } item || weapon.get_curSkill() == null)
            return false;

        // A replacement can have the same kind and permanentId as the old object.
        int slot = item.posID;
        return ((uint)slot < (uint)inventory.nbWeapons &&
                WorldSync.SameRuntimeObject(inventory.getEquippedWeaponOn(slot), item)) ||
               (allowBackpack && WorldSync.SameRuntimeObject(inventory.getBackpackWeapon(), item));
    }

    private static bool CanUseSkill(HeroActiveSkillsManager manager, int slot, InventItem? item)
    {
        if (item == null && manager is BeheadedActiveSkillsManager)
            return false;
        if (item?.kind is not InventItemKind.Active active)
            return true;
        var kind = active.Param0?.ToString();
        if (kind is not ("ExtraHeal" or "Dash" or "BackDash")) return true;

        // Lightspeed changes the occupied slot into its return trip. Do not
        // dispatch an old request into a replacement item or detached team.
        return manager.hero is { destroyed: false, inventory: { } inventory } hero && hero._level?.game?.data != null &&
               WorldSync.SameRuntimeObject(hero, Game.Class.ME?.hero) &&
               WorldSync.SameRuntimeObject(hero.activeSkillsManager, manager) &&
               (uint)slot < (uint)inventory.nbActives &&
               WorldSync.SameRuntimeObject(inventory.getActiveOn(slot), item) &&
               manager.activeSkills is { } skills && slot < skills.length &&
               skills.getDyn(slot) is HeroActiveSkill { skill: not null } entry && entry.posId == slot &&
               (kind == "ExtraHeal"
                   ? HUD.Class.ME?.skillPowers is { } icons && slot < icons.length && icons.getDyn(slot) != null
                   : hero.cd?.fastCheck != null && hero.spr != null && hero._team?.opponentsIterator != null);
    }
}

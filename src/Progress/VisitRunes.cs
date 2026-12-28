using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using dc.tool.mainSkills;

namespace SeamlessCoop;

// GameData copies permanentItems into the inventory once, before permission
// messages or even genuine shared pickups may arrive. The two native queries
// below must agree for movement without manufacturing a permanent pickup.
internal static class VisitRunes
{
    internal static void Install()
    {
        Hook_ItemMetaManager.hasPermanentItem += (orig, meta, key) =>
            orig(meta, key) || (RuneCheck.UsingMovement && key != null &&
                SharedProgress.AllowsRune(meta, key.ToString()));

        Hook_Inventory.hasItem += (orig, inventory, key) =>
        {
            if (orig(inventory, key)) return true;
            if (!RuneCheck.UsingMovement || key == null || !ProgressRules.Traversal.Contains(key.ToString()))
                return false;
            var game = dc.pr.Game.Class.ME;
            return game?.user?.itemMeta is { } meta && SharedProgress.IsRunUser(game.user) &&
                WorldSync.SameRuntimeObject(inventory, game.hero?.inventory) && meta.hasPermanentItem(key);
        };

        Hook_UserStats.checkAchievements += (orig, stats) =>
        {
            using var personal = RuneCheck.Personal();
            orig(stats);
        };

        // The prompts and activations use Inventory.hasItem, whereas map
        // icons, wall grabs, ground breaks and exploration read ItemMeta.
        Hook_RedTeleporter.onFocus += (orig, pad) =>
        {
            using var use = RuneCheck.Movement();
            orig(pad);
        };
        Hook_RedTeleporter.onActivate += (orig, pad, hero, alt) =>
        {
            using var use = RuneCheck.Movement();
            orig(pad, hero, alt);
        };
        Hook_VineLadder.onFocus += (orig, ladder) =>
        {
            using var use = RuneCheck.Movement();
            orig(ladder);
        };
        Hook_VineLadder.onActivate += (orig, ladder, hero, alt) =>
        {
            using var use = RuneCheck.Movement();
            orig(ladder, hero, alt);
        };
        Hook_HomonFountain.onFocus += (orig, fountain) =>
        {
            using var use = RuneCheck.Movement();
            orig(fountain);
        };
        Hook_HeroMainSkill.isEnabled += (orig, skill) =>
        {
            using var use = RuneCheck.Movement();
            return orig(skill);
        };
        Hook_Hero.canWallGrab += (orig, hero) =>
        {
            using var use = RuneCheck.Movement();
            return orig(hero);
        };
        Hook_Hero.isExplorersInstinctActive += (orig, hero) =>
        {
            using var use = RuneCheck.Movement();
            return orig(hero);
        };
        Hook_Hero.onEnterRoom += (orig, hero, room) =>
        {
            using var use = RuneCheck.Movement();
            orig(hero, room);
        };
        Hook_Hero.breakBreakableGround += (orig, hero, x, y) =>
        {
            // Replayed weapon strikes borrow this machine's Hero and rune
            // progress. Only the attacker may break the floor. InteractionSync
            // already shares a successful BreakableGround.onDie with the party.
            if (Ghost.KingWeaponSupport.IsInKingContext) return;
            using var use = RuneCheck.Movement();
            orig(hero, x, y);
        };
        Hook_DiveAttack.activeFixedUpdate += (orig, attack) =>
        {
            using var use = RuneCheck.Movement();
            orig(attack);
        };
        Hook_DiveAttack.onOwnerLand += (orig, attack, speed) =>
        {
            using var use = RuneCheck.Movement();
            orig(attack, speed);
        };
        Hook_DiveAttack.onOwnerTouch += (orig, attack, entity) =>
        {
            using var use = RuneCheck.Movement();
            orig(attack, entity);
        };
        Hook_BreakableGround.postUpdate += (orig, floor) =>
        {
            using var use = RuneCheck.Movement();
            orig(floor);
        };
        Hook_BreakableGround.minimapTracking += (orig, floor) =>
        {
            using var use = RuneCheck.Movement();
            orig(floor);
        };
        Hook_BreakableOneWay.minimapTracking += (orig, floor) =>
        {
            using var use = RuneCheck.Movement();
            orig(floor);
        };
        Hook_RedTeleporter.minimapTracking += (orig, pad) =>
        {
            using var use = RuneCheck.Movement();
            orig(pad);
        };
        Hook_VineLadder.minimapTracking += (orig, ladder) =>
        {
            using var use = RuneCheck.Movement();
            orig(ladder);
        };
        Hook_Game.areGatesUnlocked += (orig, game, gates) =>
        {
            using var use = RuneCheck.Movement();
            return orig(game, gates);
        };
    }
}

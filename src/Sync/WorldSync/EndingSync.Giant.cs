using dc.cine;
using dc.en.loot;
using dc.en.mob.boss;
using dc.pr;
using ModCore.Utilities;

namespace SeamlessCoop;

// The film belongs to the world. Only the player who earned the cell may
// enter the native pickup flow (including the animation and achievement).
internal enum GiantDrop { None, Keep, Remove, Create }

internal static class GiantReward
{
    internal static GiantDrop Decide(bool special, int active, bool firstFour, bool fifth,
        bool aspect, bool subMode)
    {
        bool eligible = active is 4 or 5 && firstFour && !fifth && !aspect && !subMode;
        if (special) return eligible ? GiantDrop.Keep : GiantDrop.Remove;
        return eligible ? GiantDrop.Create : GiantDrop.None;
    }
}

internal static partial class EndingSync
{
    private static void InstallGiantRewards()
    {
        Hook_Giant.onDie += (orig, giant) =>
        {
            var level = giant._level;
            var game = level?.game;
            if (giant.onDieDone || Live is not { } net || game?.hero is not { } hero ||
                game.curCine is not (GiantDeath or GiantDeath4) ||
                !WorldSync.SameRuntimeObject(game.curLevel, level))
            {
                orig(giant);
                return;
            }

            // This callback runs when the hand has released the cell, after
            // the temporary branch override and before automatic collection.
            var special = game.curCine as GiantDeath4;
            var user = game.user;
            var meta = user.itemMeta;
            bool Owns(string id) => meta.hasPermanentItem(id.AsHaxeString());
            int active = user.br_numActivated();
            var drop = GiantReward.Decide(special != null, active,
                Owns("BossRune1") && Owns("BossRune2") && Owns("BossRune3") && Owns("BossRune4"),
                Owns("BossRune5"), hero.inventory.hasAspect(), game.get_isInSubMode());

            orig(giant);
            if (drop == GiantDrop.Remove && special?.bossCell is { destroyed: false } prop)
                prop.destroy();
            if (drop == GiantDrop.Create)
            {
                // A five-cell host (or one who has already earned it) sees the
                // ordinary film. Let the local loot entity do the actual grant.
                var cell = new BossCell(level!, hero.cx, hero.cy - 1, "BossRune5".AsHaxeString());
                cell.init();
            }
            WorldSync.Instance?.Logger.Information("[Giant] player={Seat} active={Difficulty} special={Special} drop={Drop}",
                net.id, active, special != null, drop);
        };
    }
}

using dc.en;
using dc.en.inter;
using dc.en.mob.boss;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Mobs.MobsSynchronization;

namespace SeamlessCoop;

// The four combat zones are markers in one native room. The phase can
// wrap around to 1, and the shield release is keyed to a specific visit
// to zone 2. Use the host's state when Loaded arrives, not the state
// when the guest started reading the level.
internal sealed record CollectorArena(int Phase, int Drinks, int First, int Second, int Third, bool Safe, int Walls,
    bool Dropped = false)
{
    internal bool Valid => Phase is >= 1 and <= 4 && Drinks is >= 0 and <= 10000 &&
        First is >= 0 and <= 10000 && Second is >= 0 and <= 10000 && Third is >= 0 and <= 10000 &&
        (!Safe || Phase == 2 && Second > 0) &&
        (!Dropped || Phase == 4 && Drinks >= 4) &&
        (Walls == 0 || Phase == 3 && Third is >= 2 and <= 4 && Walls is >= 1 and <= 3);
}

internal static class CollectorRecovery
{
    internal static bool Empowered(Game g) =>
        g.curLevel.boss is Collector && g.hero.hasAffect(CollectorFight.Elixir);

    // A seat loading during the windup may have missed prepare. Loaded is
    // retried, so finish the one teleport before acknowledging the seat.
    internal static bool Switching(Level? level) =>
        level?.boss is Collector { destroyed: false, ready: true, life: > 0, switchRoomSkill.chargeF: > 0 };

    private static IEnumerable<T> Actors<T>(Level level) where T : dc.Entity
    {
        if (level.entities is not { } list) yield break;
        for (int i = 0; i < list.length; i++)
            if (list.getDyn(i) is T { destroyed: false } actor) yield return actor;
    }

    private static IEnumerable<FireWall> Stationary(Level level, Collector boss) =>
        Actors<FireWall>(level).Where(w => w.speed == 0 && w.skillName?.ToString() == "fireWalls" &&
            WorldSync.SameRuntimeObject(w.mob, boss));

    internal static CollectorArena? Capture(Level? level)
    {
        if (level?.boss is not Collector { destroyed: false, ready: true, life: > 0, onDieDone: false } b ||
            level.map.id.ToString() != "Observatory") return null;
        int walls = 0;
        if (b.phase == 3 && b.stepPhase3 is >= 2 and <= 4 && b.battleZone is { } zone &&
            level.map.getRoomAt(b.cx, b.cy) is { } room)
        {
            int middle = room.x + zone.cx + zone.width / 2;
            foreach (var w in Stationary(level, b)) walls |= w.cx < middle ? 1 : 2;
        }
        var state = new CollectorArena(b.phase, b.drinkPhase, b.stepPhase1, b.stepPhase2, b.stepPhase3,
            b.isSafe && b.phase == 2, walls, b.phase == 4 && b.drinkPhase >= 4 && !b.hasDrink);
        return state.Valid ? state : null;
    }

    internal static void Restore(this CollectorArena state, Level level, bool usedElixir)
    {
        if (!state.Valid || level.map.id.ToString() != "Observatory" ||
            level.boss is not Collector { destroyed: false, ready: true, life: > 0, onDieDone: false } b ||
            level.game.hero is not { destroyed: false } h || !WorldSync.SameRuntimeObject(h._level, level) ||
            level.map.getRoomAt(b.cx, b.cy) is not { } room) return;
        bool required = false;
        var kind = "CustomSpot".AsHaxeString();
        var zone = room.getMarker(kind, ("battleZone" + state.Phase).AsHaxeString(), Ref<bool>.From(ref required));
        var spawn = room.getMarker(kind, ("spawnHero" + state.Phase).AsHaxeString(), Ref<bool>.From(ref required));
        if (zone == null || spawn == null) return;
        int left = room.x + zone.cx, top = room.y + zone.cy;
        bool moved = b.phase != state.Phase || h.cx < left || h.cx >= left + zone.width ||
            h.cy < top || h.cy >= top + zone.height;
        // Do not execute switchRoom again: it increments the wave and
        // starts native spawn timers. A replica never owns those decisions.
        // The next windup can already be in flight on an up-to-date
        // replica. Only discard a windup from a different visit.
        if (b.switchRoomSkill is { chargeF: > 0 } old && (b.phase != state.Phase ||
            b.stepPhase1 != state.First || b.stepPhase2 != state.Second || b.stepPhase3 != state.Third))
            old.interrupt();
        b.battleZone = zone;
        b.phase = state.Phase;
        b.drinkPhase = state.Drinks;
        b.stepPhase1 = state.First;
        b.stepPhase2 = state.Second;
        b.stepPhase3 = state.Third;
        if (state.Dropped)
        {
            // Only an arriving hero who missed the drop needs the normal
            // loseDrink replay. Never heal or consume an item on restore.
            if (usedElixir && !h.hasAffect(CollectorFight.Elixir))
                h.setAffectS(CollectorFight.Elixir, 99999, Ref<double>.Null, null);
            if (h.hasAffect(CollectorFight.Elixir) ||
                h.inventory.countItemKind("SpecialFlask".AsHaxeString()) > 0 ||
                Actors<ItemDrop>(level).Any(d => d.item?.getItemKind()?.ToString() == "SpecialFlask"))
                b.hasDrink = false;
        }
        foreach (var f in Actors<FocusEntity>(level)) f.isActive = state.Phase == 2;
        if (state.Safe && !b.hasAffect(5))
            b.setAffectS(5, 99999, Ref<double>.Null, null);
        else if (!state.Safe && b.isSafe)
            b.removeAllAffects(5);
        b.isSafe = state.Safe;
        b.cameraTrackingDisabled = state.Safe;
        RestoreWalls(state, level, b, left, top, zone.width, zone.height);
        if (!moved) return;
        h.resetTpItems();
        h.cancelVelocities();
        h.setPosCase(room.x + spawn.cx, room.y + spawn.cy, .5, 1);
        WorldSync.Instance?.OnCollectorRoomChanged(b);
        if (!WorldSync.IsLocalPlayerDowned()) level.viewport.track(h, true);
    }

    // Match only persistent boundaries. A moving attack should neither
    // restart on the guest nor replace the walls saved with the level.
    private static void RestoreWalls(CollectorArena state, Level level, Collector boss,
        int left, int top, int width, int height)
    {
        int y = top + height - 1;
        int x1 = left + (state.Third == 2 ? 0 : 1);
        int x2 = left + width - (state.Third == 4 ? 2 : 1);
        double radius = (state.Third - 1) * .5;
        int missing = state.Walls;
        foreach (var w in Stationary(level, boss).ToArray())
        {
            int bit = w.cx == x1 ? 1 : w.cx == x2 ? 2 : 0;
            if ((missing & bit) == 0 || w.cy != y || w.radius != radius) w.destroy();
            else missing &= ~bit;
        }
        for (int side = 1; side <= 2; side <<= 1)
        {
            if ((missing & side) == 0) continue;
            double speed = 0;
            var wall = new FireWall(boss, "fireWalls".AsHaxeString(), side == 1 ? x1 : x2, y, height,
                radius, Ref<double>.From(ref speed));
            wall.init();
            wall.xr = state.Third == 3 ? 0 : .5;
        }
    }
}

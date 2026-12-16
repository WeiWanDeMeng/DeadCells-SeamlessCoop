using dc.en.inter.door;
using dc.en.mob;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// Keep the direction from the moment the ambush started. The Tick can jump
// to the other side of the hero before a late player reaches the door.
internal readonly record struct TickEntrance(int DoorX, int ArenaX)
{
    internal bool HasCrossed(int playerX, bool inApproachOrArena) =>
        inApproachOrArena && (ArenaX < DoorX ? DoorX - playerX : playerX - DoorX) >= 2;
}

public partial class MobsSynchronization
{
    [ThreadStatic] private static Tick? s_detectingTick;
    private sealed record WaitingEntrance(BossDoor Door, Tick Enemy, dc.level.Room Arena, TickEntrance Entry);
    private static readonly List<WaitingEntrance> WaitingTickEntrances = new();

    private static void InstallTickEntrances()
    {
        Hook_Tick.onDetectRevealer += (orig, tick, hero) =>
        {
            var previous = s_detectingTick;
            s_detectingTick = WorldSession == null ? null : tick;
            try { orig(tick, hero); }
            finally { s_detectingTick = previous; }
        };
        Hook_BossDoor.closeAndLock += (orig, door, callback) =>
        {
            // Tick.init already locks the way out. Detection visits the two
            // adjacent rooms again. Only its parent room is the approach.
            if (s_detectingTick is { } tick && callback == null &&
                WorldSync.SameRuntimeObject(tick._level, door._level) &&
                door._level?.map is { } map && map.getRoomAt(tick.cx, tick.cy) is { } arena)
            {
                if (WorldSync.SameRuntimeObject(arena.parent, map.getRoomAt(door.cx, door.cy)))
                {
                    if (FindWaitingEntrance(door) < 0)
                        WaitingTickEntrances.Add(new(door, tick, arena, new(door.cx, tick.cx)));
                    return;
                }
                if (door.locked && door._closed) return;
            }
            orig(door, callback);
        };
        Hook_BossDoor.postUpdate += (orig, door) =>
        {
            orig(door);
            if (WaitingTickEntrances.Count != 0 && !door.destroyed)
                UpdateTickEntrance(door);
        };
        Hook_BossDoor.dispose += (orig, door) =>
        {
            int index = FindWaitingEntrance(door);
            if (index >= 0) WaitingTickEntrances.RemoveAt(index);
            orig(door);
        };
    }

    private static int FindWaitingEntrance(BossDoor door)
    {
        for (int i = 0; i < WaitingTickEntrances.Count; i++)
            if (WorldSync.SameRuntimeObject(WaitingTickEntrances[i].Door, door)) return i;
        return -1;
    }

    private static void UpdateTickEntrance(BossDoor door)
    {
        int index = FindWaitingEntrance(door);
        if (index < 0) return;
        var pending = WaitingTickEntrances[index];
        var tick = pending.Enemy;
        // Tick.onDie opens both doors. A queued death may precede onDie
        // while this player is away. Never relock on the way back in.
        if (tick.destroyed || tick.onDieDone || tick.life <= 0 && IsPendingReplicaDeath(tick))
        {
            WaitingTickEntrances.RemoveAt(index);
            return;
        }

        // The host may detect a guest while the native Hero temporarily
        // borrows that guest's coordinates. Only sample the real local hero.
        if (KingWeaponSupport.IsInKingContext || WorldSync.me is not { destroyed: false } hero ||
            !WorldSync.SameRuntimeObject(hero._level, door._level) || door._level?.map is not { } map) return;
        var here = map.getRoomAt(hero.cx, hero.cy);
        if (tick.life > 0 && hero.life > 0 && !WorldSync.IsLocalPlayerDowned() &&
            pending.Entry.HasCrossed(hero.cx, WorldSync.SameRuntimeObject(here, pending.Arena) ||
                WorldSync.SameRuntimeObject(here, pending.Arena.parent)))
        {
            WaitingTickEntrances.RemoveAt(index);
            if (!door.locked || !door._closed) door.closeAndLock(null!);
        }
        else if (door._closed || door.locked)
        {
            int direction = pending.Entry.ArenaX < door.cx ? -1 : 1;
            door.openAndUnlock(ref direction);
        }
    }
}

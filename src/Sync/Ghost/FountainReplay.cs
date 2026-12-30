using dc.libs.heaps.slib._AnimManager;
using ModCore.Utilities;

namespace SeamlessCoop.Ghost.GhostBase;

internal static class FountainReplay
{
    internal const string Start = "refillStart";
    internal const string Loop = "refillLoop";
    internal const string End = "refillEnd";

    internal static void Play(GhostKing ghost, string phase, bool visualOnly = false)
    {
        var sprite = ghost.spr;
        var manager = sprite?._animManager;
        var groups = sprite?.lib?.groups;
        if (manager == null || manager.destroyed || groups == null) return;
        if (phase == End && sprite?.groupName?.ToString() == End) return;

        // The ghost may still be looping idle or waiting for a weapon recovery.
        // As in HealFountain, replace the current action before queuing the loop.
        if (!visualOnly) ghost.kingWeaponsManager?.StopReplayingWeapon();
        var queued = false;
        if (phase == Start)
        {
            var start = Start.AsHaxeString();
            if (groups.exists(start))
            {
                manager.play(start, null, null);
                queued = true;
                // The raw array contains HashlinkObject handles. getDyn
                // resolves the AnimInstance whose speed vanilla changes.
                var stack = manager.stack;
                if (stack is { length: > 0 } && stack.getDyn(stack.length - 1) is AnimInstance intro &&
                    intro.group?.ToString() == Start)
                    intro.speed = 1.75;
            }
            var loop = Loop.AsHaxeString();
            if (groups.exists(loop))
            {
                // Normally the owner's refillEnd replaces this queue after ~1.3s.
                // Bound it so a stalled sender cannot leave a ghost filling forever.
                manager.play(loop, null, queued).loop(120);
                queued = true;
            }
        }
        var end = End.AsHaxeString();
        if (groups.exists(end))
        {
            manager.play(end, null, queued);
            queued = true;
        }
        var idle = "idle".AsHaxeString();
        if (queued && groups.exists(idle))
            manager.play(idle, null, true).loop(null);
    }
}

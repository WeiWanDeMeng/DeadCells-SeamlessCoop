using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop.Ghost.GhostBase;

internal static class InteractionReplay
{
    // Use the existing reliable pose channel. The two optional fields on
    // these markers describe speed/reverse or the first visible arrival frame.
    internal const string Carry = "@item:carry";
    internal const string InTransit = "@pad:transit";
    internal const string Arrival = "@pad:arrival";
    internal const string Door = "@door:out";

    internal static AnimInstance? Current(AnimManager? manager) =>
        manager is { destroyed: false, stack: { length: > 0 } stack }
            ? stack.getDyn(0) as AnimInstance : null;

    internal static bool TryPlay(GhostKing ghost, string pose, int? value, bool? reverse, bool visualOnly = false)
    {
        if (pose == InTransit) return true;
        if (pose is not (Carry or Arrival or Door)) return false;
        var sprite = ghost.spr;
        var manager = sprite?._animManager;
        var group = (pose switch { Carry => "carryItem", Door => "walkOut", _ => "teleport" }).AsHaxeString();
        if (manager == null || manager.destroyed || sprite?.lib?.groups?.exists(group) != true)
            return true;

        if (!visualOnly) ghost.kingWeaponsManager?.StopReplayingWeapon();
        manager.play(group, null, null).stopOnLastFrame(Ref<bool>.Null);
        if (Current(manager) is not { } action) return true;
        if (pose == Door)
        {
            action.speed = value is >= 25 and <= 400 ? value.Value / 100.0 : 1;
            if (reverse == true) manager.reverse();
        }
        else if (pose == Carry)
        {
            action.speed = value == 2 ? 2 : 1;
            if (reverse == true) manager.reverse();
        }
        else if (value is >= 0 && action.frames is { length: > 0 } frames)
            manager.setFrame(System.Math.Min(value.Value, frames.length - 1));
        return true;
    }
}

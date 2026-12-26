using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

// HandBase.onReload calls resetAction. This closes the eye on the host,
// but a replica had no native attack running and keeps the serialized tiles.
// Only the host restores a timer. Guests get the live fist and eye states.
internal sealed record GiantWindow(bool Right, int X, double Remaining, bool? EyeRight)
{
    private const double Duration = 4;
    internal bool Valid => X is >= 2 and < 32768 && Remaining is > 0 and <= Duration;

    internal static GiantWindow? Save(Level level)
    {
        if (level.boss is not Giant { destroyed: false, ready: true, onDieDone: false,
                lastGroundedHand: Hand { destroyed: false, curAction: GHAction.GH_Grounded } hand,
                eye: { destroyed: false, life: > 0 } eye }) return null;
        var timer = hand.delayer;
        double remaining = hand.landed ? timer.getNextDelayF("resetAction".AsHaxeString()) / timer.fps : Duration;
        var window = new GiantWindow(hand.right, hand.groundedCX, remaining, eye.poppedOut ? eye.right : null);
        return window.Valid ? window : null;
    }

    internal static void Restore(Level level, GiantWindow? saved)
    {
        if (level.boss is not Giant { destroyed: false, ready: true, onDieDone: false } giant ||
            level.map is not { } map || giant.combatZoneCYMax < 7 || giant.combatZoneCYMax > map.hei) return;
        bool InArena(int x) => x >= 2 && x < map.wid - 2 &&
            x >= giant.combatZoneCXMin + 2 && x <= giant.combatZoneCXMax - 3;
        if (saved == null)
        {
            if (giant.leftHand is { destroyed: false, landed: true } left && InArena(left.groundedCX))
                MobSync.ClearSavedPlatform(left);
            if (giant.rightHand is { destroyed: false, landed: true } right && InArena(right.groundedCX))
                MobSync.ClearSavedPlatform(right);
            return;
        }
        if (!saved.Valid || !InArena(saved.X) || giant.lastGroundedHand != null ||
            giant.leftHand is not { destroyed: false } l || giant.rightHand is not { destroyed: false } r ||
            giant.eye is not { destroyed: false, life: > 0 } eye) return;

        var hand = saved.Right ? r : l;
        // Do not replay tryToPreventDeath. It consumes a charge, refills the
        // hand and interrupts the other arm a second time.
        hand.setPosCase(saved.X, giant.combatZoneCYMax - 1, 0, 1);
        hand.stopMove();
        hand.setAction(new GHAction.GH_Grounded());
        l.setAffectS(5, 99999, Ref<double>.Null, null);
        r.setAffectS(5, 99999, Ref<double>.Null, null);
        hand.landed = true;
        var timer = hand.delayer;
        var key = "resetAction".AsHaxeString();
        timer.cancelById(key);
        hand.onHandLand();
        // Keep the native callback and only shorten this hand's recovery.
        for (int i = 0; i < timer.delays.length; i++)
        {
            if (timer.delays.getDyn(i) is not dc.libs._Delayer.Task task || task.id?.ToString() != "resetAction") continue;
            task.t = timer.now + saved.Remaining * timer.fps;
            if (timer.delays.length > 1) timer.modifyDelayF(key, 0); // Re-sort without changing unrelated times.
            break;
        }
        if (saved.EyeRight is bool side && !eye.poppedOut)
        {
            eye.poppingIn = false;
            eye.popOut(side);
        }
    }
}

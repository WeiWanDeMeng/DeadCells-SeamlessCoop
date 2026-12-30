using dc.en.mob.boss;
using dc.hl.types;
using dc.tool;
using dc.tool._Cooldown;
using HaxeProxy.Runtime;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string Spikes = "spikesShoot", MegaSpikes = "megaSpikesShoot";
    private const int SpikesTimer = -1660944384, MegaSpikesTimer = -1671430144;

    private sealed class EyeCast
    {
        internal int Sequence;
        internal bool Mega, Waiting;
        internal int Timer => Mega ? MegaSpikesTimer : SpikesTimer;
    }

    private static readonly BossStateTable<Beholder, EyeCast> EyeBursts = new();

    private static void BeginEyeBurst(Beholder eye, int sequence, bool mega)
    {
        if (sequence <= 0 || eye.destroyed || eye.curNumShootSpikes <= 0 ||
            !HasWallTimer(eye, mega ? MegaSpikesTimer : SpikesTimer)) return;
        var cast = EyeBursts.GetOrCreateValue(eye);
        cast.Sequence = sequence;
        cast.Mega = mega;
        cast.Waiting = false;
    }

    private static void FireEyeBurst(Hook_Beholder.orig_onCooldownEnd orig, Beholder eye, dc.String name, int key)
    {
        var id = name?.ToString();
        if (id is not (Spikes or MegaSpikes) || !EyeBursts.TryGetValue(eye, out var cast) ||
            cast.Mega != (id == MegaSpikes) || WorldSession is not { } net)
        {
            orig(eye, name, key);
            return;
        }
        if (!net.IsHost)
        {
            // The host may have cancelled the volley. Never manufacture a
            // shot from a local timer. The next confirmed row plays on receipt.
            if (cast.Waiting) CancelEyeBurst(eye, cast);
            else
            {
                cast.Waiting = true;
                WaitForEyeRow(eye, cast.Timer);
            }
            return;
        }
        orig(eye, name, key);
        if (eye.destroyed) return;
        int left = eye.curNumShootSpikes;
        if (left <= 0) EyeBursts.Remove(eye);
        if (!net.HasRemote || left < 0) return;
        // Mega fires a row at the current position, then chooses the NEXT
        // dash destination randomly. The last row just ends the cast.
        bool dash = cast.Mega && left > 0;
        var burst = new EyeBurst(eye.bossLevel, left, dash ? (int)(eye.tX / PixelsPerCase) : 0,
            dash ? (int)(eye.tY / PixelsPerCase) : 0);
        TrySendHostMobAttack(eye, burst.Encode(), false, cast.Sequence);
    }

    // onStun uses the presence of the timer to restore the platforms and
    // camera. Keep it armed while waiting for a missing row, with a timeout.
    private static void WaitForEyeRow(Beholder eye, int key)
    {
        if (HasWallTimer(eye, key)) return;
        var timer = new CdInst(key, 2 * eye.cd.baseFps);
        eye.cd.fastCheck.set(key, timer);
        eye.cd.cdList.push(timer);
    }

    private static void CancelEyeBurst(Beholder eye, EyeCast cast)
    {
        EyeBursts.Remove(eye);
        if (eye.destroyed || eye.isDying || eye.life <= 0 || OwnsOutro(eye) ||
            !DoesLevelMatchCurrentIdentityLocked(eye._level)) return;
        WaitForEyeRow(eye, cast.Timer);
        eye.onStun();
    }

    private static void ReceiveEyeBurst(Beholder eye, NetNode.MobAttack cue)
    {
        if (!EyeBursts.TryGetValue(eye, out var cast) || !IsInitializedArenaActor(eye) || eye.isDying ||
            !DoesLevelMatchCurrentIdentityLocked(eye._level) || !ValidSkillOrigin(eye, cue) ||
            !HasWallTimer(eye, cast.Timer) || !EyeBurst.TryRead(cue.SkillId, cue.Data, cast.Sequence,
                eye.bossLevel, eye.curNumShootSpikes, out var row, cast.Mega)) return;
        if (eye.availableSquares is not { } squares)
        {
            CancelEyeBurst(eye, cast);
            return;
        }

        bool dash = cast.Mega && row.Remaining > 0;
        if (dash)
        {
            // The engine dereferences the selected point without a null
            // check. Match its height filter before narrowing its choices.
            int i = 0;
            while (i < squares.length && !(squares.getDyn(i) is CPoint p && p.cx == row.X && p.cy == row.Y)) i++;
            if (i == squares.length || row.Y > eye.initialY / PixelsPerCase - 5)
            {
                CancelEyeBurst(eye, cast);
                return;
            }
            eye.availableSquares = (ArrayObj)squares.slice(i, i + 1);
        }
        try
        {
            var feet = MobFoot.FromPixels(cue.X, cue.Y);
            eye.setPosCase(feet.Cx, feet.Cy, feet.Xr, feet.Yr);
            ClearPowerTimer(eye, cast.Timer);
            cast.Waiting = false;
            WithClientNetworkAttackReplayContext(eye, () =>
            {
                if (cast.Mega) eye.shootSpikesMega();
                else eye.shootSpikes();
            });
            if (row.Remaining == 0) EyeBursts.Remove(eye);
        }
        finally { if (dash && !eye.destroyed) eye.availableSquares = squares; }
    }
}

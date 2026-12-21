using System.Runtime.CompilerServices;
using dc.en.mob;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Vanilla turns to aTarget, but selects the throw using game.hero.
    // Freeze that selection at wind-up, before any of the chains launch.
    private static int FlailAim(AmazonSurvival sister, dc.Entity target)
    {
        if (sister.cy - target.cy < 3) return 1;
        return Math.Abs(GetWorldX(sister) - GetWorldX(target)) > 2.5 * PixelsPerCase ? 3 : 2;
    }

    private static void SetFlailAim(AmazonSurvival sister, int? code, int direction, bool windup)
    {
        if (code is not (>= 1 and <= 3) || sister.destroyed || sister.life <= 0) return;
        if (direction is -1 or 1) sister.dir = direction;
        if ((int?)sister.atkType?.Index == code - 1) return;
        sister.atkType = code switch
        {
            2 => new BallAtkType.Top(),
            3 => new BallAtkType.Diagonal(),
            _ => new BallAtkType.Front()
        };
        if (!windup) return;
        var name = code switch { 2 => "atkCLoad", 3 => "atkDLoad", _ => "atkBLoad" };
        sister.spr?.get_anim()?.play(name.AsHaxeString(), null, null).stopOnLastFrame(Ref<bool>.Null);
    }

    private sealed class FlailSwing
    {
        internal int Sequence;
        internal bool GuestHit, Checked, WasFollowUp;
        internal int MissCount;
        internal long FollowUpDeadline;
    }

    private static int _flailSequence;
    private static readonly ConditionalWeakTable<AmazonSurvival, FlailSwing> Flails = new();

    private static int RecordFlailSwing(AmazonSurvival sister, int sequence)
    {
        // The Servants are ordinary Mob subclasses and may have no boss id.
        var state = Flails.GetOrCreateValue(sister);
        state.GuestHit = state.Checked = false;
        state.MissCount = -1;
        // Allow up to 200 ms each way plus dispatch on both game loops.
        state.FollowUpDeadline = Environment.TickCount64 + 500;
        return state.Sequence = sequence > 0 ? sequence : ++_flailSequence;
    }

    private static void DecideFlailFollowUp(Hook_AmazonSurvival.orig_behaviourAi orig, AmazonSurvival sister)
    {
        // Native AI consumes the miss counter as soon as it selects cc2.
        // Only a new miss crossing that threshold needs a reply window.
        // Measure it from release, never from a retry, and keep the attack,
        // movement and cooldown updates running.
        if (sister.ccNextIsCc2 && WorldSession is { IsHost: true, HasRemote: true } &&
            Flails.TryGetValue(sister, out var state) && !state.GuestHit && !state.WasFollowUp &&
            state.MissCount >= 0 && sister.ccMissedCounter == state.MissCount + 1 &&
            Environment.TickCount64 < state.FollowUpDeadline)
            return;
        orig(sister);
    }

    private static void ReportFlailHit(AmazonSurvival sister, int sequence)
    {
        if (WorldSession is not { IsHost: false } net || !TryGetMobSyncId(sister, out var id) ||
            !TryGetCurrentLevelIdentityToken(out int generation)) return;
        net.SendMobEvents(SingleUpdate(new NetNode.MobEventUpdate(id, GetWorldX(sister), GetWorldY(sister), 0,
            SingleEvent($"flailHit|{sequence}"), BuildMobStateTypeSignature(sister), generation)));
    }

    private static void CheckFlailMiss(Hook_AmazonSurvival.orig_onCooldownEnd orig, AmazonSurvival sister,
        dc.String name, int key)
    {
        if (name?.ToString() != "checkMissedCc" || WorldSession is not { IsHost: true } ||
            !Flails.TryGetValue(sister, out var state) || state.Checked)
        {
            orig(sister, name!, key);
            return;
        }
        // ccTouched also protects each *local* victim from a second contact.
        // Only the AI's miss counter should see the team's combined result.
        bool touched = sister.ccTouched;
        state.Checked = true;
        state.WasFollowUp = sister.ccNextIsCc2;
        int before = sister.ccMissedCounter;
        if (state.GuestHit) sister.ccTouched = true;
        try { orig(sister, name, key); }
        finally { if (!sister.destroyed) sister.ccTouched = touched; }
        if (!sister.destroyed && sister.ccMissedCounter == before + 1) state.MissCount = before;
    }

    private static void ApplyFlailHit(NetNode.MobAttack report)
    {
        AmazonSurvival? sister;
        lock (Sync) sister = ResolveTrackedMobBySyncIdLocked(report.Index) as AmazonSurvival;
        if (sister is not { destroyed: false, life: > 0 } || !Flails.TryGetValue(sister, out var state) ||
            state.Sequence != report.AttackSeq || state.GuestHit || OwnsOutro(sister)) return;
        state.GuestHit = true;
        // The check can precede the reply. Undo precisely its own increment,
        // never a later swing or a follow-up that is already under way.
        if (state.MissCount < 0 || sister.ccMissedCounter != state.MissCount + 1 ||
            sister.getChargingOldSkill()?.id?.ToString() is "cc" or "cc2") return;
        sister.ccMissedCounter = state.MissCount;
        sister.ccNextIsCc2 = state.WasFollowUp;
    }
}

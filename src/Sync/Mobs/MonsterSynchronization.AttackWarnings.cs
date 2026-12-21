using System.Runtime.CompilerServices;
using dc.en;
using dc.tool.skill;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// A warning belongs to one actual cast. Rapid attacks by the same enemy
// can have overlapping indicators, so never deduplicate by elapsed time.
internal sealed class EnemyWarning
{
    internal const string Cue = "@warn";
    internal const double RetryFrames = 0.32 * 30;
    private int _last;

    internal bool Accept(int? serial)
    {
        if (serial is not int value || value <= _last) return false;
        _last = value;
        return true;
    }

    // MobSkill.announce and OldMobSkill.announce use a 25px inset for
    // switching from the overhead ! to the arrow at the edge of the screen.
    internal static bool InView(double dx, double dy, int width, int height) =>
        Math.Abs(dx) <= (width >> 1) - 25 && Math.Abs(dy) <= (height >> 1) - 25;
}

public partial class MobsSynchronization
{
    private static int _warningSerial;
    private static readonly ConditionalWeakTable<Mob, EnemyWarning> ReceivedWarnings = new();

    private static void InstallAttackWarningHooks()
    {
        // New skills may arrive as execute-only. Old skills can be queued,
        // interrupted or already due for release before the local charge
        // timer runs. Send at the actual native announce point in both cases.
        Hook_OldMobSkill.announce += (orig, skill) =>
        {
            if (!skill.hasAnnounceFx || !ForwardWarning(skill.owner))
            {
                orig(skill);
                return;
            }
            // The replica still needs announced and onAnnounce for gameplay.
            // Only suppress its own FX, which would duplicate the host cue.
            skill.hasAnnounceFx = false;
            try { orig(skill); }
            finally { skill.hasAnnounceFx = true; }
        };
        Hook_MobSkill.announce += (orig, skill) =>
        {
            if (!skill.hasAnnounceFx || !ForwardWarning(skill.owner))
            {
                orig(skill);
                return;
            }
            skill.hasAnnounceFx = false;
            try { orig(skill); }
            finally { skill.hasAnnounceFx = true; }
        };
    }

    private static bool ForwardWarning(dc.Entity? owner)
    {
        if (WorldSession is not { } net || owner is not Mob mob ||
            mob is dc.en.mob.Imp or dc.en.mob.AmazonBase || !IsSyncMob(mob) ||
            BossSyncHelpers.IsBossMob(mob)) return false;
        if (!net.IsHost) return true;
        TrySendHostMobAttack(mob, EnemyWarning.Cue, false, ++_warningSerial);
        return false;
    }

    private static Mob? ResolveCueTargetLocked(NetNode.MobAttack cue)
    {
        if (cue.SkillId != EnemyWarning.Cue) return ResolveTrackedMobForIncomingAttackLocked(cue);

        // A visual cue can wait briefly for registration. It cannot create
        // or rebind a replica or invalidate a different actor's mapping.
        return IdToMob.TryGetValue(cue.Index, out var mob) && IsStateRebindCandidateLocked(mob) &&
               DoesMobMatchStateType(mob, cue.Type) ? mob : null;
    }

    private static void ReceiveAttackWarning(Mob mob, NetNode.MobAttack cue)
    {
        if (WorldSession is not { IsHost: false } net || !CanReplayMovement(mob) ||
            !ReceivedWarnings.GetOrCreateValue(mob).Accept(cue.Data)) return;

        // Fx reads this player's accessibility settings, including scale
        // and whether each indicator is enabled. Never invoke skill code.
        var view = mob._level.viewport;
        if (view == null || EnemyWarning.InView(mob.get_headX() - view.x, mob.get_headY() - view.y, view.wid, view.hei))
            mob._level.fx.attackAnnounce(mob);
        else if (cue.TargetUserId == net.id || cue.TargetUserId == 0)
            mob._level.fx.attackAnnounceOutOfScreen(mob, null, null, view);
    }
}

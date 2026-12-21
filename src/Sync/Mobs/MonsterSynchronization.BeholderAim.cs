using dc.en.mob.boss;
using dc.hl.types;
using dc.tool;
using dc.tool.skill;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class EyeDash { internal int Cell; }
    private static readonly BossStateTable<Beholder, EyeDash> EyeDashes = new();

    private static bool PrepareEyeDash(Hook_OldSkill.orig_prepare orig, Beholder eye, OldSkill skill,
        int? data, bool host)
    {
        if (eye.availableSquares is not { length: > 0 } squares) return false;
        int x, y;
        if (host)
        {
            // Vanilla projects the line through the hero's centre by 50 cells
            // and snaps to the nearest legal square. Freeze that choice now.
            var target = RemoteAim(eye) ?? (dc.Entity?)eye._level?.game?.hero;
            if (target == null) return false;
            double angle = Math.Atan2(GetWorldY(target) - target.hei * .5 - GetWorldY(eye) + eye.hei * .5,
                GetWorldX(target) - GetWorldX(eye));
            x = (int)(eye.cx + 50 * Math.Cos(angle));
            y = (int)(eye.cy + 50 * Math.Sin(angle));
        }
        else if (!ReadSkillCell(eye, data, out x, out y)) return false;

        int selected = -1, cell = 0;
        double best = double.MaxValue;
        for (int i = 0; i < squares.length; i++)
        {
            if (squares.getDyn(i) is not CPoint point) continue;
            double dx = point.cx - x, dy = point.cy - y;
            double distance = dx * dx + dy * dy;
            if (distance >= best) continue;
            best = distance;
            selected = i;
            cell = SkillCell(point.cx, point.cy);
            if (distance == 0) break;
        }
        if (selected < 0 || cell <= 0 || !host && cell != data) return false;

        // The charge callback stores its choice for the eye, warning line
        // and eventual dash. Give it one valid square, leaving Hero alone.
        eye.availableSquares = (ArrayObj)squares.slice(selected, selected + 1);
        try
        {
            if (!orig(skill, null)) return false;
            EyeDashes.GetOrCreateValue(eye).Cell = cell;
            return true;
        }
        finally { if (!eye.destroyed) eye.availableSquares = squares; }
    }

    private static void KeepEyeFiringDistance(Hook_Beholder.orig_dashTo orig, Beholder eye, double x, double y,
        double speed, HlAction done)
    {
        // Only the reposition before spikesShoot uses half-cell coordinates
        // at this speed. Mega-spikes, contact charges and level-ups have
        // their own destinations.
        const double cell = PixelsPerCase;
        if (speed == .5 && done != null && x % cell == cell / 2 && y % cell == cell / 2 &&
            RemoteAim(eye) is { } focus && eye.availableSquares is { } squares)
        {
            double px = GetWorldX(focus) / cell, py = (GetWorldY(focus) - focus.hei * .5) / cell;
            bool InRange(double cx, double cy) => (cx - px) * (cx - px) + (cy - py) * (cy - py) > 100;
            if (!InRange(x / cell, y / cell))
            {
                // Preserve an already valid roll. Otherwise choose from the
                // squares beyond the native ten-cell minimum for this target.
                var choices = (ArrayObj)squares.slice(0, 0);
                for (int i = 0; i < squares.length; ++i)
                    if (squares.getDyn(i) is CPoint p && InRange(p.cx + .5, p.cy + .5)) choices.push(p);
                if (choices.length > 0 && choices.getDyn(eye.rseed.random(choices.length)) is CPoint pick)
                {
                    x = (pick.cx + .5) * cell;
                    y = (pick.cy + .5) * cell;
                }
            }
        }
        orig(eye, x, y, speed, done!);
    }
}

using System.Runtime.CompilerServices;
using dc.en;
using dc.en.bu;
using dc.en.mob;
using dc.tool.skill;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string AnchorStart = OldSkillPreparePacketPrefix + "anchorThrow";
    private const string AnchorRelease = OldSkillChargeCompletePacketPrefix + "anchorThrow";
    private const string AnchorLand = "@anchor:land";

    private static bool IsLinkedWeapon(Mob mob, string id) =>
        IsJavelinSkill(mob, id) || mob is AnchorGuy && id == "anchorThrow" ||
        mob is AxeThrower && id == "axe" || mob is OrbLauncher && id == "launch";

    private static void PrepareWeaponReplay(OldMobSkill skill)
    {
        // prepare() alone skips the native selection of the hit area. Force
        // the normal fallback area when the hero has already moved away.
        skill.resetCoolDown();
        if (!TryPrepareClientOldSkillOnOwnerTarget(skill, true, null)) skill.prepare(null);
    }

    private static bool RefreshWeaponTarget(Mob mob)
    {
        bool Present(dc.Entity? target) => target is { destroyed: false } &&
            WorldSync.SameRuntimeObject(mob._level, target._level) &&
            (!IsKnownPlayerEntity(target) || IsPreservablePlayerCombatTargetForMob(mob, target));
        if (Present(mob.aTarget)) return true;
        if (mob.aTarget != null) mob.setAttackTarget(null);
        if (!Present(mob.nemesisTarget)) mob.nemesisTarget = null;
        TryAssignHostAttackTarget(mob, nextStrike: true);
        return Present(mob.aTarget);
    }

    private static void GuardAimedThrow(Mob mob, OldSkill shot, Func<bool> locked, Action clearAim)
    {
        // Vanilla snapshots aTarget during the wind-up and resets the point
        // on release. A replica may be seeing a later frame of a falling hero.
        if (shot.dynOnChargeStart is { } begin)
            shot.dynOnChargeStart = () =>
            {
                // A previous interrupted cast never ran the release reset.
                if (WorldSession is { } net)
                {
                    if (net.IsHost) clearAim();
                    if (mob.aTarget is not { destroyed: false } target ||
                        !WorldSync.SameRuntimeObject(mob._level, target._level)) return;
                }
                begin.Invoke();
            };
        if (shot.dynOnCharging is { } aim)
            shot.dynOnCharging = progress =>
            {
                if (WorldSession is { } net)
                {
                    if (!net.IsHost) return;
                    if (!locked() && !RefreshWeaponTarget(mob))
                    {
                        shot.interrupt();
                        return;
                    }
                }
                aim.Invoke(progress);
            };
        if (shot.dynOnChargeComplete is { } launch)
            shot.dynOnChargeComplete = () =>
            {
                if (WorldSession is { } net &&
                    ((!net.IsHost && !WorldSync.SameRuntimeObject(shot, _bossRelease)) ||
                     !locked() || mob.destroyed || mob._level == null)) return;
                launch.Invoke();
            };
    }

    private static void InstallAnchorSkills(Hook_AnchorGuy.orig_initSkills orig, AnchorGuy sailor)
    {
        orig(sailor);
        if (sailor.getOldSkill("anchorThrow".AsHaxeString()) is { } shot)
            GuardAimedThrow(sailor, shot, () => sailor.hasAnchorTarget, () => sailor.hasAnchorTarget = false);
    }

    private static bool HasOrb(OrbLauncher caster) =>
        caster.flail is { destroyed: false, isLaunched: false } orb &&
        WorldSync.SameRuntimeObject(orb.owner, caster) && WorldSync.SameRuntimeObject(orb._level, caster._level);

    private static void InstallOrbLaunch(Hook_OrbLauncher.orig_initSkills orig, OrbLauncher caster)
    {
        orig(caster);
        if (caster.launchAtk is not { } skill) return;
        if (skill.dynOnInterrupt is { } cancel)
            skill.dynOnInterrupt = progress =>
            {
                if (WorldSession == null || HasOrb(caster)) cancel.Invoke(progress);
            };
        if (skill.dynOnExecute is { } release)
            skill.dynOnExecute = ratio =>
            {
                if (WorldSession is not { } net) { release.Invoke(ratio); return; }
                if (!HasOrb(caster)) return;
                release.Invoke(ratio);
                // Flail derives from Entity, so the suspended room's Bullet
                // cleanup misses it. Guests run the released orb locally.
                if (net.IsHost && !IsInHeroRoom(caster) && caster.flail is { destroyed: false, isLaunched: true } shot)
                    shot.destroy();
            };
    }

    // A flail travels beyond the shooter's culling boundary. Its own native
    // update has extra screen padding. Launch it without running a sleeping
    // monster's AI, targeting callbacks or a second local charge timer.
    private static void LaunchOffscreenOrb(OrbLauncher caster, NetNode.MobAttack cue)
    {
        if (cue.Dir is not (1 or -1) || caster.life <= 0 || !ValidSkillOrigin(caster, cue) ||
            !IsInHeroRoom(caster) || !DoesLevelMatchCurrentIdentityLocked(caster._level) ||
            caster._level.fx == null || caster._team == null || caster.launchAtk is not { } skill ||
            !CanUseAttack(skill, skill.owner, caster) || WorldSync.me is not { } hero ||
            Math.Abs(GetWorldX(hero) - cue.X) > 24 * MobFoot.Cell ||
            Math.Abs(GetWorldY(hero) - cue.Y) > 16 * MobFoot.Cell) return;
        caster.dir = cue.Dir;
        if (!HasOrb(caster))
        {
            var fresh = new Flail(caster);
            fresh.init();
            caster.flail = fresh;
        }
        var orb = caster.flail;
        if (orb.destroyed) return;
        orb.launch();
        // Keep the native muzzle offset even when the sleeping replica
        // hasn't interpolated to the host's release position yet.
        orb.setPosPixel(GetWorldX(orb) + cue.X - GetWorldX(caster), GetWorldY(orb) + cue.Y - GetWorldY(caster));
    }

    private sealed class AnchorState
    {
        // -1 in flight, 0 recovered, otherwise a planted anchor.
        internal int Cell;
        internal bool Pending;
        internal long FinishFlightBy;
    }

    private static readonly ConditionalWeakTable<AnchorGuy, AnchorState> Anchors = new();

    private static bool HasAnchor(AnchorGuy sailor) =>
        sailor.anchorAmmo is { destroyed: false } ammo && WorldSync.SameRuntimeObject(ammo.fromMob, sailor) &&
        WorldSync.SameRuntimeObject(ammo._level, sailor._level);

    private static bool EncodeAnchor(AnchorGuy sailor, ref int data)
    {
        if (sailor.anchorBullet is not { destroyed: false, target: { } aim }) return false;
        data = SkillCell((int)(aim.x / MobFoot.Cell), (int)(aim.y / MobFoot.Cell));
        if (data <= 0) return false;
        Anchors.GetOrCreateValue(sailor).Cell = -1;
        return true;
    }

    private static void TrackAnchor(Hook_AnchorGuy.orig_postUpdate orig, AnchorGuy sailor)
    {
        orig(sailor);
        if (sailor.destroyed || sailor.life <= 0 || WorldSession is not { } net ||
            !Anchors.TryGetValue(sailor, out var state)) return;
        if (!net.IsHost)
        {
            if (state.Pending && CanReplayMovement(sailor) &&
                (sailor.anchorBullet is not { destroyed: false } || Environment.TickCount64 >= state.FinishFlightBy))
                ApplyAnchor(sailor, state);
            return;
        }
        if (state.Cell == 0 || sailor.anchorBullet is { destroyed: false }) return;
        // A pit or an interrupt may consume the projectile without creating
        // ammo. The native AI tests for null, not for a destroyed instance.
        if (sailor.anchorBullet is { destroyed: true }) sailor.anchorBullet = null;
        if (sailor.anchorAmmo is { destroyed: true }) sailor.anchorAmmo = null;
        int cell = sailor.anchorAmmo is { } ammo && HasAnchor(sailor) ? SkillCell(ammo.cx, ammo.cy) : 0;
        if (cell == state.Cell) return;
        state.Cell = cell;
        TrySendHostMobAttack(sailor, AnchorLand, false, cell);
    }

    private static void ClearAnchor(AnchorGuy sailor)
    {
        if (sailor.anchorBullet is { destroyed: false } shot && WorldSync.SameRuntimeObject(shot.owner, sailor))
            shot.destroy();
        sailor.anchorBullet = null;
        if (HasAnchor(sailor)) sailor.anchorAmmo.destroy();
        sailor.anchorAmmo = null;
    }

    private static void ApplyAnchor(AnchorGuy sailor, AnchorState state)
    {
        state.Pending = false;
        if (state.Cell <= 0) { ClearAnchor(sailor); return; }
        if (!ReadSkillCell(sailor, state.Cell, out int x, out int y)) return;
        if (HasAnchor(sailor))
        {
            if (sailor.anchorAmmo.cx != x || sailor.anchorAmmo.cy != y)
                sailor.anchorAmmo.setPosCase(x, y, .5, 1);
            return;
        }

        // A block can move or break the local copy. Restore only the inert
        // object the chain points to, never a second damaging projectile.
        ClearAnchor(sailor);
        if (sailor._infos is not { } info) return;
        var ammo = new AnchorAmmo(sailor._level, x, y, sailor,
            info.glowInnerColor.GetValueOrDefault(), info.glowOuterColor.GetValueOrDefault());
        ammo.init();
        bool touch = false;
        ammo.disableAllPhysics(ref touch);
        ammo.cancelVelocities();
        ammo.stuckInWall = true;
        ammo.setPosCase(x, y, .5, 1);
    }

    private static void ReceiveAnchor(AnchorGuy sailor, NetNode.MobAttack cue)
    {
        var state = Anchors.GetOrCreateValue(sailor);
        bool active = CanReplayMovement(sailor);
        state.Pending = !active;
        state.Cell = cue.SkillId == AnchorLand ? cue.Data ?? 0 : 0;
        state.FinishFlightBy = 0;
        if (!active) return;
        // A retransmitted release can arrive close to the landing. Give
        // the original projectile time to reach players along that path.
        if (state.Cell > 0 && sailor.anchorBullet is { destroyed: false })
        {
            state.Pending = true;
            state.FinishFlightBy = Environment.TickCount64 + 220;
            return;
        }
        if (cue.SkillId != AnchorRelease) { ApplyAnchor(sailor, state); return; }
        if (!ReadSkillCell(sailor, cue.Data, out int x, out int y) || !ValidSkillOrigin(sailor, cue) ||
            !TryGetMobOldSkill(sailor, "anchorThrow", out var raw) || raw is not OldMobSkill shot) return;

        // The throw is committed. A target moving through a door after
        // lock-on must neither cancel it nor redirect it into the new room.
        ClearAnchor(sailor);
        sailor.setPosPixel(cue.X, cue.Y);
        if (cue.Dir is 1 or -1) sailor.dir = cue.Dir;
        sailor.anchorTargetCX = x;
        sailor.anchorTargetCY = y;
        sailor.hasAnchorTarget = true;
        RegisterClientNetworkAttackExecuted(sailor);
        WithClientNetworkAttackReplayContext(sailor, () =>
            ReplayHostRelease(sailor, "anchorThrow", shot, null, cue.Dir));
        lock (Sync) clientQueuedOldSkillMarkers.Remove(sailor);
    }
}

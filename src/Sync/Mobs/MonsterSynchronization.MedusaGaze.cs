using dc.en.mob;
using dc.h2d;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int GazeTimer = 1694498816;
    private sealed class GazeCast { internal int Sequence; }
    private static readonly BossStateTable<Medusa, GazeCast> Gazes = new();

    private static void InstallMedusaGaze()
    {
        Hook_Medusa.initSkills += (orig, boss) =>
        {
            orig(boss);
            if (boss.gorgonLookAtk is not { dynOnCharging: { } charge, dynOnExecute: { } fire } gaze) return;

            // Wind-up can be interrupted before the reliable release arrives.
            // Both native callbacks write .alpha without checking either layer.
            gaze.dynOnCharging = ratio =>
            {
                if (WorldSession == null || GazeLayersReady(boss)) charge.Invoke(ratio);
            };
            gaze.dynOnExecute = value =>
            {
                if (WorldSession != null && !GazeLayersReady(boss))
                {
                    if (!CanUseAttack(gaze, gaze.owner, boss) || boss.life <= 0 || !boss.ready ||
                        boss._level?.lDisp?.tgSmoke == null || boss._level.scroller == null ||
                        !WorldSync.SameRuntimeObject(gaze, boss.gorgonLookAtk)) return;
                    boss.lookDarkness?.remove();
                    boss.sightCone?.remove();
                    gaze.dynOnChargeStart?.Invoke();
                    if (!GazeLayersReady(boss)) return;
                    charge.Invoke(1);
                }
                fire.Invoke(value);
            };
        };

        Hook_Medusa.medusaLookUpdate += UpdateMedusaGaze;
        Hook_Medusa.medusaLookEnd += (orig, boss) =>
        {
            if (WorldSession is not { } net) { orig(boss); return; }
            Gazes.Remove(boss);
            if (net.IsHost && !boss.destroyed && boss.life > 0)
                TrySendHostMobAttack(boss, ContactChange, false, (int)ContactSignal.StopGaze);

            // Vanilla's delayed fades dereference the boss fields for 300 ms,
            // even if an interrupt removed the layers or a new cast owns them.
            // Fade only the objects that actually belonged to this release.
            var shade = boss.lookDarkness;
            var cone = boss.sightCone;
            boss.lookDarkness = boss.sightCone = null;
            boss.sightConeHeight = 0;
            orig(boss);
            FadeGaze(boss, shade);
            FadeGaze(boss, cone);
        };
    }

    private static bool GazeLayersReady(Medusa boss) =>
        !boss.destroyed && boss._level?.lDisp?.tgSmoke != null &&
        boss.lookDarkness != null && boss.sightCone != null;

    private static void FadeGaze(Medusa boss, Graphics? layer)
    {
        if (layer?.parent == null) return;
        if (boss.destroyed || boss.tw == null) { layer.remove(); return; }
        var fade = boss.tw.create_(() => layer.alpha, v => layer.alpha = v,
            null, 0, null, 300, Ref<bool>.Null);
        fade.onEnd = () => layer.remove();
    }

    private static bool InGazeRoom(Medusa boss, dc.Entity? player)
    {
        if (player is not { destroyed: false, life: > 0 } ||
            !WorldSync.SameRuntimeObject(player._level, boss._level) ||
            WorldSync.IsEntityDownedForCombat(player) || boss._level?.map is not { } map) return false;
        var room = boss.bossRoom ?? map.getRoomAt(boss.cx, boss.cy);
        return room != null && WorldSync.SameRuntimeObject(room, map.getRoomAt(player.cx, player.cy));
    }

    private static void UpdateMedusaGaze(Hook_Medusa.orig_medusaLookUpdate orig, Medusa boss)
    {
        if (WorldSession is not { } net) { orig(boss); return; }
        if (boss.cd?.fastCheck?.get(GazeTimer) is not dc.tool._Cooldown.CdInst timer) return;
        double before = timer.frames;
        double closing = .3 * boss.cd.baseFps;
        bool local = InGazeRoom(boss, WorldSync.me);
        if (local) orig(boss);
        else if (boss.sightCone != null) boss.updateSightCone();
        if (before <= closing || boss.destroyed ||
            boss.cd.fastCheck.get(GazeTimer) is not dc.tool._Cooldown.CdInst current) return;

        // Solo shortens the gaze when the hero steps behind Medusa or looks
        // into her eyes. One player stepping behind her cannot end it for a
        // teammate still in front. Native facing tests apply stone locally.
        if (local && current.frames <= closing && WorldSync.me is { } hero &&
            (GetWorldX(hero) < GetWorldX(boss) ? -1 : 1) == boss.dir)
        {
            if (!net.IsHost && Gazes.TryGetValue(boss, out var cast))
                ReportBossVictim(boss, NetNode.GazeReport, cast.Sequence);
            return;
        }

        // A remote sprite may still be showing the previous facing. Only
        // the player's native hit test can report eye contact. Use remote
        // positions solely to determine whether anyone remains in the cone.
        if (local) current.frames = before;
        if (!net.IsHost) return;
        for (int seat = 1; seat <= CoopParty.Capacity; seat++)
        {
            var player = ResolveHostPlayerCombatEntity(seat);
            if (player != null && InGazeRoom(boss, player) &&
                (GetWorldX(player) < GetWorldX(boss) ? -1 : 1) == boss.dir) return;
        }
        current.frames = closing;
    }

    private static void ConfirmMedusaGaze(NetNode.MobAttack report)
    {
        Medusa? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(report.Index) as Medusa;
        if (boss is not { destroyed: false, ready: true, life: > 0 } || OwnsOutro(boss) ||
            !Gazes.TryGetValue(boss, out var cast) || cast.Sequence != report.AttackSeq ||
            !InGazeRoom(boss, ResolveHostPlayerCombatEntity(report.TargetUserId)) ||
            boss.cd?.fastCheck?.get(GazeTimer) is not dc.tool._Cooldown.CdInst timer) return;
        timer.frames = Math.Min(timer.frames, .3 * boss.cd.baseFps);
    }
}

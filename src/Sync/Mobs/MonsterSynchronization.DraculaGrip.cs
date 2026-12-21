using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly BossStateTable<Dooku, BloodGrip> BloodGrips = new();
    [ThreadStatic] private static Dooku? _drainingLocalGuest;

    private static void ReportBossVictim(Mob boss, string kind, int sequence)
    {
        if (sequence <= 0 || WorldSession is not { IsHost: false } net || boss.destroyed || boss.life <= 0 ||
            !TryGetMobSyncId(boss, out int id) || !TryGetCurrentLevelIdentityToken(out int gen)) return;
        net.SendMobEvents(SingleUpdate(new NetNode.MobEventUpdate(id, GetWorldX(boss), GetWorldY(boss), 0,
            SingleEvent(FormattableString.Invariant($"{kind}|{sequence}")), BuildMobStateTypeSignature(boss), gen)));
    }

    private static void StampDraculaGrip(Dooku boss, string id, int sequence, ref int seat)
    {
        if (id == OldSkillChargeCompletePacketPrefix + "grab")
        {
            if (boss.grabbedHero != null) seat = WorldSession?.id ?? seat;
            else if (boss.curAction?.Index == DookuAction.Indexes.Grab)
            {
                // A KingSkin cannot pass the native Hero cast at the end of
                // Grab. Finish the action while waiting for its actual victim.
                double delay = boss.getOldSkillInfos("grab".AsHaxeString()).lockAiAfter;
                bool keepVelocity = false;
                boss.resetAndWait(ref delay, ref keepVelocity);
            }
            BloodGrips.GetOrCreateValue(boss).Release(sequence, Environment.TickCount64);
        }
        else if (OldSkillAction(id) == "soulEater" && BloodGrips.TryGetValue(boss, out var grip))
            seat = boss.grabbedHero != null ? WorldSession?.id ?? seat :
                grip.Victims.Any ? grip.Victims.First : seat;
    }

    private static bool SkipDraculaGrip(Dooku boss, NetNode.MobAttack cue)
    {
        if (cue.SkillId == OldSkillChargeCompletePacketPrefix + "grab")
            return WorldSync.IsLocalPlayerDowned();
        if (cue.SkillId == BloodRelease)
        {
            ReleaseDraculaVictim(boss);
            return true;
        }
        return OldSkillAction(cue.SkillId) == "soulEater" && boss.grabbedHero == null;
    }

    private const string BloodRelease = "@drainEnd";

    private static void ConfirmDraculaGrip(NetNode.MobAttack report)
    {
        Dooku? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(report.Index) as Dooku;
        if (boss is not { destroyed: false, ready: true, life: > 0 } ||
            OwnsOutro(boss) || boss.curAction?.Index is not (DookuAction.Indexes.Idle or DookuAction.Indexes.Grab or DookuAction.Indexes.SoulEater) ||
            !BloodGrips.TryGetValue(boss, out var grip) ||
            ResolveHostPlayerCombatEntity(report.TargetUserId) is not { } victim ||
            !IsPreservablePlayerCombatTargetForMob(boss, victim) ||
            !grip.Confirm(report.AttackSeq, report.TargetUserId, Environment.TickCount64)) return;
        // Every confirmed player is drained by the same cast. The host may
        // already be held, or an earlier guest may have started the follow-up.
        if (boss.grabbedHero != null || boss.forcedNextAttack != null || boss.getChargingOldSkill() != null ||
            boss.curAction?.Index == DookuAction.Indexes.SoulEater) return;
        boss.forcedNextAttack = new DookuAction.SoulEater();
    }

    private static void ReleaseDraculaVictim(Dooku boss)
    {
        BloodGrips.Remove(boss);
        if (boss.grabbedHero == null) return;
        if (boss.getChargingOldSkill() is { } skill && skill.id?.ToString() == "soulEater")
            skill.interrupt();
        var hero = boss.grabbedHero;
        boss.grabbedHero = null;
        boss.forcedNextAttack = null;
        if (hero is not { destroyed: false, spr: not null }) return;
        hero.removeAllAffects(80);
        hero.spr.get_anim()?.stopWithStateAnims();
        hero.setDepth(dc.Const.Class.DP_ROOM_MAIN_HERO);
        if (!WorldSync.IsLocalPlayerDowned()) hero.unlockControls();
    }

    private static void InstallDraculaGrip()
    {
        Hook_Dooku.initSkills += (orig, boss) =>
        {
            orig(boss);
            if (boss.getOldSkill("soulEater".AsHaxeString()) is not OldMobSkill
                { dynOnCharging: { } charge, dynOnChargeComplete: { } finish } drain) return;

            // The native callback writes to a real Hero and heals Dracula in
            // the same loop. For a remote grip replay only the heal on the host.
            drain.dynOnCharging = ratio =>
            {
                if (boss.grabbedHero != null || !BloodGrips.TryGetValue(boss, out var grip) || !grip.Victims.Any)
                {
                    if (WorldSession is not { IsHost: false }) charge.Invoke(ratio);
                    else
                    {
                        var prior = _drainingLocalGuest;
                        _drainingLocalGuest = boss;
                        try { charge.Invoke(ratio); }
                        finally { _drainingLocalGuest = prior; }
                    }
                    return;
                }
                grip.Victims = LiveBossVictims(boss, grip.Victims);
                if (WorldSession is not { IsHost: true } || !grip.Victims.Any)
                {
                    drain.interrupt();
                    BloodGrips.Remove(boss);
                    if (!boss.destroyed && boss.life > 0 && !OwnsOutro(boss))
                    {
                        double delay = boss.getOldSkillInfos(drain.id).lockAiAfter;
                        bool keepVelocity = false;
                        boss.resetAndWait(ref delay, ref keepVelocity);
                        TrySendHostMobAttack(boss, BloodRelease, false, null);
                    }
                    return;
                }
                var info = boss.getOldSkillInfos(drain.id);
                if (info?.props?.tick is not double ticks || info.props.life is not double life) return;
                int count = grip.HealTicks(ratio, ticks);
                for (int i = 0; i < count; i++) boss.heal((int)(boss.maxLife * life));
                if (count > 0) QueueHostMobDirty(boss, HostMobDirtyFlags.State);
            };
            drain.dynOnChargeComplete = () =>
            {
                if (boss.grabbedHero != null || !BloodGrips.TryGetValue(boss, out var grip) || !grip.Victims.Any)
                {
                    // A delayed wind-up can leave the last tick outstanding.
                    // Native charge tracks ticks already paid, including at 1.
                    if (boss.grabbedHero != null && WorldSession is { IsHost: false } &&
                        !WorldSync.IsLocalPlayerDowned()) drain.dynOnCharging?.Invoke(1);
                    finish.Invoke();
                    return;
                }
                var delay = boss.getOldSkillInfos(drain.id).lockAiAfter * (boss.bossLevel < 3 ? 1 : boss.speedMultiplier);
                bool keepVelocity = false;
                boss.resetAndWait(ref delay, ref keepVelocity);
                BloodGrips.Remove(boss);
            };
        };
        Hook_Dooku.postUpdate += (orig, boss) =>
        {
            // A rejected or interrupted grab must not strand the real Hero
            // waiting for a drain that the host will never start.
            if (!boss.destroyed && BloodGrips.TryGetValue(boss, out var grip) && grip.LocalDeadline != 0)
            {
                if (boss.grabbedHero == null) BloodGrips.Remove(boss);
                else if (WorldSession == null || WorldSync.IsLocalPlayerDowned() || boss.life <= 0 ||
                         Environment.TickCount64 >= grip.LocalDeadline)
                    ReleaseDraculaVictim(boss);
            }
            orig(boss);
        };
        Hook_Dooku.onAffectChange += (orig, boss, id, active) =>
        {
            orig(boss, id, active);
            if (id is not (8 or 15 or 23) || boss.destroyed || WorldSession is not { IsHost: true } ||
                !BloodGrips.Remove(boss)) return;
            if (boss.forcedNextAttack?.Index == DookuAction.Indexes.SoulEater) boss.forcedNextAttack = null;
            TrySendHostMobAttack(boss, BloodRelease, false, null);
        };
        dc.Hook_Entity.heal += (orig, entity, amount) =>
        {
            if (_drainingLocalGuest != null && WorldSync.SameRuntimeObject(entity, _drainingLocalGuest)) return;
            orig(entity, amount);
        };
    }
}

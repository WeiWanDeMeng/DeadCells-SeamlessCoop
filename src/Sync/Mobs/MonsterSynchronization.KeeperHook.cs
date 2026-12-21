using dc.en;
using dc.en.mob.boss;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string KeeperHookStart = OldSkillPreparePacketPrefix + "hook";
    private const string KeeperStrike = OldSkillPreparePacketPrefix + "bigFront";
    private static readonly BossStateTable<TimeKeeper, KeeperPull> KeeperPulls = new();

    private sealed class KeeperPull
    {
        internal int Sequence;
        internal bool Returned, LocalHit;
        internal BossVictims Pending, Hits;
        internal long Deadline;
        internal NetNode.MobAttack? EarlySwing;
    }

    private static BossVictims LiveBossVictims(Mob boss, BossVictims seats)
    {
        for (int seat = 1; seat <= CoopParty.Capacity; ++seat)
            if (seats.Has(seat) && (ResolveHostPlayerCombatEntity(seat) is not { } actor ||
                !IsPreservablePlayerCombatTargetForMob(boss, actor) || WorldSync.IsEntityDownedForCombat(actor)))
                seats = seats.Without(seat);
        return seats;
    }

    private static void BeginKeeperHook(TimeKeeper boss, int sequence)
    {
        var pull = KeeperPulls.GetOrCreateValue(boss);
        pull.Sequence = sequence;
        pull.Hits = default;
        pull.Pending = WorldSession is { IsHost: true } net ?
            LiveBossVictims(boss, new BossVictims((1 << CoopParty.Capacity) - 1).Without(net.id)) : default;
        pull.LocalHit = pull.Returned = false;
        pull.EarlySwing = null;
        pull.Deadline = Environment.TickCount64 + 3000;
    }

    // A short pull may finish while a distant guest is still on the chain.
    // A caught hero starts bigFront from the native return callback, exactly
    // once and in reach. Observers play the host cue after their chain returns.
    private static bool DeferKeeperSwing(TimeKeeper boss, NetNode.MobAttack cue)
    {
        if (!KeeperPulls.TryGetValue(boss, out var pull)) return false;
        if (pull.LocalHit) return true;
        if (pull.Returned || Environment.TickCount64 > pull.Deadline || boss.hook?.isBack == true) return false;
        pull.EarlySwing = cue;
        return true;
    }

    private static void InstallKeeperHook()
    {
        Hook_TimeKeeper.initSkills += (orig, boss) =>
        {
            orig(boss);
            if (boss.hook is not { onRetractComplete: { } finish } hook) return;
            hook.onRetractComplete = caught =>
            {
                if (WorldSession is not { } net || !KeeperPulls.TryGetValue(boss, out var pull))
                {
                    finish.Invoke(caught);
                    return;
                }
                pull.Returned = true;
                pull.LocalHit = caught && !WorldSync.IsLocalPlayerDowned() &&
                    WorldSync.SameRuntimeObject(hook.hooked, WorldSync.me);
                if (pull.LocalHit)
                {
                    // The local hitbox selected this Hero, even if the original
                    // nemesis was a different player on the other side.
                    boss.nemesisTarget = hook.hooked;
                    if (net.IsHost) finish.Invoke(true);
                    else WithClientNetworkAttackReplayContext(boss, () => finish.Invoke(true));
                }
                else finish.Invoke(false);
                if (!net.IsHost)
                {
                    ReportBossVictim(boss, pull.LocalHit ? NetNode.HookReport : NetNode.HookMiss, pull.Sequence);
                    if (!pull.LocalHit && pull.EarlySwing is { } cue) TryQueueClientMobAttack(boss, cue);
                    pull.EarlySwing = null;
                    return;
                }
                if (pull.LocalHit) pull.Sequence = 0;
                pull.Deadline = Math.Min(pull.Deadline, Environment.TickCount64 + 500);
                TryKeeperFollowUp(boss, pull);
            };
        };
    }

    private static void ConfirmKeeperHook(NetNode.MobAttack report)
    {
        TimeKeeper? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(report.Index) as TimeKeeper;
        if (boss is not { destroyed: false, ready: true, life: > 0 } ||
            !KeeperPulls.TryGetValue(boss, out var pull) || !pull.Pending.Has(report.TargetUserId) ||
            pull.Sequence != report.AttackSeq || Environment.TickCount64 > pull.Deadline ||
            OwnsOutro(boss) || boss.isUnconscious()) return;
        pull.Pending = pull.Pending.Without(report.TargetUserId);
        if (report.SkillId != NetNode.HookReport) return;
        pull.Hits = pull.Hits.With(report.TargetUserId);
        if (pull.Returned) TryKeeperFollowUp(boss, pull);
    }

    private static void TryKeeperFollowUp(TimeKeeper boss, KeeperPull pull)
    {
        if (!pull.Hits.Any || pull.Sequence <= 0 || Environment.TickCount64 > pull.Deadline ||
            boss.destroyed || boss.life <= 0 || OwnsOutro(boss) || boss.isUnconscious() || boss.isDashing ||
            boss.getChargingOldSkill() != null) return;
        pull.Hits = LiveBossVictims(boss, pull.Hits);
        if (!pull.Hits.Any || ResolveHostPlayerCombatEntity(pull.Hits.First) is not { } victim) return;
        pull.Sequence = 0;
        boss.nemesisTarget = victim;
        boss.bigFrontAttk.resetCoolDown();
        boss.bigFrontAttk.prepare(null);
    }
}

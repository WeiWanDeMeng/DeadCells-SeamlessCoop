using dc.en.mob;
using dc.tool.skill;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly BossStateTable<Medusa, FrenzyStrike> Frenzies = new();

    [ThreadStatic] private static Medusa? _frenzyReplay;
    [ThreadStatic] private static bool _frenzyLanded;

    private static void ReplayFrenzy(Medusa boss, OldMobSkill skill, int sequence)
    {
        // Only the native success callback queues a follow-up synchronously
        // during execute. A dodge, a parry and a later timeout must not count.
        var previous = (_frenzyReplay, _frenzyLanded);
        _frenzyReplay = boss;
        _frenzyLanded = false;
        try
        {
            skill.execute(null);
            ReportBossVictim(boss, _frenzyLanded ? NetNode.FrenzyReport : NetNode.FrenzyMiss, sequence);
        }
        finally { (_frenzyReplay, _frenzyLanded) = previous; }
    }

    private static void TrackFrenzy(Medusa boss, int sequence)
    {
        BossVictims guests = default;
        for (int seat = 2; seat <= CoopParty.Capacity; seat++)
            if (InGazeRoom(boss, ResolveHostPlayerCombatEntity(seat))) guests = guests.With(seat);
        Frenzies.GetOrCreateValue(boss).Release(sequence, guests, Environment.TickCount64);
    }

    private static void ConfirmFrenzy(NetNode.MobAttack report)
    {
        Medusa? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(report.Index) as Medusa;
        if (boss is not { ready: true, destroyed: false, life: > 0 } || OwnsOutro(boss) ||
            !Frenzies.TryGetValue(boss, out var strike) ||
            !strike.Confirm(report.AttackSeq, report.TargetUserId,
                report.SkillId == NetNode.FrenzyReport, Environment.TickCount64)) return;
        if (strike.ProvisionalMiss > 0 && boss.frenzyMissed == strike.ProvisionalMiss)
            boss.frenzyMissed--;
    }

    private static void FinishFrenzyDecision(Hook_Medusa.orig_fixedUpdate orig, Medusa boss)
    {
        if (Frenzies.TryGetValue(boss, out var strike) && strike.Deferred)
        {
            if (WorldSession is not { IsHost: true } || boss.destroyed || !boss.ready || boss.life <= 0 ||
                OwnsOutro(boss) || boss.isUnconscious() || boss.getChargingOldSkill() != null)
                Frenzies.Remove(boss);
            else if (!strike.Awaiting(Environment.TickCount64))
            {
                strike.Deferred = false;
                boss.tryStopFrenzyAttack();
            }
        }
        orig(boss);
    }
}

using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly Dictionary<int, int> GoldTotals = new();
    [ThreadStatic] private static U28_VacuumCleaner? _applyingPickup;

    private static void InstallEvolutionHooks()
    {
        // Native createTentacles may run later than the first MOBREG. Only
        // the host builds the wave. Client replicas are attached by NetId.
        Hook_Beholder.createTentacles += (orig, boss, count, sweep) =>
        {
            if (WorldSession is { IsHost: false }) return;
            orig(boss, count, sweep);
        };
        Hook_Beholder.onTtclDeath += (orig, boss, arm) =>
        {
            if (WorldSession is not { IsHost: false }) orig(boss, arm);
        };
        Hook_BeholderTtcl.init += (orig, arm) =>
        {
            orig(arm);
            if (WorldSession is not { } net || arm._level?.boss is not Beholder boss) return;
            if (net.IsHost) MarkHostSummon(arm, boss);
            else arm.bldr = boss;
        };
        Hook_BeholderTtcl.levelUp += (orig, arm) =>
        {
            var tier = orig(arm);
            if (WorldSession is { IsHost: true } && !arm.destroyed && arm.life > 0)
            {
                Mob tracked;
                lock (Sync) tracked = CanonicalSpawnLocked(arm);
                BossHpScaling.ScalePromotion(tracked);
                ForceEnemyState(tracked);
            }
            return tier;
        };

        // Gem.pickUpByEntity has already credited this player's moneyValue.
        // Only combat evolution is shared. Never write another player's loot
        // into the amount this actor drops on death.
        Hook_U28_VacuumCleaner.updateVisual += (orig, eater, amount) =>
        {
            if (WorldSession is not { } net || WorldSync.SameRuntimeObject(eater, _applyingPickup) ||
                eater.destroyed || !TryGetMobSyncId(eater, out int id) || id <= 0)
            {
                orig(eater, amount);
                return;
            }
            if (net.IsHost) AdvanceGorger(eater, id, eater.moneyValue);
            else if (eater.moneyValue > 0 && MobRoom(eater._level) is >= 0 and var room &&
                     TryGetCurrentLevelIdentityToken(out var generation))
                net.SendGoldPickup(new(net.id, generation, room, id, eater.moneyValue));
        };
    }

    private static void ConsumeGoldPickups(NetNode net)
    {
        if (!net.TryConsumeGoldPickups(out var reports)) return;
        try
        {
            if (!TryGetCurrentLevelIdentityToken(out var generation)) return;
            foreach (var report in reports)
            {
                if (report.Generation != generation || !IsKnownRemoteHitSenderOnHost(net, report.Sender)) continue;
                Mob? actor;
                lock (Sync) actor = ResolveTrackedMobBySyncIdLocked(report.Id);
                if (actor is U28_VacuumCleaner { destroyed: false, life: > 0 } eater &&
                    report.Room == MobRoom(eater._level))
                    AdvanceGorger(eater, report.Id, report.Total);
            }
        }
        finally { NetNode.ReleaseConsumedList(reports); }
    }

    private static void AdvanceGorger(U28_VacuumCleaner eater, int id, int total)
    {
        int delta = GoldPickup.Advance(GoldTotals, id, total);
        if (delta <= 0 || eater.life <= 0) return;
        int before = eater.maxLife;
        RunNativeGrowth(eater, total, delta);
        Mob tracked;
        lock (Sync) tracked = CanonicalSpawnLocked(eater);
        BossHpScaling.ScaleGrowth(tracked, before);
        ForceEnemyState(tracked);
    }

    private static void RunNativeGrowth(U28_VacuumCleaner eater, int total, int delta)
    {
        var previous = _applyingPickup;
        int local = eater.moneyValue;
        try
        {
            _applyingPickup = eater;
            eater.moneyValue = total;
            eater.updateVisual(ref delta);
        }
        finally
        {
            eater.moneyValue = local;
            _applyingPickup = previous;
        }
    }

    private static int GorgerTier(U28_VacuumCleaner eater) =>
        eater.upgradeMultiplier >= 2 ? 3 : eater.upgradeMultiplier > 1 ? 2 : 1;

    private static string AppendEnemyStage(Mob mob, string payload)
    {
        if (mob is SewerTtcl sewer)
            return new EnemyStage(sewer.bLevel, 0).Append(payload);
        if (mob is BeholderTtcl arm)
            return new EnemyStage(arm.bLevel, arm.sweepEnable ? 1 : 0).Append(payload);
        if (mob is U28_VacuumCleaner eater && GorgerTier(eater) > 1 &&
            TryGetMobSyncId(mob, out int id) && GoldTotals.TryGetValue(id, out int total))
            return new EnemyStage(GorgerTier(eater), total).Append(payload);
        return payload;
    }

    // Native promotion can replace the sprite, hitbox, resistances and HP.
    // Always run before applying this same snapshot's authoritative health.
    private static void ApplyEnemyStage(Mob mob, string? payload)
    {
        if (mob is not (SewerTtcl or BeholderTtcl or U28_VacuumCleaner) || mob.destroyed ||
            mob.life <= 0 || mob.spr == null || !EnemyStage.TryRead(payload, out var stage)) return;
        switch (mob)
        {
            case SewerTtcl sewer when sewer.bLevel != stage.Tier:
                sewer.bLevel = stage.Tier - 1;
                sewer.levelUp();
                break;
            case BeholderTtcl arm:
                if (stage.Extra == 1 && !arm.sweepEnable) arm.enableSweep();
                if (arm.bLevel < stage.Tier)
                {
                    arm.bLevel = stage.Tier - 1;
                    arm.levelUp();
                    TryLockClientMobAiAuthority(arm);
                }
                break;
            case U28_VacuumCleaner eater when stage.Extra > 0:
                for (int i = GorgerTier(eater); i < stage.Tier; i++)
                    RunNativeGrowth(eater, stage.Extra, 0);
                break;
        }
    }
}

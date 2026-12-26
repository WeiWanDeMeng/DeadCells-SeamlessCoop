using System.Globalization;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.hl.types;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using AttackData = dc.tool.atk.AttackData;
using Perks = NetNode.ExecutionPerks;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal static class CollectorFight
{
    private const string Dropped = "cf:drop:";
    private const string Returned = "cf:back:";
    internal const int Elixir = 44;
    internal const int Drinking = 29360128;

    internal static bool CanDisarm(Perks perks, int drinks, bool held, bool drinking, bool healing, bool success) =>
        (perks & Perks.CollectorDirect) != 0 && drinks >= 4 && held && drinking && healing && success;

    internal static bool Empowered(Perks perks, int phase, bool held) =>
        phase == 4 && !held && (perks & (Perks.CollectorDirect | Perks.CollectorBuff)) ==
            (Perks.CollectorDirect | Perks.CollectorBuff);

    // prepareDrink increments drinkPhase even if the player missed a window.
    // Do not send the counter ahead of a room change: switchRoom reads it.
    internal static string? DropState(int phase, int drinks, bool held) =>
        phase == 4 && drinks >= 4 && !held ? Dropped + drinks.ToString(CultureInfo.InvariantCulture) : null;

    // The second room can be visited repeatedly. Only a completed visit
    // can return its matching replica to combat.
    internal static string? ReturnState(int wave, bool safe) =>
        wave > 0 && !safe ? Returned + wave.ToString(CultureInfo.InvariantCulture) : null;

    internal static bool MatchesReturn(string token, int wave, bool safe) =>
        safe && wave > 0 && Counter(token, Returned) == wave;

    internal static int ReadDropState(string token)
    {
        int drinks = Counter(token, Dropped);
        return drinks >= 4 ? drinks : 0;
    }

    private static int Counter(string token, string prefix) =>
        token.StartsWith(prefix, StringComparison.Ordinal) &&
        int.TryParse(token.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            ? value : 0;
}

public partial class MobsSynchronization
{
    private sealed class PendingFlask { internal int Drinks; }
    private static readonly ConditionalWeakTable<Mob, PendingFlask> PendingFlasks = new();
    [ThreadStatic] private static Collector? _replayingFlask;

    private static Perks CollectorPerks(Mob mob, AttackData attack)
    {
        if (mob is not Collector || attack.source is not Hero { destroyed: false, life: > 0 } hero ||
            !WorldSync.SameRuntimeObject(hero, WorldSync.me)) return Perks.None;
        return Perks.CollectorDirect | (hero.hasAffect(CollectorFight.Elixir) ? Perks.CollectorBuff : Perks.None);
    }

    private static bool IsGuestCollectorHit(Collector boss, AttackData attack, out Perks perks)
    {
        var hit = _guestImpact;
        perks = hit.Perks;
        return WorldSession is { IsHost: true } && WorldSync.SameRuntimeObject(hit.Target, boss) &&
               WorldSync.SameRuntimeObject(hit.Attack, attack);
    }

    // The native reduction and execution tests inspect the length of the hero's
    // elixir stack. Only these synchronous queries see a private stack. Never
    // give the host the guest's item, run affect callbacks or change a save.
    private static T WithElixirView<T>(Hero hero, bool empowered, Func<T> query)
    {
        if (hero.hasAffect(CollectorFight.Elixir) == empowered) return query();
        var original = hero.affects;
        if (original?.getDyn(CollectorFight.Elixir) is not ArrayObj stack) return query();
        var view = original.copy();
        var marker = stack.copy();
        if (empowered) marker.push(new virtual_a_t_uniqId_val_ { a = CollectorFight.Elixir, t = 1.0 });
        else marker.splice(0, marker.length);
        view.setDyn(CollectorFight.Elixir, marker);
        hero.affects = view;
        try { return query(); }
        finally { hero.affects = original; }
    }

    private static void InstallCollectorSync()
    {
        // Opening an add door runs unlockAi even on replicas. Do not let
        // a late registration or local kill start another wave, heal or room.
        Hook_Collector.behaviourAi += (orig, boss) =>
        {
            if (GetClientBossReplica(boss) == null) orig(boss);
        };
        Hook_Collector.backToFight += (orig, boss) =>
        {
            orig(boss);
            if (WorldSession is { IsHost: true } && !boss.destroyed) ForceEnemyState(boss);
        };
        Hook_Collector.getDamageReduction += (orig, boss, attack) =>
        {
            if (!IsGuestCollectorHit(boss, attack, out var perks) || boss._level?.game?.hero is not { } hero)
                return orig(boss, attack);
            return WithElixirView(hero, CollectorFight.Empowered(perks, boss.phase, boss.hasDrink),
                () => orig(boss, attack));
        };
        Hook_Collector.checkForExecute += (orig, boss, attack) =>
        {
            if (!IsGuestCollectorHit(boss, attack, out var perks))
            {
                orig(boss, attack);
                return;
            }
            if (!CollectorFight.Empowered(perks, boss.phase, boss.hasDrink) ||
                boss._level?.game?.hero is not { } hero) return;
            // Collector.checkForExecute requires a Hero before it delegates
            // to Mob.checkForExecute, which already reads the guest's perks.
            var source = attack.source;
            try
            {
                attack.source = hero;
                WithElixirView(hero, true, () => { orig(boss, attack); return true; });
            }
            finally { attack.source = source; }
        };
        Hook_Collector.applyAttackResult += (orig, boss, attack) =>
        {
            if (IsCosmeticStrike(attack)) return;
            orig(boss, attack);
            // Native applyAttackResult only recognizes a local Hero. Test the
            // same window on the host for a remote player, after applying HP.
            if (!boss.destroyed && !OwnsOutro(boss) && IsGuestCollectorHit(boss, attack, out var perks) &&
                CollectorFight.CanDisarm(perks, boss.drinkPhase, boss.hasDrink,
                    boss.cd.fastCheck.exists(CollectorFight.Drinking), boss.powerHeal != null, attack.isSuccess()))
                boss.loseDrink();
        };
        Hook_Collector.loseDrink += (orig, boss) =>
        {
            var net = WorldSession;
            if (net is { IsHost: false } && !WorldSync.SameRuntimeObject(_replayingFlask, boss)) return;
            orig(boss);
            if (net is { IsHost: true } && !boss.destroyed) ForceEnemyState(boss);
        };
        Hook_Collector.endDrinkPhase += (orig, boss, reload) =>
        {
            // AI-locked replicas did not create the healing power. Vanilla's
            // reload path performs all cleanup without dereferencing it.
            if (WorldSync.SameRuntimeObject(_replayingFlask, boss) && boss.powerHeal == null)
            {
                bool skipPower = true;
                orig(boss, Ref<bool>.From(ref skipPower));
            }
            else orig(boss, reload);
        };
        Hook_Collector.postUpdate += (orig, boss) =>
        {
            orig(boss);
            if (!boss.destroyed && boss.phase == 4 && boss.hasDrink && WorldSession is { IsHost: false } &&
                GetClientBossReplica(boss) is { } replica && PendingFlasks.TryGetValue(replica, out var flask))
                TryDropReplicaFlask(boss, replica, flask.Drinks);
        };
    }

    private static bool CollectorFinisher(Collector collector, AttackData attack, Func<bool> native)
    {
        // Keep the base boss death signal and the native life restoration for
        // an invalid finisher. A ghost cannot pass the final Hero type test.
        bool guest = IsGuestCollectorHit(collector, attack, out var perks) && attack.source is not Hero &&
            CollectorFight.Empowered(perks, collector.phase, collector.hasDrink);
        bool prevented = native();
        if (guest && !collector.destroyed && !OwnsOutro(collector)) collector.onLastHit();
        return prevented;
    }

    internal static void AppendCollectorState(List<string> parts, Mob mob)
    {
        if (mob is not Collector boss) return;
        if (CollectorFight.ReturnState(boss.stepPhase2, boss.isSafe) is { } wave)
            parts.Add(wave);
        if (CollectorFight.DropState(boss.phase, boss.drinkPhase, boss.hasDrink) is { } token)
            parts.Add(token);
    }

    internal static void ApplyCollectorState(Mob mob, string[] parts)
    {
        if (mob is not Collector boss || GetClientBossReplica(boss) is not { } replica || OwnsOutro(boss)) return;
        int drinks = 0;
        foreach (var token in parts)
        {
            if (CollectorFight.MatchesReturn(token, boss.stepPhase2, boss.isSafe) &&
                !WorldSync.IsLocalBossIntroCineActive())
            {
                if (boss.phase == 2) boss.backToFight();
                else
                {
                    // switchRoom won the race. Do not teleport back to the
                    // add room or play its camera tween over the new arena.
                    boss.isSafe = false;
                    boss.cameraTrackingDisabled = false;
                    boss.removeAllAffects(5);
                }
            }
            drinks = Math.Max(drinks, CollectorFight.ReadDropState(token));
        }
        if (drinks == 0 || !boss.hasDrink) return;
        // A full snapshot can overtake switchRoom. Only the native room
        // transition moves the hero and determines where the item may land.
        PendingFlasks.GetOrCreateValue(replica).Drinks = drinks;
        TryDropReplicaFlask(boss, replica, drinks);
    }

    private static void TryDropReplicaFlask(Collector boss, Mob replica, int drinks)
    {
        if (RunResume.WaitingForWorld || boss.phase != 4 || !boss.hasDrink || OwnsOutro(boss) || boss._level?.game?.hero == null ||
            WorldSync.IsLocalBossIntroCineActive()) return;
        var previous = _replayingFlask;
        try
        {
            _replayingFlask = boss;
            boss.drinkPhase = drinks;
            boss.loseDrink();
            PendingFlasks.Remove(replica);
        }
        finally { _replayingFlask = previous; }
    }
}

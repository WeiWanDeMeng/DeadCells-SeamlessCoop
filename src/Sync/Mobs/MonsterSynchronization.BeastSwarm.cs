using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using HaxeProxy.Runtime;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The elder form goes far outside targeting range while flying across
    // the arena. These skills read a selected floor or the arena itself.
    // A stale player target must not swallow the descent or the return
    // to the foreground. Grabs and targeted attacks keep their normal gates.
    private static bool HasBeastAnchor(Mob owner, string id)
    {
        if (owner is not DookuBeast { ready: true, head.destroyed: false, sprite.anim: not null } boss ||
            !IsInitializedArenaActor(boss) || boss._level?.fx == null) return false;
        return id switch
        {
            "screenFlight" => Flights.TryGetValue(boss, out var path) &&
                              path.Selected is { destroyed: false, enabled: true },
            "platformStomp" or "platformStompFromBg" => boss.targetStpPf is { destroyed: false, enabled: true },
            "phaseAttack" or "phaseAttackEnd" or "wallRocks" => true,
            "batVolley" => Swarms.TryGetValue(boss, out var wave) && wave.ChargeSeed >= 0,
            _ => false
        };
    }

    private sealed class SwarmCast
    {
        internal int ChargeSeed = -1, Sequence;
        internal HlAction? Launch;
    }

    private static readonly BossStateTable<DookuBeast, SwarmCast> Swarms = new();

    private static bool PrepareSwarm(Hook_OldMobSkill.orig_prepare orig, OldMobSkill skill, DookuBeast boss,
        int? data, NetNode net)
    {
        // The wind-up picks a side once, before hiding the head and setting
        // the attack animation. Preserve the replica's unrelated RNG stream.
        var state = Swarms.GetOrCreateValue(boss);
        var rng = boss.rseed;
        if (rng == null) return false;
        if (net.IsHost)
        {
            state.ChargeSeed = (int)rng.seed;
            bool prepared = orig(skill, data);
            if (prepared) TrySendHostMobAttack(boss, OldSkillPreparePacketPrefix + "batVolley", false, null);
            return prepared;
        }
        if (state.ChargeSeed < 0) return false;
        var saved = rng.seed;
        rng.seed = state.ChargeSeed;
        try { return orig(skill, data); }
        finally { rng.seed = saved; }
    }

    // The launch is an animation callback, sometimes canceled by the next
    // phase. Send one permutation per actual wave, not one packet per bat.
    private static void TrackSwarm(DookuBeast boss, int sequence)
    {
        if (sequence <= 0 || boss.onLastAnimEnd is not { } launch) return;
        boss.onLastAnimEnd = () =>
        {
            try
            {
                if (WorldSession is not { IsHost: true } || boss.destroyed || boss.life <= 0 || OwnsOutro(boss) ||
                    boss.rseed is not { } rng ||
                    boss.batVolleySpawnOrder is not { length: > 0 and <= BeastSwarm.MaxRows } order) return;
                var slots = new int[order.length];
                for (int i = 0; i < slots.Length; i++)
                    slots[i] = order.getDyn(i) is int lane ? lane : -1;
                if (BeastSwarm.Encode(sequence, slots) is { } packet)
                    TrySendHostMobAttack(boss, packet, false, (int)rng.seed + 1);
            }
            finally { launch.Invoke(); }
        };
    }

    private static void CaptureSwarm(DookuBeast boss, OldMobSkill skill, int sequence)
    {
        var state = Swarms.GetOrCreateValue(boss);
        state.Launch = null;
        skill.execute(null);
        if (boss.destroyed || sequence <= 0 || boss.onLastAnimEnd == null) return;
        state.Sequence = sequence;
        state.Launch = boss.onLastAnimEnd;
        boss.onLastAnimEnd = null;
    }

    private static void ReleaseSwarm(DookuBeast boss, NetNode.MobAttack cue)
    {
        if (cue.Data is not > 0 || !HasBeastAnchor(boss, "batVolley") ||
            !DoesLevelMatchCurrentIdentityLocked(boss._level) || boss.rseed is not { } rng ||
            boss.batVolleySpawnOrder is not { } order || boss.aerialSpawnPos is not { length: >= 2 } ||
            !Swarms.TryGetValue(boss, out var state) || state.Launch is not { } launch ||
            !BeastSwarm.TryRead(cue.SkillId, state.Sequence, order.length, out var rows)) return;
        state.Launch = null;
        var saved = rng.seed;
        for (int i = 0; i < rows.Length; i++) order.setDyn(i, rows[i]);
        rng.seed = cue.Data.Value - 1;
        try { WithClientNetworkAttackReplayContext(boss, () => launch.Invoke()); }
        finally { rng.seed = saved; }
    }
}

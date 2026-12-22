using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.skill;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// These three wind-ups only draw particles while their native charge ticks.
// A replica can stop charging independently (stun, freeze or culling). Keep
// visual progress separate from the host's existing, immediate release.
internal sealed class SpikeTelegraph(int sequence)
{
    private const int Mask = 0x0fffffff;
    private int _shown, _pending;
    internal bool Active { get; private set; } = sequence > 0;

    // The first native particle needs floor(5 * intensity) >= 1.
    // The Collector raises its ! with 0.32 seconds left, not on release.
    internal static int Stage(double ratio, bool collector, double left)
    {
        if (collector ? left <= .32 : ratio >= .68) return ratio >= .86 ? 4 : 3;
        return ratio >= .45 ? 2 : ratio >= .22 ? 1 : 0;
    }

    internal int Observe(int stage)
    {
        if (!Active || stage <= _shown) return 0;
        _shown = stage;
        return ((sequence & Mask) << 3) | stage;
    }

    internal void Receive(int value)
    {
        int step = value & 7;
        if (Active && value >> 3 == (sequence & Mask) && step is >= 1 and <= 4 && step > _pending)
            _pending = step;
    }

    // Coalesce arrivals until the game gets a frame. When the release is
    // in the same batch it wins, so stale indicators cannot follow a hit.
    internal int Take()
    {
        if (!Active || _pending <= _shown) return 0;
        return _shown = _pending;
    }

    internal void End(int release = 0)
    {
        // MovementOrder may discard a duplicate release from the previous
        // cast. Do not let it turn off the new warning before that check.
        if (release <= 0 || release > sequence) Active = false;
    }
}

public partial class MobsSynchronization
{
    private const string SpikePulse = "@spikeFx";
    private const string StompStart = OldSkillPreparePacketPrefix + "bigStomp";
    private const string StompRelease = OldSkillExecutePacketPrefix + "bigStomp";

    private sealed class SpikeCast(int sequence, OldSkill? skill)
    {
        internal readonly SpikeTelegraph Telegraph = new(sequence);
        internal readonly OldSkill? Skill = skill;
    }

    private static readonly ConditionalWeakTable<Mob, SpikeCast> SpikeWarnings = new();

    [ThreadStatic] private static Earthquaker? _groundWindup;

    private static void InstallGroundWindups()
    {
        // cc4 calls lookAt during the same callback that lays down the
        // warning tiles. The target can have crossed the caster meanwhile.
        Hook_Mob.lookAt += (orig, mob, target) =>
        {
            if (_groundWindup != null && WorldSync.SameRuntimeObject(mob, _groundWindup)) return;
            orig(mob, target);
        };
    }

    private static bool IsGroundStrike(Mob mob, string name) =>
        mob is Earthquaker && name == "cc4" || mob is Stomper && name == "cc";

    private static void PrepareGroundStrike(Mob mob, OldSkill skill, ClientMobAttackIntent intent)
    {
        var previous = _groundWindup;
        _groundWindup = mob as Earthquaker;
        try
        {
            // A chained Stomper hit flips its facing inside charge-start.
            if (intent.AttackDir is -1 or 1)
                mob.dir = mob is Stomper && intent.Data.HasValue ? -intent.AttackDir : intent.AttackDir;
            skill.prepare(intent.Data);
        }
        finally { _groundWindup = previous; }
    }

    private static void BeginSpikeWarning(Mob mob, int sequence, OldSkill? skill = null)
    {
        SpikeWarnings.Remove(mob);
        if (sequence > 0) SpikeWarnings.Add(mob, new SpikeCast(sequence, skill));
    }

    private static void EndSpikeWarning(Mob mob, int release = 0)
    {
        if (SpikeWarnings.TryGetValue(mob, out var cast)) cast.Telegraph.End(release);
    }

    private static bool AlignStomp(Collector boss, NetNode.MobAttack cue)
    {
        if (!boss.ready || !CanUpdateCharge(boss) || !IsInHeroRoom(boss) ||
            !ValidSkillOrigin(boss, cue)) return false;
        var foot = MobFoot.FromPixels(cue.X, cue.Y);
        // Do not move the boss back to a previous observatory arena.
        if (Math.Abs(foot.Cy - boss.cy) > 6) return false;
        // Immediately after a laser the host can begin charging a tile
        // above the floor. Entity.get_pf projects down to the walkable
        // row. Never reject this wind-up just because it isn't resting.
        if (cue.SkillId == StompStart) return true;
        var floor = boss.get_pf();
        int row = boss._level.map.getGroundY(foot.Cx, foot.Cy);
        if (floor != null && floor.walkY == row &&
            foot.Cx >= floor.left && foot.Cx < floor.left + floor.wid) return true;
        if (!MobPlacement.Resting(new LevelTerrain(boss._level.map), foot, out var feet)) return false;
        boss.setPosCase(feet.Cx, feet.Cy, feet.Xr, feet.Yr);
        return boss.get_pf() != null;
    }

    private static void WatchSpikeCharge(Mob owner, OldSkill skill)
    {
        if (skill.dynOnCharging is not { } draw) return;
        skill.dynOnCharging = ratio =>
        {
            if (WorldSession is not { } net)
            {
                draw.Invoke(ratio);
                return;
            }
            // The native stomp dereferences get_pf() on every tile.
            if (owner is Collector && (!CanUpdateCharge(owner) || owner.get_pf() == null)) return;
            Mob mob;
            lock (Sync) mob = ClientReplicaLocked(owner);
            if (SpikeWarnings.TryGetValue(mob, out var state) &&
                (net.IsHost || WorldSync.SameRuntimeObject(state.Skill, skill)))
            {
                if (!net.IsHost && !state.Telegraph.Active) return;
                int stage = SpikeTelegraph.Stage(ratio, mob is Collector, skill.framesToSec(skill.chargeF));
                int pulse = state.Telegraph.Observe(stage);
                if (net.IsHost && pulse > 0) TrySendHostMobAttack(mob, SpikePulse, false, pulse);
            }
            draw.Invoke(ratio);
        };
    }

    private static void UpdateSpikeWarning(Mob mob)
    {
        if (!SpikeWarnings.TryGetValue(mob, out var state) || state.Telegraph.Take() is not (> 0 and var step) ||
            state.Skill is not { destroyed: false, dynOnCharging: { } draw } skill ||
            !CanUpdateCharge(mob) || !CanUseAttack(skill, skill.owner, mob) ||
            IsSyncQuiescedForTransition() || !IsInHeroRoom(mob) || !DoesLevelMatchCurrentIdentityLocked(mob._level) ||
            IsMobCulledLocally(mob) && !IsInitializedArenaActor(mob)) return;
        if (mob is Collector boss && (!boss.ready || boss.get_pf() == null ||
            !WorldSync.SameRuntimeObject(boss.bigStompSkill, skill))) return;
        if (mob is U28_VacuumCleaner && (!TryGetMobOldSkill(mob, "groundSpikes", out var current) ||
            !WorldSync.SameRuntimeObject(current, skill))) return;

        // Invoke only the visual callback, never prepare/complete/execute.
        // A locally interrupted stomp has chargeF <= 0, which would fire
        // its ! too early. Present the host's progress only while drawing.
        double saved = skill.chargeF;
        try
        {
            if (mob is Collector) skill.chargeF = step >= 3 ? 0 : skill.chargeMaxF;
            draw.Invoke(step switch { 1 => .22, 2 => .45, 3 => .68, _ => .86 });
        }
        finally { skill.chargeF = saved; }
    }
}

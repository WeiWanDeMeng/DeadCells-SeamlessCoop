using dc.en.mob;
using dc.hl.types;
using dc.tool.skill;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// Spiker chooses the floor once, at the start of the wind-up. The two
// boundary bolts, the dirt particles and the eventual spikes use this strip.
internal readonly record struct SpikeStrip(int Left, int Right, int Row)
{
    // 14 bits for the first column, 13 for the row and 4 for the cell count.
    // Zero is reserved for an absent payload.
    internal int Encode() =>
        Left is >= 0 and < 16384 && Row is >= 0 and < 8192 &&
        Right >= Left && Right - Left < 13
            ? (Left << 17) | (Row << 4) | (Right - Left + 1) : 0;

    internal static bool TryRead(int? data, int width, int height, out SpikeStrip strip)
    {
        int value = data.GetValueOrDefault();
        int left = value >> 17, row = (value >> 4) & 8191, count = value & 15;
        strip = new(left, left + count - 1, row);
        return value > 0 && count is >= 1 and <= 13 && strip.Right < width && row + 1 < height;
    }
}

public partial class MobsSynchronization
{
    private const string SpikeStart = OldSkillPreparePacketPrefix + "spikes";
    private const string SpikeRelease = OldSkillChargeCompletePacketPrefix + "spikes";
    private const string GorgerStart = OldSkillPreparePacketPrefix + "groundSpikes";
    private const string GorgerRelease = OldSkillChargeCompletePacketPrefix + "groundSpikes";

    // The native charge, warning and release share two one-element arrays.
    // Keep the original attack, including its platform and dodge checks.
    private static (ArrayObj Points, ArrayObj Floors)? GorgerTarget(OldSkill skill)
    {
        if (skill.dynOnChargeStart?.Target is not Hashlink.UnsafeUtilities.DelegateInfo { self: { } closure } ||
            closure.GetType().GetField("first")?.GetValue(closure) is not Hashlink.Proxy.Values.HashlinkEnum env ||
            env.CurrentConstruct.ParamsCount != 4 ||
            env[2] is not Hashlink.Proxy.Objects.HashlinkObject points || points.Type.ToString() != "hl.types.ArrayObj" ||
            env[3] is not Hashlink.Proxy.Objects.HashlinkObject floors || floors.Type.ToString() != "hl.types.ArrayObj")
            return null;
        return (points.AsHaxe<ArrayObj>(), floors.AsHaxe<ArrayObj>());
    }

    private static int GorgerAim(U28_VacuumCleaner mob) =>
        TryGetMobOldSkill(mob, "groundSpikes", out var skill) &&
        GorgerTarget(skill) is { Points.length: 1 } target &&
        target.Points.getDyn(0) is dc.tool.CPoint point ? SkillCell(point.cx, point.cy) : 0;

    private static void ReplayGorgerSpikes(U28_VacuumCleaner mob, ClientMobAttackIntent intent)
    {
        if (!CanUpdateCharge(mob) || !IsInHeroRoom(mob) ||
            !TryGetMobOldSkill(mob, "groundSpikes", out var raw) || raw is not OldMobSkill skill ||
            !CanUseAttack(skill, skill.owner, mob) || GorgerTarget(skill) is not { } target ||
            !ReadSkillCell(mob, intent.Data, out int x, out int y) || y == 0) return;

        // CPoint is on the floor tile. The platform grid is indexed by
        // the walkable tile immediately above it, as in Entity.get_pf.
        var map = mob._level.map;
        int index = (y - 1) * map.wid + x;
        if (map.platformGrid is not { } grid || (uint)index >= grid.length ||
            grid.getDyn(index) is not dc.level.Platform platform || platform.walkY != y - 1) return;

        RegisterClientNetworkAttackExecuted(mob);
        TryWakeMobForForcedSimulation(mob);
        TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
        lock (Sync) clientQueuedOldSkillMarkers.Remove(mob);
        bool prepare = intent.SkillId == GorgerStart;
        if (prepare)
        {
            skill.resetCoolDown();
            if (skill.chargeF > 0) skill.resetCharge();
            if (!skill.prepare(null))
            {
                EndSpikeWarning(mob);
                return;
            }
            BeginSpikeWarning(mob, intent.ReleaseSequence, skill);
        }
        // Never move the target to reconstruct the cast. The target can
        // already be on a different platform by the time this arrives.
        target.Points.setDyn(0, new dc.tool.CPoint(x, y));
        target.Floors.setDyn(0, platform);
        if (intent.AttackDir is 1 or -1) mob.dir = intent.AttackDir;
        if (!prepare) ReplayHostRelease(mob, "groundSpikes", skill, null, intent.AttackDir, intent.ReleaseSequence);
    }

    private static void ReplaySpikes(Spiker mob, ClientMobAttackIntent intent)
    {
        if (!CanUpdateCharge(mob) || !IsInHeroRoom(mob) || mob._level?.map is not { } map ||
            !SpikeStrip.TryRead(intent.Data, map.wid, map.hei, out var strip) ||
            !TryGetMobOldSkill(mob, "spikes", out var raw) || raw is not OldMobSkill skill ||
            !CanUseAttack(skill, skill.owner, mob)) return;

        RegisterClientNetworkAttackExecuted(mob);
        TryWakeMobForForcedSimulation(mob);
        TrySetClientMobAttackTarget(mob, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
        lock (Sync) clientQueuedOldSkillMarkers.Remove(mob);
        if (intent.SkillId == SpikeStart)
        {
            // A late previous release can leave a few frames of cooldown.
            // Only replace the targeting part of this particular preparation.
            // The native charging callback still draws each warning particle.
            skill.resetCoolDown();
            if (skill.chargeF > 0) skill.resetCharge();
            var start = skill.dynOnChargeStart;
            skill.dynOnChargeStart = () =>
            {
                (mob.left, mob.right, mob.tcy) = (strip.Left, strip.Right, strip.Row);
                mob.skewTimer = 0;
                skill.playChargeSfx(null, null, Ref<bool>.Null, Ref<double>.Null, null);
                double x = GetWorldX(mob), y = GetWorldY(mob) - mob.hei * .5;
                void MarkEdge(int column) => mob._level.fx.lightningBolt(x, y, column * PixelsPerCase,
                    (strip.Row + 1) * PixelsPerCase, 20, 13277009, 10766406, null, null, null);
                MarkEdge(strip.Left);
                MarkEdge(strip.Right + 1);
            };
            try
            {
                if (skill.prepare(null)) BeginSpikeWarning(mob, intent.ReleaseSequence, skill);
                else EndSpikeWarning(mob);
            }
            finally { if (!skill.destroyed) skill.dynOnChargeStart = start; }
            return;
        }

        // The native impact tests each opponent on the marked floor. It
        // needs neither a fresh target nor a second charge-start callback.
        (mob.left, mob.right, mob.tcy) = (strip.Left, strip.Right, strip.Row);
        ReplayHostRelease(mob, "spikes", skill, null, intent.AttackDir, intent.ReleaseSequence);
    }
}

using System.Runtime.CompilerServices;
using dc.en;
using dc.en.gr;
using dc.en.inter;
using dc.en.mob;
using dc.pr;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string MushroomRoomEvent = "nunchuckPanCine";
    private const string MushroomDropEvent = "@pitcher:drop";
    private const string MushroomRelease = OldSkillChargeCompletePacketPrefix + "throwHardy";

    private static bool PlayingMushroomIntro(Mob mob) =>
        mob is NunchuckPitcher or NunchuckThrowableMushroom &&
        mob._level?.game?.curCine is dc.cine.NunchuckPanIntro { destroyed: false };

    private static (NunchuckPitcher?, NunchuckThrowableMushroom?) FindMushroomPair(Level level)
    {
        NunchuckPitcher? big = null;
        NunchuckThrowableMushroom? small = null;
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Mob { destroyed: false, life: > 0 } actor) continue;
            if (actor is NunchuckPitcher pitcher) big = pitcher;
            if (actor is NunchuckThrowableMushroom mushroom) small = mushroom;
            if (big != null && small != null) break;
        }
        return (big, small);
    }

    private static void InstallMushroomHooks()
    {
        // This is the last instruction of the native intro before disposal.
        // Use the trigger's fixed cell, never the mushroom's moving position.
        Hook_NunchuckThrowableMushroom.onCineEnd += (orig, small) =>
        {
            orig(small);
            if (WorldSession is not { } net || small._level is not { } level ||
                level.entities is not { } entities) return;
            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not HiddenTrigger { used: true, destroyed: false } trigger ||
                    trigger.genericEventId?.ToString() != MushroomRoomEvent) continue;
                net.SendWorldSpawn(new(ComputeLevelIdentityToken(level),
                    new(WorldSpawnKind.MushroomRoom, trigger.cx, trigger.cy), MobRoom(level)));
                return;
            }
        };

        // A pitcher picks its partner in grabHardy and releases it in the
        // charge callback, before OldMobSkill.execute. Never enter the native
        // grenade constructor with a missing or already launched partner.
        Hook_Pitcher.initSkills += (orig, pitcher) =>
        {
            orig(pitcher);
            var skill = pitcher.throwHardyAtk;
            if (skill == null) return;
            bool HasPartner() => WorldSession == null || (!pitcher.destroyed && pitcher._level != null &&
                pitcher.tHardy is { destroyed: false, life: > 0, inHand: true, launching: false } held &&
                WorldSync.SameRuntimeObject(held._level, pitcher._level));
            if (skill.dynOnChargeComplete is { } complete)
                skill.dynOnChargeComplete = () =>
                {
                    // The local timer can finish before a host interrupt arrives.
                    // Creating a grenade here would make the cancelled throw hurt.
                    if (WorldSession is { IsHost: false } && !WorldSync.SameRuntimeObject(skill, _bossRelease)) return;
                    if (!HasPartner()) return;
                    var previous = s_launch;
                    s_launch = s_throws.GetOrCreateValue(pitcher);
                    try { complete.Invoke(); }
                    finally { s_launch = previous; }
                };
            // The interrupt callback also dereferences tHardy, to put it back down.
            if (skill.dynOnInterrupt is { } interrupt)
                skill.dynOnInterrupt = elapsed =>
                {
                    if (!HasPartner()) return;
                    if (WorldSession is { IsHost: true } && TryGetMobSyncId(pitcher.tHardy, out int partner))
                        TrySendHostMobAttack(pitcher, MushroomDropEvent, false, partner);
                    interrupt.Invoke(elapsed);
                };
        };

        // Vanilla samples a moving target during the wind-up. A delayed
        // replica can sample a different tile even with the right partner.
        Hook_EnemyGrenadeHardy.throwUsingFakePhysics += (orig, grenade, x, y) =>
        {
            if (s_launch is { } state && WorldSession is { } net)
            {
                if (net.IsHost) state.Target = new((int)x, (int)y);
                else if (state.Target is { } target) (x, y) = (target.X, target.Y);
            }
            orig(grenade, x, y);
        };
    }

    private static void ActivateMushroomRoom(NetNode net, Level level, HiddenTrigger trigger, WorldSpawnPulse pulse)
    {
        if (!trigger.used)
        {
            var (big, small) = FindMushroomPair(level);
            trigger.used = true;
            // Do not walk a distant player through the scene. Reproduce just
            // the reveal and AI hand-off. The original deaths still award loot.
            if (small != null)
            {
                small.unlockAi();
                small.removeAllAffects(5);
            }
            if (big != null)
            {
                big.forceReveal();
                if (net.IsHost)
                {
                    TryWakeMobForForcedSimulation(big);
                    TryAssignHostAttackTarget(big);
                }
                big.onCineEnd();
            }
        }
        // If the host is watching too, its own end callback confirms the fight.
        if (net.IsHost && level.game.curCine is not dc.cine.NunchuckPanIntro { destroyed: false })
            net.SendWorldSpawn(pulse);
    }

    private sealed class MushroomThrow
    {
        public int Partner;
        public ShrineCell? Target;
    }
    [ThreadStatic] private static MushroomThrow? s_launch;
    private static readonly ConditionalWeakTable<Pitcher, MushroomThrow> s_throws = new();

    private static int EncodeMushroomThrow(Pitcher pitcher, ref string packet)
    {
        var state = s_throws.GetOrCreateValue(pitcher);
        if (packet != MushroomRelease)
        {
            state.Target = null;
            state.Partner = pitcher.tHardy is { destroyed: false } small && TryGetMobSyncId(small, out var id) ? id : 0;
        }
        else if (state.Target is { } aim)
            packet = FormattableString.Invariant($"{MushroomRelease}:{aim.X}:{aim.Y}");
        return state.Partner;
    }

    private static bool DecodeMushroomThrow(Pitcher pitcher, ref string packet)
    {
        if (!packet.StartsWith(MushroomRelease, StringComparison.Ordinal)) return true;
        var state = s_throws.GetOrCreateValue(pitcher);
        state.Target = null;
        if (packet == MushroomRelease) return true;
        if (!packet.StartsWith(MushroomRelease + ":", StringComparison.Ordinal)) return false;
        var coords = packet[(MushroomRelease.Length + 1)..].Split(':', 2);
        if (coords.Length != 2 || !ShrineCell.TryCell(coords[0], coords[1], out var aim) ||
            pitcher._level?.map is not { } map || aim.X >= map.wid || aim.Y >= map.hei) return false;
        state.Target = aim;
        packet = MushroomRelease;
        return true;
    }

    private static bool TryPrepareMushroomThrow(Pitcher pitcher, int? partner)
    {
        if (partner is not > 0 || !IsInHeroRoom(pitcher)) return false;
        Mob? actor;
        lock (Sync) IdToMob.TryGetValue(partner.Value, out actor);
        if (actor is not ThrowableMushroom { destroyed: false, life: > 0, launching: false } small ||
            !WorldSync.SameRuntimeObject(small._level, pitcher._level) || PlayingMushroomIntro(small)) return false;
        // A rejected prepare (stun, death, or cooldown) must not hide a
        // mushroom. The native wind-up only uses the partner on completion.
        if (!pitcher.throwHardyAtk.prepare(null)) return false;
        pitcher.tHardy = small;
        if (!small.inHand) small.prepareForLaunch();
        return true;
    }

    private static void CancelMushroomThrow(Pitcher pitcher, int? partner)
    {
        if (pitcher.tHardy is not { destroyed: false, inHand: true, launching: false } held ||
            !TryGetMobSyncId(held, out int id) || partner != id) return;

        var skill = pitcher.throwHardyAtk;
        lock (Sync) clientQueuedOldSkillMarkers.Remove(pitcher);
        if (skill.chargeF > 0) skill.interrupt();
        // OldSkill.interrupt ignores a finished timer. Its native callback
        // puts the mushroom down without the landing explosion.
        if (WorldSync.SameRuntimeObject(held, pitcher.tHardy)) skill.dynOnInterrupt?.Invoke(1);
    }
}

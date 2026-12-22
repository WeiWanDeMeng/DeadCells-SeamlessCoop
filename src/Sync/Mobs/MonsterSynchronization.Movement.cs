using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.skill;
using dc.tool.skill.mobSkill;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// One pending cue per actor. A landing, cancellation or newer throw
// supersedes an attack waiting for the local camera to catch up.
internal sealed class MovementOrder
{
    private int _last;
    private NetNode.MobAttack? _pending;
    private long _deadline;
    private NetNode.MobAttack? _arrival;
    private long _arrivalUntil;

    internal bool Accept(NetNode.MobAttack cue, long now, int waitMs, bool teleport = false)
    {
        if (cue.AttackSeq > 0 && cue.AttackSeq <= _last) return false;
        if (cue.AttackSeq > 0) _last = cue.AttackSeq;
        _arrival = teleport ? cue : null;
        _arrivalUntil = now + 300;
        _pending = waitMs > 0 ? cue : null;
        _deadline = now + waitMs;
        return waitMs == 0;
    }

    internal bool Pending => _pending.HasValue;
    internal bool HasArrival => _arrival.HasValue;

    // A short blink can lack a teleport animation. Wait for its actual
    // destination sample rather than snapping back to a pre-blink position.
    internal bool TakeArrival(double x, double y, long now, int id, int generation)
    {
        if (_arrival is not { } cue) return false;
        bool current = now <= _arrivalUntil && id == cue.Index && generation == cue.Generation;
        if (current && (Math.Abs(cue.X - x) > MobFoot.Cell || Math.Abs(cue.Y - y) > MobFoot.Cell)) return false;
        _arrival = null;
        return current;
    }

    internal NetNode.MobAttack? Take(long now, int id, int generation)
    {
        var pending = _pending;
        _pending = null;
        return pending is { } cue && now <= _deadline && cue.Index == id && cue.Generation == generation
            ? cue : null;
    }
}

public partial class MobsSynchronization
{
    private const string JumpLand = "@jump:land";

    private static int SkillCell(int x, int y) =>
        x is >= 0 and <= 32767 && y is >= 0 and <= 65535 ? (x << 16) | y : 0;

    // Compare the actual skill id, not a substring of the packet. Spear
    // arrivals and golem pulls have their own confirmed gameplay events.
    private static bool IsHostMovement(Mob mob, string id) => id switch
    {
        "aggrTeleport" or "necromancedTeleport" or "eliteTeleport" or "teleportJump" => true,
        "teleport" => mob is not JavelinSnake,
        "blink" => mob is Comboter or DeathMage,
        _ => false
    };

    private static string MovementAction(string packet) =>
        packet.StartsWith(OldSkillExecutePacketPrefix, StringComparison.Ordinal) ? packet[OldSkillExecutePacketPrefix.Length..] :
        packet.StartsWith(NewSkillExecutePacketPrefix, StringComparison.Ordinal) ? packet[NewSkillExecutePacketPrefix.Length..] :
        OldSkillAction(packet);

    // These AIs call prepare directly. The owner-target hook alone would
    // only deliver the release, skipping the warning and windup animation.
    private static bool DirectWindup(Mob owner, string action) => owner switch
    {
        HauntedArmor => action == "throw",
        Rampager => action == "rampage",
        U28_Steal => action == "run",
        Mimic => action == "self-destroy",
        _ => false
    };

    private static bool SendsDirectCue(Mob owner, string action) =>
        IsLinkedWeapon(owner, action) || IsHostMovement(owner, action) || DirectWindup(owner, action) ||
        owner is dc.en.mob.AmazonSurvival && action == "wreckingBallThrow" ||
        owner is Spiker && action == "spikes" ||
        owner is U28_VacuumCleaner && action == "groundSpikes" ||
        owner is Shocker && action == "shock"; // onDamage can prepare it directly

    private static bool CanPrepareMovement(Mob mob, string id) => id switch
    {
        "aggrTeleport" or "necromancedTeleport" => mob.btTarget != null,
        "eliteTeleport" => mob.etTarget != null,
        "teleportJump" when mob is AnchorGuy sailor => HasAnchor(sailor),
        "teleport" when mob is AmazonBase sister => !SkipServantRecall(sister),
        "teleport" when mob is Blobby => RefreshWeaponTarget(mob),
        "blink" when mob is Comboter => RefreshWeaponTarget(mob) && mob.aTarget.get_pf() != null,
        _ => true
    };

    private static void InstallBurrow(Hook_Blobby.orig_initSkills orig, Blobby mob)
    {
        orig(mob);
        var skill = mob.getOldSkill("teleport".AsHaxeString());
        if (skill?.dynOnChargeComplete is not { } finish) return;
        skill.dynOnChargeComplete = () =>
        {
            // The destination is picked on emergence. The room can be
            // empty by then, and aTarget.cx is an unconditional native read.
            if (WorldSession is { IsHost: true } && !RefreshWeaponTarget(mob))
            {
                mob.sprScaleX = mob.sprScaleY = 1;
                return;
            }
            finish.Invoke();
        };
    }

    private static bool ReadSkillCell(Mob owner, int? data, out int x, out int y)
    {
        x = data.GetValueOrDefault() >> 16;
        y = data.GetValueOrDefault() & 65535;
        return data is > 0 && owner._level?.map is { } map && (uint)x < map.wid && (uint)y < map.hei;
    }

    private static bool ValidSkillOrigin(Mob owner, NetNode.MobAttack cue) =>
        owner._level?.map is { } map && cue.X >= 0 && cue.X < map.wid * MobFoot.Cell &&
        cue.Y > 0 && cue.Y <= map.hei * MobFoot.Cell;

    private static bool CanReplayMovement(Mob mob) =>
        !mob.destroyed && mob.life > 0 && mob.spr != null && mob._level?.fx != null &&
        IsInHeroRoom(mob) && DoesLevelMatchCurrentIdentityLocked(mob._level) && !IsMobCulledLocally(mob);

    private static bool EncodeMovement(Mob mob, string packet, ref int data)
    {
        var id = MovementAction(packet);
        if (mob is AmazonTactic archer && id == "airShoot")
            data = archer.airShootIsDownAnim ? 1 : -1;
        if (!IsHostMovement(mob, id)) return true;
        if (!packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
        {
            if (id != packet) ForceEnemyState(mob);
            return id != packet;
        }

        // These positions are chosen by AI before prepare, and can be
        // different from both the player's cell and its later destination.
        data = id switch
        {
            "aggrTeleport" or "necromancedTeleport" when mob.btTarget is { } p => SkillCell(p.cx, p.cy),
            "eliteTeleport" when mob.etTarget is { } p => SkillCell(p.cx, p.cy),
            "teleportJump" when TryGetMobOldSkill(mob, id, out var s) && s is TeleJump { point: { } p } => SkillCell(p.x, p.y),
            "teleport" when mob is Runner r => SkillCell(r.tcx, r.tcy),
            "teleport" when mob is U28_VacuumCleaner v => SkillCell(v.tcx, v.tcy),
            "teleport" when mob is Screamer { tcx: { } x, tcy: { } y } => SkillCell(x, y),
            "teleport" when mob is Ninja { teleportTo: { } p } => SkillCell(p.cx, p.cy),
            "teleport" when mob is S_Worm { teleportTo: { } p } => SkillCell(p.cx, p.cy),
            "teleport" when mob is AmazonBase { teleportTo: { } p } => SkillCell(p.cx, p.cy),
            "teleport" when mob is Dooku d => SkillCell(d.tcx, d.tcy),
            "teleport" when mob is Golem { tcx: { } x } => SkillCell(x, mob.cy),
            _ => 0
        };
        return data > 0;
    }

    // Only the host picks a destination and runs the flight. updateJump
    // crosses 1 on the actual landing, including jumps with no charge time.
    // Sending this separately avoids bumps on interrupted or failed jumps.
    private static void TrackJumpLanding(Hook_TeleJump.orig_updateJump orig, TeleJump jump)
    {
        if (WorldSession is not { IsHost: true } || jump.jumpData is not { jumpRatio: >= 0 and < 1 } state)
        {
            orig(jump);
            return;
        }
        orig(jump);
        if (state.jumpRatio >= 1 && jump.owner is Mob { destroyed: false, life: > 0 } mob && IsSyncMob(mob))
        {
            ForceEnemyState(mob);
            TrySendHostMobAttack(mob, JumpLand, false, null);
        }
    }

    private static readonly ConditionalWeakTable<Mob, MovementOrder> MovementOrders = new();
    private static int _movementSequence;

    private static bool IsMovementCue(Mob mob, string packet, string action) =>
        packet is JumpLand or AnchorLand || IsHostMovement(mob, action) ||
        mob is dc.en.mob.boss.giant.HandBase && IsGiantImpact(packet) ||
        mob is AmazonTactic && action is "airShoot" or ServantArrow.Packet ||
        mob is Spiker && packet is SpikeStart or SpikeRelease ||
        mob is U28_VacuumCleaner && packet is GorgerStart or GorgerRelease ||
        IsGroundStrike(mob, action) && (packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ||
            packet.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal)) ||
        mob is AnchorGuy or OrbLauncher or AxeThrower && IsLinkedWeapon(mob, action);

    private static int NextCueSequence(Mob mob, string packet)
    {
        int seq = NextHostBossAttackSeq(mob);
        return seq > 0 || !IsMovementCue(mob, packet, MovementAction(packet)) ? seq : ++_movementSequence;
    }

    private static void ReplayWeaponOnWake(Mob mob)
    {
        if (!MovementOrders.TryGetValue(mob, out var order) || !order.Pending ||
            !CanReplayMovement(mob) || IsSyncQuiescedForTransition() ||
            !TryGetMobSyncId(mob, out int id) || !TryGetCurrentLevelIdentityToken(out int generation)) return;
        if (order.Take(Environment.TickCount64, id, generation) is { } cue)
            TryQueueClientMobAttack(mob, cue, afterWake: true);
    }

    private static bool ReceiveMovementOrAnchor(Mob mob, NetNode.MobAttack cue, bool afterWake)
    {
        var packet = cue.SkillId;
        var action = packet == JumpLand ? "teleportJump" : MovementAction(packet);
        if (!IsMovementCue(mob, packet, action)) return false;
        bool ground = IsGroundStrike(mob, action);
        bool weapon = ground || action is "anchorThrow" or "launch" or "axe" or "spikes" or "groundSpikes";
        if (!afterWake)
        {
            var order = MovementOrders.GetOrCreateValue(mob);
            int wait = 0;
            if (weapon && IsMobCulledLocally(mob) && IsInHeroRoom(mob) && WorldSync.me is { } hero &&
                Math.Abs(hero.cx - mob.cx) <= 24 && Math.Abs(hero.cy - mob.cy) <= 16)
            {
                if (packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
                    wait = packet is SpikeStart or GorgerStart ? 900 : ground && mob is Stomper ? 150 : 450;
                if (!ground && mob is not OrbLauncher && packet.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal))
                    wait = 220;
            }
            bool teleport = action != "teleportJump" && mob is not Golem && IsHostMovement(mob, action) &&
                !packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal);
            if (!order.Accept(cue, Environment.TickCount64, wait, teleport)) return true;
        }
        // A newly visible caster may not have received its first physics
        // tick yet. Vanilla cancels the telegraph on the very next frame
        // without the recent ground contact at the caster's feet.
        if ((packet is SpikeStart or GorgerStart || ground && packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
            && CanReplayMovement(mob) && CanUpdateCharge(mob) &&
            ValidSkillOrigin(mob, cue))
            RestoreChargeGround(mob, cue);
        if (mob is dc.en.mob.boss.giant.HandBase fist && IsGiantImpact(packet))
        {
            ReceiveGiantImpact(fist, cue);
            return true;
        }
        if (mob is AmazonTactic archer)
        {
            if (action is "airShoot" or ServantArrow.Packet)
            {
                ReceiveServantArrow(archer, cue);
                return true;
            }
            // The replica deliberately skips the native jump-end callback
            // (it chooses another attack). Retire its airborne effects here.
            EndServantVolley(archer);
        }
        if (mob is AnchorGuy sailor && packet is AnchorStart or AnchorRelease or AnchorLand)
        {
            ReceiveAnchor(sailor, cue);
            return packet != AnchorStart || !CanReplayMovement(sailor);
        }
        if (mob is OrbLauncher caster && packet == OldSkillChargeCompletePacketPrefix + "launch" &&
            IsMobCulledLocally(mob))
        {
            LaunchOffscreenOrb(caster, cue);
            return true;
        }
        if (weapon) return false;
        if (packet == AnchorLand) return true;

        // Do not call prepare on a guest. Vanilla reads btTarget/etTarget
        // again on a later tick and may pick a new position or a local hero.
        if (!IsInHeroRoom(mob) || !DoesLevelMatchCurrentIdentityLocked(mob._level) ||
            mob._level?.fx is not { } fx || mob.life <= 0 || !ValidSkillOrigin(mob, cue)) return true;
        if (!TryGetMobOldSkill(mob, action, out var skill)) return true;
        if (packet.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal))
        {
            if (!ReadSkillCell(mob, cue.Data, out int x, out int y) || skill.chargeMaxF <= 0) return true;
            // A pursuing enemy may be off camera while its arrival is in
            // view. Render from plain coordinates, without waking that mob.
            if (IsMobCulledLocally(mob) && WorldSync.me is { } hero &&
                (Math.Abs(hero.cx - x) > 24 || Math.Abs(hero.cy - y) > 16)) return true;
            double duration = skill.framesToSec(skill.chargeMaxF);
            if (!double.IsFinite(duration) || duration is <= 0 or > 10) return true;
            double px = (x + .5) * MobFoot.Cell, py = (y + .5) * MobFoot.Cell;
            if (action is "aggrTeleport" or "necromancedTeleport" ||
                action == "teleport" && mob is AmazonSurvival)
            {
                int color = action == "necromancedTeleport" ? 8394473 : 15286550;
                fx.teleportArrival(px, py, duration, color);
                fx.aggressiveTeleport(cue.X, cue.Y - mob.hei * .5, px, py, color, duration * .7, duration * .3);
            }
            else if (CanReplayMovement(mob))
            {
                if (action == "teleport" && mob is Golem)
                {
                    if (TryResolveClientDirectPlayerCombatTarget(mob, cue.TargetUserId, out var victim) &&
                        WorldSync.SameRuntimeObject(mob._level, victim._level))
                        fx.golemTpBolt(cue.X, cue.Y - mob.hei * .5, GetWorldX(victim),
                            GetWorldY(victim) - victim.hei * .5, 16715008, 16745984, .1, true, null);
                }
                else if (skill is not TeleJump)
                    fx.chargeCaster(mob, .1, mob is Runner ? 16745984 : 9711313, Ref<double>.Null);
                if (skill is OldMobSkill)
                    skill.playChargeSfx(null, null, Ref<bool>.Null, Ref<double>.Null, null);
            }
            return true;
        }

        if (!CanReplayMovement(mob)) return true;
        if (packet == JumpLand && skill is TeleJump jump)
            ReplayJumpLanding(mob, jump, cue);
        else if (skill is TeleJump)
        {
            RegisterClientNetworkAttackExecuted(mob);
            skill.playReleaseSfx(null, null, Ref<bool>.Null, Ref<double>.Null, null);
        }
        else if (action is "teleport" or "eliteTeleport" && mob is not Golem)
        {
            double ox = GetWorldX(mob), oy = GetWorldY(mob) - mob.hei * .5;
            if (mob is S_Worm or Blobby)
                fx.dirtTeleport(ox, oy, cue.X, cue.Y, 9711313);
            else
                fx.entityTeleport(ox, oy, cue.X, cue.Y - mob.hei * .5, 9711313,
                    Ref<bool>.Null, Ref<bool>.Null, Ref<bool>.Null);
        }
        return true;
    }

    private static void ReplayJumpLanding(Mob mob, TeleJump jump, NetNode.MobAttack cue)
    {
        if (mob._team?.opponentsIterator == null || jump.jumpData?.jumpTo is not { } point ||
            jump.onJumpEnd is not { } land) return;
        point.x = cue.X;
        point.y = cue.Y;
        if (cue.Dir is 1 or -1) mob.dir = cue.Dir;
        // The native landing applies the local collision, knockback, SFX
        // and anchor recovery. The archer's follow-up instead selects a
        // new attack and reads the host-only telegraph particles.
        var followUp = jump.onJumpEndCallback;
        bool selectsAttack = mob is AmazonTactic;
        try
        {
            if (selectsAttack) jump.onJumpEndCallback = () => { };
            land.Invoke();
        }
        finally
        {
            if (selectsAttack && !jump.destroyed) jump.onJumpEndCallback = followUp;
        }
    }
}

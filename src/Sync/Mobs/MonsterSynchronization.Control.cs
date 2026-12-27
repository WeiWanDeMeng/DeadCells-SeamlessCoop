using dc;
using dc.en;
using dc.tool.weap;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HaxeProxy.Runtime;
using SeamlessCoop.Ghost;
using SeamlessCoop.Mobs.Bosses;
using Control = NetNode.MobControl;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static int _localControl;
    [ThreadStatic] private static int _changingAffect;
    [ThreadStatic] private static Mob? _applyingBleed;
    private static readonly ConditionalWeakTable<dc.en.active.RootTrap, TrapRefresh> TrapRefreshes = new();
    private static readonly ConditionalWeakTable<Mob, ControlPreview> ControlPreviews = new();

    // An in-flight pre-hit snapshot must not immediately undo a predicted
    // freeze or play freeze FX a second time after a local shatter. Only
    // protect that one existing visual, never damage or the host's decision.
    private static void PreviewControl(Mob mob, int id, bool active)
    {
        if (!BossSyncHelpers.IsBossMob(mob))
            ControlPreviews.GetOrCreateValue(mob).Start(id, active, Environment.TickCount64);
    }

    private static int PendingControl(Mob mob, HashSet<int> desired)
    {
        if (!ControlPreviews.TryGetValue(mob, out var preview)) return -1;
        if (preview.Waiting(desired.Contains(preview.Id), Environment.TickCount64)) return preview.Id;
        ControlPreviews.Remove(mob);
        return -1;
    }

    // A wolf trap reapplies a 400 ms root on every fixed update.
    // Send first contact immediately, then renew it at 100 ms intervals.
    private sealed class TrapRefresh
    {
        internal double Next;
    }

    // Some attacks deal no damage at all (notably a trap), and parries
    // receive an enemy AttackData. Track the owner of the actual action.
    private readonly ref struct LocalControl(Entity? owner, bool publish = true) : IDisposable
    {
        private readonly int _previous = Enter(owner, publish);

        private static int Enter(Entity? owner, bool publish)
        {
            int previous = _localControl;
            _localControl = owner is Hero && WorldSync.SameRuntimeObject(owner, WorldSync.me)
                ? (publish ? 1 : -1) : 0;
            return previous;
        }

        public void Dispose() => _localControl = _previous;
    }

    private static void InstallControlHooks()
    {
        Hook_Mob.setAffectS += CaptureControl;
        // Ice Shards explodes on reaching a wall, ground or its flight
        // limit as well as on direct contact. In those cases its slow is
        // applied after AttackUtils.hit has already returned.
        dc.en.bu.Hook_MiniGrenade.onReachSomething += (orig, bullet) =>
        {
            // The bullet's own AttackData has no sourceWeapon. Its
            // explosion creates a new AttackData for each target.
            var item = bullet.weaponItem;
            using var source = new LocalControl(KingWeaponSupport.IsRetiredRemoteItem(item) ||
                KingWeaponSupport.TryGetSourceByItem(item, out _) ? null : bullet.parent);
            orig(bullet);
        };
        dc.en.bu.Hook_SharkAmmo.snapEntity += (orig, shark, target, direction) =>
        {
            using var source = new LocalControl(shark.hero);
            orig(shark, target, direction);
        };
        dc.en.bu.Hook_CannonBullet.explode += (orig, bullet, target, attack) =>
        {
            using var source = new LocalControl(bullet.parent is Active turret ? turret.parent : bullet.parent);
            orig(bullet, target, attack);
        };
        Hook_Active.triggerOnDestroyAffixes += (orig, trap) =>
        {
            using var source = new LocalControl(trap.parent);
            orig(trap);
        };
        Hook_Hero.triggerOnStopAffixes += (orig, hero, item) =>
        {
            using var source = new LocalControl(hero);
            orig(hero, item);
        };
        dc.en.gr.Hook_Ice.onTrigger += (orig, grenade) =>
        {
            using var source = new LocalControl(grenade.parent);
            orig(grenade);
        };
        dc.en.gr.Hook_OilBomb.onTrigger += (orig, grenade) =>
        {
            using var source = new LocalControl(grenade.parent);
            orig(grenade);
        };
        dc.en.gr.Hook_RootBomb.onTrigger += (orig, grenade) =>
        {
            using var source = new LocalControl(grenade.parent);
            orig(grenade);
        };
        dc.en.gr.Hook_Stunning.onTrigger += (orig, grenade) =>
        {
            using var source = new LocalControl(grenade.parent);
            orig(grenade);
        };
        dc.en.active.Hook_RootTrap.fixedUpdate += (orig, trap) =>
        {
            if (WorldSession is not { IsHost: false } || !WorldSync.SameRuntimeObject(trap.parent, WorldSync.me))
            {
                orig(trap);
                return;
            }
            var refresh = TrapRefreshes.GetOrCreateValue(trap);
            double frame = GetCurrentFrame(trap.victim);
            bool due = trap.victim == null || frame >= refresh.Next;
            // Intermediate ticks still belong to the guest. Keep the
            // damage bonus visual-only even when skipping a renewal.
            using var source = new LocalControl(trap.parent, due);
            orig(trap);
            if (due && !trap.destroyed && trap.victim != null) refresh.Next = frame + 6;
        };
        dc.en.active.Hook_Crusher.fixedUpdate += (orig, trap) =>
        {
            using var source = new LocalControl(trap.parent);
            orig(trap);
        };
        dc.en.active.Hook_Crusher.crush += (orig, trap) =>
        {
            using var source = new LocalControl(trap.parent);
            orig(trap);
        };
        Hook_CaltropBase.onTouch += (orig, trap, target) =>
        {
            using var source = new LocalControl(trap.hero);
            orig(trap, target);
        };
        Hook_BaseShield.applyStunAndBumpFromParry += (orig, shield, attack) =>
        {
            using var source = new LocalControl(shield.owner);
            orig(shield, attack);
        };
        dc.tool.weap.sh.Hook_IceShield.onShieldBlock += (orig, shield, attack, perfect) =>
        {
            using var source = new LocalControl(shield.owner);
            orig(shield, attack, perfect);
        };
        dc.tool.weap.sh.Hook_StunShield.onShieldBlock += (orig, shield, attack, perfect) =>
        {
            using var source = new LocalControl(shield.owner);
            orig(shield, attack, perfect);
        };
        dc.tool.weap.sh.Hook_AreaShield.areaEffect += (orig, shield, target, perfect) =>
        {
            using var source = new LocalControl(shield.owner);
            orig(shield, target, perfect);
        };
        dc.tool.weap.sh.Hook_ThunderShield.damageNearby += (orig, shield, charged) =>
        {
            using var source = new LocalControl(shield.owner);
            orig(shield, charged);
        };
        dc.tool.weap.sh.Hook_BumpShield.onShieldCounterSuccessful += (orig, shield, attack, perfect) =>
        {
            using var source = new LocalControl(shield.owner);
            using var contact = new WeaponContact(shield);
            orig(shield, attack, perfect);
        };
        dc.tool.weap.sh.Hook_DashShield.fixedUpdate += (orig, shield) =>
        {
            using var source = new LocalControl(shield.owner);
            orig(shield);
        };
        dc.tool.mainSkills.Hook_Dodge.perfectDodge += (orig, dodge, attack) =>
        {
            using var source = new LocalControl(dodge.hero);
            orig(dodge, attack);
        };
        dc.tool.mainSkills.Hook_DiveAttack.onOwnerLand += (orig, dive, height) =>
        {
            using var source = new LocalControl(dive.hero);
            orig(dive, height);
        };
        dc.pow.Hook_SmokeBomb.finishCast += (orig, bomb) =>
        {
            using var source = new LocalControl(bomb.owner);
            orig(bomb);
        };
        dc.pow.Hook_Taunt.playEffect += (orig, power) =>
        {
            using var source = new LocalControl(power.owner);
            orig(power);
        };
        // BackBlink roots in its constructor, after the hit has returned.
        // Hook stuns on contact and again when its chain retracts. Their
        // next-hit bonuses stay personal, but these conditions affect allies.
        dc.tool.hero.activeSkills.Hook_BeheadedActiveSkillsManager.spawnPowerSkill += (orig, manager, slot, item, data) =>
        {
            if (WorldSession is not { IsHost: false } || data?.id?.ToString() != "BackBlink")
                return orig(manager, slot, item, data!);
            using var source = new LocalControl(manager.hero);
            return orig(manager, slot, item, data);
        };
        dc.tool.Hook_HookChain.update += (orig, chain) =>
        {
            if (WorldSession is not { IsHost: false } || chain.owner is not dc.pow.HookSource)
            {
                orig(chain);
                return;
            }
            using var source = new LocalControl(chain.atkData?.source);
            orig(chain);
        };
        dc.pow.Hook_GiantWhistle.shoryuken += (orig, power, target) =>
        {
            using var source = new LocalControl(power.owner);
            orig(power, target);
        };
        dc.pow.Hook_Shockwave.onEnd += (orig, power) =>
        {
            using var source = new LocalControl(power.owner);
            using var contact = new WeaponContact(power);
            orig(power);
        };
        dc.pow.Hook_BulletKiller.counter += (orig, power, target) =>
        {
            using var source = new LocalControl(power.owner);
            orig(power, target);
        };
        dc.pow.Hook_BubbleShieldPower.applyOwnerAttackResult += (orig, power, attack) =>
        {
            using var source = new LocalControl(power.owner);
            orig(power, attack);
        };
        dc.pow.Hook_BubbleShieldPower.onEnd += (orig, power) =>
        {
            using var source = new LocalControl(power.owner);
            orig(power);
        };
        Hook_GiantStaff.onOwnerAttackResultReceived += (orig, staff, attack) =>
        {
            using var source = new LocalControl(staff.owner);
            orig(staff, attack);
        };
        Hook_GodAxeWeapon.recallDamage += (orig, axe, target) =>
        {
            using var source = new LocalControl(axe.owner);
            orig(axe, target);
        };
        Hook_HandHook.fixedUpdate += (orig, hook) =>
        {
            using var source = new LocalControl(hook.owner);
            if (!hook.shouldDrag) { orig(hook); return; }
            using var contact = new WeaponContact(hook);
            orig(hook);
        };
        Hook_Lightning.tick += (orig, beam) =>
        {
            using var source = new LocalControl(beam.owner);
            orig(beam);
        };
        dc.tool.weap.dual.Hook_TickScythe.deathWave += (orig, scythe, enemy, radius) =>
        {
            using var source = new LocalControl(scythe.owner);
            orig(scythe, enemy, radius);
        };
        dc.tool.weap.bow.Hook_ExplosiveCrossBowOffHand.explode += (orig, weapon, x, y) =>
        {
            using var source = new LocalControl(weapon.owner);
            orig(weapon, x, y);
        };
        Hook_SismicBlade.fixedUpdate += (orig, blade) =>
        {
            using var source = new LocalControl(blade.owner);
            orig(blade);
        };
        Hook_Homunculus.fixedUpdate += (orig, head) =>
        {
            using var source = new LocalControl(head.sourceSkill?.hero);
            orig(head);
        };
    }

    private static void CaptureControl(Hook_Mob.orig_setAffectS orig, Mob mob, int id, double seconds,
        Ref<double> value, bool? bypass)
    {
        if (id != HuntMark && IsPersonalAffect(id) &&
            (KingWeaponSupport.IsInKingContext || WeaponCamera.InRemoteImpact)) return;
        // Capture BEFORE Mob.setAffectS scales the duration. Host immunity,
        // resistance and diminishing returns are applied once on the host.
        bool local = Control.Supports(id) && seconds > 0 && seconds <= Control.MaxSeconds(id) && IsLocalControlAction();
        int stacks = id == Control.Slow && local
            ? System.Math.Clamp(value.IsNull ? 1 : (int)value.Value, 1, 8) : 0;
        double power = local && Control.IsMark(id) && !value.IsNull ? value.Value : 0;
        // Native marks add an ExtraDamage hit on a subsequent attack.
        // The host resolves it for any striker. Replicas keep the icon but
        // must not create a second bonus, including on the marking guest.
        if (local && Control.IsMark(id))
        {
            local = power is > 0 and <= 100000000 && IsSyncMob(mob) && IsInHeroRoom(mob) &&
                !WorldSync.IsLocalPlayerDowned() && !IsPendingReplicaDeath(mob) && TryGetCurrentLevelIdentityToken(out _);
        }
        double marker = 0;
        if (NetNode.ElementalHit.Supports(id) && !value.IsNull && value.Value > 0 && seconds > 0 &&
            suppressClientAffectDirtyDepth == 0 && suppressMobHitSendDepth == 0 &&
            !KingWeaponSupport.IsInKingContext && WorldSession != null && !mob.destroyed && IsSyncMob(mob))
        {
            // A remote zero-value icon must never count as the first
            // damaging stack, especially for the native five-bleed burst.
            if (mob.hasAffect(id) && mob.getHighestAffectValue(id) <= 0 && mob.getAffect(id, null) is { } display)
                mob.removeAffects(display);
            var previous = _applyingBleed;
            _applyingBleed = id == NetNode.ElementalHit.Bleed ? mob : null;
            try { orig(mob, id, seconds, value, bypass); }
            finally { _applyingBleed = previous; }
        }
        else orig(mob, id, seconds, local && power > 0 ? Ref<double>.From(ref marker) : value, bypass);
        if (!local || _localControl < 0 || WorldSession is not { IsHost: false } net || WorldSync.IsLocalPlayerDowned() ||
            !IsSyncMob(mob) || !IsInHeroRoom(mob) || mob.life <= 0 || mob.onDieDone ||
            IsPendingReplicaDeath(mob) || !mob.hasAffect(id) ||
            !TryGetCurrentLevelIdentityToken(out var generation)) return;
        int room = MobRoom(mob._level);
        if (room < 0) return;
        PreviewControl(mob, id, true);
        var control = new Control(id, (int)System.Math.Ceiling(seconds * 60), stacks, power);
        if (!control.Valid) return;
        var intent = new ClientHitIntent(0, 0, GetWorldX(mob), GetWorldY(mob), BuildMobStateTypeSignature(mob), room,
            Perks: id == Control.Petrify ? ReadExecutionPerks() : default)
            { Control = control };
        TryGetMobSyncId(mob, out int index);
        // Melee and projectiles defer damage until all knockback is known.
        // Keep their status in that same ordered list, after the impact.
        if (_strikingSource != null)
            (_weaponHits ??= []).Add(new(mob, index, intent, default));
        else
            SendClientHit(net, mob, index, generation, intent);
    }

    private static bool IsLocalControlAction() =>
        _changingAffect == 0 && suppressClientAffectDirtyDepth == 0 && suppressMobHitSendDepth == 0 &&
        WorldSession is { IsHost: false } && !KingWeaponSupport.IsInKingContext &&
        (_strikingSource != null || _localControl != 0 ||
         _readingAttack is { } attack && IsDamageFromLocalPlayer(attack) && !attack.isBlocked());

    private static void ApplyGuestControl(Mob mob, Control control, int attacker, NetNode.ExecutionPerks perks)
    {
        if (mob.onDieDone || mob.cd?.fastCheck == null || mob._level?.fx == null ||
            !IsSyncMob(mob) || KeeperChangingPhase(mob) || StoryActorProtected(mob) ||
            mob.hasAffect(ShieldAffect) || mob.hasAffect(5) || IsBossOwnedTransientPart(mob)) return;
        double strength = Control.IsMark(control.Id) ? control.Power : control.Stacks;
        var previous = _armingCollision;
        _armingCollision = control.Id == Control.Petrify ? new(null, attacker, perks) : default;
        try { mob.setAffectS(control.Id, control.Frames / 60.0, ref strength, null); }
        finally { _armingCollision = previous; }
        if (!mob.destroyed && mob.life > 0)
            QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
    }

    // Add timers only when actually sending a state. Counting down must not
    // dirty every mob every frame or turn ordinary movement into full states.
    private static string WithControlTimes(Mob mob, string payload)
    {
        if (string.IsNullOrEmpty(payload) || payload == ExplicitEmptyStatePayloadMarker || mob.life <= 0)
            return payload;
        bool boss = BossSyncHelpers.IsBossMob(mob);
        StringBuilder? output = null;
        int copied = 0;
        foreach (var range in payload.AsSpan().Split('.'))
        {
            if (!int.TryParse(payload.AsSpan()[range], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !Control.HasClock(id) || boss && !Control.BossMarkers.Contains(id) && Control.BossIcon(id) == null) continue;
            double remaining = mob.getHighestAffectDurationS(id);
            if (!(remaining > 0 && remaining <= Control.MaxSeconds(id))) continue;
            output ??= new StringBuilder(payload.Length + 16);
            int end = range.End.Value;
            output.Append(payload, copied, end - copied).Append(':')
                .Append((int)System.Math.Ceiling(60 * remaining));
            if (id == Control.Slow) output.Append(':').Append(System.Math.Clamp(mob.countAffect(id), 1, 8));
            copied = end;
        }
        return output?.Append(payload, copied, payload.Length - copied).ToString() ?? payload;
    }

    // A boss snapshot also contains native AI and phase flags. Never
    // reconcile that whole list as if it belonged to an ordinary mob.
    private static void ApplyBossCombatMarkers(Mob mob, string payload)
    {
        if (!IsInitializedArenaActor(mob) || mob.onDieDone || mob.cd?.fastCheck == null ||
            mob._level?.fx == null || IsBossOwnedTransientPart(mob) || KeeperChangingPhase(mob)) return;
        var desired = ParseAffectStatePayload(payload);
        ReceiveBossVisuals(mob, payload);
        foreach (var id in Control.BossMarkers)
        {
            if (desired.Contains(id))
                ApplyControlTime(mob, id, payload);
            else if (mob.hasAffect(id) && mob.getHighestAffectValue(id) <= 0 &&
                     mob.getAffect(id, null) is { } marker)
                mob.removeAffects(marker);
        }
    }

    private static bool ApplyControlTime(Mob mob, int id, string payload)
    {
        if (!Control.HasClock(id)) return false;
        if (NetNode.ElementalHit.Supports(id) && mob.hasAffect(id) && mob.getHighestAffectValue(id) > 0)
            return true;
        foreach (var range in payload.AsSpan().Split('.'))
        {
            if (!Control.TryReadTime(payload.AsSpan()[range], id, out var timer)) continue;
            // The authoritative clock has already paid resistance. Refresh
            // the current affect without replaying onAffectChange and its FX.
            int count = mob.countAffect(id);
            if (count > 0 && (id != Control.Slow || count == timer.Stacks))
            {
                if (count == 1 && mob.getAffect(id, null) is { } existing)
                    existing.t = timer.Frames;
                return true;
            }
            if (count > 0) mob.removeAllAffects(id);
            double strength = timer.Stacks;
            mob.setAffectS(id, timer.Frames / 60.0, ref strength, true);
            return true;
        }
        return false;
    }
}

using System.Runtime.CompilerServices;
using HaxeProxy.Runtime;
using dc.en;
using dc.en.mob;
using dc.tool.atk;
using ModCore.Utilities;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal static class ProjectileContact
{
    // Vanilla launches the hook 25 px ahead of the shooter. Allow two
    // cells for that muzzle offset, contact radius and interpolation.
    internal static bool WithinHookReach(double dx, double dy, double range)
    {
        double reach = range + 2 * MobFoot.Cell;
        return range > 0 && double.IsFinite(range) && dx * dx + dy * dy <= reach * reach;
    }
}

public partial class MobsSynchronization
{
    private const string WallEvent = "@elite:horizontalWall";
    private const string CageEvent = "@elite:cage";
    // Native Mob.initSkills, build 23762174. Active includes the preview.
    // Wall cooldown starts at preview, cage cooldown starts at contact.
    private readonly record struct WallPower(string Id, string Event, int Cooldown, int Active, int Preview);
    private static readonly WallPower Horizontal = new("horizontalWall", WallEvent, 117440512, 119537664, 121634816);
    private static readonly WallPower Cage = new("cage", CageEvent, 94371840, 96468992, 98566144);

    private static bool IsElectricSkill(string id) => id is "rotor" or "aoeShock" or "groundShock";

    // Mob.initSkills stores the rotor's angle in one shared Float array.
    // Both the telegraph and native contact checks must use the same angle.
    private static dc.hl.types.ArrayBytes_Float? RotorAngle(dc.tool.skill.OldSkill? skill)
    {
        if (skill?.dynOnChargeStart?.Target is not Hashlink.UnsafeUtilities.DelegateInfo { self: { } closure } ||
            closure.GetType().GetField("first")?.GetValue(closure) is not Hashlink.Proxy.Values.HashlinkEnum env ||
            env.CurrentConstruct.ParamsCount != 3 || env[2] is not Hashlink.Proxy.Objects.HashlinkObject raw ||
            raw.Type.ToString() != "hl.types.ArrayBytes_Float") return null;
        var angle = raw.AsHaxe<dc.hl.types.ArrayBytes_Float>();
        return angle is { length: 1 } ? angle : null;
    }

    [ThreadStatic] private static double? _rotorPreview;

    private static void PrepareRotor(dc.tool.skill.OldMobSkill skill, int? data)
    {
        var prior = _rotorPreview;
        try
        {
            var angle = RotorAngle(skill);
            _rotorPreview = angle != null && data is >= 1 and <= 6283187
                ? (data.Value - 1) / 1000000.0 : null;
            if (skill.prepare(null) && _rotorPreview is double radians)
                angle!.setDyn(0, radians);
        }
        finally { _rotorPreview = prior; }
    }

    private static void InstallImpactHooks()
    {
        // Spinner calls Mob first, then uses its own timer, hit area and
        // sprite even if the base update returned early for a pending death.
        Hook_Spinner.fixedUpdate += (orig, spinner) =>
        {
            if (CanUpdateSpinner(spinner)) orig(spinner);
        };
        Hook_Spinner.postUpdate += (orig, spinner) =>
        {
            if (CanUpdateSpinner(spinner)) orig(spinner);
        };
        Hook_Spinner.stopSpin += (orig, spinner) =>
        {
            // Both the cooldown and an interruption can end the same spin.
            if (spinner.spinning && CanUpdateSpinner(spinner)) orig(spinner);
        };
        dc.tool.Hook_Weapon._executeImpl += (orig, weapon, charge) =>
        {
            using var swing = new WeaponContact(weapon);
            orig(weapon, charge);
        };
        Hook_Bullet.onTouchValidTarget += OnProjectileContact;
        Hook_Mob.onLand += OnMobLand;
        Hook_Mob.fallSplashDamage += (orig, mob, damage, radius) =>
        {
            if (!WorldSync.SameRuntimeObject(mob, _replicaLanding)) orig(mob, damage, radius);
        };
        dc.Hook_Fx.linePreview += (orig, fx, x, y, angle, length, duration, color, delay, keep) =>
            orig(fx, x, y, _rotorPreview ?? angle, length, duration, color, delay, keep);

        // These overrides can react before or after Mob.applyAttackResult.
        // Skipping only the base method still permits a cosmetic replica to
        // trigger recoil, parry, counter damage or shield wear.
        Hook_Shield.applyAttackResult += (orig, shield, hit) =>
        {
            if (!IsCosmeticStrike(hit)) orig(shield, hit);
        };
        Hook_BackShield.applyAttackResult += (orig, mob, hit) => { if (!IsCosmeticStrike(hit)) orig(mob, hit); };
        Hook_Earthquaker.applyAttackResult += (orig, mob, hit) => { if (!IsCosmeticStrike(hit)) orig(mob, hit); };
        Hook_ThrowableMushroom.applyAttackResult += (orig, mob, hit) => { if (!IsCosmeticStrike(hit)) orig(mob, hit); };
        Hook_SpikedSatyr.applyAttackResult += (orig, mob, hit) => { if (!IsCosmeticStrike(hit)) orig(mob, hit); };
        // ShopMimic has a shield counter after the base hit. A remote
        // weapon animation must never stun the purchaser or start a parry.
        Hook_ShopMimic.applyAttackResult += (orig, mob, hit) =>
        {
            if (!IsCosmeticStrike(hit) && !ForeignMimicTarget(mob, hit.source)) orig(mob, hit);
        };
        // Local encounters skip party threat assignment, but the native
        // opponents iterator still visits the other players' avatars.
        Hook_Mob.addThreat += (orig, mob, target, amount, maximum) =>
        {
            if (!ForeignMimicTarget(mob, target)) orig(mob, target, amount, maximum);
        };
        dc.en.mob.boss.Hook_Queen.applyAttackResult += (orig, mob, hit) => { if (!IsCosmeticStrike(hit)) orig(mob, hit); };
        dc.en.mob.boss.Hook_KingsHand.applyAttackResult += (orig, mob, hit) => { if (!IsCosmeticStrike(hit)) orig(mob, hit); };
        Hook_Enforcer.applyAttackResult += OnEnforcerHit;

        // Each machine resolves hazards against its own player. A remote
        // avatar is still a valid AI target, but is never a second victim.
        dc.Hook_Entity.applyAttackResult += (orig, victim, hit) =>
        {
            // Native skill areas can bypass AttackUtils.hit entirely.
            if (victim is Ghost.GhostBase.GhostKing || _steppingRemoteRoom && victim is Hero ||
                victim is KingSkin && ForeignMimicTarget(hit?.source, victim))
            {
                MarkSkippedImpact(hit, victim);
                return;
            }
            orig(victim, hit);
        };
        Hook__AttackUtils.hit += (orig, hit, victim) =>
        {
            if (hit == null) return;
            if (victim == null || victim is Ghost.GhostBase.GhostKing ||
                _replicaLanding != null && hit.source == null && WorldSync.SameRuntimeObject(victim, _replicaLanding) ||
                victim is Hero && (_steppingRemoteRoom || hit.source is Mob source &&
                    !WorldSync.SameRuntimeObject(source._level, victim._level)) ||
                victim is KingSkin && (hit.source is Mob { elite: true } or ShopMimic) &&
                    LobbySession.NetRef is { IsAlive: true, HasRemote: true } ||
                victim is Mob or Hero && IsCosmeticStrike(hit))
            {
                MarkSkippedImpact(hit, victim);
                return;
            }
            orig(hit, victim);
        };
    }

    private static bool ForeignMimicTarget(dc.Entity? source, dc.Entity? target) =>
        source is ShopMimic && target is KingSkin && WorldSession != null;

    private static bool CanUpdateSpinner(Spinner spinner) =>
        !spinner.destroyed && spinner.life > 0 && !spinner.onDieDone &&
        spinner.cd?.fastCheck != null && spinner.spr != null && spinner._level?.fx != null;

    private static bool CanStartSpin(Spinner spinner) =>
        CanUpdateSpinner(spinner) && !spinner.spinning && spinner.hitArea != null &&
        spinner._team?.opponentsIterator != null;

    // Spinner and other area attacks reuse one AttackData across targets.
    // Skipping native hit initialization leaves the previous victim's success
    // visible to the stun, knockback and on-hit callbacks after hit returns.
    private static void MarkSkippedImpact(AttackData? hit, dc.Entity? victim)
    {
        if (hit == null) return;
        hit.hitResult = new dc.HitResult.Miss();
        hit.lastHitTarget = victim!;
        hit.rawFinalDmg = 0;
        hit.finalDmg = 0;
        hit.finalMissedDmg = 0;
        hit.inflictedDmg = 0;
        hit.dmgBonusMul = 0;
        hit.dmgScaledAdd = 0;
    }

    // Bullet.onTouchValidTarget runs beforeHit, AttackUtils.hit and onBulletHit
    // after the firing context has unwound. The heavy crossbow's final callback
    // reads Weapon.owner again and scales its pull by distance to that hero.
    // Scope all detached projectile callbacks to the actual shooter, including
    // the ones that run even when cosmetic damage was already suppressed.
    private static void OnProjectileContact(Hook_Bullet.orig_onTouchValidTarget orig,
        Bullet bullet, dc.Entity victim)
    {
        if (bullet is dc.en.bu.Javelin && bullet.parent is JavelinSnake snake &&
            WorldSession is { IsHost: false } net && WorldSync.SameRuntimeObject(victim, WorldSync.me) &&
            WorldSync.SameRuntimeObject(snake.currentJavelinBullet, bullet))
        {
            orig(bullet, victim);
            if (bullet.destroyed) ReportJavelinStop(net, snake);
            return;
        }
        if (bullet.atk?.sourceWeapon is not { } weapon || !KingWeaponSupport.IsKingWeapon(weapon))
        {
            using var contact = new WeaponContact(bullet.atk?.sourceWeapon);
            orig(bullet, victim);
            return;
        }

        if (!KingWeaponSupport.TryGetSource(weapon, out var shooter) || shooter.destroyed ||
            weapon.destroyed || weapon.owner is not { destroyed: false } owner ||
            bullet._level is not { } level || !WorldSync.SameRuntimeObject(shooter._level, level) ||
            !WorldSync.SameRuntimeObject(owner._level, level) || !WorldSync.SameRuntimeObject(victim._level, level) ||
            (KingWeaponSupport.TryGetCurrentContextSource(out var current) &&
             !WorldSync.SameRuntimeObject(current, shooter)) ||
            (weapon is dc.tool.weap.bow.CrossBow && bullet.ignoreTrashMobs &&
             !ProjectileContact.WithinHookReach(GetWorldX(shooter) - GetWorldX(victim),
                 GetWorldY(shooter) - GetWorldY(victim) + (victim.hei - owner.hei) * 0.5, bullet.maxDist)))
        {
            // A retired weapon, room change or teleport must never transfer
            // the remaining projectile's effects to the local player.
            if (!bullet.destroyed) bullet.destroy();
            return;
        }

        KingWeaponSupport.WithKingContext(owner, shooter, () => orig(bullet, victim));
    }

    private static bool IsCosmeticStrike(AttackData hit) =>
        suppressMobHitSendDepth == 0 && KingWeaponHooks.IsKingWeaponAttack(hit);

    // SpikedSatyr retaliates without a guard status. Other enemies can drop
    // their guard between the actual contact and the replay. Keep the native
    // Hero source for unrelated encounters (notably the Collector's flask).
    private static bool HasDirectionalReaction(Mob mob) =>
        mob is Shield or BackShield or Earthquaker or Enforcer or ThrowableMushroom or
            SpikedSatyr or KingsFinger or Buer or dc.en.mob.boss.KingsHand or dc.en.mob.boss.Queen;

    private static void ReplayGuestHit(Mob mob, int attackerId, double damage,
        NetNode.ExecutionPerks perks = NetNode.ExecutionPerks.None, NetNode.HitSource source = default)
    {
        // A positive result has passed the actual player's directional check.
        // Rechecking it with the host's position or a delayed replica position
        // makes a successful backstab recoil on another machine. Tag 7 skips
        // directional blocking, leaving native mitigation and death intact.
        const int ignoreBlock = 7;
        // A remote hit must never spend the host's next-hit buffs, break
        // their invisibility, heal them or grant them combo stacks.
        TryResolveClientDirectPlayerCombatTarget(mob, attackerId, out var sender);
        var hit = AttackUtils.Class.createFromHero(source.ExtraDamage ? null : sender, damage, null);
        if (source.ExtraDamage) hit.dmgType = new dc.DamageType.ExtraDamage();
        if (HasDirectionalReaction(mob)) hit.addTag(ignoreBlock);
        if (source.Valid)
        {
            // The infection bonus was already part of the owner's roll.
            hit.dmgMultiplier = 1;
            hit.sourceTier = source.Tier;
            hit.useHeroScaling = source.HeroScaling;
        }
        ResolveGuestImpact(hit, mob, perks, source);
        ApplyWeaponPush(mob, hit, source.Push);
    }

    private const string ShieldEvent = "@guard:enforcer";

    private static void OnEnforcerHit(Hook_Enforcer.orig_applyAttackResult orig, Enforcer mob, AttackData hit)
    {
        if (IsCosmeticStrike(hit)) return;
        var net = LobbySession.NetRef;
        if (suppressMobHitSendDepth != 0 || net is not { IsAlive: true, HasRemote: true } ||
            !mob.shielded || !hit.isBlocked() || !IsSyncMob(mob) ||
            !TryGetCurrentLevelIdentityToken(out var generation) ||
            (!net.IsHost && !IsDamageFromLocalPlayer(hit)))
        {
            orig(mob, hit);
            return;
        }

        var room = MobRoom(mob._level);
        if (!net.IsHost && (room < 0 || !IsInHeroRoom(mob))) return;
        var before = mob.shieldHealth;
        orig(mob, hit);
        if (mob.destroyed || mob.life <= 0 || !ReferenceEquals(net, LobbySession.NetRef) ||
            !TryGetCurrentLevelIdentityToken(out var current) || current != generation) return;
        var wear = before - mob.shieldHealth;
        if (wear <= 0 || !double.IsFinite(wear)) return;
        if (net.IsHost)
        {
            SendShieldState(mob);
            return;
        }
        TryGetMobSyncId(mob, out int id);
        SendClientHit(net, mob, id, generation, new ClientHitIntent(mob.life, wear,
            GetWorldX(mob), GetWorldY(mob), BuildMobStateTypeSignature(mob), room, GuardOnly: true));
    }

    private static void ApplyGuestShieldWear(Enforcer mob, double wear)
    {
        if (mob.shielded && wear > 0 && double.IsFinite(wear))
            ReplayShieldWear(mob, System.Math.Min(wear, mob.shieldHealth + 1));
        if (!mob.destroyed && mob.life > 0) SendShieldState(mob);
    }

    private static void ReplayShieldWear(Enforcer mob, double wear)
    {
        // Native Block consumes finalMissedDmg and plays the shield break.
        // No attacker here: only the player who hit it gets the native recoil.
        RunWithSuppressedMobHitSend(() =>
        {
            var hit = AttackUtils.Class.createFromHero(null, 1.0, null);
            hit.hitResult = new dc.HitResult.Block();
            hit.finalDmg = 0;
            hit.finalMissedDmg = wear;
            mob.applyAttackResult(hit);
        });
    }

    private static void SendShieldState(Enforcer mob)
    {
        // 0 is reserved by the attack packet. 1 = broken, higher = remaining.
        int remaining = mob.shielded ? (int)System.Math.Clamp(
            System.Math.Round(mob.shieldHealth * 1000000), 1, int.MaxValue - 1) : 0;
        TrySendHostMobAttack(mob, ShieldEvent, false, 1 + remaining);
    }

    private static void ReceiveShieldState(Enforcer mob, int? data)
    {
        if (!mob.shielded || mob.life <= 0 || data is not > 0) return;
        if (data == 1)
            ReplayShieldWear(mob, mob.shieldHealth + 1);
        else
            mob.shieldHealth = (data.Value - 1) / 1000000.0;
    }

    private static bool EnsureElitePower(Mob mob, string id)
    {
        if (mob.life <= 0 || !IsSyncMob(mob) || mob is Boss) return false;
        if (mob.eliteSkillId?.ToString() == id && mob.eSpecialAtkUpdate != null) return true;
        if (id is not ("horizontalWall" or "cage") && !IsElectricSkill(id)) return false;

        // The registry's setElite(true) deliberately disables random specials.
        // Once the host announces a specific power, use the native initializer
        // with that exact choice. Never invalidate a live or queued attack.
        if (HasLocalQueuedOrChargingSkill(mob)) return false;
        const int noElitePower = 102760448;
        var state = EliteCasts.GetOrCreateValue(mob);
        if (state.FailedPower == id) return false;
        state.FailedPower = id;
        mob.eliteSkillId = id.AsHaxeString();
        if (!mob.elite)
        {
            var oldLife = mob.life;
            var oldMax = mob.maxLife;
            mob.setElite(false);
            if (!mob.destroyed) ApplyAuthoritativeLifeState(mob, oldLife, oldMax);
        }
        else
        {
            ClearPowerTimer(mob, noElitePower);
            mob.eSpecialAtkUpdate = null!;
            mob.eSpecialAtkInterrupt = null!;
            mob.initSkills();
        }
        if (mob.destroyed || mob.eliteSkillId?.ToString() != id || mob.eSpecialAtkUpdate == null)
            return false;
        state.FailedPower = null;
        return true;
    }

    private static bool HasWallTimer(Mob mob, int key) => mob.cd?.fastCheck?.exists(key) == true;

    private static void ClearPowerTimer(Mob mob, int key)
    {
        var cd = mob.cd;
        if (cd?.fastCheck?.get(key) is not { } timer) return;
        cd.cdList.remove(timer);
        cd.fastCheck.remove(key);
    }

    private sealed class EliteCast
    {
        internal string? FailedPower;
        internal int Number;
        internal bool Playing;
    }

    private static readonly ConditionalWeakTable<Mob, EliteCast> EliteCasts = new();

    private static void UpdateEliteWall(Hook_Mob.orig_fixedUpdate orig, Mob mob, bool host, WallPower power)
    {
        var cast = EliteCasts.GetOrCreateValue(mob);
        if (host)
        {
            orig(mob);
            if (mob.destroyed || mob.life <= 0) return;
            var active = HasWallTimer(mob, power.Active);
            if (active == cast.Playing) return;
            cast.Playing = active;
            if (active) ++cast.Number;
            TrySendHostMobAttack(mob, power.Event, false, active ? cast.Number : -cast.Number);
            return;
        }

        // The native update also rolls the next wall when its cooldown ends.
        // Let it advance a confirmed cast only, never start a second local one.
        if (cast.Playing && HasWallTimer(mob, power.Active) &&
            (power.Event == CageEvent || HasWallTimer(mob, power.Cooldown)))
        {
            orig(mob);
            return;
        }
        cast.Playing = false;
        var update = mob.eSpecialAtkUpdate;
        mob.eSpecialAtkUpdate = null!;
        try { orig(mob); }
        finally
        {
            if (!mob.destroyed && mob.eSpecialAtkUpdate == null && mob.eliteSkillId?.ToString() == power.Id)
                mob.eSpecialAtkUpdate = update;
        }
    }

    private static void ReceiveEliteWall(Mob mob, NetNode.MobAttack attack)
    {
        if (attack.Data is not int number || number is 0 or int.MinValue ||
            !IsClient(LobbySession.NetRef) || mob.life <= 0 || mob.cd == null) return;
        var power = attack.SkillId == CageEvent ? Cage : Horizontal;
        var cast = EliteCasts.GetOrCreateValue(mob);
        if (number < 0)
        {
            if (-number < cast.Number) return;
            cast.Number = -number;
            if (cast.Playing && mob.eliteSkillId?.ToString() == power.Id)
                mob.eSpecialAtkInterrupt?.Invoke();
            cast.Playing = false;
            return;
        }
        if (number <= cast.Number || !IsInHeroRoom(mob) || mob._level?.map is not { } map) return;
        var x = attack.X / PixelsPerCase;
        var y = attack.Y / PixelsPerCase;
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x >= map.wid || y >= map.hei ||
            !EnsureElitePower(mob, power.Id)) return;

        // A previous cooldown can overlap the new preview under jitter.
        // Clear only this power's timers, never a hero's damage cooldown.
        ClearPowerTimer(mob, power.Cooldown);
        ClearPowerTimer(mob, power.Active);
        ClearPowerTimer(mob, power.Preview);
        var old = (mob.cx, mob.cy, mob.xr, mob.yr, mob.aTarget);
        try
        {
            // The first call checks target range, stores the world coordinates
            // and draws a warning. The host already did the range check. Use
            // a zero distance only for setup, preserving the real combat target.
            mob.cx = (int)x;
            // Feet exactly on a platform belong to the open cell above it
            // (yr == 1). The cage checks ground solidity before drawing.
            mob.cy = System.Math.Max(0, (int)System.Math.Ceiling(y) - 1);
            mob.xr = x - mob.cx;
            mob.yr = y - mob.cy;
            mob.aTarget = mob;
            mob.eSpecialAtkUpdate.Invoke();
            cast.Number = number;
            cast.Playing = HasWallTimer(mob, power.Active);
        }
        finally
        {
            (mob.cx, mob.cy, mob.xr, mob.yr, mob.aTarget) = old;
        }
    }
}

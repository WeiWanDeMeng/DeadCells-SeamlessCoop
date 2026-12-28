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
    internal enum VisualStep { Continue, End, Pierce, Bounce }

    // A star can only hit its one designated target. Other projectiles may
    // pass through scenery or have more pierces. The glaive spends its last
    // charge on contact, whereas a normal arrow gets one more flight.
    internal static VisualStep AfterContact(int remaining, bool passThrough, bool star, bool glaive)
    {
        if (star) return VisualStep.End;
        if (passThrough) return VisualStep.Continue;
        if (remaining <= 0 || glaive && remaining == 1) return VisualStep.End;
        return glaive ? VisualStep.Bounce : VisualStep.Pierce;
    }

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
        InstallChargeHooks();
        dc.tool.Hook_Weapon._executeImpl += (orig, weapon, charge) =>
        {
            using var swing = new WeaponContact(weapon);
            using var read = new KillRead(weapon is dc.tool.weap.dual.TickScythe ? weapon : null);
            if (weapon is dc.tool.weap.WreckingBall && weapon.get_cycle() == 2 &&
                WorldSync.SameRuntimeObject(weapon.owner, WorldSync.me)) _ballSwing++;
            orig(weapon, charge);
        };
        Hook_Bullet.onTouchValidTarget += OnProjectileContact;
        dc.tool.weap.Hook_KingScepter.push += (orig, weapon, target) =>
        {
            using var contact = new WeaponContact(weapon);
            orig(weapon, target);
        };
        dc.tool.weap.sh.Hook_DashShield.push += (orig, shield, target) =>
        {
            using var contact = new WeaponContact(shield);
            orig(shield, target);
        };
        dc.en.ltrap.Hook_TriggerTrap.fixedUpdate += (orig, trap) =>
        {
            var previous = _levelTrap;
            _levelTrap = true;
            try { orig(trap); }
            finally { _levelTrap = previous; }
        };
        // Gilded Yumi can trigger its area knockback by hitting terrain
        // after the original contact has already returned.
        Hook_Bullet.block += (orig, bullet, silent) =>
        {
            if (bullet.atk?.sourceWeapon is not dc.tool.weap.bow.HeavyBow bow)
            {
                orig(bullet, silent);
                return;
            }
            using var impact = new WeaponCamera.Impact(KingWeaponSupport.IsKingWeapon(bow));
            using var contact = new WeaponContact(bow);
            orig(bullet, silent);
        };
        Hook_S_ProtectorMushroom.onTouch += (orig, pet, target) =>
        {
            if (target is not Mob || !WorldSync.SameRuntimeObject(pet.chargingTarget, target))
            {
                orig(pet, target);
                return;
            }
            using var contact = new WeaponContact(pet);
            orig(pet, target);
        };
        Hook_Mob.onTouchWall += (orig, mob, direction) =>
        {
            var previous = _collider;
            _collider = mob;
            try { orig(mob, direction); }
            finally { _collider = previous; }
        };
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
        Hook_SpikedSatyr.applyAttackResult += OnSatyrHit;
        Hook_Ninja.onDamage += OnNinjaDamage;
        // Mob.onDamage multiplies just its small horizontal flinch by this
        // factor. Keep native diminishing returns, magnitude and existing bdx.
        // Weapon.bump, pulls and launches are applied separately.
        dc.Hook_Entity.getDiminishingFactor += (orig, target, key, start, limit, duration) =>
        {
            var factor = orig(target, key, start, limit, duration);
            if (key != 65 || start != 3 || limit != 7 || duration != null || factor <= 0 ||
                _guestImpact.Source.Contact.Side is not (-1 or 1) ||
                !WorldSync.SameRuntimeObject(target, _guestImpact.Target) ||
                _guestImpact.Attack?.source is not KingSkin { destroyed: false } sender) return factor;
            var dx = GetWorldX(sender) - GetWorldX(target);
            return dx * _guestImpact.Source.Contact.Side < 0 ? -factor : factor;
        };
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
                victim is dc.en.inter.PulleyAttachPoint && IsCosmeticStrike(hit) ||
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
            // Fire hits directly. Fall damage can also have been scheduled
            // just before the player went down. Keep the native return timer.
            if (victim == null || victim is Ghost.GhostBase.GhostKing ||
                victim is Hero && WorldSync.IsLocalPlayerDowned() &&
                    (hit.source is AmazonManager || hit.dmgType is dc.DamageType.Fall) &&
                    WorldSync.IsEntityDownedForCombat(victim) ||
                _replicaLanding != null && hit.source == null && WorldSync.SameRuntimeObject(victim, _replicaLanding) ||
                victim is Mob dotTarget && IsDisplayTick(hit, dotTarget) ||
                victim is Hero && (_steppingRemoteRoom || hit.source is Mob source &&
                    !WorldSync.SameRuntimeObject(source._level, victim._level)) ||
                victim is KingSkin && (hit.source is Mob { elite: true } or ShopMimic) &&
                    LobbySession.NetRef is { IsAlive: true, HasRemote: true } ||
                victim is Mob or Hero or dc.en.inter.PulleyAttachPoint && IsCosmeticStrike(hit))
            {
                MarkSkippedImpact(hit, victim);
                return;
            }
            if (victim is Mob && hit.source is Hero && WorldSession is { IsHost: false } &&
                !KingWeaponSupport.IsInKingContext && WorldSync.SameRuntimeObject(hit.source, WorldSync.me))
                ReadWeaponResult(orig, hit, victim);
            else orig(hit, victim);
        };
    }

    private static bool ForeignMimicTarget(dc.Entity? source, dc.Entity? target) =>
        source is ShopMimic && target is KingSkin && WorldSession != null;

    private static bool CanStartSpin(Mob mob) =>
        CanUpdateCharge(mob) && mob._team?.opponentsIterator != null &&
        mob is Spinner { spinning: false, hitArea: not null } or CastleKnight { spinning: false, hitArea: not null };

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
            using var read = new KillRead(bullet.atk?.sourceWeapon is dc.tool.weap.MoneyShooter ||
                bullet is dc.en.bu.Shark ? bullet.atk?.sourceWeapon : null);
            if (bullet is dc.en.bu.WreckingBallHero)
            {
                var previous = _ballImpact;
                _ballImpact = bullet.atk;
                try { orig(bullet, victim); }
                finally { _ballImpact = previous; }
            }
            else
            {
                orig(bullet, victim);
                // The shooter's native star can also survive a successful hit
                // when it pierces or the target allows shots through. It cannot
                // acquire another target or hit this one twice.
                if (bullet is dc.en.bu.ShootingStar { destroyed: false } star &&
                    WorldSync.SameRuntimeObject(star.target, victim))
                    star.destroy();
            }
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

        KingWeaponSupport.WithKingContext(owner, shooter, () =>
        {
            var attack = bullet.atk;
            int remaining = bullet.pierceCount;
            orig(bullet, victim);

            // MarkSkippedImpact correctly makes the replay a miss for damage,
            // perks and kill credit. Bullet.onTouchValidTarget then also skips
            // its lifetime branch. Restore just that branch for this contact,
            // leaving the attack a miss even inside projectile callbacks.
            if (victim is not Mob || bullet.destroyed || bullet.pierceCount != remaining ||
                attack?.hitResult is not dc.HitResult.Miss ||
                !WorldSync.SameRuntimeObject(bullet.atk, attack) ||
                !WorldSync.SameRuntimeObject(attack.lastHitTarget, victim)) return;

            var glaive = bullet as dc.en.bu.LaserGlaiveBullet;
            var step = ProjectileContact.AfterContact(remaining, victim.dontStopBullets,
                bullet is dc.en.bu.ShootingStar, glaive != null);
            if (step == ProjectileContact.VisualStep.Continue) return;
            if (glaive != null)
                level.fx.playWeaponFx(victim, "fxAtkALaserGlaive_hit".AsHaxeString(), Ref<double>.Null, null, null, null);
            if (step == ProjectileContact.VisualStep.End)
            {
                bullet.destroy();
                return;
            }
            bullet.pierceCount = remaining - 1;
            bullet.onPierce();
            if (step != ProjectileContact.VisualStep.Bounce || glaive == null || glaive.destroyed) return;
            glaive.hitEntities.remove(victim);
            glaive.hitEntities.push(victim);
            glaive.bounce();
            if (!glaive.destroyed) glaive.ignoreWalls = true;
        });
    }

    private static bool IsCosmeticStrike(AttackData hit) =>
        suppressMobHitSendDepth == 0 && KingWeaponHooks.IsKingWeaponAttack(hit);

    private static NetNode.HitContact CaptureHitContact(Mob mob, AttackData hit, dc.Entity actor)
    {
        var x = GetWorldX(mob);
        var impact = hit.carrier is { destroyed: false } carrier ? carrier : actor;
        var side = GetWorldX(impact) < x ? -1 : 1;
        if (mob is SpikedSatyr && (hit.hasTag(18) ||
            hit.carrier == null && !hit.hasTag(14) && !hit.hasTag(29)))
        {
            // turnBack uses the source even for a tagged projectile.
            var from = GetWorldX(actor) < x ? -1 : 1;
            if (from == mob.dir)
                return new(side, from < 0 ? NetNode.HitReaction.SatyrFacingLeft : NetNode.HitReaction.SatyrFacingRight);
        }
        if (mob is Ninja && actor is Hero hero && CanProvokeCrawl(mob, hero))
            return new(side, NetNode.HitReaction.NinjaCrawl);
        return new(side);
    }

    // Ninja.onDamage tests the real hero's facing, center distance and space
    // behind them. The remote avatar is a KingSkin and fails its Hero check.
    private static bool CanProvokeCrawl(Mob mob, Hero hero)
    {
        double x = hero.cx + hero.xr;
        double dx = mob.cx + mob.xr - x;
        double dy = mob.cy + mob.yr - hero.cy - hero.yr - (mob.hei - hero.hei) / 48.0;
        if (dx * dx + dy * dy > 81 || hero.dir != (dx < 0 ? -1 : 1)) return false;
        var platform = hero.get_pf();
        if (platform == null) return false;
        var edge = dx > 0 ? platform.left : platform.left + platform.wid;
        return System.Math.Abs(x - edge) >= 3;
    }

    private static void OnNinjaDamage(Hook_Ninja.orig_onDamage orig, Ninja mob, AttackData hit)
    {
        orig(mob, hit);
        if (_guestImpact.Source.Contact.Reaction != NetNode.HitReaction.NinjaCrawl || mob.destroyed || mob.life <= 0 ||
            !WorldSync.SameRuntimeObject(mob, _guestImpact.Target) ||
            !WorldSync.SameRuntimeObject(hit, _guestImpact.Attack) ||
            mob.cd is not { fastCheck: { } timers, cdList: { } list } cd) return;

        // Arm the native two-second opportunity. behaviourAi decides whether
        // it can actually crawl, and which player it is currently targeting.
        const int crawlWindow = -2095054848;
        double frames = cd.baseFps * 2;
        if (timers.get(crawlWindow) is { } current)
        {
            if (current is dc.tool._Cooldown.CdInst timer && timer.frames < frames)
                timer.frames = frames;
            return;
        }
        var entry = new dc.tool._Cooldown.CdInst(crawlWindow, frames);
        timers.set(crawlWindow, entry);
        list.push(entry);
    }

    // A turn can reach the simulation before the player sees it. Record the
    // logical facing used to draw this actor, not the sign of the final sprite
    // scale (the native chill and idleChill animations mirror it).
    private sealed class SatyrView
    {
        internal int Direction;
        internal double Frame;
    }

    private static readonly ConditionalWeakTable<SpikedSatyr, SatyrView> SatyrViews = new();

    private static void RecordSatyrView(SpikedSatyr mob)
    {
        if (mob.destroyed || mob.life <= 0 || mob.spr == null || !mob.isOnScreen || !IsInHeroRoom(mob)) return;
        var view = SatyrViews.GetOrCreateValue(mob);
        view.Direction = mob.dir;
        view.Frame = GetCurrentFrame(mob);
    }

    private static void OnSatyrHit(Hook_SpikedSatyr.orig_applyAttackResult orig, SpikedSatyr mob, AttackData hit)
    {
        if (IsCosmeticStrike(hit)) return;
        if (WorldSession is not { } net || !IsSyncMob(mob))
        {
            orig(mob, hit);
            return;
        }

        int direction = mob.dir;
        int shown = direction;
        bool blockTurn;
        bool guestFront = false;
        if (net.IsHost && WorldSync.SameRuntimeObject(mob, _guestImpact.Target) &&
            WorldSync.SameRuntimeObject(hit, _guestImpact.Attack))
        {
            // Never let a second position sample decide contact. Even a valid
            // front hit can arrive before the avatar crosses the enemy.
            blockTurn = true;
            guestFront = _guestImpact.Source.Contact.AllowsTurn(direction);
        }
        else if (suppressMobHitSendDepth == 0 && (hit.source is Hero || IsCompanion(hit.source)) &&
                 (hit.carrier == null || hit.hasTag(18)) && IsDamageFromLocalPlayer(hit))
        {
            // Ignore a dormant actor's last frame after a room or camera change.
            if (mob.isOnScreen && IsInHeroRoom(mob) && SatyrViews.TryGetValue(mob, out var view) &&
                view.Direction is 1 or -1 && GetCurrentFrame(mob) - view.Frame is >= 0 and <= 6)
                shown = view.Direction;
            blockTurn = !net.IsHost || direction != shown;
        }
        else blockTurn = false;
        if (!blockTurn)
        {
            orig(mob, hit);
            return;
        }

        // A frontal hit checks turnBack.isReady() *before* interrupting the
        // current attack. A replica must wait for the host; a host that has
        // already turned must not start a second turn from the previous pose.
        var turn = TryGetMobOldSkill(mob, "turnBack", out var skill) && skill.active ? skill : null;
        if (turn != null) turn.active = false;
        // Leave tag exemptions, roll immunity, damage and recoil to vanilla.
        try
        {
            if (direction != shown) mob.dir = shown;
            orig(mob, hit);
        }
        finally
        {
            if (!mob.destroyed && direction != shown && mob.dir == shown) mob.dir = direction;
            if (turn is { destroyed: false }) turn.active = true;
        }

        // Same post-hit gates and order as SpikedSatyr.applyAttackResult.
        // Recheck the host's facing and skill state *after* damage and stun.
        if (!guestFront || mob.destroyed || mob.life <= 0 || mob.dir != direction ||
            mob.spr == null || mob._level?.fx == null || turn is not { destroyed: false } ||
            mob.get_mvWalk() is not { curJump: null } || mob.moveBlocked() || mob.isUnconscious() ||
            HasWallTimer(mob, SatyrRoll) || !turn.isReady()) return;
        BeginSatyrTurn(mob, turn);
    }

    private const int SatyrRoll = 595591168;

    private static void BeginSatyrTurn(SpikedSatyr mob, dc.tool.skill.OldSkill turn)
    {
        mob.interruptSkills();
        mob.unlockAi();
        ClearPowerTimer(mob, 2113929216);
        turn.prepare(null);
    }

    // turnBack is a plain OldSkill. A local hit can start the wind-up on a
    // replica, and its own timer can flip a direction already sent by the host.
    private static bool IsLocalSatyrTurn(Mob? mob, dc.tool.skill.OldSkill? skill) =>
        mob is SpikedSatyr && WorldSession is { IsHost: false } && skill?.id?.ToString() == "turnBack" &&
        IsSyncMob(mob) && !IsClientNetworkAttackReplayAllowed(mob);

    private static void ReplaySatyrTurn(SpikedSatyr mob, ClientMobAttackIntent intent)
    {
        if (mob.destroyed || mob.life <= 0 || mob.spr == null || mob._level?.fx == null ||
            !IsInHeroRoom(mob) || !DoesLevelMatchCurrentIdentityLocked(mob._level) ||
            intent.AttackDir is not (1 or -1) || !TryGetMobOldSkill(mob, "turnBack", out var turn)) return;

        RegisterClientNetworkAttackExecuted(mob);
        // A turn supersedes the previous wind-up. Clear stale roll contact
        // without stopRoll, which would apply a collision stun to the replica.
        ClearPowerTimer(mob, SatyrRoll);
        if (IsQueuedOldSkillId(mob, "roll")) mob.queuedOldSkill = null!;
        if (intent.SkillId == OldSkillPreparePacketPrefix + "turnBack")
        {
            mob.dir = intent.AttackDir;
            turn.resetCoolDown();
            BeginSatyrTurn(mob, turn);
            return;
        }

        // The execute packet carries the direction AFTER the native flip.
        // Replay the animation and cooldown once even if a snapshot got here first.
        mob.dir = -intent.AttackDir;
        try { turn.execute(null); }
        finally { if (!mob.destroyed) mob.dir = intent.AttackDir; }
    }

    // SpikedSatyr retaliates without a guard status. Other enemies can drop
    // their guard between the actual contact and the replay. Keep the native
    // Hero source for unrelated encounters (notably the Collector's flask).
    private static bool HasDirectionalReaction(Mob mob) =>
        mob is Shield or BackShield or Earthquaker or Enforcer or ThrowableMushroom or
            SpikedSatyr or KingsFinger or Buer or dc.en.mob.boss.KingsHand or dc.en.mob.boss.Queen;

    // The attack already contains the affixes selected by vanilla. In
    // particular the backpack can hold the same kind as either hand.
    private static NetNode.DeathControl ReadDeathControl(AttackData hit)
    {
        if (hit.affixes is not { length: > 0 } || hit.isBlocked()) return default;
        var effects = NetNode.DeathControl.None;
        if (hit.hasAffix("DeathRoot".AsHaxeString())) effects |= NetNode.DeathControl.Root;
        if (hit.hasAffix("DeathFreeze".AsHaxeString())) effects |= NetNode.DeathControl.Freeze;
        if (hit.hasAffix("HeavyDeathThaw".AsHaxeString())) effects |= NetNode.DeathControl.Slow;
        if (hit.hasAffix("DeathExplosion".AsHaxeString())) effects |= NetNode.DeathControl.Explosion;
        return effects;
    }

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
        else if (source.Element.Valid)
        {
            hit.dmgType = source.Element.Id switch
            {
                NetNode.ElementalHit.Fire or NetNode.ElementalHit.OilFire => new dc.DamageType.Fire(),
                NetNode.ElementalHit.Bleed => new dc.DamageType.Bleed(),
                NetNode.ElementalHit.Burst => new dc.DamageType.BleedExplosion(),
                NetNode.ElementalHit.Poison => new dc.DamageType.Poison(),
                NetNode.ElementalHit.Shock => new dc.DamageType.Electricity(),
                NetNode.ElementalHit.PhysicalTick => new dc.DamageType.PhysicalAffect(),
                _ => hit.dmgType
            };
        }
        if (HasDirectionalReaction(mob)) hit.addTag(ignoreBlock);
        // applyHit records a timed mark on the actual victim. Mob.onDie
        // checks it once, even after an equipment swap or an ally's finisher.
        if ((source.OnDeath & NetNode.DeathControl.Root) != 0) hit.addAffix("DeathRoot".AsHaxeString());
        if ((source.OnDeath & NetNode.DeathControl.Freeze) != 0) hit.addAffix("DeathFreeze".AsHaxeString());
        if ((source.OnDeath & NetNode.DeathControl.Slow) != 0) hit.addAffix("HeavyDeathThaw".AsHaxeString());
        if ((source.OnDeath & NetNode.DeathControl.Explosion) != 0) hit.addAffix("DeathExplosion".AsHaxeString());
        if (source.Valid)
        {
            // The owner's roll already includes the infection and crit
            // multipliers. A wet target marks electric hits critical on
            // both machines, even if the replay has no weapon or tags.
            hit.dmgMultiplier = 1;
            hit.critMul = 1;
            hit.sourceTier = source.Tier;
            hit.useHeroScaling = source.HeroScaling;
        }
        ResolveGuestImpact(hit, mob, perks, source, attackerId);
        if (source.Element.Id == NetNode.ElementalHit.OilFire && hit.isSuccess() &&
            !mob.destroyed && mob.life > 0 && mob.hasAffect(NetNode.MobControl.Oil))
            ReplayOilConsumption(mob);
        if (source.Element.Id == NetNode.ElementalHit.Burst || source.Element.Frames > 0 && hit.isSuccess())
            ShowGuestElement(mob, source.Element, attackerId);
        ApplyWeaponPush(mob, hit, source.Push, attackerId, perks);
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

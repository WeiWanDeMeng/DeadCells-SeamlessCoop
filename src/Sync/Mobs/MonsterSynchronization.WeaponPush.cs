using dc.en;
using dc.en.mob;
using dc.tool;
using dc.tool.atk;
using dc.tool.weap;
using dc.tool.weap.bow;
using dc.tool.weap.sh;
using HaxeProxy.Runtime;
using SeamlessCoop.Ghost;
using PushKind = NetNode.PushKind;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Native melee and projectile code calls bump AFTER AttackUtils.hit has
    // returned. Keep the hit until this synchronous callback ends, never until
    // the next frame. Nested weapon callbacks have independent target lists.
    private readonly record struct WeaponHit(Mob Target, int Id, ClientHitIntent Intent, NetNode.WeaponPush Push);

    [ThreadStatic] private static HaxeProxyBase? _strikingSource;
    [ThreadStatic] private static List<WeaponHit>? _weaponHits;

    internal readonly ref struct WeaponContact
    {
        private readonly HaxeProxyBase? _previousSource;
        private readonly List<WeaponHit>? _previousHits;
        private readonly NetNode? _net;
        private readonly int _generation;
        private readonly bool _nested;

        internal WeaponContact(HaxeProxyBase? source)
        {
            // A projectile can call its base contact method and then apply a
            // push in the override. Flush only when the outer contact exits.
            if (source != null && WorldSync.SameRuntimeObject(source, _strikingSource))
            {
                _nested = true;
                return;
            }
            _previousSource = _strikingSource;
            _previousHits = _weaponHits;
            _strikingSource = null;
            _weaponHits = null;
            if (source == null || WorldSession is not { IsHost: false } guest || KingWeaponSupport.IsInKingContext) return;
            var owner = source switch
            {
                Weapon weapon when !KingWeaponSupport.IsKingWeapon(weapon) => weapon.owner,
                S_ProtectorMushroom pet => pet.parent,
                dc.pow.Shockwave wave => wave.owner,
                _ => null
            };
            if (!WorldSync.SameRuntimeObject(owner, WorldSync.me) || !TryGetCurrentLevelIdentityToken(out _generation)) return;
            _net = guest;
            _strikingSource = source;
        }

        public void Dispose()
        {
            if (_nested) return;
            var hits = _weaponHits;
            _strikingSource = _previousSource;
            _weaponHits = _previousHits;
            if (hits == null || _net == null || !ReferenceEquals(_net, WorldSession) ||
                !TryGetCurrentLevelIdentityToken(out var now) || now != _generation) return;
            foreach (var hit in hits)
            {
                var intent = hit.Intent;
                if (hit.Push.Valid)
                    intent = intent with { Source = intent.Source with { Push = hit.Push } };
                if (intent.Damage <= 0 && !intent.Control.Valid && !intent.PushOnly) continue;
                SendClientHit(_net, hit.Target, hit.Id, _generation, intent);
            }
        }
    }

    private static bool QueueWeaponHit(NetNode net, Mob target, int id, int generation,
        ClientHitIntent hit, AttackData attack)
    {
        if (_strikingSource is not { } source ||
            !attack.isSuccess() || !ReferenceEquals(net, WorldSession) ||
            !TryGetCurrentLevelIdentityToken(out var current) || generation != current) return false;
        if (hit.Source.Element.Id == NetNode.ElementalHit.Burst)
        {
            (_weaponHits ??= []).Add(new(target, id, hit, default));
            return true;
        }
        bool matches = source switch
        {
            S_ProtectorMushroom => WorldSync.SameRuntimeObject(source, attack.source),
            dc.pow.Shockwave wave => WorldSync.SameRuntimeObject(wave.item, attack.sourceItem) &&
                                      WorldSync.SameRuntimeObject(wave.owner, attack.source),
            _ => WorldSync.SameRuntimeObject(source, attack.sourceWeapon)
        };
        if (!matches) return false;
        // A grounded follow-up still carries Comb's three-second affect,
        // even when vanilla deliberately doesn't launch the target again.
        var kind = source is Comb ? PushKind.Comb : PushKind.Normal;
        (_weaponHits ??= []).Add(new(target, id, hit, new(0, 0, kind)));
        return true;
    }

    private static int LastWeaponHit(Mob target)
    {
        if (_strikingSource == null || suppressMobHitSendDepth != 0) return -1;
        if (_weaponHits is { } hits)
            for (int i = hits.Count - 1; i >= 0; --i)
                if (!hits[i].Intent.Control.Valid && hits[i].Intent.Source.Element.Id != NetNode.ElementalHit.Burst &&
                    WorldSync.SameRuntimeObject(target, hits[i].Target)) return i;
        // The hook pulls on a later fixed update, the shield counters an
        // enemy attack, and Heavy Bow can push before damaging its target.
        if (_strikingSource is not (HandHook or BumpShield or HeavyBow or ThrowingSpearWeapon or DashShield or KingScepter) ||
            target.destroyed || target.life <= 0 || !IsSyncMob(target) || !IsInHeroRoom(target) ||
            WorldSync.IsLocalPlayerDowned() || IsPendingReplicaDeath(target)) return -1;
        int room = MobRoom(target._level);
        if (room < 0) return -1;
        TryGetMobSyncId(target, out int id);
        var intent = new ClientHitIntent(0, 0, GetWorldX(target), GetWorldY(target),
            BuildMobStateTypeSignature(target), room, Perks: ReadExecutionPerks());
        (_weaponHits ??= []).Add(new(target, id, intent, default));
        return _weaponHits.Count - 1;
    }

    internal static bool CaptureWeaponPush(Mob target, double dx, double dy)
    {
        int index = LastWeaponHit(target);
        if (index < 0) return false;
        var hit = _weaponHits![index];
        var push = hit.Push with { X = hit.Push.X + dx, Y = hit.Push.Y + dy };
        if (!push.Valid) return false;
        _weaponHits[index] = hit with { Push = push };
        // Let the host simulate the impulse. A second local impulse would
        // fight pre-hit ground samples, then add to the host's velocity.
        return true;
    }

    private const int WallImpact = 104, PanImpact = 105, StunOnLand = 17, ForceLand = 65;
    private static bool IsLandingEffect(int id) => id is StunOnLand or ForceLand or NetNode.MobControl.Petrify;

    // Only the native push that arms a landing stun may carry this flag.
    // Scepter and Assault Shield can push without a preceding damage event.
    private static bool CaptureLaunch(Mob target)
    {
        if (_strikingSource is not (KingScepter or DashShield or RevengeSword)) return false;
        int index = LastWeaponHit(target);
        if (index < 0) return false;
        var hit = _weaponHits![index];
        _weaponHits[index] = hit with { Push = hit.Push with { Kind = PushKind.Launch } };
        return true;
    }

    // Both wall damage and a mob ricocheting into other enemies use a
    // source-less physical hit. Only the real native collision can spend
    // this power. A more recent, weaker push need not be the one used.
    [ThreadStatic] private static Mob? _collider;
    [ThreadStatic] private static bool _levelTrap;
    [ThreadStatic] private static DelayedOwner _armingCollision;
    [ThreadStatic] private static (Mob? Source, DelayedOwner Owner) _landing;
    private readonly record struct CollisionMark(int Kind, double Power, int Token, DelayedOwner Owner)
    {
        internal bool Active(Mob mob) => mob.getAffect(Kind, Power > 0 ? Power : null)?.uniqId == Token;
    }
    private static readonly Dictionary<int, List<CollisionMark>> Collisions = [];

    private static DelayedOwner CollisionOwner(Mob source, double power, bool wallOnly = false)
    {
        if (Collisions.Count == 0 || source.destroyed || !TryGetMobSyncId(source, out int id) ||
            !Collisions.TryGetValue(id, out var marks)) return default;
        for (int i = marks.Count - 1; i >= 0; --i)
        {
            var mark = marks[i];
            if (mark.Power == power && (!wallOnly || mark.Kind == WallImpact) && mark.Active(source))
                return mark.Owner;
        }
        return default;
    }

    private static void RecordCollision(Mob mob, int kind, double power)
    {
        if (mob.destroyed || !TryGetMobSyncId(mob, out int id) || id <= 0 ||
            mob.getAffect(kind, power > 0 ? power : null) is not { } active) return;
        // A swinging log applies the same flags as a kick. Preserve an
        // unowned collision through a ricochet instead of crediting the host.
        DelayedOwner owner;
        if (_levelTrap) owner = default;
        else if (_collider != null && kind == WallImpact) owner = CollisionOwner(_collider, power, true);
        else if (_armingCollision.Guest > 0) owner = _armingCollision;
        else if (_guestImpact.AttackerId > 0 && WorldSync.SameRuntimeObject(_guestImpact.Target, mob))
            owner = new(null, _guestImpact.AttackerId, _guestImpact.Perks);
        else owner = new(WorldSync.me);
        if (!Collisions.TryGetValue(id, out var marks)) Collisions[id] = marks = [];
        for (int i = marks.Count - 1; i >= 0; --i)
        {
            var old = marks[i];
            if (old.Kind == kind && old.Power == power || !old.Active(mob))
                marks.RemoveAt(i);
        }
        marks.Add(new(kind, power, active.uniqId, owner));
    }

    private static DelayedOwner ReadCollision(Mob victim, AttackData hit)
    {
        if (_landing.Source is { } falling && hit.sourceItem == null &&
            (hit.source == null && WorldSync.SameRuntimeObject(falling, victim) &&
                 hit.dmgType is dc.DamageType.Physical or dc.DamageType.Fall ||
             WorldSync.SameRuntimeObject(falling, hit.source) && hit.dmgType is dc.DamageType.Physical))
            return _landing.Owner;
        if (_collider == null || Collisions.Count == 0 || hit.source != null || hit.sourceItem != null ||
            hit.dmgType is not dc.DamageType.Physical || !TryConvertAttackDamageScalar((object?)hit.baseDmg, out var power))
            return default;
        return CollisionOwner(_collider, power);
    }

    // The replicated fall height can cross the vanilla damage threshold
    // on a different frame, or after Comb's no-fall-damage affect expired.
    // Keep native landing and movement, but leave the hit and splash to
    // the host. Personal encounters and solo play still resolve locally.
    [ThreadStatic] private static Mob? _replicaLanding;

    private static void OnMobLand(Hook_Mob.orig_onLand orig, Mob mob, double height)
    {
        var previous = _replicaLanding;
        var outer = _landing;
        _replicaLanding = WorldSession is { IsHost: false } && IsSyncMob(mob) ? mob : null;
        // Native onLand removes the effects before the direct hit, then
        // splashes nearby mobs even if the falling one died. Keep credit
        // only through this landing and never infer it from last damage.
        var credit = WorldSession is { IsHost: true } ? CollisionOwner(mob, 0) : default;
        _landing = credit != default && !mob.hasAffect(63) ? (mob, credit) : default;
        try { orig(mob, height); }
        finally { _replicaLanding = previous; _landing = outer; }
    }

    private static bool CaptureKickPower(Mob target, int affect, Ref<double> value)
    {
        var kind = _strikingSource switch
        {
            BumpBoots => PushKind.Kick,
            MultiKickBoots or BumpShield => PushKind.MultiKick,
            S_ProtectorMushroom => PushKind.Mushroom,
            NunchuckPan => PushKind.Pan,
            HeavyBow => PushKind.HeavyBow,
            dc.pow.Shockwave => PushKind.Wave,
            ThrowingSpearWeapon => PushKind.Spear,
            HandHook => PushKind.Hook,
            _ => PushKind.Normal
        };
        if (kind == PushKind.Normal || (kind == PushKind.Pan) != (affect == PanImpact) || value.IsNull) return false;
        int index = LastWeaponHit(target);
        if (index < 0 || value.Value is not (> 0 and <= 100000000)) return false;
        var hit = _weaponHits![index];
        _weaponHits[index] = hit with { Push = hit.Push with { Kind = kind, WallPower = value.Value } };
        return true;
    }

    private static void ApplyWeaponPush(Mob target, AttackData? hit, NetNode.WeaponPush push,
        int attacker, NetNode.ExecutionPerks perks)
    {
        if (!push.Valid || target.destroyed || target.life <= 0 || target.onDieDone ||
            OwnsOutro(target) || KeeperChangingPhase(target)) return;
        if (hit == null)
        {
            if (!push.CanStandAlone || target.cd?.fastCheck == null || target._level?.fx == null ||
                !IsSyncMob(target) || StoryActorProtected(target) || target.hasAffect(ShieldAffect) ||
                target.hasAffect(5) || IsBossOwnedTransientPart(target)) return;
        }
        else if (!hit.isSuccess() || hit.isBlocked()) return;
        // Comb.hitFromWeapon uses affect 63 on every contact. The attacker
        // already selected the grounded / airborne variant for this swing.
        if (push.Kind == PushKind.Comb) target.setAffectS(63, 3, Ref<double>.Null, null);
        if (push.WallPower > 0 || push.Kind == PushKind.Launch)
        {
            var previous = _armingCollision;
            _armingCollision = new(null, attacker, perks);
            try
            {
                // Preserve each attack's native collision window and movement flags.
                if (push.Kind is PushKind.Kick or PushKind.MultiKick or PushKind.Spear or PushKind.Wave or PushKind.Launch)
                    target.setAffectS(StunOnLand, push.Kind == PushKind.Wave ? 5 : 3, Ref<double>.Null, null);
                if (push.Kind is PushKind.Kick or PushKind.HeavyBow)
                    target.setAffectS(ForceLand, 5, Ref<double>.Null, null);
                if (push.Kind == PushKind.Hook) target.setAffectS(74, 0.1, Ref<double>.Null, null);
                if (push.WallPower > 0)
                {
                    var power = push.WallPower;
                    int affect = push.Kind == PushKind.Pan ? PanImpact : WallImpact;
                    double duration = push.Kind is PushKind.HeavyBow or PushKind.Spear ? 0.5 : 0.66;
                    target.setAffectS(affect, duration, Ref<double>.From(ref power), null);
                }
                else if (hit == null) target.cancelVelocities();
            }
            finally { _armingCollision = previous; }
        }
        if (push.X != 0 || push.Y != 0) target.bump(push.X, push.Y, null);
    }
}

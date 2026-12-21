using dc.en;
using dc.tool;
using dc.tool.atk;
using dc.tool.weap;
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

    [ThreadStatic] private static Weapon? _strikingWeapon;
    [ThreadStatic] private static List<WeaponHit>? _weaponHits;

    internal readonly ref struct WeaponContact
    {
        private readonly Weapon? _previousWeapon;
        private readonly List<WeaponHit>? _previousHits;
        private readonly NetNode? _net;
        private readonly int _generation;
        private readonly bool _nested;

        internal WeaponContact(Weapon? weapon)
        {
            // A projectile can call its base contact method and then apply a
            // push in the override. Flush only when the outer contact exits.
            if (weapon != null && WorldSync.SameRuntimeObject(weapon, _strikingWeapon))
            {
                _nested = true;
                return;
            }
            _previousWeapon = _strikingWeapon;
            _previousHits = _weaponHits;
            _strikingWeapon = null;
            _weaponHits = null;
            if (weapon == null || WorldSession is not { IsHost: false } guest ||
                KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsKingWeapon(weapon) ||
                !WorldSync.SameRuntimeObject(weapon.owner, WorldSync.me) ||
                !TryGetCurrentLevelIdentityToken(out _generation)) return;
            _net = guest;
            _strikingWeapon = weapon;
        }

        public void Dispose()
        {
            if (_nested) return;
            var hits = _weaponHits;
            _strikingWeapon = _previousWeapon;
            _weaponHits = _previousHits;
            if (hits == null || _net == null || !ReferenceEquals(_net, WorldSession) ||
                !TryGetCurrentLevelIdentityToken(out var now) || now != _generation) return;
            foreach (var hit in hits)
            {
                var intent = hit.Intent;
                if (hit.Push.Valid)
                    intent = intent with { Source = intent.Source with { Push = hit.Push } };
                SendClientHit(_net, hit.Target, hit.Id, _generation, intent);
            }
        }
    }

    private static bool QueueWeaponHit(NetNode net, Mob target, int id, int generation,
        ClientHitIntent hit, AttackData attack)
    {
        if (_strikingWeapon is not { } weapon ||
            !attack.isSuccess() || !ReferenceEquals(net, WorldSession) ||
            !TryGetCurrentLevelIdentityToken(out var current) || generation != current) return false;
        if (hit.Source.Element.Id == NetNode.ElementalHit.Burst)
        {
            (_weaponHits ??= []).Add(new(target, id, hit, default));
            return true;
        }
        if (!WorldSync.SameRuntimeObject(weapon, attack.sourceWeapon)) return false;
        // A grounded follow-up still carries Comb's three-second affect,
        // even when vanilla deliberately doesn't launch the target again.
        var kind = weapon is Comb ? PushKind.Comb : PushKind.Normal;
        (_weaponHits ??= []).Add(new(target, id, hit, new(0, 0, kind)));
        return true;
    }

    private static int LastWeaponHit(Mob target)
    {
        if (_weaponHits is not { } hits || suppressMobHitSendDepth != 0) return -1;
        for (int i = hits.Count - 1; i >= 0; --i)
            if (!hits[i].Intent.Control.Valid && hits[i].Intent.Source.Element.Id != NetNode.ElementalHit.Burst &&
                WorldSync.SameRuntimeObject(target, hits[i].Target)) return i;
        return -1;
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

    private const int WallImpact = 104;

    // The replicated fall height can cross the vanilla damage threshold
    // on a different frame, or after Comb's no-fall-damage affect expired.
    // Keep native landing and movement, but leave the hit and splash to
    // the host. Personal encounters and solo play still resolve locally.
    [ThreadStatic] private static Mob? _replicaLanding;

    private static void OnMobLand(Hook_Mob.orig_onLand orig, Mob mob, double height)
    {
        var previous = _replicaLanding;
        _replicaLanding = WorldSession is { IsHost: false } && IsSyncMob(mob) ? mob : null;
        try { orig(mob, height); }
        finally { _replicaLanding = previous; }
    }

    private static bool CaptureKickPower(Mob target, Ref<double> value)
    {
        if (_strikingWeapon is not (BumpBoots or MultiKickBoots) || value.IsNull) return false;
        int index = LastWeaponHit(target);
        if (index < 0 || value.Value is not (> 0 and <= 100000000)) return false;
        var hit = _weaponHits![index];
        var kind = _strikingWeapon is BumpBoots ? PushKind.Kick : PushKind.MultiKick;
        _weaponHits[index] = hit with { Push = hit.Push with { Kind = kind, WallPower = value.Value } };
        return true;
    }

    private static void ApplyWeaponPush(Mob target, AttackData hit, NetNode.WeaponPush push)
    {
        if (!push.Valid || target.destroyed || target.life <= 0 || target.onDieDone ||
            !hit.isSuccess() || hit.isBlocked() || OwnsOutro(target) || KeeperChangingPhase(target)) return;
        // Comb.hitFromWeapon uses affect 63 on every contact. The attacker
        // already selected the grounded / airborne variant for this swing.
        if (push.Kind == PushKind.Comb) target.setAffectS(63, 3, Ref<double>.Null, null);
        if (push.Kind is PushKind.Kick or PushKind.MultiKick)
        {
            // The original kick arms a short collision window. Only the
            // host's real wall contact can turn that into another hit.
            target.setAffectS(17, 3, Ref<double>.Null, null);
            if (push.Kind == PushKind.Kick) target.setAffectS(65, 5, Ref<double>.Null, null);
            var power = push.WallPower;
            target.setAffectS(WallImpact, 0.66, Ref<double>.From(ref power), null);
        }
        if (push.X != 0 || push.Y != 0) target.bump(push.X, push.Y, null);
    }
}

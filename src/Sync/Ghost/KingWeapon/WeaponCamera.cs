using dc;
using dc.en;
using dc.en.bu;
using dc.tool.weap.bow;
using WeaponContact = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization.WeaponContact;

namespace SeamlessCoop.Ghost;

internal static class WeaponCamera
{
    // A projectile can hit terrain long after the borrowed hero frame has
    // ended, even after a weapon swap. Only mute that callback's camera.
    [ThreadStatic] private static bool _remoteImpact;
    internal static bool InRemoteImpact => _remoteImpact;
    internal static bool ShouldSuppress(bool replayingWeapon) => replayingWeapon || _remoteImpact;
    private static bool Suppressed => ShouldSuppress(KingWeaponSupport.IsInKingContext);

    internal readonly ref struct Impact
    {
        private readonly bool _previous;

        internal Impact(bool remote)
        {
            _previous = _remoteImpact;
            _remoteImpact |= remote;
        }

        public void Dispose() => _remoteImpact = _previous;
    }

    internal static void Install()
    {
        // Never clear a shake or a tracking target already owned by the
        // local player. Skip only requests caused by replaying an attack.
        Hook_Viewport.bumpDir += (orig, view, dir, power) =>
        {
            if (!Suppressed) orig(view, dir, power);
        };
        Hook_Viewport.bumpAng += (orig, view, angle, power) =>
        {
            if (!Suppressed) orig(view, angle, power);
        };
        Hook_Viewport.shakeS += (orig, view, x, y, duration) =>
        {
            if (!Suppressed) orig(view, x, y, duration);
        };
        Hook_Viewport.shakeReversedS += (orig, view, x, y, duration) =>
        {
            if (!Suppressed) orig(view, x, y, duration);
        };
        Hook_Viewport.cancelShake += (orig, view) =>
        {
            if (!Suppressed) orig(view);
        };
        Hook_Viewport.track += (orig, view, target, instant) =>
        {
            if (!Suppressed) orig(view, target, instant);
        };
        Hook_Viewport.stopTracking += (orig, view) =>
        {
            if (!Suppressed) orig(view);
        };

        // These callbacks also run on wall contact, outside the ordinary
        // Bullet.onTouchValidTarget hook. IsKingWeapon includes retired copies.
        Hook_AlchemicGun.explode += (orig, weapon, bullet, target) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(weapon));
            orig(weapon, bullet, target);
        };
        Hook_ExplosiveCrossBow.explode += (orig, weapon, bullet, target) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(weapon));
            using var contact = new WeaponContact(weapon);
            orig(weapon, bullet, target);
        };
        Hook_HeavyBow.doWallShake += (orig, weapon, target, bullet) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(weapon));
            orig(weapon, target, bullet);
        };
        Hook_MedusaHeadBullet.onTouchValidTarget += (orig, head, target) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(head.weapon));
            using var contact = new WeaponContact(head.weapon);
            orig(head, target);
        };
        Hook_MedusaHeadBullet.onTouchGround += (orig, head) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(head.weapon));
            orig(head);
        };
        Hook_MedusaHeadBullet.onTouchWall += (orig, head, dir) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(head.weapon));
            orig(head, dir);
        };
        Hook_MedusaHeadBullet.trigger += (orig, head) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(head.weapon));
            using var contact = new WeaponContact(head.weapon);
            orig(head);
        };

        // These attacks create independent entities instead of ordinary bullets.
        Hook_ThrowingAxeEntity.onTouchValidEntity += (orig, axe, target) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(axe.weapon));
            orig(axe, target);
        };
        Hook_AnathemaProjectile.onTouchValidEntity += (orig, projectile, target) =>
        {
            using var impact = new Impact(KingWeaponSupport.IsKingWeapon(projectile.weapon));
            orig(projectile, target);
        };
        Hook_TombstoneEntity.onTouchGround += (orig, stone) =>
        {
            var item = stone.weaponItem;
            using var impact = new Impact(KingWeaponSupport.TryGetSourceByItem(item, out _) ||
                                          KingWeaponSupport.IsRetiredRemoteItem(item));
            orig(stone);
        };
    }
}

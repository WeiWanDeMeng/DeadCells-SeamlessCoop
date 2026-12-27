using dc;
using dc.en;
using dc.tool;
using dc.tool.atk;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Ghost;
using Control = NetNode.MobControl;
using Element = NetNode.ElementalHit;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A landed magnet, a parting gift and explosive remains have no hero
    // parent. Keep the original objects alive across proxy GC, never just a
    // native address, an item kind or the player's current slot.
    private readonly record struct DelayedOwner(Hero? Local, int Guest = 0, NetNode.ExecutionPerks Perks = default);
    private sealed class BlastIdentity : IEqualityComparer<HaxeProxyBase>
    {
        public bool Equals(HaxeProxyBase? x, HaxeProxyBase? y) => WorldSync.SameRuntimeObject(x, y);
        public int GetHashCode(HaxeProxyBase key) => key.HashlinkPointer.GetHashCode();
    }

    private static readonly Dictionary<HaxeProxyBase, DelayedOwner> BlastOwners = new(new BlastIdentity());
    private static readonly Dictionary<int, DelayedOwner> GuestExplosions = [];
    [ThreadStatic] private static (Mob? Victim, bool LocalKill, DelayedOwner Explosion) _deathSources;
    [ThreadStatic] private static (Entity? Target, InventItem? Item) _deckBall;
    [ThreadStatic] private static (AttackData? Incoming, AttackData? Reflected) _retaliation;
    [ThreadStatic] private static Hero? _updatingHero;
    [ThreadStatic] private static Mob? _oilFireTarget;
    [ThreadStatic] private static bool _oilTimerOnly;

    private static bool IsOilPulse(AttackData hit, Mob target) =>
        _oilFireTarget != null && WorldSync.SameRuntimeObject(target, _oilFireTarget) &&
        hit.dmgType is DamageType.Fire && hit.source == null && hit.sourceItem == null &&
        hit.hasTag(7) && hit.hasTag(8) && hit.hasTag(9);

    // LightningAoe constructs a tier-one hit with the very same mob as
    // source and victim. Its base damage has already been scaled by the hero.
    private const int LightningAura = 114;
    private static bool IsAuraPulse(AttackData hit, Mob victim) =>
        hit.dmgType is DamageType.Electricity && WorldSync.SameRuntimeObject(hit.source, victim) &&
        hit.sourceTier == 1 && hit.hasTag(0) && hit.sourceItem == null &&
        hit.sourceWeapon == null && hit.carrier == null;

    private static bool IsLocalGeneratedHit(AttackData hit, Mob target)
    {
        if (hit.source != null)
            return _updatingHero is { destroyed: false } hero && IsAuraPulse(hit, target) &&
                   WorldSync.SameRuntimeObject(hero._level, target._level) && hero.hasAffect(LightningAura) &&
                   TryConvertAttackDamageScalar((object?)hit.baseDmg, out var power) &&
                   power > 0 && power == hero.getHighestAffectValue(LightningAura);
        // DiverseDeckLightningBall.doDamage clears source and carrier.
        // Retaliation has no item or source at all.
        if (_deckBall.Item == null && _oilFireTarget == null && _retaliation.Reflected == null) return false;
        if (_deckBall.Item != null && hit.dmgType is DamageType.Electricity)
            return WorldSync.SameRuntimeObject(target, _deckBall.Target) &&
                   WorldSync.SameRuntimeObject(hit.sourceItem, _deckBall.Item);
        if (IsOilPulse(hit, target)) return true;
        return _retaliation.Reflected != null && WorldSync.SameRuntimeObject(hit, _retaliation.Reflected) &&
               WorldSync.SameRuntimeObject(target, _retaliation.Incoming?.source);
    }

    private static DelayedOwner BlastOwner(HaxeProxyBase? key) =>
        key != null && BlastOwners.TryGetValue(key, out var credit) ? credit : default;

    private static void ReplayOilConsumption(Mob mob)
    {
        var previous = _oilTimerOnly;
        _oilTimerOnly = true;
        try { mob.oilExplosion(); }
        finally { _oilTimerOnly = previous; }
    }

    private static void InstallOilHooks()
    {
        // A zero-power display marker still calls oilExplosion on every
        // machine. Keep native oil consumption, cooldown and FX. Only the
        // player running the real fire can start a new damaging area.
        Hook_Entity.oilExplosion += (orig, entity) =>
        {
            var previous = _oilTimerOnly;
            _oilTimerOnly = previous || entity is Mob mob && WorldSession != null && IsSyncMob(mob) &&
                !WorldSync.SameRuntimeObject(mob, _oilFireTarget) && mob.getHighestAffectValue(Element.Fire) <= 0;
            try { orig(entity); }
            finally { _oilTimerOnly = previous; }
        };
        dc.pr.Hook_Level.addAreaAffectS += (orig, level, x, y, duration, id, time, power, affixes) =>
        {
            if (id == Element.Fire && _oilTimerOnly ||
                id is Element.Fire or Control.Oil && (KingWeaponSupport.IsInKingContext || WeaponCamera.InRemoteImpact))
                return;
            orig(level, x, y, duration, id, time, power, affixes);
        };
        // Electric whips, beams and shields can electrify a pool even
        // without landing a hit. Never energize it from the visual copy.
        dc.pr.Hook_Level.addTickAreaAffectS += (orig, level, x, y, id, time, power) =>
        {
            if (id == ElectrifiedWater && (KingWeaponSupport.IsInKingContext || WeaponCamera.InRemoteImpact))
                return;
            orig(level, x, y, id, time, power);
        };
        // On water the engine hits the victim directly with a source-less
        // fire pulse. On dry ground it applies the regular DoT instead.
        Hook_LevelAreaAffect.applyToInternal += (orig, area, target) =>
        {
            if (area.a is Control.Oil or ElectrifiedWater && target is Mob && WorldSession is { IsHost: false })
            {
                using var source = new LocalControl(WorldSync.me);
                orig(area, target);
                return;
            }
            var previous = _oilFireTarget;
            _oilFireTarget = target is Mob mob && area.a == Element.Fire &&
                area.prevAffect == Control.Oil && WorldSession != null ? mob : null;
            try { orig(area, target); }
            finally { _oilFireTarget = previous; }
        };
    }

    private static void InstallDeviceOwnerHooks()
    {
        InstallOilHooks();
        Hook_Hero.fixedUpdate += (orig, hero) =>
        {
            var previous = _updatingHero;
            _updatingHero = WorldSession != null && !KingWeaponSupport.IsInKingContext &&
                WorldSync.SameRuntimeObject(hero, WorldSync.me) ? hero : null;
            try { orig(hero); }
            finally { _updatingHero = previous; }
        };
        // Hero.onDamage calls createRetaliation and immediately hits the
        // attacker. Scope both pooled attack objects to that exact call.
        Hook_Hero.onDamage += (orig, hero, incoming) =>
        {
            var previous = _retaliation;
            _retaliation = WorldSession != null && !KingWeaponSupport.IsInKingContext &&
                WorldSync.SameRuntimeObject(hero, WorldSync.me) && incoming.source is Mob
                ? (incoming, null) : default;
            try { orig(hero, incoming); }
            finally { _retaliation = previous; }
        };
        Hook__AttackUtils.createRetaliation += (orig, incoming) =>
        {
            var hit = orig(incoming);
            if (_retaliation.Incoming != null && WorldSync.SameRuntimeObject(incoming, _retaliation.Incoming))
                _retaliation.Reflected = hit;
            return hit;
        };
        Hook_DiverseDeckLightningBall.doDamage += (orig, ball, target) =>
        {
            var previous = _deckBall;
            _deckBall = WorldSession != null && !KingWeaponSupport.IsInKingContext &&
                ball.power is { owner: Hero hero, item: { } item } &&
                WorldSync.SameRuntimeObject(hero, WorldSync.me) ? (target, item) : default;
            try { return orig(ball, target); }
            finally { _deckBall = previous; }
        };
        Hook_Grenade.init += (orig, grenade) =>
        {
            orig(grenade);
            if (WorldSession == null || KingWeaponSupport.IsInKingContext || grenade.destroyed) return;
            // The initial throw and its legendary echo pass the very same
            // InventItem to the stationary magnet, even after a swap.
            if (grenade is dc.en.gr.Magnet { parent: Hero hero, item: { } item } &&
                WorldSync.SameRuntimeObject(hero, WorldSync.me))
                BlastOwners[item] = new(hero);
            else if (_deathSources.LocalKill && grenade.GetType() == typeof(Grenade) &&
                     WorldSync.SameRuntimeObject(grenade.parent, _deathSources.Victim) &&
                     WorldSync.me is { destroyed: false } killer)
                BlastOwners[grenade] = new(killer);
        };
        Hook_Grenade.dispose += (orig, grenade) =>
        {
            BlastOwners.Remove(grenade);
            orig(grenade);
        };
        Hook_BodyPart.dispose += (orig, part) =>
        {
            BlastOwners.Remove(part);
            orig(part);
        };
        // Native addReceivedAffix refreshes a single timed entry. Track the
        // most recent application, including a host refresh after a guest.
        Hook_Entity.addReceivedAffix += (orig, entity, key, duration) =>
        {
            orig(entity, key, duration);
            if (entity is not Mob mob || WorldSession is not { IsHost: true } ||
                key?.ToString() != "DeathExplosion" || KingWeaponSupport.IsInKingContext ||
                !TryGetMobSyncId(mob, out int id) || id <= 0) return;
            if (WorldSync.SameRuntimeObject(_guestImpact.Target, mob) && CoopParty.IsGuest(_guestImpact.AttackerId))
                GuestExplosions[id] = new(null, _guestImpact.AttackerId, _guestImpact.Perks);
            else
                GuestExplosions.Remove(id);
        };
        Hook_Mob.createBodyPart += (orig, mob) =>
        {
            var parts = orig(mob);
            // onDie has already unregistered this victim. Use the credit
            // captured at entry, even on an ally's finisher.
            if (parts is not { length: > 0 } || WorldSession is not { IsHost: true } ||
                !mob.hasReceivedAffix("DeathExplosion".AsHaxeString())) return parts!;
            var credit = _deathSources.Explosion.Guest > 0 && WorldSync.SameRuntimeObject(mob, _deathSources.Victim)
                ? _deathSources.Explosion : new DelayedOwner(WorldSync.me);
            for (int i = 0; i < parts.length; ++i)
                if (parts.getDyn(i) is BodyPart { destroyed: false } part) BlastOwners[part] = credit;
            return parts!;
        };
    }

    // Like IsDamageFromLocalPlayer, consider projectiles and weapon owners
    // even when the attack has no direct source. The actual ownership check
    // is still required to publish a hit or claim a kill.
    private static bool CanHavePlayerOwner(AttackData attack) =>
        CanHavePlayerOwner(attack.source) || CanHavePlayerOwner(attack.carrier) || attack.sourceWeapon != null;

    private static bool CanHavePlayerOwner(Entity? source) =>
        source is Hero || IsCompanion(source) || IsPlayerDevice(source);

    // BombDodge and Parting Gift use the exact base grenade. Enemy grenades
    // share that base class, so a hero target or a team alone is insufficient.
    private static bool IsPlayerDevice(Entity? source) =>
        source is dc.en.gr.GrenadeSkill or dc.en.gr.RepeledGrenade or dc.en.bu.Orb or dc.en.inter.Magnet or
            dc.en.tpet.CaptainChicken or
            BodyPart or Active or CaltropBase or Homunculus { forCinematic: false } ||
        source is Grenade { isMinorGrenade: true } && source.GetType() == typeof(Grenade);

    private static Entity? DeviceOwner(Entity source) => source switch
    {
        // A detached head has no parent. Cinematic heads are excluded above.
        Homunculus head => head.sourceSkill?.hero,
        CaltropBase trap => trap.hero,
        dc.en.inter.Magnet magnet => BlastOwner(magnet.item).Local,
        BodyPart or Grenade { parent: not Hero } => BlastOwner(source).Local,
        _ => source.parent
    };
}

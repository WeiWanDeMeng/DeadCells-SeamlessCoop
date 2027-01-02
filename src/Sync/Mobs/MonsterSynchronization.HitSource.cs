using dc.en;
using dc.tool.atk;
using dc.tool.atk.atkSources;
using dc.tool.atk.atkTargets;
using SeamlessCoop.Ghost;
using Element = NetNode.ElementalHit;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A weapon's power may be a range. Capture the terms of the native roll
    // instead of sampling again or putting a mitigated value through armor twice.
    private struct Roll
    {
        internal AttackData? Attack;
        internal Mob? Target;
        internal double Reduction, TargetBonus, TargetAdd, Bonus, Extra, Add;
        internal readonly bool Matches(AttackData attack) =>
            Attack != null && WorldSync.SameRuntimeObject(Attack, attack);
    }

    [ThreadStatic] private static Roll _roll;
    [ThreadStatic] private static Mob? _extraTarget;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, NetNode.GuestBleeds> Bleeds = new();

    // These counters live on the victim, but belong to one hero's gear.
    // A presence bit can neither represent a stack count nor its owner.
    private const int NetworkingMark = 87, BlinkBonus = 111, HookBonus = 113;
    private const int FlyingSwordMark = 126, HeldSwordMark = 127, HardLightMark = 128,
        ChickenCombo = 129, BibleHits = 131;
    // Entity.fixedUpdate runs these damage clocks separately from the
    // public stun/root and regular bleed. Sending a presence bit would
    // erase the guest's clock and run an empty copy on everyone else.
    private const int ElectrifiedWater = 93, RootDamage = 102, SuperBleed = 130;
    private static bool IsPersonalAffect(int id) => id is HuntMark or NetworkingMark or BlinkBonus or HookBonus or
        FlyingSwordMark or HeldSwordMark or HardLightMark or ChickenCombo or BibleHits or
        ElectrifiedWater or RootDamage or SuperBleed;

    private static bool IsRolledReplay(AttackData attack, dc.Entity target) =>
        _guestImpact.Source.Valid && WorldSync.SameRuntimeObject(_guestImpact.Attack, attack) &&
        WorldSync.SameRuntimeObject(_guestImpact.Target, target);

    private static bool IsForeignMarkTrigger(Mob mob, AttackData attack)
    {
        if (WorldSession is not { } net) return false;
        return net.IsHost
            ? _guestImpact.AttackerId > 0 && WorldSync.SameRuntimeObject(_guestImpact.Target, mob) ||
              attack.source is BodyPart part && BlastOwner(part).Guest > 0 || ReadCollision(mob, attack).Guest > 0
            : attack.source is BodyPart || attack.source == null && attack.hasNoBaseDamage();
    }

    // A replay can trigger a second, source-less hit (Hokuto, Root Trap).
    // Neither that hit nor a replica's zero-power display tick may spend
    // this player's Hook. Tag 12 excludes its borrowed affixes and bonus
    // only during the two native target callbacks that consult the mark.
    private readonly ref struct KeepHookBonus : IDisposable
    {
        private readonly AttackData? _masked;

        internal KeepHookBonus(AttackData attack, dc.Entity target)
        {
            if (target is not Mob mob || !mob.hasAffect(HookBonus) || attack.hasTag(12) ||
                !IsForeignMarkTrigger(mob, attack)) return;
            _masked = attack;
            attack.addTag(12);
        }

        public void Dispose() => _masked?.removeTag(12);
    }

    private static bool IsLocalBleedBurst(AttackData attack, Mob mob) =>
        _applyingBleed != null && attack.dmgType is dc.DamageType.BleedExplosion &&
        attack.source == null && WorldSync.SameRuntimeObject(_applyingBleed, mob);

    // Initiative, Scheme and similar effects create a separate, source-less
    // ExtraDamage hit inside the wielding hero's callback. Do not attribute
    // unrelated traps, reflected damage or another target to that hero.
    private static bool IsLocalExtraHit(AttackData attack, Mob target) =>
        _extraTarget != null && attack.source == null && attack.dmgType is dc.DamageType.ExtraDamage &&
        WorldSync.SameRuntimeObject(_extraTarget, target);

    private static bool TryReadSourceRoll(AttackData attack, Mob mob, out double power, out NetNode.HitSource source)
    {
        power = 0;
        source = default;
        var roll = _roll;
        if (!roll.Matches(attack) || !WorldSync.SameRuntimeObject(roll.Target, mob)) return false;
        _roll = default;
        // GardenerBoss counts actual blows against its vine. Preserve the
        // original carrier and attack-tag decision before the replay loses it.
        bool direct = mob is dc.en.mob.boss.GardenerBoss && (attack.hasTag(18) ||
            attack.source is Hero && attack.carrier == null && !attack.hasTag(14) && !attack.hasTag(29));
        var stats = new NetNode.HitSource(attack.sourceTier, attack.useHeroScaling,
            roll.TargetBonus + roll.Bonus, roll.Extra, roll.TargetAdd + roll.Add, Direct: direct);
        // raw = rolled power (including crit) * target reduction * dmgBonusMul.
        // dmgScaledAdd, the tier, damage cap and flat protection come later.
        var divisor = attack.dmgBonusMul * roll.Reduction;
        if (!stats.Valid || divisor <= 0 || !double.IsFinite(divisor)) return false;
        var rolled = attack.rawFinalDmg / divisor;
        if (rolled <= 0 || !double.IsFinite(rolled)) return false;
        power = rolled;
        source = stats with
        {
            Element = ReadElement(attack, mob),
            QueenAttack = mob is dc.en.mob.boss.Queen ? ReadQueenSource(attack) : default
        };
        return true;
    }

    private static int ElementId(AttackData attack) => attack.dmgType switch
    {
        dc.DamageType.Fire => Element.Fire,
        dc.DamageType.Bleed => Element.Bleed,
        dc.DamageType.Poison => Element.Poison,
        dc.DamageType.Electricity => Element.Shock,
        _ => 0
    };

    // Entity.fixedUpdate makes even a zero-power replica stack attack
    // on behalf of Game.hero. Skip its hit callbacks before they consume
    // BackBlink or other personal effects. Keep the native timer and FX.
    private static bool IsDisplayTick(AttackData hit, Mob victim)
    {
        if (hit.source is not Hero || !hit.hasTag(29) || !hit.hasTag(12) ||
            !hit.hasNoBaseDamage() || WorldSession == null) return false;
        int id = ElementId(hit);
        return id != 0 && victim.hasAffect(id) && victim.getHighestAffectValue(id) == 0 && IsSyncMob(victim);
    }

    private static Element ReadElement(AttackData attack, Mob mob)
    {
        if (attack.dmgType is dc.DamageType.PhysicalAffect) return new(Element.PhysicalTick, 0);
        int id = ElementId(attack);
        if (id == 0) return IsLocalBleedBurst(attack, mob) ? new(Element.Burst, 0) : default;
        if (id == Element.Fire && IsOilPulse(attack, mob)) return new(Element.OilFire, 0);
        double time = mob.hasAffect(id) && mob.getHighestAffectValue(id) > 0
            ? mob.getHighestAffectDurationS(id) : 0;
        return new(id, time is > 0 and <= 20 ? (int)System.Math.Ceiling(60 * time) : 0);
    }

    // The real stack continues ticking on the originating player. Expose
    // its remaining time for teammates' conditional bonuses and FX without
    // stacking damage or extending another player's real stack.
    private static void ShowGuestElement(Mob mob, Element element, int attacker)
    {
        if (!element.Valid || mob.destroyed || mob.onDieDone || mob.life <= 0 ||
            mob._level?.fx == null || mob.cd?.fastCheck == null || !IsSyncMob(mob) ||
            IsBossOwnedTransientPart(mob) || StoryActorProtected(mob) || KeeperChangingPhase(mob)) return;
        if (element.Id is Element.Burst or Element.Bleed)
        {
            int remaining = Bleeds.GetOrCreateValue(mob).Update(attacker, GetCurrentFrame(mob), element.Frames);
            if (remaining == 0)
            {
                if (mob.hasAffect(Element.Bleed) && mob.getHighestAffectValue(Element.Bleed) <= 0 &&
                    mob.getAffect(Element.Bleed, null) is { } display) mob.removeAffects(display);
                return;
            }
            element = new(Element.Bleed, remaining);
        }
        if (mob.hasAffect(element.Id))
        {
            if (mob.getHighestAffectValue(element.Id) <= 0 && mob.getAffect(element.Id, null) is { } marker)
                marker.t = element.Id == Element.Bleed ? element.Frames : System.Math.Max(marker.t, element.Frames);
            return;
        }
        double zero = 0;
        mob.setAffectS(element.Id, element.Frames / 60.0, ref zero, true);
    }

    private static void InstallHitSourceHooks()
    {
        // Vanilla evaluates the target before reduction and the attacker
        // afterwards. The target half includes the weapon's rolled affixes,
        // backstabs, conditional damage, Taunt and the two next-hit powers.
        // Re-evaluating these with an unequipped ghost loses the bonuses and
        // can consume the host's Hook. Armor, caps and death stay on the host.
        Hook_MobAttackTarget.computeBonusMul += (orig, target, attack) =>
        {
            if (IsRolledReplay(attack, target.parent))
                return (1 + _guestImpact.Source.Bonus) * _guestImpact.Source.Extra - 1;
            using var keep = new KeepHookBonus(attack, target.parent);
            var bonus = orig(target, attack);
            if (WorldSession is { IsHost: false } && target.parent is Mob mob &&
                (CanHavePlayerOwner(attack) || IsLocalBleedBurst(attack, mob) || IsLocalGeneratedHit(attack, mob)))
                _roll = new() { Attack = attack, Target = mob, TargetBonus = bonus, Extra = 1 };
            return bonus;
        };
        Hook_MobAttackTarget.computeBonusAdd += (orig, target, attack) =>
        {
            if (IsRolledReplay(attack, target.parent)) return _guestImpact.Source.Add;
            var add = orig(target, attack);
            if (_roll.Matches(attack) && WorldSync.SameRuntimeObject(_roll.Target, target.parent))
                _roll.TargetAdd = add;
            return add;
        };
        Hook_AttackTargetImpl.computeReduceMul += (orig, target, attack) =>
        {
            var reduction = orig(target, attack);
            if (_roll.Matches(attack) && WorldSync.SameRuntimeObject(_roll.Target, target.parent))
                _roll.Reduction = reduction;
            return reduction;
        };
        // Companion sources use AttackSourceImpl's affix bonus and its
        // neutral extra multiplier/addition. Only heroes override the latter.
        Hook_AttackSourceImpl.computeBonusMul += (orig, source, attack, target) =>
        {
            var bonus = orig(source, attack, target);
            if (_roll.Matches(attack)) _roll.Bonus = bonus;
            return bonus;
        };
        Hook_HeroAttackSource.computeBonusMul += (orig, hero, attack, target) =>
        {
            var bonus = orig(hero, attack, target);
            if (_roll.Matches(attack)) _roll.Bonus = bonus;
            return bonus;
        };
        Hook_HeroAttackSource.computeExtraBonusMul += (orig, hero, attack, target) =>
        {
            var extra = orig(hero, attack, target);
            if (_roll.Matches(attack)) _roll.Extra = extra;
            return extra;
        };
        Hook_HeroAttackSource.computeBonusAdd += (orig, hero, attack, target) =>
        {
            var add = orig(hero, attack, target);
            if (_roll.Matches(attack)) _roll.Add = add;
            return add;
        };
        Hook_HeroAttackSource.postHitResultUpdate += (orig, hero, attack, target) =>
        {
            if (KingWeaponHooks.IsKingWeaponAttack(attack)) return;
            var previous = _extraTarget;
            _extraTarget = WorldSession != null && IsDamageFromLocalPlayer(attack) ? target as Mob : null;
            try { orig(hero, attack, target); }
            finally { _extraTarget = previous; }
        };
        Hook_Mob.onDirectHitFromHero += (orig, mob, attack) =>
        {
            if (IsCosmeticStrike(attack) || IsGuestGardenerStrike(mob, attack)) return;
            var previous = _extraTarget;
            _extraTarget = WorldSession != null && IsDamageFromLocalPlayer(attack) ? mob : null;
            try { orig(mob, attack); }
            finally { _extraTarget = previous; }
        };
        // Hokuto and Root Trap marks already resolve on the host for every
        // striker. If their source-less bonus finishes the target, keep the
        // triggering host's credit. Guest replays have their own impact scope.
        Hook_MobAttackTarget.extraDamageEffects += (orig, target, attack) =>
        {
            var previous = _extraTarget;
            _extraTarget = WorldSession is { IsHost: true } && target.parent is Mob mob &&
                (IsDamageFromLocalPlayer(attack) || IsLocalGeneratedHit(attack, mob) || IsLocalBleedBurst(attack, mob))
                ? mob : null;
            try { orig(target, attack); }
            finally { _extraTarget = previous; }
        };

        // P_ShareDamage uses Game.hero's tier and creates real hits on the
        // other marked targets. The owner already sends those hits. A replay
        // must not trigger the host's own links or feed a chain back into them.
        Hook_MobAttackTarget.applyNetworkingPerk += (orig, target, attack) =>
        {
            if (suppressMobHitSendDepth != 0 || KingWeaponSupport.IsInKingContext || WeaponCamera.InRemoteImpact ||
                target.parent is Mob mob && IsForeignMarkTrigger(mob, attack)) return;
            orig(target, attack);
        };
        Hook_MobAttackTarget.updateAffixes += (orig, target, attack) =>
        {
            using var keep = new KeepHookBonus(attack, target.parent);
            orig(target, attack);
        };
    }
}

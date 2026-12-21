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
        internal double Reduction, Bonus, Extra, Add;
        internal readonly bool Matches(AttackData attack) =>
            Attack != null && WorldSync.SameRuntimeObject(Attack, attack);
    }

    [ThreadStatic] private static Roll _roll;
    [ThreadStatic] private static Mob? _extraTarget;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, NetNode.GuestBleeds> Bleeds = new();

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
        var stats = new NetNode.HitSource(attack.sourceTier, attack.useHeroScaling, roll.Bonus, roll.Extra, roll.Add,
            Direct: direct);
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

    private static Element ReadElement(AttackData attack, Mob mob)
    {
        int id = attack.dmgType switch
        {
            dc.DamageType.Fire => Element.Fire,
            dc.DamageType.Bleed => Element.Bleed,
            dc.DamageType.Poison => Element.Poison,
            dc.DamageType.Electricity => Element.Shock,
            _ => 0
        };
        if (id == 0) return IsLocalBleedBurst(attack, mob) ? new(Element.Burst, 0) : default;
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
        Hook_AttackTargetImpl.computeReduceMul += (orig, target, attack) =>
        {
            var reduction = orig(target, attack);
            if (WorldSession is { IsHost: false } && target.parent is Mob mob &&
                (attack.source is Hero || IsCompanion(attack.source) || IsPlayerDevice(attack.source) ||
                 IsLocalBleedBurst(attack, mob)))
                _roll = new() { Attack = attack, Target = mob, Reduction = reduction, Extra = 1 };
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
            _extraTarget = WorldSession is { IsHost: false } && IsDamageFromLocalPlayer(attack) ? target as Mob : null;
            try { orig(hero, attack, target); }
            finally { _extraTarget = previous; }
        };
        Hook_Mob.onDirectHitFromHero += (orig, mob, attack) =>
        {
            if (IsCosmeticStrike(attack) || IsGuestGardenerStrike(mob, attack)) return;
            var previous = _extraTarget;
            _extraTarget = WorldSession is { IsHost: false } && IsDamageFromLocalPlayer(attack) ? mob : null;
            try { orig(mob, attack); }
            finally { _extraTarget = previous; }
        };

        // The ghost has no hero inventory. Combine its owner's contributions
        // with the host mob's own modifiers at the same point in the formula.
        Hook_MobAttackTarget.computeBonusMul += (orig, target, attack) =>
        {
            var bonus = orig(target, attack);
            var hit = _guestImpact;
            if (!hit.Source.Valid || !WorldSync.SameRuntimeObject(hit.Attack, attack) ||
                !WorldSync.SameRuntimeObject(hit.Target, target.parent)) return bonus;
            return (1 + bonus + hit.Source.Bonus) * hit.Source.Extra - 1;
        };
        Hook_MobAttackTarget.computeBonusAdd += (orig, target, attack) =>
        {
            var add = orig(target, attack);
            var hit = _guestImpact;
            return hit.Source.Valid && WorldSync.SameRuntimeObject(hit.Attack, attack) &&
                   WorldSync.SameRuntimeObject(hit.Target, target.parent) ? add + hit.Source.Add : add;
        };
    }
}

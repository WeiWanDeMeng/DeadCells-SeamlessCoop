using dc.en;
using dc.pow;
using dc.tool;
using dc.tool.atk;
using dc.tool.weap;
using dc.tool.weap.dual;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serilog;
using AffixRow = Hashlink.Virtuals.virtual_allowStacking_bonusItem_chance_color_commonProps_costImpact_desc_forbiddenAffixes_forbiddenItem_forbiddenTags_group_icon_id_index_itemRestriction_keepOnReroll_pickForTwitch_props_requiredTags_sortPriority_synergy_;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed record SmokeStrike(SmokeBomb Power, double Frame, long Until);
    private static SmokeStrike? _pendingSmoke;

    private static void InstallPowerKillHooks()
    {
        Hook_DiverseDeckWatcher.onOwnerAttackResultDealt += (orig, power, hit, target) =>
        {
            if (PendingPower(power, hit, target) is { } effects) effects.Watcher = power;
            else orig(power, hit, target);
        };
        Hook_LeechBuff.onOwnerAttackResultDealt += (orig, power, hit, target) =>
        {
            if (PendingPower(power, hit, target) is { } effects) effects.Leech = power;
            else orig(power, hit, target);
        };
        Hook_SmokeBomb.onOwnerAttackDealt += (orig, power, hit, target) =>
        {
            if (PendingPower(power, hit, target) is not { } effects || hit.hasTag(29) ||
                !power.item.hasAffix("Assassin".AsHaxeString()) || power.owner.getHighestAffectDurationS(136) <= 0)
            {
                orig(power, hit, target);
                return;
            }
            var frame = GetCurrentFrame(effects.Target);
            if (!WorldSync.SameRuntimeObject(_pendingSmoke?.Power, power))
                _pendingSmoke = new(power, frame, Environment.TickCount64 + 600);
            // A single strike can hit several enemies. A follow-up after
            // invisibility broke must not claim the original ambush.
            if (_pendingSmoke?.Frame == frame) effects.Smoke = _pendingSmoke;
        };
        Hook_SmokeBomb.fixedUpdate += (orig, power) =>
        {
            // The native update retires the power as soon as invisibility
            // breaks. Keep just the listener, never extend invisibility.
            if (_pendingSmoke is { } waiting && WorldSync.SameRuntimeObject(waiting.Power, power))
            {
                if (Environment.TickCount64 < waiting.Until && power.owner is { destroyed: false, life: > 0 } &&
                    WorldSession is { IsHost: false } && !WorldSync.IsLocalPlayerDowned()) return;
                _pendingSmoke = null;
            }
            orig(power);
        };
    }

    private static KillListeners? PendingPower(dc.Power power, AttackData hit, dc.Entity target) =>
        _killListeners is { } match && WorldSync.SameRuntimeObject(match.Hit, hit) &&
        WorldSync.SameRuntimeObject(match.Target, target) && WorldSync.SameRuntimeObject(power.owner, WorldSync.me)
            ? match : null;

    private static bool HasKillPower(Hero hero)
    {
        if (hero._level?.powers is not { } powers) return false;
        for (int i = 0; i < powers.length; ++i)
        {
            if (powers.getDyn(i) is not dc.Power { destroyed: false } p ||
                !WorldSync.SameRuntimeObject(p.owner, hero)) continue;
            if (p is DiverseDeckWatcher || p is LeechBuff && p.item.hasAffix("EternalHunger".AsHaxeString()) ||
                p is SmokeBomb && p.item.hasAffix("Assassin".AsHaxeString())) return true;
        }
        return false;
    }

    private static void ConfirmPowerKills(KillListeners hit, Hero hero)
    {
        bool Active(dc.Power p) => !p.destroyed && WorldSync.SameRuntimeObject(p.owner, hero);
        if (hit.Watcher is { } watcher && Active(watcher))
            watcher.onOwnerAttackResultDealt(hit.Hit, hit.Target);
        if (hit.Leech is { } leech && Active(leech))
            leech.onOwnerAttackResultDealt(hit.Hit, hit.Target);
        if (hit.Smoke is { } smoke && ReferenceEquals(_pendingSmoke, smoke) && Active(smoke.Power))
        {
            _pendingSmoke = null;
            smoke.Power.onOwnerAttackDealt(hit.Hit, hit.Target);
        }
        // The original addHitCount also rebuilds the projectile's attack and
        // increments its partner's hit count. Only its death branch was missed.
        if (hit.Sickle is { } sickle && sickle.deathCountAchievementUnlock > 0 &&
            ++sickle.deathCount == sickle.deathCountAchievementUnlock)
            dc._Achievements.s_setAchievement(new dc.achievements.EAchievement.FEAT_COMBO_SICKLES(), Ref<bool>.Null);
    }

    // Native Tombstone has a one-frame cooldown. Several enemies struck in
    // that frame may be confirmed in different packets, many frames apart.
    private sealed class TombstoneStrike(double frame, double radius)
    {
        internal readonly double Frame = frame;
        internal readonly double Radius = radius;
        internal bool Triggered;
    }
    private static TombstoneStrike? _tombstoneStrike;

    // Capture combo/affix eligibility while the original swing is in scope.
    // The weapon may already be on another swing by the time MOBDIE arrives.
    private static KillListeners? TrackKillEffects(Hero hero, Weapon? weapon, AttackData attack, Mob mob)
    {
        if (attack.carrier is dc.en.bu.GardenerSickleBullet sickle && attack.isSuccess())
            return new(mob, attack) { Sickle = sickle };
        if (weapon != null && WorldSync.SameRuntimeObject(_reader, weapon) && attack.isSuccess())
        {
            bool Affix(string id) => weapon.item.hasAffix(id.AsHaxeString());
            var effect = new KillListeners(mob, attack) { Finisher = weapon };
            switch (weapon)
            {
                case PerfectHalberd:
                    effect.Timer = hero.cd.fastCheck.get(1293942784) as dc.tool._Cooldown.CdInst;
                    return effect;
                case ClubBroken when Affix("RebuildOnKill"):
                    effect.Timer = hero.cd.fastCheck.get(1304428544 | (weapon.item.permanentId & 2097151))
                        as dc.tool._Cooldown.CdInst;
                    return effect;
                case TickScythe:
                    effect.Damage = attack.finalDmg;
                    return effect;
                case LanternMelee when !Bosses.BossSyncHelpers.IsBossMob(mob):
                    return effect;
                case Tombstone when weapon.isLastCycle() && !Bosses.BossSyncHelpers.IsBossMob(mob):
                    double frame = GetCurrentFrame(mob);
                    if (_tombstoneStrike?.Frame != frame)
                        _tombstoneStrike = new(frame, weapon.get_curSkillInf().props.range ?? 0);
                    effect.Stone = _tombstoneStrike;
                    return effect;
                case QuickFists when Affix("OmaeWaMou"):
                case CupidityDagger when weapon.isLastCycle() && Affix("GoldRain"):
                case SkulBone when weapon.isLastCycle() && Affix("Whirlwind"):
                case BaseballBat when Affix("GraphicViolence"):
                case MoneyShooter when Affix("PayToWin"):
                    return effect;
            }
        }
        return HasKillListener(hero, weapon, attack) || HasKillPower(hero) ? new(mob, attack) : null;
    }

    private static AffixRow? KillAffix(string id)
    {
        object? row = dc.Data.Class.affix.byId.get(id.AsHaxeString());
        return row as AffixRow ?? (row as HaxeDynObj)?.ToVirtual<AffixRow>();
    }

    private static void ConfirmFinisher(KillListeners hit, Hero hero, Weapon weapon)
    {
        var target = hit.Target;
        switch (weapon)
        {
            case PerfectHalberd or ClubBroken:
                // A later wound can start another timer with the same key.
                if (hit.Timer is { } old && hero.cd is { } cd &&
                    WorldSync.SameRuntimeObject(old, cd.fastCheck.get(old.k) as dc.tool._Cooldown.CdInst))
                {
                    cd.cdList.remove(old);
                    old.frames = 0;
                    cd.fastCheck.remove(old.k);
                }
                break;
            case TickScythe claw:
                claw.deathWave(target, hit.Damage);
                break;
            case LanternMelee lantern:
                // A marked target may already have paid through fixedUpdate
                // when a zero-life snapshot arrived before the kill receipt.
                if (lantern.markedEnemies.remove(target)) lantern.gainSoul(target);
                break;
            case QuickFists fists:
                fists.explode(target);
                break;
            case CupidityDagger dagger:
                dagger.dropAdditionalGold(target);
                break;
            case MoneyShooter when !target.isTrashMob():
                // A piercing bullet reuses AttackData. Its hitResult may have
                // been cleared by the next contact when this reply arrives.
                if (KillAffix("PayToWin")?.props.count is int gold && gold > 0)
                {
                    hero.addMoney(gold, Ref<bool>.Null);
                    target.popText($"+{gold} {{iconCoin@img}}".AsHaxeString(), 16760576);
                }
                break;
            case SkulBone bone when bone.isLastCycle():
                if (KillAffix("Whirlwind")?.props.duration is double seconds && seconds > 0)
                    bone.addWhirlwindDur(seconds);
                break;
            case BaseballBat bat:
                double alpha = 0.9;
                target._level.fx.radiusExplosion(CenterX(target), CenterY(target), bat.legRadius, 4849664, ref alpha);
                break;
            case Tombstone stone when hit.Stone is { Triggered: false, Radius: > 0 } swing:
                swing.Triggered = true;
                ConfirmTombstone(hero, target, stone, swing.Radius);
                break;
        }
    }

    // These two effects are inlined in hitFromWeapon. Calling that method a
    // second time would repeat the attack, stun and knockback of the first hit.
    private static double CenterX(Mob m) => (m.cx + m.xr) * 24;
    private static double CenterY(Mob m) => (m.cy + m.yr) * 24 - m.hei * 0.5;

    private static IEnumerable<Mob> NearbyEnemies(Mob target, double radius)
    {
        var list = target._level.teamMob.asMobs;
        var squared = radius * radius * 24 * 24;
        for (int i = 0; i < list.length; ++i)
        {
            if (list.getDyn(i) is not Mob { destroyed: false, life: > 0 } m ||
                WorldSync.SameRuntimeObject(m, target)) continue;
            double dx = CenterX(m) - CenterX(target), dy = CenterY(m) - CenterY(target);
            if (dx * dx + dy * dy <= squared) yield return m;
        }
    }

    // The victim's death controls the stun. Keep the authoritative area and
    // duration fixed to GraphicViolence, never use client-supplied targets.
    private static void ConfirmGuestBatStun(Mob target, dc.Entity? attacker)
    {
        try
        {
            if (target._level?.teamMob?.asMobs == null ||
                KillAffix("GraphicViolence")?.props is not
                { radius: double range, duration: double seconds } || range <= 0 || seconds <= 0) return;
            foreach (var m in NearbyEnemies(target, range))
                if (attacker == null || m.canBeHitBy(attacker))
                    m.setAffectS(8, seconds, Ref<double>.Null, null);
        }
        catch (Exception ex)
        {
            // Never lose MOBDIE if the room was retired by the death script.
            Log.Debug(ex, "[MobSync] Could not apply bat stun");
        }
    }

    private static void ConfirmTombstone(Hero hero, Mob target, Tombstone weapon, double radius)
    {
        double delay = 0;
        int index = -1;
        var tomb = new TombstoneEntity(hero._level, target.cx, target.cy, weapon.item, hero,
            weapon.modelNum, hero.dir, null!, ref delay, ref index, null!);
        tomb.init();
        hero._level.fx.radiusExplosion(CenterX(target), CenterY(target), radius - 0.5, 5587165, Ref<double>.Null);
        var victims = (dc.hl.types.ArrayObj)hero._level.teamMob.asMobs.slice(0, 0);
        var icon = "affectTombstone".AsHaxeString();
        foreach (var m in NearbyEnemies(target, radius))
        {
            victims.push(m);
            m.customStatuses.remove(icon);
            m.customStatuses.push(icon);
            m.refreshIcons();
        }
        weapon.doGlas(0, victims);
    }
}

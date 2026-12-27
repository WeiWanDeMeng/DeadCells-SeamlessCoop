using dc.en;
using dc.pow;
using dc.tool;
using dc.tool.atk;
using dc.tool.weap;
using dc.tool.weap.dual;
using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.Ghost;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// The number is local to the attacker. A different seat can use the same
// number on the very same target. A repeated death must never pay twice.
internal sealed class WeaponKillReceipts<T> where T : class
{
    private readonly (int Strike, int Generation, int Id, long Until, T? Value)[] _pending = new (int, int, int, long, T?)[128];
    private int _next;

    internal int Record(int generation, int id, long now, T value)
    {
        _next = _next == int.MaxValue ? 1 : _next + 1;
        _pending[_next % _pending.Length] = (_next, generation, id, now + 3000, value);
        return _next;
    }

    internal T? Take(NetNode.MobDie die, int seat, int generation, long now)
    {
        if (die.Despawn || die.KillerSeat != seat || die.WeaponStrike <= 0 || die.Generation != generation)
            return null;
        ref var slot = ref _pending[die.WeaponStrike % _pending.Length];
        if (slot.Strike != die.WeaponStrike || slot.Generation != generation ||
            slot.Id > 0 && slot.Id != die.MobIndex) return null;
        var result = now <= slot.Until ? slot.Value : null;
        slot = default;
        return result;
    }

    internal void Clear() => Array.Clear(_pending);
}

public partial class MobsSynchronization
{
    // Both listeners may be equipped together, or alongside a weapon with
    // its own kill counter. They share the receipt for the original impact.
    private sealed record KillListeners(Mob Target, AttackData Hit)
    {
        internal ThrowableStuff? Throwables;
        internal AdeleScythe? Scythe;
        internal VampireKiller? Whip;
        internal DiverseDeckWatcher? Watcher;
        internal LeechBuff? Leech;
        internal SmokeStrike? Smoke;
        internal dc.en.bu.GardenerSickleBullet? Sickle;
        internal Weapon? Finisher;
        internal int Damage;
        internal TombstoneStrike? Stone;
        internal dc.tool._Cooldown.CdInst? Timer;
    }
    private sealed record PendingWeaponKill(Weapon? Weapon, double Frame = 0, int Sequence = 0,
        Mob? BallTarget = null, AttackData? BallAttack = null, KillListeners? Listeners = null,
        bool CursesKiller = false);
    [ThreadStatic] private static KillListeners? _killListeners;
    private static readonly WeaponKillReceipts<PendingWeaponKill> WeaponKills = new();
    [ThreadStatic] private static Weapon? _countingWeapon;
    [ThreadStatic] private static AttackData? _ballImpact;
    private static int _katanaDamageSequence, _ballSwing;
    private static KingsSpear? _lastSpear;
    private static double _firstSpearKill;

    private static void InstallWeaponKillHooks()
    {
        Hook_KingsSpear.hitFromWeapon += (orig, weapon, target, cycle) =>
        {
            var previous = _countingWeapon;
            _countingWeapon = weapon;
            try { orig(weapon, target, cycle); }
            finally { _countingWeapon = previous; }
        };
        Hook_Katana.tryHitDash += (orig, weapon, target, sound) =>
        {
            var previous = _countingWeapon;
            _countingWeapon = weapon;
            try { orig(weapon, target, sound); }
            finally { _countingWeapon = previous; }
        };
        Hook_Katana.onOwnerAttackResultReceived += (orig, weapon, hit) =>
        {
            // A late reply must not restart a streak which has since ended.
            if (WorldSync.SameRuntimeObject(weapon.owner, WorldSync.me)) _katanaDamageSequence++;
            orig(weapon, hit);
        };
        // These are listeners on Hero.attackDealtSignal. Limit the lethal
        // result to the individual subscriber, not the whole damage pipeline.
        Hook_ThrowableStuff.onOwnerAttackResultDealt += (orig, w, hit, target) =>
        {
            if (PendingListener(w, hit, target) is { } listeners)
            {
                listeners.Throwables = w;
                return;
            }
            using var scope = new KillRead(null);
            ShowWeaponResult(w, hit, target);
            orig(w, hit, target);
        };
        Hook_AdeleScythe.onOwnerAttackDealt += (orig, w, hit, target) =>
        {
            if (PendingListener(w, hit, target) is { } listeners)
            {
                listeners.Scythe = w;
                return;
            }
            using var scope = new KillRead(null);
            ShowWeaponResult(w, hit, target);
            orig(w, hit, target);
        };
        Hook_VampireKiller.onOwnerAttackDealt += (orig, w, hit, target) =>
        {
            if (PendingListener(w, hit, target) is { } listeners)
            {
                listeners.Whip = w;
                return;
            }
            using var scope = new KillRead(null);
            ShowWeaponResult(w, hit, target);
            orig(w, hit, target);
        };
        InstallPowerKillHooks();
        // Some weapons also hit outside _executeImpl (wall contacts,
        // delayed attacks). End the preview as soon as the weapon has read it.
        Hook_PerfectHalberd.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
        Hook_QuickFists.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
        Hook_SkulBone.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
        Hook_Tombstone.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
            // A boss hit can already have fired the native effect this frame.
            if (_tombstoneStrike is { Triggered: false } stone && target is Mob mob &&
                stone.Frame == GetCurrentFrame(mob) && WorldSync.SameRuntimeObject(w.owner, WorldSync.me) &&
                w.owner.cd.fastCheck.exists(1423966208)) stone.Triggered = true;
        };
        Hook_CupidityDagger.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
        Hook_BaseballBat.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
        Hook_ClubBroken.hitFromWeapon += (orig, w, target, cycle) =>
        {
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
        Hook_LanternMelee.hitFromWeapon += (orig, w, target, cycle) =>
        {
            // The native delayed soul path appends a marker on every hit.
            // A replica survives even a lethal hit until MOBDIE, so refresh
            // the previous marker instead of queuing a soul for every swing.
            if (WorldSession is { IsHost: false } && target is Mob &&
                WorldSync.SameRuntimeObject(w.owner, WorldSync.me) && !KingWeaponSupport.IsKingWeapon(w))
                w.markedEnemies?.remove(target);
            using var scope = new KillRead(w);
            orig(w, target, cycle);
        };
    }

    // A projectile may have to decide immediately whether to pierce. Keep
    // that decision and untracked hits scoped to the original native call.
    private sealed record Preview(Mob Target, int Life, Preview? Previous);
    [ThreadStatic] private static Preview? _previews;
    [ThreadStatic] private static Weapon? _reader;
    [ThreadStatic] private static AttackData? _readingAttack;
    [ThreadStatic] private static Mob? _lethalTarget;
    private static readonly (int Id, long Until)[] PredictedKills = new (int, long)[256];

    private readonly ref struct KillRead
    {
        private readonly Preview? _prior;
        private readonly Weapon? _priorReader;

        public KillRead(Weapon? weapon)
        {
            _prior = _previews;
            _priorReader = _reader;
            _reader = weapon;
        }

        public void Dispose()
        {
            _reader = _priorReader;
            while (_previews is { } item && !ReferenceEquals(item, _prior))
            {
                _previews = item.Previous;
                if (!item.Target.destroyed && !item.Target.onDieDone && item.Target.life == 0)
                    item.Target.life = item.Life;
            }
        }
    }

    private static void ReadWeaponResult(Hook__AttackUtils.orig_hit orig, AttackData hit, dc.Entity target)
    {
        var previous = _readingAttack;
        var previousTarget = _lethalTarget;
        var previousListeners = _killListeners;
        _readingAttack = hit;
        _lethalTarget = null;
        _killListeners = null;
        try
        {
            orig(hit, target);
            if (_reader != null && _killListeners?.Finisher == null && WorldSync.SameRuntimeObject(_reader, hit.sourceWeapon))
                ShowWeaponResult(_reader, hit, target);
        }
        finally
        {
            _readingAttack = previous;
            _lethalTarget = previousTarget;
            _killListeners = previousListeners;
        }
    }

    private static void RememberWeaponResult(Mob mob, AttackData attack, int id)
    {
        if (_readingAttack == null || !WorldSync.SameRuntimeObject(_readingAttack, attack) ||
            mob.life <= 0 || mob.onDieDone || !attack.isSuccess() || BossSyncHelpers.IsBossMob(mob) ||
            mob is dc.en.mob.AmazonBase || IsBossOwnedTransientPart(mob) || IsPendingReplicaDeath(mob)) return;
        if (id > 0)
        {
            // The host may still be confirming the first impact of a combo.
            ref var last = ref PredictedKills[id % PredictedKills.Length];
            long now = Environment.TickCount64;
            if (last.Id == id && now < last.Until) return;
            last = (id, now + 600);
        }
        _lethalTarget = mob;
    }

    private static void ShowWeaponResult(Weapon weapon, AttackData hit, dc.Entity target)
    {
        if (_lethalTarget is not { destroyed: false, onDieDone: false, life: > 0 } mob ||
            !WorldSync.SameRuntimeObject(mob, target) || !WorldSync.SameRuntimeObject(_readingAttack, hit) ||
            !WorldSync.SameRuntimeObject(weapon.owner, WorldSync.me) || KingWeaponSupport.IsKingWeapon(weapon)) return;
        _previews = new(mob, mob.life, _previews);
        mob.life = 0;
    }

    private static KillListeners? PendingListener(Weapon w, AttackData hit, dc.Entity target) =>
        _killListeners is { } listeners && WorldSync.SameRuntimeObject(listeners.Hit, hit) &&
        WorldSync.SameRuntimeObject(listeners.Target, target) && WorldSync.SameRuntimeObject(w.owner, WorldSync.me) &&
        !KingWeaponSupport.IsKingWeapon(w) ? listeners : null;

    private static bool HasKillListener(Hero hero, Weapon? weapon, AttackData hit)
    {
        if (weapon is AdeleScythe or ThrowableStuff or VampireKiller) return true;
        // Throwable Stuff also earns ammo for kills made by the other weapon.
        if (hero.weaponsManager?.mainWeapons is not { } weapons) return false;
        for (int i = 0; i < weapons.length; ++i)
        {
            var equipped = weapons.getDyn(i);
            if (equipped is ThrowableStuff) return true;
            // The native scythe listener also accepts an item-only source.
            if (equipped is Weapon w and (AdeleScythe or VampireKiller) && WorldSync.SameRuntimeObject(w.item, hit.sourceItem))
                return true;
        }
        return false;
    }

    private static NetNode.HitSource TrackWeaponKill(Mob mob, AttackData attack, NetNode.HitSource source,
        int generation, int id, bool cursesKiller)
    {
        // A nonlethal prediction may be the killing blow by the time it reaches
        // the host. Only a real death, never a despawn or phase change, pays it.
        var pending = GetWeaponKill(mob, attack, source);
        if (cursesKiller) pending = pending == null ? new(null, CursesKiller: true) : pending with { CursesKiller = true };
        if (pending == null) return source;
        var strike = WeaponKills.Record(generation, id, Environment.TickCount64, pending);
        return source with { WeaponStrike = strike, BatStun = pending.Listeners?.Finisher is BaseballBat };
    }

    private static PendingWeaponKill? GetWeaponKill(Mob mob, AttackData attack, NetNode.HitSource source)
    {
        if (!source.Valid || source.ScissorSwing != 0 || attack.source is not Hero hero ||
            attack.isBlocked() || !WorldSync.SameRuntimeObject(hero, WorldSync.me)) return null;
        var weapon = attack.sourceWeapon;
        if (weapon != null && (KingWeaponSupport.IsKingWeapon(weapon) ||
            !WorldSync.SameRuntimeObject(weapon.owner, hero))) return null;
        PendingWeaponKill? pending = weapon switch
        {
            KingsSpear when WorldSync.SameRuntimeObject(_countingWeapon, weapon) =>
                new(weapon, Frame: GetCurrentFrame(mob)),
            Katana when WorldSync.SameRuntimeObject(_countingWeapon, weapon) =>
                new(weapon, Sequence: _katanaDamageSequence),
            WreckingBall when WorldSync.SameRuntimeObject(_ballImpact, attack) =>
                new(weapon, Sequence: _ballSwing, BallTarget: mob, BallAttack: attack),
            _ => null
        };
        if (WorldSync.SameRuntimeObject(_readingAttack, attack) &&
            TrackKillEffects(hero, weapon, attack, mob) is { } listeners)
        {
            _killListeners = listeners;
            pending = pending == null ? new(null, Listeners: listeners) : pending with { Listeners = listeners };
        }
        return pending;
    }

    private static void ConfirmKillListeners(KillListeners listeners)
    {
        if (WorldSync.GetLiveLocalHero() is not { life: > 0 } hero || WorldSync.IsLocalPlayerDowned() ||
            listeners.Target is not { destroyed: false, onDieDone: false } mob ||
            !WorldSync.SameRuntimeObject(hero._level, mob._level)) return;
        bool Equipped(Weapon w) => !w.destroyed && WorldSync.SameRuntimeObject(w.owner, hero) &&
            hero.inventory.isEquiped(w.item) && !KingWeaponSupport.IsKingWeapon(w);
        // MOBDIE is consumed just before the replica dies. Expose that result
        // only to the original subscribers, preserving their target/tag rules.
        int life = mob.life;
        try
        {
            if (life > 0) mob.life = 0;
            if (listeners.Scythe is { } scythe && Equipped(scythe))
                scythe.onOwnerAttackDealt(listeners.Hit, mob);
            if (listeners.Throwables is { } knife && Equipped(knife))
                knife.onOwnerAttackResultDealt(listeners.Hit, mob);
            if (listeners.Whip is { } whip && Equipped(whip))
                whip.onOwnerAttackDealt(listeners.Hit, mob);
            ConfirmPowerKills(listeners, hero);
            if (listeners.Finisher is { } finisher && Equipped(finisher))
                ConfirmFinisher(listeners, hero, finisher);
        }
        finally
        {
            if (life > 0 && !mob.destroyed && !mob.onDieDone && mob.life == 0) mob.life = life;
        }
    }

    private static void ConfirmWeaponKill(NetNode.MobDie die, PendingWeaponKill hit)
    {
        try
        {
            if (hit.CursesKiller && WorldSync.me is { destroyed: false } victim)
            {
                // Preserve the game's scaling for the killer's own mutations.
                bool silent = true, weapon = false;
                victim.curse(3, null!, ref silent, ref weapon);
                if (victim.curseCounter > 0)
                {
                    lock (Sync)
                    {
                        foreach (var death in s_pendingReplicaDeaths.Values)
                            death.Observation = death.Observation.AfterSoreLoser();
                    }
                }
            }
            if (hit.Listeners != null) ConfirmKillListeners(hit.Listeners);
            if (hit.Weapon is not { destroyed: false } w || w.owner is not { destroyed: false, life: > 0 } hero ||
                !WorldSync.SameRuntimeObject(hero, WorldSync.me) || !hero.inventory.isEquiped(w.item) ||
                KingWeaponSupport.IsKingWeapon(w) || WorldSync.IsLocalPlayerDowned()) return;
            if (w is KingsSpear spear) CreditSpearKill(spear, hero, hit.Frame);
            else if (w is Katana katana && hit.Sequence == _katanaDamageSequence)
                katana.addDashKillWithoutHit();
            else if (w is WreckingBall ball && hit.Sequence == _ballSwing &&
                     hit.BallTarget is { destroyed: false } target && hit.BallAttack is { } attack)
            {
                // The original projectile callback only reads life and
                // increments its swing counter. Do not hit the mob again.
                int life = target.life;
                try
                {
                    if (life > 0) target.life = 0;
                    ball.countSwingKills(target, attack);
                }
                finally { if (life > 0) target.life = life; }
            }
        }
        catch (Exception ex)
        {
            // A retired controller must not prevent the rest of MOBDIE.
            Log.Debug(ex, "[MobSync] weapon kill feedback failed for {Id}", die.MobIndex);
        }
    }

    private static void CreditSpearKill(KingsSpear spear, Hero hero, double frame)
    {
        // KingsSpear.hitFromWeapon checks life synchronously. A replica has
        // already recovered by then. Use impact time, not arrival spacing.
        const int reset = 1545601024, forceCrit = 1543503872;
        if (hero.cd is not { fastCheck: { } timers, cdList: { } list } cd ||
            spear.item?._itemData?.props is not { } props || hero._level?.fx is not { } fx) return;
        double window = props.duration2 ?? 1.5, duration = props.duration ?? 6;
        void Refresh(int key, double seconds)
        {
            double frames = seconds * cd.baseFps;
            if (timers.get(key) is dc.tool._Cooldown.CdInst current) current.frames = frames;
            else
            {
                var entry = new dc.tool._Cooldown.CdInst(key, frames);
                timers.set(key, entry);
                list.push(entry);
            }
        }
        bool paired = WorldSync.SameRuntimeObject(_lastSpear, spear) &&
            Math.Abs(frame - _firstSpearKill) < window * cd.baseFps;
        _lastSpear = paired ? null : spear;
        _firstSpearKill = frame;
        Refresh(reset, window);
        spear.recentDeaths = paired ? 0 : 1;
        if (!paired) return;
        fx.kingsSpearPowerUp(hero);
        Refresh(forceCrit, duration);
        spear.setWeaponGlow();
        spear.setCritFeedback(duration);
    }
}

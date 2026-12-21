using System.Runtime.CompilerServices;
using dc.en;
using dc.libs.heaps.slib;
using dc.pr;
using dc.tool;
using dc.tool.signals;
using dc.tool.skill;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Ghost;

// These controllers reach the owner from signals, frame callbacks or timers,
// potentially after the replay has returned. Decide before Weapon.create:
// KingScepter even subscribes to the owner's movement in its constructor.
internal static class RemoteWeaponReplay
{
    private static readonly HashSet<string> OwnerOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        // All shield items, including Rampart. BaseShield subscribes to the
        // hero's damage signal in its constructor, before the first parry.
        "StartShield", "WarriorShield", "Shield", "AreaShield", "BumpShield",
        "Rampart", "DashShield", "BloodShield", "GreedShield", "SpikeShield",
        "ParryShield", "HoldShield", "ThunderShield", "IceShield", "AlucardShield",
        "GiantStaff", "PureNail", "Trident", // parry, charge and directional owner state
        "SnakeFang", "TPSword", // teleports can also change the owner's safe return point
        "Club", "ClubBroken", "SnakeSwordWeapon", "SnakeSwordWeaponAlt", "SnakeSwordSwap",
        "KingScepter", "Katana", "Scissor", // direct control locks and delayed attacks
        "ElbowBlades", "HandHook", "TentacleWhip", // persistent movement and drag state
        "HeavyAxe", "WreckingBall", // onEnterFrame can cancel the owner's velocity
        "BarrelLauncher", "AdeleScythe", "NunchuckPan", // delayed recoil, boss and level callbacks
        "QueenRapier", "QuickFists", // delayed strikes can outlive the borrowed owner
        "ThrowingSpear", // teleport on reuse also writes to the level's viewport
        "Bible", // the orbiting BibleBullet keeps following the weapon owner after the swing
        // The combined claw starts two private weapons via the real Hero's
        // weaponsManager. The regular halves share combo state and signals.
        "CombinedTickScythe", "TickScytheLeft", "TickScytheRight",
        // These controllers look up the other slot on the real Hero to
        // change its ammo, marks, soul charges or ability to attack.
        "CrossBowOffHand", "MultiCrossBowOffHand", "FrostCrossBowOffHand",
        "HardLightGun", "HardLightSword", "Lantern", "LanternOffHand", "EvilSword",
        // The native controllers place persistent or ticking areas directly
        // on the level, even when every individual strike misses.
        "Burner", "FlameThrower", "OilSword", "Freeze", "LightningWhip",
        // A detached cloud or patch of fire later attributes its ticks to
        // Game.hero on each machine, after the visual replay has ended.
        "AlchemicGun", "ThrowingTorch",
        "GoldDigger", "GoldDiggerEvolved", // fixedUpdate replaces the item in the owner's inventory
        "BehemothHammer" // Flint's item id, before the powered-feedback check
    };

    internal static bool NeedsOwner(string? compactKind) =>
        compactKind != null && OwnerOnly.Contains(compactKind);

    // BaseShield uses block* for raising/holding and blockEnd* for parrying.
    // The hold may last longer than the short window used by melee swings.
    internal static bool IsShieldPose(string? anim)
    {
        if (anim == null || !anim.StartsWith("block", StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = anim.AsSpan(5);
        if (suffix.StartsWith("End", StringComparison.OrdinalIgnoreCase)) suffix = suffix[3..];
        return suffix.IsEmpty || suffix.Equals("Bump", StringComparison.OrdinalIgnoreCase) ||
            suffix.Equals("Rampart", StringComparison.OrdinalIgnoreCase) ||
            suffix.EndsWith("Shield", StringComparison.OrdinalIgnoreCase) ||
            suffix.EndsWith("AlucardShieldwithSword", StringComparison.OrdinalIgnoreCase);
    }
}

// King weapons are created with Weapon.owner = the local Hero because engine APIs (Weapon.create, skills, areas)
// require a Hero. Logical attribution uses ConditionalWeakTable binds to KingSkin. WithKingContextCore temporarily
// copies KingSkin pose/level/team/sprite onto that Hero so vanilla weapon code reads the king; callers must not
// assume Hero global state matches KingSkin outside WithKingContext. Main-thread-only: context uses [ThreadStatic].
internal static class KingWeaponSupport
{
    private static readonly ConditionalWeakTable<Weapon, KingSkin> WeaponToSource = new();
    private static readonly ConditionalWeakTable<InventItem, KingSkin> ItemToSource = new();
    private static readonly ConditionalWeakTable<OldSkill, SkillHooks> WrappedSkills = new();
    private static readonly ConditionalWeakTable<Weapon, object> RetiredRemoteWeapons = new();
    private static readonly ConditionalWeakTable<InventItem, object> RetiredRemoteItems = new();
    private static readonly object RetiredMarker = new();

    // A controller can install callbacks directly on owner.heroSignals or
    // mutate owner.cd.fastCheck without ever calling a Hero lock method. Give
    // it a private native instance of each, from construction to disposal.
    private sealed class ReplayOwner(KingSkin source)
    {
        internal readonly HeroSignals Signals = new();
        internal readonly Cooldown Timers = new(source.cd?.baseFps ?? 60.0, null!);
        internal readonly CPoint Stable = new(source.cx, source.cy);
    }

    private static readonly ConditionalWeakTable<KingSkin, ReplayOwner> ReplayOwners = new();
    private static ReplayOwner GetReplayOwner(KingSkin source) =>
        ReplayOwners.GetValue(source, static s => new ReplayOwner(s));

    internal static void TickOwnerTimers(KingSkin source, double dt) =>
        GetReplayOwner(source).Timers.update(dt);

    [ThreadStatic]
    private static int _contextDepth;
    [ThreadStatic]
    private static int _allowLocalHeroDamageDepth;
    [ThreadStatic]
    private static KingSkin? _currentContextSource;
    [ThreadStatic]
    internal static Hero? BorrowedHero;

    internal static bool IsInKingContext => _contextDepth > 0;
    internal static bool IsLocalHeroDamageAllowedInKingContext => _allowLocalHeroDamageDepth > 0;

    /// <summary>
    /// Some controllers must run only on the wielder. Peers show the sender's
    /// animation and rely on MobSync for enemy damage and death.
    /// </summary>
    internal static bool RequiresVisualOnlyRemoteReplay(string? kindId)
    {
        return RequiresVisualOnlyRemoteReplay(kindId, null, out _);
    }

    /// <summary>
    /// Detects continuous lightning and powered-feedback weapons before a detached ghost can bind,
    /// patch or advance its runtime. The kind-id check covers known data aliases while the runtime
    /// reflection check catches generated proxy names/members such as stopPoweredFeedback even when
    /// the item id itself does not contain the display name "Flint".
    /// </summary>
    internal static bool RequiresVisualOnlyRemoteReplay(string? kindId, Weapon? runtimeWeapon, out string reason)
    {
        var kind = kindId?.Trim() ?? string.Empty;
        var compactKind = CompactWeaponId(kind);

        if(RemoteWeaponReplay.NeedsOwner(compactKind) ||
           runtimeWeapon is dc.tool.weap.BaseShield or dc.tool.weap.BehemothHammer or dc.tool.weap.Katana or dc.tool.weap.GoldDigger
               or dc.tool.weap.Burner or dc.tool.weap.FlameThrower or dc.tool.weap.OilSword
               or dc.tool.weap.Freeze or dc.tool.weap.LightningWhip or dc.tool.weap.ThrowingSpearWeapon or dc.tool.weap.Bible
               or dc.tool.weap.dual.CombinedTickScythe or dc.tool.weap.dual.TickScythe)
        {
            reason = "owner-state";
            return true;
        }

        // Lightning.tick also applies a separate overload hit to Weapon.owner (our
        // real hero on a detached replay). Never start its controller on a peer.
        if(LightningArc.IsBeam(compactKind) || runtimeWeapon is dc.tool.weap.Lightning)
        {
            reason = "lightning-arc";
            return true;
        }

        if(compactKind.Contains("flint", StringComparison.OrdinalIgnoreCase))
        {
            reason = "kind-flint";
            return true;
        }

        // Flint has appeared under a non-display internal id in some game/proxy revisions.
        if(compactKind.Contains("powerfulmelee", StringComparison.OrdinalIgnoreCase) ||
           compactKind.Contains("poweredmelee", StringComparison.OrdinalIgnoreCase))
        {
            reason = "kind-powered-melee";
            return true;
        }

        if(runtimeWeapon != null && TryFindPoweredFeedbackRuntimeSignal(runtimeWeapon, out var signal))
        {
            reason = signal;
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private static string CompactWeaponId(string value)
    {
        if(string.IsNullOrEmpty(value))
            return string.Empty;

        return value
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("/", string.Empty, StringComparison.Ordinal)
            .Replace(".", string.Empty, StringComparison.Ordinal);
    }

    private static bool TryFindPoweredFeedbackRuntimeSignal(Weapon weapon, out string signal)
    {
        signal = string.Empty;
        if(weapon == null)
            return false;

        System.Type? runtimeType;
        try
        {
            runtimeType = weapon.GetType();
        }
        catch
        {
            return false;
        }

        while(runtimeType != null)
        {
            var typeName = runtimeType.FullName ?? runtimeType.Name ?? string.Empty;
            var compactTypeName = CompactWeaponId(typeName);
            if(compactTypeName.Contains("flint", StringComparison.OrdinalIgnoreCase) ||
               compactTypeName.Contains("powerfulmelee", StringComparison.OrdinalIgnoreCase) ||
               compactTypeName.Contains("poweredmelee", StringComparison.OrdinalIgnoreCase))
            {
                signal = "runtime-type:" + typeName;
                return true;
            }

            try
            {
                var members = runtimeType.GetMembers(
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.DeclaredOnly);

                for(int i = 0; i < members.Length; i++)
                {
                    var memberName = members[i]?.Name ?? string.Empty;
                    if(memberName.Contains("poweredFeedback", StringComparison.OrdinalIgnoreCase) ||
                       memberName.Contains("stopPoweredFeedback", StringComparison.OrdinalIgnoreCase))
                    {
                        signal = "runtime-member:" + memberName;
                        return true;
                    }
                }
            }
            catch
            {
                // Generated Hashlink proxy reflection is best-effort only.
            }

            runtimeType = runtimeType.BaseType;
        }

        return false;
    }

    /// <summary>Rejects remote-only powered feedback animations that can reference a missing weapon controller.</summary>
    internal static bool IsUnsafeRemoteGhostAnimation(string? anim)
    {
        if(string.IsNullOrWhiteSpace(anim))
            return false;

        var value = anim.Trim();
        if(value.IndexOf("stopPoweredFeedback", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if(value.IndexOf("poweredFeedback", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if(value.IndexOf("flint", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }
    internal static bool TryGetCurrentContextSource(out KingSkin source)
    {
        if(!IsInKingContext || _currentContextSource == null)
        {
            source = null!;
            return false;
        }

        source = _currentContextSource;
        return true;
    }

    /// <summary>Saved Hero fields for WithKingContextCore; keeps save/restore in one place when extending the swap.</summary>
    internal readonly struct KingWeaponRuntimeFrame
    {
        public readonly HSprite? spr;
        public readonly Level? _level;
        public readonly Team? _team;
        public readonly int cx;
        public readonly int cy;
        public readonly double xr;
        public readonly double yr;
        public readonly int dir;
        public readonly double dx;
        public readonly double dy;
        public readonly double bdx;
        public readonly double bdy;
        public readonly double recoilX;
        public readonly bool hasRepelling;
        public readonly bool hasGravity;
        public readonly dc.CollisionMode? collisionMode;
        public readonly CPoint? lastStablePt;
        public readonly Cooldown? cd;
        public readonly HeroSignals? heroSignals;
        public readonly Hashlink.Virtuals.virtual_cx_untilY_? ignoreGround;
        public readonly dc.tool.weap.BaseShield? lastParryShield;

        public KingWeaponRuntimeFrame(Hero hero)
        {
            spr = hero.spr;
            _level = hero._level;
            _team = hero._team;
            cx = hero.cx;
            cy = hero.cy;
            xr = hero.xr;
            yr = hero.yr;
            dir = hero.dir;
            dx = hero.dx;
            dy = hero.dy;
            bdx = hero.bdx;
            bdy = hero.bdy;
            recoilX = hero.recoilX;
            hasRepelling = hero.hasRepelling;
            hasGravity = hero.hasGravity;
            collisionMode = hero.collisionMode;
            lastStablePt = hero.lastStablePt;
            cd = hero.cd;
            heroSignals = hero.heroSignals;
            ignoreGround = hero.ignoreGround;
            lastParryShield = hero.lastParryShield;
        }

        public void ApplyKingSkin(KingSkin src, Hero hero)
        {
            var owner = GetReplayOwner(src);
            hero.cd = owner.Timers;
            hero.heroSignals = owner.Signals;
            hero.lastStablePt = owner.Stable;
            if(src.spr != null)
                hero.spr = src.spr;
            if(src._level != null)
                hero._level = src._level;
            if(src._team != null)
                hero._team = src._team;
            hero.cx = src.cx;
            hero.cy = src.cy;
            hero.xr = src.xr;
            hero.yr = src.yr;
            hero.dir = src.dir;
            hero.dx = src.dx;
            hero.dy = src.dy;
        }

        public void Restore(Hero hero)
        {
            hero.cd = cd!;
            hero.heroSignals = heroSignals!;
            hero.lastStablePt = lastStablePt!;
            hero.collisionMode = collisionMode!;
            hero.hasGravity = hasGravity;
            hero.hasRepelling = hasRepelling;
            hero.spr = spr;
            hero._level = _level;
            hero._team = _team;
            hero.cx = cx;
            hero.cy = cy;
            hero.xr = xr;
            hero.yr = yr;
            hero.dir = dir;
            hero.dx = dx;
            hero.dy = dy;
            hero.bdx = bdx;
            hero.bdy = bdy;
            hero.recoilX = recoilX;
            hero.ignoreGround = ignoreGround!;
            hero.lastParryShield = lastParryShield!;
        }
    }

    private sealed class SkillHooks
    {
        public HlAction? DynOnChargeStart;
        public HlAction<double>? DynOnCharging;
        public HlAction? DynOnChargeComplete;
        public HlAction<double>? DynOnExecute;
        public HlAction? DynOnAttackAnim;
        public HlAction? DynOnFxFrame;
        public HlAction<double>? DynOnInterrupt;
    }

    public static Weapon CreateWeaponCandidate(Hero owner, InventItem item, KingSkin source)
    {
        Weapon? candidate = null;
        WithKingContextCore(owner, source, () => candidate = CreateNativeWeapon(owner, item));
        return candidate ?? throw new InvalidOperationException("Invalid remote weapon owner");
    }

    private static Weapon CreateNativeWeapon(Hero owner, InventItem item)
    {
        Weapon weapon;
        try
        {
            weapon = Weapon.Class.create(owner, item);
        }
        catch
        {
            weapon = new Weapon(owner, item);
        }

        if(weapon == null)
            weapon = new Weapon(owner, item);

        return weapon;
    }

    public static void ActivateRemoteWeapon(Weapon weapon, KingSkin source)
    {
        if(weapon == null || source == null)
            return;

        Bind(weapon, source);
        SyncSource(weapon);
        PatchSkills(weapon);
    }

    public static Weapon CreateWeapon(Hero owner, InventItem item, KingSkin source)
    {
        var weapon = CreateWeaponCandidate(owner, item, source);
        ActivateRemoteWeapon(weapon, source);
        return weapon;
    }

    public static void Bind(Weapon weapon, KingSkin source)
    {
        if(weapon == null || source == null)
            return;

        WeaponToSource.Remove(weapon);
        WeaponToSource.Add(weapon, source);
        RetiredRemoteWeapons.Remove(weapon);

        var item = weapon.item;
        if(item != null)
        {
            ItemToSource.Remove(item);
            ItemToSource.Add(item, source);
            RetiredRemoteItems.Remove(item);
        }
    }

    public static void Unbind(Weapon weapon)
    {
        if(weapon == null)
            return;

        InventItem? item = null;
        try { item = weapon.item; } catch { }
        if(item != null)
        {
            try { ItemToSource.Remove(item); } catch { }
        }
        try { WeaponToSource.Remove(weapon); } catch { }
    }

    /// <summary>
    /// Retires a detached remote weapon while its owner is still bound to the GhostKing.
    /// Native weapon disposal can touch the owner's cooldowns and schedule delayed skill callbacks;
    /// running it after Unbind would make those paths operate on the real local Hero instead.
    /// </summary>
    public static void RetireRemoteWeapon(Weapon weapon)
    {
        if(weapon == null)
            return;

        InventItem? item = null;
        try { item = weapon.item; } catch { }
        try
        {
            RetiredRemoteWeapons.Remove(weapon);
            RetiredRemoteWeapons.Add(weapon, RetiredMarker);
        }
        catch { }
        if(item != null)
        {
            try
            {
                RetiredRemoteItems.Remove(item);
                RetiredRemoteItems.Add(item, RetiredMarker);
            }
            catch { }
        }

        // Disarm while the generated proxy is still valid. Disposal may invalidate skill access.
        try { DisarmSkillCallbacks(weapon); } catch { }

        Hero? owner = null;
        try { owner = weapon.owner; } catch { }
        if(owner != null && TryGetSource(weapon, out var source) && source != null)
        {
            try
            {
                WithKingContextCore(owner, source, () =>
                {
                    try
                    {
                        if(!weapon.destroyed)
                            weapon.dispose();
                    }
                    catch
                    {
                    }
                });
            }
            catch
            {
            }
        }

        // A Haxe Timer may still hold one of our wrapper delegates after the weapon has been
        // disposed. Removing the binding makes an already-captured wrapper a no-op instead of
        // falling back to the local Hero.
        Unbind(weapon);
    }

    public static bool TryGetSource(Weapon weapon, out KingSkin source)
    {
        if(weapon == null)
        {
            source = null!;
            return false;
        }
        return WeaponToSource.TryGetValue(weapon, out source!);
    }

    public static bool TryGetSourceByItem(InventItem? item, out KingSkin source)
    {
        if(item == null)
        {
            source = null!;
            return false;
        }
        return ItemToSource.TryGetValue(item, out source!);
    }

    public static bool IsKingWeapon(Weapon weapon)
    {
        return weapon != null &&
            (WeaponToSource.TryGetValue(weapon, out _) || RetiredRemoteWeapons.TryGetValue(weapon, out _));
    }

    public static bool IsRetiredRemoteWeapon(Weapon weapon)
    {
        return weapon != null && RetiredRemoteWeapons.TryGetValue(weapon, out _);
    }

    public static bool IsRetiredRemoteItem(InventItem? item)
    {
        return item != null && RetiredRemoteItems.TryGetValue(item, out _);
    }

    public static void WithKingContext(Weapon weapon, Action action)
    {
        if(action == null)
            return;

        if(!TryGetSource(weapon, out var src))
        {
            // This overload exists only for detached remote weapons. Once a weapon is unbound it
            // is retired; delayed Haxe Timer callbacks must not execute against the local Hero.
            return;
        }

        WithKingContextCore(weapon?.owner, src, action);
    }

    public static void WithKingContext(Hero hero, KingSkin source, Action action)
    {
        if(action == null)
            return;

        WithKingContextCore(hero, source, action);
    }

    public static T WithKingContext<T>(Hero hero, KingSkin source, Func<T> func)
    {
        T result = default!;
        WithKingContext(hero, source, () => { result = func(); });
        return result;
    }

    public static void WithLocalHeroDamageAllowed(Action action)
    {
        if(action == null)
            return;

        _allowLocalHeroDamageDepth++;
        try
        {
            action();
        }
        finally
        {
            _allowLocalHeroDamageDepth--;
        }
    }

    private static void WithKingContextCore(Hero? hero, KingSkin? src, Action action)
    {
        if(hero == null || src == null)
            return;
        if(ReferenceEquals(_currentContextSource, src) && ReferenceEquals(BorrowedHero, hero))
        {
            action();
            return;
        }

        var frame = new KingWeaponRuntimeFrame(hero);
        _contextDepth++;
        var previousSource = _currentContextSource;
        var previousHero = BorrowedHero;
        _currentContextSource = src;
        BorrowedHero = hero;

        try
        {
            try
            {
                frame.ApplyKingSkin(src, hero);
                action();
            }
            finally
            {
                frame.Restore(hero);
            }
        }
        finally
        {
            _currentContextSource = previousSource;
            BorrowedHero = previousHero;
            _contextDepth--;
        }
    }

    public static T WithKingContext<T>(Weapon weapon, Func<T> func)
    {
        T result = default!;
        WithKingContext(weapon, () => { result = func(); });
        return result;
    }

    public static void SyncSource(Weapon weapon)
    {
        if(weapon == null || IsRetiredRemoteWeapon(weapon))
            return;

        if(!TryGetSource(weapon, out var source))
            return;

        var arr = weapon.areas;
        if(source == null || arr == null)
            return;

        for(int i = 0; i < arr.length; i++)
        {
            var a = arr.array[i] as Area;
            if(a != null)
                a.setRelativePos(source, a.x, a.y);
        }
    }

    public static void PatchSkills(Weapon weapon)
    {
        if(weapon == null || IsRetiredRemoteWeapon(weapon))
            return;

        var arr = weapon.skills;
        if(arr == null)
            return;

        for(int i = 0; i < arr.length; i++)
        {
            var s = arr.array[i] as WeaponSkill;
            if(s == null)
                continue;

            WrapSkillCallbacks(weapon, s);

            s.lockControlsAfterUseS = 0.0;
            s.canMoveDuringCharge = true;
        }
    }

    public static void PatchCurrentSkill(Weapon weapon)
    {
        if(weapon == null || IsRetiredRemoteWeapon(weapon))
            return;

        WeaponSkill s;
        try
        {
            s = weapon.get_curSkill();
        }
        catch
        {
            return;
        }

        if(s == null)
            return;

        WrapSkillCallbacks(weapon, s);

        s.lockControlsAfterUseS = 0.0;
        s.canMoveDuringCharge = true;
    }

    private static void WrapSkillCallbacks(Weapon weapon, OldSkill skill)
    {
        if(weapon == null || skill == null)
            return;

        if(WrappedSkills.TryGetValue(skill, out _))
            return;

        var hooks = new SkillHooks
        {
            DynOnChargeStart = skill.dynOnChargeStart,
            DynOnCharging = skill.dynOnCharging,
            DynOnChargeComplete = skill.dynOnChargeComplete,
            DynOnExecute = skill.dynOnExecute,
            DynOnAttackAnim = skill.dynOnAttackAnim,
            DynOnFxFrame = skill.dynOnFxFrame,
            DynOnInterrupt = skill.dynOnInterrupt
        };
        WrappedSkills.Add(skill, hooks);

        if(hooks.DynOnChargeStart != null)
            skill.dynOnChargeStart = () => WithKingContext(weapon, () => hooks.DynOnChargeStart?.Invoke());

        if(hooks.DynOnCharging != null)
            skill.dynOnCharging = r => WithKingContext(weapon, () => hooks.DynOnCharging?.Invoke(r));

        if(hooks.DynOnChargeComplete != null)
            skill.dynOnChargeComplete = () => WithKingContext(weapon, () => hooks.DynOnChargeComplete?.Invoke());

        if(hooks.DynOnExecute != null)
            skill.dynOnExecute = ratio => WithKingContext(weapon, () => hooks.DynOnExecute?.Invoke(ratio));

        if(hooks.DynOnAttackAnim != null)
            skill.dynOnAttackAnim = () => WithKingContext(weapon, () => hooks.DynOnAttackAnim?.Invoke());

        if(hooks.DynOnFxFrame != null)
            skill.dynOnFxFrame = () => WithKingContext(weapon, () => hooks.DynOnFxFrame?.Invoke());

        if(hooks.DynOnInterrupt != null)
            skill.dynOnInterrupt = r => WithKingContext(weapon, () => hooks.DynOnInterrupt?.Invoke(r));
    }

    private static void DisarmSkillCallbacks(Weapon weapon)
    {
        if(weapon == null)
            return;

        var arr = weapon.skills;
        if(arr != null)
        {
            for(int i = 0; i < arr.length; i++)
            {
                if(arr.array[i] is OldSkill skill)
                    DisarmSkillCallbacks(skill);
            }
        }

        try
        {
            var current = weapon.get_curSkill();
            if(current != null)
                DisarmSkillCallbacks(current);
        }
        catch
        {
        }
    }

    private static void DisarmSkillCallbacks(OldSkill skill)
    {
        if(skill == null)
            return;

        try { skill.dynOnChargeStart = () => { }; } catch { }
        try { skill.dynOnCharging = _ => { }; } catch { }
        try { skill.dynOnChargeComplete = () => { }; } catch { }
        try { skill.dynOnExecute = _ => { }; } catch { }
        try { skill.dynOnAttackAnim = () => { }; } catch { }
        try { skill.dynOnFxFrame = () => { }; } catch { }
        try { skill.dynOnInterrupt = _ => { }; } catch { }
        WrappedSkills.Remove(skill);
    }
}

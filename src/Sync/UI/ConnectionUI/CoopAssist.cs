using dc;
using dc.en;
using dc.pr;
using AssistMode = dc.ui.AssistMode;
using Hook_AssistMode = dc.ui.Hook_AssistMode;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop;

internal static class CoopAssist
{
    // Keep only values, never an old game's options proxy. The saved preset
    // (savedAssistMode) is separate and must not be overwritten on a guest.
    private sealed class Guest(NetNode room, AssistModeData data)
    {
        internal readonly NetNode Room = room;
        internal readonly AssistRules Personal = Read(data);
        internal readonly bool BreakDoors = data.autoBreakDoors;
        internal readonly bool Continue = data.continueEnabled;
        internal AssistRules? Applied;

        internal void Restore(AssistModeData target)
        {
            Write(target, Personal);
            target.modeAuto = Personal.SlowerTraps;
            target.autoBreakDoors = BreakDoors;
            target.continueEnabled = Continue;
        }
    }

    private static Guest? _guest;
    private static bool _saving;
    private static NetNode? _lockedHost;
    private static double _hostPreference;

    internal static void Install()
    {
        Hook_Options.save += SavePersonalOptions;
        Hook_AssistMode.disableAssistMode += (orig, menu) =>
        {
            if (_guest != null) return;
            if (LobbySession.NetRef is { IsAlive: true, IsHost: true })
            {
                var options = Main.Class.ME.options;
                var data = options.assistMode;
                options.savedAssistMode.slowerMobs = data.slowerMobs;
                options.savedAssistMode.lockMimicSpawn = data.lockMimicSpawn;
                // Vanilla saves the preset, resets and closes the menu in
                // this same call. Save the preference, not the run override.
                if (_lockedHost != null) data.enemyHealth = _hostPreference;
                PreparePreset(data, null);
            }
            orig(menu);
        };
        Hook_AssistMode.resetAssistMode += (orig, menu) =>
        {
            if (_guest != null) return;
            var data = Main.Class.ME.options.assistMode;
            PreparePreset(data, null);
            orig(menu);
            KeepRunHealth(data);
        };
        Hook_AssistMode.enableAssistMode += (orig, menu) =>
        {
            if (_guest != null) return;
            var options = Main.Class.ME.options;
            PreparePreset(options.assistMode, options.savedAssistMode);
            orig(menu);
            KeepRunHealth(options.assistMode);
        };
        Hook_AssistMode.buildCurSection += BuildMenu;
        Hook_AssistMode.applyChanges += ApplyChanges;
        dc.ui.Hook_OptionsBase.addSliderWidget += (orig, menu, label, change, value, step, parent,
            percent, flag, min, max, icon, size) =>
        {
            if (_lockedHost != null && menu is AssistMode &&
                label?.ToString() == Text("U29_ENEMY_HEALTH").ToString())
            {
                // AssistMode.showMain ignores the return value. Substitute a
                // read-only row without disabling the two damage sliders.
                HealthLabel(menu, _lockedHost.Assist);
                return null!;
            }
            return orig(menu, label, change, value, step, parent, percent, flag, min, max, icon, size);
        };
        Hook_LevelTrap.get_tmod += TrapSpeed;
    }

    private static void PreparePreset(AssistModeData target, AssistModeData? source)
    {
        if (LobbySession.NetRef is not { IsAlive: true, IsHost: true }) return;
        // The v35 preset copier omits these two switches, leaving both
        // enabled after the host disables or resets Assist Mode.
        target.slowerMobs = source?.slowerMobs ?? false;
        target.lockMimicSpawn = source?.lockMimicSpawn ?? false;
        if (_lockedHost != null) _hostPreference = source?.enemyHealth ?? 1;
    }

    private static AssistRules Read(AssistModeData data) => new(
        data.enabled, data.revealMap, data.easyParry, data.easyTrap, data.slowerMobs,
        data.lockMimicSpawn, data.modeAuto, data.enemyHealth, data.enemyDamage, data.trapDamage);

    private static void Write(AssistModeData data, AssistRules rules)
    {
        data.enabled = rules.Enabled;
        data.revealMap = rules.RevealMap;
        data.easyParry = rules.EasyParry;
        data.easyTrap = rules.EasyTrap;
        data.slowerMobs = rules.SlowerMobs;
        data.lockMimicSpawn = rules.LockMimicSpawn;
        data.enemyHealth = rules.EnemyHealth;
        data.enemyDamage = rules.EnemyDamage;
        data.trapDamage = rules.TrapDamage;
    }

    internal static void Publish(NetNode? room)
    {
        if (room is not { IsHost: true, IsAlive: true } || Main.Class.ME?.options?.assistMode is not { } data)
            return;
        KeepRunHealth(data);
        var next = Read(data);
        var previous = room.Assist;
        if (previous.Revision == 0 || next != (previous with { Revision = 0 }))
            room.PublishAssist(next);
    }

    internal static void LockForLaunch(NetNode? room)
    {
        Publish(room);
        if (room is not { IsHost: true, IsAlive: true } || ReferenceEquals(_lockedHost, room)) return;
        _lockedHost = room;
        _hostPreference = room.Assist.EnemyHealth;
    }

    internal static void LockForResume(NetNode room, AssistRules saved)
    {
        // Loading a native game skips the NewGame launch hook. Preserve the
        // host's current preference on disk, keep this run's HP for future
        // spawns, and publish the other currently editable settings as usual.
        LockForLaunch(room);
        if (!ReferenceEquals(_lockedHost, room) || Main.Class.ME?.options?.assistMode is not { } data) return;
        room.PublishAssist(room.Assist with { EnemyHealth = saved.EnemyHealth });
        KeepRunHealth(data);
    }

    // Reset, disable and re-enable in vanilla can rewrite the entire options
    // object even with no HP slider. Keep the new preference for after the
    // room, but every spawn in this run uses the same native base multiplier.
    private static void KeepRunHealth(AssistModeData data)
    {
        if (_lockedHost is not { } host || data.enemyHealth == host.Assist.EnemyHealth) return;
        data.enemyHealth = host.Assist.EnemyHealth;
    }

    internal static void Leave(NetNode room)
    {
        if (ReferenceEquals(_lockedHost, room))
        {
            _lockedHost = null;
            if (Main.Class.ME?.options?.assistMode is { } local) local.enemyHealth = _hostPreference;
        }
        if (_guest is not { } guest || !ReferenceEquals(guest.Room, room)) return;
        _guest = null;
        if (Main.Class.ME?.options?.assistMode is { } data) guest.Restore(data);
    }

    // Run on the game thread, including before the launch/level generator
    // reads the mimic rule or initializes the first mob.
    internal static void Tick()
    {
        var room = LobbySession.NetRef;
        if (_lockedHost is { } host)
        {
            if (!ReferenceEquals(room, host) || !host.IsAlive) Leave(host);
            else if (!_saving && Main.Class.ME?.options?.assistMode is { } local) KeepRunHealth(local);
        }
        if (_guest is { } old && (!ReferenceEquals(old.Room, room) || !old.Room.IsAlive))
            Leave(old.Room);
        if (room is not { IsHost: false, IsAlive: true, Assist: { Revision: > 0 } rules } ||
            ReferenceEquals(_guest?.Applied, rules) || Main.Class.ME?.options?.assistMode is not { } data)
            return;
        var guest = _guest ??= new Guest(room, data);
        Write(data, rules);
        data.continueEnabled = false;
        guest.Applied = rules;
    }

    // Options.save serializes all settings, even when the user only changed
    // audio or key bindings. Keep the host's values out of that file.
    private static void SavePersonalOptions(Hook_Options.orig_save orig, Options options)
    {
        if (_saving || (_guest == null && _lockedHost == null) || options.assistMode is not { } data ||
            !WorldSync.SameRuntimeObject(options, Main.Class.ME?.options))
        {
            orig(options);
            return;
        }
        if (_lockedHost is { } host)
        {
            KeepRunHealth(data);
            _saving = true;
            try
            {
                data.enemyHealth = _hostPreference;
                orig(options);
            }
            finally
            {
                _saving = false;
                if (ReferenceEquals(_lockedHost, host)) data.enemyHealth = host.Assist.EnemyHealth;
            }
            return;
        }
        var guest = _guest!;
        var active = Read(data);
        bool doors = data.autoBreakDoors;
        _saving = true;
        try
        {
            guest.Restore(data);
            orig(options);
        }
        finally
        {
            _saving = false;
            if (ReferenceEquals(guest, _guest))
            {
                Write(data, active);
                data.modeAuto = active.SlowerTraps;
                data.autoBreakDoors = doors;
                data.continueEnabled = false;
            }
        }
    }

    private static double TrapSpeed(Hook_LevelTrap.orig_get_tmod orig, LevelTrap trap)
    {
        // Vanilla v35 couples trap timing to auto-attack. Use the host's
        // trap clock without changing the guest's weapon controls.
        if (_guest?.Applied is { } rules && Game.Class.ME is { } game)
            return game.tmod * (rules.SlowerTraps ? .85 : 1);
        return orig(trap);
    }

    private static void BuildMenu(Hook_AssistMode.orig_buildCurSection orig, AssistMode menu)
    {
        if (_guest?.Applied is not { } rules)
        {
            orig(menu);
            return;
        }
        // A guest may change only the two local controls. In particular,
        // never run vanilla's reset/disable actions on the shared overlay.
        menu.curSection = menu.mainSection;
        menu.title.set_text(Text("U29_ASSIST_MODE"));
        menu.createScroller(0);
        var data = Main.Class.ME.options.assistMode;
        bool auto = data.modeAuto, doors = data.autoBreakDoors;
        menu.addToggleWidget(Text("U29_AUTO_HIT_OPTION"), Text("U29_AUTO_HIT_OPTION_DESC"),
            new HlFunc<bool>(() => data.modeAuto = !data.modeAuto), Ref<bool>.From(ref auto), menu.scrollerFlow);
        menu.addToggleWidget(Text("U29_AUTO_BREAK_DOORS_OPTION"), Text("U29_AUTO_BREAK_DOORS_OPTION_DESC"),
            new HlFunc<bool>(() => data.autoBreakDoors = !data.autoBreakDoors), Ref<bool>.From(ref doors), menu.scrollerFlow);
        menu.addSeparator((Chinese ? "以下设置跟随房主" : "Host settings").AsHaxeString(), menu.scrollerFlow);
        HealthLabel(menu, rules);
        menu.addSeparator($"{Text("U29_ENEMY_DAMAGE")}  {rules.EnemyDamage * 100:0.#}%".AsHaxeString(), menu.scrollerFlow);
        menu.addSeparator($"{Text("U29_TRAP_DAMAGE")}  {rules.TrapDamage * 100:0.#}%".AsHaxeString(), menu.scrollerFlow);
    }

    private static dc.String Text(string key) => Lang.Class.t.get(key.AsHaxeString(), null);

    private static bool Chinese => Lang.Class.LANG?.ToString()?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;

    private static void HealthLabel(dc.ui.OptionsBase menu, AssistRules rules) =>
        menu.addSeparator($"{Text("U29_ENEMY_HEALTH")}  {rules.EnemyHealth * 100:0.#}%  ({(Chinese ? "开局锁定" : "Locked at start")})".AsHaxeString(), menu.scrollerFlow);

    private static void ApplyChanges(Hook_AssistMode.orig_applyChanges orig, AssistMode menu)
    {
        var room = LobbySession.NetRef;
        if (room is not { IsAlive: true })
        {
            orig(menu);
            return;
        }
        // Vanilla v35 unconditionally calls reloadLife for every mob here
        // and saves a solo continue point. Neither belongs to co-op.
        if (room.IsHost) Publish(room);
    }
}

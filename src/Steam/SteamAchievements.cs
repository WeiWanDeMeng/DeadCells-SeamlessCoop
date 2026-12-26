using System.Reflection;
using dc;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Modules;
using ModCore.Storage;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop;

internal static class SteamAchievements
{
    private const string Warning = "Dead Cells Core Modding enabled, achievements and rankings disabled.";
    private static string ConfigPath => FolderInfo.Config.GetFilePath("SteamAchievements.json");
    private static ILogger _log = null!;
    private static Blockers? _blockers;
    internal static bool Enabled { get; private set; }
    internal static string Status => _blockers == null ? Tr.Of("不可用", "unavailable", "недоступны") : Enabled ? Tr.Of("开启", "on", "включены") : Tr.Of("关闭", "off", "выключены");

    internal static void Initialize(ILogger log)
    {
        _log = log;
        dc.pr.Hook_TitleScreen.setMiscTexts += TitleMessages;
        try
        {
            if (!AppContext.TryGetSwitch("SeamlessCoop.SteamAchievementBindings", out var ready) || !ready)
                throw new InvalidOperationException("Steam achievement bridge missing or not bound.");
            _blockers = new Blockers();
            if (AchievementPreference.Load(ConfigPath)) Apply(true);
            log.Information("[Seamless] Steam achievements enabled={Enabled}", Enabled);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[Seamless] Steam achievements disabled. Check the bridge and {Path}", ConfigPath);
        }
    }

    internal static string? Toggle()
    {
        if (_blockers == null)
            return Tr.Of("成就组件未加载。请退出游戏，将完整包解压到游戏根目录，保留 plugins 和 mods 两个目录。", "Component not loaded. Reinstall the complete mod package.", "Модуль не загружен. Установите мод заново целиком.");

        var previous = Enabled;
        try
        {
            Apply(!previous);
            AchievementPreference.Save(ConfigPath, Enabled);
            _log.Information("[Seamless] Steam achievements enabled={Enabled}", Enabled);
            return null;
        }
        catch (Exception ex)
        {
            _blockers.SetBlocked(!previous);
            Enabled = previous;
            _log.Warning(ex, "[Seamless] Cannot change Steam achievements");
            return Tr.Of("无法更改设置。请检查 SeamlessCoop/config 目录是否可写。", "Could not save. Check access to the config folder.", "Не удалось сохранить. Проверьте доступ к папке config.");
        }
    }

    private static void Apply(bool enabled)
    {
        _blockers!.SetBlocked(!enabled);
        Enabled = enabled;
    }

    // DCCM creates its one-time warning while building the title screen.
    private static void TitleMessages(dc.pr.Hook_TitleScreen.orig_setMiscTexts orig, dc.pr.TitleScreen screen)
    {
        Hook_ModalPopUp.text += WarningText;
        try { orig(screen); }
        finally { Hook_ModalPopUp.text -= WarningText; }
    }

    private static void WarningText(Hook_ModalPopUp.orig_text orig, ModalPopUp self, dc.String text,
        int? color, Ref<bool> option)
    {
        if (text?.ToString() == GetText.Instance.GetString(Warning))
            text = Tr.Of($"Steam 成就{Status}，每日挑战排行榜关闭。可在「多人游戏」中更改成就设置。", $"Steam achievements are {Status}, daily leaderboards are off. Change this in the multiplayer menu.", $"Достижения Steam {Status}, ежедневные рекорды отключены. Изменить можно в меню совместной игры.").AsHaxeString();
        orig(self, text, color, option);
    }

    // DCCM 35.16.4 registers two generated events and two platform hook
    // handles. Resolve all four before changing anything, and leave every
    // other mod, leaderboard guard and Steam callback in the chain.
    private sealed class Blockers
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly Hook__Achievements.hook_setAchievement _set = GameHandler<Hook__Achievements.hook_setAchievement>("setAchievement");
        private readonly Hook__Achievements.hook_hasAchievement _has = GameHandler<Hook__Achievements.hook_hasAchievement>("hasAchievement");
        private readonly HashlinkHooks.HookHandle _unlock, _isUnlocked;

        internal Blockers()
        {
            var field = typeof(HashlinkHooks).GetField("hooks", PrivateInstance);
            if (field?.GetValue(HashlinkHooks.Instance) is not IEnumerable<HashlinkHooks.HookHandle> hooks)
                throw new MissingFieldException(nameof(HashlinkHooks), "hooks");
            var steam = hooks.Where(h => h.Hook.Method.DeclaringType?.FullName == "ModCore.Modules.Platforms.SteamPlatformModule");
            _unlock = steam.Single(h => h.Hook.Method.Name == "Hook_SteamAchievementManager_unlock");
            _isUnlocked = steam.Single(h => h.Hook.Method.Name == "Hook_SteamAchievementManager_isUnlocked");
        }

        private static T GameHandler<T>(string name) where T : Delegate
        {
            var method = typeof(Game).GetMethod("Hook__Achievements_" + name, PrivateInstance)
                ?? throw new MissingMethodException(nameof(Game), name);
            return method.CreateDelegate<T>(Game.Instance);
        }

        internal void SetBlocked(bool blocked)
        {
            if (blocked)
            {
                Hook__Achievements.setAchievement += _set;
                Hook__Achievements.hasAchievement += _has;
                _unlock.Enable();
                _isUnlocked.Enable();
            }
            else
            {
                _isUnlocked.Disable();
                _unlock.Disable();
                Hook__Achievements.hasAchievement -= _has;
                Hook__Achievements.setAchievement -= _set;
            }
        }
    }
}

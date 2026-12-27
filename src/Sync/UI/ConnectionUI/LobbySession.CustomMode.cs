using System.Text;
using System.Text.Json.Nodes;
using dc;
using dc.pr;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.MultiplayerModUI.Connection;
using ItemRow = Hashlink.Virtuals.virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_;

namespace SeamlessCoop;

internal static partial class LobbySession
{
    private sealed class CustomEditor(TitleScreen title, NetNode net, int slot)
    {
        public readonly TitleScreen Title = title;
        public readonly User? PreviousUser = title.user;
        public readonly NetNode Network = net;
        public readonly int Slot = slot;
        public bool OpenedItems, Launch, Saved;
    }

    private static CustomEditor? _editor;
    private static JsonObject? _customWorld;
    internal static byte[]? CustomLaunchBytes { get; private set; }

    private static int ItemGroup(string id)
    {
        var row = (Data.Class.item?.resolve(id.AsHaxeString(), true) as HaxeDynObj)?.ToVirtual<ItemRow>();
        return row?.id?.ToString() == id ? row.group : -1;
    }

    // The game uses options.curSlot even when the launcher selected a different
    // slot. Keep the native editor and all ten presets in the co-op slot.
    internal static string CustomProfilePath(int slot) => $"coop_customGameData_{slot}.json";

    internal static string EditorFile(string name)
    {
        if (_editor is not { } editor) return name;
        var preset = name.IndexOf("_customPreset_", StringComparison.Ordinal);
        return preset < 0 ? CustomProfilePath(editor.Slot) : $"coop_customGameData_{editor.Slot}{name[preset..]}";
    }

    internal static void NoteCustomSave(string name)
    {
        if (_editor is { } editor && name == CustomProfilePath(editor.Slot))
            editor.Saved = true;
    }

    private static JsonObject? ReadCustomProfile(int slot)
    {
        var file = GetAbsoluteSavePath($"{MultiplayerSaveFolderName}/{CustomProfilePath(slot)}");
        return System.IO.File.Exists(file) ? CustomRules.Read(System.IO.File.ReadAllText(file, Encoding.UTF8)) : null;
    }

    private static void OpenCoopCustomMenu(TitleScreen screen)
    {
        if (_editor != null || NetRef is not { IsAlive: true } net || _inActualRun) return;
        if (!net.IsHost) SetLocalReady(false, sendToRemote: true, refreshMenu: false);
        var editor = new CustomEditor(screen, net, ResolveSaveSlotNumber(null));
        try
        {
            var preview = dc.tool.Save.Class.tryLoad.Invoke() ?? new User();
            if (!PrepareUserForCustomModeLaunch(preview))
                throw new InvalidDataException("Missing item data");
            SharedProgress.LoadEditorUnlocks(preview, editor.Slot);
            screen.user = preview;
            _editor = editor;
            _inHostStatusMenu = _inClientWaitingMenu = false;
            ConnectionUI.DismissAndHide();
            screen.customModeMenu(isForMod: false);
        }
        catch (Exception ex)
        {
            _editor = null;
            screen.user = editor.PreviousUser;
            _log?.Warning(ex, "[Custom] Editor unavailable");
            ShowConnectionErrorPopup(screen, Tr.Of("无法打开自定模式", "Could not open custom mode", "Не удалось открыть настройку правил"), Tr.Of("请检查当前存档栏位的联机进度。", "Check the co-op progress in the selected slot.", "Проверьте прогресс в выбранном слоте."), () => ReturnToRoom(screen));
        }
    }

    private static void ReturnToRoom(TitleScreen screen)
    {
        if (_role == NetRole.Host) ShowHostStatusMenu(screen);
        else if (_role == NetRole.Client) ShowClientWaitingMenu(screen);
        else return;
        screen.ShouldAutoHideConnectionUI(true);
    }

    private static void InstallCustomMode()
    {
        Hook_CustomGame.update += (orig, menu) =>
        {
            if (_editor is not { } editor || editor.Network.IsHost ||
                !WorldSync.SameRuntimeObject(menu.ts, editor.Title))
            {
                orig(menu);
                return;
            }

            // A guest sees only the native six equipment tabs. Switching tabs
            // destroys one manager and creates the next in the same frame.
            if (!editor.OpenedItems)
            {
                editor.OpenedItems = true;
                menu.arItemGroups.remove(12);
                menu.root.set_visible(false);
                _ = new CustomItemManager(menu, 4, null);
                return;
            }
            // A manager marked destroyed still calls cg.unblur() and
            // cg.updatePreset() during disposal. Keep the parent alive until
            // the engine removes that manager from the process list.
            var processes = Main.Class.ME.children;
            for (var i = 0; i < processes.length; i++)
                if (processes.getDyn(i) is CustomItemManager manager &&
                    WorldSync.SameRuntimeObject(manager.cg, menu)) return;
            if (!menu.destroyed) menu.close(false);
        };

        Hook_TitleScreen.onLeavingCustomGameMenu += (orig, title, launch) =>
        {
            if (_editor is not { } editor || !WorldSync.SameRuntimeObject(editor.Title, title))
            {
                orig(title, launch);
                return;
            }
            title.unblur();
            editor.Launch = editor.Network.IsHost && launch;
            editor.Saved = false;
        };

        // Native close calls the title BEFORE onDispose checks and saves the
        // settings. Wait for that write, including the last unchecked item.
        Hook_CustomGame.onDispose += (orig, menu) =>
        {
            if (_editor is not { } editor || !WorldSync.SameRuntimeObject(editor.Title, menu.ts))
            {
                orig(menu);
                return;
            }
            try { orig(menu); }
            finally
            {
                _editor = null;
                if (!editor.Title.destroyed) editor.Title.user = editor.PreviousUser!;
            }
            MainThreadPump.EnqueueCriticalMainThreadCoalesced("coop:close-custom", () => FinishCustomMenu(editor));
        };

        Hook_CustomGameData.checkIntegrity += CheckCoopRules;
    }

    // Only the native GameData constructor sees the merged JSON. The host
    // profile, the guest profile and solo custom-mode presets remain separate.
    internal static void BeginCustomLaunch(bool restart)
    {
        if (_customWorld == null) return;
        JsonObject? local = null;
        try { local = ReadCustomProfile(ResolveSaveSlotNumber(null)); }
        catch (Exception ex) { _log?.Warning(ex, "[Custom] Unable to load personal equipment"); }
        CustomLaunchBytes = CustomRules.ForPlayer(_customWorld, local, ItemGroup, restart);
    }

    internal static void EndCustomLaunch() => CustomLaunchBytes = null;

    internal static int? CustomSeed => _customWorld?["fixedSeed"]?.GetValue<int>() is > 0 and var seed ? seed : null;
    internal static int? CustomDifficulty => _customWorld?["numBossCells"]?.GetValue<int>() is >= 0 and var cells ? cells : null;

    private static void CheckCoopRules(Hook_CustomGameData.orig_checkIntegrity orig, CustomGameData data, User user)
    {
        if (CustomLaunchBytes == null)
        {
            orig(data, user);
            return;
        }

        // The host already passed the native integrity check. Each guest still
        // validates their own items and starting loadout. A lower-progress save
        // must not silently disable the host's BC-gated world modifiers.
        var progression = (data.numBossCells, data.numMaxPotions, data.numSaveMoney, data.numRecycling, data.numForgeRefine);
        var forge = data.prctForge.copy();
        var rules = (data.legendariesDisabled, data.forgeUndergroundDisabled, data.unlockFountain,
            data.unlimitedAmmo, data.chargedObjectDisabled, data.curseHitOnePercent, data.freeObjectDisabled,
            data.perkDisabled, data.oneShotProtectionDisabled, data.affixesDisabled);
        orig(data, user);
        if (_role == NetRole.Client)
        {
            (data.numBossCells, data.numMaxPotions, data.numSaveMoney, data.numRecycling, data.numForgeRefine) = progression;
            data.prctForge = forge;
            (data.legendariesDisabled, data.forgeUndergroundDisabled, data.unlockFountain,
                data.unlimitedAmmo, data.chargedObjectDisabled, data.curseHitOnePercent, data.freeObjectDisabled,
                data.perkDisabled, data.oneShotProtectionDisabled, data.affixesDisabled) = rules;
        }
        data.computeLockedItemsStatus(user);
    }

    private static void FinishCustomMenu(CustomEditor editor)
    {
        var screen = editor.Title;
        if (screen.destroyed) return;
        if (!ReferenceEquals(editor.Network, NetRef) || !editor.Network.IsAlive)
        {
            if (_role == NetRole.None && WorldSync.SameRuntimeObject(screen, GetTitleScreen()))
                ReturnFromMultiplayerHubToTitle(screen);
            return;
        }
        if (!editor.Saved || ResolveSaveSlotNumber(null) != editor.Slot)
        {
            ShowConnectionErrorPopup(screen, Tr.Of("自定设置未保存", "Custom settings not saved", "Правила не сохранены"), Tr.Of("请确认当前存档栏位后重试。", "Check the selected slot and try again.", "Проверьте выбранный слот и попробуйте снова."), () => ReturnToRoom(screen));
            return;
        }
        if (!editor.Launch)
        {
            ReturnToRoom(screen);
            return;
        }
        if (!AllPlayersReady())
        {
            ShowConnectionErrorPopup(screen, Tr.Of("自定设置已保存", "Custom settings saved", "Правила сохранены"), Tr.Of("全员准备后，请重新进入自定合作开始游戏。", "Once everyone is ready, open custom co-op again to start.", "Когда все будут готовы, зайдите сюда снова и начните."), () => ReturnToRoom(screen));
            return;
        }

        try
        {
            var profile = ReadCustomProfile(editor.Slot) ?? throw new InvalidDataException("Missing custom profile");
            // Zero is the uninitialized seed in the co-op launch protocol.
            if (profile["fixedSeed"]!.GetValue<int>() == 0)
            {
                ShowConnectionErrorPopup(screen, Tr.Of("请调整固定种子", "Change the fixed seed", "Измените сид"), Tr.Of("联机种子范围为 1 至 999999，也可以关闭固定种子。", "Use a seed from 1 to 999999, or turn the fixed seed off.", "Сид - число от 1 до 999999. Можно его отключить."), () => ReturnToRoom(screen));
                return;
            }
            var world = CustomRules.World(profile, ItemGroup);
            StartHostServerOnly();
            _customWorld = CustomRules.Read(world);
            SetAuthoritativePendingNewGameLaunch(true, false);
            RememberPendingLaunch(PendingLaunchAction.NewGame, true, false, sendToRemote: true);
            editor.Network.SendCustomGameData(world);
            TryLaunchNewGame(screen, true, false);
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "[Custom] Failed to prepare the host rules");
            ShowConnectionErrorPopup(screen, Tr.Of("无法开始自定合作", "Could not start custom co-op", "Не удалось начать игру"), Tr.Of("请检查自定设置并重新准备。", "Check the custom settings and ready up again.", "Проверьте правила и снова нажмите готовность."), () => ReturnToRoom(screen));
        }
    }
}

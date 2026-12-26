using System.Globalization;
using dc.pr;
using SeamlessCoop.MultiplayerModUI.Connection;

namespace SeamlessCoop;

internal static partial class LobbySession
{
    private static string HostHealthPath =>
        GetAbsoluteSavePath($"{MultiplayerSaveFolderName}/host_health.json");

    internal static EnemyHealthRules LoadHostHealth()
    {
        try { return HostHealthPreference.Load(HostHealthPath); }
        catch (Exception ex)
        {
            _log?.Warning(ex, "[Health] Failed to read local host preferences");
            return EnemyHealthRules.Default;
        }
    }

    private static void OpenEnemyHealthMenu(TitleScreen screen)
    {
        if (NetRef is not { IsHost: true, IsAlive: true } net) return;
        bool CanEdit() => ReferenceEquals(net, NetRef) && net.IsAlive && net.IsHost &&
                          !_inActualRun && !_autoStartTriggered;
        if (!CanEdit()) return;

        _inHostStatusMenu = _inClientWaitingMenu = false;
        var draft = net.EnemyHealth;
        Draw();

        void Draw(string? error = null)
        {
            if (!CanEdit()) return;
            int players = Math.Max(2, 1 + NetNode.ConnectedClientCount);
            UiBegin();
            UiInfo(Tr.Of("敌人血量", "Enemy health", "Здоровье врагов"), 0xF7FC65);
            var assist = net.Assist;
            UiInfo(Tr.Of($"辅助模式血量 {100 * assist.EnemyHealth:0.#}%    每多一人按此基数增加", $"Base health {100 * assist.EnemyHealth:0.#}%, bonus is added per extra player", $"Базовое здоровье {100 * assist.EnemyHealth:0.#}%, прибавка за каждого игрока"), 0xABBBD0);
            UiInfo(Tr.Of($"{players} 人预计血量    小怪 {assist.PreviewPercent(draft, false, players):0.##}%    BOSS {assist.PreviewPercent(draft, true, players):0.##}%", $"Players: {players}    Mobs {assist.PreviewPercent(draft, false, players):0.##}%    Bosses {assist.PreviewPercent(draft, true, players):0.##}%", $"Игроков: {players}    Враги {assist.PreviewPercent(draft, false, players):0.##}%    Боссы {assist.PreviewPercent(draft, true, players):0.##}%"), 0x59D5FF);
            UiInfo(error ?? Tr.Of("选择下方数值，输入 0 到 200 的整数", "Pick a value below and enter 0 to 200", "Выберите строку и введите число от 0 до 200"), error == null ? 0xABBBD0 : 0xFF9090);
            UiButton(Tr.Of($"小怪与精英    +{draft.Regular}%", $"Mobs and elites    +{draft.Regular}%", $"Враги и элита    +{draft.Regular}%"), () => Edit(false), Tr.Of("每多一人，普通怪和精英怪增加的血量", "Extra mob and elite health per additional player", "Прибавка обычным врагам и элите за каждого игрока"));
            UiButton($"BOSS    +{draft.Boss}%", () => Edit(true), Tr.Of("每多一人，BOSS 增加的血量", "Extra boss health per additional player", "Прибавка боссам за каждого игрока"));
            UiButton(Tr.Of("恢复默认", "Reset to default", "Сбросить"), () => { draft = EnemyHealthRules.Default; Draw(); });
            UiButton(Tr.Of("保存并返回", "Save and go back", "Сохранить и вернуться"), Save, Tr.Of("保存到本机并同步给房间里的队友", "Save and share with everyone in the lobby", "Сохранить и передать всем в комнате"), textColor: 0x59D5FF);
            UiButton(Tr.Of("返回", "Back", "Назад"), () => ReturnToRoom(screen), Tr.Of("放弃本次更改", "Discard changes", "Не сохранять изменения"));
            UiCommit();
        }

        void Edit(bool boss)
        {
            if (!CanEdit()) return;
            ConnectionUI.ShowTextPrompt(boss ? Tr.Of("BOSS 加成（0% 至 200%）", "Boss bonus (0-200%)", "Прибавка боссам (0-200%)") : Tr.Of("小怪与精英加成（0% 至 200%）", "Mob and elite bonus (0-200%)", "Прибавка врагам и элите (0-200%)"),
                (boss ? draft.Boss : draft.Regular).ToString(CultureInfo.InvariantCulture),
                input =>
                {
                    if (!EnemyHealthRules.TryPercent(input, out var value))
                    {
                        Draw(Tr.Of("请输入 0 到 200 的整数", "Enter a whole number from 0 to 200", "Введите целое число от 0 до 200"));
                        return;
                    }
                    draft = boss ? draft with { Boss = value } : draft with { Regular = value };
                    Draw();
                }, onCancel: () => Draw(), noSpaces: true);
        }

        void Save()
        {
            if (!CanEdit()) return;
            try { HostHealthPreference.Save(HostHealthPath, draft); }
            catch (Exception ex)
            {
                _log?.Warning(ex, "[Health] Failed to save local host preferences");
                Draw(Tr.Of("保存失败，请检查存档目录后重试", "Not saved. Check the save folder and try again", "Не сохранено. Проверьте папку save и повторите"));
                return;
            }
            if (draft.Regular != net.EnemyHealth.Regular || draft.Boss != net.EnemyHealth.Boss)
                net.PublishEnemyHealth(draft);
            ReturnToRoom(screen);
        }
    }
}

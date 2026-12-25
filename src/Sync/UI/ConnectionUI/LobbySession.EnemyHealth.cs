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
            UiInfo("敌人血量", 0xF7FC65);
            var assist = net.Assist;
            UiInfo($"辅助模式血量 {100 * assist.EnemyHealth:0.#}%    每多一人按此基数增加", 0xABBBD0);
            UiInfo($"{players} 人预计血量    小怪 {assist.PreviewPercent(draft, false, players):0.##}%    BOSS {assist.PreviewPercent(draft, true, players):0.##}%", 0x59D5FF);
            UiInfo(error ?? "选择下方数值，输入 0 到 200 的整数", error == null ? 0xABBBD0 : 0xFF9090);
            UiButton($"小怪与精英    +{draft.Regular}%", () => Edit(false), "每多一人，普通怪和精英怪增加的血量");
            UiButton($"BOSS    +{draft.Boss}%", () => Edit(true), "每多一人，BOSS 增加的血量");
            UiButton("恢复默认", () => { draft = EnemyHealthRules.Default; Draw(); });
            UiButton("保存并返回", Save, "保存到本机并同步给房间里的队友", textColor: 0x59D5FF);
            UiButton("返回", () => ReturnToRoom(screen), "放弃本次更改");
            UiCommit();
        }

        void Edit(bool boss)
        {
            if (!CanEdit()) return;
            ConnectionUI.ShowTextPrompt(boss ? "BOSS 加成（0% 至 200%）" : "小怪与精英加成（0% 至 200%）",
                (boss ? draft.Boss : draft.Regular).ToString(CultureInfo.InvariantCulture),
                input =>
                {
                    if (!EnemyHealthRules.TryPercent(input, out var value))
                    {
                        Draw("请输入 0 到 200 的整数");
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
                Draw("保存失败，请检查存档目录后重试");
                return;
            }
            if (draft.Regular != net.EnemyHealth.Regular || draft.Boss != net.EnemyHealth.Boss)
                net.PublishEnemyHealth(draft);
            ReturnToRoom(screen);
        }
    }
}

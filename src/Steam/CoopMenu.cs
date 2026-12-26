using dc.pr;
using SeamlessCoop.MultiplayerModUI.Connection;

namespace SeamlessCoop;

internal static partial class LobbySession
{
    internal static void ShowMultiplayerMenu(TitleScreen screen) => DrawSteamMenu(screen, false);
    internal static void ShowJoinTransportMenu(TitleScreen screen) => DrawSteamMenu(screen, true);
    internal static void ShowConnectionMenu(TitleScreen screen, NetRole role) =>
        DrawSteamMenu(screen, role == NetRole.Client);

    private static void RoomHeading(bool host)
    {
        RefreshPlayersDisplayFromNetwork();
        UiInfo($"好友房间   ·   {(host ? "房主" : "队友")}   ·   {_playersDisplay.Count}/{CoopParty.Capacity}", 0xF7FC65);
        foreach (var member in _playersDisplay)
        {
            var tag = member.IsHost ? "房主" : $"队友 {member.UserId}";
            var state = member.Ready ? "已准备" : "未准备";
            UiInfo($"{tag}    {member.Name}    {state}", member.Ready ? CoopParty.Color(member.UserId) : 0xD6DCEA);
        }
        UiInfo(NetRef is { EnemyHealth: { Revision: > 0 } health, Assist: { Revision: > 0 } assist }
            ? $"基础血量 {100 * assist.EnemyHealth:0.#}%    每多一人  小怪 +{health.Regular}%  BOSS +{health.Boss}%"
            : "正在同步敌人血量…", 0x59D5FF);
        UiInfo("首次自动沿用原版同栏进度，选档时按 X 可重新导入", 0xABBBD0);
        UiInfo(host ? "全员选档并准备后，选择新开或继续合作" : "选档并准备后，等待房主开始", 0xABBBD0);
    }

    private static void DrawSteamMenu(TitleScreen screen, bool friends)
    {
        var suppress = _suppressAutoButton;
        var main = GetIsMainMenu(screen);
        _suppressAutoButton = true;
        _steamFriendJoinPageActive = friends;
        try
        {
            SetIsMainMenu(screen, false);
            screen.clearMenu();
            UiBegin();
            UiInfo(friends ? "加入好友" : "无缝联机", 0xF7FC65);
            if (SteamConnect.Pending)
            {
                UiInfo("正在连接 Steam…", 0x59D5FF);
            }
            else if (!friends)
            {
                UiInfo($"2 至 {CoopParty.Capacity} 人合作   ·   各自存档   ·   共享本局新进度", 0xABBBD0);
                ShowRejoinChoice(screen);
                UiButton("创建好友房间", () =>
                {
                    RunResume.CancelAutomatic();
                    SteamConnect.Host(
                        () =>
                        {
                            if (CanUseLobbyTitle(screen))
                                StartSteamHost(screen, SteamConnect.SteamLobbyVisibility.FriendsOnly);
                        },
                        error =>
                        {
                            if (CanUseLobbyTitle(screen))
                                ShowConnectionErrorPopup(screen, "创建房间失败", error, () => ShowMultiplayerMenu(screen));
                        });
                    if (SteamConnect.Pending) DrawSteamMenu(screen, false);
                }, $"创建最多 {CoopParty.Capacity} 人的 Steam 好友房间", textColor: 0x59D5FF);
                UiButton("加入好友", () => ShowJoinTransportMenu(screen), "查看好友房间或使用 Steam 邀请");
                UiButton($"Steam 成就　{SteamAchievements.Status}", () =>
                {
                    var error = SteamAchievements.Toggle();
                    if (error == null) ShowMultiplayerMenu(screen);
                    else ShowConnectionErrorPopup(screen, "Steam 成就", error, () => ShowMultiplayerMenu(screen));
                }, "点击切换，仅对本机生效。排行榜保持关闭。");
                UiButton("返回", () => ReturnFromMultiplayerHubToTitle(screen));
            }
            else
            {
                UiInfo("可接受 Steam 邀请，或在此选择好友", 0xABBBD0);
                foreach (var friend in _steamFriendLobbies)
                    UiButton(friend.PersonaName, () => HandleSteamOverlayJoinRequest(friend.LobbyId),
                        "加入好友的房间", textColor: 0x59D5FF);
                UiButton("打开 Steam 好友列表", () => OpenSteamFriendsJoinOverlay(screen));
                UiButton("从剪贴板加入", () =>
                {
                    if (ulong.TryParse(TryGetClipboardText()?.Trim(), out var id) && id != 0)
                        HandleSteamOverlayJoinRequest(id);
                    else ShowConnectionErrorPopup(screen, "房间号无效", "请复制好友的 Steam 房间号。", () => ShowJoinTransportMenu(screen));
                }, "仅限 Steam 好友");
                UiButton("返回", () => ShowMultiplayerMenu(screen));
            }
            _inHostStatusMenu = _inClientWaitingMenu = false;
            UiCommit(hubLayout: true);
        }
        finally
        {
            SetIsMainMenu(screen, main);
            _suppressAutoButton = suppress;
        }
        if (friends) RequestSteamFriendLobbyRefresh(false);
    }

    // Losing the host clears the session immediately. For a few more
    // seconds the old level still runs and the weak reference can point to
    // the *destroyed* title screen from before the run. Never join from it.
    internal static bool CanUseLobbyTitle(TitleScreen? screen) =>
        !_hostDisconnectCountdownActive && !IsInActualRun() &&
        WorldSync.SameRuntimeObject(screen, GetTitleScreen()) && screen is { destroyed: false };

    internal static void HandleSteamOverlayJoinRequest(ulong lobbyId)
    {
        if (lobbyId == 0 || SteamConnect.Pending || NetRef is { IsAlive: true }) return;
        RunResume.CancelAutomatic();
        var screen = GetTitleScreen();
        if (screen == null || !CanUseLobbyTitle(screen)) { _pendingOverlayJoinLobbyId = lobbyId; return; }
        _steamFriendJoinPageActive = false;
        _menuSelection = NetRole.Client;
        _menuTransport = ConnectionTransport.Steam;
        _steamJoinLobbyResolvePending = true;
        SteamConnect.Join(lobbyId,
            join => ApplySteamJoinResult(screen, true, join, true),
            error =>
            {
                _steamJoinLobbyResolvePending = false;
                if (!CanUseLobbyTitle(screen)) return;
                ShowConnectionErrorPopup(screen, "加入失败", error, () => ShowJoinTransportMenu(screen));
            });
        if (SteamConnect.Pending) DrawSteamMenu(screen, false);
    }
}

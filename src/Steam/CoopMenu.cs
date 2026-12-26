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
        UiInfo(Tr.Of($"好友房间   ·   {(host ? "房主" : "队友")}   ·   {_playersDisplay.Count}/{CoopParty.Capacity}", $"Friends lobby   -   {(host ? "host" : "guest")}   -   {_playersDisplay.Count}/{CoopParty.Capacity}", $"Комната друзей   -   {(host ? "хост" : "гость")}   -   {_playersDisplay.Count}/{CoopParty.Capacity}"), 0xF7FC65);
        foreach (var member in _playersDisplay)
        {
            var tag = member.IsHost ? Tr.Of("房主", "Host", "Хост") : Tr.Of($"队友 {member.UserId}", $"Player {member.UserId}", $"Игрок {member.UserId}");
            var state = member.Ready ? Tr.Of("已准备", "ready", "готов") : Tr.Of("未准备", "not ready", "не готов");
            UiInfo($"{tag}    {member.Name}    {state}", member.Ready ? CoopParty.Color(member.UserId) : 0xD6DCEA);
        }
        UiInfo(NetRef is { EnemyHealth: { Revision: > 0 } health, Assist: { Revision: > 0 } assist }
            ? Tr.Of($"基础血量 {100 * assist.EnemyHealth:0.#}%    每多一人  小怪 +{health.Regular}%  BOSS +{health.Boss}%", $"Enemy health {100 * assist.EnemyHealth:0.#}%    Per extra player: mobs +{health.Regular}%, bosses +{health.Boss}%", $"Здоровье врагов {100 * assist.EnemyHealth:0.#}%    За игрока: враги +{health.Regular}%, боссы +{health.Boss}%")
            : Tr.Of("正在同步敌人血量…", "Syncing enemy health...", "Синхронизация здоровья врагов..."), 0x59D5FF);
        UiInfo(Tr.Of("首次自动沿用原版同栏进度，选档时按 X 可重新导入", "Progress comes from your regular save. Press X in slot select to reimport", "Прогресс берется из обычной игры. X в выборе слота - импорт заново"), 0xABBBD0);
        UiInfo(host ? Tr.Of("全员选档并准备后，选择新开或继续合作", "Once everyone has a slot and is ready, the host starts", "Все выбирают слот и готовность, затем хост начинает") : Tr.Of("选档并准备后，等待房主开始", "Pick a slot, ready up and wait for the host", "Выберите слот, нажмите готовность и ждите хоста"), 0xABBBD0);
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
            UiInfo(friends ? Tr.Of("加入好友", "Join a friend", "Войти к другу") : Tr.Of("无缝联机", "Seamless Co-op", "Совместная игра"), 0xF7FC65);
            if (SteamConnect.Pending)
            {
                UiInfo(Tr.Of("正在连接 Steam…", "Connecting to Steam...", "Подключение к Steam..."), 0x59D5FF);
            }
            else if (!friends)
            {
                UiInfo(Tr.Of($"2 至 {CoopParty.Capacity} 人合作   ·   各自存档   ·   共享本局新进度", $"2 to {CoopParty.Capacity} players, everyone keeps their own save", $"От 2 до {CoopParty.Capacity} игроков, у каждого свое сохранение"), 0xABBBD0);
                ShowRejoinChoice(screen);
                UiButton(Tr.Of("创建好友房间", "Create a friends lobby", "Создать комнату для друзей"), () =>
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
                                ShowConnectionErrorPopup(screen, Tr.Of("创建房间失败", "Could not create the lobby", "Не удалось создать комнату"), error, () => ShowMultiplayerMenu(screen));
                        });
                    if (SteamConnect.Pending) DrawSteamMenu(screen, false);
                }, Tr.Of($"创建最多 {CoopParty.Capacity} 人的 Steam 好友房间", $"Steam friends lobby for up to {CoopParty.Capacity} players", $"Комната для друзей Steam, до {CoopParty.Capacity} игроков"), textColor: 0x59D5FF);
                UiButton(Tr.Of("加入好友", "Join a friend", "Войти к другу"), () => ShowJoinTransportMenu(screen), Tr.Of("查看好友房间或使用 Steam 邀请", "See friends' lobbies or use a Steam invite", "Комнаты друзей или приглашение Steam"));
                UiButton(Tr.Of($"Steam 成就　{SteamAchievements.Status}", $"Steam achievements: {SteamAchievements.Status}", $"Достижения Steam: {SteamAchievements.Status}"), () =>
                {
                    var error = SteamAchievements.Toggle();
                    if (error == null) ShowMultiplayerMenu(screen);
                    else ShowConnectionErrorPopup(screen, Tr.Of("Steam 成就", "Steam achievements", "Достижения Steam"), error, () => ShowMultiplayerMenu(screen));
                }, Tr.Of("点击切换，仅对本机生效。排行榜保持关闭。", "Only affects you. Leaderboards stay off.", "Только для вас. Таблицы рекордов отключены."));
                UiButton(Tr.Of("返回", "Back", "Назад"), () => ReturnFromMultiplayerHubToTitle(screen));
            }
            else
            {
                UiInfo(Tr.Of("可接受 Steam 邀请，或在此选择好友", "Accept a Steam invite or pick a friend here", "Примите приглашение Steam или выберите друга здесь"), 0xABBBD0);
                foreach (var friend in _steamFriendLobbies)
                    UiButton(friend.PersonaName, () => HandleSteamOverlayJoinRequest(friend.LobbyId),
                        Tr.Of("加入好友的房间", "Join this friend's lobby", "Войти в комнату друга"), textColor: 0x59D5FF);
                UiButton(Tr.Of("打开 Steam 好友列表", "Open Steam friends list", "Открыть список друзей Steam"), () => OpenSteamFriendsJoinOverlay(screen));
                UiButton(Tr.Of("从剪贴板加入", "Join with a copied lobby code", "Войти по скопированному номеру"), () =>
                {
                    if (ulong.TryParse(TryGetClipboardText()?.Trim(), out var id) && id != 0)
                        HandleSteamOverlayJoinRequest(id);
                    else ShowConnectionErrorPopup(screen, Tr.Of("房间号无效", "Invalid lobby code", "Неверный номер комнаты"), Tr.Of("请复制好友的 Steam 房间号。", "Copy the lobby code from your friend.", "Скопируйте номер комнаты у друга."), () => ShowJoinTransportMenu(screen));
                }, Tr.Of("仅限 Steam 好友", "Steam friends only", "Только для друзей Steam"));
                UiButton(Tr.Of("返回", "Back", "Назад"), () => ShowMultiplayerMenu(screen));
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
                ShowConnectionErrorPopup(screen, Tr.Of("加入失败", "Could not join", "Не удалось войти"), error, () => ShowJoinTransportMenu(screen));
            });
        if (SteamConnect.Pending) DrawSteamMenu(screen, false);
    }
}

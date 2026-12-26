using dc.pr;
using SeamlessCoop.MultiplayerModUI.Connection;
using Steamworks;

namespace SeamlessCoop;

internal static partial class LobbySession
{
    private static void ShowContinueChoice(TitleScreen screen, bool ready)
    {
        if (NetRef is not { IsHost: true } net || RunResume.MenuImage(net) is not { Hosted: true } image) return;
        var available = RunResume.Compatible(net, image);
        var when = new DateTime(image.SavedAt, DateTimeKind.Utc).ToLocalTime();
        UiButton($"继续上局　{when:MM-dd HH:mm}", () => RunResume.Continue(net, screen),
            available ? "原队员选好各自上次的联机存档并准备后，继续这一局" : "请原队员选择上次游玩时的联机存档",
            available && ready && !RunResume.Negotiating, 0x85EFB5);
    }

    private static void ShowRejoinChoice(TitleScreen screen)
    {
        if (RunResume.MenuImage(null) is not { Hosted: false } image) return;
        UiButton($"重新连接上局　栏位 {image.Slot + 1}", () => RunResume.Rejoin(screen, image, 0),
            "房主仍在游戏时，使用本机上次的联机存档返回队伍", textColor: 0x85EFB5);
    }

    internal static void StartDirectReturn(TitleScreen screen, ulong host, int port)
    {
        _menuSelection = NetRole.Client;
        if (port == 0)
        {
            _menuTransport = ConnectionTransport.Steam;
            _steamHostSteamId = host;
            _steamLobbyId = 0;
            _steamLobbyCode = "";
            ApplySteamPersonaUsername(SteamConnect.Persona());
        }
        else
        {
            _menuTransport = ConnectionTransport.Lan;
            _mpPort = port;
            _mpIp = "127.0.0.1";
        }
        StartNetwork(NetRole.Client, screen);
        if (NetRef is not { IsHost: false, DirectRejoin: true })
        {
            ResumeError("连接未建立，请检查网络并确认房主仍在这一局游戏中。");
            return;
        }
        ShowClientWaitingMenu(screen);
        screen.ShouldAutoHideConnectionUI(true);
    }

    internal static void ResumeError(string reason)
    {
        var screen = GetTitleScreen();
        if (screen == null) return;
        bool host = NetRef is { IsHost: true, IsAlive: true };
        if (!host && NetRef != null) StopNetworkFromMenu();
        ShowConnectionErrorPopup(screen, "无法继续上局", reason, () =>
        {
            if (host && NetRef is { IsHost: true }) ShowHostStatusMenu(screen);
            else ShowMultiplayerMenu(screen);
        });
    }

    internal static string? SaveCustomWorld() => _customWorld?.ToJsonString();

    internal static void BeginRestore(RunImage image)
    {
        // The native GameData contains this attempt's settings. A vote or
        // party wipe builds a new one, and needs the original shared rules.
        // Personal equipment exclusions stay in each local custom profile.
        var rules = image.Custom ? CustomRules.Read(image.CustomWorld!) : null;
        lock (Sync)
        {
            _inHostStatusMenu = _inClientWaitingMenu = false;
            _worldExitHandled = false;
            _autoStartTriggered = true;
            _hasAuthoritativePendingNewGameLaunch = false;
            _genArrived = _seedArrived = true;
            _customWorld = rules;
            _remoteCustomGameDataReady = _role == NetRole.Client && rules != null;
            _structuredLaunchExecuteSequence = image.Launch.Sequence;
            if (_role == NetRole.Host)
            {
                _serverSeed = image.Stamp.Seed;
                _serverSeedSequence = image.Launch.Sequence;
            }
            else
            {
                _remoteSeed = image.Stamp.Seed;
                _remoteSeedSequence = _consumedRemoteSeedSequence = image.Launch.Sequence;
            }
        }
        ConnectionUI.set_visible = false;
    }
}

internal static partial class RunResume
{
    private static RunImage? _menu;
    private static (int Slot, ulong Account, bool Hosting, long Until) _menuCache;
    private static (ulong Host, int Port, int Slot, RunStamp Stamp, long Deadline)? _automatic;
    private static long _atTitle;

    internal static void InvalidateMenu()
    {
        _menu = null;
        _menuCache = default;
    }

    internal static RunImage? MenuImage(NetNode? net)
    {
        try
        {
            int slot = Slot;
            if (net == null && !WorldSync.EnsureSteamApiForNetworking("resume menu")) return null;
            ulong account = net?.Account ?? LocalId(true);
            bool hosting = net?.IsHost == true;
            if (_menuCache.Slot != slot || _menuCache.Account != account || _menuCache.Hosting != hosting ||
                Now >= _menuCache.Until)
            {
                // A staged guest save from a different, interrupted game
                // must not hide a team this player previously hosted.
                _menuCache = (slot, account, hosting, Now + 5000);
                _menu = (hosting ? RunFiles.Read(RunFiles.PathFor(slot), account, slot) : Latest(account, slot))?.Image;
            }
            return _menu;
        }
        catch (Exception ex) { Report(ex, "menu"); return null; }
    }

    internal static bool Compatible(NetNode host, RunImage image)
    {
        if (!host.IsHost || image.Owner != host.Account || !image.Hosted || Slot != image.Slot) return false;
        var guests = host.GuestList();
        return guests.Count > 0 && guests.Values.All(peer =>
            (peer.Stamp == image.Stamp || peer.Committed == image.Stamp) &&
            image.Party.Any(m => m.Seat > 1 && m.Account == peer.Account && m.Slot == peer.Slot && m.Point != Guid.Empty));
    }

    internal static void CancelAutomatic()
    {
        _automatic = null;
        _atTitle = 0;
    }

    internal static void Rejoin(TitleScreen screen, RunImage image, int port)
    {
        if (LobbySession.NetRef is { IsAlive: true } || SteamConnect.Pending ||
            !LobbySession.CanUseLobbyTitle(screen)) return;
        CancelAutomatic();
        try
        {
            if (image.Hosted || port == 0 && !WorldSync.EnsureSteamApiForNetworking("resume") ||
                image.Owner != LocalId(port == 0) || image.Slot != Slot ||
                port == 0 && !WorldSync.SteamCalls.Run(() => SteamFriends.HasFriend(new CSteamID(image.Host),
                    EFriendFlags.k_EFriendFlagImmediate)))
            {
                LobbySession.ResumeError("请使用上次的 Steam 账号和联机存档，并确认房主仍是你的 Steam 好友。");
                return;
            }
            _direct = image.Stamp;
            LobbySession.StartDirectReturn(screen, image.Host, port);
        }
        catch (Exception ex)
        {
            Log?.Warning(ex, "[Resume] Direct return failed");
            LobbySession.ResumeError("无法连接房主，请确认房主仍在这一局游戏中。");
        }
        finally { _direct = null; }
    }

    internal static void ConnectionLost(NetNode? net)
    {
        if (net is not { IsHost: false } || _active is not { Closed: false } a || a.Net != net) return;
        if (net.HostClosed || a.Leave != null || a.HostClosingUntil > Now || a.Host == 0 || a.Incarnation == Guid.Empty) return;
        SaveOnDisconnect(a);
        _automatic = (a.Host, net.LocalPort, a.Slot, a.Stamp, Now + 35000);
    }

    internal static void OnTitle()
    {
        InvalidateMenu();
        if (_automatic != null) _atTitle = Now + 1000;
    }

    private static void TryAutomatic()
    {
        if (_automatic is not { } pending || _atTitle == 0 || Now < _atTitle) return;
        CancelAutomatic();
        if (Now >= pending.Deadline || Slot != pending.Slot || LobbySession.NetRef != null ||
            LobbySession.GetTitleScreen() is not { } screen) return;
        if (pending.Port == 0 && !WorldSync.EnsureSteamApiForNetworking("automatic return")) return;
        var saved = Latest(LocalId(pending.Port == 0), pending.Slot, pending.Stamp);
        if (saved?.Image.Host == pending.Host &&
            !RunFiles.BlockedLoad(RunFiles.PathFor(pending.Slot), saved.Image.Point, automatic: true))
            Rejoin(screen, saved.Image, pending.Port);
    }
}

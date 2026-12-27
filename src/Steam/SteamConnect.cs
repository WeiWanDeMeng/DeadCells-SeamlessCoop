using System.Globalization;
using Steamworks;

namespace SeamlessCoop;

// Only the in-game Steam user owns the lobby. No independent log-in or worker process.
internal static class SteamConnect
{
    internal enum SteamLobbyVisibility { FriendsOnly }
    internal sealed record HostLobbyResult
    {
        public bool Success { get; init; }
        public ulong LobbyId { get; init; }
        public string PersonaName { get; init; } = "";
        public string Error { get; init; } = "";
    }
    internal sealed record JoinLobbyResult(ulong LobbyId, ulong HostSteamId, string PersonaName, string Error);
    internal sealed record FriendLobbyInfo(ulong LobbyId, ulong FriendSteamId, string PersonaName)
    {
        public ulong HostSteamId => FriendSteamId;
    }

    private const string Marker = "seamless_coop";
    private static readonly string Compatibility = $"{BuildInfo.NetworkBuild}/{BuildInfo.NetworkProtocolVersion}";
    private static CallResult<LobbyCreated_t>? _create;
    private static CallResult<LobbyEnter_t>? _enter;
    private static HostLobbyResult? _created;
    private static Action<string>? _failure;
    private static long _until;
    internal static bool Pending => _failure != null;

    internal static string Persona()
    {
        try
        {
            if (WorldSync.EnsureSteamApiForNetworking("profile"))
                return LobbySession.CleanUsername(SteamFriends.GetPersonaName());
        }
        catch (Exception) { }
        return "Player";
    }

    internal static string BuildLobbyCodeFromLobbyId(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    private static void Begin(Action<string> fail, Action start)
    {
        if (Pending) return;
        _failure = fail;
        _until = Environment.TickCount64 + 16000;
        try
        {
            if (!WorldSync.EnsureSteamApiForNetworking("lobby") || !SteamUser.BLoggedOn() ||
                SteamUtils.GetAppID().m_AppId != 588650)
            {
                Finish(Tr.Of("请先登录 Steam，再通过联机启动器进入游戏。", "Log in to Steam and start the game with PlayCoop.exe.", "Войдите в Steam и запустите игру через PlayCoop.exe."));
                return;
            }
            start();
        }
        catch (Exception ex)
        {
            WorldSync.Instance?.Logger.Warning(ex, "[Seamless] Steam lobby request failed");
            Finish(Tr.Of("Steam 连接失败，请稍后重试。", "Steam connection failed, try again later.", "Нет связи со Steam, попробуйте позже."));
        }
    }

    internal static void Tick()
    {
        if (Pending && Environment.TickCount64 >= _until) Finish(Tr.Of("Steam 请求超时，请重试。", "Steam timed out, please try again.", "Steam не ответил, попробуйте еще раз."));
    }

    private static void Finish(string? error)
    {
        var fail = _failure;
        _failure = null;
        _create?.Dispose();
        _create = null;
        _enter?.Dispose();
        _enter = null;
        if (error != null) fail?.Invoke(error);
    }

    internal static void Host(Action ready, Action<string> fail) => Begin(fail, () =>
    {
        _create = CallResult<LobbyCreated_t>.Create((result, ioError) =>
        {
            MainThreadPump.EnqueueMainThread(() =>
            {
                if (WorldSync.SteamCalls.Blocked) return;
                var id = result.m_ulSteamIDLobby;
                var lobby = new CSteamID(id);
                if (ioError || result.m_eResult != EResult.k_EResultOK || id == 0)
                {
                    Finish(Tr.Of($"创建 Steam 房间失败 ({result.m_eResult})", $"Could not create a Steam lobby ({result.m_eResult})", $"Не удалось создать комнату Steam ({result.m_eResult})"));
                    return;
                }
                if (!SteamMatchmaking.SetLobbyData(lobby, Marker, Compatibility) ||
                    !SteamMatchmaking.SetLobbyJoinable(lobby, true))
                {
                    LeaveLobby(id);
                    Finish(Tr.Of("Steam 房间初始化失败。", "Could not set up the Steam lobby.", "Ошибка настройки комнаты Steam."));
                    return;
                }
                _created = new HostLobbyResult { Success = true, LobbyId = id, PersonaName = Persona() };
                Finish(null);
                ready();
                if (_created != null) LeaveLobby(id);
                _created = null;
            });
        });
        _create.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, CoopParty.Capacity));
    });

    internal static HostLobbyResult? TakeHostLobby() => Interlocked.Exchange(ref _created, null);

    internal static void Join(ulong id, Action<JoinLobbyResult> ready, Action<string> fail) => Begin(fail, () =>
    {
        var lobby = new CSteamID(id);
        if (!lobby.IsLobby()) { Finish(Tr.Of("Steam 房间编号无效。", "Invalid Steam lobby code.", "Неверный номер комнаты Steam.")); return; }
        _enter = CallResult<LobbyEnter_t>.Create((result, ioError) =>
        {
            MainThreadPump.EnqueueMainThread(() =>
            {
                if (WorldSync.SteamCalls.Blocked) return;
                if (ioError || result.m_ulSteamIDLobby != id ||
                    result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                {
                    Finish(Tr.Of("加入失败，请确认好友的房间仍有空位。", "Could not join. Check that the lobby still has room.", "Не удалось войти. Проверьте, есть ли место в комнате."));
                    return;
                }
                var owner = SteamMatchmaking.GetLobbyOwner(lobby);
                if (!owner.IsValid() || owner == SteamUser.GetSteamID() ||
                    SteamMatchmaking.GetLobbyData(lobby, Marker) != Compatibility ||
                    !SteamFriends.HasFriend(owner, EFriendFlags.k_EFriendFlagImmediate))
                {
                    LeaveLobby(id);
                    Finish(Tr.Of("请确认房主是你的 Steam 好友，且联机包版本一致。", "The host must be your Steam friend and use the same mod version.", "Хост должен быть в друзьях Steam, версии мода - одинаковые."));
                    return;
                }
                Finish(null);
                ready(new(id, owner.m_SteamID, Persona(), ""));
            });
        });
        _enter.Set(SteamMatchmaking.JoinLobby(lobby));
    });

    internal static void LockForRun(ulong id)
    {
        if (id == 0) return;
        WorldSync.SteamCalls.Run(() =>
        {
            var lobby = new CSteamID(id);
            SteamMatchmaking.SetLobbyJoinable(lobby, false);
            SteamMatchmaking.SetLobbyData(lobby, Marker, "playing");
            SteamFriends.SetRichPresence("connect", "");
        });
    }

    internal static void LeaveLobby(ulong id)
    {
        if (id != 0) WorldSync.SteamCalls.Run(() => SteamMatchmaking.LeaveLobby(new CSteamID(id)));
    }

    internal static bool AllMembersConnected(ulong id, int players) =>
        id != 0 && WorldSync.SteamCalls.Run(() => SteamMatchmaking.GetNumLobbyMembers(new CSteamID(id)) == players);

    internal static bool IsMember(ulong id, CSteamID peer)
    {
        var lobby = new CSteamID(id);
        var n = SteamMatchmaking.GetNumLobbyMembers(lobby);
        if (n is < 2 or > CoopParty.Capacity || !SteamFriends.HasFriend(peer, EFriendFlags.k_EFriendFlagImmediate)) return false;
        for (int i = 0; i < n; ++i)
            if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == peer) return true;
        return false;
    }

    internal static List<FriendLobbyInfo> GetJoinableFriendLobbies()
    {
        var result = new List<FriendLobbyInfo>();
        if (!WorldSync.EnsureSteamApiForNetworking("friends")) return result;
        const EFriendFlags flags = EFriendFlags.k_EFriendFlagImmediate;
        const string prefix = "+connect_lobby ";
        for (int i = 0, count = SteamFriends.GetFriendCount(flags); i < count; ++i)
        {
            var friend = SteamFriends.GetFriendByIndex(i, flags);
            if (!SteamFriends.GetFriendGamePlayed(friend, out var game) || game.m_gameID.AppID().m_AppId != 588650)
                continue;
            var connect = SteamFriends.GetFriendRichPresence(friend, "connect");
            var id = game.m_steamIDLobby.m_SteamID;
            if (connect?.StartsWith(prefix, StringComparison.Ordinal) == true &&
                ulong.TryParse(connect.AsSpan(prefix.Length), out var announced)) id = announced;
            if (id == 0 || result.Any(x => x.LobbyId == id)) continue;
            var announcedLobby = new CSteamID(id);
            var version = SteamMatchmaking.GetLobbyData(announcedLobby, Marker);
            if (!string.IsNullOrEmpty(version) && version != Compatibility) continue;
            if (SteamMatchmaking.GetNumLobbyMembers(announcedLobby) >= CoopParty.Capacity) continue;
            result.Add(new(id, friend.m_SteamID, LobbySession.CleanUsername(SteamFriends.GetFriendPersonaName(friend))));
        }
        return result;
    }

    internal static bool TryOpenInviteOverlay(ulong id, out string error) =>
        OpenOverlay(() => SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(id)), out error);
    internal static bool TryOpenFriendsOverlay(out string error) =>
        OpenOverlay(() => SteamFriends.ActivateGameOverlay("Friends"), out error);

    private static bool OpenOverlay(Action show, out string error)
    {
        try
        {
            if (!WorldSync.SteamCalls.Blocked && SteamUtils.IsOverlayEnabled()) { show(); error = ""; return true; }
            error = "Steam overlay disabled";
        }
        catch (Exception ex) { error = ex.Message; }
        return false;
    }
}

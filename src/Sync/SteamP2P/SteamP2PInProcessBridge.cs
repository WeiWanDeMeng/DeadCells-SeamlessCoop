using System;
using System.Collections.Concurrent;
using System.Text;
using Steamworks;

namespace SeamlessCoop
{
    internal sealed class SteamP2PInProcessBridge : ISteamP2PBridge
    {
        private const uint SteamMaxPacketSizeBytes = 16u * 1024u * 1024u;
        private const int SteamMinReceiveBufferBytes = 64 * 1024;

        private readonly NetRole _role;
        private readonly ulong _hostSteamId;
        private readonly Callback<P2PSessionRequest_t> _sessionRequestCallback;
        private readonly Callback<P2PSessionConnectFail_t> _sessionFailCallback;
        private readonly ConcurrentQueue<string> _warnings = new();
        private readonly ConcurrentQueue<ulong> _sessionFails = new();
        private readonly ConcurrentDictionary<ulong, byte> _acceptedPeers = new();
        // Steam can deliver the P2P request before it updates the host's lobby roster.
        private readonly ConcurrentDictionary<ulong, long> _awaitingRoster = new();
        private long _nextRosterCheck;
        private byte[] _receiveBuffer = new byte[SteamMinReceiveBufferBytes];
        private int _nextReadChannel;
        private readonly SteamCallGate _session = new(WorldSync.SteamCalls);

        public SteamConnect.HostLobbyResult? HostLobbyResult { get; }
        public ulong LocalSteamId { get; }
        public bool IsRunning => !_session.Blocked;

        private SteamP2PInProcessBridge(
            NetRole role,
            ulong hostSteamId,
            SteamConnect.HostLobbyResult? hostLobbyResult)
        {
            _role = role;
            _hostSteamId = hostSteamId;
            HostLobbyResult = hostLobbyResult;
            LocalSteamId = _session.Run(() => SteamUser.GetSteamID().m_SteamID);
            if (LocalSteamId == 0)
                throw new InvalidOperationException("Steam P2P is unavailable");

            _sessionRequestCallback = Callback<P2PSessionRequest_t>.Create(OnSessionRequest);
            _sessionFailCallback = Callback<P2PSessionConnectFail_t>.Create(OnSessionFail);
        }

        internal static bool TryStartHost(
            out ISteamP2PBridge? bridge,
            out string error)
        {
            bridge = null;
            error = string.Empty;
            if (!WorldSync.EnsureSteamApiForNetworking("in-process P2P host"))
            {
                error = "SteamAPI is unavailable in the game process";
                return false;
            }

            var lobby = SteamConnect.TakeHostLobby();
            if (lobby == null) { error = "No Steam lobby"; return false; }
            try
            {
                bridge = new SteamP2PInProcessBridge(NetRole.Host, 0UL, lobby);
                return true;
            }
            catch (Exception ex)
            {
                if (lobby?.LobbyId > 0UL)
                {
                    try { SteamConnect.LeaveLobby(lobby.LobbyId); } catch { }
                }
                error = ex.Message;
                return false;
            }
        }

        internal static bool TryStartClient(
            CSteamID hostSteamId,
            out ISteamP2PBridge? bridge,
            out string error)
        {
            bridge = null;
            error = string.Empty;
            if (hostSteamId.m_SteamID == 0UL)
            {
                error = "Steam host id is missing";
                return false;
            }
            if (!WorldSync.EnsureSteamApiForNetworking("in-process P2P client"))
            {
                error = "SteamAPI is unavailable in the game process";
                return false;
            }

            try
            {
                bridge = new SteamP2PInProcessBridge(NetRole.Client, hostSteamId.m_SteamID, null);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TrySend(ulong steamId, EP2PSend sendType, int channel, byte[] payload, out string error)
        {
            error = string.Empty;
            if (!IsRunning || steamId == 0UL || payload == null || payload.Length == 0)
            {
                error = "Steam P2P is not available";
                return false;
            }
            if (_role == NetRole.Client && steamId != _hostSteamId)
            {
                error = "Steam client attempted to send to an unexpected peer";
                return false;
            }

            try
            {
                var sent = _session.Run(() =>
                    SteamNetworking.SendP2PPacket(
                        new CSteamID(steamId),
                        payload,
                        (uint)payload.Length,
                        sendType,
                        channel));
                if (!sent)
                    error = $"Steam send failed to {steamId} ({sendType}, ch={channel})";
                return sent;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TryClosePeer(ulong steamId)
        {
            if (!IsRunning || steamId == 0UL)
                return false;
            _acceptedPeers.TryRemove(steamId, out _);
            _awaitingRoster.TryRemove(steamId, out _);
            try
            {
                return _session.Run(() =>
                    SteamNetworking.CloseP2PSessionWithUser(new CSteamID(steamId)));
            }
            catch
            {
                return false;
            }
        }

        public bool TrySetRichPresence(string key, string value, out string error)
        {
            error = string.Empty;
            if (!IsRunning || string.IsNullOrWhiteSpace(key))
                return false;
            try
            {
                var ok = _session.Run(() =>
                    SteamFriends.SetRichPresence(key, value ?? string.Empty));
                if (!ok)
                    error = "Steam rich presence update failed";
                return ok;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TryClearRichPresence(out string error)
        {
            error = string.Empty;
            if (!IsRunning)
                return false;
            try
            {
                return _session.Run(() => { SteamFriends.ClearRichPresence(); return true; });
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TryReadPacket(out SteamPacket packet)
        {
            packet = default;
            if (!IsRunning)
                return false;

            if (!_awaitingRoster.IsEmpty && Environment.TickCount64 >= _nextRosterCheck)
            {
                var now = Environment.TickCount64;
                _nextRosterCheck = now + 150;
                foreach (var (id, deadline) in _awaitingRoster)
                    if (now > deadline || AcceptMember(new CSteamID(id)))
                        _awaitingRoster.TryRemove(id, out _);
            }
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var channel = (_nextReadChannel + attempt) & 1;
                try
                {
                    uint packetSize = 0;
                    var available = _session.Run(() =>
                        SteamNetworking.IsP2PPacketAvailable(out packetSize, channel));
                    if (!available)
                        continue;
                    if (packetSize == 0 || packetSize > SteamMaxPacketSizeBytes || packetSize > int.MaxValue)
                    {
                        _warnings.Enqueue($"Rejected invalid Steam P2P packet size {packetSize} on channel {channel}");
                        continue;
                    }

                    var required = (int)Math.Max(packetSize, SteamMinReceiveBufferBytes);
                    if (_receiveBuffer.Length < required)
                        Array.Resize(ref _receiveBuffer, required);

                    uint bytesRead = 0;
                    CSteamID remote = default;
                    var read = _session.Run(() =>
                        SteamNetworking.ReadP2PPacket(
                            _receiveBuffer,
                            (uint)_receiveBuffer.Length,
                            out bytesRead,
                            out remote,
                            channel));
                    if (!read || bytesRead == 0 || bytesRead > _receiveBuffer.Length)
                        continue;
                    if (_role == NetRole.Client && remote.m_SteamID != _hostSteamId)
                        continue;

                    if (_role == NetRole.Host && !_acceptedPeers.ContainsKey(remote.m_SteamID)) continue;
                    _nextReadChannel = (channel + 1) & 1;
                    packet = new SteamPacket(
                        remote.m_SteamID,
                        channel,
                        Encoding.UTF8.GetString(_receiveBuffer, 0, (int)bytesRead));
                    return true;
                }
                catch (Exception ex)
                {
                    _warnings.Enqueue($"Steam receive error: {ex.Message}");
                }
            }

            _nextReadChannel = (_nextReadChannel + 1) & 1;
            return false;
        }

        public bool TryReadWarning(out string warning) => _warnings.TryDequeue(out warning!);
        public bool TryReadSessionFail(out ulong steamId) => _sessionFails.TryDequeue(out steamId);

        public SteamSendQueue? ReadSendQueue(ulong steamId)
        {
            if (!IsRunning || steamId == 0) return null;
            try
            {
                P2PSessionState_t state = default;
                if (_session.Run(() =>
                    SteamNetworking.GetP2PSessionState(new CSteamID(steamId), out state)))
                    return new(state.m_nBytesQueuedForSend, state.m_nPacketsQueuedForSend, state.m_bUsingRelay != 0);
            }
            catch { } // Telemetry must never stop the heartbeat.
            return null;
        }

        private void OnSessionRequest(P2PSessionRequest_t data)
        {
            if (!IsRunning)
                return;
            var remote = data.m_steamIDRemote;
            if (_role == NetRole.Client && remote.m_SteamID != _hostSteamId)
                return;

            if (!AcceptMember(remote) && _role == NetRole.Host && _awaitingRoster.Count < CoopParty.Capacity - 1)
                _awaitingRoster.TryAdd(remote.m_SteamID, Environment.TickCount64 + 4500);
        }

        private bool AcceptMember(CSteamID remote)
        {
            if (!IsRunning || !remote.IsValid() || remote.m_SteamID == LocalSteamId) return false;
            try
            {
                return _session.Run(() =>
                {
                    // The Steam lobby remains closed for the whole run. A
                    // returning friend can reconnect directly only if their
                    // authenticated Steam ID belongs to the current party.
                    if ((_role == NetRole.Host && !SteamConnect.IsMember(HostLobbyResult!.LobbyId, remote) &&
                         !(LobbySession.NetRef?.CanRejoinSteam(remote.m_SteamID) == true &&
                           SteamFriends.HasFriend(remote, EFriendFlags.k_EFriendFlagImmediate))) ||
                        !SteamNetworking.AcceptP2PSessionWithUser(remote)) return false;
                    _acceptedPeers.TryAdd(remote.m_SteamID, 0);
                    return true;
                });
            }
            catch (Exception ex)
            {
                _warnings.Enqueue($"Steam session accept failed: {ex.Message}");
                return false;
            }
        }

        private void OnSessionFail(P2PSessionConnectFail_t data)
        {
            if (IsRunning && data.m_steamIDRemote.m_SteamID != 0UL)
            {
                _warnings.Enqueue($"P2P session failure reason={(EP2PSessionError)data.m_eP2PSessionError}");
                _sessionFails.Enqueue(data.m_steamIDRemote.m_SteamID);
            }
        }

        public void Dispose()
        {
            // Exclude late receives, sends and session requests. Normal lobby
            // cleanup still uses the process gate while the pipe is alive.
            if (!_session.Stop())
                return;

            if (_role == NetRole.Client && _hostSteamId != 0UL)
            {
                try
                {
                    WorldSync.SteamCalls.Run(() =>
                        SteamNetworking.CloseP2PSessionWithUser(new CSteamID(_hostSteamId)));
                }
                catch { }
            }
            else if (_role == NetRole.Host && HostLobbyResult?.LobbyId > 0UL)
            {
                foreach (var peer in _acceptedPeers.Keys)
                {
                    if (peer == 0UL)
                        continue;
                    try
                    {
                        WorldSync.SteamCalls.Run(() =>
                            SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peer)));
                    }
                    catch { }
                }
                _acceptedPeers.Clear();
                try { SteamConnect.LeaveLobby(HostLobbyResult.LobbyId); } catch { }
            }

            try { _sessionRequestCallback.Dispose(); } catch { }
            try { _sessionFailCallback.Dispose(); } catch { }
        }
    }
}

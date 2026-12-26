using System.Diagnostics;
using System.Globalization;
using System.Text;
using SeamlessCoop;
using Steamworks;
using SeamlessCoop.Network;

public sealed partial class NetNode
{
    internal bool TrySetSteamHostRichPresence(ulong lobbyId)
    {
        if (!_useSteamTransport || _role != NetRole.Host || _steamBridge == null)
            return false;

        var connect = lobbyId == 0UL ? string.Empty : $"+connect_lobby {lobbyId}";
        if (!_steamBridge.TrySetRichPresence("connect", connect, out var error))
        {
            if (!string.IsNullOrWhiteSpace(error))
                _log.Warning("[NetNode] Steam worker set rich presence failed: {Error}", error);
            return false;
        }

        return true;
    }

    internal bool TryClearSteamRichPresence()
    {
        if (!_useSteamTransport || _role != NetRole.Host || _steamBridge == null)
            return false;

        if (!_steamBridge.TryClearRichPresence(out var error))
        {
            if (!string.IsNullOrWhiteSpace(error))
                _log.Warning("[NetNode] Steam worker clear rich presence failed: {Error}", error);
            return false;
        }

        return true;
    }
    private void StartSteamHost()
    {
        _cts = new CancellationTokenSource();
        ISteamP2PBridge? bridge = null;
        var error = string.Empty;
        if (SteamP2PInProcessBridge.TryStartHost(
                out var inProcessBridge,
                out var inProcessError) &&
            inProcessBridge?.HostLobbyResult?.Success == true)
        {
            bridge = inProcessBridge;
        }
        else
        {
            error = string.IsNullOrWhiteSpace(inProcessError)
                ? "In-process Steam P2P host failed"
                : inProcessError;
            try { inProcessBridge?.Dispose(); } catch { }
            _log.Warning("[NetNode] In-process Steam P2P host start failed: {Error}", error);
        }

        if (bridge == null)
        {
            _steamHostStartupResult = new SteamConnect.HostLobbyResult
            {
                Success = false,
                Error = string.IsNullOrWhiteSpace(error)
                    ? "Steam P2P transport failed to start"
                    : error
            };
            try { _cts.Cancel(); } catch { }
            _log.Warning("[NetNode] Steam P2P host failed to start: {Error}", error);
            return;
        }

        _steamBridge = bridge;
        _steamHostStartupResult = bridge.HostLobbyResult;
        _log.Information(
            "[NetNode][Steam] Host started with Steam P2P transport ({Transport}), lobbyId={LobbyId}",
            "Steam",
            bridge.HostLobbyResult?.LobbyId ?? 0UL);
        var token = _cts.Token;
        _steamTransportTask = Task.Run(() => SteamBridgeLoop(token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(token));
    }

    private void StartSteamClient()
    {
        _cts = new CancellationTokenSource();
        ISteamP2PBridge? bridge = null;
        var error = string.Empty;

        if (SteamP2PInProcessBridge.TryStartClient(_steamHostId, out var inProcessBridge, out var inProcessError))
        {
            bridge = inProcessBridge;
        }
        else
        {
            error = string.IsNullOrWhiteSpace(inProcessError)
                ? "In-process Steam P2P client failed"
                : inProcessError;
            try { inProcessBridge?.Dispose(); } catch { }
            _log.Warning("[NetNode] In-process Steam P2P client start failed: {Error}", error);
        }

        if (bridge == null)
        {
            try { _cts.Cancel(); } catch { }
            _log.Warning("[NetNode] Steam P2P client failed to start: {Error}", error);
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed();
            });
            return;
        }

        _steamBridge = bridge;
        _log.Information(
            "[NetNode][Steam] Client started with Steam P2P transport ({Transport})",
            "Steam");
        var token = _cts.Token;
        _steamTransportTask = Task.Run(() => SteamBridgeLoop(token));
        _steamKeepAliveTask = Task.Run(() => SteamKeepAliveLoop(token));
        _ = Task.Run(() => ConnectWithRetrySteamBridgeAsync(token));
    }

    /// <summary>
    /// Sends the transport heartbeat independently of both the receive loop and the game main
    /// thread, so "my peer is loading a level" can never be mistaken for "my peer is gone".
    /// </summary>
    private async Task SteamKeepAliveLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                if (_useSteamTransport)
                    TrySendSteamKeepAlive();
                else
                    TrySendTcpKeepAlive();
                await Task.Delay(SteamKeepAlivePollMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Warning("[NetNode] keep-alive loop stopped: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Application-level heartbeat for the direct IP / LAN / virtual-LAN transport.
    /// </summary>
    /// <remarks>
    /// A lobby that is merely sitting at the menu produces no protocol traffic at all, and neither
    /// does a peer that is loading. Home routers, CGNAT and virtual-LAN adapters (Radmin, Hamachi,
    /// ZeroTier and friends) all expire idle TCP mappings, so a port-forwarded session could be torn
    /// down between "both players ready" and "host presses Start" without either side doing anything
    /// wrong. A periodic PING keeps the path warm and, together with the socket-level keep-alive set
    /// on accept/connect, makes a genuinely dead peer surface as a read failure instead of a silent
    /// stall. PING is already an accepted no-op line on both roles, so this needs no protocol change.
    /// </remarks>
    private void TrySendTcpKeepAlive()
    {
        if (!HasAnyConnection())
            return;

        var now = Stopwatch.GetTimestamp();
        var minTicks = (long)(Stopwatch.Frequency * SteamKeepAliveSeconds);
        if (_lastSteamKeepAliveSentTicks != 0 && now - _lastSteamKeepAliveSentTicks < minTicks)
            return;

        _lastSteamKeepAliveSentTicks = now;
        try
        {
            _ = SendLineSafe("PING\n");
        }
        catch (Exception ex)
        {
            _log.Debug("[NetNode] keep-alive send failed: {Message}", ex.Message);
        }
    }

    private async Task ConnectWithRetrySteamBridgeAsync(CancellationToken ct)
    {
        var maxAttempts = LobbySession.ClientConnectMaxAttempts;
        var attempt = 0;
        var bridge = _steamBridge;

        if (_steamHostId.m_SteamID == 0UL || bridge == null)
        {
            _log.Warning("[NetNode] Steam client host id or bridge is missing");
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed();
            });
            return;
        }

        if (bridge.LocalSteamId != 0UL && bridge.LocalSteamId == _steamHostId.m_SteamID)
        {
            _log.Warning(
                "[NetNode] Steam P2P requires two different Steam accounts. Host and client both use SteamId={SteamId}. " +
                "Use a second Steam account (e.g. family sharing or another PC) to test multiplayer.",
                _steamHostId.m_SteamID);
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectFailed();
            });
            return;
        }

        while (!ct.IsCancellationRequested && attempt < maxAttempts)
        {
            attempt++;
            MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-attempt", () =>
            {
                if (IsCurrentNetworkSession())
                    LobbySession.NotifyClientConnectAttempt(attempt);
            });
            _log.Information("[NetNode] Steam client connecting to hostSteamId={HostSteamId}", _steamHostId.m_SteamID);

            var helloBytes = Encoding.UTF8.GetBytes(BuildHelloLine());
            if (!bridge.TrySend(_steamHostId.m_SteamID, EP2PSend.k_EP2PSendReliable, SteamP2PChannelClientToHost, helloBytes, out var sendError))
            {
                _log.Warning("[NetNode] Steam HELLO send failed: {Error}", sendError);
            }

            var connected = false;
            var startedAt = DateTime.UtcNow;
            while (!ct.IsCancellationRequested && DateTime.UtcNow - startedAt < TimeSpan.FromSeconds(6))
            {
                lock (_sync)
                {
                    connected = _hasRemote && ID > 0;
                }
                if (connected)
                    break;

                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            if (connected)
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-connected", () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    LobbySession.SetRole(_role);
                    LobbySession.NotifyRemoteConnected(_role);
                });
                return;
            }

            _log.Warning(
                "[NetNode] Steam client attempt {Attempt}/{Max}: no WELCOME/ID received within 6s",
                attempt,
                maxAttempts);

            if (attempt >= maxAttempts)
            {
                _log.Warning(
                    "[NetNode] Steam client connection failed: no WELCOME/ID received within 6s after HELLO (attempt {Attempt}/{Max})",
                    attempt,
                    maxAttempts);
                MainThreadPump.EnqueueMainThreadCoalesced("net:client-connect-failed", () =>
                {
                    if (IsCurrentNetworkSession())
                        LobbySession.NotifyClientConnectFailed();
                });
                break;
            }

            await Task.Delay(1500, ct).ConfigureAwait(false);
        }
    }

    private async Task SteamBridgeLoop(CancellationToken ct)
    {
        // The loop body awaits the main-thread channel and Task.Delay, both of which throw on
        // cancellation, and HandleLine dispatch can surface a malformed-packet exception. Letting
        // any of those escape turns this into a faulted, unobserved Task - noise during normal play
        // and one more background fault racing the runtime during shutdown.
        try
        {
            await SteamBridgeLoopCore(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warning("[NetNode][Steam] transport loop stopped: {Message}", ex.Message);
        }
    }

    private async Task SteamBridgeLoopCore(CancellationToken ct)
    {
        var bridge = _steamBridge;
        if (bridge == null)
            return;

        _lastSteamPacketReceivedTicks = Stopwatch.GetTimestamp();
        var expectedChannel = _role == NetRole.Host ? SteamP2PChannelClientToHost : SteamP2PChannelHostToClient;
        var drained = new List<(string Payload, int SenderId, SteamClientConnection? Connection)>();
        var nextHostSweep = 0L;

        while (!ct.IsCancellationRequested && !_disposed)
        {
            var hasPacket = false;

            // Drain everything Steam currently holds BEFORE any main-thread hand-off. Reading and
            // dispatching in the same step meant a busy game thread also stopped us from emptying
            // Steam's receive queue, so liveness bookkeeping went stale even though the peer was
            // transmitting normally.
            drained.Clear();
            while (!ct.IsCancellationRequested && bridge.TryReadPacket(out var packet))
            {
                if (packet.Channel != expectedChannel)
                    continue;

                if (_role == NetRole.Client)
                {
                    if (_steamHostId.m_SteamID != 0UL && packet.RemoteSteamId != _steamHostId.m_SteamID)
                        continue;
                    Interlocked.Exchange(ref _lastSteamPacketReceivedTicks, Stopwatch.GetTimestamp());
                    drained.Add((packet.Payload, 1, null));
                }
                else
                {
                    var remoteSteamId = new CSteamID(packet.RemoteSteamId);
                    if (!TryGetOrRegisterSteamClient(remoteSteamId, packet.Payload, out var connection) || connection == null)
                        continue;
                    connection.MarkPacketReceived();
                    drained.Add((packet.Payload, connection.AssignedId, connection));
                }
                hasPacket = true;
            }

            if (IsHost && Environment.TickCount64 >= nextHostSweep)
            {
                nextHostSweep = Environment.TickCount64 + 1000;
                CheckSteamGuestTimeouts();
            }

            for (var i = 0; !ct.IsCancellationRequested && i < drained.Count; i++)
            {
                var entry = drained[i];
                await ProcessIncomingSteamPayloadAsync(entry.Payload, entry.SenderId, entry.Connection, ct)
                    .ConfigureAwait(false);
            }

            while (bridge.TryReadWarning(out var warning))
            {
                _log.Warning("[NetNode][Steam] P2P worker: {Warning}", warning);
            }

            while (bridge.TryReadSessionFail(out var failedSteamId))
            {
                hasPacket = true;
                var failureTicks = Stopwatch.GetTimestamp();
                _log.Warning(
                    "[NetNode][Steam] P2P session failure callback: remote={RemoteId}; granting recovery grace before disconnect",
                    failedSteamId);
                if (_role == NetRole.Client && failedSteamId == _steamHostId.m_SteamID)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested || !IsCurrentNetworkSession())
                                return;

                            // Steam can emit a transient connect-fail callback while its P2P path
                            // is renegotiating. If any host packet arrived after the callback, the
                            // session recovered and must not be torn down.
                            if (Interlocked.Read(ref _lastSteamPacketReceivedTicks) > failureTicks)
                            {
                                _log.Information("[NetNode][Steam] P2P session recovered during grace: remote={RemoteId}", failedSteamId);
                                return;
                            }

                            MainThreadPump.EnqueueMainThreadCoalesced("net:cleanup-client", () =>
                            {
                                if (IsCurrentNetworkSession() && Interlocked.Read(ref _lastSteamPacketReceivedTicks) <= failureTicks)
                                    CleanupClient();
                            });
                        }
                        catch (OperationCanceledException) { }
                    }, ct);
                    continue;
                }
                if (_role == NetRole.Host)
                {
                    SteamClientConnection? connection = null;
                    lock (_clientsLock)
                    {
                        if (_steamClientIdsBySteam.TryGetValue(failedSteamId, out var assignedId) &&
                            _steamClients.TryGetValue(assignedId, out var conn))
                        {
                            connection = conn;
                        }
                    }
                    if (connection != null)
                    {
                        var connToCleanup = connection;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                                if (ct.IsCancellationRequested || !IsCurrentNetworkSession())
                                    return;

                                if (connToCleanup.LastPacketReceivedTicks > failureTicks)
                                {
                                    _log.Information(
                                        "[NetNode][Steam] Client P2P session recovered during grace: remote={RemoteId} assignedId={AssignedId}",
                                        failedSteamId,
                                        connToCleanup.AssignedId);
                                    return;
                                }

                                MainThreadPump.EnqueueMainThreadCoalesced(
                                    string.Create(System.Globalization.CultureInfo.InvariantCulture, $"net:cleanup-host-client:{connToCleanup.AssignedId}"),
                                    () =>
                                    {
                                        if (IsCurrentNetworkSession() && connToCleanup.LastPacketReceivedTicks <= failureTicks)
                                            CleanupHostSteamClient(connToCleanup);
                                    });
                            }
                            catch (OperationCanceledException) { }
                        }, ct);
                    }
                }
            }

            // Keep-alive is owned by SteamKeepAliveLoop; sending it from here as well would make
            // heartbeat delivery depend on this loop's main-thread hand-off again.

            if (_role == NetRole.Client && !hasPacket && _hasRemote)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsed = (double)(now - _lastSteamPacketReceivedTicks) / Stopwatch.Frequency;
                // A non-empty dispatch backlog means the host IS talking to us and only our own
                // game thread is behind. Dropping the session there turned a slow local load into
                // a false disconnect.
                var localBacklog = Volatile.Read(ref _steamMainThreadDispatchBacklog);
                // Hard ceiling so a leaked backlog entry (queue drained by a session reset without
                // running the action) can never suppress disconnect detection indefinitely.
                var backlogGraceExpired = elapsed >= SteamReceiveTimeoutSeconds * 3.0;
                if (elapsed >= SteamReceiveTimeoutSeconds && (localBacklog == 0 || backlogGraceExpired))
                {
                    _log.Warning(
                        "[NetNode][Steam] client receive timeout after {Elapsed:F1}s (limit {Limit:F1}s) - closing session",
                        elapsed,
                        SteamReceiveTimeoutSeconds);
                    MainThreadPump.EnqueueMainThreadCoalesced("net:cleanup-client", () =>
                    {
                        if (IsCurrentNetworkSession())
                            CleanupClient();
                    });
                    return;
                }
            }

            if (!hasPacket)
                await Task.Delay(8, ct).ConfigureAwait(false);
        }
    }

    internal static bool HasSteamGuestTimedOut(long last, long now, bool connected, int backlog)
    {
        var limit = connected ? SteamReceiveTimeoutSeconds : HandshakeTimeoutSeconds;
        var elapsed = Stopwatch.GetElapsedTime(last, now).TotalSeconds;
        return elapsed >= limit && (backlog == 0 || elapsed >= SteamReceiveTimeoutSeconds * 3);
    }

    private void CheckSteamGuestTimeouts()
    {
        var now = Stopwatch.GetTimestamp();
        lock (_clientsLock)
        {
            foreach (var client in _steamClients.Values)
            {
                var last = client.LastPacketReceivedTicks;
                if (!HasSteamGuestTimedOut(last, now, client.HandshakeComplete,
                        Volatile.Read(ref _steamMainThreadDispatchBacklog))) continue;
                // The main thread may be loading. Recheck the actual connection and
                // timestamp before freeing its seat or notifying the rest of the party.
                MainThreadPump.EnqueueMainThreadCoalesced($"net:cleanup-host-client:{client.AssignedId}", () =>
                {
                    if (client.LastPacketReceivedTicks != last || !IsCurrentSteamClientConnection(client)) return;
                    _log.Warning("[NetNode][Steam] Guest timed out, seat={Seat}", client.AssignedId);
                    CleanupHostSteamClient(client);
                });
            }
        }
    }

    private void TrySendSteamKeepAlive()
    {
        var bridge = _steamBridge;
        if (bridge == null)
            return;

        var now = Stopwatch.GetTimestamp();
        var minTicks = (long)(Stopwatch.Frequency * SteamKeepAliveSeconds);
        if (_lastSteamKeepAliveSentTicks != 0 && now - _lastSteamKeepAliveSentTicks < minTicks)
            return;

        if (_role == NetRole.Client)
        {
            bool connected;
            lock (_sync)
                connected = _hasRemote && ID > 0;

            if (!connected || _steamHostId.m_SteamID == 0UL)
                return;

            _lastSteamKeepAliveSentTicks = now;
            ProbeSteamLink(bridge, _hostLink, _steamHostId.m_SteamID, 1);
            return;
        }

        List<SteamClientConnection> clients;
        lock (_clientsLock)
        {
            if (_steamClients.Count == 0)
                return;

            clients = new List<SteamClientConnection>(_steamClients.Values);
        }

        _lastSteamKeepAliveSentTicks = now;
        foreach (var client in clients)
        {
            if (client.HandshakeComplete && !client.Closed)
                ProbeSteamLink(bridge, client.Link, client.SteamId.m_SteamID, client.AssignedId);
            else if (!client.Closed)
                bridge.TrySend(client.SteamId.m_SteamID, EP2PSend.k_EP2PSendReliable,
                    SteamP2PChannelHostToClient, "PING\n"u8.ToArray(), out _);
        }
    }

    private void ProbeSteamLink(ISteamP2PBridge bridge, SteamLinkProbe link, ulong remote, int seat)
    {
        var queue = bridge.ReadSendQueue(remote);
        long stamp = Stopwatch.GetTimestamp();
        var sample = link.Begin(stamp);
        var channel = GetSteamOutgoingChannel();
        if (!bridge.TrySend(remote, EP2PSend.k_EP2PSendReliable, channel, SteamLinkProbe.Packet(stamp, true, false), out _))
            NetTrafficDiagnostics.RecordSendError();
        if (!bridge.TrySend(remote, EP2PSend.k_EP2PSendUnreliable, channel, SteamLinkProbe.Packet(stamp, false, false), out _))
            NetTrafficDiagnostics.RecordSendError();
        if (!sample.HasPrevious) return;
        // Null RTT means no echo by the next sample. It is not a packet-loss percentage.
        _log.Information("[NetLink] seat={Seat} reliableRttMs={R:F1} datagramRttMs={U:F1} queuedBytes={Bytes} queuedPackets={Packets} relay={Relay} dispatchBacklog={Backlog}",
            seat, sample.ReliableMs, sample.DatagramMs, queue?.Bytes, queue?.Packets, queue?.Relayed,
            Volatile.Read(ref _steamMainThreadDispatchBacklog));
    }

    private bool TryGetOrRegisterSteamClient(CSteamID remoteSteamId, string payload, out SteamClientConnection? connection)
    {
        connection = null;
        if (!IsCurrentNetworkSession())
            return false;
        var steamKey = remoteSteamId.m_SteamID;

        int existingId;
        lock (_clientsLock)
        {
            if (_steamClientIdsBySteam.TryGetValue(steamKey, out existingId) &&
                _steamClients.TryGetValue(existingId, out var existingConnection))
            {
                if (payload.StartsWith("HELLO|", StringComparison.Ordinal) &&
                    !AcceptSteamGreeting(payload, steamKey, ref existingConnection)) return false;
                connection = existingConnection;
                return true;
            }
        }

        // Delayed movement or a heartbeat after BYE must never reclaim a seat.
        if (!payload.StartsWith("HELLO|", StringComparison.Ordinal) || steamKey == 0)
            return false;

        if (!ReservePeer(payload, steamKey, out var assignedId))
        {
            _log.Information("[NetNode] Rejected Steam greeting (version, roster or capacity)");
            return false;
        }

        if (_steamBridge != null && _steamBridge.LocalSteamId != 0UL && _steamBridge.LocalSteamId == steamKey)
        {
            _log.Warning(
                "[NetNode] Steam P2P requires two different Steam accounts. Client SteamId={SteamId} matches host. " +
                "Connection will not work correctly. Use a second Steam account to join.",
                steamKey);
        }

        var newConnection = new SteamClientConnection(remoteSteamId, assignedId);
        lock (_clientsLock)
        {
            _steamClients[assignedId] = newConnection;
            _steamClientIdsBySteam[steamKey] = assignedId;
            _connectedClientCount = CountCompletedHostClientsLocked();
        }

        connection = newConnection;
        _log.Information("[NetNode] Steam client registered: SteamId={SteamId} assignedId={AssignedId}", steamKey, assignedId);
        return true;
    }

    private bool IsCurrentSteamClientConnection(SteamClientConnection connection)
    {
        if (!IsCurrentNetworkSession())
            return false;
        lock (_clientsLock)
        {
            return _steamClients.TryGetValue(connection.AssignedId, out var current) &&
                   ReferenceEquals(current, connection);
        }
    }

    private async Task SendInitialStateToSteamClient(SteamClientConnection connection)
    {
        if (!IsCurrentSteamClientConnection(connection) ||
            !connection.TryReserveInitialStateSend(TimeSpan.FromMilliseconds(750)))
            return;

        await SendSteamHandshakeToSteamClient(connection).ConfigureAwait(false);
        if (!IsCurrentSteamClientConnection(connection))
            return;

        int? cachedBossRune;
        int? cachedSeed;
        int? cachedRunSeedSequence;
        string? cachedLaunchKind;
        string? cachedRunCommitPayload;
        string? cachedRunExecutePayload;
        string? cachedRunReadyPayload;
        int? cachedSerializerSeq;
        int? cachedSerializerUid;
        string? cachedLevelDescPayload;
        List<string> cachedLevelSeedPayloads;
        List<string> cachedLevelGraphPayloads;
        string? cachedGeneratePayload;
        string? cachedCustomGameDataPayload;
        string? cachedRuneProgressPayload;
        string? cachedHeroSkin;
        string? cachedHeroHeadSkin;
        string? cachedCoopId;
        bool cachedHasContinueSave;
        lock (_hostCacheSync)
        {
            cachedBossRune = _cachedHostBossRune;
            cachedSeed = _cachedHostSeed;
            cachedRunSeedSequence = _cachedHostRunSeedSequence;
            cachedLaunchKind = _cachedHostLaunchKind;
            cachedRunCommitPayload = _cachedHostRunCommitPayload;
            cachedRunExecutePayload = _cachedHostRunExecutePayload;
            cachedRunReadyPayload = _cachedHostRunReadyPayload;
            cachedSerializerSeq = _cachedHostSerializerSeq;
            cachedSerializerUid = _cachedHostSerializerUid;
            cachedLevelDescPayload = _cachedHostLevelDescPayload;
            // See the TCP replay: every generated level, not just the newest.
            cachedLevelSeedPayloads = new List<string>(_cachedHostLevelSeedsByLevelId.Values);
            cachedLevelGraphPayloads = new List<string>(_cachedHostLevelGraphsByLevelId.Values);
            cachedGeneratePayload = _cachedHostGeneratePayload;
            cachedCustomGameDataPayload = _cachedHostCustomGameDataPayload;
            cachedRuneProgressPayload = _cachedHostRuneProgressPayload;
            cachedHeroSkin = _cachedHostHeroSkin;
            cachedHeroHeadSkin = _cachedHostHeroHeadSkin;
            cachedCoopId = _cachedHostCoopId;
            cachedHasContinueSave = _cachedHostHasContinueSave;
        }

        if (LockedForRun)
        {
            // A reconnect loads its own checkpoint. A cached EXEC would start
            // the original PrisonStart launch while recovery is negotiating.
            cachedGeneratePayload = cachedRunCommitPayload = cachedRunExecutePayload = cachedRunReadyPayload = null;
            cachedSeed = cachedSerializerSeq = null;
            cachedLevelSeedPayloads.Clear();
            cachedLevelGraphPayloads.Clear();
        }
        if (cachedSerializerSeq.HasValue && cachedSerializerUid.HasValue)
            await SendLineToSteamClientSafe(connection, $"HXSYNC|{cachedSerializerSeq.Value}|{cachedSerializerUid.Value}\n").ConfigureAwait(false);
        if (cachedBossRune.HasValue)
            await SendLineToSteamClientSafe(connection, $"BOSSRUNE|{cachedBossRune.Value}\n").ConfigureAwait(false);
        if (cachedCoopId != null)
            await SendLineToSteamClientSafe(connection, BuildCoopStateLine(1, cachedCoopId, cachedHasContinueSave)).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedCustomGameDataPayload))
            await SendLineToSteamClientSafe(connection, $"CGDATA|{cachedCustomGameDataPayload}\n").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedRuneProgressPayload))
            await SendLineToSteamClientSafe(connection, $"RUNEPROG|{cachedRuneProgressPayload}\n").ConfigureAwait(false);
        // See the TCP replay: GEN is a launch prerequisite and must arrive before RUNCOMMIT.
        if (!string.IsNullOrWhiteSpace(cachedGeneratePayload))
            await SendLineToSteamClientSafe(connection, $"GEN|{cachedGeneratePayload}\n").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedRunCommitPayload))
            await SendLineToSteamClientSafe(connection, $"{RunLaunchWireCodec.CommitTag}|{cachedRunCommitPayload}\n").ConfigureAwait(false);
        if (cachedSeed.HasValue && cachedRunSeedSequence.HasValue)
            await SendLineToSteamClientSafe(
                connection,
                $"SEED|{cachedRunSeedSequence.Value}|{cachedSeed.Value}|{cachedLaunchKind ?? string.Empty}\n").ConfigureAwait(false);
        // For late join, replay current-level authority before RUNEXEC. Steam reliable packets are
        // ordered on this channel, so this guarantees LSEED/LGRAPH are already on the wire ahead
        // of the auto-start trigger instead of racing a faster client into local generation.
        if (cachedLevelDescPayload != null)
            await SendLineToSteamClientSafe(connection, $"LDESC|{cachedLevelDescPayload}\n").ConfigureAwait(false);
        for (var i = 0; i < cachedLevelSeedPayloads.Count; i++)
            await SendLineToSteamClientSafe(connection, $"LSEED|{cachedLevelSeedPayloads[i]}\n").ConfigureAwait(false);
        for (var i = 0; i < cachedLevelGraphPayloads.Count; i++)
            await SendLineToSteamClientSafe(connection, $"LGRAPH|{cachedLevelGraphPayloads[i]}\n").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedRunExecutePayload))
            await SendLineToSteamClientSafe(connection, $"{RunLaunchWireCodec.ExecuteTag}|{cachedRunExecutePayload}\n").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedHeroSkin))
            await SendLineToSteamClientSafe(connection, BuildTaggedLine("SKIN", 1, cachedHeroSkin)).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedHeroHeadSkin))
            await SendLineToSteamClientSafe(connection, BuildTaggedLine("HEAD", 1, cachedHeroHeadSkin)).ConfigureAwait(false);
        await SendKnownUsersToSteamClientSafe(connection).ConfigureAwait(false);
        if (_role == NetRole.Host && TryBuildLocalHpLine(out var localHpLine))
            await SendLineToSteamClientSafe(connection, localHpLine).ConfigureAwait(false);
        if (EnemyHealth is { Revision: > 0 } health)
            await SendLineToSteamClientSafe(connection, $"HPMULT|{health.Payload}\n").ConfigureAwait(false);
        if (Assist.Revision > 0)
            await SendLineToSteamClientSafe(connection, AssistLine + "\n").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cachedRunReadyPayload))
            await SendLineToSteamClientSafe(connection, $"{RunLaunchWireCodec.ReadyTag}|{cachedRunReadyPayload}\n").ConfigureAwait(false);
    }

    private async Task SendSteamHandshakeToSteamClient(SteamClientConnection connection)
    {
        await SendLineToSteamClientSafe(connection, BuildWelcomeLine()).ConfigureAwait(false);
        await SendLineToSteamClientSafe(connection, $"ID|{connection.AssignedId}\n").ConfigureAwait(false);
    }

    private async Task ProcessIncomingSteamPayloadAsync(
        string payload,
        int senderId,
        SteamClientConnection? senderConnection,
        CancellationToken cancellationToken)
    {
        if (IsSupersededNetworkSession() || string.IsNullOrEmpty(payload))
            return;
        if (senderConnection != null && !IsCurrentSteamClientConnection(senderConnection))
            return;
        if (payload.Length > MaxProtocolLineChars)
        {
            _log.Warning("[NetNode] Ignored oversized Steam protocol payload ({Length} chars)", payload.Length);
            return;
        }

        NetTrafficDiagnostics.RecordReceivedBytes(Encoding.UTF8.GetByteCount(payload));
        var lines = payload.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
                continue;

            var lineCopy = line;
            if (TryHandleFastPathLine(lineCopy, senderId))
                continue;
            if ((senderConnection == null || senderConnection.HandshakeComplete) &&
                (senderConnection?.Link ?? _hostLink).Handle(lineCopy, Stopwatch.GetTimestamp(), out var reply, out var mode))
            {
                if (reply != null && _steamBridge is { } live &&
                    !live.TrySend(senderConnection?.SteamId.m_SteamID ?? _steamHostId.m_SteamID,
                        mode, GetSteamOutgoingChannel(), reply, out _))
                    NetTrafficDiagnostics.RecordSendError();
                continue;
            }
            if (ID > 0 && (senderConnection == null || senderConnection.HandshakeComplete) &&
                TryHandlePlayerFrame(lineCopy, senderId, senderConnection, out var relay))
            {
                if (relay != null && senderConnection != null)
                    ForwardLineToOtherSteamClients(senderConnection, relay);
                continue;
            }

            Interlocked.Increment(ref _steamMainThreadDispatchBacklog);
            var queuedAt = Stopwatch.GetTimestamp();
            var accepted = false;
            try
            {
                await MainThreadPump.EnqueueNetworkMainThreadAsync(() =>
                {
                    try
                    {
                        NetTrafficDiagnostics.RecordDispatchDelay(queuedAt);
                        if (!IsCurrentNetworkSession() ||
                            (senderConnection != null && !IsCurrentSteamClientConnection(senderConnection)))
                            return;

                        try
                        {
                            if (!HandleLine(lineCopy, senderId, out var forwardLine))
                            {
                                if (_role == NetRole.Host && senderConnection != null)
                                    CleanupHostSteamClient(senderConnection);
                                else
                                    CleanupClient();
                                return;
                            }

                            if (_role == NetRole.Host && senderConnection != null && forwardLine != null)
                                ForwardLineToOtherSteamClients(senderConnection, forwardLine);
                        }
                        catch (Exception ex)
                        {
                            _log.Warning("[NetNode][Steam] HandleLine(main-thread) failed: {msg}", ex.Message);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _steamMainThreadDispatchBacklog);
                    }
                }, cancellationToken).ConfigureAwait(false);
                accepted = true;
            }
            finally
            {
                // The queue write itself can fail or be cancelled; the action then never runs and
                // must not leave a phantom backlog entry that suppresses the receive timeout forever.
                if (!accepted)
                    Interlocked.Decrement(ref _steamMainThreadDispatchBacklog);
            }
        }
    }
    private void ForwardLineToOtherSteamClients(SteamClientConnection sender, string line)
    {
        // Encode once for the entire party, rather than once per guest.
        if (!sender.Closed && _steamBridge != null)
            _ = BroadcastLineSafe(line, excludeSteamSeat: sender.AssignedId);
    }

    private void CleanupHostSteamClient(SteamClientConnection sender)
    {
        if (!IsCurrentNetworkSession())
            return;

        var wasConnected = sender.HandshakeComplete;
        bool hasClients;
        lock (_clientsLock)
        {
            if (!_steamClients.TryGetValue(sender.AssignedId, out var current) || !ReferenceEquals(current, sender))
                return;
            _steamClients.Remove(sender.AssignedId);
            if (_guests.Remove(sender.AssignedId, out var previous)) _oldConnections.Add(previous.Connection);
            FinishReturn(sender.AssignedId);
            _steamClientIdsBySteam.Remove(sender.SteamId.m_SteamID);
            _connectedClientCount = CountCompletedHostClientsLocked();
            hasClients = _connectedClientCount > 0;
        }

        _steamBridge?.TryClosePeer(sender.SteamId.m_SteamID);
        sender.Dispose();

        lock (_sync)
        {
            RemovePendingPeerStateLocked(sender.AssignedId);
            _hasRemote = hasClients;
        }

        if (wasConnected && hasClients)
            SendRaw($"SCLEFT|{sender.AssignedId}");
        lock (_usedClientIds) _usedClientIds.Remove(sender.AssignedId);

        if (wasConnected)
        {
            if (!hasClients)
            {
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-disconnected", () =>
                {
                    if (IsCurrentNetworkSession())
                        LobbySession.NotifyRemoteDisconnected(_role);
                });
            }
            else
            {
                RefreshRemainingParty();
            }
        }
    }
}

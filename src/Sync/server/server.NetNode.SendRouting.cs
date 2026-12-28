using System.Net.Sockets;
using Steamworks;
using SeamlessCoop.Network;

public sealed partial class NetNode
{
    private void CloseClientConnection()
    {
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }

    private static bool IsReplaceableFrame(string line)
    {
        // HP, animation transitions and visibility changes need reliable ordering.
        // A lost final update (especially leaving a mob's range) can persist indefinitely.
        return IsPositionLine(line) || line.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
               line.StartsWith("SCPET|", StringComparison.Ordinal);
    }

    private static bool IsPositionLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var separatorIndex = line.IndexOf('|');
        if (separatorIndex <= 0)
            return false;

        for (var i = 0; i < separatorIndex; i++)
        {
            if (!char.IsDigit(line[i]))
                return false;
        }

        return true;
    }

    internal static EP2PSend ResolveSteamSendType(string line)
    {
        return (IsReplaceableFrame(line) || line.StartsWith("EXITFAST|", StringComparison.Ordinal)) &&
               System.Text.Encoding.UTF8.GetByteCount(line) <= ProtocolWire.SteamDatagramLimit
            ? EP2PSend.k_EP2PSendUnreliable
            : EP2PSend.k_EP2PSendReliable;
    }

    private int GetSteamOutgoingChannel()
    {
        return _role == NetRole.Host
            ? SteamP2PChannelHostToClient
            : SteamP2PChannelClientToHost;
    }

    private bool HasAnyConnection()
    {
        if (_role == NetRole.Host)
        {
            lock (_clientsLock)
            {
                return _useSteamTransport ? _steamClients.Count > 0 : _clients.Count > 0;
            }
        }
        if (_useSteamTransport)
        {
            lock (_sync) return _hasRemote;
        }

        return _stream != null && _client != null && _client.Connected;
    }

    /// <summary>Sends a pre-encoded mob protocol line. Line must start with MOB.</summary>
    public Task SendMobWireLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return Task.CompletedTask;

        if (!line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        if (_role != NetRole.Host && _role != NetRole.Client)
            return Task.CompletedTask;

        if (!HasAnyConnection())
            return Task.CompletedTask;

        return SendLineSafe(line);
    }

    private Task SendLineSafe(string line)
    {
        var transport = ReadTransportSnapshot();
        if (!transport.HasConnection)
            return Task.CompletedTask;

        if (IsReplaceableFrame(line) && !_realtimePacketBudget.TryConsume(System.Text.Encoding.UTF8.GetByteCount(line)))
        {
            NetTrafficDiagnostics.RecordBudgetDrop();
            return Task.CompletedTask;
        }

        NetTrafficDiagnostics.TryFlush(_log, _role.ToString());

        if (transport.Kind == NetTransportKind.Steam && transport.Role == NetRole.Host &&
            line.StartsWith("MOBMOVE|", StringComparison.Ordinal) && line.EndsWith('\n') &&
            System.Text.Encoding.UTF8.GetByteCount(line) > ProtocolWire.SteamDatagramLimit)
        {
            foreach (var part in ProtocolWire.SplitMobMoves(line))
                _ = BroadcastLineSafe(part);
            return Task.CompletedTask;
        }

        if (transport.Role == NetRole.Host)
            return BroadcastLineSafe(line);

        if (transport.Kind == SeamlessCoop.Network.NetTransportKind.Steam && _steamBridge != null)
            return SendLineToSteamBridgeSafe(_steamHostId.m_SteamID, line, ResolveSteamSendType(line), GetSteamOutgoingChannel());

        return SendLineToStreamSafe(_stream, _sendLock, line);
    }

    private async Task BroadcastLineSafe(string line, int excludeSteamSeat = 0)
    {
        if (_useSteamTransport)
        {
            var bridge = _steamBridge;
            if (bridge == null) return;
            List<SteamClientConnection> steamSnapshot;
            lock (_clientsLock)
            {
                steamSnapshot = new List<SteamClientConnection>(_steamClients.Count);
                foreach (var c in _steamClients.Values)
                    if (c.AssignedId != excludeSteamSeat)
                        steamSnapshot.Add(c);
            }
            if (steamSnapshot.Count == 0) return;
            var sendType = ResolveSteamSendType(line);
            var channel = SteamP2PChannelHostToClient;
            var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
            if (!encoded.Success)
            {
                _log.Warning("[NetNode] Rejected Steam broadcast: {Error}", encoded.Error);
                return;
            }
            var bytes = encoded.Bytes;
            foreach (var client in steamSnapshot)
            {
                if (client.Closed) continue;
                if (!bridge.TrySend(client.SteamId.m_SteamID, sendType, channel, bytes, out var error))
                {
                    NetTrafficDiagnostics.RecordSendError();
                    _log.Warning("[NetNode] Steam broadcast failed ({Type}, {Bytes} bytes): {Error}", sendType, bytes.Length, error);
                }
                else NetTrafficDiagnostics.RecordSent(bytes.Length, line);
            }
            return;
        }

        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
                snapshot.Add(c);
        }
        if (snapshot.Count == 0) return;
        var tasks = new Task[snapshot.Count];
        for (var i = 0; i < snapshot.Count; i++)
            tasks[i] = SendLineToClientSafe(snapshot[i], line);
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task SendKnownUsersToSteamClientSafe(SteamClientConnection connection)
    {
        List<RemotePlayerState> snapshot;
        lock (_sync)
        {
            if (_remotes.Count == 0)
                return;
            snapshot = new List<RemotePlayerState>(_remotes.Values);
        }

        foreach (var state in snapshot)
        {
            if (state.Id == connection.AssignedId) continue;
            var username = state.Username;
            if (string.IsNullOrWhiteSpace(username))
                continue;
            var line = BuildTaggedLine("USER", state.Id, username);
            await SendLineToSteamClientSafe(connection, line).ConfigureAwait(false);
            await SendLineToSteamClientSafe(connection, BuildReadyLine(state.Id, state.Ready)).ConfigureAwait(false);
            await SendLineToSteamClientSafe(connection, BuildCoopStateLine(state.Id, state.CoopId, state.HasContinueSave)).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(state.Skin))
            {
                var skinLine = BuildTaggedLine("SKIN", state.Id, state.Skin);
                await SendLineToSteamClientSafe(connection, skinLine).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(state.Head))
            {
                var headLine = BuildTaggedLine("HEAD", state.Id, state.Head);
                await SendLineToSteamClientSafe(connection, headLine).ConfigureAwait(false);
            }
        }
    }

    private async Task SendLineToStreamSafe(NetworkStream? stream, SemaphoreSlim? sendLock, string line)
    {
        if (stream == null || sendLock == null || _disposed || string.IsNullOrEmpty(line))
            return;

        var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected TCP protocol line: {Error}", encoded.Error);
            return;
        }
        var bytes = encoded.Bytes;

        var realtime = IsReplaceableFrame(line) || line.StartsWith("PING", StringComparison.Ordinal);
        var token = _cts?.Token ?? CancellationToken.None;
        var locked = false;
        try
        {
            // Movement packets become obsolete immediately. If a previous TCP
            // write is still in flight, drop only those stale visual packets instead of creating an
            // unbounded chain of Tasks waiting on the send semaphore. Full mob snapshots, HP,
            // control, death and hit lines remain reliable and ordered.
            if (realtime)
            {
                locked = await sendLock.WaitAsync(0).ConfigureAwait(false);
                if (!locked)
                    return;
            }
            else
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                locked = true;
            }

            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            NetTrafficDiagnostics.RecordSent(bytes.Length, line);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            NetTrafficDiagnostics.RecordSendError();
            _log.Warning("[NetNode] send error: {msg}", ex.Message);
        }
        finally
        {
            if (locked)
            {
                try { sendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private Task SendLineToSteamClientSafe(SteamClientConnection client, string line, EP2PSend? sendType = null)
    {
        var bridge = _steamBridge;
        if (bridge == null)
            return Task.CompletedTask;
        var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected Steam payload for {SteamId}: {Error}", client.SteamId.m_SteamID, encoded.Error);
            return Task.CompletedTask;
        }
        var bytes = encoded.Bytes;
        var st = sendType ?? ResolveSteamSendType(line);
        if (!bridge.TrySend(client.SteamId.m_SteamID, st, SteamP2PChannelHostToClient, bytes, out var err))
        {
            NetTrafficDiagnostics.RecordSendError();
            _log.Warning("[NetNode] Steam send failed to {SteamId}: {Error}", client.SteamId.m_SteamID, err);
        }
        else NetTrafficDiagnostics.RecordSent(bytes.Length, line);
        return Task.CompletedTask;
    }

    private Task SendLineToSteamBridgeSafe(ulong steamId, string line, EP2PSend sendType, int channel)
    {
        var bridge = _steamBridge;
        if (bridge == null || steamId == 0UL)
            return Task.CompletedTask;

        if (!ProtocolWire.TryEncode(line, (int)Math.Min((uint)MaxProtocolLineChars, SteamMaxPacketSizeBytes), out var bytes))
        {
            _log.Warning(
                "[NetNode] Steam payload too large for {SteamId} (protocol limit {Limit} bytes)",
                steamId,
                MaxProtocolLineChars);
            return Task.CompletedTask;
        }
        if (!bridge.TrySend(steamId, sendType, channel, bytes, out var err))
        {
            NetTrafficDiagnostics.RecordSendError();
            var ctx = line.StartsWith("HELLO", StringComparison.Ordinal) ? " HELLO" : string.Empty;
            _log.Warning("[NetNode] Steam send failed to {SteamId}: {Error}{Context}", steamId, err, ctx);
        }
        else NetTrafficDiagnostics.RecordSent(bytes.Length, line);
        return Task.CompletedTask;
    }
}

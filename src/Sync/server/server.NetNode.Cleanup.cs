using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    private void CleanupClient()
    {
        lock (_sync)
        {
            _hasRemote = false;
            _connectedClientCount = 0;
            _remotes.Clear();
            _primaryRemoteId = 0;
            _pendingAttacks.Clear();
            _pendingMobStates.Clear();
            _pendingMobMoves.Clear();
            _pendingMobHits.Clear();
            _pendingMobDies.Clear();
            _pendingMobAttacks.Clear();
            _pendingMobDraws.Clear();
            _pendingMobRegistry.Clear();
            _pendingShrines.Clear();
            _pylonHits.Clear();
            _goldPickups.Clear();
            _pendingWorldSpawns.Clear();
            _pendingSpawnSites.Clear();
            _pendingHunts.Clear();
            _pendingExitReadyStates.Clear();
            _pendingExitTransitionCommits.Clear();
            _latestHostSpawnAnchor = null;
            _pendingBossCineLevelIds.Clear();
            _pendingBossHeroTeleports.Clear();
            _pendingPlayerDownStates.Clear();
            _pendingPlayerReviveRequests.Clear();
            _pendingInterDoorEvents.Clear();
            _pendingInterElevatorEvents.Clear();
            _pendingInterPressurePlateEvents.Clear();
            _pendingDevices.Clear();
            _pendingInterTreasureChestEvents.Clear();
            _pendingInterVineLadderEvents.Clear();
            _pendingInterTeleportEvents.Clear();
            _pendingInterBreakableGroundEvents.Clear();
            _pendingBossRuneUpdateCells.Clear();
            _pendingInterPortalEvents.Clear();
        }
        if (_useSteamTransport)
        {
            // Stop the reader and heartbeat now. The main-thread disconnect
            // notification owns final disposal and closes the peer once.
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        else
        {
            CloseClientConnection();
        }
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-disconnected", () =>
        {
            if (IsCurrentNetworkSession())
                LobbySession.NotifyRemoteDisconnected(_role);
        });
    }

    private RemotePlayerState GetOrCreateRemoteLocked(int id)
    {
        if (!_remotes.TryGetValue(id, out var state))
        {
            state = new RemotePlayerState(id);
            _remotes[id] = state;
        }
        return state;
    }

    private void UpdatePeerName(int player, string name)
    {
        bool primary;
        lock (_sync)
        {
            _departedGuests.Remove(player);
            var state = GetOrCreateRemoteLocked(player);
            if (state.HasRemote && state.Username == name) return;
            state.Username = name;
            state.HasRemote = true;
            _hasRemote = true;
            if (_primaryRemoteId == 0 || player == 1) _primaryRemoteId = player;
            primary = _primaryRemoteId == player;
        }
        if (primary) LobbySession.ReceiveRemoteUsername(name);
        LobbySession.RequestLobbyMenuRefresh();
    }

    // Leaving guests do not close the other clients' connection to the host.
    // Reconcile all missing slots in one pass even if several guests left together.
    private void RefreshRemainingParty()
    {
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-left", () =>
        {
            if (!IsCurrentNetworkSession()) return;
            WorldSync.Instance?.HandleNetworkDisconnectGhostCleanup(_role, partyContinues: true);
            SeamlessCoop.MultiplayerModUI.Connection.ConnectionUI.NotifyConnectionsChanged();
            LobbySession.RequestLobbyMenuRefresh();
        });
    }

    private void RemoveRemoteLocked(int id)
    {
        _remotes.Remove(id);
        if (_primaryRemoteId == id)
        {
            _primaryRemoteId = 0;
            foreach (var key in _remotes.Keys)
            {
                if (_primaryRemoteId == 0 || key < _primaryRemoteId)
                    _primaryRemoteId = key;
            }
        }
    }

    private void RemovePendingPeerStateLocked(int userId)
    {
        if (_role == NetRole.Client) _departedGuests.Add(userId);
        RemoveRemoteLocked(userId);
        _pendingAttacks.RemoveAll(a => a.Id == userId);
        _pendingMobHits.RemoveAll(h => h.UserId == userId);
        _pendingMobDies.RemoveAll(d => d.UserId == userId);
        _pendingMobDraws.RemoveAll(d => d.UserId == userId);
        _pendingExitReadyStates.RemoveAll(s => s.UserId == userId);
        _pendingPlayerDownStates.RemoveAll(s => s.UserId == userId);
        _pendingPlayerReviveRequests.RemoveAll(s => s.ReviverId == userId || s.TargetId == userId);
    }

    private static int? ResolvePayloadId(string payload, int? senderId, out string cleanedPayload)
    {
        cleanedPayload = payload;
        var parts = payload.Split(new[] { '|' }, 2);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
        {
            cleanedPayload = parts[1];
            return parsedId;
        }
        return senderId;
    }
}

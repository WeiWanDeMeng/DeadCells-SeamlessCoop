using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SeamlessCoop;

// Only the loopback integration transport uses a local id. On Steam the sender
// is the platform-authenticated peer on the P2P session, never an id in a packet.
internal readonly record struct RunGreeting(ulong Account, int Slot, RunStamp Stamp, bool Direct, Guid Connection)
{
    // Supplied by the separate lobby slot notice. A pending save describes
    // the newest attempt, but an older one can still be the agreed point.
    internal RunStamp Committed { get; init; }
    internal string Encode() => FormattableString.Invariant(
        $"{Account}:{Slot}:{Stamp.Session:N}:{Stamp.Run}:{Stamp.Attempt}:{Stamp.Seed}:{(Direct ? 1 : 0)}:{Connection:N}");

    internal static bool Read(string line, ulong steam, out RunGreeting guest)
    {
        guest = default;
        if (line.Length > 256) return false;
        var fields = line.TrimEnd('\r', '\n').Split('|');
        if (fields.Length != 4 || fields[0] != "HELLO") return false;
        var p = fields[3].Split(':');
        if (p.Length != 8 || !ulong.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong owner) ||
            owner == 0 || steam != 0 && owner != steam || !int.TryParse(p[1], out int slot) || slot is < 0 or > 999 ||
            !Guid.TryParseExact(p[2], "N", out Guid session) || !long.TryParse(p[3], out long run) ||
            !int.TryParse(p[4], out int attempt) || !int.TryParse(p[5], out int seed) || p[6] is not ("0" or "1") ||
            !Guid.TryParseExact(p[7], "N", out var connection) || connection == Guid.Empty) return false;
        guest = new(steam == 0 ? owner : steam, slot, new(session, run, attempt, seed), p[6] == "1", connection);
        return guest.Stamp.Valid || !guest.Direct && guest.Stamp == default;
    }
}

internal sealed record RunAdmission(RunStamp Stamp, RunMember[] Members)
{
    internal int Seat(RunGreeting guest) =>
        guest.Direct && guest.Stamp == Stamp && Stamp.Valid
            ? Members.FirstOrDefault(m => m.Seat > 1 && m.Account == guest.Account && m.Slot == guest.Slot)?.Seat ?? 0
            : 0;
}

public sealed partial class NetNode
{
    private RunGreeting _greeting;
    private readonly Dictionary<int, RunGreeting> _guests = new();
    private readonly HashSet<Guid> _oldConnections = [];
    private volatile RunAdmission? _admission;
    // The transport must already be available to negotiate a load. Only
    // count this seat for votes, combat and defeat once its hero is back.
    private int _returningMask;
    internal bool WaitingForHero(int id) =>
        CoopParty.IsGuest(id) && (Volatile.Read(ref _returningMask) & (1 << id)) != 0;

    internal void FinishReturn(int id)
    {
        if (CoopParty.IsGuest(id)) Interlocked.And(ref _returningMask, ~(1 << id));
    }

    internal void DeclineReturn(int id)
    {
        ClientConnection? tcp;
        SteamClientConnection? steam;
        lock (_clientsLock)
        {
            if (!WaitingForHero(id)) return;
            _clients.TryGetValue(id, out tcp);
            _steamClients.TryGetValue(id, out steam);
        }
        if (tcp != null) CleanupHostClient(tcp);
        if (steam != null) CleanupHostSteamClient(steam);
    }
    internal bool SteamTransport => _useSteamTransport;
    internal bool HostClosed { get; private set; }
    internal ulong Account => _greeting.Account;
    internal ulong HostAccount => IsHost ? Account : _steamHostId.m_SteamID;
    internal int LocalPort => _destEp.Port;
    internal bool DirectRejoin => _greeting.Direct;
    internal bool LockedForRun => _admission != null || LobbySession.IsInActualRun();

    internal void SetAdmission(RunAdmission? next) => _admission = next;
    internal bool CanRejoinSteam(ulong account) => _useSteamTransport && IsHost &&
        _admission?.Members.Any(m => m.Seat > 1 && m.Account == account) == true;

    internal void RestoreAttempt(int value, long exit)
    {
        Attempt = value;
        LastExitSequence = exit;
    }

    internal Dictionary<int, RunGreeting> GuestList()
    {
        lock (_clientsLock) return _guests.Where(x => IsHostClientHandshakeComplete(x.Key))
            .ToDictionary(x => x.Key, x => x.Value);
    }

    internal void NoteGuestSlot(int seat, int slot, RunStamp stamp, RunStamp committed)
    {
        lock (_clientsLock)
        {
            if (_admission == null && slot is >= 0 and <= 999 && _guests.TryGetValue(seat, out var entry))
                _guests[seat] = entry with { Slot = slot, Stamp = stamp, Committed = committed };
        }
    }

    // A short outage may reset the client's process or socket before the
    // longer host receive timeout. Steam still identifies the same peer.
    // Reuse that seat, and distinguish a reconnect from retries of HELLO.
    private bool AcceptSteamGreeting(string payload, ulong account, ref SteamClientConnection current)
    {
        int seat = current.AssignedId;
        if (!TryValidateHandshakeLine(payload.TrimEnd(), "HELLO", out _, out _, out _) ||
            !RunGreeting.Read(payload, account, out var next) || !_guests.TryGetValue(seat, out var previous))
            return false;
        if (next.Connection == previous.Connection) return true;
        if (!next.Direct || _admission?.Seat(next) != seat || _oldConnections.Contains(next.Connection))
            return false;
        _oldConnections.Add(previous.Connection);
        _guests[seat] = next;
        // This is a new reader even though Steam kept the peer session.
        // Queued messages tied to the old object fail IsCurrent... checks.
        bool wasConnected = current.HandshakeComplete;
        var replacement = new SteamClientConnection(current.SteamId, seat);
        current.Dispose();
        current = _steamClients[seat] = replacement;
        if (wasConnected)
        {
            replacement.TryCompleteHandshake();
            Interlocked.Or(ref _returningMask, 1 << seat);
            MainThreadPump.EnqueueCriticalMainThreadCoalesced($"run:arrive:{seat}", () =>
            {
                if (!IsCurrentSteamClientConnection(replacement)) return;
                lock (_sync) RemovePendingPeerStateLocked(seat);
                // Other clients must retire the previous position/vote
                // sequence too. The returning hero will start again at 1.
                ForwardLineToOtherSteamClients(replacement, $"SCLEFT|{seat}\n");
                RefreshRemainingParty();
                RunResume.Connected(this, seat);
            });
        }
        return true;
    }

    private bool IsCurrentGoodbye(string line, int? sender)
    {
        if (!IsHost || sender is not int id || !line.StartsWith("BYE|", StringComparison.Ordinal) ||
            !Guid.TryParseExact(line.AsSpan(4), "N", out var connection)) return false;
        lock (_clientsLock)
            return _guests.TryGetValue(id, out var peer) && peer.Connection == connection;
    }

    private bool ReservePeer(string hello, ulong steam, out int id)
    {
        id = 0;
        if (!TryValidateHandshakeLine(hello.TrimEnd(), "HELLO", out _, out _, out _) ||
            !RunGreeting.Read(hello, steam, out var peer)) return false;
        lock (_clientsLock)
        {
            if (_guests.Values.Any(g => g.Account == peer.Account) || Account == peer.Account ||
                _oldConnections.Contains(peer.Connection)) return false;
            if (_admission is { } run)
            {
                id = run.Seat(peer);
                if (!CoopParty.IsGuest(id)) return false;
                lock (_usedClientIds)
                    if (!_usedClientIds.Add(id)) return false;
            }
            else if (peer.Direct || LobbySession.IsInActualRun() || !TryTakeNextUnusedClientId(out id)) return false;
            _guests[id] = peer;
            return true;
        }
    }

    // The TCP listener binds to loopback. Consume exactly the greeting here
    // so a returning player can reclaim their old seat before WELCOME + ID.
    private static async Task<string> ReadGreeting(NetworkStream stream, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(HandshakeTimeoutSeconds));
        var buffer = new byte[256];
        for (int i = 0; i < buffer.Length; i++)
        {
            if (await stream.ReadAsync(buffer.AsMemory(i, 1), deadline.Token).ConfigureAwait(false) != 1) break;
            if (buffer[i] == '\n') return Encoding.ASCII.GetString(buffer, 0, i);
        }
        return "";
    }

    internal void SendResume(ResumeNotice notice, int target = 0)
    {
        var line = "SCRESUME|" + JsonSerializer.Serialize(notice) + "\n";
        if (!IsHost || target == 0) { SendRaw(line); return; }
        SendToReturning(target, line);
    }

    private void SendToReturning(int target, string line)
    {
        ClientConnection? tcp;
        SteamClientConnection? steam;
        lock (_clientsLock)
        {
            _clients.TryGetValue(target, out tcp);
            _steamClients.TryGetValue(target, out steam);
        }
        if (steam?.HandshakeComplete == true) _ = SendLineToSteamClientSafe(steam, line);
        else if (tcp?.HandshakeComplete == true) _ = SendLineToClientSafe(tcp, line);
    }

    // A single floor can generate additional maps, for example Challenge.
    // Replay the whole generation, starting with the main map's first roll.
    // Never send an unrelated Challenge from a previous biome.
    private (string[] Seeds, Dictionary<string, string> Graphs) CurrentGeneration(string level, int attempt)
    {
        lock (_hostCacheSync)
        {
            string start = FormattableString.Invariant($"@map:{attempt}:0:{level}");
            var parts = _cachedHostLevelSeedsByLevelId.SkipWhile(x => x.Key != start).ToArray();
            var graphs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in parts)
                if (_cachedHostLevelGraphsByLevelId.TryGetValue(entry.Key, out var graph))
                    graphs.Add(entry.Key, graph);
            return (parts.Select(x => x.Value).ToArray(), graphs);
        }
    }

    internal RunImage AddMapCache(RunImage image)
    {
        var (seeds, graphs) = CurrentGeneration(image.Level, image.Stamp.Attempt);
        return image with { LevelSeeds = seeds, LevelGraphs = graphs };
    }

    internal void RestoreMapCache(RunImage image)
    {
        if (!IsHost) return;
        lock (_hostCacheSync)
        {
            foreach (string payload in image.LevelSeeds)
            {
                var fields = payload.Split('|');
                if (fields.Length != 3 || !long.TryParse(fields[1], out long seq)) continue;
                _nextHostLevelSeedSequence = Math.Max(seq, _nextHostLevelSeedSequence);
                CacheLevelPart(_cachedHostLevelSeedsByLevelId, fields[0], payload);
            }
            foreach (var graph in image.LevelGraphs)
                CacheLevelPart(_cachedHostLevelGraphsByLevelId, graph.Key, graph.Value);
        }
    }

    internal bool SendMapToReturning(int seat, string level, int attempt)
    {
        var (seeds, graphs) = CurrentGeneration(level, attempt);
        if (!graphs.ContainsKey(level)) return false;
        foreach (var seed in seeds) SendToReturning(seat, "LSEED|" + seed + "\n");
        foreach (var graph in graphs.Values) SendToReturning(seat, "LGRAPH|" + graph + "\n");
        return true;
    }

    private void ReceiveResume(string line, int? source)
    {
        int seat = IsHost ? source ?? 0 : 1;
        if (IsHost && (!CoopParty.IsGuest(seat) || !IsHostClientHandshakeComplete(seat))) return;
        if (line.Length > 512 * 1024 || IsHost && line.Length > 2048) return;
        try
        {
            var note = JsonSerializer.Deserialize<ResumeNotice>(line.AsSpan("SCRESUME|".Length));
            if (note == null || !note.Allowed(IsHost)) return;
            MainThreadPump.EnqueueCriticalMainThreadCoalesced($"run:{seat}:{note.Kind}", () =>
            {
                if (IsCurrentNetworkSession() && (!IsHost || IsHostClientHandshakeComplete(seat)))
                    RunResume.Receive(this, seat, note);
            });
        }
        catch (JsonException) { }
    }
}

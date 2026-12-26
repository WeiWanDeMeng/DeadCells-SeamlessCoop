using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    // A ghost, HP sample or local camera may have disappeared during a movie.
    // A reconnect is a voting seat once the hero has loaded.
    internal int RunSeats()
    {
        int seats = 1;
        lock (_clientsLock)
        {
            for (int id = 2; id <= CoopParty.Capacity; id++)
            {
                if (WaitingForHero(id)) continue;
                if (_useSteamTransport
                    ? _steamClients.TryGetValue(id, out var steam) && steam.HandshakeComplete
                    : _clients.TryGetValue(id, out var tcp) && tcp.HandshakeComplete)
                    seats |= 1 << (id - 1);
            }
        }
        return seats;
    }

    internal void SendBallot(int kind, int votes = 0, int party = 0)
    {
        if (!IsAlive || !HasAnyConnection()) return;
        _ = SendLineSafe(string.Create(CultureInfo.InvariantCulture,
            $"RUNV|{Attempt}|{kind}|{votes}|{party}\n"));
    }

    private void ReceiveBallot(string line, int? sender)
    {
        if (line.Length > 60) return;
        var p = line.Split('|');
        if (p.Length != 5 || !int.TryParse(p[1], out int attempt) || attempt != Attempt ||
            !int.TryParse(p[2], out int kind) || !RunVotes.Valid(kind) ||
            !int.TryParse(p[3], out int votes) || !int.TryParse(p[4], out int party)) return;
        int id = IsHost ? sender ?? 0 : 1;
        if (IsHost ? !CoopParty.IsGuest(id) || votes != 0 || party != 0
                   : _role != NetRole.Client || !RunVotes.ValidState(votes, party)) return;
        MainThreadPump.EnqueueCriticalMainThreadCoalesced($"vote:{attempt}:{kind}:{id}", () =>
        {
            if (IsAlive && ReferenceEquals(LobbySession.NetRef, this) && Attempt == attempt)
                RunVotes.Receive(this, kind, id, votes, party);
        });
    }
}

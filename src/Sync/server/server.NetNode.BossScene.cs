using System.Globalization;
using SeamlessCoop;
using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    // Short, reliable transitions. The host broadcasts the occupied seats.
    // No one votes on non-ending movies or loses control of their own hero.
    private int _cineGeneration, _cineSeats, _announced;
    private int _servantStage, _requestedServantStage;
    private readonly int[] _queenStrikesBySeat = new int[CoopParty.Capacity];
    private int _localQueenStrikes, _pendingQueenStrikes;
    internal void ReportQueenStrike(int generation)
    {
        if (IsHost || generation <= 0 || generation != _cineGeneration || !_localScene || _localQueenStrikes >= 5) return;
        ++_localQueenStrikes;
        AnnounceScene(1);
    }

    internal int TakeQueenStrikes(int generation)
    {
        if (generation <= 0 || generation != _cineGeneration) return 0;
        int result = _pendingQueenStrikes;
        _pendingQueenStrikes = 0;
        return result;
    }
    private long _cineHeartbeat;
    private bool _localScene, _hadScene, _medusaStarted;
    internal bool MedusaStarted(int generation) => generation > 0 && _cineGeneration == generation && _medusaStarted;
    internal bool WaitingForBossScene => _localScene || _cineSeats != 0;

    internal int PendingServantStage(int generation) => generation == _cineGeneration
        ? ServantStage.NextEntrance(_servantStage, _requestedServantStage) : 0;

    internal void EnterServantScene(int generation, int stage)
    {
        if (generation > 0 && generation == _cineGeneration && stage > _servantStage)
            TickBossScene(generation, true, stage);
    }

    internal void TickBossScene(int generation, bool active, int localStage = 0, bool medusaStarted = false)
    {
        if (generation != _cineGeneration)
        {
            _cineGeneration = generation;
            _cineSeats = _announced = 0;
            _servantStage = _requestedServantStage = 0;
            _localQueenStrikes = _pendingQueenStrikes = 0;
            Array.Clear(_queenStrikesBySeat);
            _localScene = _hadScene = _medusaStarted = false;
        }
        if (generation <= 0) return;
        long now = Environment.TickCount64;
        bool entered = localStage > _servantStage && localStage <= ServantStage.Third;
        if (entered) _servantStage = localStage;
        bool started = medusaStarted && !_medusaStarted;
        _medusaStarted |= started;
        if (!entered && !active && !_localScene && _cineSeats == 0 && !_hadScene &&
            !started && ((!_medusaStarted && _servantStage == 0) || now < _cineHeartbeat)) return;
        bool changed = _localScene != active || entered || started;
        _localScene = active;
        int state;
        if (IsHost)
        {
            _cineSeats = ((_cineSeats & ~1) | (active ? 1 : 0)) & RunSeats();
            state = _cineSeats;
        }
        else state = active ? 1 : 0;
        if (!changed && _announced == state && now < _cineHeartbeat) return;
        AnnounceScene(state);
    }

    private void AnnounceScene(int state)
    {
        // A slow-loading player may have rejected the first announcement
        // before their local generation was initialized.
        var stage = ServantStage.ForPeers(IsHost, _servantStage, _requestedServantStage);
        _cineHeartbeat = Environment.TickCount64 + (state == 0 && (_medusaStarted || stage > 0) ? 3000 : 750);
        _hadScene = _announced != 0 || state != 0;
        _announced = state;
        var rescue = _localQueenStrikes == 0 ? "" : "|" + _localQueenStrikes.ToString(CultureInfo.InvariantCulture);
        _ = SendLineSafe(string.Create(CultureInfo.InvariantCulture,
            $"WATCH|{Attempt}|{_cineGeneration}|{state}|{stage}|{(_medusaStarted ? 1 : 0)}{rescue}\n"));
    }

    private void ReceiveBossScene(string line, int? sender)
    {
        if (line.Length > 50) return;
        var p = line.Split('|');
        var id = IsHost ? sender ?? 0 : 1;
        int strikes = 0;
        if (p.Length is not (6 or 7) || (p.Length == 7 && (!IsHost || !int.TryParse(p[6], out strikes) ||
            strikes is < 1 or > 5)) || p[5] is not ("0" or "1") || !int.TryParse(p[1], out var attempt) || attempt != Attempt ||
            !int.TryParse(p[2], out var generation) || generation <= 0 ||
            !int.TryParse(p[4], out var stage) || stage is < 0 or > ServantStage.Third ||
            !int.TryParse(p[3], out var state) || state < 0 ||
            (IsHost ? !CoopParty.IsGuest(id) || state > 1 :
                _role != NetRole.Client || state >= 1 << CoopParty.Capacity)) return;
        MainThreadPump.EnqueueCriticalMainThreadCoalesced($"watch:{attempt}:{id}", () =>
        {
            if (!ReferenceEquals(LobbySession.NetRef, this) || !IsAlive || Attempt != attempt ||
                _cineGeneration != generation) return;
            int seat = 1 << (id - 1);
            if (IsHost && (RunSeats() & seat) == 0) return;
            // WATCH messages are coalesced on the main thread. A monotone
            // strike count survives retries, skipped frames and the final exit.
            if (IsHost && strikes > _queenStrikesBySeat[id - 1] && (state == 1 || (_cineSeats & seat) != 0))
            {
                _pendingQueenStrikes += strikes - _queenStrikesBySeat[id - 1];
                _queenStrikesBySeat[id - 1] = strikes;
            }
            // Only the next local trigger can be requested. A guest cannot
            // announce a victory or skip the host over an earlier arena.
            bool entered = stage > _requestedServantStage && ServantStage.NextEntrance(_servantStage, stage) != 0;
            if (entered) _requestedServantStage = stage;
            // A finished intro is monotonic for this map. Never let a later
            // heartbeat from an unentered seat reset the ongoing encounter.
            bool started = p[5] == "1" && !_medusaStarted;
            _medusaStarted |= started;
            if (IsHost)
            {
                int mask = (state == 0 ? _cineSeats & ~seat : _cineSeats | seat) & RunSeats();
                if (mask == _cineSeats && !started && !entered) return;
                _cineSeats = mask;
                AnnounceScene(mask);
            }
            else _cineSeats = state;

            // Already on the game thread. Stage the local hero now so the
            // next native room update can start the same entrance. Leave
            // the pending stage intact for a fall, pulley or earlier scene.
            if (entered)
            {
                int next = PendingServantStage(generation);
                if (ServantStage.BringsParty(next)) WorldSync.Instance?.SyncServantEntrance(next);
            }
        });
    }
}

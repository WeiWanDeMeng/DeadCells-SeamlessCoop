using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    // Short, reliable transitions. The host broadcasts the occupied seats.
    // No one votes on non-ending movies or loses control of their own hero.
    private int _cineGeneration, _cineSeats, _announced;
    private int _servantStage, _requestedServantStage;
    private long _cineHeartbeat;
    private bool _localScene, _hadScene, _medusaStarted;
    internal bool MedusaStarted(int generation) => generation > 0 && _cineGeneration == generation && _medusaStarted;
    internal bool WaitingForBossScene => _localScene || _cineSeats != 0;

    internal int PendingServantStage(int generation) =>
        generation == _cineGeneration && _requestedServantStage > _servantStage ? _requestedServantStage : 0;

    internal void TickBossScene(int generation, bool active, int localStage = 0, bool medusaStarted = false)
    {
        if (generation != _cineGeneration)
        {
            _cineGeneration = generation;
            _cineSeats = _announced = 0;
            _servantStage = _requestedServantStage = 0;
            _localScene = _hadScene = _medusaStarted = false;
        }
        if (generation <= 0) return;
        long now = Environment.TickCount64;
        bool entered = localStage > _servantStage && localStage <= 3;
        if (entered) _servantStage = localStage;
        bool started = medusaStarted && !_medusaStarted;
        _medusaStarted |= started;
        if (!entered && !active && !_localScene && _cineSeats == 0 && !_hadScene &&
            !started && (!_medusaStarted || now < _cineHeartbeat)) return;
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
        _cineHeartbeat = Environment.TickCount64 + (state == 0 && _medusaStarted ? 3000 : 750);
        _hadScene = _announced != 0 || state != 0;
        _announced = state;
        _ = SendLineSafe(string.Create(CultureInfo.InvariantCulture,
            $"WATCH|{Attempt}|{_cineGeneration}|{state}|{_servantStage}|{(_medusaStarted ? 1 : 0)}\n"));
    }

    private void ReceiveBossScene(string line, int? sender)
    {
        if (line.Length > 50) return;
        var p = line.Split('|');
        var id = IsHost ? sender ?? 0 : 1;
        if (p.Length != 6 || p[5] is not ("0" or "1") || !int.TryParse(p[1], out var attempt) || attempt != Attempt ||
            !int.TryParse(p[2], out var generation) || generation <= 0 ||
            !int.TryParse(p[4], out var stage) || stage is < 0 or > 3 ||
            !int.TryParse(p[3], out var state) || state < 0 ||
            (IsHost ? !CoopParty.IsGuest(id) || state > 1 :
                _role != NetRole.Client || state >= 1 << CoopParty.Capacity)) return;
        MainThreadPump.EnqueueCriticalMainThreadCoalesced($"watch:{attempt}:{id}", () =>
        {
            if (!ReferenceEquals(LobbySession.NetRef, this) || !IsAlive || Attempt != attempt ||
                _cineGeneration != generation) return;
            int seat = 1 << (id - 1);
            if (IsHost && (RunSeats() & seat) == 0) return;
            // Only the next local trigger can be requested. A guest cannot
            // announce a victory or skip the host over an earlier arena.
            if (stage == _servantStage + 1) _requestedServantStage = stage;
            // A finished intro is monotonic for this map. Never let a later
            // heartbeat from an unentered seat reset the ongoing encounter.
            bool started = p[5] == "1" && !_medusaStarted;
            _medusaStarted |= started;
            if (!IsHost) { _cineSeats = state; return; }
            int mask = (state == 0 ? _cineSeats & ~seat : _cineSeats | seat) & RunSeats();
            if (mask == _cineSeats && !started) return;
            _cineSeats = mask;
            AnnounceScene(mask);
        });
    }
}

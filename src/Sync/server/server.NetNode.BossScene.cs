using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    // Short, reliable transitions. The host broadcasts the occupied seats.
    // No one votes on non-ending movies or loses control of their own hero.
    private int _cineGeneration, _cineSeats, _announced;
    private long _cineHeartbeat;
    private bool _localScene, _hadScene;
    internal bool WaitingForBossScene => _localScene || _cineSeats != 0;

    internal void TickBossScene(int generation, bool active)
    {
        if (generation != _cineGeneration)
        {
            _cineGeneration = generation;
            _cineSeats = _announced = 0;
            _localScene = _hadScene = false;
        }
        if (generation <= 0) return;
        long now = Environment.TickCount64;
        if (!active && !_localScene && _cineSeats == 0 && !_hadScene) return;
        bool changed = _localScene != active;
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
        _cineHeartbeat = Environment.TickCount64 + 750;
        _hadScene = _announced != 0 || state != 0;
        _announced = state;
        _ = SendLineSafe(string.Create(CultureInfo.InvariantCulture,
            $"WATCH|{Attempt}|{_cineGeneration}|{state}\n"));
    }

    private void ReceiveBossScene(string line, int? sender)
    {
        if (line.Length > 50) return;
        var p = line.Split('|');
        var id = IsHost ? sender ?? 0 : 1;
        if (p.Length != 4 || !int.TryParse(p[1], out var attempt) || attempt != Attempt ||
            !int.TryParse(p[2], out var generation) || generation <= 0 ||
            !int.TryParse(p[3], out var state) || state < 0 ||
            (IsHost ? !CoopParty.IsGuest(id) || state > 1 :
                _role != NetRole.Client || state >= 1 << CoopParty.Capacity)) return;
        MainThreadPump.EnqueueCriticalMainThreadCoalesced($"watch:{attempt}:{id}", () =>
        {
            if (!ReferenceEquals(LobbySession.NetRef, this) || !IsAlive || Attempt != attempt ||
                _cineGeneration != generation) return;
            if (!IsHost) { _cineSeats = state; return; }
            int seat = 1 << (id - 1);
            int mask = (state == 0 ? _cineSeats & ~seat : _cineSeats | seat) & RunSeats();
            if (mask == _cineSeats) return;
            _cineSeats = mask;
            AnnounceScene(mask);
        });
    }
}

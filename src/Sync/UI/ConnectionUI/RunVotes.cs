using System.Numerics;
using SeamlessCoop.MultiplayerModUI.lifeUI;

namespace SeamlessCoop;

// Main thread only. One bit per authenticated seat, host included.
internal sealed class RunBallot
{
    internal int Votes { get; private set; }
    internal int Members { get; private set; }
    internal bool Passed => Members != 0 && Votes == Members;

    internal bool Apply(int id, int seats)
    {
        if (Passed || !RunVotes.ValidState(0, seats)) return false;
        int next = (Votes | (CoopParty.IsPlayer(id) ? 1 << (id - 1) : 0)) & seats;
        if (next == Votes && seats == Members) return false;
        Votes = next;
        Members = seats;
        return true;
    }
}

internal static class RunVotes
{
    internal const int Restart = 1, Finished = 2, Movie = 3, Credits = 4, Epilogue = 5,
        Collector = 6, CollectorAfter = 7, Queen = 8, Exit = 9, Last = Exit;
    // Separate from skip confirmations and their natural completion IDs.
    internal const int DefeatStart = 2 * Last + 1, DefeatDone = DefeatStart + 1;
    private static readonly RunBallot?[] Ballots = new RunBallot?[Last + 1];
    private static readonly string?[] Counts = new string?[Last + 1];
    internal static string? Progress(int kind) => Counts[kind];
    private static NetNode? _session;
    private static int _attempt, _passed;
    private static long _expires;
    private static bool _launching;
    private static long _poll;

    internal static bool Valid(int kind) => kind is >= Restart and <= Last || kind > Last + Finished && kind <= 2 * Last ||
        kind is DefeatStart or DefeatDone;
    internal static bool ValidState(int votes, int party) =>
        party > 0 && party < (1 << CoopParty.Capacity) && (party & 1) != 0 && (votes & ~party) == 0;

    private static void Bind(NetNode? net)
    {
        if (ReferenceEquals(_session, net) && _attempt == (net?.Attempt ?? 0)) return;
        _session = net;
        _attempt = net?.Attempt ?? 0;
        Array.Clear(Ballots);
        Array.Clear(Counts);
        _expires = _poll = _passed = 0;
        _launching = false;
        EndingSync.Reset();
    }

    internal static bool Passed(int kind) => (_passed & (1 << kind)) != 0;
    internal static void Vote(NetNode net, int kind)
    {
        Bind(net);
        if (_launching || WorldSync.PartyDefeatActive || (kind <= Last && Passed(kind))) return;
        if (net.IsHost) Receive(net, kind, 1, 0, 0);
        else net.SendBallot(kind);
    }

    internal static void Receive(NetNode net, int kind, int id, int votes, int party)
    {
        Bind(net);
        if (kind is DefeatStart or DefeatDone)
        {
            if (!_launching && !EndingSync.Started && LobbySession.IsInActualRun())
                WorldSync.ReceiveDefeatSignal(net, kind, id, party);
            return;
        }
        if (WorldSync.PartyDefeatActive) return;
        bool natural = kind > Last;
        if (natural) kind -= Last;
        if (_launching || Passed(kind) || !LobbySession.IsInActualRun()) return;
        if (net.IsHost)
        {
            int seats = net.RunSeats();
            if (id > 0 && (seats & (1 << (id - 1))) == 0) return;
            if (kind == Restart && EndingSync.Started) return;
            var b = Ballots[kind] ??= new();
            if (!b.Apply(id, seats)) return;
            party = b.Members;
            votes = b.Votes;
            if (kind == Restart && _expires == 0) _expires = Environment.TickCount64 + 60000;
            net.SendBallot(natural ? kind + Last : kind, votes, party);
        }

        bool pass = votes == party;
        if (pass) _passed |= 1 << kind;
        string count = $"{BitOperations.PopCount((uint)votes)}/{BitOperations.PopCount((uint)party)}";
        if (kind > Finished && !natural) Counts[kind] = count;
        if (kind == Restart)
            MultiplayerUI.PushSystemMessage(votes == 0 ? "重新开始投票已结束。" : pass ?
                "全员已确认，即将重新开始。" : $"重新开始  {count}　按 ESC 选择「重新开始」确认", 8, 1);
        else if (kind == Finished)
            MultiplayerUI.PushSystemMessage(pass ? "全队已通关，即将开始下一局。" : $"已完成结算  {count}　等待队友看完结局", 6, 1);
        else if (!natural && !pass)
            MultiplayerUI.PushSystemMessage($"跳过本段结局  {count}　长按跳过键确认", 5, 1);
        if (net.IsHost && pass && kind is Restart or Finished)
        {
            _launching = true;
            LobbySession.QueueHostRestart(kind == Restart ? "unanimous_restart" : "ending_complete");
        }
    }

    internal static void Tick()
    {
        var net = LobbySession.NetRef;
        Bind(net is { IsAlive: true } ? net : null);
        if (_session == null || _launching || !LobbySession.IsInActualRun()) return;
        if (WorldSync.PartyDefeatActive) return;
        EndingSync.Tick(_session);
        long now = Environment.TickCount64;
        if (!_session.IsHost || now < _poll) return;
        _poll = now + 200;
        if (_expires > 0 && (now >= _expires || EndingSync.Started))
        {
            _expires = 0;
            Ballots[Restart] = null;
            _session.SendBallot(Restart, 0, _session.RunSeats());
            MultiplayerUI.PushSystemMessage("重新开始投票已结束。", 4, 1);
        }
        for (int i = Restart; i <= Last; i++)
            if (Ballots[i] is { Passed: false })
                Receive(_session, i, 0, 0, 0);
    }
}

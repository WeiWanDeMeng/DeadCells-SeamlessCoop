using System.Numerics;
using SeamlessCoop.MultiplayerModUI.lifeUI;

namespace SeamlessCoop;

// Main thread only. One bit per authenticated seat, host included.
internal sealed class RunBallot
{
    internal int Votes { get; private set; }
    internal int Members { get; private set; }
    internal bool Passed => Members != 0 && Votes == Members;

    internal bool Apply(int id, int seats, int finished = 0)
    {
        if (Passed || !RunVotes.ValidState(0, seats)) return false;
        int next = (Votes | finished | (CoopParty.IsPlayer(id) ? 1 << (id - 1) : 0)) & seats;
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
    // Only movies (3..9) have natural completion messages (12..18).
    // Keep the two exit interactions separate from the films they start.
    internal const int Sewer = 10, Pipe = 11, LastBallot = Pipe;
    // Separate from skip confirmations and their natural completion IDs.
    internal const int DefeatStart = 2 * Last + 1, DefeatDone = DefeatStart + 1;
    private static readonly RunBallot?[] Ballots = new RunBallot?[LastBallot + 1];
    private static readonly string?[] Counts = new string?[LastBallot + 1];
    internal static string? Progress(int kind) => Counts[kind];
    private static NetNode? _session;
    private static int _attempt, _passed;
    private static long _expires;
    private static bool _launching;
    private static long _poll;

    internal static bool Valid(int kind) => kind is >= Restart and <= LastBallot || kind >= Last + Movie && kind <= 2 * Last ||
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

    // A player who has already reached the next-run barrier has no remaining
    // scenes to skip, including epilogues missing from their own ending.
    internal static int CompletedViewers(int kind, int finished) =>
        kind is >= Movie and <= Last ? finished : 0;

    internal static void Vote(NetNode net, int kind)
    {
        Bind(net);
        if (_launching || WorldSync.PartyDefeatActive || (kind <= LastBallot && Passed(kind))) return;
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
        bool natural = kind > LastBallot;
        if (natural) kind -= Last;
        if (_launching || Passed(kind) || !LobbySession.IsInActualRun()) return;
        if (net.IsHost)
        {
            int seats = net.RunSeats();
            if (id > 0 && (seats & (1 << (id - 1))) == 0) return;
            if (kind == Restart && EndingSync.Started) return;
            var b = Ballots[kind] ??= new();
            if (!b.Apply(id, seats, CompletedViewers(kind, Ballots[Finished]?.Votes ?? 0))) return;
            party = b.Members;
            votes = b.Votes;
            if (kind == Restart && _expires == 0) _expires = Environment.TickCount64 + 60000;
            net.SendBallot(natural ? kind + Last : kind, votes, party);
        }

        bool pass = votes == party;
        if (pass) _passed |= 1 << kind;
        string count = $"{BitOperations.PopCount((uint)votes)}/{BitOperations.PopCount((uint)party)}";
        if (kind > Finished && (!natural || Counts[kind] != null)) Counts[kind] = count;
        if (kind == Restart)
            MultiplayerUI.PushSystemMessage(votes == 0 ? Tr.Of("重新开始投票已结束。", "The restart vote has ended.", "Голосование за рестарт завершено.") : pass ?
                Tr.Of("全员已确认，即将重新开始。", "Everyone agreed, restarting now.", "Все согласны, забег начнется заново.") : Tr.Of($"重新开始  {count}　按 ESC 选择「重新开始」确认", $"Restart  {count}  Press ESC and choose restart to agree", $"Рестарт  {count}  Чтобы согласиться: ESC и начать заново"), 8, 1);
        else if (kind == Finished)
            MultiplayerUI.PushSystemMessage(pass ? Tr.Of("全队已通关，即将开始下一局。", "Run complete, the next one starts soon.", "Забег пройден, скоро начнется следующий.") : Tr.Of($"已完成结算  {count}　等待队友看完结局", $"Finished  {count}  Waiting for everyone to see the ending", $"Готовы  {count}  Ждем, пока все досмотрят концовку"), 6, 1);
        else if (kind is Sewer or Pipe)
        {
            bool voted = CoopParty.IsPlayer(net.id) && (votes & (1 << (net.id - 1))) != 0;
            ShowExitProgress(kind, count, voted, pass);
        }
        else if (!natural && !pass)
            MultiplayerUI.PushSystemMessage(Tr.Of($"跳过本段结局  {count}　长按跳过键确认", $"Skip ending  {count}  Hold the skip button to agree", $"Пропуск концовки  {count}  Удерживайте кнопку пропуска"), 5, 1);
        if (net.IsHost && pass && kind is Restart or Finished)
        {
            RunResume.EndRun(net);
            _launching = true;
            LobbySession.QueueHostRestart(kind == Restart ? "unanimous_restart" : "ending_complete");
        }
    }

    internal static void ShowExitProgress(int kind, string? count, bool voted, bool pass)
    {
        string action = kind == Sewer ? Tr.Of("进入下水道", "Enter the sewers", "Вход в канализацию") : Tr.Of("进入灯塔管道", "Enter the lighthouse pipe", "Вход в трубу маяка");
        MultiplayerUI.PushSystemMessage(pass ? Tr.Of($"全员已确认，一起{action}。", $"Everyone agreed. {action}.", $"Все согласны. {action}.") :
            Tr.Of($"{action}  {count}　{(voted ? "等待队友" : "在出口互动确认")}", $"{action}  {count}  {(voted ? "Waiting for teammates" : "Confirm at the exit")}", $"{action}  {count}  {(voted ? "Ждем остальных" : "Подтвердите у выхода")}"), 6, 1);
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
            MultiplayerUI.PushSystemMessage(Tr.Of("重新开始投票已结束。", "The restart vote has ended.", "Голосование за рестарт завершено."), 4, 1);
        }
        for (int i = Restart; i <= LastBallot; i++)
            if (Ballots[i] is { Passed: false })
                Receive(_session, i, 0, 0, 0);
    }
}

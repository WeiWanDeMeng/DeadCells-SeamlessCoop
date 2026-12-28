using dc;
using dc.pr;
using dc.cine;
using dc.cine.coll;
using dc.cine.kf;
using dc.cine.dlcp;
using dc.cine.queen;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Mobs.MobsSynchronization;

namespace SeamlessCoop;

internal static partial class EndingSync
{
    internal static bool Started { get; private set; }
    private static bool _settled, _nativeEnd, _doubleHero, _credits;
    private static int _requested, _seen, _done;
    private static bool PersonalEnding => (_seen & (1 << RunVotes.CollectorAfter)) != 0;
    internal static bool HideTeammates => ExitStarted || PersonalEnding;
    // Only the King's film loads Throne again. There may be no corresponding
    // map or seed on any other machine (including the host).
    internal static bool LocalEpilogue(string? level) => PersonalEnding && level == "Throne";
    private static HlAction? _intercept;
    private static bool _pressed;
    private static string? _lastHint;
    private static (NetNode Net, int Attempt, int Streak, int Money, int Cells)? _carry;
    private static NetNode? Live => LobbySession.NetRef is { IsAlive: true } net &&
        LobbySession.IsInActualRun() ? net : null;

    internal static void Reset()
    {
        _carry = null;
        Started = _settled = _nativeEnd = _doubleHero = _credits = false;
        _requested = _seen = _done = 0;
        ResetStory();
    }

    internal static void Install()
    {
        Hook_GameCinematic.update += Update;
        Hook_GameCinematic.onDispose += (orig, cine) =>
        {
            var kind = Segment(cine);
            if (kind != 0 && (_seen & (1 << kind)) != 0 && Live is { } net)
                CompleteSegment(net, kind);
            orig(cine);
        };
        Hook__Credits.__constructor__ += (orig, cine, kind) =>
        {
            var game = Game.Class.ME;
            if (Live != null && game?.user != null)
            {
                RunResume.EndRun(Live);
                Started = _credits = true;
                _doubleHero = kind is EndRunKind.CollectorKilledByKing;
                WorldSync.Instance?.Logger.Information("[Ending] local credits {Branch} before={Runs}",
                    kind.GetType().Name, game.user.userStats.runsCompleted);
            }
            orig(cine, kind);
            if (_credits) SharedProgress.Checkpoint(game?.user);
        };
        Hook_User.endMainGame += (orig, user) =>
        {
            if (Started && Live != null)
            {
                _nativeEnd = true;
                SharedProgress.Checkpoint(user);
            }
            orig(user);
        };
        // DoubleHero goes straight to the title screen instead of Main.launchGame.
        Hook_Main.transition += (orig, main, type, cb, loading, duration, info) =>
        {
            if (_doubleHero && _nativeEnd && !_settled && Live is { } net && net.HasRemote &&
                Game.Class.ME is { } game && WaitForParty(game, net)) return;
            orig(main, type, cb, loading, duration, info);
        };
        InstallStory();
        StoryView.Install();
    }

    internal static bool WaitForParty(Game game, NetNode net)
    {
        if (!Started || !_nativeEnd) return false;
        if (_settled) return true;
        _settled = true;
        if (!net.IsHost)
            _carry = (net, net.Attempt, game.user.consecutiveCompletedRuns, game.user.deathMoney, game.user.deathCells);
        SharedProgress.Checkpoint(game.user);
        WorldSync.Instance?.Logger.Information("[Ending] local settlement complete runs={Runs}", game.user.userStats.runsCompleted);
        RunVotes.Vote(net, RunVotes.Finished);
        return true;
    }

    // Guests cannot serialize a host-authored world. Carry the values which
    // endMainGame computed into this one launch, before native newGame consumes them.
    internal static void RestoreCarry(User user, NetNode? net)
    {
        if (_carry is not { } carry || !ReferenceEquals(net, carry.Net) || net.Attempt != carry.Attempt) return;
        _carry = null;
        user.consecutiveCompletedRuns = carry.Streak;
        user.deathMoney = carry.Money;
        user.deathCells = carry.Cells;
    }

    private static int Segment(GameCinematic cine) => cine switch
    {
        KillKingCinem or KillDookuBeastCinem or KillQueenCinem => RunVotes.Movie,
        Credits => RunVotes.Credits,
        AfterCredits or DoubleHero or EnterTimeKeeperRoomFirst => RunVotes.Epilogue,
        HomunculusFountainExit or LighthousePipeExit => RunVotes.Exit,
        EndCollectorPreSmash or SmashCinem => RunVotes.Collector,
        EndCollectorPostSmash or EndCollectorPostSmashKS => RunVotes.CollectorAfter,
        QueenDefeated or EndQueenPreSmash => RunVotes.Queen,
        _ => 0
    };

    // Let the native controller/hold meter and animation clock run normally. Only
    // exchange the skip callback during the input poll, never store a native
    // closure across movies. Manual dialogue advance is deliberately untouched.
    private static void Update(Hook_GameCinematic.orig_update orig, GameCinematic cine)
    {
        if (cine.GetType() == typeof(GameCinematic))
        {
            WorldSync.Instance?.PrepareTimeKeeperOutro(cine);
            MobsSynchronization.TickServantDeath(cine);
        }
        int kind = Segment(cine);
        if (kind == 0 || Live is not { } net || cine.destroyed) { orig(cine); return; }
        int bit = 1 << kind;
        Started = true;
        if ((_seen & bit) == 0)
        {
            _seen |= bit;
            if (kind == RunVotes.CollectorAfter) WorldSync.HideTeammatesForExit();
            _lastHint = null;
            WorldSync.Instance?.Logger.Information("[Ending] playing {Movie}", cine.GetType().Name);
        }
        var skip = cine.onSkip;
        // These films have a native onEnd but no onSkip. Wait for the first
        // frame (including the throne's nextScene action) before offering a skip.
        var film = kind == RunVotes.Movie ? cine as KeyframesCinematic : null;
        bool movie = film != null && film.cur >= 0 && film.cur < film.kfs.length;
        if ((!net.HasRemote && !net.IsHost) || (skip == null && !movie) || (_done & bit) != 0)
        {
            orig(cine);
            return;
        }
        if (RunVotes.Passed(kind) && (_requested & bit) != 0)
        {
            _done |= bit;
            if (movie && skip == null)
            {
                // Freeze the current film so that its last frame cannot fire
                // onEnd a second time while the native fade to credits runs.
                if (film!.kfs.getDyn(film.cur) is dc.h2d.KeyFrames current) current.pause = true;
                film.repeatId = -1;
                film.cur = film.kfs.length - 1;
                film.next();
            }
            else
            {
                skip!.Invoke();
                cine.destroyed = true;
            }
            return;
        }
        _pressed = false;
        var allowAuto = cine.allowAutoSkipOption;
        cine.allowAutoSkipOption = false;
        cine.onSkip = _intercept ??= new HlAction(() => _pressed = true);
        try { orig(cine); }
        finally
        {
            cine.allowAutoSkipOption = allowAuto;
            cine.onSkip = skip;
        }
        if (!cine.destroyed && cine.skipTip?.tfLabel is { } label)
        {
            var count = RunVotes.Progress(kind);
            var text = (_requested & bit) != 0 ? Tr.Of("已确认跳过", "Skip confirmed", "Вы за пропуск") : Tr.Of("长按投票跳过", "Hold to vote skip", "Удерживайте для пропуска");
            if (count != null) text += "  " + count;
            if (_lastHint != text || label.text?.ToString() != text)
            {
                label.set_text(text.AsHaxeString());
                cine.skipTip.reflow();
                _lastHint = text;
            }
        }
        if (!_pressed) return;
        cine.destroyed = false; // GameCinematic.update sets this immediately after onSkip.
        cine.skipFrames = 0;
        if ((_requested & bit) != 0) return;
        _requested |= bit;
        RunVotes.Vote(net, kind);
    }

    private static void CompleteSegment(NetNode net, int kind)
    {
        int bit = 1 << kind;
        if ((_done & bit) != 0) return;
        _done |= bit;
        if ((_requested & bit) == 0) RunVotes.Vote(net, kind + RunVotes.Last);
    }

    internal static void Tick(NetNode net)
    {
        TickStory(net);
        TickExit();
    }
}

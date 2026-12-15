using dc.en;
using dc.pr;

namespace SeamlessCoop;

public partial class WorldSync
{
    // This state is local to one run. The host starts the cinematic; the last
    // native launch callback across all connected seats releases the restart.
    private sealed class DefeatSequence(NetNode net, Hero hero)
    {
        internal readonly NetNode Net = net;
        internal readonly int Attempt = net.Attempt;
        internal readonly Hero Hero = hero;
        internal readonly RunBallot Completed = new();
        internal readonly long Started = Environment.TickCount64;
        internal long PlayAfter, PlayingSince, NextSignal;
        internal bool Prepared, Finished, Restarting;
    }

    private DefeatSequence? _defeat;
    private bool _startingDefeatCine;
    internal static bool PartyDefeatActive => Instance?._defeat != null;

    private void ResetPartyDefeat()
    {
        _allDownedSince = 0;
        _defeat = null;
    }

    private void BeginPartyDefeat(NetNode net)
    {
        if (_defeat != null || !_localFakeDead || me == null || !net.IsAlive ||
            !LobbySession.IsInActualRun() || IsMainLevelTransitionActive || EndingSync.Started)
            return;

        _defeat = new(net, me);
        Logger.Information("[Defeat] all down seat={Seat} attempt={Attempt}", net.id, net.Attempt);
    }

    internal static void ReceiveDefeatSignal(NetNode net, int kind, int id, int party)
    {
        var sync = Instance;
        if (sync == null) return;
        if (!net.IsHost)
        {
            if (kind == RunVotes.DefeatStart && CoopParty.IsPlayer(net.id) &&
                (party & (1 << (net.id - 1))) != 0)
                sync.BeginPartyDefeat(net);
            return;
        }

        // The transport supplies the guest seat. A guest can never declare a wipe.
        if (kind != RunVotes.DefeatDone || !CoopParty.IsGuest(id) ||
            sync._defeat is not { Restarting: false } d ||
            !ReferenceEquals(d.Net, net) || d.Attempt != net.Attempt) return;
        d.Completed.Apply(id, net.RunSeats());
    }

    // Both native HeroDeath variants end by requesting a solo new game.
    // Let their corpse, homunculus, title and save events finish normally.
    internal static bool InterceptDefeatLaunch(NetNode net)
    {
        if (Instance is not { _defeat: { } d } sync || !ReferenceEquals(d.Net, net) ||
            d.Attempt != net.Attempt) return false;
        if (d.PlayingSince != 0 && !d.Finished)
            sync.FinishDefeat(d, "native-launch");
        return true;
    }

    private void FinishDefeat(DefeatSequence d, string reason)
    {
        d.Finished = true;
        d.NextSignal = 0;
        Logger.Information("[Defeat] complete seat={Seat} after={Elapsed}ms reason={Reason}",
            d.Net.id, Environment.TickCount64 - d.PlayingSince, reason);
    }

    private void TickPartyDefeat()
    {
        if (_defeat is not { } d || d.Restarting) return;
        var net = d.Net;
        if (!net.IsAlive || !ReferenceEquals(LobbySession.NetRef, net) || net.Attempt != d.Attempt ||
            !_localFakeDead || !SameRuntimeObject(me, d.Hero))
        {
            ResetPartyDefeat();
            return;
        }

        long now = Environment.TickCount64;
        if (net.IsHost && now >= d.NextSignal)
        {
            net.SendBallot(RunVotes.DefeatStart, 0, net.RunSeats());
            d.NextSignal = now + 1000;
        }
        if (!d.Prepared)
        {
            // Dispose co-op cinematics from the normal frame pump, never from
            // a hit callback. Give the engine a separate frame to release curCine.
            d.Prepared = true;
            d.PlayAfter = now + (net.IsHost ? 85 : 25);
            if (_spectatorPause is { destroyed: false } menu) menu.shouldClose = true;
            ClearReviveHints();
            DisposeAllRemoteDownedCines();
            StopLocalDeadCine();
            _automaticDownedSpectateActive = false;
            _spectatedRemoteCameraId = _spectatedCameraOrderIndex = 0;
            _cameraRefollowUntilTicks = 0;
            return;
        }

        if (d.PlayingSince == 0)
        {
            if (now < d.PlayAfter || Game.Class.ME is not { } game) return;
            if (game.wasModalPause) game.resume();
            if (_spectatorPause is { destroyed: false } && now - d.Started < 1000) return;

            d.PlayingSince = now;
            try
            {
                // Keep the real hero alive until synchronized teardown. Running
                // Hero.kill here would dispose the controller and cooldown list.
                var hero = d.Hero;
                hero.cancelVelocities();
                hero._targetable = false;
                _startingDefeatCine = true;
                hero.startDeathCine();
                hero.visible = false;
                Logger.Information("[Defeat] playing seat={Seat} cine={Cine}",
                    net.id, game.curCine?.GetType().Name);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "[Defeat] native cinematic failed");
            }
            finally { _startingDefeatCine = false; }
            return;
        }

        // A broken native queue must not strand a party. This limit is local;
        // no host timer cuts off another player's running cinematic.
        if (!d.Finished && now - d.PlayingSince >= 10_000)
            FinishDefeat(d, "watchdog");
        if (!d.Finished) return;

        if (!net.IsHost)
        {
            if (now >= d.NextSignal)
            {
                net.SendBallot(RunVotes.DefeatDone);
                d.NextSignal = now + 1000;
            }
            return;
        }

        d.Completed.Apply(1, net.RunSeats());
        if (!d.Completed.Passed) return;
        d.Restarting = true;
        Logger.Information("[Defeat] all finished seats={Seats}", d.Completed.Members);
        LobbySession.QueueHostRestart("all_players_downed");
    }
}

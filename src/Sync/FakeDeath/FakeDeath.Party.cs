using dc.cine;
using dc.en;
using dc.pr;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop;

internal static class DefeatTiming
{
    internal const int FallLimit = 3000;
    internal const int PartyLimit = 10000;
    internal const string Landing = "corpseStabilized";

    internal static bool CanRestart(bool localDone, bool allDone, long elapsed) =>
        localDone && (allDone || elapsed >= PartyLimit);
}

public partial class WorldSync
{
    // This state is local to one run. The host starts the cinematic; the last
    // native launch callback across all connected seats releases the restart.
    private sealed class DefeatSequence(NetNode net, Hero hero)
    {
        internal readonly NetNode Net = net;
        internal readonly int Attempt = net.Attempt;
        internal readonly Hero Hero = hero;
        internal readonly bool Richter = hero is dc.en.hero.Richter;
        internal readonly RunBallot Completed = new();
        internal readonly long Started = Environment.TickCount64;
        internal long PlayAfter, PlayingSince, NextSignal;
        internal bool Prepared, Finished, Restarting, RecoveredLanding, ReturnCommitted;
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
            if (!CoopParty.IsPlayer(net.id) || (party & (1 << (net.id - 1))) == 0) return;
            if (kind == RunVotes.DefeatStart)
                sync.BeginPartyDefeat(net);
            else if (kind == RunVotes.DefeatDone && sync._defeat is { Richter: true } visit &&
                     ReferenceEquals(visit.Net, net) && visit.Attempt == net.Attempt)
                visit.ReturnCommitted = true;
            return;
        }

        // The transport supplies the guest seat. A guest can never declare a wipe.
        if (kind != RunVotes.DefeatDone || !CoopParty.IsGuest(id) ||
            sync._defeat is not { Restarting: false } d ||
            !ReferenceEquals(d.Net, net) || d.Attempt != net.Attempt) return;
        d.Completed.Apply(id, net.RunSeats());
    }

    // RichterDeath requests LoadSave instead of NewGame. Let the native
    // script register its own userLoaded rewards before releasing the load.
    internal static bool InterceptDefeatLaunch(NetNode net, bool loadSave)
    {
        if (Instance is not { _defeat: { } d } sync || !ReferenceEquals(d.Net, net) ||
            d.Attempt != net.Attempt || (loadSave && !d.Richter)) return false;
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

    private void RecoverDefeatLanding(DefeatSequence d)
    {
        // Both death scripts wait here before the homunculus and game-over
        // title. Vanilla's long-fall callback skips a body without gravity.
        // Resume only this exact wait and leave the remaining events intact.
        if (d.RecoveredLanding || Game.Class.ME?.curCine is not HeroDeathBase { destroyed: false } cine ||
            cine is not (HeroDeath or HeroDeathDLCP or RichterDeath) || !SameRuntimeObject(cine.hero, d.Hero) ||
            cine.cm?.curQueue is not { length: > 0 } queue) return;
        var head = queue.getDyn(0);
        var step = head as virtual_f_s_t_ ?? (head as HaxeDynObj)?.ToVirtual<virtual_f_s_t_>();
        if (step?.s?.ToString() != DefeatTiming.Landing) return;
        d.RecoveredLanding = true;
        cine.cm.signal(DefeatTiming.Landing.AsHaxeString());
        Logger.Information("[Defeat] resumed stalled landing seat={Seat}", d.Net.id);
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
            d.NextSignal = now + 400;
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
                FinishDefeat(d, "start-failed");
            }
            finally { _startingDefeatCine = false; }
            return;
        }

        // One deadline covers both playing and collecting acknowledgements.
        // A lost completion or a guest that cannot enter the movie must not
        // keep the host on the death screen after its own movie has finished.
        long elapsed = now - d.Started;
        if (!d.Finished && elapsed >= DefeatTiming.PartyLimit)
            FinishDefeat(d, "watchdog");
        else if (!d.Finished && now - d.PlayingSince >= DefeatTiming.FallLimit)
            RecoverDefeatLanding(d);
        if (!d.Finished) return;

        if (!net.IsHost)
        {
            if (d.ReturnCommitted)
            {
                ReturnAfterRichterDefeat(d);
                return;
            }
            if (now >= d.NextSignal)
            {
                net.SendBallot(RunVotes.DefeatDone);
                d.NextSignal = now + 400;
            }
            return;
        }

        d.Completed.Apply(1, net.RunSeats());
        if (!DefeatTiming.CanRestart(d.Finished, d.Completed.Passed, elapsed)) return;
        d.Restarting = true;
        if (d.Completed.Passed)
            Logger.Information("[Defeat] all finished seats={Seats}", d.Completed.Members);
        else
            Logger.Warning("[Defeat] completion timeout missing={Seats}", d.Completed.Members & ~d.Completed.Votes);
        if (d.Richter && s_richterOrigin != null && ReferenceEquals(s_richterOwner, net))
        {
            // Unlike a new run this return keeps the same seed and attempt.
            // Release the guests on the existing reliable defeat channel.
            net.SendBallot(RunVotes.DefeatDone, d.Completed.Votes, d.Completed.Members);
            ReturnAfterRichterDefeat(d);
        }
        else LobbySession.QueueHostRestart("all_players_downed");
    }

    private void ReturnAfterRichterDefeat(DefeatSequence d)
    {
        d.Restarting = true;
        BeginRichterReturn(d.Net, s_richterOrigin);
        ResetFakeDeathState(unlockLocalHero: false, sendNetworkUpState: false);
        Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
        PrepareRemoteKingsForLevelTransition("richter-defeat");
        dc.Main.Class.ME.launchGame(new dc.LaunchMode.LoadSave(), null, null);
    }
}

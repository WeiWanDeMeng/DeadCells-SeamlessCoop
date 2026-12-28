using dc.hxd;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using dc.pr;
using dc.ui.pause;

namespace SeamlessCoop;

public partial class WorldSync
{
    internal static void AllowVictoryControls(dc.en.Mob? boss, NetNode net)
    {
        if (Instance is not { } sync || me == null) return;
        if (boss != null && (boss is not (dc.en.mob.boss.KingsHand or dc.en.mob.boss.Queen
            or dc.en.mob.boss.DookuBeast or dc.en.mob.boss.Collector) ||
            boss._level.game.isBossRush() || boss._level.game.isTraining())) return;
        // Remove the old camera/corpse before the end scene can grab focus.
        // The normal up-state packet will restore the teammate's live sprite.
        if (!sync._localFakeDead)
        {
            if (sync._remoteDowned.Count > 0) sync.DisposeAllRemoteDownedCines();
            return;
        }
        if (sync._spectatorPause is { destroyed: false } menu) menu.shouldClose = true;
        var landing = BeastRevivePoint(me, sync._localDownedX);
        sync.ResetFakeDeathState(unlockLocalHero: true, sendNetworkUpState: false,
            clearRemoteDownedTracking: false, clearDownedAnnouncements: false);
        if (landing is { } point)
        {
            me.cancelVelocities();
            SnapHeroToDownedPosition(me, point.X, point.Y);
        }
        RestoreReviveHealth(me);
        sync.SendLocalDownedState(net, isDowned: false, force: true);
        sync.Logger.Information("[Ending] victory revived player {Seat} hp={Life}/{Max}", net.id, me.life, me.maxLife);
    }

    private static void InstallRestartVote()
    {
        Hook__DefaultPause.__constructor__ += (orig, pause) =>
        {
            orig(pause);
            RunResume.WrapQuit(pause);
            if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true } net ||
                !LobbySession.IsInActualRun() || pause.btnRetry == null) return;

            // Both the mouse and the controller dispatch through the same option.
            // Vanilla's abandon callback stops music, saves, and skips Game.resume.
            for (int i = 0; i < pause.options.length; i++)
            {
                var row = pause.options.getDyn(i);
                var option = row as virtual_cb_inter_t_ ?? (row as HaxeDynObj)?.ToVirtual<virtual_cb_inter_t_>();
                if (option == null || !SameRuntimeObject(option.t, pause.btnRetry)) continue;
                option.cb = new HlAction(() =>
                {
                    if (pause.destroyed || !ReferenceEquals(net, LobbySession.NetRef)) return;
                    pause.shouldClose = true;
                    if (!EndingSync.Started && !IsMainLevelTransitionActive)
                        RunVotes.Vote(net, RunVotes.Restart);
                });
                break;
            }
        };
    }

    private DefaultPause? _spectatorPause;
    private bool _spectatorEscHeld;

    private void UpdateSpectatorMenu()
    {
        var game = Game.Class.ME;
        if (!_localFakeDead || game?.hero == null || EndingSync.Started)
        {
            _spectatorPause = null;
            _spectatorEscHeld = false;
            return;
        }
        bool down = Key.Class.isDown(27);
        bool open = down && !_spectatorEscHeld;
        _spectatorEscHeld = down;
        if (!open || game.paused || game.wasModalPause || _spectatorPause is { destroyed: false } ||
            (game.curCine is { destroyed: false } cine && !IsModFakeDeathCine(cine))) return;
        // Native pauseGameIfAvailable refuses a locked hero. Keep the spectator
        // controller locked and open only its normal pause menu.
        _spectatorPause = new DefaultPause();
        Logger.Information("[Downed] opened pause menu");
    }
}

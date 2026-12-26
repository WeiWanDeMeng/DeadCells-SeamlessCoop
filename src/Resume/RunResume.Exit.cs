using dc.hxd;
using dc.ui;
using dc.ui.pause;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.MultiplayerModUI.lifeUI;

namespace SeamlessCoop;

internal static partial class RunResume
{
    // Co-op keeps simulating even with ESC open and even when the host is
    // the only player left. Do not let a last projectile turn an already
    // confirmed quit into a wipe during the write or the title fade. This
    // never writes an invulnerability timer into the native save.
    internal static bool ProtectTransitionHero(dc.en.Hero hero)
    {
        if (_loading is { NativeWorld: { } world } loading && loading.Net == LobbySession.NetRef &&
            WorldSync.SameRuntimeObject(hero, world.hero) && RecoveryMasked()) return true;
        return _active is { Closed: false } a &&
            (a.Leave != null || a.ExitFadeUntil > 0 && Now < a.ExitFadeUntil ||
                a.EnterFadeUntil > 0 && Now < a.EnterFadeUntil && (a.RejoinShieldPending || RecoveryMasked())) &&
            a.Net == LobbySession.NetRef && WorldSync.SameRuntimeObject(hero, WorldSync.me);
    }

    // Wait only after the player confirms Quit. Opening ESC, cancelling the
    // dialog, and voting to restart must never discard the current run.
    internal static void WrapQuit(DefaultPause pause)
    {
        if (LobbySession.NetRef is not { IsAlive: true } net || !LobbySession.IsInActualRun() ||
            pause.options is not { length: > 0 } options) return;
        var row = options.getDyn(options.length - 1);
        var item = row as virtual_cb_inter_t_ ?? (row as HaxeDynObj)?.ToVirtual<virtual_cb_inter_t_>();
        if (item?.cb is not { } original || WorldSync.SameRuntimeObject(item.t, pause.btnRetry)) return;
        item.cb = new HlAction(() =>
        {
            original.Invoke();
            if (net != LobbySession.NetRef || _active is not { Closed: false } a || a.Net != net ||
                dc.Main.Class.ME?.children is not { } children) return;
            for (int i = children.length - 1; i >= 0; i--)
            {
                if (children.getDyn(i) is not Confirmation { destroyed: false } q || q.onValidate is not { } leave)
                    continue;
                var cancel = q.onCancel;
                var sound = q.validSfx;
                q.onValidate = new HlAction(() =>
                {
                    if (a != _active || !net.IsAlive || a.Closed ||
                        EndingSync.Started || WorldSync.PartyDefeatActive)
                    {
                        leave.Invoke();
                        return;
                    }
                    if (a.Leave != null) return;
                    if (dc.pr.Game.Class.ME?.hero is dc.en.hero.Richter)
                    {
                        // Native Richter is a temporary avatar. The party
                        // continues from the castle saved before the visit.
                        leave.Invoke();
                        return;
                    }
                    void FinishQuit()
                    {
                        a.ExitFadeUntil = Now + 2500;
                        try { leave.Invoke(); }
                        catch { a.ExitFadeUntil = 0; throw; }
                    }
                    a.Leave = FinishQuit;
                    a.SaveFailed = () =>
                    {
                        if (pause.destroyed) return;
                        // The original confirmation has closed with the pause
                        // menu still locked. Never leave it locked on timeout
                        // or silently skip a later save when the player retries.
                        void Stay()
                        {
                            if (pause.destroyed) return;
                            pause.locked = false;
                            cancel?.Invoke();
                        }
                        try
                        {
                            _ = new Confirmation(pause,
                                Tr.Of("合作进度未能保存。要保留上次保存并直接退出吗？", "Could not save progress. Quit with the previous save?", "Не удалось сохранить прогресс. Выйти с прошлым сохранением?").AsHaxeString(),
                                new HlAction(FinishQuit), new HlAction(Stay), Tr.Of("直接退出", "Quit anyway", "Выйти").AsHaxeString(),
                                Tr.Of("返回", "Back", "Назад").AsHaxeString(), sound);
                        }
                        catch
                        {
                            Stay();
                            throw;
                        }
                    };
                    a.ExitDeadline = Now + 7000;
                    a.ExitRetry = 0;
                    a.ExitAt = 0;
                    a.RetryCaptureAt = 0;
                    a.Departure = Guid.Empty;
                    a.LeavingCopy = null;
                    if (net.IsHost)
                    {
                        CancelRound(a);
                        a.Next = 0;
                    }
                    Log?.Information("[Resume] Confirmed exit, saving {Scope}", net.IsHost ? "team" : "character");
                    MultiplayerUI.PushSystemMessage(Tr.Of("正在保存合作进度…", "Saving co-op progress...", "Сохранение прогресса..."), 2, 0.25);
                    TickExit(a);
                });
                return;
            }
        });
    }

    private static void Saved(Active a)
    {
        if (a.Leave != null && a.ExitAt == 0) a.ExitAt = Now + 160;
    }

    private static void TickExit(Active a)
    {
        if (a.Leave is not { } leave) return;
        if (a.ExitAt > 0 && Now >= a.ExitAt || a.Closed)
        {
            a.Leave = null;
            a.SaveFailed = null;
            leave();
            return;
        }
        if (Now >= a.ExitDeadline)
        {
            a.Leave = null;
            var prompt = a.SaveFailed;
            a.SaveFailed = null;
            a.LeavingCopy = null;
            if (a.Net.IsHost)
            {
                CancelRound(a);
                a.Next = a.Members[a.Net.Account].Point == Guid.Empty ? Now + 2000 : long.MaxValue;
            }
            Log?.Warning("[Resume] Group save on exit timed out");
            prompt?.Invoke();
            return;
        }
        if (a.Net.IsHost || a.ExitAt > 0 || a.ExitRetry > Now || a.Incarnation == Guid.Empty ||
            a.HostClosingUntil > Now || a.WaitForWorld != Guid.Empty) return;
        if (a.Departure == Guid.Empty)
        {
            // A guest leaving while the others are fighting should not make
            // every other player serialize their world in the middle of a hit.
            a.ExitRetry = Now + 300;
            if (dc.pr.Game.Class.ME is not { } game || Capture(a, game, Guid.NewGuid()) is not { } copy) return;
            RunFiles.RecordExchange(a.File, copy);
            a.LeavingCopy = copy;
            a.Departure = copy.Image.Point;
        }
        a.ExitRetry = Now + 1250;
        a.Net.SendResume(new(ResumeOp.Depart, a.Stamp, a.Departure) { Incarnation = a.Incarnation, Map = a.Map });
    }
}

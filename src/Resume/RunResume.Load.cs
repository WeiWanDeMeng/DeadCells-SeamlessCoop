using dc;
using dc.pr;
using ModCore.Utilities;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;
using File = System.IO.File;

namespace SeamlessCoop;

internal static partial class RunResume
{
    private sealed class Loading(NetNode net, RunCopy copy, ResumeNotice go, RunMember[] party)
    {
        internal readonly NetNode Net = net;
        internal readonly RunCopy Copy = copy;
        internal readonly ResumeNotice Go = go;
        internal readonly RunMember[] Party = party;
        internal readonly long Until = Now + 60000;
        internal readonly string Marker = RunFiles.PathFor(copy.Image.Slot) + ".loading";
        internal bool Read;
        internal Game? NativeWorld;
        internal RunImage? Visit;
        internal bool Placed;
        internal bool Failed;
        internal bool CatchUp;
        internal bool Applied;
        internal bool Scene;
        internal bool Launching;
        internal bool InReader;
        internal long Ready;
    }

    private static Loading? _loading;
    internal static bool Restoring => _loading != null;
    internal static bool WaitingForWorld => Restoring || _active is { } a && a.WaitForWorld != Guid.Empty;

    // The native game resumes AI and unlocks input while the screen is
    // still fading in. Follow that one fade, not delayed network messages.
    private static bool RecoveryMasked() =>
        Main.Class.ME is { } main && (main.isLoading || main.mask is { visible: true, alpha: > 0 });

    private static void TickEntryFade(Active a)
    {
        if (Now < a.EnterFadeUntil && RecoveryMasked()) return;
        a.EnterFadeUntil = 0;
        if (!a.RejoinShieldPending) return;
        a.RejoinShieldPending = false;
        if (!a.Closed && a.Leave == null && a.Net == LobbySession.NetRef && a.Net.IsAlive &&
            a.Stamp.Attempt == a.Net.Attempt && Game.Class.ME?.hero is { } hero)
            WorldSync.GiveRecoveryShield(hero);
    }

    internal static void Install()
    {
        // The manager serializes its phase but rediscovers the Beast from
        // the class bucket. During full-game reload that bucket can be empty
        // until after postDeserialize has set up gravity and the backdrop.
        dc.en.Hook_DookuManager.postDeserialize += (orig, manager) =>
        {
            if (Restoring && manager.phase == 1 && manager.dookuBeast == null &&
                manager._level is { boss: dc.en.mob.boss.DookuBeast { destroyed: false } beast } arena &&
                arena.map?.id?.ToString() == "DookuArena" && WorldSync.SameRuntimeObject(beast._level, arena))
                manager.dookuBeast = beast;
            orig(manager);
        };
        Hook_Main.getGame += (orig, main, mode) =>
        {
            if (_loading is not { Read: false } state || mode is not LaunchMode.LoadSave)
                return orig(main, mode);
            state.Launching = true;
            try { return orig(main, mode); }
            finally { state.Launching = false; }
        };
        dc.tool.Hook__Save.tryLoad += orig =>
        {
            if (_loading is not { Launching: true, Read: false } state) return orig();
            state.InReader = true;
            try
            {
                var user = orig();
                if (!state.Read || user?.mainGame?.data == null)
                {
                    state.Failed = true;
                    Log?.Error("[Resume] Native reader rejected full-game record");
                }
                else
                {
                    state.NativeWorld = user.mainGame;
                    // Timed doors consult gameTimeS as soon as they start
                    // ticking. An older guest floor save can predate the limit.
                    if (!state.Net.IsHost && state.Go.ElapsedSeconds is double elapsed)
                        user.mainGame.data.gameTimeS = elapsed;
                    if (user.mainGame.curLevel != null)
                        RestoreConsumed(user.mainGame, state.Copy.Image, beforeGraphics: true);
                }
                return user!;
            }
            catch
            {
                state.Failed = true;
                throw;
            }
            finally { state.InReader = false; }
        };
    }

    internal static byte[]? TakeNative(int slot)
    {
        if (_loading is not { InReader: true, Read: false } state || state.Copy.Image.Slot != slot ||
            state.Net != LobbySession.NetRef || Slot != slot) return null;
        state.Read = true;
        Log?.Information("[Resume] Reading local copy slot={Slot} point={Point}", slot, state.Copy.Image.Point);
        return state.Copy.Native;
    }

    private static void SaveOnDisconnect(Active a)
    {
        if (Restoring || a.Net != LobbySession.NetRef || a.ExitAt > 0 || a.Slot != Slot ||
            Game.Class.ME is not { } game || WorldSync.PartyDefeatActive || a.Map <= 0 || a.Host == 0) return;
        try
        {
            // The committed group point stays usable even if this player quits
            // without the others. Live rejoins prefer their most recent local
            // inventory, whereas a new lobby uses the exact agreed reference.
            var copy = Capture(a, game, Guid.NewGuid());
            if (copy == null) return;
            RunFiles.Write(a.File + RunFiles.Live, copy);
            Log?.Information("[Resume] Saved exit point {Point}", copy.Image.Point);
        }
        catch (Exception ex) { Report(ex, "leave"); }
    }

    private static void Load(NetNode net, RunCopy saved, ResumeNotice go, RunMember[] party)
    {
        if (Restoring || net != LobbySession.NetRef || saved.Image.Slot != Slot ||
            saved.Image.Owner != net.Account || saved.Image.Stamp != go.Stamp) return;
        var state = new Loading(net, saved, go, party);
        var image = saved.Image;
        _loading = state;
        _active = null;
        _automatic = null;
        ClearFloor();
        try
        {
            LobbySession.DisarmMultiplayerSaveGuard();
            // Loading a full game through the title skips loadMainLevel.
            // Forget the previous Game's minimum enemy count: the seed can
            // legitimately match while defeated enemies are now absent.
            MobSync.ResetForFullGameDispose("continue_full_game");
            WorldSync.Instance!.PrepareForContinueLaunch();
            WorldSync.ClearRichterReturn();
            net.RestoreAttempt(image.Stamp.Attempt, go.ExitSequence);
            RunLaunchCoordinator.AdoptSavedRun(image, net.IsHost);
            GameDataSync.PrepareResume(image with { BossCells = go.BossCells }, net);
            LobbySession.BeginRestore(image);
            Log?.Information("[Resume] Loading seat={Seat} from={Level} to={Destination} attempt={Attempt}",
                net.id, image.Level, go.Level, image.Stamp.Attempt);
            Main.Class.ME.launchGame(new LaunchMode.LoadSave(), null, 0.8);
        }
        catch
        {
            state.Failed = true;
            throw;
        }
    }

    private static void FinishMarker(Loading state)
    {
        try
        {
            if (state.Failed)
                RunFiles.AtomicWrite(state.Marker,
                    System.Text.Encoding.UTF8.GetBytes("failed:" + state.Copy.Image.Point.ToString("N")));
            else File.Delete(state.Marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Report(ex, "load marker"); }
    }

    private static void Abort(Loading state, string reason)
    {
        Log?.Error("[Resume] Cancelling recovery ({Reason})", reason);
        _loading = null;
        FinishMarker(state);
        if (state.Net != LobbySession.NetRef) return;
        WorldSync.FinishRemoteKingLevelTransition();
        if (state.Net.IsHost)
        {
            LobbySession.HandleWorldExit();
            LobbySession.ForceExitToMainMenu();
        }
        else LobbySession.AbortClientWorldSync(reason);
    }

    private static void TickLoad()
    {
        if (_loading is not { } state) return;
        if (state.Failed || Now >= state.Until || state.Net != LobbySession.NetRef)
        {
            Abort(state, "native save did not load");
            return;
        }
        var game = Game.Class.ME;
        if (!state.Read || state.InReader || game?.curLevel?.map == null || game.controller == null ||
            game.hero is not { destroyed: false, cd: not null, inventory: not null } hero ||
            !WorldSync.SameRuntimeObject(hero._level, game.curLevel) ||
            !WorldSync.SameRuntimeObject(game, game.user?.mainGame)) return;
        // A late Level.onDispose from the title screen may have detached the
        // avatars *after* PrepareForContinueLaunch. LoadSave never fires the
        // normal level-ready callback. Release only for the exact game just
        // read, never while advancing it to the host's next biome.
        if (WorldSync.IsMainLevelTransitionActive &&
            (state.CatchUp || !WorldSync.SameRuntimeObject(game, state.NativeWorld) ||
             !WorldSync.FinishLoadedWorldTransition(game))) return;
        if (state.Ready == 0)
        {
            // Native reload rebuilds cooldowns after tryLoad. A newer
            // personal record already owns the HP and return position.
            if (state.Copy.Image.Character != null && !state.CatchUp)
                Ghost.FatalFallRecovery.LeaveDownedState(hero);
            state.Ready = Now + 200;
        }
        if (Now < state.Ready) return;
        var net = state.Net;
        var go = state.Go;
        var image = state.Copy.Image;
        var root = NativeCheckpoint.Floor(game.curLevel);
        var map = MobSync.ComputeLevelIdentityToken(root);
        var level = root.map.id?.ToString();
        if (!state.CatchUp && (level != image.Level || map != image.Map))
        {
            Abort(state, "native level or generation mismatch");
            return;
        }
        if (!state.Applied)
        {
            try { RestoreCharacter(game, image); }
            catch (Exception ex)
            {
                Report(ex, "restore inventory");
                Abort(state, "personal inventory did not load");
                return;
            }
            state.Applied = true;
        }
        if (go.Map != map || go.Level != level)
        {
            if (state.CatchUp) return;
            if (net.IsHost || image.Map == go.Map || go.Level == level ||
                go.Level == "Challenge" || string.IsNullOrWhiteSpace(go.Level) ||
                !go.Level.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                Abort(state, "invalid catch-up destination");
                return;
            }
            if (game.curCine != null) return;
            if (go.Level == "RichterCastle")
            {
                if (level is not ("DookuCastle" or "DookuCastleHard"))
                {
                    Abort(state, "missing castle for Richter return");
                    return;
                }
                WorldSync.BeginRichterVisit(net, level);
            }
            Log?.Information("[Resume] Advancing returning hero to {Destination}", go.Level);
            state.CatchUp = true;
            state.Ready = Now + 1000;
            WorldSync.PrepareRemoteKingsForLevelTransition("resume-catchup");
            dc.cine._LevelTransition.s_goto(go.Level.AsHaxeString());
            return;
        }
        if (state.CatchUp && level == "RichterCastle")
        {
            if (!WorldSync.EnsureRichterReturn(net, state.Copy))
            {
                Abort(state, "no local return point for Richter");
                return;
            }
            if (hero is not dc.en.hero.Richter || game.curCine is { destroyed: false }) return;
            if (!state.Placed)
            {
                state.Visit = RunFiles.VisitingHero(RunFiles.PathFor(image.Slot), image, go);
                if (state.Visit != null)
                {
                    try { RestoreCharacter(game, state.Visit); }
                    catch (Exception ex)
                    {
                        Report(ex, "restore Richter");
                        Abort(state, "could not restore temporary hero");
                        return;
                    }
                }
            }
            image = state.Visit ?? image;
        }
        if (!state.Placed)
        {
            state.Placed = true;
            try
            {
                var before = game.curLevel;
                RestorePosition(game, image, go);
                if (!WorldSync.SameRuntimeObject(before, game.curLevel))
                {
                    state.Ready = Now + 150;
                    return;
                }
            }
            catch (Exception ex)
            {
                Report(ex, "restore room");
                Abort(state, "could not restore player room");
                return;
            }
        }
        if (!net.IsHost && go.Encounter.Length > 0)
        {
            // Only this recovering seat goes through its missing local setup.
            // Keep it outside the voting/cinematic barrier while the other
            // players continue fighting. Never restart a completed encounter.
            if (!state.Scene)
            {
                if (!WorldSync.Instance!.JoinEncounter(game, go.Encounter)) return;
                state.Scene = true;
            }
            if (game.curCine is { destroyed: false }) return;
            if (image.Character is { Flawless: false } p && p.Map == map)
                hero.noDamageDuringBossBattle = false;
        }
        var a = new Active(net, image.Stamp, image.Launch, image.Slot, image.Host, go.Incarnation, state.Party)
        {
            Map = map, StableAt = Now + 350, Next = state.CatchUp ? Now : long.MaxValue, Revision = go.Revision,
            CompletedEncounter = go.Encounter.StartsWith('!') ? go.Encounter : "",
            PendingGiant = net.IsHost ? image.Giant : null,
            VisitingRichter = hero is dc.en.hero.Richter, RichterReturn = go.RichterReturn,
            Anchor = net.IsHost ? null : state.Copy
        };
        var world = WorldSync.Instance!;
        try
        {
            world.RestoreTower(game, net, map, go.Tower);
            world.ResumeLoadedGame(game, net, image, state.CatchUp, go);
            BeginFloor(map);
            RestoreFixtures(map, go.Fixtures!, net.IsHost);
            SharedDrops.RestoreOffers(net, image.Stamp, map, go.Ground!);
        }
        catch (Exception ex)
        {
            Report(ex, "restore world");
            Abort(state, "could not restore world bindings");
            return;
        }
        // Arm once per accepted live return, after restoring the actual body.
        // A spectator waits for a rescue. Loading a checkpoint as a party
        // and retransmitting Loaded/CatchUp must not grant another shield.
        a.RejoinShieldPending = go.Rejoin && !net.IsHost && !WorldSync.IsLocalPlayerDowned();
        if (a.RejoinShieldPending || RecoveryMasked()) a.EnterFadeUntil = Now + 3000;
        _active = a;
        a.PublishAdmission();
        _loading = null;
        FinishMarker(state);
        if (net.IsHost)
        {
            a.Joining.Clear();
            foreach (var seat in net.GuestList().Keys)
            {
                // A missing teammate may reconnect directly while the host
                // is still loading. They never received the lobby Check and
                // need a separate ticket before they can accept a Go.
                if (net.WaitingForHero(seat))
                {
                    Connected(net, seat);
                    continue;
                }
                var req = Returns[seat] = new(go.Token, go.Level) { Go = go };
                a.Joining[seat] = req.Until;
            }
        }
        else
        {
            a.WaitForWorld = go.Token;
            a.SendLoadedAt = Now + 1000;
            a.LoadedDeadline = Now + ReturnWindow(go.Level) + 5000;
            net.SendResume(new(ResumeOp.Loaded, a.Stamp, go.Token) { Map = map });
        }
        Log?.Information("[Resume] Active seat={Seat} level={Level} map={Map} life={Life} cells={Cells} money={Money} down={Down}",
            net.id, level, map, hero.life, hero.cells, game.data.money, WorldSync.IsLocalPlayerDowned());
        MultiplayerUI.PushSystemMessage(go.Rejoin ? Tr.Of("已重新连接队伍", "Reconnected to the party", "Вы вернулись в команду") : Tr.Of("已继续上次的合作", "Last run resumed", "Прошлый забег продолжен"), 3, 1);
    }

    private static void Reconcile(Active a, ResumeNotice note)
    {
        // Account for play during loading, without touching the native
        // pause rules or syncing the clock every frame in ordinary play.
        if (!a.Net.IsHost && note.ElapsedSeconds is double elapsed && Game.Class.ME?.data is { } data)
            data.gameTimeS = elapsed;
        if (note.Tower != null && Game.Class.ME is { } game)
            WorldSync.Instance?.RestoreTower(game, a.Net, a.Map, note.Tower);
        if (note.Collector != null && !a.Net.IsHost && Game.Class.ME?.curLevel is { } observatory)
            note.Collector.Restore(observatory,
                a.Anchor?.Image.Character is { UsedElixir: true } hero && hero.Map == note.Map);
        MobSync.PruneMissedDeaths(a.Map, note.Living!);
        if (note.HandWave is int wave && !a.Net.IsHost && Game.Class.ME?.curLevel is { } arena)
            MobSync.RestoreHandWave(arena, wave);
        if (note.Castle != null) MobSync.RestoreCastleSeals(a.Net, a.Map, note.Castle);
        if (note.Fixtures != null) RestoreFixtures(a.Map, note.Fixtures, false);
        if (note.Ground != null) SharedDrops.ReconcileOffers(a.Net, a.Stamp, a.Map, note.Ground);
    }
}

public partial class WorldSync
{
    internal static bool FinishLoadedWorldTransition(Game game)
    {
        if (s_nativeMainLevelDepth != 0 || s_activateSubLevelRuntimeHookDepth != 0 ||
            s_richterDestination != null || game.curCine is dc.cine.LevelTransition or dc.cine.ExitLevelStairs)
            return false;
        FinishRemoteKingLevelTransition();
        return true;
    }

    internal static RunPosition? ResumeBody(Game game) =>
        Instance is { _localFakeDead: true, _bodyRoom: >= 0, _bodyLevel: { destroyed: false } body } w &&
        SameRuntimeObject(body.game, game) && MobSync.ComputeLevelIdentityToken(NativeCheckpoint.Floor(body)) ==
            MobSync.ComputeLevelIdentityToken(NativeCheckpoint.Floor(game.curLevel))
            ? new(w._bodyRoom, w._localDownedX, w._localDownedY, NativeCheckpoint.InRift(body)) : null;

    internal void ResumeLoadedGame(Game active, NetNode net, RunImage image, bool advanced, ResumeNotice go)
    {
        game = active;
        me = active.hero;
        ResetFakeDeathState(true, false);
        FinishRemoteKingLevelTransition();
        if (!advanced && !net.IsHost) GiantWindow.Restore(active.curLevel, null);
        if (!advanced) MobSync.RestoreBindings(active, image, net.IsHost, go.Living!);
        if (!advanced && image.Level == "Castle")
            MobSync.RestoreCastleRooms(active, net, image);
        CompleteHeroLevelChange();
        // A missing local intro may just have granted the rescue again.
        if (!net.IsHost && go.Encounter == "roomQueen")
            RunResume.RestoreQueenRescue(active, image.Character, go.Map);
        // Queen.initGfx unconditionally loops the entrance pose on reload.
        // A live Queen has already played her intro. Let her state animations
        // resume (including massivecuts) without restarting her skills/phase.
        if (!advanced && go.Encounter == "roomQueen" &&
            active.curLevel.boss is dc.en.mob.boss.Queen { destroyed: false, ready: true, life: > 0 } queen &&
            queen.spr?.groupName?.ToString() == "introLoop0")
            queen.spr.get_anim()?.stopWithStateAnims();
        SendEquippedWeapons(me.inventory);
        if (!LobbySession.IsInActualRun()) LobbySession.MarkInRun();
        SharedProgress.StartPlaying(active.user);
        int spent = active.user.userStats?.cellsSpent ?? 0;
        int available = image.AvailableCells(me.cells, spent,
            spent > image.CellsSpent ? RunFiles.ReadSolo(RunFiles.PathFor(image.Slot)) : null);
        if (available < me.cells)
        {
            Logger.Information("[Resume] Accounted for {Count} cells invested since checkpoint", me.cells - available);
            active.data.cells = me.cells = available;
        }
        if (image.Downed || image.IsDown)
        {
            // A suspended body was deliberately saved without gravity or
            // controls. Do not capture those values as its normal state.
            Ghost.FatalFallRecovery.LeaveDownedState(me);
            me.hasGravity = true;
            me.cancelVelocities();
            me.cancelSkillControlLock();
            me.unlockControls();
            me._targetable = true;
            SetCoopHeroVisibility(me, true);
            if (image.ArrivesDowned(go))
                EnterLocalFakeDeath(me, net);
            else
            {
                // A completed rescue already restored health. The guest may
                // have been hit since then, so keep the latest recorded HP.
                if (image.IsDown) RestoreReviveHealth(me);
                SendLocalDownedState(net, isDowned: false, force: true);
            }
        }
        RequestLocalCameraRefollow("resume");
    }
}

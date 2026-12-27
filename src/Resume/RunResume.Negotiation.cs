using dc.pr;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

internal static partial class RunResume
{
    private sealed class Offer(NetNode net, RunCopy copy, RunMember[] party, Dictionary<int, RunGreeting> guests)
    {
        internal readonly NetNode Net = net;
        internal readonly RunCopy Copy = copy;
        internal readonly RunMember[] Party = party;
        internal readonly Dictionary<int, RunGreeting> Guests = guests;
        internal readonly Guid Token = Guid.NewGuid();
        internal readonly Guid Incarnation = Guid.NewGuid();
        internal readonly Dictionary<int, int> Ready = [];
        internal readonly HashSet<int> Downed = [];
        internal readonly long Until = Now + 15000;
        internal long SendAt;
    }

    private sealed record Prepared(NetNode Net, RunCopy Copy, ResumeNotice Request, long Until);
    // Dracula's two scripted transitions can occupy almost the entire
    // normal 40 s handshake. Bound the extra time to this level only.
    private static int ReturnWindow(string? level) => level == "DookuArena" ? 70000 : 40000;

    private sealed class ReturnRequest(Guid token, string? level)
    {
        internal readonly Guid Token = token;
        internal long SendAt;
        internal long Until = Now + ReturnWindow(level);
        internal long ReadingUntil;
        internal int Map;
        internal ResumeNotice? Go;
    }

    private static Offer? _hosting;
    private static Prepared? _guest;
    private static readonly Dictionary<int, ReturnRequest> Returns = new();
    internal static bool Negotiating => _hosting != null || _guest != null || Restoring;

    internal static RunMember[] Remap(RunImage saved, IReadOnlyDictionary<int, RunGreeting> guests)
    {
        // The order in which Steam friends join a new lobby is irrelevant.
        // Only the account + selected slot identify a returning character.
        var result = new List<RunMember> { saved.Party.Single(m => m.Seat == 1) };
        var free = new Queue<int>(Enumerable.Range(2, CoopParty.Capacity - 1).Except(guests.Keys));
        foreach (var old in saved.Party.Where(m => m.Seat > 1))
        {
            int id = guests.FirstOrDefault(x => x.Value.Account == old.Account && x.Value.Slot == old.Slot).Key;
            result.Add(old with { Seat = id > 0 ? id : free.Dequeue() });
        }
        return result.ToArray();
    }

    internal static string[] RemapDrops(RunImage saved, RunMember[] party)
    {
        var seats = saved.Party.ToDictionary(m => m.Seat, m => party.Single(p => p.Account == m.Account).Seat);
        return saved.Ground.Select(wire => DropEvent.Parse(wire) is { Op: DropOp.Offer } offer &&
            seats.TryGetValue(offer.Seat, out int seat) && offer.Seat != seat
                ? (offer with { Seat = seat }).Pack() : wire).ToArray();
    }

    internal static void Continue(NetNode net, TitleScreen screen)
    {
        if (Negotiating || LobbySession.NetRef != net || !net.IsHost || !LobbySession.AllPlayersReady()) return;
        try
        {
            var saved = RunFiles.Read(RunFiles.PathFor(Slot), net.Account, Slot);
            if (saved == null || !Compatible(net, saved.Image) || !TryPrepareReader(saved))
            {
                LobbySession.ResumeError(Tr.Of("请检查存档栏位、游戏版本和恢复点，并确认存档目录可写。", "Check your slot, game version, checkpoint and access to the save folder.", "Проверьте слот, версию игры, точку сохранения и доступ к папке save."));
                return;
            }
            var guests = net.GuestList();
            _hosting = new(net, saved, Remap(saved.Image, guests), guests);
            Log?.Information("[Resume] Checking party for {Point}", saved.Image.Point);
            LobbySession.RequestLobbyMenuRefresh();
        }
        catch (Exception ex) { Report(ex, "continue"); }
    }

    private static bool TryPrepareReader(RunCopy saved)
    {
        try
        {
            var image = saved.Image;
            if (image.Custom) _ = CustomRules.Read(image.CustomWorld!);
            var path = RunFiles.PathFor(image.Slot);
            if (RunFiles.BlockedLoad(path, image.Point, automatic: false) || !NativeCheckpoint.CanRead(saved.Native))
                return false;
            RunFiles.MarkLoading(path, image.Point);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Warning(ex, "[Resume] Cannot prepare local recovery record");
            return false;
        }
    }

    private static void CancelPreparation(RunCopy? copy)
    {
        if (copy == null) return;
        try { RunFiles.CancelLoading(RunFiles.PathFor(copy.Image.Slot), copy.Image.Point); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Report(ex, "cancel preparation"); }
    }

    private static void ClearNegotiation(NetNode? net = null)
    {
        if (_hosting is { } h && (net == null || h.Net == net))
        {
            _hosting = null;
            CancelPreparation(h.Copy);
        }
        if (_guest is { } g && (net == null || g.Net == net))
        {
            _guest = null;
            CancelPreparation(g.Copy);
        }
        if (_loading is { } state && (net == null || state.Net == net))
        {
            FinishMarker(state);
            _loading = null;
        }
        Returns.Clear();
    }

    private static void CancelOffer(string reason)
    {
        if (_hosting is not { } h) return;
        _hosting = null;
        CancelPreparation(h.Copy);
        h.Net.SendResume(new(ResumeOp.Cancel, h.Copy.Image.Stamp, h.Token));
        Log?.Warning("[Resume] Start cancelled: {Reason}", reason);
        LobbySession.ResumeError(reason);
    }

    private static void TickNegotiation()
    {
        TryAutomatic();
        if (_loading != null) { TickLoad(); return; }
        if (_guest != null && Now >= _guest.Until)
        {
            CancelPreparation(_guest.Copy);
            _guest = null;
            LobbySession.ResumeError(Tr.Of("等待房主确认超时，已保留原恢复点。", "The host did not respond in time. Your checkpoint is safe.", "Хост не ответил вовремя. Точка сохранения цела."));
        }
        if (_hosting is not { } h || Now < h.SendAt) return;
        h.SendAt = Now + 750;
        var image = h.Copy.Image;
        var net = h.Net;
        var online = net.GuestList();
        if (Now >= h.Until || net != LobbySession.NetRef || !Compatible(net, image) ||
            !LobbySession.AllPlayersReady() || online.Count != h.Guests.Count ||
            online.Any(x => !h.Guests.TryGetValue(x.Key, out var member) ||
                member.Connection != x.Value.Connection || member.Slot != x.Value.Slot || member.Account != x.Value.Account))
        {
            CancelOffer(Tr.Of("队员、存档或准备状态发生变化。请确认后重试。", "Players, slots or ready states changed. Please try again.", "Изменились игроки, слоты или готовность. Попробуйте еще раз."));
            return;
        }
        if (!online.Keys.All(h.Ready.ContainsKey))
        {
            foreach (var id in online.Keys.Where(x => !h.Ready.ContainsKey(x)))
            {
                var who = h.Party.Single(m => m.Seat == id);
                net.SendResume(new(ResumeOp.Check, image.Stamp, h.Token)
                {
                    Slot = who.Slot, Host = image.Host, Point = who.Point, Incarnation = h.Incarnation,
                    Map = image.Map, Rift = image.Rift, Level = image.Level, ExitSequence = image.ExitSequence,
                    Encounter = image.Level == "Throne" ? image.Encounter : "",
                    RichterReturn = image.RichterReturn,
                    OfflineWorld = who.OfflineWorld,
                    OfflinePoint = who.OfflinePoint
                }, id);
            }
            return;
        }
        // A downed host can continue with any surviving teammate, but if
        // everyone selected a body the very first tick would retire the save.
        if (image.IsDown && online.Keys.All(h.Downed.Contains))
        {
            CancelOffer(Tr.Of("当前队员恢复后都将处于倒地状态，请邀请一名能以存活状态进入的队友再继续。", "Everyone would be downed. Invite a teammate who was still alive.", "Все будут без сознания. Пригласите игрока, который был жив."));
            return;
        }
        net.RestoreMapCache(image);
        foreach (int id in online.Keys)
            if (h.Ready[id] != image.Map && !net.SendMapToReturning(id, image.Level, image.Stamp.Attempt))
            {
                CancelOffer(Tr.Of("上次关卡生成信息不完整，已取消续玩。", "The saved level data is incomplete, so the run cannot continue.", "Данные уровня неполные, продолжить нельзя."));
                return;
            }
        var go = new ResumeNotice(ResumeOp.Go, image.Stamp, h.Token)
        {
            Point = image.Point, Incarnation = h.Incarnation, Host = image.Host, Map = image.Map,
            Level = image.Level, BossCells = image.BossCells, ExitSequence = image.ExitSequence,
            Revision = image.Revision, Living = MobSync.SavedLiving(image.MobBindings),
            ElapsedSeconds = image.ElapsedSeconds,
            Tower = image.Tower, Rift = image.Rift, RichterReturn = image.RichterReturn,
            Ground = RemapDrops(image, h.Party), Fixtures = image.Fixtures, Encounter = image.Encounter
        };
        net.PublishEnemyHealth(image.Launch.EnemyHealth);
        CoopAssist.LockForResume(net, image.Launch.Assist);
        net.SetAdmission(new(image.Stamp, h.Party));
        net.SendResume(go);
        _hosting = null;
        Load(net, h.Copy, go, h.Party);
    }

    internal static void Connected(NetNode net, int seat)
    {
        if (!net.IsHost || _active is not { } a || a.Net != net || a.Closed ||
            !net.GuestList().TryGetValue(seat, out var connected) ||
            !a.Members.TryGetValue(connected.Account, out var original) || original.Seat != seat ||
            original.Slot != connected.Slot || connected.Stamp != a.Stamp) return;
        CancelRound(a);
        a.Returned.Remove(seat);
        var request = Returns[seat] = new(Guid.NewGuid(), Game.Class.ME?.curLevel?.map?.id?.ToString());
        a.Joining[seat] = request.Until;
        Log?.Information("[Resume] Reclaiming seat {Seat}", seat);
    }

    private static void TickReturning(Active a, Game game)
    {
        if (a.Joining.Count == 0) return;
        foreach (int id in a.Joining.Keys.ToArray())
        {
            if (!Returns.TryGetValue(id, out var r) || !a.Net.IsHostClientHandshakeComplete(id) ||
                Now >= r.Until || r.Go != null && r.Go.Map != a.Map)
            {
                if (r != null && a.Net.IsHostClientHandshakeComplete(id))
                {
                    a.Net.SendResume(new(ResumeOp.Cancel, a.Stamp, r.Token), id);
                    a.Net.DeclineReturn(id);
                }
                a.Joining.Remove(id);
                Returns.Remove(id);
                continue;
            }
            if (Now < r.SendAt) continue;
            r.SendAt = Now + 1100;
            if (r.Go != null)
            {
                a.Net.SendResume(r.Go, id);
                continue;
            }
            if (!SafeForReturn(game)) continue;
            if (r.Map == 0)
            {
                var m = a.Members.Values.Single(member => member.Seat == id);
                a.Net.SendResume(new(ResumeOp.Check, a.Stamp, r.Token)
                {
                    Slot = m.Slot, Host = a.Host, Point = a.Exchanges.GetValueOrDefault(id, m.Point), Incarnation = a.Incarnation,
                    Map = a.Map, Rift = NativeCheckpoint.Rift(game.curLevel), ExitSequence = a.Net.LastExitSequence,
                    RichterReturn = a.RichterReturn,
                    Level = NativeCheckpoint.Floor(game.curLevel).map.id.ToString(), Rejoin = true,
                    OfflineWorld = a.Exchanges.ContainsKey(id) ? Guid.Empty : m.OfflineWorld,
                    OfflinePoint = a.Exchanges.ContainsKey(id) ? Guid.Empty : m.OfflinePoint
                }, id);
                continue;
            }
            var level = NativeCheckpoint.Floor(game.curLevel).map.id.ToString();
            if (a.Map != r.Map && !a.Net.SendMapToReturning(id, level, a.Stamp.Attempt)) continue;
            r.Go = new(ResumeOp.Go, a.Stamp, r.Token)
            {
                Host = a.Host, Incarnation = a.Incarnation, Map = a.Map, Level = level, Rejoin = true,
                RichterReturn = a.RichterReturn,
                BossCells = game.user.bossRuneActivated, ExitSequence = a.Net.LastExitSequence, Revision = a.Revision,
                Living = MobSync.CurrentLiving(a.Map), Ground = SharedDrops.OpenOffers(a.Net, a.Map),
                ElapsedSeconds = game.data.gameTimeS,
                Tower = TowerCheckpoint.Capture(game, a.Net), Rift = NativeCheckpoint.Rift(game.curLevel),
                Fixtures = SavedFixtures(a.Map), Encounter = a.Encounter(game.curLevel)
            };
            if (r.Go.Living == null) { r.Go = null; continue; }
            r.ReadingUntil = Now + 10000;
            a.Net.SendResume(r.Go, id);
        }
    }

    // Go already told this seat to open the old level. Let Loaded arrive
    // before publishing the next door commit, so the normal carry/vote
    // logic sees its actual downed state. Never wait for a missing guest,
    // a pending invitation, or a stalled reader indefinitely.
    internal static bool ReturningToThisFloor(NetNode net)
    {
        if (_active is not { Closed: false } a || a.Net != net || a.Joining.Count == 0) return false;
        foreach (int seat in a.Joining.Keys)
            if (Returns.TryGetValue(seat, out var r) && r.Go is { Rejoin: true } go && go.Map == a.Map &&
                Now < r.ReadingUntil && Now < r.Until && net.WaitingForHero(seat) &&
                net.IsHostClientHandshakeComplete(seat)) return true;
        return false;
    }

    private static bool SafeForReturn(Game game) =>
        !WorldSync.IsMainLevelTransitionActive && !WorldSync.PartyDefeatActive &&
        (game.curCine == null || WorldSync.IsLocalPlayerDowned()) &&
        !WorldSync.ChangingDracula(game.curLevel) &&
        game.curLevel?.map?.id != null && !EndingSync.LocalEpilogue(game.curLevel.map.id.ToString()) &&
        SharedDrops.CanCheckpoint(LobbySession.NetRef!);

    private static void Check(NetNode net, ResumeNotice p)
    {
        if (Restoring || LobbySession.IsInActualRun() || net.IsHost || !CoopParty.IsGuest(net.id) || p.Host == 0 ||
            net.SteamTransport && p.Host != net.HostAccount || p.Incarnation == Guid.Empty) return;
        if (_guest?.Request.Token != p.Token)
        {
            CancelPreparation(_guest?.Copy);
            _guest = null;
            int slot = Slot;
            RunCopy? saved = null;
            try
            {
                if (p.Slot == slot) saved = RunFiles.ForReturn(RunFiles.PathFor(slot), net.Account, slot, p);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log?.Warning(ex, "[Resume] Cannot preserve local state for slot {Slot}", slot);
            }
            if (saved == null || saved.Image.Hosted || saved.Image.Host != p.Host || !TryPrepareReader(saved))
            {
                net.SendResume(new(ResumeOp.Refuse, p.Stamp, p.Token));
                Log?.Warning("[Resume] Declined checkpoint request for slot {Slot}", slot);
                if (p.Rejoin && p.Level == "RichterCastle")
                    LobbySession.ResumeError(Tr.Of("本机没有这次里希特挑战的返回记录，请等队友回到城堡后再重连。", "Richter Mode is in progress. Reconnect once the party is back in the castle.", "Идет режим Рихтера. Дождитесь, пока команда вернется в замок."));
                return;
            }
            _guest = new(net, saved, p, Now + ReturnWindow(p.Level));
        }
        var image = _guest.Copy.Image;
        net.SendResume(new(ResumeOp.Ready, p.Stamp, p.Token)
        {
            Map = image.Map, Downed = image.ArrivesDowned(p)
        });
    }

    private static bool HandleNegotiation(NetNode net, int seat, ResumeNotice p)
    {
        switch (p.Kind)
        {
            case ResumeOp.Check:
                Check(net, p);
                return true;
            case ResumeOp.Ready:
            case ResumeOp.Refuse:
                if (_hosting is { } h && h.Net == net && h.Token == p.Token && h.Copy.Image.Stamp == p.Stamp)
                {
                    if (p.Kind == ResumeOp.Refuse) CancelOffer(Tr.Of("队友的恢复点不可用。请检查存档是否完整、目录是否可写。原存档已保留。", "A teammate's checkpoint is unavailable. They should check their save folder.", "Точка сохранения напарника недоступна. Проверьте его папку save."));
                    else if (p.Map > 0)
                    {
                        h.Ready[seat] = p.Map;
                        if (p.Downed) h.Downed.Add(seat);
                        else h.Downed.Remove(seat);
                    }
                }
                else if (_active is { } a && a.Net == net && a.Stamp == p.Stamp &&
                    Returns.TryGetValue(seat, out var r) && r.Token == p.Token)
                {
                    if (p.Kind == ResumeOp.Refuse) r.Until = Now;
                    else if (p.Map > 0) r.Map = p.Map;
                }
                return true;
            case ResumeOp.Go:
                if (_guest is { } g && net == g.Net && p.Token == g.Request.Token &&
                    p.Host == g.Request.Host && p.Stamp == g.Copy.Image.Stamp && p.Incarnation == g.Request.Incarnation &&
                    p.Map > 0 && p.Level.Length > 0 && p.Ground != null && p.Fixtures != null && p.Living != null &&
                    p.Rejoin == g.Request.Rejoin && g.Copy.Image.Slot == Slot)
                {
                    _guest = null;
                    Load(net, g.Copy, p, [new(net.Account, Slot, net.id, g.Copy.Image.Point)]);
                }
                return true;
            case ResumeOp.Loaded:
                if (_active is { Closed: false } host && host.Net == net && host.Stamp == p.Stamp &&
                    (Returns.TryGetValue(seat, out var request) ? request.Go != null && request.Token == p.Token :
                        host.Returned.GetValueOrDefault(seat) == p.Token) &&
                    p.Map == host.Map && !CollectorRecovery.Switching(Game.Class.ME?.curLevel) &&
                    !WorldSync.ChangingDracula(Game.Class.ME?.curLevel) &&
                    MobSync.CurrentLiving(host.Map) is { } living)
                {
                    if (host.Joining.Remove(seat))
                    {
                        Returns.Remove(seat);
                        net.FinishReturn(seat);
                        host.Played.Add(seat);
                        host.Returned[seat] = p.Token;
                        MobSync.RefreshAfterReconnect();
                        Log?.Information("[Resume] Seat {Seat} returned map={Map}", seat, p.Map);
                    }
                    var current = Game.Class.ME?.curLevel;
                    net.SendResume(new(ResumeOp.CatchUp, host.Stamp, p.Token)
                    {
                        Map = host.Map, Living = living,
                        ElapsedSeconds = current?.game?.data?.gameTimeS,
                        Level = current == null ? "" : NativeCheckpoint.Floor(current).map.id.ToString(),
                        Rift = NativeCheckpoint.Rift(current),
                        Tower = TowerCheckpoint.Capture(Game.Class.ME, net),
                        Collector = CollectorRecovery.Capture(current),
                        HandWave = MobSync.CurrentHandWave(current),
                        Encounter = current == null ? "" : host.Encounter(current),
                        Castle = MobSync.CastleSeals(Game.Class.ME),
                        Ground = SharedDrops.OpenOffers(net, host.Map), Fixtures = SavedFixtures(host.Map)
                    }, seat);
                }
                return true;
            case ResumeOp.CatchUp:
                if (_active is { } local && local.WaitForWorld == p.Token && local.Net == net &&
                    local.Stamp == p.Stamp && p.Map == local.Map && p.Living != null)
                {
                    // The first form could die after Go. Loaded is retried
                    // until the local lower arena has finished its setup.
                    if (p.Encounter == WorldSync.BeastEncounter && p.Level == "DookuArena" &&
                        Game.Class.ME is { } game && (game.curCine is { destroyed: false } ||
                        !WorldSync.Instance!.JoinEncounter(game, p.Encounter) || game.curCine is { destroyed: false }))
                        return true;
                    // A boss can die between Go and Loaded while the returning
                    // client is still reading a save with both exits sealed.
                    bool throne = p.Level == "Throne" && EncounterRules.ThroneCleared(p.Encounter);
                    if ((throne || EncounterRules.ClearedBossDoors(p.Level, p.Encounter)) &&
                        local.CompletedEncounter.Length == 0 && Game.Class.ME is { } arena &&
                        arena.curLevel?.map?.id?.ToString() == p.Level)
                    {
                        WorldSync.Instance!.JoinEncounter(arena, p.Encounter);
                        local.CompletedEncounter = p.Encounter;
                        if (throne && WorldSync.IsLocalPlayerDowned()) WorldSync.AllowVictoryControls(null, net);
                    }
                    local.WaitForWorld = Guid.Empty;
                    Reconcile(local, p);
                }
                return true;
            case ResumeOp.Cancel:
                if (_loading is { } loading && loading.Net == net && loading.Go.Token == p.Token)
                    Abort(loading, "world changed during return");
                else if (_active is { } joining && joining.Net == net && joining.WaitForWorld == p.Token)
                    LobbySession.AbortClientWorldSync("world changed before arrival");
                else if (_guest?.Request.Token == p.Token || net.DirectRejoin && !LobbySession.IsInActualRun())
                {
                    CancelPreparation(_guest?.Copy);
                    _guest = null;
                    if (net.DirectRejoin) LobbySession.ResumeError(Tr.Of("当前场景暂时无法重连，请稍后重试。", "Cannot reconnect right now, try again shortly.", "Сейчас вернуться нельзя, попробуйте чуть позже."));
                }
                return true;
            default:
                return false;
        }
    }
}

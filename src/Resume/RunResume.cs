using System.Diagnostics;
using dc.pr;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using SeamlessCoop.PortableCore;
using Serilog;
using Steamworks;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

// All save access and game calls run on the game thread. Transport threads
// only consult an immutable admission list. A network seat is never a save id.
internal static partial class RunResume
{
    private static ILogger? Log => WorldSync.Instance?.Logger;
    private static int Slot => LobbySession.ResolveSaveSlotNumber(null);
    private static long Now => Environment.TickCount64;
    private static RunStamp? _direct;
    private static Active? _active;
    private static long _errorAt;
    private static long _retryStore;
    private static ulong _loopback;

    private sealed class Active(NetNode net, RunStamp stamp, RunLaunchDescriptor launch, int slot,
        ulong host, Guid incarnation, IEnumerable<RunMember> party)
    {
        internal readonly NetNode Net = net;
        internal readonly RunStamp Stamp = stamp;
        internal readonly RunLaunchDescriptor Launch = launch;
        internal readonly int Slot = slot;
        internal readonly string File = RunFiles.PathFor(slot);
        internal readonly Dictionary<ulong, RunMember> Members = party.ToDictionary(m => m.Account);
        internal ulong Host = host;
        internal Guid Incarnation = incarnation;
        internal long Next;
        internal long RichterGateDeadline, RichterGateSavedUntil;
        internal bool VisitingRichter;
        internal long RichterReturn;
        internal int Map;
        // The native save can retain a reference to the dead boss but reload
        // it with destroyed/onDieDone cleared. Keep the actual outcome until
        // the next map, including when an absent player returns a second time.
        internal string CompletedEncounter = "";
        internal GiantWindow? PendingGiant;
        internal string Encounter(Level level) =>
            CompletedEncounter.Length != 0 ? CompletedEncounter : WorldSync.EncounterAt(level);
        internal long StableAt;
        internal long RetryCaptureAt;
        internal int InterruptedCaptures;
        internal int Revision;
        internal long NextCheck;
        internal RunCopy? Anchor;
        internal readonly CharacterJournal Journal = new();
        internal RunCopy? Staged;
        internal Guid ClosingPoint;
        internal long HostClosingUntil;
        internal Guid Departure;
        internal RunCopy? LeavingCopy;
        internal bool Closed;
        internal Action? Leave;
        internal Action? SaveFailed;
        internal long ExitDeadline, ExitAt, ExitRetry, ExitFadeUntil, EnterFadeUntil;
        internal bool RejoinShieldPending;
        internal SaveRound? Round;
        internal ResumeNotice? Pending;
        internal readonly Dictionary<int, long> Joining = new();
        internal readonly Dictionary<int, Guid> Returned = new();
        internal readonly Dictionary<int, Guid> Exchanges = new();
        internal readonly HashSet<int> Played = [];
        internal Guid WaitForWorld;
        internal long SendLoadedAt;
        internal long LoadedDeadline;

        internal void PublishAdmission()
        {
            if (Net.IsHost) Net.SetAdmission(new(Stamp, Members.Values.ToArray()));
        }
    }

    private sealed class SaveRound(RunCopy host, int[] peers, bool closing)
    {
        internal readonly RunCopy Host = host;
        internal readonly int[] Participants = peers;
        internal readonly HashSet<int> Waiting = new(peers);
        internal readonly bool Closing = closing;
        internal long Deadline = Now + 8000;
        internal long SendAt;
    }

    private static ulong LocalId(bool steam)
    {
        if (steam) return WorldSync.SteamCalls.Run(() => SteamUser.GetSteamID().m_SteamID);
        // TCP is bound to loopback and is only used by isolated test clients,
        // which share one Steam process but have separate game directories.
        if (_loopback == 0)
        {
            var path = Path.Combine(Path.GetDirectoryName(RunFiles.PathFor(Slot))!, ".loopback");
            if (File.Exists(path) && ulong.TryParse(File.ReadAllText(path, System.Text.Encoding.UTF8), out var known))
                _loopback = known;
            if (_loopback == 0)
            {
                _loopback = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
                RunFiles.AtomicWrite(path, System.Text.Encoding.UTF8.GetBytes(
                    _loopback.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
        }
        return _loopback;
    }

    internal static RunGreeting Greeting(bool steam, NetRole role)
    {
        var account = LocalId(steam);
        var slot = Slot;
        var direct = role == NetRole.Client ? _direct : null;
        var current = Latest(account, slot, direct);
        return new(account, slot, current?.Image.Stamp ?? default, direct.HasValue, Guid.NewGuid());
    }

    internal static RunCopy? Latest(ulong account, int slot, RunStamp? stamp = null)
    {
        var path = RunFiles.PathFor(slot);
        RunCopy? best = null;
        foreach (var suffix in new[] { "", RunFiles.Pending, RunFiles.Live })
        {
            var copy = RunFiles.Read(path + suffix, account, slot);
            if (copy == null || stamp != null && copy.Image.Stamp != stamp ||
                suffix != "" && copy.Image.Hosted || best != null && best.Image.SavedAt >= copy.Image.SavedAt) continue;
            best = copy;
        }
        return best;
    }

    internal static void AnnounceSlot()
    {
        if (LobbySession.NetRef is not { IsHost: false, IsAlive: true } net || LobbySession.IsInActualRun()) return;
        int slot = Slot;
        var info = Latest(net.Account, slot);
        var agreed = RunFiles.Read(RunFiles.PathFor(slot), net.Account, slot);
        net.SendResume(new(ResumeOp.Slot, info?.Image.Stamp ?? default, Guid.Empty)
        {
            Slot = slot, Committed = agreed?.Image.Stamp ?? default
        });
    }

    private static void Report(Exception ex, string step)
    {
        if (Now < _errorAt) return;
        _errorAt = Now + 10000;
        Log?.Warning(ex, "[Resume] {Step} failed", step);
        try { MultiplayerUI.PushSystemMessage(Tr.Of("联机恢复点未更新，已保留上次保存。", "Checkpoint not updated, the previous one was kept.", "Точка сохранения не обновлена, осталась прежняя."), 4, 1); } catch { }
    }

    internal static void SlotReplaced(int slot)
    {
        if (_active?.Slot == slot) _active = null;
        if (_automatic?.Slot == slot) CancelAutomatic();
        InvalidateMenu();
    }

    // Invalidate on an actual restart, never on a proposal, disconnect or
    // cancelled vote. A finished run must not be a source of new rewards.
    internal static void EndRun(NetNode? net)
    {
        if (net == null || net.Account == 0 || !ReferenceEquals(net, LobbySession.NetRef) ||
            _active is not { Closed: false } a || a.Net != net) return;
        a.Closed = true;
        try { RunFiles.Retire(a.File, net.Account, a.Slot, a.Stamp); }
        catch (Exception ex) { Report(ex, "retire"); }
        InvalidateMenu();
        if (!net.IsHost) return;
        try
        {
            net.SetAdmission(new(default, []));
            foreach (int id in a.Joining.Keys.ToArray()) net.DeclineReturn(id);
            net.SendResume(new(ResumeOp.Closed, a.Stamp, Guid.NewGuid()));
        }
        catch (Exception ex) { Report(ex, "close seats"); }
    }

    internal static void NewRun(NetNode net)
    {
        if (Restoring) return;
        // Keep the previous team intact if the very first launch fails.
        // A successful first-floor commit replaces its checkpoint.
        if (_active?.Net == net) EndRun(net);
        _active = null;
        _retryStore = Now + 500;
        ClearNegotiation();
        ClearFloor();
    }

    internal static void Released(NetNode net)
    {
        if (_active?.Net == net) _active = null;
        ClearNegotiation(net);
        InvalidateMenu();
        ClearFloor();
    }

    internal static bool SavingDepartingClient(NetNode? net) =>
        net is { IsHost: false, IsAlive: false } && _active is { Closed: false } a && a.Net == net;

    private static Active? Start(NetNode net, Game game)
    {
        if (!LobbySession.IsInActualRun() || !CoopParty.IsPlayer(net.id) ||
            game?.hero == null || game.curLevel?.map == null || game.data == null ||
            !WorldSync.SameRuntimeObject(game.hero, WorldSync.me) || WorldSync.PartyDefeatActive ||
            GameDataSync.Seed <= 0 || Now < _retryStore) return null;
        var launch = net.IsHost ? RunLaunchCoordinator.GetCurrentHostDescriptor() :
            RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        if (launch == null || launch.BossRush || net.Account == 0 || net.IsHost && !net.HasRemote) return null;
        var stamp = new RunStamp(launch.SessionId, launch.RunId, net.Attempt, GameDataSync.Seed);
        var slot = Slot;
        List<RunMember> party = [new(net.Account, slot, net.id, Guid.Empty)];
        if (net.IsHost)
            foreach (var (id, entry) in net.GuestList())
                party.Add(new(entry.Account, entry.Slot, id, Guid.Empty));
        var a = new Active(net, stamp, launch, slot, net.HostAccount,
            net.IsHost ? Guid.NewGuid() : Guid.Empty, party);
        if (net.IsHost) a.Played.UnionWith(party.Select(m => m.Seat));
        a.PublishAdmission();
        Log?.Information("[Resume] Live seat={Seat} attempt={Attempt} seed={Seed} members={Members} slot={Slot}",
            net.id, net.Attempt, stamp.Seed, party.Count, slot);
        return _active = a;
    }

    internal static void Tick()
    {
        try
        {
            TickNegotiation();
            if (_active is { EnterFadeUntil: > 0 } entering) TickEntryFade(entering);
            if (_active is { Leave: not null } exiting) TickExit(exiting);
            if (Restoring || LobbySession.NetRef is not { IsAlive: true } net ||
                !LobbySession.IsInActualRun() || WorldSync.IsMainLevelTransitionActive) return;
            var game = Game.Class.ME;
            if (game?.curLevel?.map == null || game.hero == null) return;
            var a = _active ?? Start(net, game);
            if (a == null || a.Net != net || a.Closed || a.Stamp.Attempt != net.Attempt) return;
            if (WorldSync.PartyDefeatActive && WorldSync.ReturningFromRichterDefeat) return;
            if (WorldSync.PartyDefeatActive || EndingSync.Started) { EndRun(net); return; }
            if (Now < a.NextCheck) return;
            a.NextCheck = Now + 125;
            int map = MobSync.ComputeLevelIdentityToken(NativeCheckpoint.Floor(game.curLevel));
            if (map != a.Map)
            {
                a.Map = map;
                a.RichterGateDeadline = a.RichterGateSavedUntil = 0;
                a.RichterReturn = a.VisitingRichter &&
                    game.curLevel.map.id.ToString() is "DookuCastle" or "DookuCastleHard" ? net.LastExitSequence : 0;
                a.VisitingRichter = game.hero is dc.en.hero.Richter;
                a.CompletedEncounter = "";
                a.PendingGiant = null;
                a.StableAt = Now + 180;
                a.RetryCaptureAt = 0;
                a.InterruptedCaptures = 0;
                a.Next = net.IsHost ? a.StableAt : a.StableAt + 4000;
                a.Pending = null;
                a.Round = null;
                a.Staged = null;
                a.Journal.Fixtures.Clear();
                a.Journal.Bytes = null;
                a.Journal.Write = null;
                BeginFloor(map);
            }
            if (Now < a.StableAt) return;
            // The first native update after onReload interrupts old skills
            // and cancels the Hand's resetAction. Re-arm it after that pass.
            if (a.PendingGiant is { } window)
            {
                a.PendingGiant = null;
                GiantWindow.Restore(game.curLevel, window);
            }
            if (net.IsHost) TickHost(a, game);
            else
            {
                if (a.WaitForWorld != Guid.Empty && Now >= a.SendLoadedAt)
                {
                    if (Now >= a.LoadedDeadline)
                    {
                        LobbySession.AbortClientWorldSync("no confirmation for restored world");
                        return;
                    }
                    a.SendLoadedAt = Now + 1200;
                    net.SendResume(new(ResumeOp.Loaded, a.Stamp, a.WaitForWorld) { Map = a.Map });
                }
                if (a.Pending != null) Stage(a, game);
                if (a.WaitForWorld == Guid.Empty && a.Leave == null)
                {
                    if (Now >= a.Next) AnchorFloor(a, game);
                    TrackCharacter(a, game);
                }
            }
        }
        catch (Exception ex)
        {
            // Failure to flush a checkpoint must not turn into disk access
            // or a full native serialization on every gameplay frame.
            if (_active is { } a) a.NextCheck = Now + (a.Leave == null ? 3000 : 750);
            Report(ex, "tick");
        }
    }

    // An offline player may have skipped several biomes. Their old native
    // graph has different entity UIDs. Once caught up, pin the current local
    // graph before recording purchases, chest contents or other interactions.
    // This is local to this live session. It is never a team commit.
    private static void AnchorFloor(Active a, Game game)
    {
        if (a.Net.IsHost || a.Incarnation == Guid.Empty || a.Pending != null || a.Staged != null ||
            a.Anchor?.Image.Map == a.Map) return;
        a.Next = Now + 500;
        if (!NativeCheckpoint.Ready(game, a.Net)) return;
        a.Next = Now + 4000;
        if (Capture(a, game, Guid.NewGuid()) is not { } copy) return;
        RunFiles.Write(a.File + RunFiles.Live, copy);
        a.Anchor = copy;
        a.Next = long.MaxValue;
    }

    private static RunCopy? Capture(Active a, Game game, Guid point)
    {
        var baseLevel = NativeCheckpoint.Floor(game.curLevel);
        if (a.Closed || a.Slot != Slot || a.Host == 0 || a.Incarnation == Guid.Empty || Now < a.RetryCaptureAt ||
            baseLevel?.map?.id?.ToString() is not { Length: > 0 } level || level == "Challenge" ||
            MobSync.ComputeLevelIdentityToken(baseLevel) != a.Map || !MobSync.RegistryReady(game, a.Map) ||
            !NativeCheckpoint.Ready(game, a.Net))
            return null;
        var watch = Stopwatch.GetTimestamp();
        var net = a.Net;
        a.RetryCaptureAt = Now + (a.Leave != null || a.Pending?.Closing == true ? 750 : 5000);
        SharedProgress.Checkpoint(game.user);
        var native = NativeCheckpoint.Capture(game, net);
        if (native == null) return null;
        var party = a.Members.Values.Select(m => m.Account == net.Account ? m with { Point = point } : m).ToArray();
        var launch = a.Launch with { EnemyHealth = net.EnemyHealth, Assist = net.Assist };
        var image = new RunImage(a.Stamp, point, a.Host, net.Account, a.Slot, level, a.Map,
            launch, party, game.data.isCustom, game.user.bossRuneActivated, WorldSync.IsLocalPlayerDowned(),
            DateTime.UtcNow.Ticks)
        {
            Incarnation = a.Incarnation,
            CustomWorld = game.data.isCustom ? LobbySession.SaveCustomWorld() : null,
            ElapsedSeconds = net.IsHost ? game.data.gameTimeS : null,
            Body = WorldSync.ResumeBody(game),
            Rift = NativeCheckpoint.Rift(game.curLevel),
            Tower = net.IsHost ? TowerCheckpoint.Capture(game, net) : null,
            RichterReturn = net.IsHost ? a.RichterReturn : 0,
            Giant = net.IsHost ? GiantWindow.Save(game.curLevel) : null,
            CastleGuards = net.IsHost && level == "Castle" ? MobSync.SaveCastleGuards(game) : null,
            CellsSpent = Math.Max(0, game.user.userStats?.cellsSpent ?? 0),
            RunOrdinal = Math.Max(0, game.user.userStats?.runs ?? 0),
            PersonalBossCells = GameDataSync.PersonalDifficulty(game.user, net),
            ExitSequence = net.LastExitSequence,
            Revision = a.Revision,
            Encounter = net.IsHost || level == "Throne" ? a.Encounter(game.curLevel) : "",
            Players = 1 + NetNode.ConnectedClientCount,
            MobBindings = MobSync.SaveBindings(game),
            Deferred = net.IsHost ? [] : MobSync.DeferredDeaths(a.Map, net.id),
            Ground = net.IsHost ? SharedDrops.OpenOffers(net, a.Map) : [],
            Fixtures = net.IsHost ? SavedFixtures(a.Map) : []
        };
        if (net.IsHost) image = net.AddMapCache(image with { GraphSequence = GameDataSync.GraphSequence });
        a.RetryCaptureAt = 0;
        Log?.Information("[Resume] Captured {Level} seat={Seat} map={Map} hp={Life} cells={Cells} bytes={Size} ms={Ms:F1}",
            level, net.id, a.Map, game.hero.life, game.hero.cells, native.Length,
            Stopwatch.GetElapsedTime(watch).TotalMilliseconds);
        return new(image, native);
    }

    // A missing teammate hasn't personally failed or cleared Richter.
    // Keep the used gate closed without writing either story counter.
    internal static bool RichterGateSpent => _active is { Closed: false, RichterReturn: > 0 } a &&
        a.Net == LobbySession.NetRef;

    // Richter.prepareSave always returns false. Once the party has voted,
    // commit the original heroes at the entrance before the native swap.
    // The existing door rendezvous retries without consuming the vote.
    internal static bool ReadyForRichterVisit(NetNode net)
    {
        if (_active is not { Closed: false } a || a.Net != net || !net.IsHost ||
            a.RichterGateSavedUntil > Now) return true;
        if (a.RichterGateDeadline == 0)
        {
            CancelRound(a);
            a.RichterGateDeadline = Now + 7000;
            a.Next = a.RetryCaptureAt = 0;
            return false;
        }
        if (Now < a.RichterGateDeadline) return false;
        // A failed disk write must not lock the party at an optional door.
        a.RichterGateDeadline = 0;
        Log?.Warning("[Resume] Keeping the previous checkpoint for the Richter visit");
        return true;
    }

    internal static void KeepRichterReturn(NetNode? net, string? origin, byte[] native)
    {
        if (_active is not { Closed: false } a || net == null || net.IsHost || a.Net != net ||
            (a.Staged ?? a.Anchor)?.Image is not { } gate || gate.Map != a.Map || gate.Level != origin ||
            gate.Stamp != a.Stamp || gate.Owner != net.Account || a.Incarnation == Guid.Empty) return;
        try
        {
            if (!NativeCheckpoint.CanRead(native)) return;
            // Local only. The team checkpoint stays at the entrance. This
            // image is never eligible for promotion, even after a failed read.
            var entry = gate with
            {
                Downed = false, Body = null, Character = null, ExitSequence = net.LastExitSequence,
                Incarnation = a.Incarnation, SavedAt = DateTime.UtcNow.Ticks
            };
            RunFiles.Write(a.File + RunFiles.Castle, new(entry, native));
        }
        catch (Exception ex) { Report(ex, "remember castle"); }
    }

    private static void TickHost(Active a, Game game)
    {
        TickReturning(a, game);
        if (a.Joining.Count != 0) return;
        if (a.Round is { } round)
        {
            if (Now > round.Deadline || a.Revision != round.Host.Image.Revision ||
                a.Net.LastExitSequence != round.Host.Image.ExitSequence ||
                round.Participants.Any(seat => !a.Net.IsHostClientHandshakeComplete(seat)))
            {
                CancelRound(a);
                // In a busy room several kills can invalidate preparations
                // in a row. Space out full snapshots. A confirmed quit gets
                // its own immediate attempt and short retry window.
                a.Next = Now + (a.Leave == null ? Math.Min(6, ++a.InterruptedCaptures) * 1800 : 400);
                return;
            }
            if (round.Waiting.Count == 0)
            {
                var image = round.Host.Image;
                var online = a.Net.GuestList();
                var members = IncludeExchanges(image.Party, a.Exchanges, round.Participants, image.Point,
                    a.Played, a.Incarnation);
                RunFiles.Write(a.File, round.Host with { Image = image with { Party = members } });
                a.Round = null;
                a.InterruptedCaptures = 0;
                foreach (var m in members) a.Members[m.Account] = m;
                a.Exchanges.Clear();
                if (a.RichterGateDeadline > 0)
                {
                    a.RichterGateDeadline = 0;
                    a.RichterGateSavedUntil = Now + 2500;
                }
                a.Net.SendResume(new(ResumeOp.Commit, a.Stamp, image.Point) { Closing = round.Closing });
                // Serialize the whole world on a floor change or a confirmed
                // host exit only. No group writes on kills, pickups or rejoins.
                a.Next = long.MaxValue;
                if (round.Closing) Saved(a);
                Log?.Information("[Resume] Committed {Point} on {Level} ({Count} guests)", image.Point, image.Level, online.Count);
                return;
            }
            if (Now < round.SendAt) return;
            round.SendAt = Now + 1600;
            foreach (int seat in round.Waiting)
            {
                var peer = a.Members.Values.First(m => m.Seat == seat);
                a.Net.SendResume(new(ResumeOp.Prepare, a.Stamp, round.Host.Image.Point)
                {
                    Host = a.Host, Point = peer.Point, Map = a.Map, Slot = peer.Slot, Incarnation = a.Incarnation,
                    Closing = round.Closing
                }, seat);
            }
            return;
        }
        if (Now < a.Next || _hosting != null) return;
        a.Next = Now + 400;
        var guests = a.Net.GuestList();
        if (guests.Any(x => !a.Members.TryGetValue(x.Value.Account, out var member) || member.Seat != x.Key)) return;
        var host = Capture(a, game, Guid.NewGuid());
        if (host == null) return;
        a.Round = new(host, guests.Keys.ToArray(), a.Leave != null);
    }

    private static void CancelRound(Active a)
    {
        if (a.Round is not { } previous) return;
        a.Round = null;
        a.Net.SendResume(new(ResumeOp.DiscardStage, a.Stamp, previous.Host.Image.Point));
    }

    internal static void ConfirmedDeath(int map)
    {
        // A kill between the host image and a guest image would let the
        // group collect its reward twice after loading that checkpoint.
        if (_active is { Net.IsHost: true, Round: not null } a && a.Map == map) a.Revision++;
    }

    private static void Stage(Active a, Game game)
    {
        var p = a.Pending!;
        if (p.Map != a.Map || p.Stamp != a.Stamp || p.Slot != a.Slot || p.Incarnation != a.Incarnation ||
            p.Host != a.Host || p.Host == 0 || Slot != a.Slot) return;
        if (a.Members[a.Net.Account].Point != p.Token)
        {
            if (!(p.Closing && a.LeavingCopy?.Image.Map == p.Map) && !NativeCheckpoint.Ready(game, a.Net)) return;
            if (!RunFiles.Promote(a.File, a.Net.Account, a.Slot, a.Stamp, p.Point)) return;
            // Simultaneous departures need just one serialization per player.
            var copy = p.Closing && a.LeavingCopy is { } leave && leave.Image.Map == p.Map
                ? leave with { Image = leave.Image with
                    {
                        Point = p.Token, Party = [new(a.Net.Account, a.Slot, a.Net.id, p.Token)]
                    } }
                : Capture(a, game, p.Token);
            if (copy == null) return;
            RunFiles.Write(a.File + RunFiles.Pending, copy);
            a.Staged = copy;
            a.Members[a.Net.Account] = copy.Image.Party.Single(m => m.Account == a.Net.Account);
        }
        a.Pending = null;
        a.Net.SendResume(new(ResumeOp.Prepared, a.Stamp, p.Token) { Map = a.Map });
    }

    internal static void Receive(NetNode net, int seat, ResumeNotice p)
    {
        try
        {
            if (p.Kind == ResumeOp.Slot)
            {
                net.NoteGuestSlot(seat, p.Slot, p.Stamp, p.Committed);
                LobbySession.RequestLobbyMenuRefresh();
                return;
            }
            if (HandleNegotiation(net, seat, p)) return;
            var a = _active;
            if (a == null || a.Net != net || a.Stamp != p.Stamp || a.Closed) return;
            switch (p.Kind)
            {
                case ResumeOp.Depart when p.Incarnation == a.Incarnation && p.Map == a.Map &&
                    a.Members.Values.Any(m => m.Seat == seat) && a.Leave == null:
                    a.Exchanges[seat] = p.Token;
                    net.SendResume(new(ResumeOp.Departed, a.Stamp, p.Token) { Incarnation = a.Incarnation }, seat);
                    break;
                case ResumeOp.Departed when p.Incarnation == a.Incarnation && a.Departure == p.Token:
                    Saved(a);
                    break;
                case ResumeOp.Closed:
                    EndRun(net);
                    break;
                case ResumeOp.Prepare when p.Slot == a.Slot && p.Host != 0 &&
                    (a.Host == 0 || a.Host == p.Host) && (a.Incarnation == Guid.Empty || a.Incarnation == p.Incarnation):
                    a.Host = p.Host;
                    a.Incarnation = p.Incarnation;
                    if (p.Closing)
                    {
                        a.ClosingPoint = p.Token;
                        a.HostClosingUntil = Now + 12000;
                    }
                    a.Pending = p;
                    break;
                case ResumeOp.Prepared when a.Round is { } r && r.Host.Image.Point == p.Token && p.Map == a.Map:
                    r.Waiting.Remove(seat);
                    break;
                case ResumeOp.DiscardStage:
                    if (a.Pending?.Token == p.Token) a.Pending = null;
                    if (a.ClosingPoint == p.Token) a.HostClosingUntil = 0;
                    break;
                case ResumeOp.Commit when a.Members[net.Account].Point == p.Token:
                    if (p.Closing) a.HostClosingUntil = Now + 12000;
                    if (RunFiles.Promote(a.File, net.Account, a.Slot, a.Stamp, p.Token))
                    {
                        if (a.Staged?.Image.Point == p.Token)
                        {
                            a.Anchor = a.Staged;
                            a.Staged = null;
                        }
                        if (p.Closing) Saved(a);
                    }
                    break;
            }
        }
        catch (Exception ex) { Report(ex, p.Kind.ToString()); }
    }
}

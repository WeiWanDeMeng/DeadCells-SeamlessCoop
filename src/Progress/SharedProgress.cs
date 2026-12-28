using dc;
using dc.tool;
using ModCore.Utilities;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using Serilog;
using IOPath = System.IO.Path;

namespace SeamlessCoop;

// All interactions with HashLink and with the journal run on the game thread.
// Transport threads only replace bounded immutable snapshots.
internal static class SharedProgress
{
    private static ILogger? _log;
    private static GameProfile? _profile;
    // A final save can be requested after disconnect has already reset the network role.
    private static WeakReference<User>? _remoteWorldOwner;
    internal static bool IsRemoteWorld(User? user) =>
        user != null && _remoteWorldOwner != null && _remoteWorldOwner.TryGetTarget(out var client) &&
        ReferenceEquals(user, client);
    private static int _slot;
    private static LocalSlots.Outfit _lastOutfit;
    private static Unlocks? _saved;
    private static ProgressBook? _book;
    private static NetNode? _session;
    private static long _scanAt, _resendAt, _heartbeatAt, _errorAt;
    private static (NetNode Node, WorldAccess Access)? _mobility;
    private static readonly object Gate = new();
    private static WorldAccess? _publishedLoan, _visitedLoan;
    private static WorldGate _ownedGates, _pendingUnlocks;
    private static bool _applying;
    private static bool _ready;
    private static int _soloSeed, _soloRun, _soloSpent;

    internal static void Install(ILogger logger)
    {
        _log = logger;
        GardenBridge.Install();
        VisitGates.Install();
        VisitRunes.Install();
        SpireKeys.Install();
        Hook_User.activateMainGame += (orig, self) =>
        {
            Prepare(self, LobbySession.NetRef);
            orig(self);
        };
        Hook_ItemMetaManager.unlockItem += (orig, self, key) =>
        {
            bool ok = orig(self, key);
            if (ok) Changed(self);
            return ok;
        };
        dc.en.Hook_Hero.pickBlueprint += (orig, hero, key) =>
        {
            bool ok = orig(hero, key);
            if (ok && !_applying && _ready && _session?.HasRemote == true &&
                WorldSync.SameRuntimeObject(hero, WorldSync.me) && hero.hasBlueprint(key))
            {
                _book?.ShareBlueprint(key.ToString(), delivered: false);
                _scanAt = _resendAt = 0;
            }
            return ok;
        };
        Hook_ItemMetaManager.revealItem += (orig, self, key, showAsNew) =>
        {
            bool ok = orig(self, key, showAsNew);
            if (ok)
            {
                Changed(self);
                if (!_applying && _ready && _session?.HasRemote == true && WorldSync.SameRuntimeObject(self, _profile?.User.itemMeta))
                {
                    _book?.ShareBlueprint(key.ToString(), delivered: true);
                    _resendAt = 0;
                }
            }
            return ok;
        };
        Hook_ItemMetaManager.investOnItemProgress += (orig, self, key) =>
        {
            bool ok = orig(self, key);
            // The native return value means "completed", not "cell accepted".
            Changed(self);
            return ok;
        };
        Hook_ItemMetaManager.f_investOn += (orig, self, tier) =>
        {
            bool accepted = orig(self, tier);
            if (accepted && tier is >= 1 and <= 3 && !_applying && _ready &&
                WorldSync.SameRuntimeObject(self, _profile?.User.itemMeta))
            {
                _book?.Remember(PersonalKeys.Forge[tier], (int)self.f_getInvestedCells(tier));
                if (_profile?.User.userStats is { } stats) _book?.Remember("w:stat.cellsSpent", stats.cellsSpent);
            }
            return accepted;
        };
        Hook_StoryManager.markLoreRoomAsVisited += (orig, story, room) =>
        {
            orig(story, room);
            if (!_applying && _ready && room != null && WorldSync.SameRuntimeObject(story, _profile?.User.story) &&
                story.hasEverVisitedLoreRoom(room))
                _book?.Remember("w:lore." + room, 1);
        };
        Hook_Tutorial.complete += (orig, tutorial, id, force) =>
        {
            bool completed = orig(tutorial, id, force);
            if (completed && !_applying && _ready && id != null &&
                WorldSync.SameRuntimeObject(tutorial, _profile?.User.tutorial))
                _book?.Remember("w:tutorial." + id, 1);
            return completed;
        };
        Hook_ItemMetaManager.addPermanentItem += (orig, self, key) =>
        {
            using var personal = RuneCheck.Personal();
            bool ok = orig(self, key);
            if (ok) Changed(self);
            // MajorItemFound adds the key to this hero only when this call
            // succeeds. A stale shared meta flag must not consume the altar
            // without granting the skill. Keep native first-time pickups intact.
            else if (key != null && ProgressRules.RichterArtifact(key.ToString()) &&
                dc.pr.Game.Class.ME is { hero: dc.en.hero.Richter { inventory: { } inventory } } game &&
                WorldSync.SameRuntimeObject(game.user?.itemMeta, self))
                return !inventory.hasItem(key);
            return ok;
        };
    }

    private static void Changed(ItemMetaManager meta)
    {
        if (!_applying && _ready && WorldSync.SameRuntimeObject(meta, _profile?.User.itemMeta)) _scanAt = 0;
    }

    private static string Journal(int slot) =>
        IOPath.ChangeExtension(LobbySession.GetMultiplayerSaveLivePath(slot), ".progress");

    // A former guest may have completed purchases without ever saving a world.
    // Read only personal unlocks onto the editor's disposable copy of the slot.
    internal static void LoadEditorUnlocks(User preview, int slot)
    {
        var profile = new GameProfile(preview);
        using var personal = RuneCheck.Personal();
        foreach (var (key, stage) in SlotJournal.Load(Journal(slot)))
            if (key[0] == 'p' || (key[0] == 'i' && stage == 2) || PersonalKeys.ForgeTier(key) != 0)
                profile.Apply(key, stage);
    }

    internal static void ResetSessionState()
    {
        Flush();
        _book = null;
        _profile = null;
        _session = null;
        _soloSeed = 0;
        _saved = null;
        _ready = false;
        _heartbeatAt = _resendAt = _scanAt = 0;
        _publishedLoan = _visitedLoan = null;
        _ownedGates = _pendingUnlocks = WorldGate.None;
        lock (Gate) _mobility = null;
    }

    // The selected User exists here, just before the original newGame / activateMainGame.
    // Applying on the title screen can mutate the previous slot or import another save's history.
    internal static void Prepare(User user, NetNode? net, bool startingRun = false)
    {
        if (!LobbySession.ShouldUseMultiplayerSaveStore()) return;
        if (net is not { IsHost: false } && IsRemoteWorld(user)) _remoteWorldOwner = null;
        try
        {
            Checkpoint(_profile?.User);
            _ready = false;
            _book = null;
            _session = net;
            _soloSeed = 0;
            _slot = LobbySession.ResolveSaveSlotNumber(null);
            LocalSlots.SelectedOutfit()?.Apply(user);
            if (net is { IsHost: false }) _remoteWorldOwner = new WeakReference<User>(user);
            _profile = new GameProfile(user);
            _publishedLoan = _visitedLoan = null;
            _ownedGates = _pendingUnlocks = WorldGate.None;
            _saved = null;
            _saved = SlotJournal.Load(Journal(_slot));
            _applying = true;
            foreach (var (key, stage) in _saved)
                if (key[0] != 'c' && !PersonalKeys.IsRecord(key)) ApplyChecked(key, stage);
            foreach (var (key, stage) in _saved)
                if (key[0] == 'c') ApplyChecked(key, stage);
            try { _profile.Records.Restore(user, _saved); }
            catch (Exception ex) { Report(ex); }
            if (net == null) return;
            if (net.IsHost)
            {
                _profile.EntryEvents = SpireKeys.EntryGate(user.userStats?.runs ?? 0, startingRun);
                PublishAccess(net, _profile);
            }
            else
            {
                _ownedGates = _profile.StartingGates();
                ApplyLoans();
            }
        }
        catch (Exception ex) { Report(ex); }
        finally { _applying = false; }
    }

    internal static void StartPlaying(User? user)
    {
        var net = LobbySession.NetRef;
        if (user == null || !LobbySession.IsInActualRun()) return;
        if (!ReferenceEquals(_profile?.User, user) || !ReferenceEquals(net, _session))
            Prepare(user, net);
        if (_saved == null || _profile == null || _ready) return;
        if (net == null && user.userStats is { } stats)
        {
            _soloSeed = user.game?.data?.gameSeed ?? user.mainGameData?.gameSeed ?? 0;
            _soloRun = stats.runs;
            _soloSpent = stats.cellsSpent;
        }
        _lastOutfit = LocalSlots.Outfit.Read(user);
        _ready = true;
        _scanAt = 0;
        Sample();
    }

    // Ordinary launches establish the run ID after User.newGame preparation.
    // Precommitted runs already have it when Prepare executes.
    internal static void PublishPreparedAccess(NetNode host)
    {
        if (!host.IsHost || !ReferenceEquals(_session, host) || _profile == null || _saved == null) return;
        try { PublishAccess(host, _profile); }
        catch (Exception ex) { Report(ex); }
    }

    private static void PublishAccess(NetNode host, GameProfile profile)
    {
        var launch = RunLaunchCoordinator.GetCurrentHostDescriptor();
        if (launch == null) return;
        if (_publishedLoan is { } previous && previous.Matches(launch, host.Attempt)) return;
        var keys = ProgressRules.Traversal.Where(k => profile.User.itemMeta.hasPermanentItem(k.AsHaxeString()));
        var access = new WorldAccess(launch.SessionId, launch.RunId, host.Attempt,
            profile.StartingGates(), string.Join(',', keys), StoryView.Capture(profile.User));
        host.SendRuneProgress(access.Pack());
        _publishedLoan = access;
    }

    internal static void ReceiveRuneProgress(NetNode node, string payload)
    {
        if (node.IsHost || !WorldAccess.TryParse(payload, out var access)) return;
        lock (Gate)
        {
            if (LobbySession.NetRef is { } live && !ReferenceEquals(live, node)) return;
            if (_mobility is { } last && ReferenceEquals(last.Node, node) && access.IsOlderThan(last.Access)) return;
            _mobility = (node, access);
        }
    }

    internal static int? HostSceneFlags => CurrentAccess()?.Story;

    private static WorldAccess? CurrentAccess()
    {
        if (_session is not { IsAlive: true, IsHost: false } guest ||
            !ReferenceEquals(LobbySession.NetRef, guest)) return null;
        (NetNode Node, WorldAccess Access)? loan;
        lock (Gate) loan = _mobility;
        if (loan is not { } data || !ReferenceEquals(data.Node, guest) ||
            !data.Access.Matches(RunLaunchCoordinator.GetCurrentRemoteDescriptor(), guest.Attempt))
            return null;
        return data.Access;
    }

    internal static bool Borrows(WorldGate gate) => gate != WorldGate.None &&
        CurrentAccess() is { } access && (access.BorrowedGates(_ownedGates) & gate) != 0;
    internal static bool BorrowsGardenBridge => Borrows(WorldGate.GardenBridge);
    internal static bool CanVisitCliff => Borrows(WorldGate.Cliff) ||
        (_book?.HasCliffPass == true && _session is { IsAlive: true } && ReferenceEquals(_session, LobbySession.NetRef));

    internal static bool AllowsRune(ItemMetaManager meta, string id) =>
        CurrentAccess() is { } access && access.AllowsRune(id) &&
        WorldSync.SameRuntimeObject(meta, _profile?.User.itemMeta);

    internal static bool IsRunUser(User? user) =>
        _session is { IsAlive: true } && ReferenceEquals(_session, LobbySession.NetRef) &&
        WorldSync.SameRuntimeObject(user, _profile?.User);

    private static void ApplyLoans()
    {
        if (CurrentAccess() is not { } access) return;
        // Rune permissions are queried on demand by VisitRunes. They never
        // enter permanentItems, the progression baseline or an outgoing delta.
        // A late snapshot can arrive between constructing the room and attaching its graphics.
        // Retry on the game thread once the active level belongs to the selected save.
        if (_ready && _profile != null && access != _visitedLoan &&
            VisitGates.OpenExisting(_profile.User, access.BorrowedGates(_ownedGates)))
            _visitedLoan = access;
    }

    internal static void Tick()
    {
        var node = LobbySession.NetRef;
        var now = Environment.TickCount64;
        if (node is { IsAlive: true } && now >= _heartbeatAt)
        {
            _heartbeatAt = now + 750;
            LobbySession.TryGetKnownSeed(out int seed);
            node.SendLobbyState(LobbySession.Username, WorldSync.Instance?.levelId ?? "", seed, "");
        }
        // The save hook still takes its checkpoint. Defer live sampling and incoming
        // unlocks while the game replaces the active profile's world.
        if (!WorldSync.IsMainLevelTransitionActive && now >= _scanAt && _ready && LobbySession.IsInActualRun()) Sample();
        // Auto-fire may spend several cells in one update. Persist the final
        // accepted total even while the forge UI pauses the regular scan.
        else if (!_applying) Flush();
    }

    internal static void Checkpoint(User? user, bool localOnly = false)
    {
        if (_ready && user != null && ReferenceEquals(user, _profile?.User))
            Sample(checkpoint: true, localOnly: localOnly);
    }

    // Observe the selected User only. A preview, a teammate's model or a
    // costume with a built-in head must never replace the personal choices.
    internal static void SaveOutfit(User? user)
    {
        if (!_ready || user == null || !ReferenceEquals(user, _profile?.User) ||
            !LobbySession.ShouldUseMultiplayerSaveStore() || _slot != LobbySession.ResolveSaveSlotNumber(null)) return;
        try
        {
            var look = LocalSlots.Outfit.Read(user);
            if (look == _lastOutfit || !look.Valid) return;
            LocalSlots.SaveOutfit(_slot, look);
            _lastOutfit = look;
        }
        catch (Exception ex) { Report(ex); }
    }

    private static void Sample(bool checkpoint = false, bool localOnly = false)
    {
        // The main thread can still read this user's own totals after the
        // transport stops. Do not apply loans, merge or send during teardown.
        var node = localOnly ? null : _session;
        if (StoryView.Projecting || _applying || _profile == null || _saved == null) return;
        if (!localOnly && (!ReferenceEquals(node, LobbySession.NetRef) || node is { IsAlive: false })) return;
        var now = Environment.TickCount64;
        _scanAt = now + 500;
        try
        {
            _applying = true;
            if (_slot != LobbySession.ResolveSaveSlotNumber(null)) return;
            SaveOutfit(_profile.User);
            if (node is { IsHost: false }) ApplyLoans();
            // BeginRetry increments the attempt after User.newGame preparation.
            // Reissue the initial access snapshot once with the new identity.
            else if (node is { IsHost: true }) PublishAccess(node, _profile);
            var current = _profile.Read();
            if (_book == null)
            {
                _book = new ProgressBook(_saved, current);
                _book.ReconcileStory(current);
                _log?.Information("[Seamless] Slot {Slot} baseline, {Count} entries", _slot + 1, current.Count);
            }
            var before = _book.Outgoing.Count;
            try { _profile.Records.Observe(_profile.User, _book, now, checkpoint); }
            catch (Exception ex) { Report(ex); }
            _book.Observe(current, node?.HasRemote == true, GameProfile.SharePermanent);
            if (node == null) return;
            var launch = node.IsHost ? RunLaunchCoordinator.GetCurrentHostDescriptor()
                                     : RunLaunchCoordinator.GetCurrentRemoteDescriptor();
            if (launch == null || !node.HasRemote) return;
            var run = new RunKey(launch.SessionId, launch.RunId, GameDataSync.Seed, node.Attempt);
            if (node.Progress.Take(run) is { } delta)
            {
                bool hadCliffPass = _book.HasCliffPass;
                int n = _book.Apply(delta, (key, stage) =>
                {
                    if ((key[0] == 'p' && !GameProfile.SharePermanent(key[2..])) || !ApplyChecked(key, stage))
                        return false;
                    var gate = WorldAccess.ForEvent(key, stage);
                    _pendingUnlocks |= gate & ~WorldAccess.ForEvent(key, current.GetValueOrDefault(key));
                    _ownedGates |= gate;
                    return true;
                });
                if (!hadCliffPass && _book.HasCliffPass) _pendingUnlocks |= WorldGate.Cliff;
                if (n > 0) MultiplayerUI.PushSystemMessage(Tr.Of($"已同步 {n} 项合作进度", $"Co-op progress synced: {n}", $"Прогресс синхронизирован: {n}"), 3, 1);
            }
            if (_pendingUnlocks != WorldGate.None && VisitGates.OpenExisting(_profile.User, _pendingUnlocks))
                _pendingUnlocks = WorldGate.None;
            if (_book.Outgoing.Count > 0 && (before != _book.Outgoing.Count || now >= _resendAt || _book.Dirty))
            {
                _resendAt = now + 4000;
                node.SendProgress(run.Encode(_book.Outgoing));
            }
        }
        catch (Exception ex) { Report(ex); }
        finally { _applying = false; Flush(); }
    }

    private static bool ApplyChecked(string key, int stage)
    {
        using var personal = RuneCheck.Personal();
        try { return _profile!.Apply(key, stage); }
        catch (Exception ex) { Report(ex); return false; }
    }

    private static void Flush()
    {
        if (_book?.Dirty != true) return;
        try
        {
            SlotJournal.Save(Journal(_slot), _book.Saved);
            _book.MarkWritten();
            // Keep the existing permanent journal format. A separate record
            // attributes only investments actually persisted in solo play.
            if (_soloSeed > 0 && _session == null &&
                _book.Saved.TryGetValue("w:stat.cellsSpent", out int total) && total > _soloSpent)
            {
                RunFiles.RememberSolo(RunFiles.PathFor(_slot), new(_soloSeed, _soloRun, _soloSpent, total));
                _soloSpent = total;
            }
        }
        catch (Exception ex) { Report(ex); }
    }

    private static void Report(Exception ex)
    {
        if (Environment.TickCount64 < _errorAt) return;
        _errorAt = Environment.TickCount64 + 8000;
        _log?.Warning(ex, "[Seamless] Could not sync local progress");
        try { MultiplayerUI.PushSystemMessage(Tr.Of("联机进度同步异常，请检查日志", "Progress sync failed, check the logs", "Ошибка синхронизации прогресса, проверьте логи"), 5, 1); } catch { }
    }
}

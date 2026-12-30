using System.Globalization;
using System.Text;
using SeamlessCoop;
using SeamlessCoop.Interaction;

using SeamlessCoop.Mobs.MobsSynchronization;
using SeamlessCoop.Network;

public sealed partial class NetNode
{
    // Pending mob traffic can accumulate while the main thread is loading a level. Keep generous
    // bounded queues so a stalled or malformed peer cannot grow memory without limit. The oldest
    // entries are dropped first; generation fencing and newest-per-sync-id consumption make that
    // the correct failure mode for state/move snapshots.
    private const int PendingMobStateLimit = 8192;
    private const int PendingMobMoveLimit = 8192;
    private const int PendingMobHitLimit = 2048;
    private const int PendingMobDieLimit = 2048;
    private const int PendingMobAttackLimit = 2048;
    private const int PendingMobDrawLimit = 4096;
    private const int PendingNetworkLineLimit = 1024;
    private const int PendingAttackLimit = 1024;
    private const int PendingControlStateLimit = 256;
    private const int PendingInteractionLimit = 512;
    private const int PendingBossCineLimit = 64;
    private const int MaxProtocolLineChars = 1_100_000;
    private const int MaxIdentityFieldChars = 128;

    private static void AppendBoundedLocked<T>(List<T> target, IReadOnlyList<T> items, int maxCount)
    {
        if (items == null || items.Count == 0 || maxCount <= 0)
            return;

        var firstIncoming = Math.Max(0, items.Count - maxCount);
        var incomingCount = items.Count - firstIncoming;
        var overflow = target.Count + incomingCount - maxCount;
        if (overflow > 0)
        {
            if (overflow >= target.Count)
                target.Clear();
            else
                target.RemoveRange(0, overflow);
        }

        for (var i = firstIncoming; i < items.Count; i++)
            target.Add(items[i]);
    }

    private static void AppendBoundedLocked<T>(PendingQueue<T> target, IReadOnlyList<T> items, int maxCount)
    {
        target.AppendBounded(items, maxCount);
    }

    private void AppendLatestMobMovesLocked(IReadOnlyList<MobMoveSnapshot> moves)
    {
        if (moves == null || moves.Count == 0)
            return;

        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            // Movement is disposable presentation traffic. If the consumer is stalled, keeping a
            // complete history is actively harmful: the game thread would spend time applying
            // positions that are already obsolete. Start a fresh latest-only window at the bound.
            _pendingMobMoves.Upsert(move);
        }
    }

    private static void AddBoundedLocked<T>(List<T> target, T item, int maxCount)
    {
        if (maxCount <= 0)
            return;
        if (target.Count >= maxCount)
            target.RemoveRange(0, target.Count - maxCount + 1);
        target.Add(item);
    }

    private static void AddBoundedLocked<T>(PendingQueue<T> target, T item, int maxCount)
    {
        target.AddBounded(item, maxCount);
    }

    /// <summary>
    /// Lines that can be fully handled on the network thread, without hopping to the game thread.
    /// </summary>
    /// <remarks>
    /// Mob traffic (MOBMOVE/MOBSTATE/MOBHIT/...) is by far the highest-volume part of the protocol
    /// and consists only of string parsing plus an append into a <c>_pending*</c> list under
    /// <c>_sync</c>. None of it touches the Haxe runtime. Routing it through the bounded
    /// main-thread action queue therefore bought nothing and cost a great deal: the parse ran on
    /// the render thread, and once that queue filled, back-pressure propagated all the way back
    /// into the socket read loop, so movement snapshots AND the reliable keyframes that repair
    /// them arrived late and bunched. That is invisible with two instances on one machine (the
    /// queue never fills) and severe over real latency and jitter.
    ///
    /// MobSync still consumes the pending lists on the game thread in its frame loop, and every
    /// mob packet carries a generation, so handling these lines earlier than surrounding protocol
    /// lines is safe: a snapshot for a level the peer has not built yet is rejected by the
    /// existing generation fence and re-sent by the host's periodic authoritative resync.
    /// </remarks>
    private bool TryHandleFastPathLine(string line, int? senderId)
    {
        if (IsSupersededNetworkSession())
            return true;
        if (string.IsNullOrEmpty(line))
            return false;

        NetTrafficDiagnostics.RecordReceivedLine();
        NetTrafficDiagnostics.TryFlush(_log, _role.ToString());
        if (IsHost && senderId is int seat && WaitingForHero(seat) &&
            (IsPositionLine(line) || line.StartsWith("EXITFAST|", StringComparison.Ordinal) ||
                line.StartsWith("EXITREADY|", StringComparison.Ordinal) ||
                line.StartsWith("RUNV|", StringComparison.Ordinal) || line.StartsWith("MOB", StringComparison.Ordinal)))
            return true;
        if (TryHandleMobTrafficFastPath(line, senderId))
            return true;

        if (_role == NetRole.Host)
            return TryHandleHostFastPathLine(line);

        if (_role != NetRole.Client)
            return false;

        return TryHandleClientFastPathLine(line);
    }

    private bool TryHandleMobTrafficFastPath(string line, int? senderId)
    {
        if (line.Length < 4 || !line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var forceSenderId = _role == NetRole.Host && senderId.HasValue;
            if (!TryHandleMobTrafficLineCore(line, senderId, forceSenderId))
                return false;

            NetNodeMobTrafficStats.RecordFastPathLine();
            return true;
        }
        catch (Exception ex)
        {
            // A malformed mob packet must never tear down the receive loop.
            _log.Warning("[NetNode] Mob fast-path line handling failed: {msg}", ex.Message);
            return true;
        }
    }

    // Reliable HP events and snapshots are consumed from different queues. Retain
    // their order on receipt, independently of the unreliable movement clock.
    private long _mobHealthOrder;

    private void QueueMobStatesLocked(List<MobStateSnapshot> states)
    {
        if (_role == NetRole.Client)
            for (int i = 0; i < states.Count; i++)
                states[i] = states[i] with { HealthOrder = ++_mobHealthOrder };
        AppendBoundedLocked(_pendingMobStates, states, PendingMobStateLimit);
    }

    /// <summary>
    /// Shared handling for every MOB* protocol line. Pure parse plus a bounded enqueue; safe to run
    /// on either the network thread or the game thread.
    /// </summary>
    private bool TryHandleMobTrafficLineCore(string line, int? senderId, bool forceSenderId)
    {
        if (line.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["MOBSTATE2|".Length..].TrimEnd('\r', '\n');
            var parsedStates = new List<MobStateSnapshot>();
            if (MobWireBinary.TryParseMobStatesBase64(payload, parsedStates))
            {
                MobSyncTrace.RecordWireReceive("state", parsedStates.Count, line.Length);
                lock (_sync)
                {
                    // MOBSTATE packets are often split into multiple wire lines when a level has
                    // many mobs. The old client path replaced the pending list with each incoming
                    // packet, so after level transitions the client only consumed the final chunk
                    // of the host's bootstrap/full-resync. First Prison worked because it usually
                    // fit in one packet; bigger next levels did not. Always append and let
                    // TryConsumeMobStates swap/clear the accumulated frame batch. Generation checks
                    // in MobSync still reject stale old-level states.
                    if (parsedStates.Count > 0)
                        QueueMobStatesLocked(parsedStates);

                    _hasRemote = true;
                }
            }

            return true;
        }

        if (line.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["MOBSTATE|".Length..];
            var parsedStates = ParseMobStatesPayload(payload);
            MobSyncTrace.RecordWireReceive("state", parsedStates.Count, line.Length);
            lock (_sync)
            {
                // MOBSTATE packets can be chunked. Appending on the client is required so a
                // full next-level mob bootstrap is consumed as one accumulated frame batch instead
                // of keeping only the last chunk.
                if (parsedStates.Count > 0)
                    QueueMobStatesLocked(parsedStates);
                _hasRemote = true;
            }
            return true;
        }

        if (line.StartsWith("MOBREG|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var payload = line["MOBREG|".Length..];
            if (TryParseMobRegistryPayload(payload, out var parsedRegistry) && parsedRegistry.Count > 0)
            {
                lock (_sync)
                {
                    AppendBoundedLocked(_pendingMobRegistry, parsedRegistry, PendingMobStateLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Host)
            {
                var payload = line["MOBMOVE|".Length..];
                var parsedMoves = ParseMobMovesPayload(payload);
                lock (_sync)
                {
                    if (parsedMoves.Count > 0)
                    {
                        MobSyncTrace.RecordWireReceive("move", parsedMoves.Count, line.Length);
                        AppendLatestMobMovesLocked(parsedMoves);
                        _hasRemote = true;
                    }
                }
            }
            return true;
        }

        if (line.StartsWith("MOBHIT|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Host)
                return true;

            var payload = line["MOBHIT|".Length..];
            if (TryParseMobHitPayload(payload, senderId, forceSenderId, out var hit))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingMobHits, hit, PendingMobHitLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBDIE|", StringComparison.OrdinalIgnoreCase))
        {
            // Death is host-authoritative. A client may report damage intent, never a completed
            // death; do not enqueue or relay a spoofed/stale client MOBDIE to other peers.
            if (_role == NetRole.Host)
                return true;

            var payload = line["MOBDIE|".Length..];
            if (TryParseMobDiePayload(payload, senderId, forceSenderId, out var die))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingMobDies, die, PendingMobDieLimit);
                    _hasRemote = true;
                }

            }
            return true;
        }

        if (line.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role != NetRole.Host)
                return true;

            var payload = line["MOBDRAW|".Length..];
            if (TryParseMobDrawPayload(payload, senderId, forceSenderId, out var draws))
            {
                lock (_sync)
                {
                    AppendBoundedLocked(_pendingMobDraws, draws, PendingMobDrawLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBEVENT|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["MOBEVENT|".Length..];
            var parsed = ParseMobEventsPayload(payload);
            var effectiveUserId = forceSenderId && senderId.HasValue ? senderId.Value : (senderId ?? 0);
            if (parsed.Count > 0)
            {
                lock (_sync)
                {
                    foreach (var u in parsed)
                    {
                        if (u.Events == null)
                            continue;
                        foreach (var ev in u.Events)
                        {
                            if (string.IsNullOrEmpty(ev))
                                continue;
                            if (ev.StartsWith("attack|", StringComparison.Ordinal) && _role != NetRole.Host)
                            {
                                if (TryParseMobAttackEvent(ev, u.Index, u.X, u.Y, u.Dir, u.Type, u.Generation, out var attack))
                                    AddBoundedLocked(_pendingMobAttacks, attack, PendingMobAttackLimit);
                            }
                            else if (_role == NetRole.Host && TryBossVictim(ev, effectiveUserId, u, out var victim))
                            {
                                AddBoundedLocked(_pendingMobAttacks, victim, PendingMobAttackLimit);
                            }
                            else if (_role == NetRole.Host && ev.StartsWith("queen|", StringComparison.Ordinal))
                            {
                                if (TryQueenReaction(ev, effectiveUserId, u, out var response))
                                    AddBoundedLocked(_pendingMobAttacks, response, PendingMobAttackLimit);
                            }
                            else if (_role == NetRole.Host &&
                                     (ev.StartsWith("javelinStop|", StringComparison.Ordinal) ||
                                      ev.StartsWith("flailHit|", StringComparison.Ordinal)) &&
                                     CoopParty.IsGuest(effectiveUserId) &&
                                     int.TryParse(ev.AsSpan(ev.IndexOf('|') + 1), NumberStyles.None,
                                         CultureInfo.InvariantCulture, out var shot) && shot > 0)
                            {
                                // The sender is the connection seat, never a client-selected target.
                                AddBoundedLocked(_pendingMobAttacks, new MobAttack(u.Index, ev[0] == 'f' ? "flailHit" : "javelinStop", false,
                                    null, u.X, u.Y, effectiveUserId, generation: u.Generation, attackSeq: shot),
                                    PendingMobAttackLimit);
                            }
                            else if (_role == NetRole.Host && ev.StartsWith("control|", StringComparison.Ordinal))
                            {
                                // Preserve order with damage. A later attack can shatter a freeze.
                                if (MobControl.TryRead(ev, effectiveUserId, u, out var applied))
                                    AddBoundedLocked(_pendingMobHits, applied, PendingMobHitLimit);
                            }
                            else if (ev.StartsWith("hit|", StringComparison.Ordinal))
                            {
                                if (TryParseMobHitEvent(ev, u.Index, u.X, u.Y, effectiveUserId, u.Type, u.Generation, out var hit))
                                {
                                    if (_role != NetRole.Client && hit.HostMaxLife > 0) continue;
                                    if (_role != NetRole.Host && (hit.GuardOnly || hit.Perks != ExecutionPerks.None ||
                                        hit.Source.Valid || hit.Source.Push.Valid || hit.Source.OnDeath != DeathControl.None)) continue;
                                    if (_role == NetRole.Client)
                                        hit = hit with { HealthOrder = ++_mobHealthOrder };
                                    else if (_role == NetRole.Host && !hit.GuardOnly && !hit.Source.ExtraDamage && u.Dir != 0)
                                        hit = hit with { Source = hit.Source with { Contact = HitContact.Read(u.Dir) } };
                                    AddBoundedLocked(_pendingMobHits, hit, PendingMobHitLimit);
                                }
                            }
                            else if (ev == "die" && _role == NetRole.Client)
                            {
                                var die = new MobDie(effectiveUserId, u.Index, u.X, u.Y, u.Generation, u.Type);
                                AddBoundedLocked(_pendingMobDies, die, PendingMobDieLimit);
                            }
                        }
                    }
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("MOBATK|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var payload = line["MOBATK|".Length..];
            if (TryParseMobAttackPayload(payload, out var attack))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingMobAttacks, attack, PendingMobAttackLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        return false;
    }

    private static bool TryReadBufferedLine(StringBuilder buffer, out string line)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\n')
                continue;

            line = buffer.ToString(0, i).Trim();
            buffer.Remove(0, i + 1);
            return true;
        }

        line = string.Empty;
        return false;
    }

    private static string ClampProtocolText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0)
            return string.Empty;
        return value.Length <= maxChars ? value : value[..maxChars];
    }

    internal bool HandleLine(string line, int? senderId, out string? forwardLine)
    {
        forwardLine = null;
        var forceSenderId = _role == NetRole.Host && senderId.HasValue;

        if (line.StartsWith("SCRESUME|", StringComparison.Ordinal))
        {
            ReceiveResume(line, senderId);
            return true;
        }

        if (line.StartsWith("ID|"))
        {
            if (_role == NetRole.Host)
                return true;

            var part = line["ID|".Length..];
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) && CoopParty.IsGuest(parsedId))
            {
                ID = parsedId;
                lock (_sync)
                {
                    _hasRemote = true;
                    _connectedClientCount = 1;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = 1;
                }
                _log.Information("[NetNode] Assigned ID {Id}", ID);
                if (!_useSteamTransport)
                {
                    MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:client-connected", () =>
                    {
                        if (!IsCurrentNetworkSession())
                            return;
                        LobbySession.SetRole(_role);
                        LobbySession.NotifyRemoteConnected(_role);
                    });
                }
            }
            return true;
        }

        if (line.StartsWith("WELCOME", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Client && RejectIncompatiblePeer(line, "WELCOME"))
                return false;
            lock (_sync) _hasRemote = true;
            return true;
        }

        if (line.StartsWith("HELLO", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Client)
                return true;

            if (RejectIncompatiblePeer(line, "HELLO"))
                return false;

            if (_role == NetRole.Host && senderId.HasValue)
                CompleteHostHandshake(senderId.Value);

            lock (_sync) _hasRemote = true;
            if (_role == NetRole.Host && _useSteamTransport && senderId.HasValue)
            {
                SteamClientConnection? steamConnection = null;
                lock (_clientsLock)
                {
                    _steamClients.TryGetValue(senderId.Value, out steamConnection);
                }

                if (steamConnection != null)
                    _ = Task.Run(() => SendInitialStateToSteamClient(steamConnection));
            }
            return true;
        }

        if (line.StartsWith("PING", StringComparison.OrdinalIgnoreCase))
        {
            lock (_sync) _hasRemote = true;
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.CommitTag + "|", StringComparison.Ordinal))
        {
            if (_role != NetRole.Client) return true;
            var payload = line[(RunLaunchWireCodec.CommitTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchCommitPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.AckTag + "|", StringComparison.Ordinal))
        {
            if (_role != NetRole.Host) return true;
            var payload = line[(RunLaunchWireCodec.AckTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchAckPayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.ExecuteTag + "|", StringComparison.Ordinal))
        {
            if (_role != NetRole.Client) return true;
            var payload = line[(RunLaunchWireCodec.ExecuteTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchExecutePayload(payload);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.QueuedTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.QueuedTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            if (_role == NetRole.Host && senderId.HasValue)
                RunLaunchFlow.ReceiveRunLaunchQueuedPayload(payload, senderId.Value);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.ReadyTag + "|", StringComparison.Ordinal))
        {
            var payload = line[(RunLaunchWireCodec.ReadyTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLevelReadyPayload(payload, senderId ?? 1);
            return true;
        }

        if (line.StartsWith(RunLaunchWireCodec.CancelTag + "|", StringComparison.Ordinal))
        {
            if (_role != NetRole.Client) return true;
            var payload = line[(RunLaunchWireCodec.CancelTag.Length + 1)..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveRunLaunchCancelPayload(payload);
            return true;
        }

        if (line.StartsWith("SEED|"))
        {
            if (_role != NetRole.Client) return true;
            var partsSeed = line.Split('|');
            if (partsSeed.Length >= 4 &&
                int.TryParse(partsSeed[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) &&
                int.TryParse(partsSeed[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostSeed))
            {
                var launchKind = partsSeed[3];
                lock (_sync) _hasRemote = true;
                RunLaunchFlow.ReceiveHostRunSeed(sequence, hostSeed, launchKind);
                _log.Information(
                    "[NetNode] Received host run seed seq={Sequence} seed={Seed} launch={LaunchKind}",
                    sequence,
                    hostSeed,
                    launchKind);
            }
            else
            {
                _log.Warning("[NetNode] Malformed SEED line: \"{line}\"");
            }
            return true;
        }

        if (line.StartsWith("WATCH|", StringComparison.Ordinal))
        {
            ReceiveBossScene(line, senderId);
            return true;
        }

        if (line.StartsWith("STORY|", StringComparison.Ordinal))
        {
            if (_role != NetRole.Client || line.Length > 156) return true;
            var fields = line.Split('|');
            if (fields.Length == 7 && int.TryParse(fields[1], out int round) && round == Attempt &&
                int.TryParse(fields[2], out int generation) && int.TryParse(fields[3], out int index) &&
                int.TryParse(fields[5], out int branch) && fields[4].Length is > 0 and < 40 &&
                fields[6].Length is > 0 and < 65)
                MainThreadPump.EnqueueCriticalMainThreadCoalesced($"story:{round}:{generation}:{index}:{fields[4]}", () =>
                {
                    if (ReferenceEquals(LobbySession.NetRef, this) && IsAlive && Attempt == round)
                        EndingSync.ReceiveStory(this, fields[6], generation, index, fields[4], branch);
                });
            return true;
        }

        if (line.StartsWith("RUNV|", StringComparison.Ordinal))
        {
            ReceiveBallot(line, senderId);
            return true;
        }

        if (line.StartsWith("RESTART|", StringComparison.Ordinal))
        {
            if (_role != NetRole.Client) return true;
            var parts = line.Split('|');
            if (parts.Length == 3 && int.TryParse(parts[1], out var attempt) &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var restartSeed))
            {
                if (attempt <= _lastRestartRequested || attempt != Attempt + 1) return true;
                _lastRestartRequested = attempt;
                lock (_sync) _hasRemote = true;
                RunLaunchFlow.ReceiveHostRunRestart(restartSeed);
            }
            else
            {
                _log.Warning("[NetNode] Malformed RESTART line: \"{line}\"");
            }

            return true;
        }

        if (line.StartsWith("HXSYNC|", StringComparison.Ordinal))
        {
            var payload = line["HXSYNC|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveSerializerSync(payload);
            return true;
        }

        if (line.StartsWith("BOSSRUNE|"))
        {
            var payload = line["BOSSRUNE|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveBossRune(payload);
            return true;
        }

        if (line.StartsWith("BOSSRUNE_UPDATE_CELLS|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["BOSSRUNE_UPDATE_CELLS|".Length..].Trim();
            if (TryParseInterBossRuneUpdateCellsPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingBossRuneUpdateCells, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                {
                    forwardLine =
                        $"BOSSRUNE_UPDATE_CELLS|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{(ev.Add ? 1 : 0)}|{ev.LevelId}\n";
                }
            }
            return true;
        }

        if (line.StartsWith("USER|"))
        {
            var payload = line["USER|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var username);
            username = ClampProtocolText(username, MaxIdentityFieldChars);
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue && CoopParty.IsPlayer(effectiveId.Value) && effectiveId.Value != ID)
            {
                UpdatePeerName(effectiveId.Value, username);
                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("USER", effectiveId.Value, username);
            }
            return true;
        }

        if (line.StartsWith("READY|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["READY|".Length..];
            var parts = payload.Split('|');
            if (parts.Length >= 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReadyId))
            {
                var effectiveId = forceSenderId ? senderId : parsedReadyId;
                if (effectiveId.HasValue && CoopParty.IsPlayer(effectiveId.Value) && effectiveId.Value != ID)
                {
                    var ready = string.Equals(parts[1], "1", StringComparison.Ordinal);
                    lock (_sync)
                    {
                        var state = GetOrCreateRemoteLocked(effectiveId.Value);
                        state.Ready = ready;
                        state.HasRemote = true;
                        _hasRemote = true;
                        if (_primaryRemoteId == 0)
                            _primaryRemoteId = effectiveId.Value;
                    }

                    ReadySync.ReceiveRemoteReady(effectiveId.Value, ready);

                    if (_role == NetRole.Host && senderId.HasValue)
                        forwardLine = BuildReadyLine(effectiveId.Value, ready);
                }
            }

            return true;
        }

        if (line.StartsWith("COOPID|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["COOPID|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var coopPayload);
            if (forceSenderId)
                effectiveId = senderId;

            ParseCoopStatePayload(coopPayload, out var coopId, out var hasContinueSave);
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.CoopId = coopId;
                    state.HasContinueSave = hasContinueSave;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                CoopIdentity.ReceiveRemoteCoopState(effectiveId.Value, coopId, hasContinueSave);

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildCoopStateLine(effectiveId.Value, coopId, hasContinueSave);
            }

            return true;
        }

        if (line.StartsWith("LAUNCHMODE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["LAUNCHMODE|".Length..];
            var parts = payload.Split('|');
            if (parts.Length >= 6 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var actionValue))
            {
                var custom = string.Equals(parts[1], "1", StringComparison.Ordinal);
                var streamEnabled = string.Equals(parts[2], "1", StringComparison.Ordinal);
                var newCoopWorldPrepared = string.Equals(parts[3], "1", StringComparison.Ordinal);
                var coopId = SanitizeProtocolToken(parts[4], 128);
                var hostHasContinueSave = string.Equals(parts[5], "1", StringComparison.Ordinal);

                lock (_sync)
                    _hasRemote = true;

                RunLaunchFlow.ReceiveLaunchMode(
                    actionValue,
                    custom,
                    streamEnabled,
                    newCoopWorldPrepared,
                    coopId,
                    hostHasContinueSave);
            }
            else
            {
                _log.Warning("[NetNode] Malformed LAUNCHMODE line: \"{line}\"", line);
            }

            return true;
        }

        if (TryQueueTowerFire(line, senderId)) return true;
        if (TryQueueLegendaryAltar(line, senderId)) return true;
        if (TryQueueDevice(line, senderId, out forwardLine)) return true;
        if (TryQueueWorldSpawn(line, senderId)) return true;
        if (TryQueueHunt(line, senderId)) return true;

        if (line.StartsWith("SCGOLD|", StringComparison.Ordinal))
        {
            if (IsHost && GoldPickup.TryRead(line, senderId ?? 0, out var pickup))
                lock (_sync) _goldPickups.AddBounded(pickup, PendingInteractionLimit);
            return true;
        }

        if (line.StartsWith("SCPYLON|", StringComparison.Ordinal))
        {
            if (IsHost && PylonHit.TryRead(line, senderId ?? 0, out var hit))
                lock (_sync) _pylonHits.AddBounded(hit, PendingInteractionLimit);
            return true;
        }

        if (line.StartsWith("SCELITE|", StringComparison.Ordinal))
        {
            // Clients request a specific local shrine. The host alone can
            // acknowledge, and never relays somebody else's request verbatim.
            if ((_role == NetRole.Host ? CoopParty.IsGuest(senderId ?? 0) : senderId is null or 1) &&
                line.Length <= 48 && ShrinePulse.TryParse(line[8..], IsHost, out var pulse))
            {
                lock (_sync) _pendingShrines.AddBounded(pulse, PendingInteractionLimit);
            }
            return true;
        }

        if (line.StartsWith("SCDROP|", StringComparison.Ordinal))
        {
            // Host validates each command before broadcasting a decision. Never relay raw requests.
            int sender = _role == NetRole.Host ? senderId ?? 0 : 1;
            if (line.Length <= DropEvent.MaxWire + 7 && (_role != NetRole.Host || CoopParty.IsGuest(sender)))
            {
                lock (_sync)
                    if (_gearInbox.Count < 512) _gearInbox.Enqueue((sender, line[7..]));
            }
            return true;
        }

        if (line.StartsWith("SCDELTA|", StringComparison.Ordinal))
        {
            var claimed = ResolvePayloadId(line[8..], null, out var wire);
            var source = forceSenderId ? senderId : claimed;
            if (source is int from && from != ID && Progress.Store(from, wire) && forceSenderId)
                forwardLine = BuildTaggedLine("SCDELTA", from, wire);
            return true;
        }

        if (line.StartsWith("SCLEFT|", StringComparison.Ordinal))
        {
            if (_role == NetRole.Client && int.TryParse(line.AsSpan(7), out var departed) &&
                CoopParty.IsGuest(departed) && departed != ID)
            {
                lock (_sync) RemovePendingPeerStateLocked(departed);
                RefreshRemainingParty();
            }
            return true;
        }

        if (line.StartsWith("LOBBYSTATE|", StringComparison.OrdinalIgnoreCase))
        {
            var claimed = ResolvePayloadId(line["LOBBYSTATE|".Length..], null, out var payload);
            var source = forceSenderId ? senderId : claimed;
            if (source is not int from || !CoopParty.IsPlayer(from) || from == ID) return true;
            var split = payload.IndexOf('|');
            if (split <= 0 || split > MaxIdentityFieldChars) return true;
            UpdatePeerName(from, payload[..split]);
            if (forceSenderId) forwardLine = BuildTaggedLine("LOBBYSTATE", from, payload);
            return true;
        }

        if (line.StartsWith("RUNEPROG|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["RUNEPROG|".Length..];
            lock (_sync) _hasRemote = true;
            // Permanent progression belongs to the host's selected save. Clients receive that
            // state for the session, but their own save never imports unlocks into the host.
            if (_role != NetRole.Host)
                SharedProgress.ReceiveRuneProgress(this, payload);
            return true;
        }

        if (line.StartsWith("ASSIST|", StringComparison.Ordinal))
        {
            if (_role == NetRole.Client && RunLaunchWireCodec.TryDecodeAssist(line["ASSIST|".Length..], out var rules))
                ReceiveAssist(rules!);
            return true;
        }

        if (line.StartsWith("HPMULT|", StringComparison.Ordinal))
        {
            if (_role == NetRole.Client && EnemyHealthRules.TryRead(line["HPMULT|".Length..], out var health))
                ReceiveEnemyHealth(health);
            return true;
        }

        if (line.StartsWith("LDESC|"))
        {
            var payload = line["LDESC|".Length..];
            lock (_sync) _hasRemote = true;
            LobbySession.ReceiveLevelDesc(payload);
            return true;
        }

        if (line.StartsWith("LSEED|"))
        {
            var payload = line["LSEED|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveLevelSeed(payload);
            return true;
        }

        if (line.StartsWith("LGRAPH|"))
        {
            var payload = line["LGRAPH|".Length..];
            lock (_sync) _hasRemote = true;
            GameDataSync.ReceiveLevelGraph(payload);
            return true;
        }

        if (line.StartsWith("SKIN|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["SKIN|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var skin);
            skin = ClampProtocolText(skin, MaxIdentityFieldChars);
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Skin = skin;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                var skinId = effectiveId.Value;
                var skinValue = skin;
                MainThreadPump.EnqueueMainThreadCoalesced(string.Create(CultureInfo.InvariantCulture, $"net:skin:{skinId}"), () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    try
                    {
                        WorldSync.SetClientSkin(skinId, skinValue);
                        if (skinId == primaryId)
                            GameDataSync.ReceiveHeroSkin(skinValue);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("[NetNode] Failed to handle hero skin: {msg}", ex.Message);
                    }
                });

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("SKIN", effectiveId.Value, skin);
            }
            return true;
        }

        if (line.StartsWith("HEAD|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["HEAD|".Length..];
            var effectiveId = ResolvePayloadId(payload, senderId, out var skinHead);
            skinHead = ClampProtocolText(skinHead, MaxIdentityFieldChars);
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue)
            {
                int primaryId;
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.Head = skinHead;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                    primaryId = _primaryRemoteId;
                }

                var headId = effectiveId.Value;
                var headSkinValue = skinHead;
                MainThreadPump.EnqueueMainThreadCoalesced(string.Create(CultureInfo.InvariantCulture, $"net:head:{headId}"), () =>
                {
                    if (!IsCurrentNetworkSession())
                        return;
                    try
                    {
                        WorldSync.SetClientHeadSkin(headId, headSkinValue);
                        if (headId == primaryId)
                            GameDataSync.ReceiveHeroHeadSkin(headSkinValue);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("[NetNode] Failed to handle hero skin: {msg}", ex.Message);
                    }
                });

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildTaggedLine("HEAD", effectiveId.Value, skinHead);
            }
            return true;
        }

        if (line.StartsWith("GEN|"))
        {
            var payload = line["GEN|".Length..];
            lock (_sync) _hasRemote = true;
            LobbySession.ReceiveGeneratePayload(payload);
            return true;
        }

        if (line.StartsWith("CGDATA|", StringComparison.OrdinalIgnoreCase))
        {
            if (IsHost) return true;
            var payload = line["CGDATA|".Length..];
            lock (_sync) _hasRemote = true;
            RunLaunchFlow.ReceiveCustomGameData(payload);
            return true;
        }

        if (line.StartsWith("LEVEL|", StringComparison.Ordinal))
        {
            var parts = line.Split('|');
            if (parts.Length != 5 || !int.TryParse(parts[1], out var seat) ||
                string.IsNullOrWhiteSpace(parts[2]) || parts[2].Length > MaxIdentityFieldChars ||
                !long.TryParse(parts[3], out var sequence) || sequence <= 0 ||
                !int.TryParse(parts[4], out var attempt) || attempt != Attempt) return true;
            if (forceSenderId) seat = senderId!.Value;
            if (!CoopParty.IsPlayer(seat) || seat == ID) return true;
            lock (_sync)
            {
                if (_departedGuests.Contains(seat)) return true;
                var state = GetOrCreateRemoteLocked(seat);
                if (sequence <= state.LastPositionSequence) return true;
                state.LastPositionSequence = sequence;
                if (state.LevelId != parts[2]) state.HasPosition = false;
                state.LevelId = parts[2];
                state.HasRemote = _hasRemote = true;
                if (_primaryRemoteId == 0) _primaryRemoteId = seat;
            }
            if (forceSenderId)
                forwardLine = FormattableString.Invariant($"LEVEL|{seat}|{parts[2]}|{sequence}|{attempt}\n");
            return true;
        }

        if (line.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseAnimPayload(payload, out var parsedId, out var animName, out var q, out var gFlag);
            var effectiveId = parsedId ?? senderId;
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    // Count actual presses, not reads of a retained pose. A delayed
                    // reliable batch can contain multiple identical transitions.
                    state.AnimRevision++;
                    state.ConsecutiveAnims = state.HasAnim && state.Anim == animName
                        ? Math.Min(3, state.ConsecutiveAnims + 1) : 1;
                    state.Anim = animName;
                    state.AnimQueue = q;
                    state.AnimG = gFlag;
                    state.HasAnim = true;
                    if (_pendingAttacks.HasItems && (animName == "idle" ||
                        SeamlessCoop.Ghost.RemoteWeaponReplay.IsShieldPose(animName)))
                        DiscardFinishedSwingsLocked(state.Id);
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildAnimLine(effectiveId.Value, animName, q, gFlag);
            }
            return true;
        }


        if (line.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseHeadAnimPayload(payload, out var parsedId, out var animName);
            var effectiveId = parsedId ?? senderId;
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    state.HeadAnim = animName;
                    state.HasHeadAnim = true;
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildHeadAnimLine(effectiveId.Value, animName);
            }
            return true;
        }

        if (line.StartsWith("INV|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseWeaponPayload(payload, out var parsedId, out var kind, out var slot, out var permanentId, out var ammo);
            var effectiveId = parsedId ?? senderId;
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    if ((uint)slot < (uint)state.PendingWeapons.Length)
                    {
                        state.PendingWeapons[slot] = new RemoteWeaponSnapshot(state.Id, kind, slot, permanentId, ammo);
                        if (_pendingAttacks.HasItems)
                            DiscardReplacedWeaponLocked(state.Id, slot, kind, permanentId);
                    }
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildWeaponLine("INV", effectiveId.Value, kind, slot, permanentId, ammo);
            }
            return true;
        }

        if (line.StartsWith("ATK|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            ParseAttackPayload(payload, out var parsedId, out var kind, out var slot, out var permanentId,
                out var ammo, out var action, out var shot);
            var effectiveId = parsedId ?? senderId;
            if (forceSenderId)
                effectiveId = senderId;
            if (effectiveId.HasValue)
            {
                lock (_sync)
                {
                    var state = GetOrCreateRemoteLocked(effectiveId.Value);
                    // A normal weapon swing replaces the previous body pose. Otherwise
                    // the next retained snapshot replays the pre-attack idle over it.
                    // Negative slots carry independent effects such as lightning arcs.
                    var attack = new RemoteAttack(state.Id, kind, slot, permanentId, ammo, action) { Shot = shot };
                    if (attack.IsWeapon && action == RemoteAttackAction.Attack)
                        state.HasAnim = false;
                    if (attack.IsWeapon && _pendingAttacks.HasItems)
                        DiscardSupersededSwingsLocked(attack);
                    AddBoundedLocked(_pendingAttacks, attack, PendingAttackLimit);
                    state.HasRemote = true;
                    _hasRemote = true;
                    if (_primaryRemoteId == 0)
                        _primaryRemoteId = effectiveId.Value;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildAttackLine(effectiveId.Value, kind, slot, permanentId, ammo, action, shot);
            }
            return true;
        }

        if (line.StartsWith("HP|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line[(line.IndexOf('|') + 1)..];
            if (!TryParseHpPayload(payload, out var parsedId, out var life, out var maxLife, out var lif,
                    out var bonusLife, out var recover))
                return true;
            var seat = forceSenderId ? senderId!.Value : parsedId;
            if (!CoopParty.IsPlayer(seat) || seat == ID) return true;
            lock (_sync)
            {
                if (_departedGuests.Contains(seat)) return true;
                var state = GetOrCreateRemoteLocked(seat);
                state.Life = life;
                state.MaxLife = maxLife;
                state.Lif = lif;
                state.BonusLife = bonusLife;
                state.Recover = recover;
                state.HasRemote = _hasRemote = true;
                if (_primaryRemoteId == 0) _primaryRemoteId = seat;
            }

            if (forceSenderId)
                forwardLine = BuildHpLine(seat, life, maxLife, lif, bonusLife, recover);
            return true;
        }

        // Mob traffic is pure parse + enqueue and never touches the Haxe runtime, so it is handled
        // by one shared core that both this ordered main-thread path and the network-thread fast
        // path can call. Whichever path reaches a given line first is the only one that runs it.
        if (TryHandleMobTrafficLineCore(line, senderId, forceSenderId))
            return true;

        if (line.StartsWith("SPAWNANCHOR|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var parts = line["SPAWNANCHOR|".Length..].Split('|');
            if (parts.Length >= 3 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var anchorCx) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var anchorCy))
            {
                var anchorLevel = ClampProtocolText(parts[2], MaxIdentityFieldChars);
                lock (_sync)
                {
                    _latestHostSpawnAnchor = new HostSpawnAnchor(anchorCx, anchorCy, anchorLevel);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("EXITCOMMIT|", StringComparison.OrdinalIgnoreCase))
        {
            // Host-authored transition decision. A client must never originate one, and the host
            // must never adopt one: accepting a client-origin commit would let a peer drag the
            // whole party through a door it alone decided on.
            if (_role == NetRole.Host)
                return true;

            if (!TryReadAttempt(line, "EXITCOMMIT|".Length, out var payload)) return true;
            if (TryParseExitCommitPayload(payload, out var commit))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingExitTransitionCommits, commit, PendingControlStateLimit);
                    _hasRemote = true;
                }
            }
            return true;
        }

        if (line.StartsWith("PDOWN|", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadAttempt(line, "PDOWN|".Length, out var payload)) return true;
            if (TryParsePlayerDownPayload(payload, senderId, forceSenderId, out var state))
            {
                lock (_sync)
                {
                    if (state.UserId == ID || _departedGuests.Contains(state.UserId)) return true;
                    // The game may not tick the local hero during a scene. Publish
                    // the plate immediately without consuming the rescue event.
                    GetOrCreateRemoteLocked(state.UserId).Downed = state.IsDowned;
                    AddBoundedLocked(_pendingPlayerDownStates, state, PendingControlStateLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildPlayerDownLine(state);
            }
            return true;
        }

        if (line.StartsWith("PREVIVE|", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadAttempt(line, "PREVIVE|".Length, out var payload)) return true;
            if (TryParsePlayerRevivePayload(payload, senderId, forceSenderId, out var request))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingPlayerReviveRequests, request, PendingControlStateLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BuildPlayerReviveLine(request);
            }
            return true;
        }
        if (line.StartsWith("BOSSCINE|", StringComparison.OrdinalIgnoreCase))
        {
            // Boss-room presentation is host-authoritative. Never enqueue or relay a client-origin
            // intro back to the listen server/other peers; doing so can restart a live arena and
            // freeze both the host boss and every player behind a second cinematic lock.
            if (_role == NetRole.Host)
                return true;

            var payload = line["BOSSCINE|".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(payload))
            {
                var levelId = payload.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(levelId))
                {
                    lock (_sync)
                    {
                        AddBoundedLocked(_pendingBossCineLevelIds, levelId, PendingBossCineLimit);
                        _hasRemote = true;
                    }

                }
            }
            return true;
        }

        if (line.StartsWith("INTERDOOR|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERDOOR|".Length..];
            if (TryParseInterDoorPayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterDoorEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERDOOR|{ev.UserId}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.Action}|{(ev.Broken ? 1 : 0)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERELEV|", StringComparison.OrdinalIgnoreCase))
        {
            // Client calls are requests. Only the host's accepted floor is sent to the party.
            forwardLine = null;
            if (SeamlessCoop.Interaction.InterElevatorEvent.TryRead(line["INTERELEV|".Length..],
                forceSenderId ? senderId : null, out var ev))
            {
                lock (_sync)
                    AddBoundedLocked(_pendingInterElevatorEvents, ev, PendingInteractionLimit);
            }
            return true;
        }

        if (line.StartsWith("INTERPLATE|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERPLATE|".Length..];
            if (TryParseInterPressurePlatePayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterPressurePlateEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERPLATE|{ev.UserId.ToString(CultureInfo.InvariantCulture)}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.Sequence.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERCHEST|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERCHEST|".Length..];
            if (TryParseInterTreasureChestPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterTreasureChestEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERCHEST|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERVINELADDER|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERVINELADDER|".Length..];
            if (TryParseInterVineLadderPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterVineLadderEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERVINELADDER|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("INTERTELEPORT|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERTELEPORT|".Length..];
            if (TryParseInterTeleportPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterTeleportEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERTELEPORT|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("BOSSHEROTELE|", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
                return true;

            var payload = line["BOSSHEROTELE|".Length..];
            if (TryParseBossHeroTeleportPayload(payload, senderId, forceSenderId, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingBossHeroTeleports, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

            }
            return true;
        }

        if (line.StartsWith("INTERBREAK|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERBREAK|".Length..];
            if (TryParseInterBreakableGroundPayload(payload, forceSenderId ? senderId : null, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterBreakableGroundEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = BreakableLine(ev) + "\n";
            }
            return true;
        }

        if (line.StartsWith("INTERPORTAL|", StringComparison.OrdinalIgnoreCase))
        {
            var payload = line["INTERPORTAL|".Length..];
            if (TryParseInterPortalPayload(payload, out var ev))
            {
                lock (_sync)
                {
                    AddBoundedLocked(_pendingInterPortalEvents, ev, PendingInteractionLimit);
                    _hasRemote = true;
                }

                if (_role == NetRole.Host && senderId.HasValue)
                    forwardLine = $"INTERPORTAL|{ev.Action}|{ev.X.ToString(CultureInfo.InvariantCulture)}|{ev.Y.ToString(CultureInfo.InvariantCulture)}|{ev.LevelId}\n";
            }
            return true;
        }

        if (line.StartsWith("DIED", StringComparison.OrdinalIgnoreCase))
        {
            if (_role == NetRole.Host)
            {
                var _remoteId = senderId ?? 0;
                _log.Information("[NetNode] Remote hero died (id {Id})", _remoteId);
                forwardLine = "DIED\n";
            }
            GameDataSync.TriggerRemoteDeath();
            return true;
        }

        if (line.StartsWith("KICK"))
        {
            if (!IsHost) HostClosed = true;
            return false;
        }

        if (line.StartsWith("BYE", StringComparison.OrdinalIgnoreCase))
        {
            return !IsCurrentGoodbye(line, senderId);
        }

        TryHandlePlayerFrame(line, senderId, null, out forwardLine);
        return true;
    }

    // Only these records can be applied directly on the Steam reader. They
    // update managed snapshots/queues under _sync and never call the game API.
    private bool TryHandlePlayerFrame(string line, int? senderId, SteamClientConnection? sender, out string? forwardLine)
    {
        if (line.StartsWith("SCPET|", StringComparison.Ordinal))
        {
            forwardLine = ReceivePets(line, senderId, sender);
            return true;
        }
        forwardLine = null;
        var fastVote = line.StartsWith("EXITFAST|", StringComparison.Ordinal);
        var vote = fastVote || line.StartsWith("EXITREADY|", StringComparison.Ordinal);
        if (!vote && !IsPositionLine(line)) return false;
        var forceSenderId = _role == NetRole.Host && senderId.HasValue;
        if (fastVote && !forceSenderId) return true;
        lock (_sync)
        {
            if (_disposed || sender is { Closed: true }) return true;
            if (vote)
            {
                if (!TryReadAttempt(line, fastVote ? "EXITFAST|".Length : "EXITREADY|".Length, out var payload) ||
                    !TryParseExitReadyPayload(payload, senderId, forceSenderId, out var exit) ||
                    exit.UserId == ID || _departedGuests.Contains(exit.UserId)) return true;
                var peer = GetOrCreateRemoteLocked(exit.UserId);
                if (exit.Sequence <= peer.LastExitVoteSequence) return true;
                peer.LastExitVoteSequence = exit.Sequence;
                AddBoundedLocked(_pendingExitReadyStates, exit, PendingControlStateLimit);
                _hasRemote = true;
                if (forceSenderId) forwardLine = BuildExitReadyLine(exit);
                return true;
            }

            if (!TryParsePositionLine(line, out var remoteId, out var cx, out var cy, out var dir,
                    out var posLevel, out var posSequence, out var posRoom, out var ridingShaft, out var headPose)) return true;
            if (forceSenderId) remoteId = senderId!.Value;
            if (!CoopParty.IsPlayer(remoteId) || remoteId == ID) return true;
            // A final unreliable frame can arrive after the reliable SCLEFT.
            if (_departedGuests.Contains(remoteId)) return true;
            var state = GetOrCreateRemoteLocked(remoteId);
            if (posSequence <= state.LastPositionSequence) return true;
            if (!state.HasPosition || state.LevelId != posLevel || state.RoomId != posRoom)
            {
                state.Pets = null;
                state.LastPetSequence = posSequence;
            }
            state.LastPositionSequence = posSequence;
            state.X = cx;
            state.Y = cy;
            state.Dir = dir;
            state.HasPosition = true;
            state.LevelId = state.RoomLevelId = posLevel;
            state.RoomId = posRoom;
            state.RidingShaft = ridingShaft;
            state.Homunculus = headPose;
            state.HasRoom = true;
            state.HasRemote = _hasRemote = true;
            if (_primaryRemoteId == 0) _primaryRemoteId = remoteId;
            if (forceSenderId)
                forwardLine = BuildPosLine(remoteId, cx, cy, dir, posLevel, posSequence, posRoom, ridingShaft, Attempt, headPose);
            return true;
        }
    }
}

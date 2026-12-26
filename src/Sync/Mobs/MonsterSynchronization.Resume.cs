using dc.en;
using dc.en.mob.boss;
using dc.pr;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // __uid is a local serialization reference, not a network id. It is
    // stable only across a full reload of this exact floor on the same PC.
    // Include the allocator watermark even when every enemy has been killed.
    private static Dictionary<int, int>? _restoringIds;
    private static readonly HashSet<int> ResumeCandidates = [];

    internal static int PendingCount { get { lock (Sync) return s_pendingReplicaDeaths.Count; } }

    internal static bool DiscardSpentDeath(Mob mob)
    {
        if (mob.life > 0 || !IsPendingReplicaDeath(mob)) return false;
        lock (Sync)
            return mob.__uid == 0 || mob.onDieDone || !MobToId.TryGetValue(mob, out int id) ||
                !s_pendingReplicaDeaths.TryGetValue(id, out var death) || death.AttemptedAt != null;
    }

    internal static DeferredDeath[] DeferredDeaths(int map, int seat)
    {
        lock (Sync)
        {
            if (s_levelIdentityToken != map || s_pendingReplicaDeaths.Count == 0) return [];
            List<DeferredDeath> result = [];
            foreach (var (id, death) in s_pendingReplicaDeaths)
            {
                var mob = death.Actor;
                if (id <= 0 || death.AttemptedAt != null || mob.destroyed || mob.onDieDone || mob.__uid == 0 ||
                    !DoesLevelMatchCurrentIdentityLocked(mob._level)) continue;
                var obs = death.Observation;
                result.Add(new(mob.__uid, id, obs.HeroRoom, obs.Cursed, obs.Loot?.X ?? -1, obs.Loot?.Y ?? -1,
                    obs.KillerSeat > 0 && obs.KillerSeat != seat));
            }
            return result.ToArray();
        }
    }

    // The shrine is already empty between TierItemFound and the final
    // selection. Saving here would lose the scroll without granting a tier.
    internal static bool ChoosingScroll(Game game) =>
        _scrollChoice is { destroyed: false } choice && WorldSync.SameRuntimeObject(choice.hero, game.hero);

    internal static int[] SaveBindings(Game game)
    {
        lock (Sync)
        {
            var packed = new List<int>(1 + MobToId.Count * 2) { Math.Max(1, nextRuntimeSyncId) };
            foreach (var (mob, id) in MobToId)
            {
                if (id <= 0 || mob.destroyed || mob.onDieDone || mob.life <= 0 ||
                    mob.__uid == 0 || !WorldSync.SameRuntimeObject(mob._level?.game, game)) continue;
                packed.Add(mob.__uid);
                packed.Add(id);
            }
            return packed.ToArray();
        }
    }

    internal static int[] SavedLiving(int[] bindings)
    {
        var live = new List<int>();
        for (int i = 2; i < bindings.Length; i += 2) live.Add(bindings[i]);
        return live.ToArray();
    }

    internal static int[]? CurrentLiving(int map)
    {
        lock (Sync)
        {
            if (!s_levelIdentityReady || map != s_levelIdentityToken) return null;
            return IdToMob.Where(p => p.Key > 0 && p.Value is { destroyed: false, onDieDone: false, life: > 0 })
                .Select(p => p.Key).ToArray();
        }
    }

    internal static bool RegistryReady(Game game, int map)
    {
        lock (Sync)
            return TryGetCurrentLevelIdentityTokenLocked(out var generation) && generation == map &&
                WorldSync.SameRuntimeObject(currentLevel?.game, game);
    }

    private static int AllocateId(Mob mob)
    {
        if (_restoringIds != null && _restoringIds.Remove(mob.__uid, out var id) && !IdToMob.ContainsKey(id))
            return id;
        return nextRuntimeSyncId++;
    }

    private static Dictionary<int, int> UnpackBindings(int[] packed)
    {
        Dictionary<int, int> byUid = new();
        for (int i = 1; i + 1 < packed.Length; i += 2)
            if (packed[i] != 0 && packed[i + 1] > 0)
                byUid.TryAdd(packed[i], packed[i + 1]);
        return byUid;
    }

    internal static void RestoreBindings(Game game, RunImage image, bool host, int[] living)
    {
        var packed = image.MobBindings;
        lock (Sync)
        {
            ResumeCandidates.Clear();
            RestoreCastleRegistry(NativeCheckpoint.Floor(game.curLevel), host ? packed : null);
            if (!RegistryReady(game, image.Map))
                throw new InvalidDataException("Cannot restore the saved floor's enemy registry");
            if (!host)
            {
                var byUid = UnpackBindings(packed);
                // The native image can itself contain sleeping deaths. The
                // journal supersedes that list, including an empty list after
                // the player has already collected the loot.
                foreach (var d in image.Deferred) byUid.TryAdd(d.Uid, d.Id);
                var pending = new Dictionary<int, DeferredDeath>();
                foreach (var d in image.WaitingDeaths) pending.TryAdd(d.Id, d);
                var keep = living.ToHashSet();
                foreach (var mob in trackedMobs.ToArray())
                {
                    if (!byUid.TryGetValue(mob.__uid, out int id) || mob.destroyed) continue;
                    s_clientMobRooms[id] = MobRoom(mob._level);
                    TryRebindTrackedMobSyncIdLocked(mob, id);
                    ResumeCandidates.Add(id);
                    // Loading a saved summon skips createAllies. Arm the
                    // existing one-shot transition on the registered
                    // replica, without spawning allies or ending the wave
                    // before the host actually advances combatPhase.
                    if (image.Level == "Throne" && keep.Contains(id) &&
                        mob is KingsHand { ready: true, life: > 0, onDieDone: false,
                            action: KHAction.KH_OutOfCombat } hand &&
                        IdToMob.TryGetValue(id, out var replica) && WorldSync.SameRuntimeObject(replica, hand))
                        BossSummons.BeginWave(replica, hand.combatPhase);
                    if (keep.Contains(id) || !pending.TryGetValue(id, out var d) || d.Uid != mob.__uid ||
                        mob.onDieDone || mob is dc.en.mob.Boss) continue;
                    // Restore the wait, not the payout. The existing one-shot
                    // path still owns culling, curse, location and native loot.
                    UnboundDeathObservations[id] = new DeathObservation(d.HeroRoom, d.Cursed,
                        d.X >= 0 && d.Y >= 0 ? (d.X, d.Y) : null)
                    {
                        HasConfirmation = true, KillerSeat = d.OtherKill ? 1 : 0
                    };
                    QueueReplicaDeath(mob, id);
                    UnboundDeathObservations.Remove(id);
                }
                PruneMissedDeaths(image.Map, living);
            }
            else RefreshAfterReconnect();
        }
    }

    internal static int? CurrentHandWave(Level? level) =>
        level?.boss is KingsHand { ready: true, destroyed: false, onDieDone: false, life: > 0,
            action: KHAction.KH_OutOfCombat, combatPhase: 0 or 1 } hand &&
        level.map?.id?.ToString() == "Throne" ? hand.combatPhase : null;

    // A guest can load the first wave while the host is already on the
    // second. The actor snapshots carry the minions, but the upper floor
    // only exists if the local summon animation ran. Do not cast it again.
    internal static void RestoreHandWave(Level level, int phase)
    {
        if (level.boss is not KingsHand { ready: true, destroyed: false, onDieDone: false,
                life: > 0, playZone: not null } hand || phase is not (0 or 1) || hand.combatPhase > phase ||
            level.map?.id?.ToString() != "Throne" || GetClientBossReplica(hand) is not { } replica) return;
        if (hand.action is not KHAction.KH_OutOfCombat || hand.combatPhase != phase)
        {
            hand.combatPhase = phase;
            hand.setAction(new KHAction.KH_OutOfCombat());
            hand.hasGravity = false;
            hand.setSideFloorState(false);
            hand.setTopFloorState(true);
        }
        BossSummons.BeginWave(replica, phase);
    }

    // Remove only replicas that existed in the loaded copy. Never send a
    // death event or call onDie here: those kills have already settled.
    internal static void PruneMissedDeaths(int map, int[] living)
    {
        lock (Sync)
        {
            if (IsHostAuthorityForNetIds() || s_levelIdentityToken != map) return;
            var keep = living.ToHashSet();
            foreach (var id in ResumeCandidates.ToArray())
            {
                if (keep.Contains(id) || !IdToMob.TryGetValue(id, out var mob) || mob.destroyed) continue;
                if (IsPendingReplicaDeath(mob))
                {
                    ResumeCandidates.Remove(id);
                    continue;
                }
                s_clientMobLifecycle.MarkDead(map, id);
                RemoveSpentActorLocked(mob);
                ResumeCandidates.Remove(id);
            }
        }
    }

    internal static void RemoveCompletedEncounter(Level level)
    {
        if (!RunResume.WaitingForWorld || !IsClient(LobbySession.NetRef) ||
            level.boss is not dc.en.mob.Boss { destroyed: false, life: > 0 } boss ||
            !WorldSync.SameRuntimeObject(boss._level, level)) return;
        lock (Sync)
        {
            if (boss is Giant giant)
            {
                // A returning seat may still have the floor saved under a
                // grounded hand, or a platform supplied during the handshake.
                // Both need the live hand references before disposing the boss.
                GiantWindow.Restore(level, null);
                RetireGiantPlatform(giant.leftHand);
                RetireGiantPlatform(giant.rightHand);
            }
            if (MobToId.TryGetValue(boss, out int id) && id > 0)
                s_clientMobLifecycle.MarkDead(s_levelIdentityToken, id);
            RemoveSpentActorLocked(boss);
        }
    }

    private static void RemoveSpentActorLocked(Mob mob)
    {
        mob.set_targetable(false);
        if (mob is dc.en.mob.Boss)
        {
            mob.onDieDone = true;
            mob.life = 0;
        }
        mob.destroy();
        RemoveTrackedMobLocked(mob, "resume_already_dead");
    }

    internal static void RefreshAfterReconnect()
    {
        lock (Sync)
        {
            s_lastHostMobRegistryToken = 0;
            s_hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
            s_lastHostMobRegistrySendFrame = -99999.0;
            s_lastHostAuthoritativeFullResyncFrame = -99999.0;
            s_lastHostBossReliableKeyframeFrame = -99999.0;
            s_hostAuthoritativeBootstrapResyncsRemaining = HostAuthoritativeBootstrapResyncCount;
        }
    }
}

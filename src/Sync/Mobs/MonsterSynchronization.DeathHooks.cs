using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using SeamlessCoop.Ghost;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.PortableCore;
using SeamlessCoop.Tools;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private static bool DeferClientDeath(Mob? mob)
        {
            if (mob == null || !IsClient(LobbySession.NetRef) || IsClientDeathOwner(mob) || !IsSyncMob(mob))
                return false;
            if (!IsPendingReplicaDeath(mob))
            {
                MarkSuppressedClientMobDie(mob);
                if (mob.life <= 0)
                    mob.life = GetClientAuthoritativeLifeFallback(mob, 1);
            }
            return true;
        }

        // A completed actor can already have lost its registry entry.
        // Check before IsSyncMob excludes destroyed actors.
        private static bool CompletedSyncedDeath(Mob? mob) =>
            mob is { onDieDone: true } && WorldSession != null &&
            MultiplayerSettingsStorage.EnableMobsSync && IsSyncMobByType(mob) &&
            !IsLocalEncounter(mob) && !BossSyncHelpers.IsBossMob(mob);

        // Returning early in Mob.onDie does not stop an override from
        // affecting other actors before or after it calls the base method.
        private static bool RunDeathOverride(Mob mob) =>
            !CompletedSyncedDeath(mob) && !DeferClientDeath(mob);

        private static void InstallDeathReleases()
        {
            dc.en.mob.Hook_Worm.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Arbiter.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_U28_VacuumCleaner.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Pitcher.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_AxeStatue.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Tick.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };

            // Flock reactions, parent formation, and the next summon timer.
            dc.en.mob.Hook_Fly.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_S_Fly.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_S_ZombieFly.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Harpy.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };

            // Remove attachments, end revivals, update nearby morph timers
            // or release the nest's burst only once the kill is final.
            dc.en.mob.Hook_Mage360.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_AnchorGuy.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Necromant.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Morpher.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
            dc.en.mob.Hook_Spawner.onDie += (orig, m) => { if (RunDeathOverride(m)) orig(m); };
        }

        private static void Hook_Mob_onDie(Hook_Mob.orig_onDie orig, Mob self)
        {
            // Native Mob.onDie increments UserStats before it inspects
            // onDieDone.
            if (CompletedSyncedDeath(self)) return;

            if (OwnsOutro(self) && IsClient(LobbySession.NetRef) && authoritativeClientMobDieDepth == 0)
            {
                // Called from the local script's last keyframe, including a delayed dialogue.
                // A separate host MOBDIE must never run the boss's override a second time.
                if (self.onDieDone || clientCompletedAuthoritativeBossDeaths.Contains(self)) return;
                // The local escape can finish before the host accepts the dialogue.
                // Capture the identity before native onDie removes its registry entry.
                int keeperId = 0, keeperGeneration = 0;
                if (self is dc.en.mob.boss.TimeKeeper { isBeaten: true } &&
                    TryGetCurrentLevelIdentityToken(out keeperGeneration))
                    TryGetMobSyncId(self, out keeperId);
                RunWithAuthoritativeClientMobDie(self, () => orig(self));
                lock (Sync)
                {
                    clientCompletedAuthoritativeBossDeaths.Add(self);
                    s_clientBossAuthoritativeZeroLifeFrame.Remove(self);
                    if (keeperId > 0 && keeperGeneration == s_levelIdentityToken && IsCompletedAuthoritativeBossDeath(self))
                        s_clientMobLifecycle.MarkDead(keeperGeneration, keeperId);
                }
                return;
            }
            var lifecycleGeneration = 0;
            var lifecycleNetId = -1;
            var authoritativeClientDeath = false;
            var credit = DeathCredit.Personal;
            int killer = 0;
            if (self != null && IsClient(LobbySession.NetRef) && IsClientDeathOwner(self) &&
                TryGetMobSyncId(self, out lifecycleNetId) &&
                TryGetCurrentLevelIdentityToken(out lifecycleGeneration))
            {
                lock (Sync)
                {
                    // MarkDead blocks stale snapshots before the game pays out the
                    // kill. Let the matching native actor through exactly once.
                    if (s_clientMobLifecycle.IsDead(lifecycleGeneration, lifecycleNetId))
                    {
                        if (!s_pendingReplicaDeaths.TryGetValue(lifecycleNetId, out var death) ||
                            !death.TryEnterNative(self)) return;
                        credit = death.Observation.ForRoom(MobRoom(self._level));
                        killer = death.Observation.KillerSeat;
                    }
                }

                authoritativeClientDeath = true;
            }

            if (ShouldSuppressClientBossDie(self))
            {
                MarkSuppressedClientBossDie(self);
                MarkSuppressedClientMobDie(self);
                return;
            }

            if (DeferClientDeath(self)) return;

            var shouldSendDie = false;
            var dieSyncId = -1;
            var dieX = 0.0;
            var dieY = 0.0;
            var dieType = string.Empty;
            NetNode? dieNet = null;
            NetNode.MobRegistryEntry? deathRegistration = null;
            var isBossDeathCandidate = false;
            if (self != null && suppressMobDieSendDepth <= 0)
            {
                dieNet = LobbySession.NetRef;
                isBossDeathCandidate = BossSyncHelpers.IsBossMob(self);

                if (dieNet != null &&
                    dieNet.IsAlive &&
                    dieNet.IsHost &&
                    TryGetMobSyncId(self, out dieSyncId))
                {
                    shouldSendDie = true;
                    if (WorldSync.SameRuntimeObject(_guestImpact.Target, self))
                        killer = _guestImpact.AttackerId;
                    else if (WorldSync.SameRuntimeObject(_hostPlayerImpact, self))
                        killer = dieNet.id;
                    if (!isBossDeathCandidate && !IsInHeroRoom(self))
                        credit = DeathCredit.WorldOnly;
                    // Ordinary deaths resolve solely by host ID. Send the centre
                    // of the exact cell used by native Mob.dropLoot, including for
                    // flyers whose current sprite may be above an inaccessible pit.
                    if (!isBossDeathCandidate && self.lastStablePt is { } cell &&
                        self._level?.map is { } map && cell.cx >= 0 && cell.cx < map.wid &&
                        cell.cy >= 0 && cell.cy < map.hei)
                    {
                        dieX = (cell.cx + .5) * PixelsPerCase;
                        dieY = (cell.cy + .5) * PixelsPerCase;
                    }
                    else
                    {
                        dieX = GetSyncX(self);
                        dieY = GetSyncY(self);
                    }
                    dieType = BuildMobStateTypeSignature(self);
                    // Native onDie can unregister the entity and clear its identity.
                    // Capture first, send only once a final death has been established.
                    if (!isBossDeathCandidate && !string.IsNullOrWhiteSpace(dieType))
                    {
                        lock (Sync)
                        {
                            if (s_unannouncedHostMobIds.Contains(dieSyncId) &&
                                IdToMob.TryGetValue(dieSyncId, out var owner) &&
                                s_unboundSpawnPositions.TryGetValue(owner, out var spawn))
                            {
                                var room = MobRoom(owner._level);
                                if (room >= 0)
                                {
                                    int summoner = GetSummonerIdLocked(owner, out var summon);
                                    deathRegistration = new NetNode.MobRegistryEntry(dieSyncId, s_levelIdentityToken,
                                        TagWorldSpawn(owner, EarlyMobDeaths<Mob>.Marker + dieType, summon), spawn.X, spawn.Y,
                                        summoner, owner.elite, summon != null, room, campCells: summon?.CampCells ?? 0);
                                }
                            }
                        }
                    }
                }
            }

            // An unvisited side room hasn't run its one-time enemy lookup yet.
            // Hold the native reference before onDie unregisters it. Only the
            // room's own update may play the story and drop the key on entry.
            if (self is dc.en.mob.BoilerRoom { _level.entities: { } entities } guard &&
                (authoritativeClientDeath || shouldSendDie))
            {
                for (int i = 0; i < entities.length; ++i)
                    if (entities.getDyn(i) is StaphyRoomManager { destroyed: false, hasStaphy: false } room)
                    {
                        room.staphy = guard;
                        room.hasStaphy = true;
                        break;
                    }
            }

            var previous = _deathCredit;
            var previousOtherKill = _otherPlayersKill;
            var previousSources = _deathSources;
            var previousSoul = _soulSource;
            _soulSource = shouldSendDie ? dieSyncId : authoritativeClientDeath ? lifecycleNetId : 0;
            _deathCredit = credit;
            _otherPlayersKill = killer > 0 && LobbySession.NetRef is { } session && session.id != killer;
            // Parting Gift belongs to the killer. An explosive affix may
            // instead have been placed by a different attacker.
            _deathSources = (self, killer > 0 && !_otherPlayersKill && credit != DeathCredit.WorldOnly,
                shouldSendDie && GuestExplosions.TryGetValue(dieSyncId, out var mark) ? mark : default);
            try { orig(self); }
            finally
            {
                _soulSource = previousSoul;
                _deathSources = previousSources;
                _otherPlayersKill = previousOtherKill;
                _deathCredit = previous;
            }

            if (self == null)
                return;

            ClearSuppressedClientBossDie(self);

            if (authoritativeClientDeath)
            {
                var stillAlive = false;
                try { stillAlive = !self.destroyed && self.life > 0; } catch { }
                if (!stillAlive)
                {
                    lock (Sync)
                        s_clientMobLifecycle.MarkDead(lifecycleGeneration, lifecycleNetId);
                }
            }

            // Some regular monsters have a native temporary death and resume with
            // one HP. Keep their identity until the host observes a final death.
            if (shouldSendDie && !isBossDeathCandidate && !self.destroyed && self.life > 0 && !self.onDieDone)
            {
                QueueHostMobDirty(self, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                return;
            }

            // Some multi-phase bosses route a depleted phase through onDie(), then rebuild the
            // same encounter with positive life.  That is not a victory.  Keep its authoritative
            // mapping and immediately publish the rebuilt phase instead of sending a death packet,
            // removing tracking, or reviving players early.
            if (shouldSendDie && isBossDeathCandidate)
            {
                var bossContinues = false;
                try { bossContinues = !self.destroyed && self.life > 0; } catch { }
                if (bossContinues)
                {
                    QueueHostMobDirty(self, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    return;
                }

                // Some phase transitions destroy the depleted native object outright and rebuild
                // the encounter behind a new one, so "!destroyed" alone misreads them as a real
                // death. If a different living Level.boss carries the same stable identity, this
                // is a hand-off: publish the rebuilt phase immediately instead of a death packet.
                if (TryGetHostBossPhaseSuccessor(self, out var phaseSuccessor))
                {
                    QueueHostMobDirty(phaseSuccessor, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    return;
                }
            }

            if (shouldSendDie && dieNet != null && dieNet.IsAlive && dieSyncId >= 0)
            {
                if (TryGetCurrentLevelIdentityToken(out var identityToken))
                {
                    int strike = WorldSync.SameRuntimeObject(_guestImpact.Target, self)
                        ? _guestImpact.Source.WeaponStrike : 0;
                    if (strike > 0 && _guestImpact.Source.BatStun)
                        ConfirmGuestBatStun(self, _guestImpact.Attack?.source);
                    lock (Sync)
                    {
                        RememberHostDeathTombstoneLocked(self, dieSyncId, dieX, dieY, identityToken, killer, strike);
                    }
                    RunResume.ConfirmedDeath(identityToken);

                    if (deathRegistration is { } entry && entry.Generation == identityToken)
                    {
                        try { dieNet.SendMobRegistry(identityToken, [entry]); }
                        catch (Exception ex) { Log.Debug(ex, "[MobSync] early death registration failed for {Id}", dieSyncId); }
                    }

                    // Authoritative death: one reliable MOBDIE path (no dual MOBEVENT|die).
                    dieNet.SendMobDie(dieSyncId, dieX, dieY, identityToken, dieType,
                        killerSeat: killer, weaponStrike: strike);
                    Tools.GameTrace.Event("mob", "host sent MOBDIE syncId={SyncId} x={X:F0} y={Y:F0} gen={Gen} type={Type}", dieSyncId, dieX, dieY, identityToken, dieType);
                }
            }

            lock (Sync)
            {
                RemoveTrackedMobLocked(self, "on_die");
            }
        }

        private static void RunWithSuppressedMobDieSend(Action action)
        {
            if (action == null)
                return;

            suppressMobDieSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobDieSendDepth--;
            }
        }

    }
}

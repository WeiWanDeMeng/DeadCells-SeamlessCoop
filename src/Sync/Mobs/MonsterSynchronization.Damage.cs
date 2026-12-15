using dc.en;
using dc.tool.atk;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private static readonly UnboundMobHits<Mob> s_unboundClientHits = new();

        private static void RunWithSuppressedMobHitSend(Action action)
        {
            if (action == null)
                return;

            suppressMobHitSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobHitSendDepth--;
            }
        }

        // In this build Entity.applyAttackResult subtracts life, calls onDamage
        // and finally onDie. Wrap the whole operation, including a suppressed
        // lethal callback, and capture the source before AttackData can be reused.
        private void Hook_Mob_applyAttackResult(Hook_Mob.orig_applyAttackResult orig, Mob self, AttackData attack)
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || attack == null ||
                System.Threading.Volatile.Read(ref suppressMobHitSendDepth) > 0 || !IsSyncMob(self))
            {
                orig(self, attack!);
                return;
            }

            if (OwnsOutro(self) || KingWeaponHooks.IsKingWeaponAttack(attack)) return;
            if (net.WaitingForBossScene && (Bosses.BossSyncHelpers.IsBossMob(self) || GiantOwner(self) != null) &&
                IsDamageFromLocalPlayer(attack)) return;
            var before = GetMobLifeOrFallback(self, 0);
            if (before <= 0 || attack.finalDmg <= 0 || !TryGetCurrentLevelIdentityToken(out var generation))
            {
                orig(self, attack);
                return;
            }

            bool client = !net.IsHost;
            bool local = IsDamageFromLocalPlayer(attack);
            // The sender's room must be captured at impact, before another frame
            // (or an unbound-hit retry) can move the player through a doorway.
            if (local && WorldSync.me?._level != null && !IsInHeroRoom(self)) return;
            var room = client ? MobRoom(self._level) : 0;
            if (room < 0) return;
            var intent = client ? ReadAttackIntentDamage(attack) : 0.0;
            TryGetMobSyncId(self, out int id);
            double x = GetWorldX(self), y = GetWorldY(self);
            string type = BuildMobStateTypeSignature(self);

            try
            {
                orig(self, attack);
                // onDie has its own reliable path. Never inspect a disposed mob
                // for coordinates or send a second zero after a boss phase swap.
                if (self.destroyed || !ReferenceEquals(net, LobbySession.NetRef) ||
                    !TryGetCurrentLevelIdentityToken(out int current) || current != generation) return;

                bool suppressed = client && WasClientMobDeathSuppressed(self);
                int life = suppressed ? 0 : GetMobLifeOrFallback(self, before);
                if (!client)
                {
                    if (id <= 0 || life == before) return;
                    if (local && life < before) RecordPartyDamage(self, net.id, before, life);
                    var update = new NetNode.MobEventUpdate(id, x, y, NormalizeDir(self.dir),
                        SingleEvent(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"hit|{life}")), type, generation);
                    PublishHit(net, update);
                    return;
                }

                // Keep the existing lethal fallback for indirect player kills.
                if (!local && life > 0) return;
                // The blocking reaction already ran on the actual attacker.
                // Enforcer shield wear travels separately from body damage.
                if (attack.isBlocked() && HasDirectionalReaction(self)) return;
                var damage = EstimateClientAttackDamageHint(intent, before, life, suppressed);
                if (damage <= 0 || !double.IsFinite(damage)) return;
                var hit = new ClientHitIntent(life, damage, x, y, type, room);
                SendClientHit(net, self, id, generation, hit);
            }
            finally
            {
                if (client && !self.destroyed)
                {
                    TryRecoverClientSyncMobLifeAfterLocalDamage(self, before);
                    TryRecoverSuppressedClientMobDie(self, before);
                    TryRecoverSuppressedClientBossDie(self, before);
                }
            }
        }

        private static void SendClientHit(NetNode net, Mob self, int id, int generation, ClientHitIntent hit)
        {
            if (id <= 0 && !TryGetMobSyncId(self, out id))
            {
                s_unboundClientHits.Add(self, generation, Environment.TickCount64, hit);
                return;
            }
            if (id <= 0) return;
            FlushUnboundClientHits(net);
            PublishHit(net, hit.ToEvent(id, generation));
        }

        private static void PublishHit(NetNode net, NetNode.MobEventUpdate hit)
        {
            var updates = SingleUpdate(hit);
            MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), updates);
            net.SendMobEvents(updates);
        }

        private static void FlushUnboundClientHits(NetNode net)
        {
            if (s_unboundClientHits.Count == 0 || IsSyncQuiescedForTransition() ||
                !TryGetCurrentLevelIdentityToken(out var generation)) return;

            s_unboundClientHits.Drain(generation, Environment.TickCount64, ResolveClientHit,
                (id, hit) => PublishHit(net, hit.ToEvent(id, generation)));
        }

        private static int ResolveClientHit(Mob target)
        {
            if (!IsSyncMob(target) || IsPendingReplicaDeath(target)) return -1;
            lock (Sync)
            {
                if (!IsLevelIdentityReadyLocked(target._level)) return -1;
                if (!TryGetMobSyncId(target, out int id) || id <= 0) return 0;
                return !s_clientMobLifecycle.IsDead(s_levelIdentityToken, id) &&
                    IdToMob.TryGetValue(id, out var bound) && WorldSync.SameRuntimeObject(bound, target) ? id : -1;
            }
        }
    }
}

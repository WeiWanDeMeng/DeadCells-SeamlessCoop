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
            // A mark triggered during a replay uses the striker's execution
            // perks. Only the exact original hit can pay its weapon receipt
            // or trigger Sore Loser's curse.
            if (_guestImpact.AttackerId > 0 && WorldSync.SameRuntimeObject(_guestImpact.Target, self) &&
                !WorldSync.SameRuntimeObject(_guestImpact.Attack, attack))
            {
                var parent = _guestImpact;
                _guestImpact.Source = default;
                if (attack is { source: null, dmgType: dc.DamageType.ExtraDamage })
                {
                    _guestImpact.Attack = attack;
                    _guestImpact.Perks = NetNode.IndirectPerks(parent.Perks);
                }
                try { orig(self, attack); }
                finally { _guestImpact = parent; }
                return;
            }

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || attack == null ||
                System.Threading.Volatile.Read(ref suppressMobHitSendDepth) > 0 || !IsSyncMob(self))
            {
                orig(self, attack!);
                return;
            }

            if (OwnsOutro(self) || KeeperChangingPhase(self) || KingWeaponHooks.IsKingWeaponAttack(attack) ||
                StoryActorProtected(self)) return;
            // Each replica spawns different debris. Only the host's native
            // DeathExplosion rolls count, including a lethal fragment.
            if (!net.IsHost && attack.source is BodyPart) return;
            var delayed = attack.source is BodyPart part ? BlastOwner(part) : ReadCollision(self, attack);
            bool burst = IsLocalBleedBurst(attack, self);
            bool generated = IsLocalGeneratedHit(attack, self);
            if (net.WaitingForBossScene &&
                (Bosses.BossSyncHelpers.IsBossMob(self) || self is dc.en.mob.AmazonBase || GiantOwner(self) != null) &&
                (delayed != default || burst || generated || IsDamageFromLocalPlayer(attack) || IsLocalExtraHit(attack, self))) return;
            var before = GetMobLifeOrFallback(self, 0);
            if (before <= 0 || attack.finalDmg <= 0 || !TryGetCurrentLevelIdentityToken(out var generation))
            {
                orig(self, attack);
                return;
            }

            bool client = !net.IsHost;
            bool extra = IsLocalExtraHit(attack, self);
            bool local = delayed.Local != null || extra || burst || generated || IsDamageFromLocalPlayer(attack);
            bool mapBarrel = client && !local && Interaction.InteractionSync.IsReplicatedBarrelHit(attack.source);
            // SoreLooser.tryToPreventDeath tests the actual source, not the
            // carrier. A pit can finish a monster a player previously hit.
            bool cursesKiller = client && local && self is dc.en.mob.SoreLooser &&
                attack.source is Hero or Pet or dc.en.pet.PetMob or Active or Homunculus;
            // The sender's room must be captured at impact, before another frame
            // (or an unbound-hit retry) can move the player through a doorway.
            if (local && delayed.Local == null && WorldSync.me?._level != null && !IsInHeroRoom(self)) return;
            var room = client ? MobRoom(self._level) : 0;
            if (room < 0) return;
            NetNode.HitSource source = default;
            double intent = 0;
            if (client && !(local && TryReadSourceRoll(attack, self, out intent, out source)))
                intent = ReadAttackIntentDamage(attack);
            if (extra) source = new(attack.sourceTier, true, 0, 1, 0, ExtraDamage: true);
            if (client && local && !extra)
                source = source with { OnDeath = ReadDeathControl(attack) };
            if (client && burst && !source.Valid)
            {
                intent = attack.rawFinalDmg > 0 ? attack.rawFinalDmg : attack.finalDmg;
                source = new NetNode.HitSource(System.Math.Clamp(attack.sourceTier, 0, 255), attack.useHeroScaling, 0, 1, 0)
                    { Element = new(NetNode.ElementalHit.Burst, 0) };
            }
            // Capture before knockback, a roll or a delayed avatar update can
            // put the attacker on the opposite side of this particular target.
            if (client && local && attack.source is { destroyed: false } actor &&
                (actor is Hero || IsCompanion(actor)) && !attack.isBlocked())
                source = source with { Contact = CaptureHitContact(self, attack, actor) };
            var perks = client && local ? ReadExecutionPerks() | CollectorPerks(self, attack) : NetNode.ExecutionPerks.None;
            // A predicted execution changes inflictedDmg to 99999 and can
            // zero a replica. Only the real impact goes to the host.
            if (perks != NetNode.ExecutionPerks.None && intent <= 0) intent = attack.finalDmg;
            TryGetMobSyncId(self, out int id);
            double x = GetWorldX(self), y = GetWorldY(self);
            string type = BuildMobStateTypeSignature(self);
            // Keep damage and fallback hits unchanged. Only the host knows
            // whether this particular impact will actually finish Dracula.
            if (client && local && !extra && self is dc.en.mob.boss.DookuBeast &&
                NetNode.IsDookuBeastType(type) && attack.sourceWeapon is dc.tool.weap.VampireKiller whip &&
                WorldSync.SameRuntimeObject(whip.owner, WorldSync.me) && IsDraculaFinale(self._level.game))
                perks |= NetNode.ExecutionPerks.VampireKiller;

            bool preview = false;
            try
            {
                // Keep the killer for a host pet, trap or delayed blast, too.
                // Otherwise a guest's earlier hit can proc their kill perks.
                var previous = _hostPlayerImpact;
                _hostPlayerImpact = !client && local ? self : null;
                try
                {
                    if (delayed.Guest > 0)
                    {
                        var parent = _guestImpact;
                        _guestImpact = (self, attack, NetNode.IndirectPerks(delayed.Perks), default, delayed.Guest);
                        try { orig(self, attack); }
                        finally { _guestImpact = parent; }
                    }
                    else orig(self, attack);
                }
                finally { _hostPlayerImpact = previous; }
                // onDie has its own reliable path. Never inspect a disposed mob
                // for coordinates or send a second zero after a boss phase swap.
                if (self.destroyed || !ReferenceEquals(net, LobbySession.NetRef) ||
                    !TryGetCurrentLevelIdentityToken(out int current) || current != generation) return;

                bool suppressed = client && WasClientMobDeathSuppressed(self);
                int life = suppressed ? 0 : GetMobLifeOrFallback(self, before);
                if (!client)
                {
                    if (id <= 0 || life == before) return;
                    if (life < before && (local || delayed.Guest > 0))
                        RecordPartyDamage(self, delayed.Guest > 0 ? delayed.Guest : net.id, before, life);
                    var update = new NetNode.MobEventUpdate(id, x, y, NormalizeDir(self.dir),
                        SingleEvent(MobWireCodec.HostHit(life, self.maxLife)), type, generation);
                    PublishHit(net, update);
                    return;
                }

                // A synchronized map barrel already explodes on the host.
                // Preserve the indirect kill fallback for other attacks.
                if (!local && (life > 0 || mapBarrel)) return;
                // The blocking reaction already ran on the actual attacker.
                // Enforcer shield wear travels separately from body damage.
                if (attack.isBlocked() && HasDirectionalReaction(self)) return;
                var damage = EstimateClientAttackDamageHint(intent, before, life, suppressed);
                if (damage <= 0 || !double.IsFinite(damage)) return;
                if (local && life > 0 && life < before && self.lifeBar != null &&
                    !Bosses.BossSyncHelpers.IsBossMob(self))
                {
                    lock (Sync)
                    {
                        if (clientMobHealth.TryGetValue(self, out var hp) && hp.Life > life)
                            clientBarPreviews[self] = new(hp.Life, life, hp.MaxLife, Environment.TickCount64 + 400);
                    }
                }
                if (local && !extra)
                {
                    source = TrackScissorHit(self, attack, suppressed, source);
                    source = TrackWeaponKill(self, attack, source, generation, id, cursesKiller);
                    preview = suppressed && s_currentCut == null && source.ScissorSwing == 0;
                }
                var hit = new ClientHitIntent(life, damage, x, y, type, room, Perks: perks, Source: source);
                if (local && !extra && source.ScissorSwing == 0 &&
                    QueueWeaponHit(net, self, id, generation, hit, attack)) return;
                SendClientHit(net, self, id, generation, hit);
            }
            finally
            {
                if (client && !self.destroyed)
                {
                    TryRecoverClientSyncMobLifeAfterLocalDamage(self, before);
                    TryRecoverSuppressedClientMobDie(self, before);
                    TryRecoverSuppressedClientBossDie(self, before);
                    if (s_currentCut != null) PreviewScissorKill(self);
                    else if (preview) RememberWeaponResult(self, attack, id);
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

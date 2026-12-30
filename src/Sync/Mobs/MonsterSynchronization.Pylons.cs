using dc;
using dc.en;
using dc.en.inter;
using dc.tool.atk;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int ShieldAffect = 28;
    [ThreadStatic] private static int ShieldSourceDepth;
    private static readonly List<PylonLink> Pylons = new();
    private static int NextPylonId, NextPylonHit;

    private sealed class PylonLink(Mob owner, ShieldPylon crystal, int id, int ownerId)
    {
        public readonly Mob Owner = owner;
        public readonly ShieldPylon Crystal = crystal;
        public readonly int Id = id;
        public readonly int OwnerId = ownerId;
        public int LastLife;
        public long Refresh;
        public readonly Dictionary<int, int> LastHit = new();
    }

    private static PylonLink? FindPylon(ShieldPylon crystal)
    {
        foreach (var link in Pylons)
            if (WorldSync.SameRuntimeObject(link.Crystal, crystal)) return link;
        return null;
    }

    private static void InstallPylonHooks()
    {
        InstallThroneBanners();
        Hook_Entity.init += (orig, entity) =>
        {
            orig(entity);
            if (entity is ShieldPylon { shieldTarget: Mob mob } crystal && IsHost(LobbySession.NetRef) &&
                IsSyncMob(mob) && !IsLocalEncounter(mob) && FindPylon(crystal) == null)
                TrackHostPylon(crystal, mob);
        };
        Hook_ShieldPylon.fixedUpdate += (orig, crystal) =>
        {
            if (crystal.shieldTarget is Mob owner && FindPylon(crystal) == null &&
                IsSyncMob(owner) && !IsLocalEncounter(owner))
            {
                if (IsHost(LobbySession.NetRef)) TrackHostPylon(crystal, owner);
                else if (IsClient(LobbySession.NetRef))
                {
                    // A saved native copy has no authority or current network id.
                    crystal.destroy();
                    return;
                }
            }
            ShieldSourceDepth++;
            try { orig(crystal); }
            finally { ShieldSourceDepth--; }
        };

        // These two enemies protect other mobs with the same short-lived
        // affect. Do not suppress unrelated boss, skill or story immunity.
        dc.en.mob.Hook_Shielder.fixedUpdate += (orig, shielder) =>
        {
            ShieldSourceDepth++;
            try { orig(shielder); }
            finally { ShieldSourceDepth--; }
        };
        dc.en.mob.Hook_Defender.fixedUpdate += (orig, defender) =>
        {
            ShieldSourceDepth++;
            try { orig(defender); }
            finally { ShieldSourceDepth--; }
        };

        // A local sight check against an interpolated mob must not pop a replica.
        // Remove the link first when applying a confirmed break.
        Hook_Entity.kill += (orig, entity) =>
        {
            if (entity is ShieldPylon p && IsClient(LobbySession.NetRef) && FindPylon(p) != null) return;
            orig(entity);
        };

        Hook_Entity.applyAttackResult += (orig, entity, attack) =>
        {
            if (entity is KingsHandBomb flag && ReportBannerHit(flag, attack)) return;
            if (entity is not ShieldPylon crystal || LobbySession.NetRef is not { IsAlive: true, IsHost: false } net ||
                FindPylon(crystal) is not { } link)
            {
                orig(entity, attack);
                return;
            }
            if (attack == null || crystal.destroyed || crystal.life <= 0 ||
                !IsDamageFromLocalPlayer(attack) || !IsInHeroRoom(link.Owner) ||
                !TryGetCurrentLevelIdentityToken(out int generation) || IsSyncQuiescedForTransition()) return;

            double damage = attack.finalDmg;
            int room = MobRoom(crystal._level);
            if (room < 0 || damage <= 0 || !double.IsFinite(damage)) return;
            net.SendPylonHit(new(net.id, generation, room, link.OwnerId, link.Id, ++NextPylonHit, damage));
            // Give immediate glass-hit feedback, never run local lethal callbacks.
            crystal.onDamage(attack);
        };
    }

    private static void TrackHostPylon(ShieldPylon crystal, Mob owner)
    {
        crystal.isAlwaysUpdated = true;
        Pylons.Add(new(owner, crystal, ++NextPylonId, 0));
    }

    private static void UpdatePylons(NetNode net, int generation)
    {
        if (generation <= 0 || IsSyncQuiescedForTransition()) return;
        if (net.IsHost && net.TryConsumePylonHits(out var hits))
        {
            try
            {
                foreach (var hit in hits)
                {
                    if (!IsKnownRemoteHitSenderOnHost(net, hit.Sender)) continue;
                    if (hit.Id >= BannerId)
                    {
                        ApplyBannerHit(hit, generation);
                        continue;
                    }
                    if (hit.Id >= MushroomId)
                    {
                        ApplyMushroomHit(hit, generation);
                        continue;
                    }
                    if (hit.Id >= SickleId)
                    {
                        ApplySickleHit(hit, generation);
                        continue;
                    }
                    foreach (var link in Pylons)
                    {
                        var p = link.Crystal;
                        if (hit.Id != link.Id || p.destroyed || p.life <= 0 ||
                            link.Owner.destroyed || link.Owner.life <= 0 ||
                            !TryGetMobSyncId(link.Owner, out var id) ||
                            !hit.Targets(generation, MobRoom(p._level), id, link.Id) ||
                            hit.Sequence <= link.LastHit.GetValueOrDefault(hit.Sender)) continue;
                        link.LastHit[hit.Sender] = hit.Sequence;
                        // Let Entity decide death and run onPyloneDestroyed on the
                        // host once, even when two guests strike on the same tick.
                        AttackUtils.Class.createFromHeroAndHit(WorldSync.me,
                            System.Math.Clamp(hit.Damage, 1d, System.Math.Max(1, p.maxLife) * 8d), null, p);
                        break;
                    }
                }
            }
            finally { NetNode.ReleaseConsumedList(hits); }
        }

        long now = Environment.TickCount64;
        for (int i = Pylons.Count - 1; i >= 0; --i)
        {
            var link = Pylons[i];
            var p = link.Crystal;
            var owner = link.Owner;
            bool gone = owner.destroyed || owner.life <= 0;
            bool dead = gone || p.destroyed || p.life <= 0;
            if (dead)
            {
                Pylons.RemoveAt(i);
                if (!p.destroyed && p.life > 0) p.kill();
                if (!net.IsHost && !gone)
                {
                    // A locally disposed crystal must be recreated by the next
                    // reliable snapshot even when that snapshot has identical HP.
                    lock (Sync) clientLastAppliedHostAffectPayloadBySyncId.Remove(link.OwnerId);
                }
            }
            if (!net.IsHost || gone || (!dead && link.LastLife == p.life && now < link.Refresh)) continue;
            link.LastLife = dead ? 0 : p.life;
            link.Refresh = now + 900;
            ForceEnemyState(owner);
        }
    }

    private static void ForceEnemyState(Mob owner)
    {
        if (!TryGetMobSyncId(owner, out int id) || id <= 0) return;
        lock (Sync)
        {
            hostStatePayloadDirtySyncIds.Add(id);
            EnqueueHostMobDirtyLocked(id, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
        }
    }

    private static string AppendPylons(Mob owner, string payload)
    {
        foreach (var link in Pylons)
        {
            var p = link.Crystal;
            if (p.destroyed || p.life <= 0 || !WorldSync.SameRuntimeObject(owner, link.Owner)) continue;
            var token = new PylonState(link.Id, p.cx, p.cy, p.life, p.maxLife).Pack();
            payload = payload.Length == 0 ? token : payload + "." + token;
        }
        return payload;
    }

    private static void SetPylonHealth(ShieldPylon pylon, PylonState state)
    {
        // initGfx creates the bar at the constructor default of 100. As in
        // vanilla, initLife configures both the entity and the bar's scale.
        // Ordinary hits must keep the previous value for native damage feedback.
        if (pylon.maxLife != state.Max || (pylon.lifeBar is { } bar && bar.max != state.Max))
            pylon.initLife(state.Hp, state.Max);
        else
            pylon.life = state.Hp;
    }

    private static void ApplyPylons(int ownerId, Mob owner, string payload)
    {
        if (owner.life <= 0 || owner.destroyed) return;
        List<PylonState>? incoming = null;
        if (payload.Contains("py:", StringComparison.Ordinal))
        {
            foreach (string token in payload.Split('.'))
            {
                if (!token.StartsWith("py:", StringComparison.Ordinal)) continue;
                if (!PylonState.TryRead(token, out var state) ||
                    state.X >= owner._level.map.wid || state.Y >= owner._level.map.hei) return;
                (incoming ??= new()).Add(state);
            }
        }

        for (int i = Pylons.Count - 1; i >= 0; --i)
        {
            var link = Pylons[i];
            if (link.OwnerId != ownerId) continue;
            var p = link.Crystal;
            int slot = incoming?.FindIndex(s => s.Id == link.Id) ?? -1;
            if (!p.destroyed && slot >= 0 && WorldSync.SameRuntimeObject(owner, link.Owner))
            {
                SetPylonHealth(p, incoming![slot]);
                incoming.RemoveAt(slot);
                continue;
            }
            Pylons.RemoveAt(i);
            if (!p.destroyed) p.kill();
        }
        if (incoming == null) return;
        foreach (var state in incoming)
        {
            var p = new ShieldPylon(owner._level, state.X, state.Y, owner);
            p.init();
            SetPylonHealth(p, state);
            Pylons.Add(new(owner, p, state.Id, ownerId));
        }
    }
}

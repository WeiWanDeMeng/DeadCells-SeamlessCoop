using System.Globalization;
using dc.en.mob.boss.death;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int SickleId = 1 << 28;
    private const string SickleBirth = "@sickle:new:", SickleLeg = "@sickle:fly:", SickleGone = "@sickle:break";
    private const string SickleClear = "@sickle:clear";

    private sealed class Sickles
    {
        public int Last;
        public readonly List<(int Id, DeathSickle Actor)> Live = new();

        public void Add(int id, DeathSickle actor)
        {
            Live.RemoveAll(item => item.Actor.destroyed);
            Live.Add((id, actor));
            Last = id;
        }

        public int Find(DeathSickle needle)
        {
            foreach (var item in Live)
                if (WorldSync.SameRuntimeObject(item.Actor, needle)) return item.Id;
            return 0;
        }
    }

    private static readonly BossStateTable<Death, Sickles> Scythes = new();

    private static void InstallDeathSickles()
    {
        Hook_Death.spawnSickles += (orig, boss) =>
        {
            // The native refill counts local survivors and picks random
            // points inside the camera. One cast may replace just one blade.
            if (GetClientBossReplica(boss) == null) orig(boss);
        };
        Hook_Death.destroySickles += (orig, boss) =>
        {
            // A replica can finish the previous scream just after receiving
            // the next wave. Only clear blades that existed at the source.
            if (!OwnsOutro(boss) && boss.life > 0 && WorldSession is { } net &&
                Scythes.TryGetValue(boss, out var rack) && rack.Last > 0)
            {
                if (!net.IsHost && GetClientBossReplica(boss) != null) return;
                if (net.IsHost && rack.Live.Exists(item => !item.Actor.destroyed))
                    TrySendHostMobAttack(boss, SickleClear, false, rack.Last);
            }
            orig(boss);
        };
        Hook_DeathSickle.init += (orig, blade) =>
        {
            if (WorldSession != null && blade.parent is Death source)
            {
                // A waypoint can be outside either camera. Culling freezes
                // both the approach and the timer for the following leg.
                blade.isAlwaysUpdated = true;
                if (ScriptTarget(source) is { } target) blade.target = target;
            }
            orig(blade);
            if (WorldSession is not { IsHost: true } || blade.destroyed ||
                blade.parent is not Death { destroyed: false, life: > 0 } death) return;
            var rack = Scythes.GetOrCreateValue(death);
            rack.Add(rack.Last + 1, blade);
            SendSicklePoint(death, SickleBirth, rack.Last, GetWorldX(blade), GetWorldY(blade));
        };
        Hook_DeathSickle.fixedUpdate += FlySickle;
        Hook_DeathSickle.onDamage += (orig, blade, attack) =>
        {
            if (!blade.destroyed && blade.parent is Death { destroyed: false, life: > 0 } death &&
                WorldSession is { } net && Scythes.TryGetValue(death, out var rack))
            {
                int id = rack.Find(blade);
                if (id > 0 && net.IsHost) TrySendHostMobAttack(death, SickleGone, false, id);
                else if (id > 0 && attack != null && IsDamageFromLocalPlayer(attack) &&
                         IsInHeroRoom(death) && !IsSyncQuiescedForTransition() &&
                         TryGetCurrentLevelIdentityToken(out int generation) && TryGetMobSyncId(death, out int owner))
                {
                    int room = MobRoom(death._level);
                    if (room >= 0) net.SendPylonHit(new(net.id, generation, room, owner, SickleId | id, ++NextPylonHit, 1));
                }
            }
            orig(blade, attack);
        };
    }

    private static void FlySickle(Hook_DeathSickle.orig_fixedUpdate orig, DeathSickle blade)
    {
        if (blade.parent is not Death boss || blade.move == null || blade.move.hasTarget() ||
            WorldSession is not { } net || !Scythes.TryGetValue(boss, out var rack))
        {
            orig(blade);
            return;
        }
        int id = rack.Find(blade);
        if (id == 0) { orig(blade); return; }
        if (!net.IsHost)
        {
            // No destination yet. Run physics and touch checks, but don't
            // roll a second cooldown or random offset at this waypoint.
            var target = blade.target;
            blade.target = null;
            try { orig(blade); }
            finally { if (!blade.destroyed) blade.target = target; }
            return;
        }
        if (ScriptTarget(boss) is { } next && !WorldSync.SameRuntimeObject(blade.target, next))
            blade.target = next;
        orig(blade);
        if (!blade.destroyed && blade.move?.hasTarget() == true)
            SendSicklePoint(boss, SickleLeg, id, blade.move.tx, blade.move.ty);
    }

    private static void SendSicklePoint(Death boss, string kind, int id, double x, double y)
    {
        int point = SkillCell((int)Math.Round(x * 8), (int)Math.Round(y * 8));
        if (point > 0) TrySendHostMobAttack(boss, kind + id.ToString(CultureInfo.InvariantCulture), false, point);
    }

    private static void ApplySickleHit(PylonHit hit, int generation)
    {
        Death? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(hit.Owner) as Death;
        if (boss is not { destroyed: false, life: > 0, ready: true } || OwnsOutro(boss) ||
            !Scythes.TryGetValue(boss, out var rack)) return;
        foreach (var (id, blade) in rack.Live)
            if (hit.Targets(generation, MobRoom(boss._level), hit.Owner, SickleId | id) && !blade.destroyed)
            {
                // Native onDamage breaks the sickle in one hit, plays the
                // shatter effect and never reads the incoming AttackData.
                blade.onDamage(null!);
                return;
            }
    }

    private static void ReceiveSickle(Death boss, NetNode.MobAttack cue)
    {
        if (boss.life <= 0 || !boss.ready || !IsInHeroRoom(boss) || !DoesLevelMatchCurrentIdentityLocked(boss._level) ||
            boss._level.map is not { } map || cue.Data is not (> 0)) return;
        int raw = cue.Data.Value;
        var rack = Scythes.GetOrCreateValue(boss);
        if (cue.SkillId == SickleClear)
        {
            foreach (var blade in rack.Live)
                if (blade.Id <= raw && !blade.Actor.destroyed) blade.Actor.destroy();
            rack.Live.RemoveAll(item => item.Id <= raw);
            return;
        }
        if (cue.SkillId == SickleGone)
        {
            foreach (var blade in rack.Live)
                if (blade.Id == raw && !blade.Actor.destroyed) { blade.Actor.onDamage(null!); break; }
            return;
        }
        bool birth = cue.SkillId.StartsWith(SickleBirth, StringComparison.Ordinal);
        var key = birth ? SickleBirth : SickleLeg;
        if (!int.TryParse(cue.SkillId.AsSpan(key.Length), out int id) || id is <= 0 or >= SickleId) return;
        double x = (raw >> 16) / 8d, y = (raw & 65535) / 8d;
        if (x >= map.wid * MobFoot.Cell || y >= map.hei * MobFoot.Cell) return;
        if (birth)
        {
            if (id <= rack.Last || (ScriptTarget(boss) ?? WorldSync.me) is not { destroyed: false } target) return;
            var blade = new DeathSickle(boss._level, x, y, boss, target);
            blade.init();
            blade.speedMul = boss.speedMul;
            rack.Add(id, blade);
            return;
        }
        foreach (var item in rack.Live)
            if (item.Id == id && !item.Actor.destroyed && item.Actor.move is { } move)
            {
                bool linear = true;
                move.gotoPixel(x, y, ref linear);
                return;
            }
    }
}

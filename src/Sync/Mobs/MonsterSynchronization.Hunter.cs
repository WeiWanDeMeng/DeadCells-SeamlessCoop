using dc.en;
using dc.en.gr;
using dc.en.inter;
using dc.pr;
using dc.tool;
using ModCore.Utilities;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Native Mob.onDie removes all extractors and returns a grenade to the
    // local hero for affect 60. Only the hunter may own this affect.
    private const int HuntMark = 60;
    private sealed record PendingHunt(HuntPulse Request, Level Level, int X, int Y, int Direction,
        InventItem Grenade, InventItem Extractor, string Blueprint, long Deadline)
    {
        public int Replacement;
    }

    private static readonly Dictionary<int, PendingHunt> PendingHunts = new();
    private static readonly Dictionary<int, int> HuntOwners = new();
    [ThreadStatic] private static Mob? s_throwTarget;
    [ThreadStatic] private static Mob? s_extractTarget;

    private static void ClearHunts()
    {
        PendingHunts.Clear();
        HuntOwners.Clear();
    }

    private static void InstallHunterHooks()
    {
        Hook_Pokebomb.onTrigger += (orig, bomb) =>
        {
            var previous = s_throwTarget;
            s_throwTarget = null;
            try { orig(bomb); }
            finally { s_throwTarget = previous; }
        };
        Hook_Mob.turnIntoPokebombElite += (orig, mob) =>
        {
            if (WorldSession is not { } net || IsLocalEncounter(mob)) return orig(mob);
            if (net.IsHost)
            {
                var elite = orig(mob);
                if (elite != null && !elite.destroyed) MarkHostSummon(elite);
                return elite!;
            }
            // Pokebomb.onTrigger discards this result and immediately calls
            // dropItem. Keep the existing actor until the host replaces it.
            s_throwTarget = mob;
            return mob;
        };
        Hook_Pokebomb.dropItem += (orig, bomb, item) =>
        {
            var mob = s_throwTarget;
            s_throwTarget = null;
            if (mob == null || item.getItemKind()?.ToString() != "Pokecharge" ||
                WorldSession is not { IsHost: false } net) return orig(bomb, item);
            var level = bomb._level;
            var room = MobRoom(level);
            var blueprint = level.game.user.getPokebombBlueprintFor(mob.type, level.game.hero.blueprints)?.ToString();
            if (string.IsNullOrEmpty(blueprint) || room < 0 ||
                !TryGetMobSyncId(mob, out int id) || !TryGetCurrentLevelIdentityToken(out int generation) ||
                PendingHunts.ContainsKey(id)) return orig(bomb, bomb.item);
            var request = new HuntPulse(HuntAction.Throw, net.id, generation, room, id);
            PendingHunts.Add(id, new(request, level, bomb.cx, bomb.cy, bomb.dir, bomb.item,
                item, blueprint, Environment.TickCount64 + 10000));
            net.SendHunt(request);
            return null!; // The throw site ignores the result. Drop once on confirmation.
        };
        dc.pow.Hook_Pokecharge.onDurationEnd += (orig, power) =>
        {
            if (WorldSession is not { IsHost: false } net || !power.ok ||
                power.target is not { destroyed: false } target || IsLocalEncounter(target))
            {
                orig(power);
                return;
            }
            var room = MobRoom(target._level);
            if (!target.hasAffect(HuntMark) || !TryGetMobSyncId(target, out int id) ||
                !TryGetCurrentLevelIdentityToken(out int generation) || room < 0)
            {
                power.ok = false;
                orig(power);
                return;
            }
            var previous = s_extractTarget;
            s_extractTarget = target;
            try { orig(power); }
            finally { s_extractTarget = previous; }
            net.SendHunt(new(HuntAction.Extract, net.id, generation, room, id));
        };
        // Leave blueprint creation, its pickup and extractor consumption to
        // the native power. The host runs the target's actual death once.
        dc.Hook_Entity.kill += (orig, entity) =>
        {
            if (s_extractTarget == null || !WorldSync.SameRuntimeObject(entity, s_extractTarget))
                orig(entity);
        };
    }

    private static Mob? HuntTarget(int id, int room)
    {
        lock (Sync)
        {
            if (!IdToMob.TryGetValue(id, out var actor) || actor.destroyed || actor.onDieDone ||
                actor.life <= 0 || !MappingOwnsSyncIdLocked(actor, id) || MobRoom(actor._level) != room ||
                IsLocalEncounter(actor) || BossSyncHelpers.IsBossMob(actor) || IsBossOwnedTransientPart(actor))
                return null;
            return actor;
        }
    }

    private static void ApplyHuntRequest(NetNode net, HuntPulse pulse)
    {
        var target = HuntTarget(pulse.Target, pulse.Room);
        if (pulse.Action == HuntAction.Extract)
        {
            if (target is { elite: true } && HuntOwners.GetValueOrDefault(pulse.Target) == pulse.Owner &&
                target.maxLife > 0 && target.life <= target.maxLife * 0.4)
            {
                HuntOwners.Remove(pulse.Target);
                target.kill();
            }
            return;
        }
        int replacement = 0;
        if (target is { elite: false } && target.canBeElite() &&
            target._infos is { blueprints.length: > 0 } info && (info.genTags & 4) == 0)
        {
            var elite = target.turnIntoPokebombElite();
            if (elite is { destroyed: false, elite: true })
            {
                elite.removeAllAffects(HuntMark);
                elite.forcedBlueprint = null!;
                if (TryGetMobSyncId(elite, out var id) && id > 0)
                {
                    replacement = id;
                    HuntOwners.Add(id, pulse.Owner);
                }
            }
        }
        net.SendHunt(pulse with { Action = HuntAction.Reply, Replacement = replacement });
    }

    private static void FinishHunt(PendingHunt pending, Mob? elite)
    {
        PendingHunts.Remove(pending.Request.Target);
        if (elite != null)
        {
            elite.forcedBlueprint = pending.Blueprint.AsHaxeString();
            elite.setAffectS(HuntMark, 99999, HaxeProxy.Runtime.Ref<double>.Null, null);
        }
        bool auto = false;
        var drop = new ItemDrop(pending.Level, pending.X, pending.Y,
            elite != null ? pending.Extractor : pending.Grenade, false, ref auto);
        drop.init();
        drop.dx = 0.3 * pending.Direction;
        drop.dy = -0.4;
    }

    private static void ConsumeHunts(NetNode net)
    {
        if (net.TryConsumeHunts(out var pulses))
        {
            try
            {
                if (!TryGetCurrentLevelIdentityToken(out int generation)) return;
                foreach (var pulse in pulses)
                {
                    if (generation != pulse.Generation) continue;
                    if (net.IsHost) ApplyHuntRequest(net, pulse);
                    else if (PendingHunts.TryGetValue(pulse.Target, out var pending) &&
                        pending.Request.Room == pulse.Room && pending.Replacement == 0)
                    {
                        if (pulse.Replacement == 0) FinishHunt(pending, null);
                        else pending.Replacement = pulse.Replacement;
                    }
                }
            }
            finally { NetNode.ReleaseConsumedList(pulses); }
        }
        if (net.IsHost || PendingHunts.Count == 0) return;
        // The reliable reply and the registry can be consumed in either order.
        // A lost race to another throw or a kill returns the original grenade.
        foreach (var pending in PendingHunts.Values)
        {
            int id = pending.Replacement;
            if (id > 0 && HuntTarget(id, pending.Request.Room) is { elite: true } elite)
                FinishHunt(pending, elite);
            else if (Environment.TickCount64 >= pending.Deadline ||
                id > 0 && s_clientMobLifecycle.IsDead(pending.Request.Generation, id))
                FinishHunt(pending, null);
        }
    }
}

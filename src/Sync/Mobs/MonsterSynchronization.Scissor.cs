using dc.en;
using dc.tool.atk;
using dc.tool.weap;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly ScissorCuts HostScissors = new();
    private static int s_nextCut;
    private sealed class Cut
    {
        internal readonly int Swing = s_nextCut = s_nextCut == int.MaxValue ? 1 : s_nextCut + 1;
        internal readonly Dictionary<Mob, int> Lethal = new(ReferenceEqualityComparer.Instance);
        internal AttackData? Attack;
    }

    [ThreadStatic] private static Cut? s_currentCut;
    [ThreadStatic] private static bool s_delayedCut;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Scissor, Cut> ClientCuts = new();

    private static void InstallScissorHooks()
    {
        Hook_Scissor.onExecute += (orig, weapon) =>
        {
            if (WorldSession is not { IsHost: false } ||
                !WorldSync.SameRuntimeObject(weapon.owner, WorldSync.me)) return orig(weapon);
            var previous = s_currentCut;
            var cut = new Cut();
            ClientCuts.AddOrUpdate(weapon, cut);
            s_currentCut = cut;
            try { return orig(weapon); }
            finally
            {
                s_currentCut = previous;
                // Restore predictions before the next game tick. Only the
                // native hit loop may see a not-yet-confirmed death.
                foreach (var (mob, life) in cut.Lethal)
                    if (!mob.destroyed && mob.life == 0 && life > 0) mob.life = life;
                cut.Lethal.Clear();
                cut.Attack = null;
            }
        };
        Hook_Scissor.createAttack += (orig, weapon, critical) =>
        {
            var attack = orig(weapon, critical);
            if (s_currentCut is { } cut) cut.Attack = attack;
            return attack;
        };
        Hook_Scissor.postUpdate += (orig, weapon) =>
        {
            if (WorldSession is not { IsHost: false } || !ClientCuts.TryGetValue(weapon, out var cut))
            {
                orig(weapon);
                return;
            }
            var previous = (s_currentCut, s_delayedCut);
            (s_currentCut, s_delayedCut) = (cut, true);
            try { orig(weapon); }
            finally
            {
                cut.Attack = null;
                (s_currentCut, s_delayedCut) = previous;
            }
        };
        dc.Hook_Entity.kill += (orig, entity) =>
        {
            if (!s_delayedCut || s_currentCut == null || entity is not Mob mob ||
                IsLocalEncounter(mob) || !IsSyncMob(mob) || WorldSession is not { IsHost: false } net)
            {
                orig(entity);
                return;
            }
            // The vanilla delayed slice calls kill directly on ordinary mobs.
            // Send it on the same ordered path as the original impacts.
            if (mob.destroyed || mob.life <= 0 || IsPendingReplicaDeath(mob) ||
                !TryGetCurrentLevelIdentityToken(out var generation)) return;
            int room = MobRoom(mob._level);
            if (room < 0) return;
            TryGetMobSyncId(mob, out int id);
            SendClientHit(net, mob, id, generation, new(0, 1, GetWorldX(mob), GetWorldY(mob),
                BuildMobStateTypeSignature(mob), room, Source: new(0, false, 0, 1, 0, ScissorSwing: -s_currentCut.Swing)));
        };
    }

    private static NetNode.HitSource TrackScissorHit(Mob mob, AttackData attack, bool lethal, NetNode.HitSource source)
    {
        if (s_currentCut is not { } cut || !WorldSync.SameRuntimeObject(cut.Attack, attack)) return source;
        if (!s_delayedCut && lethal) cut.Lethal.TryAdd(mob, 0);
        return source with { ScissorSwing = s_delayedCut ? -cut.Swing : cut.Swing };
    }

    private static void PreviewScissorKill(Mob mob)
    {
        if (s_currentCut is not { } cut || !cut.Lethal.TryGetValue(mob, out var saved) || saved != 0) return;
        cut.Lethal[mob] = mob.life;
        mob.life = 0;
    }

    private static void ReplayScissorHit(PendingMobHitApply hit, Mob mob, int before)
    {
        int swing = hit.Source.ScissorSwing, room = MobRoom(mob._level);
        var now = Environment.TickCount64;
        var info = mob._infos;
        bool boss = hit.IsBoss || BossSyncHelpers.IsBossMob(mob) || IsBossOwnedTransientPart(mob) ||
            info == null || (info.genTags & 4) != 0;
        if (swing < 0)
        {
            if (!HostScissors.CanFinish(hit.SourceUserId, room, -swing, hit.SyncId, now)) return;
            // Scissor's boss/group-4 branch uses a real critical attack.
            if (!boss && info!.group != 4)
            {
                mob.kill();
                return;
            }
        }
        bool canTrigger = swing > 0 && !boss && !mob.isTrashMob();
        TryReplayIncomingSpecialHitReaction(mob, hit.DamageHint, hit.SourceUserId, hit.Perks, hit.Source);
        if (swing <= 0) return;
        bool killed = mob.destroyed || mob.onDieDone || mob.life <= 0;
        if (killed ? canTrigger : mob.life < before)
            HostScissors.Record(hit.SourceUserId, room, swing, hit.SyncId, killed, now);
    }
}

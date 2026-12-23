using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using SeamlessCoop.Mobs.Bosses;
using SeamlessCoop.PortableCore;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly ConditionalWeakTable<Mob, PartyThreat> HostThreats = new();

    private static void RecordPartyDamage(Mob mob, int seat, int before, int after)
    {
        if (after >= before || !CoopParty.IsPlayer(seat)) return;
        // The vulnerable part can disappear on the hit that exposes the eye.
        // Keep the attention earned by that hit on the living encounter.
        var owner = GiantOwner(mob) ?? mob;
        if ((after <= 0 && owner == mob) || owner.destroyed || owner.life <= 0 ||
            !IsMobHostileToPlayers(owner)) return;
        HostThreats.GetOrCreateValue(HostCombatActor(owner)).Hit(seat, before - System.Math.Max(0, after), mob.maxLife, GetCurrentFrame(owner) / 60d);
    }

    private static Giant? GiantOwner(Mob mob) => mob switch
    {
        HandBase hand => hand.giant,
        Eye eye => eye.giant,
        _ => null
    };

    // These actors are not stand-alone bosses for HP, death or victory purposes.
    private static bool IsArenaAttacker(Mob mob) => mob switch
    {
        AmazonBase a => (a.inFirstBossFight || a.inSecondBossFight || a.inThirdBossFight) && !a.endBossFightBool,
        BeholderTtcl t => t.bldr is { ready: true, destroyed: false, life: > 0 },
        _ => BossSyncHelpers.IsBossMob(mob)
    };

    private static void FollowGiantFocus(HandBase hand, Giant giant)
    {
        if (!giant.ready || giant.destroyed || giant.life <= 0 || WorldSync.IsLocalBossIntroCineActive()) return;
        if (!HostThreats.TryGetValue(HostCombatActor(giant), out var focus) || focus.Current == 0) return;
        var current = hand.aTarget;
        if (current != null && !IsKnownPlayerEntity(current) && !current.destroyed && current.life > 0) return;
        if (current != null && !IsInvalidPlayerTargetEntity(current) && ShouldSuppressHostRetarget(hand)) return;
        var target = ResolveHostPlayerCombatEntity(focus.Current);
        if (target == null || !IsPreservablePlayerCombatTargetForMob(hand, target)) return;
        ApplyPartyTarget(hand, target, true);
    }

    // Vanilla fixedUpdate rebuilds its threat list immediately before running the
    // behaviour tree. Reconcile both targets here, after that rebuild. Native
    // attacks and phase transitions still own their animations, movement and timing.
    private static void OnThreatUpdated(Hook_Mob.orig_updateThreat orig, Mob mob)
    {
        orig(mob);
        if (IsHost(LobbySession.NetRef)) TryAssignHostAttackTarget(mob);
    }

    private static void TryAssignHostAttackTarget(Mob mob, bool nextStrike = false)
    {
        var net = LobbySession.NetRef;
        if (net is not { IsHost: true, HasRemote: true } || !IsMobHostileToPlayers(mob) ||
            WorldSync.IsMainLevelTransitionActive || mob.destroyed || mob.life <= 0 || IsLocalEncounter(mob)) return;
        try
        {
            if (mob is Eye || mob is Boss { ready: false } || mob is TimeKeeper { isBeaten: true }) return;
            if (mob is HandBase hand && hand.giant is { } giant)
            {
                FollowGiantFocus(hand, giant);
                return;
            }
            bool inArena = IsArenaAttacker(mob);
            // On the Lighthouse climb the sisters still rotate targets, but
            // must not acquire players through floors before they join the chase.
            bool boss = inArena || mob is AmazonBase;
            if (boss && WorldSync.IsLocalBossIntroCineActive()) return;
            var state = HostThreats.GetOrCreateValue(HostCombatActor(mob));
            var now = GetCurrentFrame(mob) / 60d;
            int prior = state.Current;
            var old = prior > 0 ? ResolveHostPlayerCombatEntity(prior) : null;
            // A living hero can now belong to a different sublevel. Do not
            // reapply that seat from the fast path during a door transition.
            if (old != null && !WorldSync.SameRuntimeObject(old._level, mob._level)) old = null;
            var at = mob.aTarget;
            var nt = mob.nemesisTarget;
            // Leave deployables, scripted objects and other intentional targets alone.
            if (at != null && !IsKnownPlayerEntity(at) && !at.destroyed && at.life > 0) return;
            if (nt != null && !IsKnownPlayerEntity(nt) && !nt.destroyed && nt.life > 0) return;
            bool lost = (prior > 0 && old == null) || IsInvalidPlayerTargetEntity(at) || IsInvalidPlayerTargetEntity(nt);
            if (!lost && now < state.NextCheck)
            {
                if (old != null && (!WorldSync.SameRuntimeObject(at, old) ||
                    (boss && !WorldSync.SameRuntimeObject(nt, old))) && !ShouldSuppressHostRetarget(mob))
                    ApplyPartyTarget(mob, old, boss);
                return;
            }
            if (!lost && !nextStrike && ShouldSuppressHostRetarget(mob)) return;
            state.NextCheck = now + 0.20;
            int native = ResolveHostTargetUserId(at, net.id);
            if (native == 0) native = ResolveHostTargetUserId(nt, net.id);
            // A boss must have been engaged before the whole arena is eligible.
            bool arena = inArena && (mob is Boss or AmazonBase or BeholderTtcl || prior != 0 || native != 0 || lost);
            Span<ThreatCandidate> candidates = stackalloc ThreatCandidate[CoopParty.Capacity];
            int count = 0;
            double mx = GetWorldX(mob), my = GetWorldY(mob);
            for (int id = 1; id <= CoopParty.Capacity; id++)
            {
                var entity = ResolveHostPlayerCombatEntity(id);
                if (entity == null || !IsPreservablePlayerCombatTargetForMob(mob, entity)) continue;
                var dx = GetWorldX(entity) - mx;
                var dy = GetWorldY(entity) - my;
                double distance = System.Math.Sqrt(dx * dx + dy * dy) / PixelsPerCase;
                bool hit = state.Recent(id, now) > 5;
                if (arena)
                {
                    if (distance > 96) continue;
                }
                else if (!(hit && distance < 25) &&
                         !((id == prior || id == native) && IsPlayerCombatTargetStillRelevant(mob, entity)) &&
                         !IsAcquirablePlayerCombatTargetForMob(mob, entity, requireDetectArea: true))
                    continue;
                candidates[count++] = new(id, distance);
            }

            int selected = state.Choose(candidates[..count], boss, now, native);
            if (selected == 0)
            {
                if (prior > 0 && WorldSync.SameRuntimeObject(nt, old)) mob.nemesisTarget = null;
                if (prior > 0 && WorldSync.SameRuntimeObject(at, old)) mob.setAttackTarget(null);
                if (lost) TryClearHostMobInvalidPlayerTargets(mob);
                return;
            }
            var target = ResolveHostPlayerCombatEntity(selected);
            if (target == null) return;
            ApplyPartyTarget(mob, target, boss);
            SendScriptFocus(mob, target, selected, now);
            if (selected == prior) return;
            RefreshHostContactAttackState(mob);
            QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
            if (boss) Log.Information("[MobAI] {Boss} target {Old} -> {New}", mob.GetType().Name, prior, selected);
        }
        catch (System.Exception ex)
        {
            Log.Debug(ex, "[MobAI] skipped target selection during entity change");
        }
    }

    private static void ApplyPartyTarget(Mob mob, Entity target, bool boss)
    {
        // KingSkin is an Entity but not a Hero. Assign the Entity slot directly:
        // setNemesisTarget also inserts a permanent entry in the native threat list.
        if ((boss || target is KingSkin || mob.nemesisTarget != null) &&
            !WorldSync.SameRuntimeObject(mob.nemesisTarget, target))
            mob.nemesisTarget = target;
        if (!WorldSync.SameRuntimeObject(mob.aTarget, target)) mob.setAttackTarget(target);
    }
}

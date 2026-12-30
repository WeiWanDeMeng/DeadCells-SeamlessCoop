using dc.en;
using dc.en.mob.boss;
using dc.en.inter;
using dc.hl.types;
using dc.tool.atk;
using HaxeProxy.Runtime;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    internal const string BeastForeground = "df:1";

    private static bool IsDraculaFinale(dc.pr.Game game) =>
        game.curLevel?.map?.id?.ToString() == "DookuArena" && !game.isBossRush() && !game.isTraining();

    // Use the connection seat of the exact hit that started the native movie.
    // Do not keep a "last attacker" across hits, phases or map changes.
    private static int VampireKillerSeat(DookuBeast boss, AttackData attack)
    {
        var hit = _guestImpact;
        return (hit.Perks & NetNode.ExecutionPerks.VampireKiller) != 0 &&
               CoopParty.IsGuest(hit.AttackerId) && !hit.Source.ExtraDamage &&
               WorldSync.SameRuntimeObject(hit.Target, boss) && WorldSync.SameRuntimeObject(hit.Attack, attack)
            ? hit.AttackerId : 0;
    }

    private static void QueueVampireKillerAchievement(dc.pr.Game game)
    {
        // Vanilla checks sourceWeapon in DookuBeast.tryToPreventDeath, then
        // Credits applies the normal achievement rules. Never replay the weapon.
        var pending = game.endGameAchievements;
        if (pending == null) return;
        for (int i = 0; i < pending.length; i++)
            if (pending.getDyn(i) is dc.achievements.EAchievement.FEAT_VKILLER_KILL_DOOKU) return;
        pending.push(new dc.achievements.EAchievement.FEAT_VKILLER_KILL_DOOKU());
    }

    internal static void AppendBeastState(List<string> parts, DookuBeast beast)
    {
        // A charge and its return to the arena are separate old skills.
        // Confirm the return only after the native flight and immunity end.
        if (beast.ready && !beast.isOnBg && !beast.isGoingBg && !beast.cameraTrackingDisabled &&
            beast.head is { destroyed: false, visible: true } && !beast.hasAffect(5))
            parts.Add(BeastForeground);
    }

    internal static void RestoreBeastForeground(DookuBeast beast)
    {
        if (!beast.ready || !beast.isOnBg || beast.isGoingBg || OwnsOutro(beast) ||
            beast.head is not { destroyed: false } head || beast.sprite?.anim is not { } anim) return;
        // Without phaseAttackEnd, postUpdate overwrites every network position
        // with the local camera anchor. Restore the visual part of that callback
        // only. The full reset would unlock AI and change the player's collision.
        beast.isOnBg = false;
        beast.cameraTrackingDisabled = false;
        anim.blendMode = new dc.h2d.BlendMode.None();
        beast.setDepth(dc.Const.Class.DP_ROOM_MAIN);
        head.setDepth(dc.Const.Class.DP_ROOM_MAIN);
        head.visible = true;
        beast.hasEntityTouchChecks = true;
        beast.removeAllAffects(5);
    }

    // Dooku.startAction and DookuBeast.startAction set these fields outside
    // the skill. Client replays enter the skill directly, without that setup.
    private static string OldSkillAction(string id) =>
        id.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ? id[OldSkillPreparePacketPrefix.Length..] :
        id.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal) ? id[OldSkillChargeCompletePacketPrefix.Length..] : id;

    private static bool UsesDirectPrepare(Mob owner, string id) =>
        owner is Dooku && id == "shadowStep" ||
        owner is DookuBeast && id is "platformStomp" or "platformStompFromBg" or "screenFlight";

    // RandDeck is shuffled independently. Match the original local pattern
    // by dimensions and cells without changing the order of the deck.
    private static int DraculaGridId(ArrayObj? cells, int width, int height)
    {
        if (cells == null || width is <= 0 or > 64 || height is <= 0 or > 32 ||
            cells.length != width * height) return 0;
        int key = (height << 8) | width;
        for (int i = 0; i < cells.length; i++)
        {
            if (cells.getDyn(i) is not bool active) return 0;
            key = unchecked(31 * key + (active ? 1 : 0));
        }
        key &= int.MaxValue;
        return key == 0 ? 1 : key;
    }

    private static bool EncodeDraculaState(Mob owner, string packet, ref int data, ref int dir)
    {
        var id = OldSkillAction(packet);
        if (owner is DookuBeast swarm && id == "batVolley")
        {
            if (!Swarms.TryGetValue(swarm, out var cast) || cast.ChargeSeed < 0) return false;
            data = cast.ChargeSeed + 1;
            return true;
        }
        if (owner is Dooku d && id is "shootGrid" or "magmaBall")
        {
            data = id == "shootGrid"
                ? DraculaGridId(d.shootGrid, d.shootGridWid, d.shootGridHei)
                : DraculaGridId(d.magmaBall, d.magmaBallWid, d.magmaBallHei);
            if (d.lockedDir is -1 or 1) dir = d.lockedDir;
            return data > 0;
        }
        if (!UsesDirectPrepare(owner, id)) return true;
        if (owner is Dooku human)
        {
            if (human.tcx is <= 0 or > 0x7fff || human.tcy is <= 0 or > 0x7fff) return false;
            data = (human.tcy << 15) | human.tcx;
            return true;
        }
        var beast = (DookuBeast)owner;
        var floor = id == "screenFlight" ? Flights.GetOrCreateValue(beast).Selected : beast.targetStpPf;
        if (floor is not { destroyed: false } || floor.get_leftX() is < 0 or > 0x7fff ||
            floor.get_rightX() is <= 0 or > 0x7fff) return false;
        data = (floor.get_rightX() << 15) | floor.get_leftX();
        return true;
    }

    private static bool ApplyDraculaState(Mob owner, string packet, ref int? data)
    {
        var id = OldSkillAction(packet);
        if (owner is DookuBeast swarm && id == "batVolley")
        {
            if (data is not > 0) return false;
            Swarms.GetOrCreateValue(swarm).ChargeSeed = data.Value - 1;
            data = null;
            return true;
        }
        if (owner is Dooku d && id is "shootGrid" or "magmaBall")
        {
            var deck = id == "shootGrid" ? d.shootGridPatterns : d.magmaBallPatterns;
            if (data is not > 0 || deck?.a == null) return false;
            for (int i = 0; i < deck.size; i++)
            {
                if (deck.a.getDyn(i) is not Pattern pattern ||
                    DraculaGridId(pattern.grid, pattern.wid, pattern.hei) != data.Value) continue;
                if (id == "shootGrid")
                    (d.shootGrid, d.shootGridWid, d.shootGridHei) = (pattern.grid, pattern.wid, pattern.hei);
                else
                    (d.magmaBall, d.magmaBallWid, d.magmaBallHei) = (pattern.grid, pattern.wid, pattern.hei);
                data = null;
                return true;
            }
            return false;
        }
        if (!UsesDirectPrepare(owner, id)) return true;
        if (data is not (>= 0x8000 and < 0x40000000)) return false;
        int a = data.Value & 0x7fff, b = data.Value >> 15;
        data = null;
        if (owner is Dooku human)
        {
            if (a == 0 || human._level?.map is not { } map || a >= map.wid || b >= map.hei) return false;
            // A phase change can cancel a volley in the frame it starts.
            // A retried shadowStep can then arrive while that old wind-up
            // still owns the replica. Its vanilla interrupt only cancels
            // the corresponding delayed projectiles, never a player grab.
            if (human.delayer != null && IsInitializedArenaActor(human) &&
                human.getChargingOldSkill() is { destroyed: false } charge &&
                charge.id?.ToString() is { } prior && DraculaDelay(prior) != null)
                charge.interrupt();
            (human.tcx, human.tcy) = (a, b);
            return true;
        }

        // Do not fall back to the nearest platform. A destroyed floor is
        // preferable to replaying a stomp on an unrelated player.
        var beast = (DookuBeast)owner;
        if (b <= a || beast.floatingPlatforms is not { } floors) return false;
        for (int i = 0; i < floors.length; i++)
        {
            if (floors.getDyn(i) is not DookuBreakableFloor { destroyed: false, enabled: true } local ||
                local.get_leftX() != a || local.get_rightX() != b) continue;
            if (id == "screenFlight") Flights.GetOrCreateValue(beast).Selected = local;
            else beast.targetStpPf = local;
            return true;
        }
        return false;
    }
}

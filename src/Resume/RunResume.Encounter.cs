using dc.cine;
using dc.en;
using dc.en.inter;
using dc.en.mob;
using dc.en.mob.boss;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

internal static class EncounterRules
{
    internal static bool ThroneCleared(string? encounter) =>
        encounter is "!roomKingsHand" or "!roomKingsHandAsKing";

    // In these arenas the native onDie unlocks every BossDoor. Reopening
    // them via a normal door message is deliberately forbidden while locked.
    // Exclude training, boss rush, elite seals and rooms with personal gates.
    internal static bool ClearedBossDoors(string level, string entry) => (level, entry) is
        ("Bridge", "!roomBehemoth") or ("TopClockTower", "!roomBerserk") or
        ("BeholderPit", "!roomBeholder") or ("DeathArena", "!roomDeath") or
        ("Giant", "!roomGiant") or ("SwampHeart", "!roomMamaTick") or
        ("GardenerStage", "!roomGardenerBoss");
}

public partial class WorldSync
{
    // Both forms use the same floor and entrance marker. The upper room is
    // empty for several seconds between the two native cinematics. Never
    // commit that gap as a boss victory or send a guest to the empty room.
    internal const string BeastEncounter = "roomDooku:beast";
    internal static bool ChangingDracula(Level? level) =>
        level?.boss is (Dooku { destroyed: true } or Dooku { onDieDone: true } or DookuBeast { ready: false }) &&
            level.map?.id?.ToString() == "DookuArena";

    // A character journal can be newer than the floor-entry image. A boss
    // behind an unused entrance marker is still hidden, has no skills and
    // ignores hits, even if the HP update from the host has already arrived.
    internal static string EncounterAt(Level level)
    {
        if (level.map?.id?.ToString() is not { } name || !BossLevelIds.Contains(name) ||
            level.boss is not Boss boss || level.entities == null) return "";
        bool over = boss.destroyed || boss.onDieDone;
        if (boss is DookuBeast && name == "DookuArena" && !over && boss.ready) return BeastEncounter;
        if (boss is Dooku && name == "DookuArena" && over) return "";
        if (!over && !boss.ready) return "";
        for (int i = 0; i < level.entities.length; i++)
        {
            if (level.entities.getDyn(i) is not HiddenTrigger { used: true } trigger ||
                trigger.genericEventId?.ToString() is not { } id || !BossRoomGenericEventIds.Contains(id)) continue;
            return over ? "!" + id : id;
        }
        return "";
    }

    internal bool JoinEncounter(Game game, string entry)
    {
        var level = game.curLevel;
        var name = level.map.id.ToString();
        if (entry == BeastEncounter && name == "DookuArena") return JoinBeast(game, level);
        bool over = entry.StartsWith('!');
        var id = over ? entry[1..] : entry;
        if (!BossLevelIds.Contains(name) || !BossRoomGenericEventIds.Contains(id) ||
            level.entities == null) return true;
        var personal = IsPersonalIntro(name, id);
        HiddenTrigger? marker = null;
        if (personal) marker = LocalIntroMarker(level, game.hero);
        else
            for (int i = 0; i < level.entities.length; i++)
                if (level.entities.getDyn(i) is HiddenTrigger t && t.genericEventId?.ToString() == id)
                {
                    marker = t;
                    break;
                }

        // The marker in the local level is required. Never construct arbitrary
        // cinematics from the wire or re-enter the fight after a victory.
        if (marker == null || marker.destroyed || !over && marker.used) return true;
        if (over || level.boss is Boss { ready: true })
        {
            marker.used = true;
            if (name == "Throne")
            {
                MarkBossRoomHiddenTriggersUsed(level, "roomKingsHand");
                MarkBossRoomHiddenTriggersUsed(level, "roomKingsHandAsKing");
            }
            // A guest catching up from a different biome has just generated
            // a new, unbound boss. There is no previous network id to prune.
            // Never call kill/onDie or repeat the boss's rewards and outro.
            if (over)
            {
                MarkBossCineCompleted(name);
                if (name == "Throne" && EncounterRules.ThroneCleared(entry)) SecureClearedThrone(level, marker);
                if (EncounterRules.ClearedBossDoors(name, entry))
                {
                    MarkBossRoomHiddenTriggersUsed(level, id);
                    var doors = EntityBucket(level, dc.en.inter.door.BossDoor.Class.__eclids);
                    if (doors != null)
                        for (int i = doors.length - 1; i >= 0; i--)
                            if (doors.getDyn(i) is dc.en.inter.door.BossDoor { destroyed: false } door)
                                NativeCheckpoint.RestoreDoor(door, false, false);
                }
                MobSync.RemoveCompletedEncounter(level);
            }
            return true;
        }

        if (GameHasAnyCinematic(game)) return false;
        if (personal) return JoinPersonalIntro(name);
        RunWithSuppressedBossCineSend(() => marker.trigger(game.hero));
        return marker.used || IsBossIntroCinematic(game.curCine);
    }

    // The native secureEnvironment also kills the whole wave. The host has
    // settled those enemies already. Rebuild only the safe walkway, bypass
    // the force fields and discard expired explosives without detonating.
    private static void SecureClearedThrone(Level level, HiddenTrigger marker)
    {
        if (level.entities is not { } actors || level.game?.hero is not { } hero ||
            level.map.getRoomAt(marker.cx, marker.cy) is not { } room) return;
        var floor = marker.cy;
        bool insidePit = false;
        for (int i = actors.length - 1; i >= 0; --i)
        {
            if (actors.getDyn(i) is not dc.Entity { destroyed: false } actor ||
                actor is not (dc.en.ltrap.TriggeredPF or dc.en.ltrap.TriggeredSpikes or ForceField or
                    KingsHandBomb or dc.en.gr.EnemyGrenade or dc.en.gr.BossGrenade or dc.en.gr.EnemyGrenadeSub) ||
                !SameRuntimeObject(room, level.map.getRoomAt(actor.cx, actor.cy))) continue;
            switch (actor)
            {
                case ForceField field:
                    if (field.closed) field.open();
                    break;
                case dc.en.ltrap.TriggeredPF tile:
                    if (tile.cy < floor)
                    {
                        if (!tile.isOpen) tile.open();
                    }
                    else
                    {
                        if (tile.isOpen) tile.close();
                        if (hero.cx == tile.cx && hero.cy >= tile.cy) insidePit = true;
                    }
                    break;
                case dc.en.ltrap.TriggeredSpikes spikes:
                    spikes.goIn(false);
                    break;
                default:
                    actor.destroy();
                    break;
            }
        }
        if (insidePit && SameRuntimeObject(hero._level, level))
        {
            hero.cancelVelocities();
            hero.setPosCase(marker.cx, floor, .5, 1);
            level.viewport?.track(hero, true);
        }
    }

    // Use the game's instant phase transition only on the arriving guest.
    // Replaying Dooku.onDie would issue loot and schedule a second transition.
    private bool JoinBeast(Game game, Level level)
    {
        if (level.boss is DookuBeast { destroyed: false }) return true;
        if (!RunResume.WaitingForWorld || game.isBossRush() || game.isTraining() ||
            GameHasAnyCinematic(game) || level.boss is not Dooku { destroyed: false, onDieDone: false } ||
            level.entities is not { } entities || BeastArrival(level) == null ||
            game.hero is not { destroyed: false } hero || !SameRuntimeObject(hero._level, level) ||
            LocalIntroMarker(level, hero) is not { } marker) return false;
        DookuManager? manager = null;
        for (int i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is DookuManager { destroyed: false, phase: 0 } m && SameRuntimeObject(m.hero, hero))
            {
                manager = m;
                break;
            }
        if (manager == null) return false;
        marker.used = true;
        MarkBossCineCompleted("DookuArena");
        MobSync.RemoveCompletedEncounter(level);
        bool instant = true;
        RunWithSuppressedBossCineSend(() => _ = new FakeKillDooku(hero, manager, ref instant));
        return level.boss is DookuBeast;
    }

    private static (int X, int Top, int Bottom)? BeastArrival(Level level)
    {
        if (level.map?.rooms is not { } rooms) return null;
        for (int i = 0; i < rooms.length; i++)
        {
            if (rooms.getDyn(i) is not dc.level.Room room || room.name?.ToString() != "boss2") continue;
            bool required = false;
            var spot = "CustomSpot".AsHaxeString();
            if (room.getMarker(spot, "dookuBeastSpawn".AsHaxeString(), Ref<bool>.From(ref required)) == null ||
                room.getMarker(spot, "heroSpawnSpot".AsHaxeString(), Ref<bool>.From(ref required)) is not { } spawn ||
                (uint)spawn.cx >= room.wid || (uint)spawn.cy >= room.hei) return null;
            return (room.x + spawn.cx, room.y + spawn.cy, room.y + room.hei);
        }
        return null;
    }
}

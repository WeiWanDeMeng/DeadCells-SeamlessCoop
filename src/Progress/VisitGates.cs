using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.exit;
using dc.en.inter.npc;
using dc.level;
using dc.pr;
using Serilog;

namespace SeamlessCoop;

// The host sends the room layout, but these entities consult the local save again
// during construction. Match the native open state without simulating a quest,
// spending a key, writing an NPC stage or firing an achievement.
internal static class VisitGates
{
    // Build 23762174 uses the entity index in richterProgressCheck, not the
    // proxy class ID. Use the same bucket on the frequent interaction check.
    private const int RichterEntityClassId = 40569;

    internal static void Install()
    {
        NpcEncounters.Install();
        Hook_HiddenTrigger.trigger += (orig, trigger, entity) =>
        {
            // These triggers can write permanent progression or start a quest
            // whose puzzle was omitted by the host's level graph.
            var gate = TriggerGate(trigger.genericEventId?.ToString(), trigger._level?.map?.id?.ToString());
            if (gate == WorldGate.Cliff && LobbySession.NetRef is { IsAlive: true, HasRemote: true })
            {
                // Borrowing access must not consume this player's own puzzle.
                if (trigger._level is { } level && CliffPassage.CanSolve(level, entity)) orig(trigger, entity);
                return;
            }
            if (!SharedProgress.Borrows(gate)) orig(trigger, entity);
        };

        Hook_MonsterDoor.initGfx += (orig, door) =>
        {
            if (door._level?.map?.id?.ToString() == "PrisonStart" && SharedProgress.Borrows(WorldGate.GiantDoor))
                door.isBroken = true;
            orig(door);
        };

        Hook_CemeteryGraveCave.canBeActivated += (orig, grave, hero) =>
            !BorrowedGrave(grave) && orig(grave, hero);
        Hook_CemeteryGraveCave.onFocus += (orig, grave) =>
        {
            if (!BorrowedGrave(grave)) orig(grave);
        };
        Hook_TriggeredDoor.onDistantTrigger += (orig, door, source, actor) =>
        {
            // The grave consumes the key before its cinematic toggles the door.
            // A concurrent shared unlock may have already opened it.
            if (source is CemeteryGraveCave && !door._closed && LobbySession.NetRef?.HasRemote == true &&
                DoorGate(door) == WorldGate.Cavern) return;
            orig(door, source, actor);
        };

        Hook_RockDoorWithCultistStatues.postUpdate += (orig, door) =>
        {
            // postUpdate would start a close tween on the very first frame.
            bool open = door.isFirstUpdate && door._level?.map?.id?.ToString() == "Tumulus" &&
                CliffPassage.CanOpenQuietly(door);
            if (open) door.isFirstUpdate = false;
            orig(door);
            if (open) door.openWithoutCine();
        };

        Hook_ExitToRichterCastle.richterProgressCheck += (orig, exit) =>
        {
            if (orig(exit)) return true;
            var level = exit._level;
            if (level?.map?.id?.ToString() is not ("DookuCastle" or "DookuCastleHard") ||
                !SharedProgress.Borrows(WorldGate.Richter)) return false;
            // The native predicate also requires the captive to be absent.
            // get_active still enforces death and completion for this run.
            if (level.entitiesByClass?.get(RichterEntityClassId) is dc.hl.types.ArrayObj captives)
                return captives.length == 0;
            if (level.entities is not { } entities) return false;
            for (int i = 0; i < entities.length; i++)
                if (entities.getDyn(i) is RichterNpc { destroyed: false }) return false;
            return true;
        };

        Hook_Level.spawnEntitiesFromMarkers += (orig, level, room, rng, entities) =>
        {
            var result = orig(level, room, rng, entities);
            if (level.map?.id?.ToString() == "T_Castle" && SharedProgress.Borrows(WorldGate.FisherTeleport))
                EnsureDockTeleporters(level, room);
            return result;
        };
    }

    private static bool BorrowedGrave(CemeteryGraveCave grave) =>
        grave._level?.map?.id?.ToString() == "Cemetery" && SharedProgress.Borrows(WorldGate.Cavern);

    internal static WorldGate TriggerGate(string? id, string? map) => (id, map) switch
    {
        ("purpleBridge", "PurpleGarden") => WorldGate.GardenBridge,
        (CliffPassage.Trigger, "Tumulus") => WorldGate.Cliff,
        ("unlockShipwreck" or "tentacleDLC3Cine", "T_Castle") => WorldGate.Shipwreck,
        _ => WorldGate.None
    };

    // Match the two native constructors. Generic key doors and scripted seals
    // on these same maps continue to use their own collision and lock logic.
    internal static WorldGate DoorGate(Door door) => door switch
    {
        TriggeredDoor when door._level?.map is { } map && map.id?.ToString() == "Cemetery" &&
            map.getRoomAt(door.cx, door.cy)?.rTemplate?.ToString() == "CemCavernExit" => WorldGate.Cavern,
        LockedDoor locked when locked.unlockId?.ToString() == "ShipwreckKey" &&
            door._level?.map?.id?.ToString() == "T_Castle" => WorldGate.Shipwreck,
        _ => WorldGate.None
    };

    internal static void OpenDoor(Door door)
    {
        if (!door._closed || door.broken) return;
        // set_closed applies collision cells and targetability. Match initGfx's
        // open ratio too if the snapshot arrived after sprites were built.
        door.set_closed(false);
        door.openFactor = door.fxOpenFactor = 0.75;
    }

    // A delayed access message or a genuine new shared unlock can arrive after
    // the native constructor. The dock teleporters live in a separate sublevel,
    // as does the other side of the prison door.
    internal static bool OpenExisting(dc.User user, WorldGate gates)
    {
        if (gates == WorldGate.None) return true;
        if (WorldSync.IsMainLevelTransitionActive) return false;
        var game = Game.Class.ME;
        if (game?.curLevel is not { } level || !WorldSync.SameRuntimeObject(game.user, user) ||
            level.map?.id == null || level.entities == null) return false;
        string map = level.map.id.ToString();
        if (map == "PurpleGarden" && (gates & WorldGate.GardenBridge) != 0)
            GardenBridge.OpenExisting(user);
        OpenInLevel(level, map, gates);
        if (game.subLevels is { } levels)
            for (int i = 0; i < levels.length; i++)
                if (levels.getDyn(i) is Level other && !WorldSync.SameRuntimeObject(other, level) &&
                    other.map?.id?.ToString() == map && other.entities != null)
                    OpenInLevel(other, map, gates);
        return true;
    }

    private static void OpenInLevel(Level level, string map, WorldGate gates)
    {
        if (map == "T_Castle" && (gates & WorldGate.FisherTeleport) != 0 && level.map.rooms is { } rooms)
            for (int i = 0; i < rooms.length; i++)
                if (rooms.getDyn(i) is Room room) EnsureDockTeleporters(level, room);
        var relevant = map switch
        {
            "PrisonStart" => WorldGate.GiantDoor,
            "Cemetery" => WorldGate.Cavern,
            "T_Castle" => WorldGate.Shipwreck,
            "Tumulus" => WorldGate.Cliff,
            _ => WorldGate.None
        };
        if ((gates & relevant) == 0) return;
        var entities = level.entities;
        for (int i = 0, n = entities.length; i < n; i++)
        {
            switch (entities.getDyn(i))
            {
                case MonsterDoor { destroyed: false, isBroken: false } giant when
                    map == "PrisonStart" && (gates & WorldGate.GiantDoor) != 0:
                    giant.isBroken = true;
                    if (giant.doorBack != null && giant.circle != null && giant.shadow != null)
                        giant.updateDoorSkin();
                    break;
                case Door { destroyed: false } door when (gates & DoorGate(door)) != 0:
                    OpenDoor(door);
                    break;
                case RockDoorWithCultistStatues { destroyed: false, isFirstUpdate: false, locked: true } rock
                    when map == "Tumulus" && (gates & WorldGate.Cliff) != 0 && CliffPassage.CanOpenQuietly(rock):
                    rock.openWithoutCine();
                    break;
            }
        }
    }

    // In T_Castle the native marker loop skips RedTeleporter when Fisherfish
    // is below stage 3. Recreate only missing markers at the exact native cell.
    private static void EnsureDockTeleporters(Level level, Room room)
    {
        var markers = room.markers;
        if (markers == null) return;
        for (int i = 0; i < markers.length; i++)
        {
            if (markers.getDyn(i) is not Marker marker || marker.kind?.ToString() != "RedTeleporter") continue;
            int x = room.x + marker.cx + (marker.width >> 1);
            int y = room.y + marker.cy + marker.height - 1;
            if (HasTeleporter(level, x, y)) continue;
            new RedTeleporter(level, x, y).init();
            Log.Information("[Seamless] Restored dock teleporter for this visit at {X},{Y}", x, y);
        }
    }

    private static bool HasTeleporter(Level level, int x, int y)
    {
        var items = level.entities;
        for (int i = 0; i < items.length; i++)
            if (items.getDyn(i) is RedTeleporter { destroyed: false } tele && tele.cx == x && tele.cy == y)
                return true;
        return false;
    }
}

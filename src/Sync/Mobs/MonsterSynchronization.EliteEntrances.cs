using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal readonly record struct EliteEntrance(int Left, int Right, int Top, int Bottom)
{
    // Fields occupy one tile. Allow half a tile for the player's body on
    // either approach before putting the collision back behind them.
    internal bool Inside(double x, int y) =>
        x >= Left + 1.5 && x <= Right - 0.5 && y >= Top && y < Bottom;

    internal int GuardCell(int x) => Math.Clamp(x, Left + 1, Right - 1);

    internal bool OutsideHeight(int y) => y < Top || y >= Bottom;

    // Use the authored spawn, never the mob's position when the player arrives.
    internal static bool GuardSpawn(int x, int y, int left, int top, int width, int height) =>
        x >= left && x < left + width && y >= top && y < top + height;

    internal static bool IsScriptedSeal(string? template, string? marker)
    {
        // A layout variant and a mirror retain the same trigger and marker ids.
        const string variant = " (LF)";
        if (template?.EndsWith(variant, StringComparison.Ordinal) == true)
            template = template[..^variant.Length];
        const string mirrored = " <=>";
        if (template?.EndsWith(mirrored, StringComparison.Ordinal) == true)
            template = template[..^mirrored.Length];
        // Level.spawnEntitiesFromMarkers strips the "open" prefix before
        // constructing a TriggeredDoor. A bare "open" becomes an empty id.
        return marker switch
        {
            "" => template is "OssBoss" or "CryptBoss" or "RoofMiniBoss",
            "elite" => template == "RoofMiniBoss",
            _ => false
        };
    }
}

public partial class MobsSynchronization
{
    private readonly record struct CastleGuard(Mob Actor, int X, int Y)
    {
        internal bool Alive => !Actor.destroyed && !Actor.onDieDone && Actor.life > 0;
    }

    private sealed class CastleFight(Level level, int x, int y)
    {
        internal readonly Level Level = level;
        internal readonly (int X, int Y) Origin = (x, y);
        internal readonly List<CastleGuard> Guards = new(2);
        internal CastleEntrance? Gate;
        internal WorldSpawnPulse? Pending;
        internal bool Cleared;
        internal bool RestoredRoster;

        internal bool HasLivingGuard => Guards.Exists(static guard => guard.Alive);

        internal bool Owns(Mob actor)
        {
            foreach (var guard in Guards)
                if (WorldSync.SameRuntimeObject(guard.Actor, actor)) return true;
            return false;
        }
    }

    private sealed record CastleEntrance(HiddenTrigger Trigger, List<ForceField> Fields,
        EliteEntrance Bounds, WorldSpawnPulse Start)
    {
        internal bool Sealed;
        internal long CheckAfter = Environment.TickCount64 + 2000;
    }
    // Level.attachMob and Game.subLevels can wrap the same native layer in
    // different proxies. Retain the layer until onDispose and match both
    // approaches by room origin, independently of trigger direction.
    private static readonly List<CastleFight> CastleRooms = new(3);
    [ThreadStatic] private static List<ForceField>? s_castleSeals;

    private static CastleFight FightAt(Level level, dc.level.Room room)
    {
        foreach (var fight in CastleRooms)
            if (fight.Origin == (room.x, room.y) && WorldSync.SameRuntimeObject(fight.Level, level)) return fight;
        var created = new CastleFight(level, room.x, room.y);
        CastleRooms.Add(created);
        return created;
    }

    private static void RememberCastleGuard(Level level, dc.level.Mob spawn, Mob actor)
    {
        if (spawn is not { elite: true, boss: false, inShrine: false, inEgg: false } ||
            level.map?.id?.ToString() != "Castle" ||
            level.map.getRoomAt(spawn.cx, spawn.cy) is not { } room) return;
        bool required = false;
        var spot = room.getMarker("CustomSpot".AsHaxeString(), CastleRoomEvent.AsHaxeString(), Ref<bool>.From(ref required));
        if (spot == null || !EliteEntrance.GuardSpawn(spawn.cx, spawn.cy,
            room.x + spot.cx, room.y + spot.cy, spot.width, spot.height)) return;

        // This includes both assassins even though just one carries the key.
        // A later malaise promotion isn't part of the map's original roster.
        for (int i = 0; i < room.mobs.length; ++i)
            if (room.mobs.getDyn(i) is dc.level.Mob descriptor && WorldSync.SameRuntimeObject(spawn, descriptor))
            {
                var fight = FightAt(level, room);
                if (!fight.Owns(actor)) fight.Guards.Add(new(actor, spawn.cx, spawn.cy));
                break;
            }
    }

    // These single-entry arenas can have a drop and spikes below the door.
    // Return an escaped guardian to its own safe start, not to the threshold.
    private sealed record ScriptedGuard(int X, int Y, int DoorX, int DoorY)
    {
        internal static readonly ScriptedGuard None = new(0, 0, 0, 0);
        internal static ScriptedGuard Find(Mob mob)
        {
            var level = mob._level;
            var room = level.map.getRoomAt(mob.cx, mob.cy);
            if (room == null || !EliteEntrance.IsScriptedSeal(room.tplName?.ToString(), "")) return None;
            for (int i = 0; i < level.entities.length; i++)
                if (level.entities.getDyn(i) is TriggeredDoor { destroyed: false } door &&
                    door.cx != mob.cx && door.markerCustomId?.ToString() == "" &&
                    WorldSync.SameRuntimeObject(level.map.getRoomAt(door.cx, door.cy), room))
                    return new(mob.cx, mob.cy, door.cx, door.cy);
            return None;
        }
    }

    private static readonly ConditionalWeakTable<Mob, ScriptedGuard> ScriptedGuards = new();

    private static void InstallEliteEntrances()
    {
        Hook_Game.loadMainLevel += (orig, game, transition, destination, flag, linkId) =>
        {
            // Clear before native placement. The registry resets again after
            // placement, when we still need the tags for the first snapshot.
            RoamingElites.Clear();
            orig(game, transition, destination, flag, linkId);
        };
        Hook_Level.attachMob += (orig, level, spawn) =>
        {
            var actor = orig(level, spawn);
            if (actor != null && WorldSession is { } net)
            {
                RememberCastleGuard(level, spawn, actor);
                if (!net.IsHost) RememberRoamingElite(level, spawn, actor);
            }
            return actor!;
        };
        Hook_ForceField.close += (orig, field, sound) =>
        {
            // Only the synchronous castleEliteRoom script is in scope.
            // Boss cinematics and every other force field retain native timing.
            if (s_castleSeals is { } seals) seals.Add(field);
            else orig(field, sound);
        };
        Hook_HiddenTrigger.castleEliteForceFieldCheck += (orig, trigger) =>
        {
            // The native check counts every enemy in the rectangle, including
            // unrelated pursuers, and stops running on a suspended host layer.
            if (WorldSession != null)
                foreach (var fight in CastleRooms)
                    if (WorldSync.SameRuntimeObject(fight.Gate?.Trigger, trigger)) return;
            orig(trigger);
        };
    }

    private static void TriggerCastleArena(HiddenTrigger trigger, NetNode net, WorldSpawnPulse start, Action fire)
    {
        var previous = s_castleSeals;
        var fields = s_castleSeals = new(2);
        try { fire(); }
        finally { s_castleSeals = previous; }
        BindCastleArena(trigger, net, start, fields);
    }

    private static void BindCastleArena(HiddenTrigger trigger, NetNode net, WorldSpawnPulse start, List<ForceField> fields)
    {
        // Both approaches share one trigger and one encounter. Capture the
        // authored boundaries before an elite pursues a player or teleports.
        var level = trigger._level;
        if (fields.Count != 2 || Math.Abs(fields[0].cx - fields[1].cx) < 3 ||
            trigger.spotCastleEliteRoom is not { } spot ||
            level?.map?.getRoomAt(trigger.cx, trigger.cy) is not { } room)
        {
            CloseCastleFields(fields);
            return;
        }
        int top = room.y + spot.cy;
        var bounds = new EliteEntrance(Math.Min(fields[0].cx, fields[1].cx),
            Math.Max(fields[0].cx, fields[1].cx), top, top + spot.height);
        var fight = FightAt(level, room);
        // A checkpoint may restore existing entities without calling attachMob.
        if (net.IsHost && !fight.Cleared && !fight.RestoredRoster && fight.Guards.Count == 0)
            for (int i = 0; i < level.entities.length; i++)
                if (level.entities.getDyn(i) is Mob { elite: true, destroyed: false, life: > 0 } guard &&
                    EliteEntrance.GuardSpawn(guard.cx, guard.cy, room.x + spot.cx, top, spot.width, spot.height) &&
                    IsMobHostileToPlayers(guard)) fight.Guards.Add(new(guard, bounds.GuardCell(guard.cx), fields[0].cy));
        fight.Gate = new(trigger, fields, bounds, start);
        UpdateCastleEntrance(net, fight);
    }

    // A guard can move onto another floor and stop receiving native updates.
    // Check the encounter from the host's frame, not only the mob's update.
    private static void KeepCastleGuardsInside(CastleFight fight, CastleEntrance gate)
    {
        foreach (var slot in fight.Guards)
        {
            var guard = slot.Actor;
            if (!slot.Alive || !guard.initDone || !WorldSync.SameRuntimeObject(guard._level, fight.Level)) continue;
            var x = gate.Bounds.GuardCell(guard.cx);
            int y;
            if (x != guard.cx)
            {
                // The walkway outside can be a tile lower than the arena floor.
                var near = guard.cx < x ? gate.Bounds.Left : gate.Bounds.Right;
                y = (gate.Fields[0].cx == near ? gate.Fields[0] : gate.Fields[1]).cy;
            }
            else if (gate.Bounds.OutsideHeight(guard.cy))
            {
                x = gate.Bounds.GuardCell(slot.X);
                y = slot.Y;
            }
            else continue;
            guard.cancelVelocities();
            guard.setPosCase(x, y, .5, .95);
            ForceEnemyState(guard);
        }
    }

    private static void KeepEliteGuardInside(Mob guard)
    {
        if (guard.destroyed || guard.life <= 0 || guard._level == null || WorldSession == null) return;
        var seal = ScriptedGuards.GetValue(guard, ScriptedGuard.Find);
        if (seal == ScriptedGuard.None || guard.cy > seal.DoorY ||
            (seal.X < seal.DoorX ? guard.cx < seal.DoorX : guard.cx > seal.DoorX)) return;
        guard.cancelVelocities();
        guard.setPosCase(seal.X, seal.Y, .5, .95);
    }

    private static void UpdateCastleEntrances(NetNode net)
    {
        // Evaluate all active rooms even while the host is on the main floor.
        for (int i = CastleRooms.Count - 1; i >= 0; i--)
        {
            var fight = CastleRooms[i];
            if (fight.Gate != null) UpdateCastleEntrance(net, fight);
            if (!net.IsHost && fight.Pending is { } start && WorldSync.me?._level is { } here &&
                WorldSync.SameRuntimeObject(fight.Level, here) && here.game?.hasCinematic() == false)
            {
                fight.Pending = null;
                if (TryGetCurrentLevelIdentityToken(out var generation) && start.Generation == generation)
                    ActivateWorldEvent(net, here, start);
            }
        }
    }

    private static void UpdateCastleEntrance(NetNode net, CastleFight fight)
    {
        if (fight.Gate is not { } gate) return;
        if (!fight.Cleared && net.IsHost)
        {
            if (fight.HasLivingGuard) KeepCastleGuardsInside(fight, gate);
            else if (!HasPendingCastleStatue(fight.Level, gate))
            {
                fight.Cleared = true;
                net.SendWorldSpawn(gate.Start with { Cell = gate.Start.Cell with { Kind = WorldSpawnKind.CastleCleared } });
            }
        }
        if (fight.Cleared)
        {
            foreach (var field in gate.Fields)
                if (!field.destroyed && field.closed) field.open();
            if (!gate.Trigger.destroyed) gate.Trigger.spotCastleEliteRoom = null!;
            fight.Gate = null;
            return;
        }
        if (!net.IsHost && Environment.TickCount64 >= gate.CheckAfter && !fight.HasLivingGuard)
        {
            // Re-query the original trigger if a room change discarded the acknowledgement.
            gate.CheckAfter = Environment.TickCount64 + 2000;
            net.SendWorldSpawn(gate.Start);
        }
        if (!gate.Sealed && !KingWeaponSupport.IsInKingContext && WorldSync.me is { destroyed: false, life: > 0 } hero &&
            WorldSync.SameRuntimeObject(hero._level, fight.Level) && !WorldSync.IsLocalPlayerDowned() &&
            gate.Bounds.Inside(hero.cx + hero.xr, hero.cy))
        {
            gate.Sealed = true;
            CloseCastleFields(gate.Fields);
        }
    }

    private static bool HasPendingCastleStatue(Level level, CastleEntrance gate)
    {
        // MobStatue.release attaches the elite in the last cinematic callback.
        for (int i = 0; i < level.entities.length; ++i)
            if (level.entities.getDyn(i) is MobStatue { destroyed: false, lMob: { elite: true } } stone &&
                stone.cx >= gate.Bounds.Left && stone.cx <= gate.Bounds.Right &&
                stone.cy >= gate.Bounds.Top && stone.cy < gate.Bounds.Bottom) return true;
        return false;
    }

    private static void CloseCastleFields(List<ForceField> fields)
    {
        foreach (var field in fields)
            if (!field.destroyed && !field.closed) field.close(null!);
    }
}

using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal readonly record struct EliteEntrance(int Left, int Right, int Top, int Bottom)
{
    // Fields occupy one tile. Allow half a tile for the player's body on
    // either approach before putting the collision back behind them.
    internal bool Inside(double x, int y) =>
        x >= Left + 1.5 && x <= Right - 0.5 && y >= Top && y < Bottom;

    internal int GuardCell(int x) => Math.Clamp(x, Left + 1, Right - 1);

    internal static bool IsScriptedSeal(string? template, string? marker)
    {
        // Mirrored rooms retain the same trigger and marker ids.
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
    private sealed record CastleEntrance(HiddenTrigger Trigger, List<ForceField> Fields, EliteEntrance Bounds)
    {
        internal readonly List<Mob> Guards = new(2);
        internal bool Sealed;
    }
    private static readonly ConditionalWeakTable<Level, List<CastleEntrance>> CastleEntrances = new();
    [ThreadStatic] private static List<ForceField>? s_castleSeals;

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
        Hook_ForceField.close += (orig, field, sound) =>
        {
            // Only the synchronous castleEliteRoom script is in scope.
            // Boss cinematics and every other force field retain native timing.
            if (s_castleSeals is { } seals) seals.Add(field);
            else orig(field, sound);
        };
        Hook_HiddenTrigger.castleEliteForceFieldCheck += (orig, trigger) =>
        {
            // Vanilla opens both fields as soon as its rectangle is empty.
            // A dash or a late position snapshot is not a guardian death.
            if (WorldSession != null && CastleEntrances.TryGetValue(trigger._level, out var entries))
            {
                foreach (var gate in entries)
                    if (WorldSync.SameRuntimeObject(gate.Trigger, trigger))
                        foreach (var guard in gate.Guards)
                            if (!guard.destroyed && guard.life > 0 && !guard.onDieDone &&
                                IsMobHostileToPlayers(guard)) return;
            }
            orig(trigger);
        };
    }

    private static void TriggerCastleArena(HiddenTrigger trigger, Action fire)
    {
        var previous = s_castleSeals;
        var fields = s_castleSeals = new(2);
        try { fire(); }
        finally { s_castleSeals = previous; }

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
        var gate = new CastleEntrance(trigger, fields, bounds);
        // Castle guards can already exist before the trigger, without a
        // statue spawn event. Record their identities while still in the room.
        for (int i = 0; i < level.entities.length; i++)
            if (level.entities.getDyn(i) is Mob { elite: true, destroyed: false, life: > 0 } guard &&
                WorldSync.SameRuntimeObject(level.map.getRoomAt(guard.cx, guard.cy), room))
                gate.Guards.Add(guard);
        CastleEntrances.GetOrCreateValue(level).Add(gate);
        UpdateCastleEntrances(level);
    }

    // The host's field may still be open for its own hero, including while
    // simulating a guest's room. Keep the fight reachable from the inside.
    private static void KeepEliteGuardInside(Mob guard)
    {
        if (guard.destroyed || guard.life <= 0 || guard._level is not { } level || WorldSession == null) return;
        if (!CastleEntrances.TryGetValue(level, out var gates))
        {
            var seal = ScriptedGuards.GetValue(guard, ScriptedGuard.Find);
            if (seal == ScriptedGuard.None || guard.cy > seal.DoorY ||
                (seal.X < seal.DoorX ? guard.cx < seal.DoorX : guard.cx > seal.DoorX)) return;
            guard.cancelVelocities();
            guard.setPosCase(seal.X, seal.Y, .5, .95);
            return;
        }
        foreach (var gate in gates)
        {
            int x = gate.Bounds.GuardCell(guard.cx);
            if (guard.cx == x || !gate.Guards.Contains(guard) || gate.Trigger.destroyed ||
                gate.Trigger.spotCastleEliteRoom == null) continue;
            // The walkway outside can be a tile lower than the arena floor.
            // Reuse the foot of the near field instead of the exterior Y.
            var near = guard.cx < x ? gate.Bounds.Left : gate.Bounds.Right;
            var field = gate.Fields[0].cx == near ? gate.Fields[0] : gate.Fields[1];
            guard.cancelVelocities();
            guard.setPosCase(x, field.cy, .5, .95);
            return;
        }
    }

    private static void UpdateCastleEntrances(Level level)
    {
        if (!CastleEntrances.TryGetValue(level, out var entries)) return;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var gate = entries[i];
            // The native check clears the marker after opening both fields.
            // A player arriving after the kill must never arm the seal again.
            if (gate.Trigger.destroyed || gate.Trigger.spotCastleEliteRoom == null)
                entries.RemoveAt(i);
            else if (!gate.Sealed && !KingWeaponSupport.IsInKingContext && WorldSync.me is { destroyed: false, life: > 0 } hero &&
                     WorldSync.SameRuntimeObject(hero._level, level) && !WorldSync.IsLocalPlayerDowned() &&
                     gate.Bounds.Inside(hero.cx + hero.xr, hero.cy))
            {
                gate.Sealed = true;
                CloseCastleFields(gate.Fields);
            }
        }
        if (entries.Count == 0) CastleEntrances.Remove(level);
    }

    private static void CloseCastleFields(List<ForceField> fields)
    {
        foreach (var field in fields)
            if (!field.destroyed && !field.closed) field.close(null!);
    }
}

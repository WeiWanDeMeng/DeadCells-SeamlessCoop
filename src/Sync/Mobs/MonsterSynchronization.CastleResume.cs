using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    internal static CastleGuardSite[] SaveCastleGuards(Game game) =>
        CastleRooms.Where(f => !f.Level.destroyed && WorldSync.SameRuntimeObject(f.Level.game, game))
            .SelectMany(f => f.Guards).Where(g => g.Alive && g.Actor.__uid != 0)
            .Select(g => new CastleGuardSite(g.Actor.__uid, g.X, g.Y)).DistinctBy(g => g.Uid).ToArray();

    private static IEnumerable<T> CastleActors<T>(Level level) where T : dc.Entity
    {
        if (level.entities is not { } actors) yield break;
        for (int i = 0; i < actors.length; i++)
            if (actors.getDyn(i) is T { destroyed: false } actor) yield return actor;
    }

    private static IEnumerable<HiddenTrigger> CastleMarkers(Level layer) =>
        CastleActors<HiddenTrigger>(layer).Where(t => t.genericEventId?.ToString() == CastleRoomEvent);

    private static bool SameArena(dc.Entity actor, dc.level.Room room) =>
        WorldSync.SameRuntimeObject(actor._level.map.getRoomAt(actor.cx, actor.cy), room);

    // Loading a native level skips Level.attachMob and does not call the
    // entrance trigger again. Rebind the original guards by their local UID,
    // even when a teleport moved one outside the room before the save.
    internal static void RestoreCastleRooms(Game game, NetNode net, RunImage image)
    {
        foreach (var layer in NativeCheckpoint.Layers(game))
        {
            if (layer.map?.id?.ToString() != "Castle") continue;
            var markers = CastleMarkers(layer).ToArray();
            if (markers.Length == 0) continue;
            if (net.IsHost && image.CastleGuards is { } saved)
            {
                foreach (var guard in CastleActors<Mob>(layer))
                {
                    if (!guard.elite || guard.life <= 0 || guard.onDieDone) continue;
                    var site = Array.Find(saved, s => s.Uid == guard.__uid);
                    if (site == null || site.X >= layer.map.wid || site.Y >= layer.map.hei ||
                        layer.map.getRoomAt(site.X, site.Y) is not { } room || !markers.Any(m => SameArena(m, room))) continue;
                    var fight = FightAt(layer, room);
                    if (!fight.Owns(guard)) fight.Guards.Add(new(guard, site.X, site.Y));
                }
            }
            foreach (var marker in markers)
            {
                if (layer.map.getRoomAt(marker.cx, marker.cy) is not { } room) continue;
                var fight = FightAt(layer, room);
                fight.RestoredRoster = image.CastleGuards != null;
                if (!marker.used) continue;
                // Both directions are tagged used, but only the initiating
                // trigger retains the rectangle while the fight is active.
                if (marker.spotCastleEliteRoom == null)
                {
                    if (!markers.Any(m => m.spotCastleEliteRoom != null && SameArena(m, room)))
                        fight.Cleared = true;
                    continue;
                }
                var fields = CastleActors<ForceField>(layer).Where(f => SameArena(f, room)).ToList();
                if (fields.Count != 2) continue;
                var start = new WorldSpawnPulse(image.Map,
                    new(WorldSpawnKind.CastleRoom, marker.cx, marker.cy), MobRoom(layer));
                BindCastleArena(marker, net, start, fields);
                // The local journal can place a returning player outside an
                // arena that was sealed in the earlier native image.
                if (fight.Gate is { Sealed: false })
                    foreach (var field in fields)
                        if (field.closed) field.open();
            }
        }
    }

    // Send room markers only. Native object IDs differ between machines.
    internal static CastleSeal[]? CastleSeals(Game? game)
    {
        if (game?.curLevel == null || NativeCheckpoint.Floor(game.curLevel).map?.id?.ToString() != "Castle") return null;
        List<CastleSeal> result = [];
        foreach (var fight in CastleRooms)
        {
            if (fight.Level.destroyed || !WorldSync.SameRuntimeObject(fight.Level.game, game) ||
                !fight.Cleared && fight.Gate == null) continue;
            var marker = fight.Gate?.Trigger ?? CastleMarkers(fight.Level).FirstOrDefault(m =>
                m.used && fight.Level.map.getRoomAt(m.cx, m.cy) is { } room && (room.x, room.y) == fight.Origin);
            if (marker != null && MobRoom(fight.Level) is >= 0 and var branch)
                result.Add(new(branch, marker.cx, marker.cy, fight.Cleared));
        }
        return result.ToArray();
    }

    internal static void RestoreCastleSeals(NetNode net, int map, CastleSeal[] seals)
    {
        if (net.IsHost) return;
        foreach (var seal in seals)
        {
            if (LevelForMobRoom(seal.Room) is not { } layer || layer.map.id.ToString() != "Castle" ||
                CastleMarkers(layer).FirstOrDefault(t => t.cx == seal.X && t.cy == seal.Y) is not { } marker ||
                layer.map.getRoomAt(marker.cx, marker.cy) is not { } room) continue;
            var fight = FightAt(layer, room);
            if (!seal.Cleared)
            {
                if (!fight.Cleared && !marker.used)
                    ActivateWorldEvent(net, layer, new(map, new(WorldSpawnKind.CastleRoom, seal.X, seal.Y), seal.Room));
                continue;
            }
            // No trigger replay after a missed victory: it can release
            // statues a second time, including on the opposite approach.
            fight.Cleared = true;
            fight.Gate = null;
            fight.Pending = null;
            foreach (var entry in CastleMarkers(layer).Where(t => SameArena(t, room)))
            {
                entry.used = true;
                entry.spotCastleEliteRoom = null!;
            }
            foreach (var field in CastleActors<ForceField>(layer).Where(f => SameArena(f, room)))
                if (field.closed) field.open();
        }
    }
}

using System.Runtime.CompilerServices;
using dc.en;
using dc.en.dookuInteractions;
using dc.en.inter;
using dc.en.mob;
using dc.level.lore;
using dc.pr;
using dc.pr.infection;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string CastleRoomEvent = "castleEliteRoom";
    private sealed record WorldOrigin(WorldSpawn Cell);
    private static readonly ConditionalWeakTable<Mob, WorldOrigin> s_worldOrigins = new();
    private static readonly ConditionalWeakTable<Level, Dictionary<WorldSpawn, WorldVisit<Mob>>> s_worldVisits = new();
    private static readonly ConditionalWeakTable<Level, HashSet<WorldVisit<Mob>>> s_worldDeaths = new();
    private static readonly WorldSpawnHealth s_waitingWorldHealth = new();
    private static readonly ConditionalWeakTable<Mob, object> s_personalWorldSpawns = new();
    private sealed class AltarAnnouncement { public long NextSend; }
    private static readonly ConditionalWeakTable<Level, AltarAnnouncement> s_altarAnnouncements = new();
    [ThreadStatic] private static WorldWave<Mob> s_worldWave;
    [ThreadStatic] private static bool s_personalWorldWave;
    [ThreadStatic] private static dc.Entity? s_confirmedWorldEvent;

    private static WorldVisit<Mob> WorldVisitAt(Level level, WorldSpawn cell)
    {
        var visits = s_worldVisits.GetOrCreateValue(SiteLayer(level));
        if (!visits.TryGetValue(cell, out var visit)) visits.Add(cell, visit = new());
        return visit;
    }

    private static NetNode? WorldSession =>
        LobbySession.NetRef is { IsAlive: true, HasRemote: true } net ? net : null;

    private static bool IsPersonalWorldSpawn(Mob mob) =>
        mob is Zombie or Mage360 && s_personalWorldSpawns.TryGetValue(mob, out _);

    private static void RunWorldWave(Action native, bool camp = false, int promotedFrom = 0)
    {
        var net = WorldSession;
        if (net == null) { native(); return; }
        if (!net.IsHost) return;
        s_worldWave.Begin();
        try { native(); }
        finally { FinishWorldWave(camp, promotedFrom); }
    }

    private static void FinishWorldWave(bool camp = false, int promotedFrom = 0)
    {
        if (s_worldWave.End() is not { } children) return;
        foreach (var child in children)
        {
            if (child is not { destroyed: false, initDone: true, _level: not null }) continue;
            MarkHostSummon(child, campCells: camp ? CountCells(child) : 0);
            if (promotedFrom > 0 && child.elite && TryGetMobSyncId(child, out int replacement) && replacement > 0)
            {
                lock (Sync)
                    if (s_hostRemovals.TryGetValue(promotedFrom, out var old))
                        s_hostRemovals[promotedFrom] = (old.Generation, replacement);
                promotedFrom = 0;
            }
        }
    }

    private static void InstallWorldSummons()
    {
        InstallSceneCombat();
        InstallMushroomHooks();
        InstallEliteEntrances();
        // These are autonomous rolls. The infection timer and Dracula's
        // dialogue still run on each machine, but only one roll creates actors.
        // A chest ambush can overlap a pre-existing zombie on the same
        // tile. Always publish a distinct summon instead of matching by type.
        Hook_TreasureChest.onCooldownEnd += (orig, chest, key, sub) =>
        {
            if (key?.ToString() == "dropMob") RunWorldWave(() => orig(chest, key, sub));
            else orig(chest, key!, sub);
        };
        Hook_MoreMobs.spawnMobAtPos += (orig, rule, point) => RunWorldWave(() => orig(rule, point));
        Hook_MobBecomesElite.onActiveUpdate += (orig, rule) =>
        {
            if (WorldSession is not { IsHost: false }) orig(rule);
        };
        Hook_MobBecomesElite.onCompleteSpawnElite += (orig, rule) =>
        {
            var old = WorldSession is { IsHost: true } && rule.currentMobTransformed is { } source &&
                TryGetMobSyncId(source, out var id) ? id : 0;
            RunWorldWave(() => orig(rule), promotedFrom: old);
        };
        Hook_DookuInteractionSpawnGhostEnemies.dynOnExecute += (orig, action) => RunWorldWave(() => orig(action));
        Hook_DookuInteractionSpawnBats.dynOnExecute += (orig, action) =>
        {
            // The bat factory is in a delayed closure. Stop it before it queues.
            if (WorldSession is not { IsHost: false }) orig(action);
        };
        Hook_DookuInteractionsManager.preUpdate += (orig, manager) =>
        {
            // This entity's own Delayer.update invokes the BatDasherPurple
            // closures, several frames after dynOnExecute has returned.
            if (WorldSession is not { IsHost: true }) { orig(manager); return; }
            s_worldWave.Begin();
            try { orig(manager); }
            finally { FinishWorldWave(); }
        };

        // The gift carries the opener's curse and Christmas keys. A Twitch
        // chest belongs to that player's audience vote. Keep those encounters
        // killable locally without matching a nearby ordinary zombie.
        Hook_GiftSub.fixedUpdate += (orig, gift) =>
        {
            bool previous = s_personalWorldWave;
            s_personalWorldWave = true;
            try { orig(gift); }
            finally { s_personalWorldWave = previous; }
        };
        Hook_TwitchChest.onActivate += (orig, chest, hero, alt) =>
        {
            bool previous = s_personalWorldWave;
            s_personalWorldWave = true;
            try { orig(chest, hero, alt); }
            finally { s_personalWorldWave = previous; }
        };
        Hook_Level.registerEntity += (orig, level, entity) =>
        {
            if (s_personalWorldWave && entity is Zombie or Mage360)
                s_personalWorldSpawns.GetOrCreateValue((Mob)entity);
            orig(level, entity);
            if (entity is ImpAltar) s_altarAnnouncements.Remove(level);
            if (entity is Mob child) s_worldWave.Capture(child);
        };

        Hook_DarkCamp.onCustomEvent += (orig, camp, key, source) =>
        {
            if (key?.ToString() != "repop" || WorldSession is not { } net || camp.r == null)
            {
                orig(camp, key!, source);
                return;
            }
            var cell = new WorldSpawn(WorldSpawnKind.DarkCamp, camp.r.x, camp.r.y);
            var visit = WorldVisitAt(camp.level, cell);
            if (visit.Started) return;
            visit.Started = true;
            if (net.IsHost) RunWorldWave(() => orig(camp, key, source), camp: true);
            else net.SendWorldSpawn(new(ComputeLevelIdentityToken(camp.level), cell, MobRoom(camp.level)));
        };
        Hook_ImpAltar.onActivate += (orig, altar, hero, alt) =>
        {
            if (WorldSession is not { } net || hero.inDanger())
            {
                orig(altar, hero, alt);
                return;
            }
            if (altar.isActivated) return;
            var cell = new WorldSpawn(WorldSpawnKind.ImpAltar, altar.cx, altar.cy);
            if (RequestWorldEvent(net, altar._level, cell, altar)) return;
            RunWorldWave(() => orig(altar, hero, alt));
            if (altar.isActivated) net.SendWorldSpawn(new(ComputeLevelIdentityToken(altar._level), cell, MobRoom(altar._level)));
        };

        // Keep native room locking, release cinematics, scripted wake-up,
        // elite attributes and the map descriptor's own quest drops.
        Hook_HiddenTrigger.trigger += (orig, trigger, by) =>
        {
            if (!trigger.used && by is Hero && WorldSession != null &&
                trigger.genericEventId?.ToString() == MushroomRoomEvent)
            {
                // The intro unconditionally dereferences both actors, even when
                // a late visitor arrived after the first kill.
                var (big, small) = FindMushroomPair(trigger._level);
                if (big == null || small == null) trigger.used = true;
                else orig(trigger, by);
                return;
            }
            if (trigger.used || by is not Hero || trigger.genericEventId?.ToString() != CastleRoomEvent ||
                WorldSession is not { } net)
            {
                orig(trigger, by);
                return;
            }
            var cell = new WorldSpawn(WorldSpawnKind.CastleRoom, trigger.cx, trigger.cy);
            if (RequestWorldEvent(net, trigger._level, cell, trigger)) return;
            var start = new WorldSpawnPulse(ComputeLevelIdentityToken(trigger._level), cell, MobRoom(trigger._level));
            TriggerCastleArena(trigger, net, start, () => orig(trigger, by));
            if (trigger.used && net.IsHost) net.SendWorldSpawn(start);
        };
        Hook_AncientTempleManager.updateState += WaitForTempleSites;
        Hook_ATStatue.release += (orig, statue) =>
        {
            if (WorldSession is not { } net || statue.lMob is not { inStone: true, boss: false } descriptor)
            {
                orig(statue);
                return;
            }
            var cell = DescriptorCell(statue._level, descriptor);
            if (statue.isReleased || RequestWorldEvent(net, statue._level, cell, statue)) return;
            orig(statue);
            if (statue.isReleased && net.IsHost) net.SendWorldSpawn(new(ComputeLevelIdentityToken(statue._level), cell, MobRoom(statue._level)));
        };
        Hook_WallEgg.hatch += (orig, egg) =>
        {
            if (WorldSession is { IsHost: false } net && egg.mobData is { inEgg: true, boss: false } descriptor &&
                RequestWorldEvent(net, egg._level, DescriptorCell(egg._level, descriptor), egg)) return;
            orig(egg);
        };
        Hook_Level.attachMob += (orig, level, descriptor) =>
        {
            if (descriptor is not { boss: false, inShrine: false } ||
                !(descriptor.inStone || descriptor.inEgg) || LobbySession.NetRef is not { IsAlive: true } net)
                return orig(level, descriptor!);
            var cell = DescriptorCell(level, descriptor);
            var visit = WorldVisitAt(level, cell);
            if (visit.Actor is { destroyed: false, life: > 0 } attached) return attached;
            var mob = orig(level, descriptor);
            if (mob == null) return mob!;
            visit.Actor = mob;
            if (net.IsHost)
            {
                // registerEntity can run before the hostile team is initialized.
                // A suspended layer has no preUpdate to retry registration.
                EnsureMobTracked(mob);
                lock (Sync) s_worldOrigins.AddOrUpdate(CanonicalSpawnLocked(mob), new(cell));
            }
            else lock (Sync) BindWorldActorLocked(visit);
            return mob;
        };
    }

    private static WorldSpawn DescriptorCell(Level level, dc.level.Mob descriptor)
    {
        level = SiteLayer(level);
        var key = (descriptor.HashlinkPointer, descriptor.__uid);
        if (ReplicaSites.TryGetValue(level, out var sites) && sites.TryGetValue(key, out var assigned))
            return assigned;
        if (NativeSites.GetValue(level, IndexNativeSites).TryGetValue(key, out var native)) return native;
        return new WorldSpawn(descriptor.inStone ? WorldSpawnKind.Statue : WorldSpawnKind.Egg,
            descriptor.cx, descriptor.cy);
    }

    private static bool MatchesWorldDescriptor(Level level, WorldSpawn cell, dc.level.Mob descriptor) =>
        descriptor.cx == cell.X && descriptor.cy == cell.Y && cell == DescriptorCell(level, descriptor);

    private static bool RequestWorldEvent(NetNode net, Level level, WorldSpawn cell, dc.Entity source)
    {
        if (net.IsHost || WorldSync.SameRuntimeObject(source, s_confirmedWorldEvent)) return false;
        if (WorldVisitAt(level, cell).Requests.RequestDue(Environment.TickCount64))
            net.SendWorldSpawn(new(ComputeLevelIdentityToken(level), cell, MobRoom(level)));
        return true;
    }

    private static void ConsumeWorldSpawns(NetNode net)
    {
        if (!net.IsHost)
        {
            ConsumeSpawnSites(net);
            CheckSpawnSites(net);
            ResumeTempleSwitch();
        }
        UpdateStoryWatch(net);
        UpdateCastleEntrances(net);
        if (currentLevel is { } levelRoot)
            PublishImpAltar(net, levelRoot);
        if (!net.IsHost && WorldSync.me?._level is { } active)
        {
            if (s_worldDeaths.TryGetValue(SiteLayer(active), out var deaths) && deaths.Count != 0)
                lock (Sync)
                {
                    deaths.RemoveWhere(static visit =>
                    {
                        if (!s_clientMobLifecycle.IsDead(s_levelIdentityToken, visit.NetId)) return false;
                        BindWorldActorLocked(visit);
                        return true;
                    });
                }
        }
        if (!net.TryConsumeWorldSpawns(out var pulses)) return;
        try
        {
            if (!TryGetCurrentLevelIdentityToken(out var generation)) return;
            foreach (var pulse in pulses)
            {
                if (pulse.Generation != generation || LevelForMobRoom(pulse.Room) is not { } level) continue;
                if (pulse.Cell.Kind == WorldSpawnKind.RequestSites)
                {
                    AnswerSpawnSites(net, level, generation);
                    continue;
                }
                if (pulse.Cell.Kind == WorldSpawnKind.TempleSwitch)
                {
                    ReceiveTempleSwitch(net, level, pulse.Cell);
                    continue;
                }
                if (pulse.Cell.Kind == WorldSpawnKind.DarkCamp)
                {
                    // A single authored "repop" event, never the other lore
                    // actions in the room or arbitrary custom script names.
                    if (!net.IsHost || level.loreManagers is not { } camps) continue;
                    for (int i = 0; i < camps.length; i++)
                        if (camps.getDyn(i) is DarkCamp { r: { } room } camp &&
                            room.x == pulse.Cell.X && room.y == pulse.Cell.Y)
                        {
                            camp.onCustomEvent("repop".AsHaxeString(), null!);
                            break;
                        }
                    continue;
                }
                // Client eggs hatch atomically with MOBREG, never from an
                // acknowledgement, so even fast chains have an ID on tick one.
                if (pulse.Cell.Kind == WorldSpawnKind.Egg && !net.IsHost) continue;
                ActivateWorldEvent(net, level, pulse);
            }
        }
        finally { NetNode.ReleaseConsumedList(pulses); }
    }

    private static void ActivateWorldEvent(NetNode net, Level level, WorldSpawnPulse pulse)
    {
        if (level.entities is not { } entities || level.game?.hero is not { } hero) return;
        var cell = pulse.Cell;
        if (cell.Kind == WorldSpawnKind.ImpAltarAbsent)
        {
            // The guest alone rolled an altar. Only retire that exact, unused
            // local roll after a host reply. An older reply cannot undo placement.
            if (net.IsHost || !s_altarAnnouncements.TryGetValue(level, out var state) ||
                state.NextSend == long.MaxValue || FindImpAltar(level, cell, out _) is not { isActivated: false } local ||
                local.cx != cell.X || local.cy != cell.Y) return;
            state.NextSend = long.MaxValue;
            dc.ui.HUD.Class.ME?.minimap?.stopTracking(local);
            local.destroy();
            return;
        }
        if (cell.Kind is WorldSpawnKind.ImpAltar or WorldSpawnKind.ImpAltarPlacement)
        {
            if (net.IsHost && cell.Kind == WorldSpawnKind.ImpAltarPlacement)
            {
                // A placement inquiry is never an activation or permission to
                // spawn at a location selected by a client.
                if (FindImpAltar(level, null, out var matches) == null && matches == 0)
                    net.SendWorldSpawn(new(pulse.Generation, cell with { Kind = WorldSpawnKind.ImpAltarAbsent }, pulse.Room));
                return;
            }
            var altar = FindImpAltar(level, cell, out int count);
            if (altar == null || altar.cx != cell.X || altar.cy != cell.Y)
            {
                if (level.map is not { } map ||
                    !cell.CanPlaceAltar(net.IsHost, count, altar?.isActivated == true, map.wid, map.hei)) return;
                if (altar == null)
                {
                    // Native init registers the interactive object, sprite and
                    // minimap entry. Only the host ever creates the two imps.
                    altar = new ImpAltar(level, cell.X, cell.Y);
                    altar.init();
                }
                else
                {
                    altar.setPosCase(cell.X, cell.Y, null, null);
                    altar.minimapTracking();
                }
            }
            if (!net.IsHost) s_altarAnnouncements.GetOrCreateValue(level).NextSend = long.MaxValue;
            if (cell.Kind == WorldSpawnKind.ImpAltarPlacement) return;
            if (!altar.isActivated) ActivateImpAltar(altar, net.IsHost);
            if (net.IsHost) net.SendWorldSpawn(pulse);
            return;
        }
        for (int i = 0, n = entities.length; i < n; i++)
        {
            if (entities.getDyn(i) is not dc.Entity entity) continue;
            var previous = s_confirmedWorldEvent;
            s_confirmedWorldEvent = entity;
            try
            {
                switch (entity)
                {
                    case HiddenTrigger { destroyed: false } intro when cell.Kind == WorldSpawnKind.MushroomRoom &&
                        intro.cx == cell.X && intro.cy == cell.Y && intro.genericEventId?.ToString() == MushroomRoomEvent:
                        ActivateMushroomRoom(net, level, intro, pulse);
                        return;
                    case HiddenTrigger { destroyed: false } trigger when cell.Kind is WorldSpawnKind.CastleRoom or WorldSpawnKind.CastleCleared &&
                        trigger.cx == cell.X && trigger.cy == cell.Y && trigger.genericEventId?.ToString() == CastleRoomEvent:
                        if (level.map?.getRoomAt(cell.X, cell.Y) is not { } arena) return;
                        var fight = FightAt(level, arena);
                        if (cell.Kind == WorldSpawnKind.CastleCleared)
                        {
                            // This can precede a deferred entrance or arrive from the other side.
                            if (!net.IsHost) fight.Cleared = true;
                            return;
                        }
                        if (!trigger.used && !net.IsHost && (level.game.hasCinematic() ||
                            !WorldSync.SameRuntimeObject(level, hero._level)))
                            fight.Pending ??= pulse;
                        else if (!trigger.used) trigger.trigger(hero);
                        else if (net.IsHost)
                        {
                            net.SendWorldSpawn(pulse);
                            if (fight.Cleared)
                                net.SendWorldSpawn(pulse with { Cell = cell with { Kind = WorldSpawnKind.CastleCleared } });
                        }
                        return;
                    case ATStatue { destroyed: false, lMob: { inStone: true, boss: false } descriptor } statue
                        when cell.Kind == WorldSpawnKind.Statue && MatchesWorldDescriptor(level, cell, descriptor):
                        if (statue.isReleased)
                        {
                            if (net.IsHost) net.SendWorldSpawn(pulse);
                        }
                        // The main floor's ATSwitch attaches instant statues
                        // itself. A side room only inherits the light in
                        // onResume. Every remaining statue there, including
                        // an "instant" one, wakes by proximity in fixedUpdate.
                        else if (!descriptor.outOfStoneInstantly || level.isSubLevel)
                        {
                            if (!net.IsHost || (statue.canBeReleased && level.atManager?.isOpened == true &&
                                WorldSync.SameRuntimeObject(level, hero._level)))
                                statue.release();
                            else if (statue.canBeReleased && !WorldSync.SameRuntimeObject(level, hero._level) &&
                                     TempleUnlocked(level))
                            {
                                // The native release cutscene cannot advance on a suspended floor.
                                // Complete just its attach here. Observers play the normal release.
                                var actor = level.attachMob(descriptor);
                                if (actor == null) return;
                                actor.setPosCase(statue.cx, statue.cy, null, null);
                                actor.dir = statue.dir < 0 ? -1 : 1;
                                actor.hidden = false;
                                actor.enableRepelling();
                                actor.visible = true;
                                statue.isReleased = true;
                                statue.destroy();
                                net.SendWorldSpawn(pulse);
                            }
                        }
                        return;
                    case MobStatue { destroyed: false, isReleased: false, lMob: { inStone: true, boss: false } stone }
                        when !net.IsHost && cell.Kind == WorldSpawnKind.Statue && MatchesWorldDescriptor(level, cell, stone):
                        // A late registry can outlive the room trigger packet.
                        // Replay that exact room's native script, including the door.
                        var room = level.map.getRoomAt(cell.X, cell.Y);
                        for (int j = 0; room != null && j < n; j++)
                            if (entities.getDyn(j) is HiddenTrigger { destroyed: false, used: false } gate &&
                                gate.genericEventId?.ToString() == CastleRoomEvent &&
                                WorldSync.SameRuntimeObject(level.map.getRoomAt(gate.cx, gate.cy), room))
                            {
                                ActivateWorldEvent(net, level, new(pulse.Generation,
                                    new(WorldSpawnKind.CastleRoom, gate.cx, gate.cy), pulse.Room));
                                break;
                            }
                        return;
                    case WallEgg { destroyed: false, mobData: { inEgg: true, boss: false } eggMob } egg
                        when cell.Kind == WorldSpawnKind.Egg && MatchesWorldDescriptor(level, cell, eggMob):
                        egg.hatch();
                        return;
                }
            }
            finally { s_confirmedWorldEvent = previous; }
        }
    }

    internal static void InheritTempleSwitch(Level? level)
    {
        // A teammate may have pressed the last switch while we were in a
        // branch. Only the visible branch needs the normal resume effects.
        // Leave the main floor's cinematic and instant spawns to its manager.
        if (level is not { isSubLevel: true, atManager: { isOpened: false } manager,
                lDisp: dc.level.disp.AncientTemple } || WorldSession == null || !TempleUnlocked(level)) return;
        manager.isOpened = true;
        manager.onResume();
    }

    private static bool TempleUnlocked(Level level)
    {
        if (level.atManager == null) return false;
        if (level.atManager.isOpened) return true;
        // Match AncientTempleManager.onResume without resuming the host's
        // suspended room or changing its colours, music or cinematic queue.
        if (level.isSubLevel)
        {
            if (level.game?.subLevels is not { length: > 0 } layers ||
                layers.getDyn(0) is not Level { isSubLevel: false, atManager: { } manager } main) return false;
            if (manager.isOpened) return true;
            level = main;
        }
        // The manager sets isOpened in a cinematic callback. A suspended
        // layer can already have all its native switches latched.
        bool found = false;
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not dc.en.inter.button.ATSwitch { destroyed: false } button) continue;
            if (!button.isActivated()) return false;
            found = true;
        }
        return found;
    }

    private static void PublishImpAltar(NetNode net, Level level)
    {
        // A peer may still be changing maps when the host uses the altar.
        // Repeating its state never replays onActivate on a client.
        var state = s_altarAnnouncements.GetOrCreateValue(level);
        long now = Environment.TickCount64;
        if (now < state.NextSend || !TryGetCurrentLevelIdentityToken(out int generation)) return;
        int room = MobRoom(level);
        if (room < 0 || level.entities == null) return;
        state.NextSend = long.MaxValue;
        if (FindImpAltar(level, null, out _) is not { } altar) return;
        state.NextSend = now + 3000;
        var kind = net.IsHost && altar.isActivated ? WorldSpawnKind.ImpAltar : WorldSpawnKind.ImpAltarPlacement;
        net.SendWorldSpawn(new(generation, new(kind, altar.cx, altar.cy), room));
    }

    private static ImpAltar? FindImpAltar(Level level, WorldSpawn? cell, out int count)
    {
        // Level.createRandomEntities rolls both presence and position per peer.
        ImpAltar? candidate = null;
        count = 0;
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not ImpAltar { destroyed: false } altar) continue;
            if (cell is { } at && altar.cx == at.X && altar.cy == at.Y) return altar;
            candidate = altar;
            count++;
        }
        return count == 1 ? candidate : null;
    }

    private static void ActivateImpAltar(ImpAltar altar, bool host)
    {
        // ImpAltar.onActivate checks the interacting hero's danger state. A
        // remote request already checked that player, not the distant host.
        if (host)
        {
            var level = altar._level;
            int tier = level.map.mobDmgTier;
            for (int i = 0; i < 2; i++)
            {
                var imp = new Imp(level, altar.cx, altar.cy, tier, tier);
                imp.init();
                if (altar.getSpawnPosition(imp) is { } pos) imp.setPosCase(pos.x, pos.y, null, null);
                MarkHostSummon(imp);
            }
        }
        altar.isActivated = true;
        altar.minimapTracking();
        altar.activateLight();
    }

    private static string TagWorldSpawn(Mob mob, string type, HostSpawn? spawn) =>
        s_worldOrigins.TryGetValue(mob, out var origin) ? origin.Cell.Tag(type) :
        spawn is { RaisedFrom: > 0 } ? RaisedSpawn.Tag(spawn.RaisedFrom, type) : type;

    private static bool HandleWorldRegistrationLocked(ref NetNode.MobRegistryEntry entry, bool dead)
    {
        if (!entry.Type.StartsWith(WorldSpawn.Marker, StringComparison.Ordinal)) return false;
        if (LevelForMobRoom(entry.Room) is not { } level || !WorldSpawn.TryRead(entry.Type, out var cell, out var type)) return true;
        entry = new(entry.NetId, entry.Generation, type, entry.X, entry.Y, entry.SummonerId, entry.Elite, entry.HostSpawn, entry.Room);
        var visit = WorldVisitAt(level, cell);
        var deathOnly = type.StartsWith(EarlyMobDeaths<Mob>.Marker, StringComparison.Ordinal);
        if (!visit.Register(entry.NetId, deathOnly || dead)) return true;
        if (visit.DeathOnly)
        {
            s_waitingWorldHealth.Take(entry.NetId);
            if (!visit.Started && cell.Kind == WorldSpawnKind.Egg)
                MarkEggSpent(level, cell);
            visit.Started = true;
            if (dead) BindWorldActorLocked(visit);
            // This exact site already owns the evidence. Do not let the
            // generic death matcher choose an unrelated same-kind neighbour.
            // The animation may finish between this marker and MOBDIE.
            else s_worldDeaths.GetOrCreateValue(SiteLayer(level)).Add(visit);
            return true;
        }
        if (IdToMob.ContainsKey(entry.NetId)) return true;
        if (visit.Actor is not { destroyed: false } && !visit.Started && LobbySession.NetRef is { IsHost: false } net)
        {
            // An announcement can arrive before the local egg or statue.
            // The native trigger guards its own animation. Keep the next
            // registration usable until an actual actor has been attached.
            ActivateWorldEvent(net, level, new(entry.Generation, cell, entry.Room));
            RestoreReleasedSite(level, cell, visit, entry);
            visit.Started = visit.Actor is { destroyed: false };
        }
        if (visit.Actor == null) s_waitingWorldHealth.Reserve(entry.NetId);
        BindWorldActorLocked(visit);
        if (visit.Actor != null) s_registryBindReservedScratch.Add(visit.Actor);
        return true;
    }

    private static void MarkEggSpent(Level level, WorldSpawn cell)
    {
        if (level.entities is not { } entities) return;
        for (int i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is WallEgg { destroyed: false, mobData: { inEgg: true } mob } egg &&
                MatchesWorldDescriptor(level, cell, mob))
            {
                // As at the end of hatch(), this disarms fixedUpdate and any
                // delayedHatch already queued by the neighbouring eggs.
                egg.mobData = null!;
                return;
            }
    }

    // Either the native release callback or the registration may arrive first.
    // The pair is keyed by the original descriptor, never a nearby same-kind mob.
    private static void BindWorldActorLocked(WorldVisit<Mob> visit)
    {
        int id = visit.NetId;
        if (id <= 0 || visit.Actor is not { destroyed: false } mob || IdToMob.ContainsKey(id)) return;
        bool dead = s_clientMobLifecycle.IsDead(s_levelIdentityToken, id);
        if (!visit.CanBind(dead))
        {
            s_worldDeaths.GetOrCreateValue(SiteLayer(mob._level)).Add(visit);
            return;
        }
        TryLockClientMobAiAuthority(mob);
        TryRebindTrackedMobSyncIdLocked(mob, id);
        if (!MappingOwnsSyncIdLocked(mob, id)) return;
        var health = s_waitingWorldHealth.Take(id);
        if (dead)
            QueueReplicaDeath(mob, id);
        else if (health.MaxLife > 0)
        {
            clientMobHealth[mob] = health;
            ApplyAuthoritativeLifeState(mob, health.Life, health.MaxLife);
        }
    }
}

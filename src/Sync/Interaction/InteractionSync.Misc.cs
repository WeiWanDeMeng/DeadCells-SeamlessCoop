using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using SeamlessCoop.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private bool Hook_SwitchBossRune_canBeActivated(Hook_SwitchBossRune.orig_canBeActivated orig, SwitchBossRune self, Hero by)
    {
        var net = LobbySession.NetRef;
        if(net != null && !net.IsHost)
            return false;
        return orig(self, by);
    }

    private void Hook_SwitchBossRune_close(Hook_SwitchBossRune.orig_close orig, SwitchBossRune self)
    {
        orig(self);

        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net) || !net!.IsHost)
            return;

        try
        {
            // updateCells already sends the visual +/- edge. close publishes only the final
            // authoritative value so the peer cannot process duplicate boss-cell changes or
            // schedule overlapping reloads.
            var user = self?._level?.game?.user ?? dc.Main.Class.ME?.user;
            if (user != null)
                GameDataSync.SendBossRune(user, net);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Failed to send boss rune after SwitchBossRune.close");
        }
    }

    private void Hook_SwitchBossRune_updateCells(Hook_SwitchBossRune.orig_updateCells orig, SwitchBossRune self, bool add)
    {
        var net = LobbySession.NetRef;

        // updateCells performs a native main-level rebuild. Dispose the old remote render shells
        // before that rebuild starts; otherwise Boot.tryRender can visit a GhostKing whose sprite
        // group has already been destroyed and crash Game.loadMainLevel with Null access .groupName.
        if (IsNetReadyForSend(net) && net!.IsHost)
        {
            WorldSync.PrepareAndDisposeRemoteKingsForBossCellReload(
                add ? "boss-rune-update:add" : "boss-rune-update:remove");
        }

        orig(self, add);

        if (!IsNetReadyForSend(net) || !net!.IsHost)
            return;

        try
        {
            var (x, y) = GetEntityPixelPos(self);
            net.SendInterBossRuneUpdateCells(x, y, add, GetCurrentInteractionLevelId());
            var user = self?._level?.game?.user ?? dc.Main.Class.ME?.user;
            if (user != null)
                GameDataSync.SendBossRune(user, net);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Failed to send boss rune updateCells");
        }
    }

    private void Hook_TreasureChest_open(Hook_TreasureChest.orig_open orig, TreasureChest self, Hero by)
    {
        var unopened = !self.isOpen;
        if (unopened && LobbySession.NetRef is { IsAlive: true, IsHost: false, HasRemote: true } &&
            self.mobContent is { length: > 0 } mobs)
            mobs.resize(0);

        orig(self, by);
        if (!unopened || !self.isOpen) return;
        if (LobbySession.NetRef is { IsAlive: true, IsHost: true, HasRemote: true })
            TrackAmbush(self);
        PublishFixture(self, FixtureKind.Chest);
    }

    private void Hook_VineLadder_activate(Hook_VineLadder.orig_activate orig, VineLadder self)
    {
        var used = self.used;
        orig(self);
        if (!used && self.used) PublishFixture(self, FixtureKind.Vine);
    }

    private void Hook_Teleport_open(Hook_Teleport.orig_open orig, Teleport self)
    {
        var opened = self.opened;
        orig(self);
        if (!opened && self.opened) PublishFixture(self, FixtureKind.Teleport);
    }

    private void Hook_BreakableGround_onDie(Hook_BreakableGround.orig_onDie orig, BreakableGround self)
    {
        // The hero's attempted slam may be refused and can span multiple
        // cells. Publish only a confirmed break, at the block's own origin.
        orig(self);
        PublishFixture(self, FixtureKind.Ground);
    }

    private void Hook_Portal_show(Hook_Portal.orig_show orig, Portal self)
    {
        orig(self);
        PublishFixture(self, FixtureKind.ShowPortal);
    }

    private void Hook_Portal_close(Hook_Portal.orig_close orig, Portal self)
    {
        orig(self);
        PublishFixture(self, FixtureKind.ClosePortal);
    }

    private void ApplyRemoteBossRuneUpdateCells(List<InterBossRuneUpdateCellsEvent> events)
    {
        var level = WorldSync.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        foreach (var ev in events)
        {
            if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                continue;

            var altar = FindSwitchBossRuneByPos(level, ev.X, ev.Y);
            if (altar == null)
            {
                _log.Warning("[InteractionSync] No SwitchBossRune found at x={X} y={Y}", ev.X, ev.Y);
                continue;
            }
            try
            {
                altar.updateCells(ev.Add);
                GameDataSync.RequestBossRuneHudRefreshFromRemoteState();
                GameDataSync.PumpBossRuneHudRefresh();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] updateCells(add={Add}) failed", ev.Add);
            }
        }
    }

    private static SwitchBossRune? FindSwitchBossRuneByPos(Level level, double x, double y)
    {
        var found = FindInteractByPos<SwitchBossRune>(level, x, y, SwitchBossRunePosTolerance);
        if (found != null)
            return found;

        RebuildInteractionCache(level);
        found = FindInteractByPos<SwitchBossRune>(level, x, y, SwitchBossRunePosTolerance * 2.0);
        if (found != null)
            return found;

        return FindNearestByPos<SwitchBossRune>(level, x, y, 96.0 * 96.0);
    }

    private void ApplyRemoteVineLadderEvents(List<InterVineLadderEvent> events)
    {
        foreach (var e in events) ReceiveFixture(FixtureKind.Vine, e.LevelId, e.X, e.Y);
    }

    private void ApplyRemotePortalEvents(List<InterPortalEvent> events)
    {
        foreach (var e in events)
            if (e.Action is "show" or "close")
                ReceiveFixture(e.Action == "show" ? FixtureKind.ShowPortal : FixtureKind.ClosePortal,
                    e.LevelId, e.X, e.Y);
    }

    private void ApplyRemoteTeleportEvents(List<InterTeleportEvent> events)
    {
        foreach (var e in events) ReceiveFixture(FixtureKind.Teleport, e.LevelId, e.X, e.Y);
    }

    private void ApplyRemoteBreakableGroundEvents(List<InterBreakableGroundEvent> events)
    {
        foreach (var e in events)
        {
            if (e.WallHits > 0)
            {
                ReceiveWallHits(e);
                continue;
            }
            ReceiveFixture(e.Kind switch
            {
                BreakableKind.SecretWall => FixtureKind.SecretWall,
                BreakableKind.SecretFloor => FixtureKind.SecretFloor,
                _ => FixtureKind.Ground
            }, e.LevelId, e.X, e.Y);
        }
    }

    private void ApplyRemoteTreasureChestEvents(List<InterTreasureChestEvent> events)
    {
        foreach (var e in events) ReceiveFixture(FixtureKind.Chest, e.LevelId, e.X, e.Y);
    }

    private static T? FindInteractByPos<T>(Level level, double x, double y, double tolerance = PosTolerance) where T : Entity
    {
        var candidates = GetInteractionCandidates<T>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        for (var i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            if (e == null)
                continue;
            try
            {
                if (e.spr != null &&
                    System.Math.Abs(e.spr.x - x) < tolerance &&
                    System.Math.Abs(e.spr.y - y) < tolerance)
                {
                    return e;
                }
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

}

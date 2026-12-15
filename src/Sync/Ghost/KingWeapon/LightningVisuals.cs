using dc.tool.weap;
using SeamlessCoop.Ghost;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

public partial class WorldSync
{
    [ThreadStatic] private static bool _sendingLightning;

    internal static void InstallLightningVisuals()
    {
        Hook_Lightning.tick += (orig, self) =>
        {
            if (KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsKingWeapon(self)) return;
            var previous = _sendingLightning;
            try
            {
                _sendingLightning = _net is { IsAlive: true } && SameRuntimeObject(self.owner, me);
                orig(self);
            }
            finally { _sendingLightning = previous; }
        };

        dc.Hook_Fx.lightningBolt += (orig, fx, x, y, tx, ty, curve, color, fade, thickness, top, halos) =>
        {
            orig(fx, x, y, tx, ty, curve, color, fade, thickness, top, halos);
            if (!_sendingLightning || Instance is not { } world) return;
            try
            {
                if (IsMainLevelTransitionActive || ActiveRoomToken < 0 ||
                    !TryGetHeroLogicalPixelPosition(me, out var px, out var py)) return;
                var arc = new LightningArc((int)Math.Round(x - px), (int)Math.Round(y - py),
                    (int)Math.Round(tx - px), (int)Math.Round(ty - py), (int)Math.Round(curve), color, fade);
                if (!arc.Valid) return;
                int map = MobSync.ComputeLevelIdentityToken(me._level);
                if (map > 0)
                    _net?.SendAttack(arc.Pack(), -1, map, ActiveRoomToken);
            }
            catch (Exception ex) { world.LogVisualSyncFailureOnce("lightning-send", ex); }
        };
    }

    private bool HandleRemoteLightning(NetNode.RemoteAttack attack, int localId)
    {
        // Suppress an ordinary ATK even if it got queued before the inventory
        // update. A visual message must never be interpreted as an item id.
        if (LightningArc.IsBeam(attack.Kind)) return true;
        if (attack.Kind?.StartsWith(LightningArc.Prefix, StringComparison.Ordinal) != true) return false;
        try
        {
            if (me == null || attack.Id == localId || IsRemoteKingTransitionActive ||
                IsRemotePlayerDowned(attack.Id) || !IsInLocalRoom(attack.Id) ||
                !TryGetClientIndex(localId, attack.Id, out int index)) return true;
            var ghost = clients[index];
            if (ghost == null || ghost.destroyed || !SameRuntimeObject(ghost._level, me._level) ||
                !TryGetGhostLogicalPixelPosition(ghost, out var x, out var y) ||
                !LightningArc.TryRead(attack, MobSync.ComputeLevelIdentityToken(me._level),
                    ActiveRoomToken, out var arc)) return true;
            // The game's short-lived particles expire on their own. No release
            // packet, weapon, attack area or per-frame callback is needed.
            me._level?.fx?.lightningBolt(x + arc.X, y + arc.Y, x + arc.EndX, y + arc.EndY,
                arc.Curve, arc.Color, arc.Fade, null, null, null);
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("lightning-receive", ex); }
        return true;
    }
}

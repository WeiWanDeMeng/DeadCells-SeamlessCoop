using dc.tool.weap;
using SeamlessCoop.Ghost;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

public partial class WorldSync
{
    [ThreadStatic] private static bool _sendingLightning;
    [ThreadStatic] private static bool _sendingWhip;
    [ThreadStatic] private static bool _playingArc;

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

        // The whip uses a different particle routine. Ambient shock effects
        // on mobs use it too, so capture only the actual weapon execution.
        Hook_LightningWhip.onExecute += (orig, self) =>
        {
            var previous = _sendingWhip;
            try
            {
                _sendingWhip = _net is { IsAlive: true } && !KingWeaponSupport.IsInKingContext &&
                    SameRuntimeObject(self.owner, me);
                return orig(self);
            }
            finally { _sendingWhip = previous; }
        };

        dc.Hook_Fx.lightningBolt += (orig, fx, x, y, tx, ty, curve, color, fade, thickness, top, halos) =>
        {
            orig(fx, x, y, tx, ty, curve, color, fade, thickness, top, halos);
            if (_sendingLightning) SendArc(LightningEffect.Beam, fx, x, y, tx, ty, curve, color, fade);
        };
        dc.Hook_Fx.lightningBoltWhip += (orig, fx, x, y, tx, ty, curve, color, fade, top) =>
        {
            orig(fx, x, y, tx, ty, curve, color, fade, top);
            if (_sendingWhip)
                SendArc(top ? LightningEffect.WhipFront : LightningEffect.Whip, fx, x, y, tx, ty, curve, color, fade);
        };
        // Native calls to these two effects come exclusively from the two
        // shields. Skip the decorative background buzz on every shield frame.
        dc.Hook_Fx.shieldLightningBolt += (orig, fx, x, y, tx, ty, curve, color, fade, top) =>
        {
            orig(fx, x, y, tx, ty, curve, color, fade, top);
            if (top) SendArc(LightningEffect.ThunderShield, fx, x, y, tx, ty, curve, color, fade);
        };
        dc.Hook_Fx.ceilLightningBolt += (orig, fx, x, y, tx, ty, curve, color, fade, thickness, top, halos) =>
        {
            orig(fx, x, y, tx, ty, curve, color, fade, thickness, top, halos);
            SendArc(LightningEffect.AreaShield, fx, x, y, tx, ty, curve, color, fade);
        };
    }

    private static void SendArc(LightningEffect effect, dc.Fx fx, double x, double y, double tx, double ty,
        double curve, int color, int fade)
    {
        if (_playingArc || KingWeaponSupport.IsInKingContext || _net is not { IsAlive: true } net ||
            Instance is not { } world) return;
        try
        {
            if (IsMainLevelTransitionActive || ActiveRoomToken < 0 || me == null ||
                !SameRuntimeObject(fx, me._level?.fx) ||
                !TryGetHeroLogicalPixelPosition(me, out var px, out var py)) return;
            var arc = new LightningArc((int)Math.Round(x - px), (int)Math.Round(y - py),
                (int)Math.Round(tx - px), (int)Math.Round(ty - py), (int)Math.Round(curve), color, fade, effect);
            if (!arc.Valid) return;
            int map = MobSync.ComputeLevelIdentityToken(me._level);
            if (map > 0) net.SendAttack(arc.Pack(), -1, map, ActiveRoomToken);
        }
        catch (Exception ex) { world.LogVisualSyncFailureOnce("lightning-send", ex); }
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
            var fx = me._level?.fx;
            if (fx == null) return true;
            var previous = _playingArc;
            _playingArc = true;
            try
            {
                double sx = x + arc.X, sy = y + arc.Y, tx = x + arc.EndX, ty = y + arc.EndY;
                switch (arc.Effect)
                {
                    case LightningEffect.Beam:
                        fx.lightningBolt(sx, sy, tx, ty, arc.Curve, arc.Color, arc.Fade, null, null, null);
                        break;
                    case LightningEffect.Whip or LightningEffect.WhipFront:
                        fx.lightningBoltWhip(sx, sy, tx, ty, arc.Curve, arc.Color, arc.Fade,
                            arc.Effect == LightningEffect.WhipFront);
                        break;
                    case LightningEffect.ThunderShield:
                        fx.shieldLightningBolt(sx, sy, tx, ty, arc.Curve, arc.Color, arc.Fade, true);
                        break;
                    case LightningEffect.AreaShield:
                        fx.ceilLightningBolt(sx, sy, tx, ty, arc.Curve, arc.Color, arc.Fade, 0.66, true, null);
                        break;
                }
            }
            finally { _playingArc = previous; }
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("lightning-receive", ex); }
        return true;
    }
}

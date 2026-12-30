using dc;
using dc.h2d;
using dc.haxe.io;
using dc.ui.hud;
using SeamlessCoop.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Utilities;

namespace SeamlessCoop.MultiplayerModUI.Minimap
{
    public class Minimapreveal :
    IEventReceiver,
    IOnAdvancedModuleInitializing
    {
        private readonly Graphics?[] _markers = new Graphics?[CoopParty.Capacity];
        private readonly MMTracker?[] _teammates = new MMTracker?[CoopParty.Capacity];
        private MiniMap? _owner;
        private MapPlayerNames? _names;
        private readonly TeammateDirections _directions = new();
        public Minimapreveal() => EventSystem.AddReceiver(this);

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
        {
            entry.Logger.Information("\x1b[32m[[WorldSync.Minimapreveal] Initializing Minimapreveal...]\x1b[0m ");
            Hook_MiniMap.postUpdate += Hook_MiniMap_postUpdate;
            Hook_MiniMap.initContainers += Hook_MiniMap_initContainers;
            Hook_MiniMap.onDispose += (orig, map) =>
            {
                if (WorldSync.SameRuntimeObject(_owner, map))
                {
                    _owner = null;
                    _names = null;
                    _directions.Reset();
                    Array.Clear(_markers);
                    Array.Clear(_teammates);
                }
                orig(map);
            };
        }

        private void Hook_MiniMap_initContainers(Hook_MiniMap.orig_initContainers orig, MiniMap self, Bytes max)
        {
            orig(self, max);
            _owner = self;
            _names = null;
            _directions.Reset();
            Array.Clear(_teammates);
            for (var i = 0; i < _markers.Length; i++)
            {
                bool create = true;
                var marker = self.fow.createGraphics(Ref<bool>.From(ref create));
                int color = CoopParty.Color(i + 1);
                double alpha = 1;
                marker.beginFill(Ref<int>.From(ref color), Ref<double>.From(ref alpha));
                marker.drawCircle(0.0, 0.0, 17.0, Ref<int>.Null);
                marker.endFill();
                marker.set_visible(false);
                _markers[i] = marker;
            }
        }

        private void Hook_MiniMap_postUpdate(Hook_MiniMap.orig_postUpdate orig, MiniMap self)
        {
            if (!WorldSync.SameRuntimeObject(_owner, self))
            {
                orig(self);
                return;
            }
            var local = WorldSync._net is { IsAlive: true, HasRemote: true } net ? net.id : 0;
            var active = CoopParty.IsPlayer(local) && !WorldSync.IsRemoteKingTransitionActive &&
                !WorldSync.IsRemoteKingCreationBlocked && WorldSync.SameRuntimeObject(self.level, WorldSync.me?._level);
            for (int i = 0; i < _markers.Length; i++)
            {
                var marker = _markers[i];
                if (marker == null) continue;
                if (!active || !CoopParty.TryGetRemoteSlot(local, i + 1, out var slot) ||
                    WorldSync.clientIds[slot] != i + 1 ||
                    WorldSync.clients[slot] is not { destroyed: false } teammate ||
                    !WorldSync.SameRuntimeObject(teammate._level, WorldSync.me?._level))
                {
                    if (marker.visible) marker.set_visible(false);
                    if (_teammates[i] is { } old)
                    {
                        self.stopTracking(old.e);
                        _teammates[i] = null;
                    }
                    continue;
                }

                // The circles reveal the fog. The actual dots are native map
                // trackers. Only register remote seats, leaving the hero intact.
                if (!WorldSync.SameRuntimeObject(_teammates[i]?.e, teammate))
                {
                    if (_teammates[i] is { } old) self.stopTracking(old.e);
                    self.track(teammate, CoopParty.Color(i + 1), "minimapHero".AsHaxeString(), null, true, null, null, null);
                    var list = self.trackers;
                    _teammates[i] = list.length > 0 && list.getDyn(list.length - 1) is MMTracker added &&
                        WorldSync.SameRuntimeObject(added.e, teammate) ? added : null;
                }
                if (marker.x != teammate.cx || marker.y != teammate.cy)
                {
                    marker.x = teammate.cx;
                    marker.y = teammate.cy;
                    marker.posChanged = true;
                }
                if (!marker.visible) marker.set_visible(true);
            }

            // Use the camera target only for the native corner map's pan.
            // Fullscreen focus, teleport selection and the local tracker stay local.
            var previous = self.followEntity;
            var spectated = active && !self.isFullscreen &&
                WorldSync.IsLocalPlayerDowned() && WorldSync.SameRuntimeObject(previous, WorldSync.me)
                ? WorldSync.SpectatedTeammate() : null;
            if (spectated != null) self.followEntity = spectated;
            try { orig(self); }
            finally
            {
                if (spectated != null && WorldSync.SameRuntimeObject(self.followEntity, spectated))
                    self.followEntity = previous;
            }
            if (active && self.isFullscreen && self.mask.visible)
                (_names ??= new MapPlayerNames(self.mask)).Update(self, local, _teammates);
            else
                _names?.Hide();
            if (active) _directions.Update(self, local);
            else _directions.Hide();
        }
    }
}

using dc;
using dc.h2d;
using dc.haxe.io;
using dc.hl.types;
using dc.ui.hud;
using SeamlessCoop.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;

namespace SeamlessCoop.MultiplayerModUI.Minimap
{
    public class Minimapreveal :
    IEventReceiver,
    IOnAdvancedModuleInitializing
    {
        private readonly Graphics?[] _markers = new Graphics?[CoopParty.Capacity];
        public Minimapreveal() => EventSystem.AddReceiver(this);

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
        {
            entry.Logger.Information("\x1b[32m[[WorldSync.Minimapreveal] Initializing Minimapreveal...]\x1b[0m ");
            Hook_MiniMap.postUpdate += Hook_MiniMap_postUpdate;
            Hook_MiniMap.initContainers += Hook_MiniMap_initContainers;
        }

        private void Hook_MiniMap_initContainers(Hook_MiniMap.orig_initContainers orig, MiniMap self, Bytes max)
        {
            orig(self, max);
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
            orig(self);
            var local = WorldSync._net?.id ?? 0;
            var active = !WorldSync.IsRemoteKingTransitionActive && !WorldSync.IsRemoteKingCreationBlocked;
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
                    continue;
                }

                marker.x = teammate.cx;
                marker.y = teammate.cy;
                if (!marker.visible) marker.set_visible(true);
            }
        }
    }
}

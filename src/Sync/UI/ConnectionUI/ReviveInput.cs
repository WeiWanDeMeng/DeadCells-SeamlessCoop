using System.Runtime.InteropServices;
using dc.en;
using dc.hl.types;
using dc.hxd;
using dc.tool;

namespace SeamlessCoop;

internal static partial class LobbySession
{
    internal const int ReviveInteractKeyCode = 82; // R (keyboard)

    // LightTip.addActivate uses action 6 on the supported build. Binding
    // arrays are indexed by action, not lists of interchangeable buttons.
    private const int ActivateAction = 6;

    internal static bool IsReviveHoldInputDown(Hero? hero)
    {
        if (hero == null) return false;
        try
        {
            if (hero.controller is not ControllerAccess access || access.parent == null)
                return Key.Class.isDown(ReviveInteractKeyCode);
            var controller = access.parent;
            if (access.manualLock || controller.isLocked) return false;
            var keys = controller.get_bindings();
            if (keys == null) return Key.Class.isDown(ReviveInteractKeyCode);

            bool Held(ArrayBytes_Int? binding, bool pad = false)
            {
                if (binding == null || binding.length <= ActivateAction) return false;
                var code = Marshal.ReadInt32(binding.bytes, ActivateAction * sizeof(int));
                return code >= 0 && (pad ? controller.padIsDown(code) : Key.Class.isDown(code));
            }

            return Held(keys.primary) || Held(keys.secondary) || Held(keys.third)
                || Held(keys.padA, true) || Held(keys.padB, true) || Held(keys.padC, true);
        }
        catch { return false; }
    }
}

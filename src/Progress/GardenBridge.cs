using dc.en.inter;
using dc.pr;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop;

// The layout comes from the host. The native bridge constructor separately
// reads the local story, then builds its collision cells before initGfx.
internal static class GardenBridge
{
    internal const string Counter = "activatedGardenBridge";
    internal const string StoryKey = "s:" + Counter;

    internal static bool IsUnlocked(dc.User user)
    {
        var key = Counter.AsHaxeString();
        var counters = user.story?.counters;
        return counters?.exists(key) == true && counters.get(key)?.ToString() == "1";
    }

    internal static void Install()
    {
        Hook_PurpleBridge.setBridgeCollisions += (orig, bridge) =>
        {
            ApplyInitial(bridge, SharedProgress.BorrowsGardenBridge);
            orig(bridge);
        };
    }

    internal static void ApplyInitial(PurpleBridge bridge, bool borrowed)
    {
        if (!borrowed || !bridge.isBridgeUp || bridge._level?.map?.id?.ToString() != "PurpleGarden") return;
        // Only the actual entity changes. No writes to User.story, even
        // transiently while a save hook or the shared journal can sample it.
        bridge.isBridgeUp = false;
        Log.Information("[Seamless] Lowered Castle Outskirts bridge for this visit");
    }

    internal static void OpenExisting(dc.User user)
    {
        if (WorldSync.IsMainLevelTransitionActive) return;
        var game = Game.Class.ME;
        if (game?.curLevel is not { } level || level.map?.id?.ToString() != "PurpleGarden" ||
            !WorldSync.SameRuntimeObject(game.user, user) || level.entities == null) return;

        // Called for a late access snapshot or a real new shared unlock.
        // BridgeLever.onActivate writes the story flag. Trigger only the
        // bridge itself, whose native method toggles collision and visuals
        // without inspecting the source. No lever is required in the layout.
        var entities = level.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not PurpleBridge { destroyed: false, isBridgeUp: true } bridge) continue;
            if (bridge.mechaSpr == null || bridge.bridgeSpr == null)
            {
                // The animated path dereferences both sprites. If initGfx is
                // still pending it will read the lowered state itself.
                bridge.isBridgeUp = false;
                bridge.setBridgeCollisions();
            }
            else
                bridge.onDistantTrigger(bridge, game.hero);
        }
    }
}

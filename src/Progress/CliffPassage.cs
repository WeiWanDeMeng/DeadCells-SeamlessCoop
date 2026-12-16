using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.en.inter.exit;
using dc.pr;
using ModCore.Utilities;

namespace SeamlessCoop;

internal static class CliffPassage
{
    internal const string Counter = "cliffUnlocked";
    internal const string StoryKey = "s:" + Counter;
    internal const string VisitKey = "v:cliff";
    internal const string Trigger = "cliffEntranceEnigma";

    // PreparePartyForExit revives the spectator and moves them next to the
    // statues before native loading starts. That move is not a puzzle visit.
    private static readonly ConditionalWeakTable<Level, object> Following = new();

    private static bool OwnsGate(Level level)
    {
        var key = Counter.AsHaxeString();
        var counters = level.game?.user?.story?.counters;
        return counters?.exists(key) == true && counters.get(key)?.ToString() == "1";
    }

    internal static bool CanSolve(Level level, dc.Entity? actor) =>
        actor is Hero { life: > 0, destroyed: false } hero &&
        WorldSync.SameRuntimeObject(hero, level.game?.hero) && WorldSync.SameRuntimeObject(hero._level, level) &&
        !WorldSync.IsLocalPlayerDowned() && !WorldSync.IsMainLevelTransitionActive &&
        !Following.TryGetValue(level, out _) && !OwnsGate(level) &&
        hero.hasSkin(null, "Cultist".AsHaxeString());

    internal static bool CanOpenQuietly(RockDoorWithCultistStatues door) =>
        SharedProgress.CanVisitCliff && !CanSolve(door._level, door._level.game?.hero);

    private static void OpenForVisit(RockDoorWithCultistStatues door)
    {
        if (!door.isFirstUpdate && !door.locked) return;
        door.isFirstUpdate = false;
        door.openWithoutCine();
    }

    internal static bool Follow(RockDoorWithCultistStatues door)
    {
        Following.GetOrCreateValue(door._level);
        OpenForVisit(door);
        return !door.locked;
    }

    internal static bool PrepareInteraction(RockDoorWithCultistStatues door, Hero hero)
    {
        if (WorldSync.IsLocalPlayerDowned() || !WorldSync.SameRuntimeObject(hero, WorldSync.me)) return false;
        var level = door._level;
        if (OwnsGate(level))
        {
            // A visitor's own unlock is sufficient, even before the first
            // postUpdate or when the host has never been through this gate.
            OpenForVisit(door);
            return true;
        }
        if (CanSolve(level, hero))
        {
            // Interaction can precede the trigger update, or the visitor may
            // have changed outfits after borrowing passage. Use the native
            // trigger so only its actual puzzle writes the local counter.
            if (level.game.hasCinematic()) return false;
            var entities = level.entities;
            for (int i = 0; i < entities.length; i++)
                if (entities.getDyn(i) is HiddenTrigger { destroyed: false, used: false } trigger &&
                    trigger.genericEventId?.ToString() == Trigger)
                {
                    trigger.trigger(hero);
                    if (level.game.hasCinematic()) return false;
                    break;
                }
        }
        if (SharedProgress.CanVisitCliff) OpenForVisit(door);
        // Before the first update even a locked gate reports locked=false.
        return !door.isFirstUpdate;
    }
}

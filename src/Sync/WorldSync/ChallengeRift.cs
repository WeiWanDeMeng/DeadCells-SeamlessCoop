using dc.pr;

namespace SeamlessCoop;

// A challenge is a second root (room 0) in the same loaded game. Only its
// actual parent shares the party. Combat, poses and rescues stay map-local.
internal static class ChallengeRift
{
    internal static bool Paired(string? here, string? there, string? parent) =>
        !string.IsNullOrEmpty(parent) && parent != "Challenge" &&
        (here == "Challenge" && there == parent || here == parent && there == "Challenge");

    internal static Level? OtherSide(Level? current, string? destination)
    {
        if (current is not { destroyed: false } || string.IsNullOrEmpty(destination)) return null;
        var here = current.map?.id?.ToString();
        if (here == "Challenge")
        {
            var parent = current.from;
            return current.isSecret && parent is { destroyed: false } &&
                Paired(here, destination, parent.map?.id?.ToString()) &&
                WorldSync.SameRuntimeObject(parent.game, current.game) ? parent : null;
        }

        if (destination != "Challenge" || current.game?.subLevels is not { } layers) return null;
        for (int i = 0; i < layers.length; i++)
            if (layers.getDyn(i) is Level { destroyed: false, isSecret: true } rift &&
                rift.map?.id?.ToString() == destination && rift.from is { destroyed: false } origin &&
                Paired(here, destination, origin.map?.id?.ToString()) &&
                WorldSync.SameRuntimeObject(origin.game, current.game))
                return rift;
        return null;
    }

    // Require repeated down reports across the boundary. A single pre-transfer
    // packet can still be in flight after the party carried a living hero through.
    internal static bool Confirmed(double reportedMs, double silenceMs) =>
        reportedMs >= 650 && silenceMs is >= 0 and <= 2000;
}

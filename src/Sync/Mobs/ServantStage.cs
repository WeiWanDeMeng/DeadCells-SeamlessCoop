namespace SeamlessCoop.Mobs.MobsSynchronization;

// The same Survival and Tactic actors return after drinking a potion.
// Include the event in the reliable STORY key, which is also the key used
// for message coalescing before it reaches the game thread.
internal enum ServantStep { None, First, Weaken, Second, Final }

// Use elapsed cinematic time, so pause, slow motion and a spectator
// waiting on the network cannot advance an otherwise healthy scene.
internal sealed class ServantDeathWait
{
    internal const string Signal = "deathAnim";
    internal enum Action { None, Repair, Release }
    private double _lastProgress = -1;
    private int _furthestFrame = -1;
    private bool _repaired, _released;

    internal Action Observe(double seconds, int deathFrame)
    {
        if (_released || !double.IsFinite(seconds)) return Action.None;
        if (_lastProgress < 0 || deathFrame > _furthestFrame)
        {
            _lastProgress = seconds;
            _furthestFrame = deathFrame;
        }
        if (seconds - _lastProgress < 1) return Action.None;
        if (!_repaired)
        {
            _repaired = true;
            _lastProgress = seconds;
            _furthestFrame = -1;
            return Action.Repair;
        }
        _released = true;
        return Action.Release;
    }
}

internal static class ServantStage
{
    // The chase and arena share one level token. The two short introductions
    // can be missed in flight. The following arena initializes that sister too.
    internal const int Entrance = 1, First = 2, Archer = 3, Second = 4, Blades = 5, Third = 6;

    internal static bool BringsParty(int stage) => stage is Entrance or First or Second or Third;

    internal static bool IsArenaTrigger(string? id) =>
        id == Trigger(First) || id == Trigger(Second) || id == Trigger(Third);

    internal static bool CrossesQueenExit(int plateY, int topY, int exitY) =>
        topY <= exitY && exitY < plateY;

    internal static bool FarOutside(int cx, int cy, int x, int y, int width, int height) =>
        width > 0 && height > 0 &&
        (cx < x - 6 || cy < y - 6 || cx >= x + width + 6 || cy >= y + height + 6);

    internal static int NextEntrance(int local, int announced)
    {
        if (local < 0 || announced <= local || announced > Third) return 0;
        if (announced == local + 1) return announced;
        // The two WATCH frames may coalesce. Always start the fire first.
        if (local == 0 && announced == First) return Entrance;
        return (local, announced) is (First, Second) or (Second, Third) ? announced : 0;
    }

    // Relay the accepted cue before the host finishes its own landing or
    // cinematic. Guests only report the stage they have actually entered.
    internal static int ForPeers(bool host, int local, int pending) =>
        host && NextEntrance(local, pending) != 0 ? pending : local;

    internal static string? Trigger(int stage) => stage switch
    {
        Entrance => "entranceLighthouse",
        First => "startAmazonSurvivalBossFight",
        Archer => "introduceAmazonTactic",
        Second => "startAmazonTacticBossFight",
        Blades => "introduceAmazonBrutal",
        Third => "startAmazonBrutalBossFight",
        _ => null
    };

    internal static string Encode(string kind, ServantStep step) => $"{kind}@{step}";

    internal static string Decode(string kind, out ServantStep step)
    {
        step = ServantStep.None;
        int at = kind.IndexOf('@');
        if (at <= 0 || kind[..at] is not ("AmazonSurvival" or "AmazonTactic" or "AmazonBrutal"))
            return kind;
        step = kind.AsSpan(at + 1) switch
        {
            "First" => ServantStep.First,
            "Weaken" => ServantStep.Weaken,
            "Second" => ServantStep.Second,
            "Final" => ServantStep.Final,
            _ => ServantStep.None
        };
        return step == ServantStep.None ? kind : kind[..at];
    }

    internal static ServantStep Identify(bool first, bool second, bool third, bool sceneStarted, bool weakened)
    {
        if (sceneStarted)
            return third ? ServantStep.Final : second ? ServantStep.Second :
                first ? ServantStep.First : ServantStep.Final;
        return second && weakened ? ServantStep.Weaken : ServantStep.None;
    }
}

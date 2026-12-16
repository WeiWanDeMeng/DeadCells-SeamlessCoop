namespace SeamlessCoop.Mobs.MobsSynchronization;

// The same Survival and Tactic actors return after drinking a potion.
// Include the event in the reliable STORY key, which is also the key used
// for message coalescing before it reaches the game thread.
internal enum ServantStep { None, First, Weaken, Second, Final }

internal static class ServantStage
{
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

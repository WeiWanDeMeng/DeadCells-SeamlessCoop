namespace SeamlessCoop.Mobs.MobsSynchronization;

internal static class EnemyWindup
{
    // Exact native groups observed on ordinary melee, ranged and flying
    // enemies. An attack, transformation or emergence is not a resting pose.
    internal static bool IsWindup(string group) => group is
        "atkLoad" or "atkLoadA" or "atkLoadB" or "idleAtkLoad" or "loadAtk" or
        "idleLoadAtk" or "loadAtkShoot" or "loadAtkMelee" or "SpitLoad" or "idleSpitLoad";

    internal static bool IsLocomotion(string group) => group is "idle" or "walk" or "run" or "fly";

    internal static bool CanResume(string previous, string? current, string next) =>
        previous == current && IsWindup(previous) && IsLocomotion(next);
}

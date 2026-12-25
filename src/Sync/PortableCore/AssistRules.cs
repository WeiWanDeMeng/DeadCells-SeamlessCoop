namespace SeamlessCoop;

// Only gameplay fields travel over the wire. In v35 LevelTrap.get_tmod
// happens to read modeAuto too, so transmit that effect as a trap rule.
internal sealed record AssistRules(
    bool Enabled, bool RevealMap, bool EasyParry, bool EasyTrap, bool SlowerMobs,
    bool LockMimicSpawn, bool SlowerTraps, double EnemyHealth, double EnemyDamage,
    double TrapDamage, int Revision = 0)
{
    internal static readonly AssistRules Default = new(false, false, false, false, false,
        false, false, 1, 1, 1);

    // Keep native slider precision. Rounding a double before callInitLife
    // can change the integral base HP before the tier multiplier runs.
    private static bool Slider(double value) => value is >= .2 and <= 1;
    internal bool Valid => Revision >= 0 && Slider(EnemyHealth) && Slider(EnemyDamage) && Slider(TrapDamage);

    // Preview only. In combat the game already includes Assist Mode in
    // callInitLife before difficulty, elite modifiers and native rounding.
    internal double PreviewPercent(EnemyHealthRules bonus, bool boss, int players) =>
        EnemyHealth * bonus.Percent(boss, players);
}

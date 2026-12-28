using dc.en;
using dc.en.mob;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Both Armored Shrimp variants use the decision-making cooldown for
    // two visual queries. Leave it installed: only the host chooses attacks.
    private static bool ShrimpReplicaLock(BoilerRoom shrimp) =>
        IsClient(LobbySession.NetRef) && !shrimp.destroyed && shrimp.life > 0 &&
        shrimp.getAiLockS() > ClientAiAuthorityLockDurationSeconds / 2;

    private static void InstallShrimpVisuals()
    {
        // The same query advances the individual paw cooldowns. Skipping it
        // pins the claws to the spawn point as the replicated body moves.
        Hook_Mob.canMovePaws += (orig, mob) =>
            orig(mob) || mob is BoilerRoom shrimp && ShrimpReplicaLock(shrimp) &&
            shrimp.delayedVolte == null && !shrimp.hasSkillCharging() && !shrimp.moveBlocked();

        Hook_BoilerRoom.get_targetSprPosY += (orig, shrimp) =>
        {
            double y = orig(shrimp);
            if (shrimp.bodyAnimatedY || !ShrimpReplicaLock(shrimp) || shrimp.hasSkillCharging() ||
                shrimp.isCrawling() || shrimp.moveBlocked() || shrimp._infos?.props is not
                { bounceMagnitude: { } amplitude, bounceFrequence: { } frequency }) return y;

            // The native idle bob is twice as fast while tracking a target.
            // Offset only the sprite. Scripted lunges retain their own tween.
            return y + amplitude * Math.Cos(shrimp.t * frequency * (shrimp.aTarget == null ? 1 : 2));
        };
    }
}

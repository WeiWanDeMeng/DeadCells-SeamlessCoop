using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string GiantSwipe = "@giant:swipe";
    private const string GiantStomp = "@giant:stomp";
    private const string GiantDouble = "@giant:double";
    private const string GiantWave = "@giant:wave";
    private const string GiantRock = "@giant:stalactite";
    private static bool IsGiantImpact(string packet) =>
        packet is GiantSwipe or GiantStomp or GiantDouble or GiantWave;

    // HandBase.onStep, not the old skill release, owns the active hitbox.
    // It can run several times while crossing a single tile. Keep at most
    // one sample per half-cell unless the fist is lingering over a player.
    private sealed class FistContact
    {
        internal string? Kind;
        internal double X, Y, Frame;
    }

    private static readonly ConditionalWeakTable<HandBase, FistContact> FistContacts = new();

    private static bool GiantContact(HandBase hand, string packet)
    {
        if (WorldSession is not { } net || !IsSyncMob(hand)) return true;
        if (!net.IsHost) return IsClientNetworkAttackReplayAllowed(hand);
        var last = FistContacts.GetOrCreateValue(hand);
        double x = GetWorldX(hand), y = GetWorldY(hand), frame = GetCurrentFrame(hand);
        double dx = x - last.X, dy = y - last.Y;
        if (last.Kind != packet || dx * dx + dy * dy >= 144 || frame - last.Frame >= 3)
        {
            (last.Kind, last.X, last.Y, last.Frame) = (packet, x, y, frame);
            TrySendHostMobAttack(hand, packet, false, null);
        }
        return true;
    }

    private static void InstallGiantImpacts()
    {
        // The right fist schedules two shuffled waves in its local landing
        // callback. A replica follows hand snapshots and never reaches it.
        // Relay only the actual drops, so a canceled wave stays canceled.
        Hook_Giant.createStalactite += (orig, giant, x, y) =>
        {
            if (WorldSession is { } net && IsSyncMob(giant))
            {
                if (!net.IsHost && !IsClientNetworkAttackReplayAllowed(giant)) return;
                if (net is { IsHost: true, HasRemote: true } && CanDropRock(giant))
                    TrySendHostMobAttack(giant, GiantRock, false,
                        SkillCell((int)(x / MobFoot.Cell), (int)(y / MobFoot.Cell)));
            }
            orig(giant, x, y);
        };
        Hook_HandBase.checkSwipeDamages += (orig, hand) =>
        {
            if (GiantContact(hand, GiantSwipe)) orig(hand);
        };
        Hook_HandBase.checkStompDamages += (orig, hand, skill) =>
        {
            if (GiantContact(hand, skill?.ToString() == "doubleStomp" ? GiantDouble : GiantStomp))
                orig(hand, skill);
        };
        Hook_HandBase.shockWaveHit += (orig, hand, x, y, power) =>
        {
            if (WorldSession is { } net && IsSyncMob(hand))
            {
                if (net.IsHost)
                    TrySendHostMobAttack(hand, GiantWave, false,
                        SkillCell((int)(x / MobFoot.Cell), (int)(y / MobFoot.Cell)));
                else if (!IsClientNetworkAttackReplayAllowed(hand)) return;
            }
            orig(hand, x, y, power);
        };
    }

    private static bool CanDropRock(Giant giant) =>
        giant is { ready: true, destroyed: false, life: > 0 } &&
        giant._level?.game?.hasCinematic() == false && !OwnsOutro(giant);

    private static void ReceiveGiantRock(Giant giant, NetNode.MobAttack cue)
    {
        if (!CanDropRock(giant) || !IsInHeroRoom(giant) || !DoesLevelMatchCurrentIdentityLocked(giant._level) ||
            !ReadSkillCell(giant, cue.Data, out int x, out int y) || y != giant.combatZoneCYMin ||
            x < giant.combatZoneCXMin || x > giant.combatZoneCXMax) return;
        WithClientNetworkAttackReplayContext(giant, () =>
            giant.createStalactite(x * MobFoot.Cell, y * MobFoot.Cell));
    }

    private static void ReceiveGiantImpact(HandBase hand, NetNode.MobAttack cue)
    {
        if (WorldSession is not { IsHost: false } || hand._level?.fx == null || hand._team == null ||
            hand.life <= 0 || !IsInitializedArenaActor(hand) || !ValidSkillOrigin(hand, cue)) return;
        if (cue.SkillId == GiantWave)
        {
            // All three native slams emit the same secondary wave at cell
            // centres. Let vanilla create the effect, attack and per-hero CD.
            if (!ReadSkillCell(hand, cue.Data, out int x, out int y) ||
                y != hand.giant.combatZoneCYMax ||
                hand.getOldSkillInfos("stomp".AsHaxeString())?.props?.power2 is not { } power) return;
            WithClientNetworkAttackReplayContext(hand, () =>
                hand.shockWaveHit((x + .5) * MobFoot.Cell, y * MobFoot.Cell, power));
            return;
        }
        if (hand is Hand main && Fists.TryGetValue(main, out var state) && state.State.Grounded) return;

        // The two native tests include the actual player's dodge, block,
        // shield response and per-hand cooldown. Never copy damage from
        // another player or run the replica's independently chosen attack.
        var pose = (hand.cx, hand.cy, hand.xr, hand.yr, hand.dir);
        try
        {
            (hand.cx, hand.cy, hand.xr, hand.yr) = MobFoot.FromPixels(cue.X, cue.Y);
            if (cue.Dir is 1 or -1) hand.dir = cue.Dir;
            WithClientNetworkAttackReplayContext(hand, () =>
            {
                if (cue.SkillId == GiantSwipe) hand.checkSwipeDamages();
                else hand.checkStompDamages((cue.SkillId == GiantDouble ? "doubleStomp" : "stomp").AsHaxeString());
            });
        }
        finally { (hand.cx, hand.cy, hand.xr, hand.yr, hand.dir) = pose; }
    }
}

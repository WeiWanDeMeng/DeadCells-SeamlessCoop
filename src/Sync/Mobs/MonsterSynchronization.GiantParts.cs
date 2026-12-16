using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Hand.tryToPreventDeath refills HP immediately. An ordinary health
    // snapshot therefore cannot tell a raised fist from a walkable one.
    private sealed class ReplicaFist
    {
        internal bool Grounded, Platform;
    }

    private static readonly ConditionalWeakTable<Hand, ReplicaFist> Fists = new();

    private static void InstallGiantParts()
    {
        // Eye.fixedUpdate calls prepareLevelUp directly, outside the regular
        // Boss.checkForLevelUp path, even after a lethal hit restores 1 HP.
        Hook_Boss.prepareLevelUp += (orig, boss) =>
        {
            if (boss is Giant && WorldSession is { } net &&
                (!net.IsHost || net.WaitingForBossScene || OwnsOutro(boss))) return;
            orig(boss);
        };
        Hook_Hand.tryToPreventDeath += (orig, hand, attack, hp) =>
        {
            if (WorldSession is not { } net) return orig(hand, attack, hp);
            if (!net.IsHost)
            {
                // Do not let a speculative kill open the eye or start a
                // four-second reset timer before the host accepts the hit.
                MarkSuppressedClientBossDie(hand);
                hand.life = 1;
                return true;
            }
            bool result = orig(hand, attack, hp);
            if (!hand.destroyed) ForceEnemyState(hand);
            return result;
        };
        Hook_Hand.onHandLand += (orig, hand) =>
        {
            orig(hand);
            if (WorldSession is { IsHost: true } && !hand.destroyed) ForceEnemyState(hand);
        };
        Hook_Hand.onRecover += (orig, hand) =>
        {
            orig(hand);
            if (WorldSession is { IsHost: true } && !hand.destroyed) ForceEnemyState(hand);
        };
        Hook_HandBase.canReceiveAttack += (orig, hand, attack) =>
            !(hand is Hand main && WorldSession is { IsHost: false } &&
              Fists.TryGetValue(main, out var state) && state.Grounded) && orig(hand, attack);
        Hook_Eye.popOut += (orig, eye, right) =>
        {
            orig(eye, right);
            if (WorldSession is { IsHost: true } && !eye.destroyed) ForceEnemyState(eye);
        };
        Hook_Eye.popIn += (orig, eye) =>
        {
            orig(eye);
            if (WorldSession is { IsHost: true } && !eye.destroyed) ForceEnemyState(eye);
        };
    }

    internal static string AppendGiantHandState(Hand hand, string payload)
    {
        int state = hand.curAction is GHAction.GH_Grounded ? hand.landed ? 2 : 1 : 0;
        string marker = $"gh:{(hand.right ? 'R' : 'L')}{state}";
        return payload.Length == 0 ? marker : payload + "." + marker;
    }

    internal static void ApplyGiantHandState(Hand hand, string payload)
    {
        if (WorldSession is not { IsHost: false } || hand.giant is not { destroyed: false } giant ||
            !giant.isReady() || OwnsOutro(hand)) return;
        var token = payload.AsSpan(payload.LastIndexOf('.') + 1);
        if (token.Length != 5 || !token.StartsWith("gh:") || token[3] != (hand.right ? 'R' : 'L') ||
            token[4] is < '0' or > '2') return;
        var state = Fists.GetOrCreateValue(hand);
        state.Grounded = token[4] != '0';
        bool platform = token[4] == '2';
        if (platform == state.Platform) return;
        // The host controls motion and eye side separately. Only change
        // collision cells at the local arena's native hand landing marker.
        hand.setCollisions(platform);
        hand.landed = state.Platform = platform;
    }
}

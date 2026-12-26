using System.Globalization;
using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// HandBase.startAction rounds and clamps the centre. Hand.setCollisions
// writes four map cells [centre - 2, centre + 1] and the two climb edges.
internal readonly record struct GiantFistState(bool Grounded, int PlatformX)
{
    internal static bool TryRead(string payload, bool right, int minX, int maxX, out GiantFistState state)
    {
        state = default;
        var token = payload.AsSpan(payload.LastIndexOf('.') + 1);
        if (token.Length < 5 || !token.StartsWith("gh:") || token[3] != (right ? 'R' : 'L')) return false;
        if (token[4..] is "0") return true;
        if (token[4..] is "1")
        {
            state = new(true, 0);
            return true;
        }
        if (!token[4..].StartsWith("2:") ||
            !int.TryParse(token[6..], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
            x < 2 || x < minX + 2 || x > maxX - 3) return false;
        state = new(true, x);
        return true;
    }

    internal static bool SharesEdge(int x, int other) =>
        x > 0 && other > 0 && Math.Abs(x - other) <= 4;
}

public partial class MobsSynchronization
{
    // Hand.tryToPreventDeath refills HP immediately. An ordinary health
    // snapshot therefore cannot tell a raised fist from a walkable one.
    private sealed class ReplicaFist
    {
        internal GiantFistState State;
    }

    private static readonly ConditionalWeakTable<Hand, ReplicaFist> Fists = new();

    private static void InstallGiantParts()
    {
        InstallGiantImpacts();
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
        Hook_Hand.setCollisions += (orig, hand, enabled) =>
        {
            orig(hand, enabled);
            if (enabled || WorldSession is not { } net ||
                hand.giant is not { destroyed: false } giant) return;
            // The native tiles have no reference count. An overlapping fist
            // must keep its floor and ledges after the first one recovers.
            var other = hand.right ? giant.leftHand : giant.rightHand;
            if (other is not { destroyed: false, landed: true } ||
                !GiantFistState.SharesEdge(hand.groundedCX, other.groundedCX)) return;
            if (net.IsHost ? other.curAction is not GHAction.GH_Grounded :
                !Fists.TryGetValue(other, out var active) || active.State.PlatformX == 0) return;
            orig(other, false);
            orig(other, true);
        };
        Hook_HandBase.canReceiveAttack += (orig, hand, attack) =>
            !(hand is Hand main && WorldSession is { IsHost: false } &&
              Fists.TryGetValue(main, out var state) && state.State.Grounded) && orig(hand, attack);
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
        if (state == 2) marker += ":" + hand.groundedCX.ToString(CultureInfo.InvariantCulture);
        return payload.Length == 0 ? marker : payload + "." + marker;
    }

    internal static void ApplyGiantHandState(Hand hand, string payload)
    {
        if (WorldSession is not { IsHost: false } || hand.giant is not { destroyed: false } giant ||
            !giant.isReady() || OwnsOutro(hand)) return;
        if (!GiantFistState.TryRead(payload, hand.right, giant.combatZoneCXMin, giant.combatZoneCXMax, out var next) ||
            hand._level?.map is not { } map || giant.combatZoneCYMax < 7 ||
            giant.combatZoneCYMax > map.hei || next.PlatformX >= map.wid - 2) return;
        SetGiantPlatform(hand, Fists.GetOrCreateValue(hand), next);
    }

    private static void RetireGiantPlatform(Hand? hand)
    {
        if (hand is { destroyed: false, _level.map: not null } && Fists.TryGetValue(hand, out var replica))
            SetGiantPlatform(hand, replica, default);
    }

    internal static void ClearSavedPlatform(Hand hand)
    {
        // The map contains the old floor even before the first gh: update.
        // A platform already pinned by the new host snapshot is current.
        var replica = Fists.GetOrCreateValue(hand);
        if (replica.State.PlatformX != 0) return;
        replica.State = new(true, hand.groundedCX);
        SetGiantPlatform(hand, replica, default);
    }

    private static void SetGiantPlatform(Hand hand, ReplicaFist replica, GiantFistState next)
    {
        int previous = replica.State.PlatformX;
        replica.State = next;
        if (previous == next.PlatformX) return;
        // setCollisions reads groundedCX for the floor, cx for the ledges.
        // Remove both at the old location before accepting a new one.
        if (previous != 0)
        {
            int x = hand.cx;
            hand.cx = hand.groundedCX = previous;
            try { hand.setCollisions(false); }
            finally { hand.cx = x; }
        }
        hand.landed = next.PlatformX != 0;
        if (PinGiantPlatform(hand)) hand.setCollisions(true);
    }

    private static bool PinGiantPlatform(Hand hand)
    {
        if (!Fists.TryGetValue(hand, out var replica) || replica.State.PlatformX == 0 ||
            hand.giant is not { destroyed: false } giant || !giant.isReady()) return false;
        hand.groundedCX = hand.cx = replica.State.PlatformX;
        hand.cy = giant.combatZoneCYMax - 1;
        hand.xr = 0;
        hand.yr = 1;
        hand.dx = hand.dy = hand.bdx = hand.bdy = 0;
        return true;
    }
}

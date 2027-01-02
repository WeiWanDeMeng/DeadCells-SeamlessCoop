using System.Globalization;
using dc.en.gr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Ghost;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;

namespace SeamlessCoop;

// An egg can explode between two pose samples. Never infer an explosion
// from a missing pose (recall, expiry, disconnect or a room change).
internal readonly record struct EggBurst(int X, int Y)
{
    internal const string Prefix = "__sc_egg,";

    internal string Pack() => FormattableString.Invariant($"{Prefix}{X},{Y}");

    internal static bool TryRead(NetNode.RemoteAttack attack, int map, int room, out EggBurst burst)
    {
        burst = default;
        if (map <= 0 || room < 0 || attack.Slot != -1 || attack.PermanentId != map ||
            attack.Ammo != room || attack.Action != RemoteAttackAction.Attack ||
            attack.Kind is not { Length: <= 24 } text || !text.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var pair = text.AsSpan(Prefix.Length);
        int separator = pair.IndexOf(',');
        if (separator < 1 ||
            !int.TryParse(pair[..separator], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x) ||
            !int.TryParse(pair[(separator + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int y) ||
            x is < -100000 or > 100000 || y is < -100000 or > 100000) return false;
        burst = new(x, y);
        return true;
    }
}

public partial class WorldSync
{
    internal static void InstallEggVisuals()
    {
        Hook_ChickenGrenade.explosion += (orig, egg, grenade, a, b, c, d) =>
        {
            orig(egg, grenade, a, b, c, d);
            if (KingWeaponSupport.IsInKingContext || _net is not { IsAlive: true, HasRemote: true } net ||
                Instance is not { } world) return;
            try
            {
                if (IsMainLevelTransitionActive || ActiveRoomToken < 0 || me == null ||
                    !SameRuntimeObject(egg.parentHero, me) || !SameRuntimeObject(egg._level, me._level)) return;
                int map = MobSync.ComputeLevelIdentityToken(me._level);
                if (map <= 0) return;
                // Original FxEgg artwork is offset from the grenade's world position.
                var burst = new EggBurst((int)Math.Round((egg.cx + egg.xr - 0.35) * 24),
                    (int)Math.Round((egg.cy + egg.yr - 2.4) * 24));
                net.SendAttack(burst.Pack(), -1, map, ActiveRoomToken);
            }
            catch (Exception ex) { world.LogVisualSyncFailureOnce("egg-send", ex); }
        };
    }

    private bool HandleRemoteEggBurst(NetNode.RemoteAttack attack, int localId)
    {
        if (attack.Kind?.StartsWith(EggBurst.Prefix, StringComparison.Ordinal) != true) return false;
        try
        {
            if (me?._level is not { fx: { } fx } level || attack.Id == localId ||
                IsRemoteKingTransitionActive || !IsInLocalRoom(attack.Id) ||
                !EggBurst.TryRead(attack, MobSync.ComputeLevelIdentityToken(level), ActiveRoomToken, out var burst))
                return true;
            fx.playAnimOld("FxEgg".AsHaxeString(), burst.X, burst.Y, 1, null, null, null, Ref<bool>.Null);
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("egg-receive", ex); }
        return true;
    }
}

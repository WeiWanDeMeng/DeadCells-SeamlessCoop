using System.Globalization;
using dc.en;
using dc.en.mob;
using dc.pr;

namespace SeamlessCoop.Mobs.MobsSynchronization;

// A raised enemy gets a new life, registry ID and death settlement. Keep the
// original ID only as evidence of which visual soul the host consumed.
internal static class RaisedSpawn
{
    internal const string Marker = "!raise:";
    internal static string Tag(int source, string type) => FormattableString.Invariant($"{Marker}{source}:{type}");

    internal static bool TryRead(ref NetNode.MobRegistryEntry entry, out int source)
    {
        source = 0;
        var tag = entry.Type;
        if (!entry.HostSpawn || !tag.StartsWith(Marker, StringComparison.Ordinal)) return false;
        int end = tag.IndexOf(':', Marker.Length);
        if (end < 0 || !int.TryParse(tag.AsSpan(Marker.Length, end - Marker.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out source) || source <= 0 || source == entry.NetId) return false;
        var type = tag[(end + 1)..];
        var kind = type.StartsWith(EarlyMobDeaths<object>.Marker, StringComparison.Ordinal)
            ? type[EarlyMobDeaths<object>.Marker.Length..] : type;
        if (string.IsNullOrWhiteSpace(kind) || kind.StartsWith('!')) return false;
        entry = new(entry.NetId, entry.Generation, type, entry.X, entry.Y, entry.SummonerId, entry.Elite,
            entry.HostSpawn, entry.Room, entry.FullCount, entry.CampCells);
        return true;
    }
}

public partial class MobsSynchronization
{
    // onDie can recursively kill other actors. Capture the source before
    // native unregistration and restore it when each nested call returns.
    [ThreadStatic] private static int _soulSource;
    private static readonly Dictionary<int, NecromancySpot?> SoulSpots = new();

    private static void InstallNecromancyHooks()
    {
        Hook_NecromancySpot.init += (orig, spot) =>
        {
            orig(spot);
            if (_soulSource <= 0) return;
            if (SoulSpots.TryGetValue(_soulSource, out var prior) && prior == null)
                RemoveSoul(spot, false);
            else
                SoulSpots[_soulSource] = spot;
        };

        Hook_NecromancySpot.canStartNecromancy += (orig, spot) =>
        {
            if (spot.destroyed || spot.cd?.fastCheck == null) return false;
            if (spot.isOnScreen || WorldSession is not { IsHost: true } ||
                !MultiplayerSettingsStorage.EnableMobsSync || !NearRemoteSoul(spot)) return orig(spot);
            // Keep both native cooldowns and the activator check. Only the
            // camera test changes, for the duration of the eligibility query.
            spot.isOnScreen = true;
            try { return orig(spot); }
            finally { spot.isOnScreen = false; }
        };

        // getReviveTarget rolls locally, both when preparing and at charge
        // start. Return null on replicas so they keep the cast animation but
        // never awaken a different body or add it to revivedEntities.
        Hook_BootlegBase.activateByNecromant += (orig, body, caster) =>
        {
            if (WorldSession is { IsHost: false } && MultiplayerSettingsStorage.EnableMobsSync) return null!;
            var raised = orig(body, caster);
            if (raised != null && WorldSession is { IsHost: true } && IsSyncMob(body))
                ForceEnemyState(body); // existing body, sent by AppendAmbush
            return raised;
        };

        Hook_NecromancySpot.activateByNecromant += (orig, spot, caster) =>
        {
            if (WorldSession is { IsHost: false } && MultiplayerSettingsStorage.EnableMobsSync) return null!;
            var child = orig(spot, caster);
            if (child is Mob mob && IsHost(LobbySession.NetRef))
            {
                int source = 0;
                foreach (var pair in SoulSpots)
                    if (WorldSync.SameRuntimeObject(pair.Value, spot)) { source = pair.Key; break; }
                if (source > 0) SoulSpots.Remove(source);
                MarkHostSummon(mob, caster, raisedFrom: source);
            }
            return child;
        };
    }

    private static bool NearRemoteSoul(NecromancySpot spot)
    {
        var view = spot._level?.viewport ?? WorldSync.me?._level?.viewport;
        var dx = view is { wid: > 0 } ? (view.wid >> 1) + spot.onScreenPadding : HostRemoteActivationRangeXPx;
        var dy = view is { hei: > 0 } ? (view.hei >> 1) + spot.onScreenPadding : HostRemoteActivationRangeYPx;
        foreach (var player in s_hostRemoteActivationPlayers)
            if (player is { destroyed: false, life: > 0, _targetable: true } &&
                WorldSync.SameRuntimeObject(player._level, spot._level) &&
                Math.Abs(GetWorldX(spot) - GetWorldX(player)) <= dx &&
                Math.Abs(GetWorldY(spot) - spot.hei * .5 - GetWorldY(player) + player.hei * .5) <= dy)
                return true;
        return false;
    }

    // The host can be in a side room while a guest fights in the main
    // level. Advance only the nearby souls on that suspended layer.
    private static void StepRemoteSouls(Level here)
    {
        foreach (var spot in SoulSpots.Values)
            if (spot is { destroyed: false, _level.fx: not null, cd.fastCheck: not null } &&
                !WorldSync.SameRuntimeObject(spot._level, here) && NearRemoteSoul(spot))
                spot.preUpdate();
    }

    private static void ConsumeRaisedSoul(int source, int raised)
    {
        // Registration may precede local onDie, or be repeated in a full
        // registry. A raised enemy itself cannot leave another soul (79).
        SoulSpots.TryGetValue(source, out var spot);
        SoulSpots.TryGetValue(raised, out var late);
        SoulSpots[source] = null;
        SoulSpots[raised] = null;
        if (spot != null) RemoveSoul(spot, true);
        if (late != null) RemoveSoul(late, false);
    }

    private static void RemoveSoul(NecromancySpot spot, bool effects)
    {
        if (spot.destroyed) return;
        if (effects && spot.isOnScreen && WorldSync.SameRuntimeObject(spot._level, WorldSync.me?._level))
            spot._level?.fx?.risingMob(GetWorldX(spot), GetWorldY(spot), .5, 14305573, 1501552);
        if (spot.smallSoul is { destroyed: false } soul) soul.destroy();
        spot.destroy();
    }
}

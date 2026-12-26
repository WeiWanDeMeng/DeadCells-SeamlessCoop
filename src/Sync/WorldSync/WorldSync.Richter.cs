using dc;
using dc.tool;
using ModCore.Utilities;

namespace SeamlessCoop;

public partial class WorldSync
{
    // Both RichterCastleExit and RichterDeath reload a save. A guest's disk slot
    // belongs to a different world. Hand the normal reader its own castle
    // from memory. Co-op guests can also recover it after a process exit.
    private static NetNode? s_richterOwner;
    private static byte[]? s_richterCastle;
    private static int[]? s_richterEnemies;
    private static string? s_richterOrigin;
    private static string? s_richterDestination;
    internal static bool ReturningFromRichterDefeat => Instance?._defeat is { Richter: true };

    internal static bool EnsureRichterReturn(NetNode net, RunCopy local)
    {
        if (!ReferenceEquals(s_richterOwner, net) || net.IsHost || local.Image.Hosted ||
            local.Image.Owner != net.Account || local.Image.Level != s_richterOrigin) return false;
        if (local.Image.Downed || local.Image.Character != null || local.Image.ExitSequence != net.LastExitSequence)
            return false;
        s_richterCastle = local.Native;
        return true;
    }

    internal static void ClearRichterReturn()
    {
        s_richterOwner = null;
        s_richterCastle = null;
        s_richterEnemies = null;
        s_richterOrigin = null;
        s_richterDestination = null;
    }

    internal static void BeginRichterVisit(NetNode session, string origin)
    {
        ClearRichterReturn();
        s_richterOwner = session;
        s_richterOrigin = origin;
        // This is a round trip to the very same native castle. An offline
        // guest still knows each living actor by its pre-visit network id.
        if (session.IsHost && MultiplayerSettingsStorage.EnableMobsSync && dc.pr.Game.Class.ME is { } game)
            s_richterEnemies = Mobs.MobsSynchronization.MobsSynchronization.SaveBindings(game);
    }

    // Main.writeSave can defer the save until the next frame. Accept only
    // the first full save still belonging to the committed entry's castle.
    private static bool NeedsRichterCheckpoint(User user) =>
        s_richterOwner is { IsAlive: true, IsHost: false } &&
        ReferenceEquals(s_richterOwner, LobbySession.NetRef) &&
        s_richterCastle == null && s_richterDestination == null &&
        s_richterOrigin != null && user.mainGameData?.mainLevel?.ToString() == s_richterOrigin;

    internal static void BeginRichterReturn(NetNode session, string? destination)
    {
        if (!session.IsHost && (!ReferenceEquals(session, s_richterOwner) || s_richterCastle == null)) return;
        s_richterDestination = destination;
    }

    internal static byte[]? TakeRichterReturn()
    {
        if (s_richterDestination == null || !ReferenceEquals(s_richterOwner, LobbySession.NetRef) ||
            s_richterOwner is not { IsAlive: true, IsHost: false }) return null;
        var snapshot = s_richterCastle;
        s_richterCastle = null;
        s_richterOwner = null;
        Instance?.Logger.Information("[Richter] Resuming guest castle from memory ({Length} bytes)", snapshot?.Length);
        return snapshot;
    }

    private void CaptureRichterReturn(User user)
    {
        s_richterCastle = _Save.s_genSave(user, false).AsSpan().ToArray();
        RunResume.KeepRichterReturn(s_richterOwner, s_richterOrigin, s_richterCastle);
        Logger.Information("[Richter] Guest checkpoint at {Level} ({Length} bytes)",
            user.mainGameData?.mainLevel?.ToString(), s_richterCastle.Length);
    }
}

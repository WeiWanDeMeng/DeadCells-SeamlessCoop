using dc;
using dc.tool;
using ModCore.Utilities;

namespace SeamlessCoop;

public partial class WorldSync
{
    // The native RichterCastleExit reloads a save. A guest's disk slot
    // belongs to a different world. Keep this return point in memory only
    // and hand it to the normal reader for the committed return trip.
    private static NetNode? s_richterOwner;
    private static byte[]? s_richterCastle;
    private static string? s_richterDestination;
    [ThreadStatic] internal static bool EnteringRichter;

    internal static void ClearRichterReturn()
    {
        s_richterOwner = null;
        s_richterCastle = null;
        s_richterDestination = null;
    }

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

    private void CaptureRichterReturn(User user, NetNode session)
    {
        ClearRichterReturn();
        s_richterCastle = _Save.s_genSave(user, false).AsSpan().ToArray();
        s_richterOwner = session;
        Logger.Information("[Richter] Guest checkpoint at {Level} ({Length} bytes)",
            user.mainGameData?.mainLevel?.ToString(), s_richterCastle.Length);
    }
}

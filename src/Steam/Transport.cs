using Steamworks;

namespace SeamlessCoop;

internal readonly record struct SteamPacket(ulong RemoteSteamId, int Channel, string Payload);
internal readonly record struct SteamSendQueue(int Bytes, int Packets, bool Relayed);

internal interface ISteamP2PBridge : IDisposable
{
    bool IsRunning { get; }
    SteamConnect.HostLobbyResult? HostLobbyResult { get; }
    ulong LocalSteamId { get; }
    bool TrySend(ulong steamId, EP2PSend sendType, int channel, byte[] payload, out string error);
    bool TryClosePeer(ulong steamId);
    bool TrySetRichPresence(string key, string value, out string error);
    bool TryClearRichPresence(out string error);
    bool TryReadPacket(out SteamPacket packet);
    bool TryReadWarning(out string warning);
    bool TryReadSessionFail(out ulong steamId);
    SteamSendQueue? ReadSendQueue(ulong steamId) => null;
}

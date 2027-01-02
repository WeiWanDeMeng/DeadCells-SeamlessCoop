using SeamlessCoop;
using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private readonly PendingQueue<WorldSpawnPulse> _pendingWorldSpawns = new(PendingInteractionLimit);
    // One complete plan per floor, including empty side rooms in Stilt Village.
    private const int PendingSpawnSiteLimit = 32;
    private readonly PendingQueue<SpawnSites> _pendingSpawnSites = new(PendingSpawnSiteLimit);

    private bool TryQueueWorldSpawn(string line, int? senderId)
    {
        if (line.StartsWith("SCSTORY|", StringComparison.Ordinal)) { ReceiveStoryWatch(line, senderId); return true; }
        if (line.StartsWith(SpawnSites.Prefix, StringComparison.Ordinal))
        {
            if (_role == NetRole.Client && senderId is null or 1 && SpawnSites.TryRead(line, out var plan))
                lock (_sync) _pendingSpawnSites.AddBounded(plan, PendingSpawnSiteLimit);
            return true;
        }
        if (!line.StartsWith("SCWORLD|", StringComparison.Ordinal)) return false;
        // A guest can request an existing encounter. Only the host confirms it.
        if ((_role == NetRole.Host ? CoopParty.IsGuest(senderId ?? 0) : senderId is null or 1) &&
            line.Length <= 52 && WorldSpawnPulse.TryParse(line[8..], out var pulse) &&
            (_role == NetRole.Host
                ? pulse.Cell.Kind is not (WorldSpawnKind.CastleCleared or WorldSpawnKind.TempleSwitch)
                : pulse.Cell.Kind != WorldSpawnKind.RequestSites))
        {
            lock (_sync) _pendingWorldSpawns.AddBounded(pulse, PendingInteractionLimit);
        }
        return true;
    }

    internal bool TryConsumeWorldSpawns(out List<WorldSpawnPulse> pulses) =>
        TryConsumePending(_pendingWorldSpawns, out pulses);

    internal bool TryConsumeSpawnSites(out List<SpawnSites> plans) =>
        TryConsumePending(_pendingSpawnSites, out plans);

    internal void SendSpawnSites(SpawnSites plan)
    {
        if (IsHost && HasAnyConnection()) SendRaw(plan.Pack());
    }

    internal void SendWorldSpawn(WorldSpawnPulse pulse)
    {
        if (HasAnyConnection()) SendRaw(pulse.Pack());
    }
}

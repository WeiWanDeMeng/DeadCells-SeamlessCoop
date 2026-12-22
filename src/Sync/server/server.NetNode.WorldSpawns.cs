using SeamlessCoop;
using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private readonly PendingQueue<WorldSpawnPulse> _pendingWorldSpawns = new(PendingInteractionLimit);

    private bool TryQueueWorldSpawn(string line, int? senderId)
    {
        if (line.StartsWith("SCSTORY|", StringComparison.Ordinal)) { ReceiveStoryWatch(line, senderId); return true; }
        if (!line.StartsWith("SCWORLD|", StringComparison.Ordinal)) return false;
        // A guest can request an existing encounter. Only the host confirms it.
        if ((_role == NetRole.Host ? CoopParty.IsGuest(senderId ?? 0) : senderId is null or 1) &&
            line.Length <= 52 && WorldSpawnPulse.TryParse(line[8..], out var pulse) &&
            !(_role == NetRole.Host && pulse.Cell.Kind == WorldSpawnKind.CastleCleared))
        {
            lock (_sync) _pendingWorldSpawns.AddBounded(pulse, PendingInteractionLimit);
        }
        return true;
    }

    internal bool TryConsumeWorldSpawns(out List<WorldSpawnPulse> pulses) =>
        TryConsumePending(_pendingWorldSpawns, out pulses);

    internal void SendWorldSpawn(WorldSpawnPulse pulse)
    {
        if (HasAnyConnection()) SendRaw(pulse.Pack());
    }
}

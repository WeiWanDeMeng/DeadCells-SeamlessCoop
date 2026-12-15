using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private readonly PendingQueue<PylonHit> _pylonHits = new(PendingInteractionLimit);

    internal bool TryConsumePylonHits(out List<PylonHit> hits) =>
        TryConsumePending(_pylonHits, out hits);

    internal void SendPylonHit(PylonHit hit)
    {
        if (!IsHost && HasAnyConnection()) SendRaw(hit.Pack());
    }
}

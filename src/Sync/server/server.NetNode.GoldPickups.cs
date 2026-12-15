using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private readonly PendingQueue<GoldPickup> _goldPickups = new(PendingInteractionLimit);

    internal bool TryConsumeGoldPickups(out List<GoldPickup> pickups) =>
        TryConsumePending(_goldPickups, out pickups);

    internal void SendGoldPickup(GoldPickup pickup)
    {
        if (!IsHost && HasAnyConnection()) SendRaw(pickup.Pack());
    }
}

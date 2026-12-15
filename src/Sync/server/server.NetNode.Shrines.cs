using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private readonly PendingQueue<ShrinePulse> _pendingShrines = new(PendingInteractionLimit);

    internal bool TryConsumeShrines(out List<ShrinePulse> pulses) =>
        TryConsumePending(_pendingShrines, out pulses);

    internal void SendShrine(ShrinePulse pulse)
    {
        if (HasAnyConnection()) SendRaw(pulse.Pack());
    }
}

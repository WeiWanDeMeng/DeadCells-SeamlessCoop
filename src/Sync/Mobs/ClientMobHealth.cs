namespace SeamlessCoop.Mobs.MobsSynchronization;

// MOBSTATE is ordered. Within one batch a later HP-only delta may omit
// the last explicit effect / boss phase. "~" is an explicit removal.
internal readonly record struct MobBatchMetadata(NetNode.MobAnimation Animation, string? WireState)
{
    internal MobBatchMetadata Include(in NetNode.MobStateSnapshot state) =>
        new(Animation.Merge(new(state.AnimPayload, state.Time)),
            string.IsNullOrEmpty(state.StatePayload) ? WireState : state.StatePayload);

    internal NetNode.MobStateSnapshot Complete(in NetNode.MobStateSnapshot last, string? cachedType) =>
        last with
        {
            Type = string.IsNullOrWhiteSpace(last.Type) ? cachedType ?? string.Empty : last.Type,
            StatePayload = WireState ?? last.StatePayload ?? string.Empty
        };
}

// A short-lived drawing hint for a nonlethal hit. Never use the hint as HP
// for combat, death, execution thresholds, or the next outgoing hit.
internal readonly record struct MobBarPreview(int From, int To, int Max, long Until)
{
    internal bool Applies(ClientMobHealth host, long now) =>
        To > 0 && To < From && From <= Max && host.Life == From &&
        host.MaxLife == Max && now < Until;
}

// Only reliable host messages write this value. An older position can carry
// the newest HP, and a later phase transition can legitimately restore life.
internal readonly record struct ClientMobHealth(int Life, int MaxLife, long Order)
{
    // Hits and states are consumed in separate batches. Keep life and its
    // denominator together even when the older batch is processed last.
    internal ClientMobHealth WithState(in NetNode.MobStateSnapshot state) =>
        state.HealthOrder < Order
            ? this
            : new(state.Life, state.MaxLife, state.HealthOrder);

    internal bool TryHit(in NetNode.MobHit hit, int fallbackMax, out ClientMobHealth result)
    {
        result = this;
        if (hit.HealthOrder < Order) return false;
        int max = hit.HostMaxLife > 0 ? hit.HostMaxLife : MaxLife > 0 ? MaxLife : fallbackMax;
        result = new(Math.Max(0, hit.Hp), Math.Max(hit.Hp, max), hit.HealthOrder);
        return true;
    }
}

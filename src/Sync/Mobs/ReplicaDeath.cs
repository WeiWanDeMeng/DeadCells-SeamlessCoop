using System;

namespace SeamlessCoop.Mobs.MobsSynchronization;

internal enum DeathCredit { Personal, NoCurse, WorldOnly }

// Captured on the first confirmation, even if the native actor has not bound
// yet. A later packet may supply the loot cell but cannot change who was there.
internal readonly record struct DeathObservation(int HeroRoom, bool Cursed, (int X, int Y)? Loot = null)
{
    internal int KillerSeat { get; init; }
    internal bool HasConfirmation { get; init; }
    private bool CurseOnConfirmation { get; init; }
    internal DeathObservation WithConfirmation(NetNode.MobDie die) =>
        WithLoot(die.X, die.Y) with
        {
            HasConfirmation = true, KillerSeat = KillerSeat > 0 ? KillerSeat : die.KillerSeat,
            Cursed = Cursed || CurseOnConfirmation, CurseOnConfirmation = false
        };

    // The host confirms a Sore Loser kill before this death. Only the
    // subsequent reliable confirmation can authorize a reduction.
    internal DeathObservation AfterSoreLoser() =>
        HasConfirmation || Cursed ? this : this with { CurseOnConfirmation = true };

    internal DeathCredit ForRoom(int room) =>
        room < 0 || HeroRoom != room ? DeathCredit.WorldOnly :
        Cursed ? DeathCredit.Personal : DeathCredit.NoCurse;

    // A distant kill may wait until the player comes back into range.
    // Keep its loot and kill credit, but never spend it on the next curse.
    internal static void EndCurse<T>(Dictionary<int, ReplicaDeath<T>> pending,
        Dictionary<int, DeathObservation> unbound) where T : class
    {
        foreach (var death in pending.Values)
            death.Observation = death.Observation with { Cursed = false, CurseOnConfirmation = false };
        foreach (var (id, observation) in unbound)
            if (observation.Cursed) unbound[id] = observation with { Cursed = false };
    }

    internal DeathObservation WithLoot(double x, double y)
    {
        if (Loot != null || !(x >= 0 && x < 1e7 && y >= 0 && y < 1e7)) return this;
        return this with { Loot = ((int)(x / MobFoot.Cell), (int)(y / MobFoot.Cell)) };
    }
}

// Bound to one host ID for the current level. A second proxy for the same
// native mob can enter the reward path, a replacement using its ID cannot.
internal sealed class ReplicaDeath<T>(int id, T actor, Func<T, T, bool> sameActor) where T : class
{
    internal int Id { get; } = id;
    internal T Actor { get; } = actor;
    internal double? AttemptedAt { get; set; }
    internal DeathObservation Observation { get; set; } = new(-1, false);
    internal bool LootPlaced { get; set; }
    internal long CreditDeadline { get; init; }
    internal bool WaitingForCredit(long now) => !Observation.HasConfirmation && now < CreditDeadline;
    private bool _entered;

    internal bool Matches(T candidate) => ReferenceEquals(Actor, candidate) || sameActor(Actor, candidate);

    internal bool TryEnterNative(T candidate)
    {
        if (_entered || !AttemptedAt.HasValue || !Matches(candidate)) return false;
        _entered = true;
        return true;
    }
}

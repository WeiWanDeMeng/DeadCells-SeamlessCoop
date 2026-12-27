using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class ReplicaDeathTests
{
    private sealed record Proxy(int Native, int X, int Y);

    [Theory]
    [InlineData(0, 7)]
    [InlineData(7, 0)]
    [InlineData(7, 8)]
    [InlineData(-1, -1)]
    public void DelayedDeathDoesNotCreditALaterVisitor(int playerRoom, int mobRoom)
    {
        var actor = new Proxy(41, 32, 90);
        var death = new ReplicaDeath<Proxy>(51, actor, (a, b) => a.Native == b.Native)
        {
            Observation = new(playerRoom, true),
            AttemptedAt = 17
        };
        // Zero HP preceded MOBDIE. A repeat after a room change cannot
        // relocate this drop, award a kill or spend a newly acquired curse.
        death.Observation = death.Observation.WithLoot(252, 132).WithLoot(12, 36);
        Assert.Equal((10, 5), death.Observation.Loot!.Value);
        Assert.Equal(DeathCredit.WorldOnly, death.Observation.ForRoom(mobRoom));
        Assert.True(death.TryEnterNative(actor));
        Assert.False(death.TryEnterNative(actor));
    }

    [Fact]
    public void SameRoomKillsCreditOnlyAnExistingCurse()
    {
        Assert.Equal(DeathCredit.Personal, new DeathObservation(0, true).ForRoom(0));
        Assert.Equal(DeathCredit.Personal, new DeathObservation(9, true).ForRoom(9));
        Assert.Equal(DeathCredit.NoCurse, new DeathObservation(9, false).ForRoom(9));
        Assert.Null(new DeathObservation(0, true).WithLoot(double.NaN, -10).Loot);
    }

    [Fact]
    public void ReliableKillOrderWinsOverSimultaneousZeroHealthSamples()
    {
        var zero = new DeathObservation(0, false);
        var kill = new NetNode.MobDie(1, 51, 252, 132, 37, killerSeat: 3);
        Assert.Equal(DeathCredit.NoCurse, zero.WithConfirmation(kill).AfterSoreLoser().ForRoom(0));
        var waiting = zero.AfterSoreLoser();
        Assert.Equal(DeathCredit.NoCurse, waiting.ForRoom(0));
        var confirmed = waiting.WithConfirmation(kill);
        Assert.Equal(DeathCredit.Personal, confirmed.ForRoom(0));
        Assert.Equal(DeathCredit.WorldOnly, confirmed.ForRoom(1));
        var pending = new Dictionary<int, ReplicaDeath<Proxy>>
        {
            [51] = new(51, new(41, 32, 90), ReferenceEquals) { Observation = waiting }
        };
        DeathObservation.EndCurse(pending, []);
        Assert.Equal(DeathCredit.NoCurse, pending[51].Observation.WithConfirmation(kill).ForRoom(0));
    }

    [Fact]
    public void DistantKillsCannotPayDownTheNextCurse()
    {
        var first = new DeathObservation(0, true).WithConfirmation(new(1, 51, 252, 132, 37, killerSeat: 3));
        var pending = new Dictionary<int, ReplicaDeath<Proxy>>
        {
            [51] = new(51, new(41, 32, 90), ReferenceEquals) { Observation = first }
        };
        var early = new Dictionary<int, DeathObservation> { [52] = first, [53] = new(7, true) };
        DeathObservation.EndCurse(pending, early);
        var later = early[52].WithConfirmation(new(1, 52, 12, 36, 37));
        Assert.Equal(DeathCredit.NoCurse, pending[51].Observation.ForRoom(0));
        Assert.Equal(first with { Cursed = false }, later);
        Assert.Equal(DeathCredit.WorldOnly, early[53].ForRoom(0));
        Assert.Equal(DeathCredit.NoCurse, early[53].ForRoom(7));
    }

    [Fact]
    public void NativeRewardCallbackMayUseAnotherProxyButOnlyOnce()
    {
        var actor = new Proxy(41, 32, 90);
        var alias = actor with { };
        var death = new ReplicaDeath<Proxy>(51, actor, (a, b) => a.Native == b.Native);
        Assert.NotSame(actor, alias);
        Assert.True(death.Matches(alias));
        Assert.False(death.TryEnterNative(alias));
        death.AttemptedAt = 0;
        Assert.True(death.TryEnterNative(alias));
        Assert.False(death.TryEnterNative(actor));
        Assert.False(death.TryEnterNative(alias));
    }

    [Fact]
    public void AnotherActorAtTheSameCellCannotConsumeTheClaim()
    {
        var actor = new Proxy(41, 32, 90);
        var death = new ReplicaDeath<Proxy>(51, actor, (a, b) => a.Native == b.Native) { AttemptedAt = 42 };
        Assert.False(death.TryEnterNative(actor with { Native = 42 }));
        Assert.True(death.TryEnterNative(actor));
    }
}

using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;
using Perks = NetNode.ExecutionPerks;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class CollectorFightTests
{
    [Fact]
    public void AReturnReleasesOnlyTheWaitingReplicaOfThatVisit()
    {
        Assert.Null(CollectorFight.ReturnState(0, false));
        Assert.Null(CollectorFight.ReturnState(2, true));
        var returned = CollectorFight.ReturnState(2, false)!;
        Assert.True(CollectorFight.MatchesReturn(returned, 2, true));
        Assert.False(CollectorFight.MatchesReturn(returned, 2, false));
        Assert.False(CollectorFight.MatchesReturn(returned, 1, true));
        Assert.False(CollectorFight.MatchesReturn(returned, 3, true));
        Assert.False(CollectorFight.MatchesReturn("cf:drop:5", 5, true));
        Assert.False(CollectorFight.MatchesReturn("cf:back:2e1", 2, true));
    }

    [Fact]
    public void AFullSnapshotCarriesTheDroppedFlaskOnlyAfterTheRoomSwitch()
    {
        Assert.Null(CollectorFight.DropState(3, 4, false));
        Assert.Null(CollectorFight.DropState(4, 5, true));
        Assert.Null(CollectorFight.DropState(4, 3, false));
        Assert.Equal(6, CollectorFight.ReadDropState(CollectorFight.DropState(4, 6, false)!));
        Assert.Equal(0, CollectorFight.ReadDropState("cf:drop:3"));
        Assert.Equal(0, CollectorFight.ReadDropState("cf:drop:5junk"));
        Assert.Equal(0, CollectorFight.ReadDropState("bp:5"));
    }

    [Fact]
    public void OnlyAnAcceptedPlayerStrikeCanInterruptTheFourthHeal()
    {
        const Perks hit = Perks.CollectorDirect;
        Assert.True(CollectorFight.CanDisarm(hit, 4, true, true, true, true));
        Assert.False(CollectorFight.CanDisarm(Perks.NoMercy, 4, true, true, true, true));
        Assert.False(CollectorFight.CanDisarm(hit, 3, true, true, true, true));
        Assert.False(CollectorFight.CanDisarm(hit, 4, true, true, false, true));
        Assert.False(CollectorFight.CanDisarm(hit, 4, true, false, true, true));
        Assert.False(CollectorFight.CanDisarm(hit, 4, true, true, true, false));
        Assert.False(CollectorFight.CanDisarm(hit, 4, false, true, true, true));
    }

    [Fact]
    public void OnlyTheDrinkerGetsTheFinalHitAfterTheFlaskFalls()
    {
        const Perks drinker = Perks.CollectorDirect | Perks.CollectorBuff;
        Assert.False(CollectorFight.Empowered(drinker, 3, false));
        Assert.False(CollectorFight.Empowered(drinker, 4, true));
        Assert.True(CollectorFight.Empowered(drinker, 4, false));
        Assert.True(CollectorFight.Empowered(drinker | Perks.NoMercy, 4, false));
        Assert.False(CollectorFight.Empowered(Perks.CollectorBuff, 4, false));
        Assert.False(CollectorFight.Empowered(Perks.CollectorDirect | Perks.NoMercy, 4, false));
    }
}

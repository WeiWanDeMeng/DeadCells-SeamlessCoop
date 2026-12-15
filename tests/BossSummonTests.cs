using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class BossSummonTests
{
    private sealed record Actor(int Cell);

    [Fact]
    public void ReplayingBossWaveDoesNotDuplicateItsMembersOrClaimANeighbour()
    {
        var wave = new BossSummonState<Actor>();
        Actor boss = new(12), other = new(13), first = new(9), second = new(9), neighbour = new(9);
        Assert.True(wave.Attach(first, boss));
        Assert.True(wave.Attach(second, boss));
        Assert.False(wave.Attach(first, boss));
        Assert.False(wave.Attach(first, other));
        Assert.False(wave.Attach(boss, boss));
        Assert.True(wave.Attach(neighbour, other));
    }

    [Fact]
    public void HandWaitsForHostPhaseEvenIfEliteRegistrationIsLate()
    {
        var wave = new BossSummonState<Actor>();
        Actor hand = new(12), other = new(12);
        wave.BeginWave(hand, 0);
        Assert.False(wave.EndWave(hand, 0));
        Assert.False(wave.EndWave(other, 1));
        Assert.True(wave.EndWave(hand, 1));
        Assert.False(wave.EndWave(hand, 1));
        wave.BeginWave(hand, 1);
        Assert.False(wave.EndWave(hand, 0));
        Assert.False(wave.EndWave(hand, 1));
        Assert.True(wave.EndWave(hand, 2));
        Assert.False(wave.EndWave(hand, 2));
    }
}

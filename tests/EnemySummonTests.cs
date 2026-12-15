using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class EnemySummonTests
{
    [Theory]
    [InlineData("Lancer")]
    [InlineData("Grenader")]
    [InlineData("Shield")]
    [InlineData("Hooker")]
    public void ScreamMatchesOnlyItsReinforcementsAtTheCasterCell(string kind)
    {
        Assert.True(EnemySummonRules.Matches(EnemyRelease.Scream, true, kind, "Screamer"));
        Assert.False(EnemySummonRules.Matches(EnemyRelease.Scream, false, kind, "Screamer"));
        Assert.False(EnemySummonRules.Matches(EnemyRelease.None, true, kind, "Screamer"));
    }

    [Fact]
    public void CloneRequiresMatchingTypeAndMorpherUsesItsOwnImpactCell()
    {
        Assert.True(EnemySummonRules.Matches(EnemyRelease.Clone, true, "Zombie", "Zombie"));
        Assert.False(EnemySummonRules.Matches(EnemyRelease.Clone, true, "Zombie", "Grenader"));
        Assert.False(EnemySummonRules.Matches(EnemyRelease.Scream, true, "Zombie", "Screamer"));
        Assert.False(EnemySummonRules.Matches(EnemyRelease.Clone, false, "Zombie", "Zombie"));
        Assert.True(EnemySummonRules.Matches(EnemyRelease.Morpher, true, "Zombie", "Morpher"));
        Assert.False(EnemySummonRules.Matches(EnemyRelease.Morpher, false, "Zombie", "Morpher"));
    }
}

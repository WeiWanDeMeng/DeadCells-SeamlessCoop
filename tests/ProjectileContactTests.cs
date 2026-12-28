using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class ProjectileContactTests
{
    [Fact]
    public void AStarFinishesAtItsOnlyTargetEvenIfTheTargetAllowsOtherProjectilesThrough()
    {
        Assert.Equal(ProjectileContact.VisualStep.End, ProjectileContact.AfterContact(0, false, true, false));
        Assert.Equal(ProjectileContact.VisualStep.End, ProjectileContact.AfterContact(1, true, true, false));
    }

    [Fact]
    public void ReplayedArrowsAndGlaivesRespectTheirOwnFinalContact()
    {
        Assert.Equal(ProjectileContact.VisualStep.Continue, ProjectileContact.AfterContact(0, true, false, false));
        Assert.Equal(ProjectileContact.VisualStep.Pierce, ProjectileContact.AfterContact(1, false, false, false));
        Assert.Equal(ProjectileContact.VisualStep.End, ProjectileContact.AfterContact(0, false, false, false));
        Assert.Equal(ProjectileContact.VisualStep.Bounce, ProjectileContact.AfterContact(2, false, false, true));
        Assert.Equal(ProjectileContact.VisualStep.End, ProjectileContact.AfterContact(1, false, false, true));
    }

    [Theory]
    [InlineData(24, 0)]
    [InlineData(-96, 8)]
    [InlineData(144 + 25, -12)]
    public void HookAllowsRealContactsFromEitherSide(double dx, double dy) =>
        Assert.True(ProjectileContact.WithinHookReach(dx, dy, 6 * MobFoot.Cell));

    [Theory]
    [InlineData(0, -240)]
    [InlineData(-144, 144)]
    [InlineData(4000, 0)]
    [InlineData(double.NaN, 0)]
    public void StaleRemotePoseCannotMagnifyPull(double dx, double dy) =>
        Assert.False(ProjectileContact.WithinHookReach(dx, dy, 6 * MobFoot.Cell));
}

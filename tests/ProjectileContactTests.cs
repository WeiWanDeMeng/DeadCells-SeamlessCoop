using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class ProjectileContactTests
{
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

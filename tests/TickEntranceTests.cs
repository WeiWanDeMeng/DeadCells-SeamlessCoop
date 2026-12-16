using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class TickEntranceTests
{
    [Theory]
    [InlineData(80, -1)]
    [InlineData(120, 1)]
    public void EachPlayerMustClearTheDoorInTheSameArena(int arena, int toward)
    {
        var entry = new TickEntrance(100, arena);
        Assert.True(entry.HasCrossed(arena, true));
        Assert.False(entry.HasCrossed(100 - 4 * toward, true));
        Assert.False(entry.HasCrossed(100, true));
        Assert.False(entry.HasCrossed(100 + toward, true));
        Assert.True(entry.HasCrossed(100 + 2 * toward, true));
        Assert.False(entry.HasCrossed(arena, false));
    }
}

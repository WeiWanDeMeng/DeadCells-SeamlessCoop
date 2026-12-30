using SeamlessCoop.PortableCore;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class GardenerCastTests
{
    [Fact]
    public void ConsecutiveSwingsKeepTheirOwnEffectAndSpeed()
    {
        var first = new GardenerCast(false, false, false, false, 2, 2, 4, 1.8, 1.8);
        var follow = first with { Hits = 1, SkillSpeed = 2.7 };
        var plant = first with { Plant = true, Hits = 0, Hoes = 0, Loop = 1, Speed = 1.5 };
        var left = plant with { Plant = false, Side = true, Left = true };
        var right = left with { Left = false, Right = true };
        var casts = new[] { first, follow, plant, left, right };
        foreach (var attack in casts)
        {
            Assert.True(GardenerCast.TryDecode(attack.Encode(), out var decoded));
            Assert.Equal(attack, decoded);
        }
    }

    [Fact]
    public void OtherPayloadsAndUnusableTimersAreRejected()
    {
        var valid = new GardenerCast(false, false, false, false, 1, 0, 3, 1.5, 1);
        Assert.False(GardenerCast.TryDecode(null, out _));
        Assert.False(GardenerCast.TryDecode(1, out _));
        Assert.False(GardenerCast.TryDecode(1 << 30, out _));
        Assert.False(GardenerCast.TryDecode(valid.Encode() | (3 << 4), out _));
        Assert.False(GardenerCast.TryDecode(-1, out _));
        Assert.Equal(0, (valid with { Speed = double.NaN }).Encode());
        Assert.Equal(0, (valid with { Loop = 8 }).Encode());
        Assert.Equal(0, (valid with { SkillSpeed = 0 }).Encode());
    }
}

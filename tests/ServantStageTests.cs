using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class ServantStageTests
{
    [Fact]
    public void SameServantKeepsSeparateCuesInAllThreeArenas()
    {
        var steps = new[] { ServantStep.First, ServantStep.Weaken, ServantStep.Second, ServantStep.Final };
        var keys = new HashSet<string>();
        foreach (var step in steps)
        {
            var key = ServantStage.Encode("AmazonSurvival", step);
            Assert.True(keys.Add(key));
            Assert.False(keys.Add(key));
            Assert.InRange(key.Length, 1, 39);
            Assert.Equal("AmazonSurvival", ServantStage.Decode(key, out var actual));
            Assert.Equal(step, actual);
        }
    }

    [Fact]
    public void ChaseLifeCapCannotStartBossDeath()
    {
        Assert.Equal(ServantStep.None, ServantStage.Identify(false, false, false, false, false));
        Assert.Equal(ServantStep.First, ServantStage.Identify(true, false, false, true, false));
        Assert.Equal(ServantStep.Weaken, ServantStage.Identify(false, true, false, false, true));
        Assert.Equal(ServantStep.Second, ServantStage.Identify(false, true, false, true, true));
        Assert.Equal(ServantStep.Final, ServantStage.Identify(false, false, true, true, false));
    }

    [Theory]
    [InlineData("Giant")]
    [InlineData("Collector@First")]
    [InlineData("AmazonTactic@")]
    [InlineData("AmazonBrutal@0")]
    public void NeverDecodeUnrelatedOrUnknownCues(string kind)
    {
        Assert.Equal(kind, ServantStage.Decode(kind, out var step));
        Assert.Equal(ServantStep.None, step);
    }
}

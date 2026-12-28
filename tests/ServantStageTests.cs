using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class ServantStageTests
{
    [Fact]
    public void ALongOrPausedDefeatIsNotAStallWhileFramesAdvance()
    {
        var wait = new ServantDeathWait();
        for (int i = 0; i < 80; ++i)
        {
            Assert.Equal(ServantDeathWait.Action.None, wait.Observe(i * .5, i));
            Assert.Equal(ServantDeathWait.Action.None, wait.Observe(i * .5, i));
        }
    }

    [Theory]
    [InlineData(2)]  // paused on a death frame
    [InlineData(-1)] // another motion replaced the death animation
    public void ReplayCanFinishBeforeReleasingOnlyTheLostDeathCallback(int stalled)
    {
        var wait = new ServantDeathWait();
        Assert.Equal(ServantDeathWait.Action.None, wait.Observe(.5, 2));
        Assert.Equal(ServantDeathWait.Action.None, wait.Observe(1.4, stalled));
        Assert.Equal(ServantDeathWait.Action.Repair, wait.Observe(1.5, stalled));
        for (int i = 0; i < 8; ++i)
            Assert.Equal(ServantDeathWait.Action.None, wait.Observe(2 + i * .5, i));
        Assert.Equal(ServantDeathWait.Action.Release, wait.Observe(6.5, 7));
        Assert.Equal(ServantDeathWait.Action.None, wait.Observe(10, 7));
    }

    [Theory]
    [InlineData(123, 106, 27, false)]
    [InlineData(98, 83, 27, false)]
    [InlineData(47, 25, 27, true)]
    [InlineData(80, 58, 58, true)]
    [InlineData(58, 39, 58, false)]
    public void OnlyTheLiftCrossingTheQueenExitTakesTheVote(int plateY, int topY, int exitY, bool expected)
    {
        Assert.Equal(expected, ServantStage.CrossesQueenExit(plateY, topY, exitY));
    }

    [Fact]
    public void OnlyRecoverDistantServantsOutsideTheArena()
    {
        static bool Lost(int x, int y) => ServantStage.FarOutside(x, y, 92, 44, 55, 36);
        Assert.True(Lost(0, 0));
        Assert.True(Lost(133, 239));
        Assert.False(Lost(117, 48)); // upper platform
        Assert.False(Lost(103, 58)); // wall
        Assert.False(Lost(90, 69)); // edge of a dash
        Assert.False(Lost(115, 69)); // bossSpot
    }

    [Fact]
    public void FirstFightCannotBypassThePierEvenWhenWatchFramesCoalesce()
    {
        int stage = ServantStage.NextEntrance(0, ServantStage.First);
        Assert.Equal("entranceLighthouse", ServantStage.Trigger(stage));
        Assert.Equal(ServantStage.First, ServantStage.NextEntrance(stage, ServantStage.First));
    }

    [Fact]
    public void FirstGuestBringsOtherGuestsInBeforeTheHostFinishesLanding()
    {
        Assert.False(ServantStage.BringsParty(ServantStage.Archer));
        Assert.False(ServantStage.BringsParty(ServantStage.Blades));
        foreach (int stage in new[] { ServantStage.Entrance, ServantStage.First, ServantStage.Second, ServantStage.Third })
        {
            Assert.True(ServantStage.BringsParty(stage));
            int local = stage - 1;
            int notice = ServantStage.ForPeers(true, local, stage);
            Assert.Equal(stage, ServantStage.NextEntrance(local, notice));
            Assert.Equal(local, ServantStage.ForPeers(false, local, stage));
            Assert.Equal(stage, ServantStage.ForPeers(true, stage, local));
            Assert.Equal(0, ServantStage.NextEntrance(stage, notice));
        }
        Assert.Equal(ServantStage.First, ServantStage.ForPeers(true, ServantStage.First, ServantStage.Third));
        Assert.Equal(ServantStage.Second, ServantStage.ForPeers(true, ServantStage.First, ServantStage.Second));
    }

    [Fact]
    public void OnlyTheThreeFightMarkersStartArenaChoreography()
    {
        foreach (int stage in new[] { ServantStage.First, ServantStage.Second, ServantStage.Third })
            Assert.True(ServantStage.IsArenaTrigger(ServantStage.Trigger(stage)));
        foreach (int stage in new[] { ServantStage.Entrance, ServantStage.Archer, ServantStage.Blades, 0 })
            Assert.False(ServantStage.IsArenaTrigger(ServantStage.Trigger(stage)));
        Assert.False(ServantStage.IsArenaTrigger("roomKingsHand"));
    }

    [Fact]
    public void AllThreeBattlesAreRequiredButMidClimbIntroductionsCanBeMissed()
    {
        for (int stage = 1; stage <= ServantStage.Third; stage++)
        {
            Assert.NotNull(ServantStage.Trigger(stage));
            Assert.Equal(stage, ServantStage.NextEntrance(stage - 1, stage));
            Assert.Equal(0, ServantStage.NextEntrance(stage, stage));
            Assert.Equal(0, ServantStage.NextEntrance(stage, stage - 1));
        }
        Assert.Equal(ServantStage.Second, ServantStage.NextEntrance(ServantStage.First, ServantStage.Second));
        Assert.Equal(ServantStage.Third, ServantStage.NextEntrance(ServantStage.Second, ServantStage.Third));
        Assert.Equal(0, ServantStage.NextEntrance(ServantStage.Entrance, ServantStage.Archer));
        Assert.Equal(0, ServantStage.NextEntrance(ServantStage.Archer, ServantStage.Third));
        Assert.Equal(0, ServantStage.NextEntrance(ServantStage.Third, 7));
    }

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

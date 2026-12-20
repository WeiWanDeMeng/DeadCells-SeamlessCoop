using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class NpcMeetingTests
{
    [Theory]
    [InlineData(true, "PurpleGarden", 0)]
    [InlineData(true, "DeathArena", 1)]
    [InlineData(false, "PrisonStart", 0)]
    [InlineData(false, "DookuCastle", 1)]
    [InlineData(false, "DookuCastleHard", 1)]
    [InlineData(false, "DookuArena", 2)]
    public void NpcMeetingHasTheSameSceneBeforeAndAfterAnotherPlayerFinishes(
        bool alucard, string level, int start)
    {
        var meeting = Assert.IsType<NpcMeeting>(NpcMeeting.InRoom(alucard, level));
        Assert.Equal(start, meeting.Initial);
        Assert.Equal(start + 1, meeting.Completed);
        Assert.Equal(start + 1, meeting.SavedAfterCompletion(start));
        Assert.Equal(start + 1, meeting.SavedAfterCompletion(start + 1));
        Assert.Equal(5, meeting.SavedAfterCompletion(5));
    }

    [Fact]
    public void NpcMeetingLeavesUnrelatedActorsAndRichterModeNative()
    {
        Assert.Null(NpcMeeting.InRoom(false, "PurpleGarden"));
        Assert.Null(NpcMeeting.InRoom(true, "RichterCastle"));
        Assert.Null(NpcMeeting.InRoom(false, "RichterCastle"));
        Assert.Null(NpcMeeting.InRoom(true, "TopClockTower"));
    }
}

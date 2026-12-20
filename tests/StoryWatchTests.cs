using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void StoryWatchIsBoundToTheTransportSeat()
    {
        var watch = new StoryWatch(12, 9, 6, 20, StoryWatch.MushroomPair);
        string line = watch.Pack().TrimEnd();
        Assert.True(StoryWatch.TryRead(line, true, 6, out var decoded));
        Assert.Equal(watch, decoded);
        Assert.False(StoryWatch.TryRead(line, true, 3, out _));
        Assert.False(StoryWatch.TryRead(line, false, 3, out _));
        Assert.True(StoryWatch.TryRead(line, false, 1, out decoded));
        Assert.Equal(watch, decoded);
        Assert.False(StoryWatch.TryRead("SCSTORY|12|9|6|20|-2", true, 6, out _));
        Assert.False(StoryWatch.TryRead("SCSTORY|12|0|6|20|1", true, 6, out _));
    }

    [Fact]
    public void StoryWatchKeepsOnlyTheMatchingActorsProtectedUntilTheLastViewerLeaves()
    {
        var audience = new StoryAudience();
        var a = new StoryWatch(2, 71, 1, 8, StoryWatch.MushroomPair);
        var b = a with { Seat = 2 };
        var c = a with { Seat = 3, Actor = 65 };
        audience.Report(a, 0);
        audience.Report(b, 100);
        audience.Report(c, 200);
        audience.Report(a with { Actor = 0 }, 300);
        Assert.True(audience.Protects(2, 71, 8, StoryWatch.MushroomPair, 301));
        Assert.True(audience.Protects(2, 71, 8, 65, 301));
        Assert.False(audience.Protects(2, 71, 8, 66, 301));
        Assert.False(audience.Protects(2, 71, 9, StoryWatch.MushroomPair, 301));
        Assert.False(audience.Protects(2, 72, 8, 65, 301));
        Assert.False(audience.Protects(3, 71, 8, 65, 301));
        audience.Report(b with { Actor = 0 }, 350);
        Assert.False(audience.Protects(2, 71, 8, StoryWatch.MushroomPair, 351));
        Assert.True(audience.Protects(2, 71, 8, 65, 351));
        Assert.False(audience.Protects(2, 71, 8, 65, 3300));
    }
}

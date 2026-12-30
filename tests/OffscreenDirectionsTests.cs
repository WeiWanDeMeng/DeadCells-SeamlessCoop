using SeamlessCoop.MultiplayerModUI.Minimap;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class OffscreenDirectionsTests
{
    [Fact]
    public void AllowTheLastVisiblePartOfTheBodyToLeaveBeforeShowingTheArrow()
    {
        Assert.False(OffscreenLayout.Outside(-8, 460, 24, 854, 480));
        Assert.False(OffscreenLayout.Outside(450, 508, 24, 854, 480));
        Assert.True(OffscreenLayout.Outside(867, 400, 24, 854, 480));
        Assert.True(OffscreenLayout.Outside(450, -1, 24, 854, 480));
        Assert.False(OffscreenLayout.Outside(double.NaN, 510, 24, 854, 480));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void FiveLongNamesAtDifferentBearingsCanUseASecondRow(int direction)
    {
        double[] x = [-350, -180, -10, 160, -180];
        var boxes = new MapBox[x.Length];
        for (int i = 0; i < boxes.Length; i++)
        {
            var pose = OffscreenLayout.Place(1000, 600, x[i], direction * 276, 108, 19, 12, boxes.AsSpan(0, i));
            Assert.Equal(Math.Atan2(direction * 276, x[i]), pose.Angle, 8);
            var b = boxes[i] = pose.Bounds;
            Assert.InRange(b.Y, 0, 600 - b.H);
            foreach (var prior in boxes.AsSpan(0, i))
                Assert.True(prior.X + prior.W <= b.X || b.X + b.W <= prior.X ||
                            prior.Y + prior.H <= b.Y || b.Y + b.H <= prior.Y);
        }
    }

    [Theory]
    [InlineData(854, 480)]
    [InlineData(1024, 768)]
    [InlineData(2560, 1080)]
    [InlineData(3840, 2162)]
    public void FiveAlliesInOneDirectionKeepSeparateNamesAndTheCorrectBearing(int width, int height)
    {
        var boxes = new MapBox[5];
        double size = Math.Min(height * .032, width * .025);
        for (var deg = -180; deg < 180; ++deg)
        {
            double angle = deg * Math.PI / 180;
            for (int j = 0; j < boxes.Length; j++)
            {
                var pose = OffscreenLayout.Place(width, height, Math.Cos(angle), Math.Sin(angle),
                    width * .108, size, size * .63, boxes.AsSpan(0, j));
                Assert.Equal(angle, pose.Angle, 8);
                var b = boxes[j] = pose.Bounds;
                Assert.InRange(b.X, 0, width - b.W);
                Assert.InRange(b.Y, 0, height - b.H);
                Assert.InRange(pose.ArrowX, b.X, b.X + b.W);
                Assert.InRange(pose.ArrowY, b.Y, b.Y + b.H);
                for (int i = 0; i < j; i++)
                {
                    var prev = boxes[i];
                    Assert.True(prev.X + prev.W <= b.X || b.X + b.W <= prev.X ||
                                prev.Y + prev.H <= b.Y || b.Y + b.H <= prev.Y, $"degree={deg}, seat={j}");
                }
            }
        }
    }
}

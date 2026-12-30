using System.Globalization;
using SeamlessCoop.PortableCore;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class BossLaunchTests
{
    [Fact]
    public void NormalVolleyFiresOnceImmediatelyAndOnlySchedulesItsRemainingRows()
    {
        var packet = new EyeBurst(7, 2, 0, 0).Encode();
        Assert.True(EyeBurst.TryRead(packet, 21, 21, 7, 3, out _, mega: false));
        Assert.False(EyeBurst.TryRead(packet, 21, 21, 7, 3, out _, mega: true));
        Assert.False(EyeBurst.TryRead(new EyeBurst(7, 3, 0, 0).Encode(), 21, 21, 7, 4, out _, mega: false));
        Assert.False(EyeBurst.TryRead(new EyeBurst(7, 1, 24, 17).Encode(), 21, 21, 7, 2, out _, mega: false));
    }

    [Fact]
    public void EyeBurstFollowsTheActiveVolleyAndHasNoDashAfterTheLastShot()
    {
        var first = new EyeBurst(7, 19, 53, 18);
        string packet = first.Encode();
        Assert.True(EyeBurst.TryRead(packet, 61, 61, 7, 20, out var row));
        Assert.Equal(first, row);
        Assert.False(EyeBurst.TryRead(packet, 61, 61, 7, 19, out _));
        Assert.False(EyeBurst.TryRead(packet, 61, 83, 7, 20, out _));
        Assert.False(EyeBurst.TryRead(packet, 61, 61, 5, 20, out _));
        Assert.False(EyeBurst.TryRead(packet + ":0", 61, 61, 7, 20, out _));
        Assert.False(EyeBurst.TryRead(new EyeBurst(7, 18, 53, 18).Encode(), 61, 61, 7, 20, out _));
        Assert.False(EyeBurst.TryRead(new EyeBurst(7, 1, 0, 0).Encode(), 61, 61, 7, 2, out _));
        Assert.False(EyeBurst.TryRead(new EyeBurst(7, 0, 53, 18).Encode(), 61, 61, 7, 1, out _));
        Assert.True(EyeBurst.TryRead(new EyeBurst(7, 0, 0, 0).Encode(), 61, 61, 7, 1, out _));
    }

    [Fact]
    public void BatWaveCarriesTheEntirePriorPermutationEvenAfterRejoining()
    {
        var previous = Enumerable.Range(0, 300).Select(i => i * 211 % 300).ToArray();
        var packet = Assert.IsType<string>(BeastSwarm.Encode(224, previous));
        Assert.True(BeastSwarm.TryRead(packet, 224, previous.Length, out var received));
        Assert.Equal(previous, received);
        Assert.False(BeastSwarm.TryRead(packet, 225, previous.Length, out _));
        Assert.False(BeastSwarm.TryRead(packet, 224, previous.Length - 1, out _));
        Assert.False(BeastSwarm.TryRead(packet[..^1], 224, previous.Length, out _));
        Assert.False(BeastSwarm.TryRead(packet, 224, int.MaxValue, out _));
        Assert.False(BeastSwarm.TryRead(BeastSwarm.Prefix + "224:AAAAAA==", 224, 2, out _));
        Assert.False(BeastSwarm.TryRead(BeastSwarm.Prefix + "224:AAACAA==", 224, 2, out _));
        Assert.Null(BeastSwarm.Encode(224, new[] { -1, 1 }));
        Assert.Null(BeastSwarm.Encode(224, new int[BeastSwarm.MaxRows + 1]));
    }

    [Fact]
    public void DraculaRowsBelongToOneCastAndCannotRepeat()
    {
        var row = new DraculaRow(3, (9613 << 16) | 12235, (12451 << 16) | 12235);
        var packet = row.Encode();
        Assert.True(DraculaRow.TryRead(packet, 73, 73, 2, 5, out var actual));
        Assert.Equal(row, actual);
        Assert.False(DraculaRow.TryRead(packet, 73, 74, -1, 5, out _));
        Assert.False(DraculaRow.TryRead(packet, 73, 73, 3, 5, out _));
        Assert.False(DraculaRow.TryRead(packet, 73, 73, 4, 5, out _));
        Assert.False(DraculaRow.TryRead(packet, 73, 73, 2, 3, out _));
        Assert.False(DraculaRow.TryRead(DraculaRow.Prefix + "0:100:0", 1, 1, -1, 2, out _));
        Assert.True(DraculaRow.TryRead(new DraculaRow(0).Encode(), 1, 1, -1, 2, out _));
    }

    [Fact]
    public void QueenCutsPreserveAnglesAndRejectLateSlashes()
    {
        var line = new QueenSlice(1455.125, 283.901, Math.PI / 3);
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            string packet = line.Encode();
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            foreach (int phase in new[] { 2, 4, 6 })
            {
                Assert.True(QueenSlice.TryRead(packet, phase, phase, out var decoded));
                Assert.Equal(line, decoded);
                Assert.False(QueenSlice.TryRead(packet, phase, phase + 1, out _));
            }
        }
        finally { CultureInfo.CurrentCulture = original; }
        Assert.False(QueenSlice.TryRead(line.Encode(), 3, 3, out _));
        Assert.False(QueenSlice.TryRead("@queen:cut:0:NaN:0.1", 6, 6, out _));
        Assert.False(QueenSlice.TryRead("@queen:cut:0:50:3.3", 6, 6, out _));
    }

    [Fact]
    public void NativeRockAndFireballTrajectoriesSurviveReplay()
    {
        foreach (var shot in new[]
        {
            new BeastShot(BeastShot.Rock, .7456445, -.704523, 10),
            new BeastShot(BeastShot.Boulder, -.834, -.832, 15),
            new BeastShot(BeastShot.Flame, -.22821, .48941, .6),
            new BeastShot(BeastShot.Rain, -.022642, .456528, .50780853)
        })
        {
            Assert.True(BeastShot.TryRead(shot.Encode(), out var decoded));
            Assert.Equal(shot.Kind, decoded.Kind);
            Assert.InRange(Math.Abs(decoded.Vx - shot.Vx), 0, .0000051);
            Assert.InRange(Math.Abs(decoded.Vy - shot.Vy), 0, .0000051);
            Assert.InRange(Math.Abs(decoded.Value - shot.Value), 0, .0000051);
        }
    }

    [Theory]
    [InlineData("@beast:shot:q:55000:-123:10")]
    [InlineData("@beast:shot:b:55000:-123:100001")]
    [InlineData("@beast:shot:r:55000:9223372036854775807:100000")]
    [InlineData("@beast:shot:s:55000:10000:0")]
    [InlineData("@beast:shot:f:55000:10000:6000000")]
    [InlineData("@beast:shot:r:55000:-900000:100000")]
    public void RejectInvalidShots(string packet) => Assert.False(BeastShot.TryRead(packet, out _));
}

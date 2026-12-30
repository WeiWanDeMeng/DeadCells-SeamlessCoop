using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void NecromancyKeepsTwoSoulsAtTheSamePositionDistinctAcrossRegistryRetries()
    {
        var line = MobWireCodec.BuildMobRegistryLine(87, [
            new(32, 87, RaisedSpawn.Tag(11, "Rat|Rat"), 240, 96, 7, hostSpawn: true, room: 501),
            new(33, 87, RaisedSpawn.Tag(10, "!dead:Rat|Rat"), 240, 96, 7, hostSpawn: true, room: 501)
        ], complete: true);
        foreach (var seat in new[] { 2, 3 })
        {
            using var peer = Peer(seat);
            Receive(peer, line);
            Receive(peer, line);
            Assert.True(peer.TryConsumeMobRegistry(out var entries));
            Assert.Equal(4, entries.Count);
            var deaths = new EarlyMobDeaths<object>();
            for (int i = 0; i < entries.Count; ++i)
            {
                bool early = i % 2 != 0;
                var entry = entries[i];
                Assert.True(RaisedSpawn.TryRead(ref entry, out int source));
                Assert.Equal(early ? 10 : 11, source);
                Assert.Equal(early ? 33 : 32, entry.NetId);
                Assert.Equal(early ? "!dead:Rat|Rat" : "Rat|Rat", entry.Type);
                Assert.Equal(7, entry.SummonerId);
                Assert.Equal(501, entry.Room);
                Assert.Equal(early ? 0 : 2, entry.FullCount);
                Assert.True(entry.RequiresReplica);
                Assert.Equal(early, deaths.Intercept(entry, false, 1000 + i));
            }
            NetNode.ReleaseConsumedList(entries);
        }
    }

    [Theory]
    [InlineData("!raise:0:Rat", true)]
    [InlineData("!raise:32:Rat", true)]
    [InlineData("!raise:11", true)]
    [InlineData("!raise:11:!dead:", true)]
    [InlineData("!raise:11:!raise:10:Rat", true)]
    [InlineData("!raise:11:Rat", false)]
    public void NecromancyRejectsInvalidSourceWithoutRewritingTheEntry(string tag, bool hostSpawn)
    {
        var entry = new NetNode.MobRegistryEntry(32, 87, tag, 240, 96, 7, hostSpawn: hostSpawn);
        Assert.False(RaisedSpawn.TryRead(ref entry, out _));
        Assert.Equal(tag, entry.Type);
    }
}

using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void OnlyCompleteEnemyListsCanReconcileInitialSpawns()
    {
        using var guest = Peer(2);
        using var host = Peer(1);
        var full = MobWireCodec.BuildMobRegistryLine(87, [
            new(17, 87, "BoneThrower|BoneThrower", 177, 391, room: 501),
            new(18, 87, "Merman|Merman", 177, 391)
        ], complete: true);
        var add = MobWireCodec.BuildMobRegistryLine(87,
            [new(19, 87, "S_Fly|S_Fly", 300, 411, 18, hostSpawn: true)]);
        Receive(host, full, 2);
        Assert.False(host.TryConsumeMobRegistry(out _));
        Receive(guest, add);
        Receive(guest, full);
        Receive(guest, add);
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(new[] { 0, 2, 0, 0 }, entries.Select(e => e.FullCount));
        Assert.Equal(501, entries[1].Room);
        Assert.Equal(87, entries[1].Generation);
        NetNode.ReleaseConsumedList(entries);
    }

    [Theory]
    [InlineData("#2|1,Zombie,10,20")]
    [InlineData("#1|1,Zombie,10,20;2,Zombie,10,20")]
    [InlineData("#2|1,Zombie,10,20;1,Zombie,10,20")]
    [InlineData("#2|1,Zombie,10,20;2,Zombie,10,NaN")]
    [InlineData("#2|1,Zombie,10,20;2,Zombie,10,20,0,4")]
    [InlineData("#1|0,Zombie,10,20")]
    [InlineData("#0|1,Zombie,10,20")]
    public void PartialOrInvalidRegistryCannotRetireEnemies(string payload)
    {
        using var guest = Peer(2);
        Receive(guest, "MOBREG|87|" + payload);
        Assert.False(guest.TryConsumeMobRegistry(out _));
    }

    [Fact]
    public void EvictionDropsTheCompletenessMarkerWithTheFirstRecord()
    {
        using var guest = Peer(2);
        Receive(guest, MobWireCodec.BuildMobRegistryLine(87, [
            new(11, 87, "Zombie", 120, 120),
            new(12, 87, "Zombie", 150, 150)
        ], complete: true));
        var burst = Enumerable.Range(20, 8191)
            .Select(id => new NetNode.MobRegistryEntry(id, 87, "Zombie", 200, 200)).ToArray();
        Receive(guest, MobWireCodec.BuildMobRegistryLine(87, burst));
        Assert.True(guest.TryConsumeMobRegistry(out var rows));
        Assert.Equal(12, rows[0].NetId);
        Assert.DoesNotContain(rows, r => r.FullCount != 0);
        NetNode.ReleaseConsumedList(rows);
    }
}

using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SummonThatDiesBeforeRegistrationNeverClaimsAnIdenticalMapSpawn(bool deathFirst)
    {
        var early = new EarlyMobDeaths<object>();
        void Die() => early.Confirm(new(1, 5, 72, 48, 9, "Zombie"), [new(new(), 72, 48)], 0);
        if (deathFirst) Die();
        var type = deathFirst ? "Zombie" : EarlyMobDeaths<object>.Marker + "Zombie";
        Assert.True(early.Intercept(new(5, 9, type, 72, 48, hostSpawn: true), deathFirst, 1));
        if (!deathFirst) Die();
        early.Resolve(9, 200, _ => false, (_, _, _) => Assert.Fail("Claimed a neighbour"));
    }

    [Fact]
    public void SummonIsDistinctEvenWithNoParentAndAnOrdinaryMonsterOnTheSameTile()
    {
        using var guest = Peer(2);
        var packet = MobWireCodec.BuildMobRegistryLine(81, [
            new(7, 81, "Zombie|Zombie", 84, 200),
            new(8, 81, "Zombie|Zombie", 84, 200, elite: true, hostSpawn: true),
            new(9, 81, "Zombie|Zombie", 84, 200, 7, hostSpawn: true),
            new(10, 81, "Zombie|Zombie", 84, 200, elite: true)
        ]);
        Receive(guest, packet);
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(new[] { false, true, true, false }, entries.Select(e => e.RequiresReplica));
        Assert.Equal(new[] { false, true, false, true }, entries.Select(e => e.Elite));
        Assert.Equal(7, entries[2].SummonerId);
        NetNode.ReleaseConsumedList(entries);
    }

    [Fact]
    public void CampCellsStayBoundToOneHostSpawnEvenAtTheSameCell()
    {
        using var guest = Peer(2);
        var batch = MobWireCodec.BuildMobRegistryLine(81, [
            new(5, 81, "Archer", 84, 200, campCells: 2),
            new(6, 81, "Archer", 84, 200, hostSpawn: true, room: 14, campCells: 3),
            new(7, 81, "Archer", 84, 200, hostSpawn: true, campCells: 75)
        ], true);
        Receive(guest, "MOBREG|81|9,Archer,84,200,0,306");
        Receive(guest, "MOBREG|81|9,Archer,84,200,0,4");
        Receive(guest, batch);
        Assert.True(guest.TryConsumeMobRegistry(out var mobs));
        Assert.Equal(new[] { 0, 3, 75 }, mobs.Select(m => m.CampCells));
        Assert.Equal(14, mobs[1].Room);
        Assert.Equal(3, mobs[0].FullCount);
        NetNode.ReleaseConsumedList(mobs);
    }

    [Fact]
    public void OnlyAHostRemovalMayTransferLocalLootToADistinctElite()
    {
        using var guest = Peer(2);
        using var host = Peer(1);
        var line = MobWireCodec.BuildMobDieLine(new(1, 18, 0, 0, 64, despawn: true, promotedTo: 23));
        Receive(host, line, 2);
        Assert.False(host.TryConsumeMobDies(out _));
        Receive(guest, line.Replace("|23", "|18"));
        Receive(guest, line.Replace("|23", "|-1"));
        Receive(guest, line.Replace("|remove", "|die"));
        Receive(guest, line);
        Assert.True(guest.TryConsumeMobDies(out var events));
        var promotion = Assert.Single(events);
        Assert.True(promotion.Despawn);
        Assert.Equal(23, promotion.PromotedTo);
        Assert.Equal(0, new NetNode.MobDie(1, 18, 0, 0, 64, promotedTo: 23).PromotedTo);
        NetNode.ReleaseConsumedList(events);
    }

    [Fact]
    public void SummonCleanupIsHostOnlyAndDoesNotTurnIntoANormalDeath()
    {
        using var guest = Peer(2);
        using var host = Peer(1);
        var remove = MobWireCodec.BuildMobDieLine(new(1, 17, 0, 0, 61, "", despawn: true));
        Receive(host, remove, 2);
        Assert.False(host.TryConsumeMobDies(out _));
        Receive(guest, remove);
        Receive(guest, MobWireCodec.BuildMobDieLine(new(1, 18, 0, 0, 61, "Imp|Imp")));
        Receive(guest, "MOBDIE|1|19|0|0|61||other");
        Assert.True(guest.TryConsumeMobDies(out var deaths));
        Assert.Equal(new[] { 17, 18 }, deaths.Select(d => d.MobIndex));
        Assert.True(deaths[0].Despawn);
        Assert.False(deaths[1].Despawn);
        Assert.Equal(61, deaths[0].Generation);
        NetNode.ReleaseConsumedList(deaths);
    }
}

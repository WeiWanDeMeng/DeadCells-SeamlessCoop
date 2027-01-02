using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void WorldSpawnHealthKeepsTheNewerHitWhileWaitingForTheTempleSwitch()
    {
        var pending = new WorldSpawnHealth();
        var state = new NetNode.MobStateSnapshot(7, 20, 30, 1, 3600, 3600, "", "Duelist") { HealthOrder = 3 };
        var hit = new NetNode.MobHit(1, 7, 2700, 20, 30) { HostMaxLife = 3600, HealthOrder = 4 };
        Assert.False(pending.Hold(state));
        pending.Reserve(7);
        Assert.True(pending.Hold(hit));
        pending.Reserve(7);
        Assert.True(pending.Hold(state));
        Assert.Equal(new ClientMobHealth(2700, 3600, 4), pending.Take(7));
        Assert.False(pending.Hold(hit));
        Assert.Equal(default, pending.Take(7));
    }

    [Fact]
    public void WorldSpawnHealthDoesNotCarryOverAcrossRoomsIdsOrLevels()
    {
        var pending = new WorldSpawnHealth();
        var state = new NetNode.MobStateSnapshot(7, 20, 30, 1, 3600, 3600, "", "Duelist") { HealthOrder = 5 };
        pending.Reserve(7);
        Assert.True(pending.Hold(state));
        Assert.False(pending.Hold(new NetNode.MobHit(1, 8, 0, 20, 30)));
        Assert.True(pending.Hold(new NetNode.MobHit(1, 7, 0, 20, 30) { GuardOnly = true, HealthOrder = 6 }));
        Assert.Equal(new ClientMobHealth(3600, 3600, 5), pending.Take(7));
        pending.Reserve(7);
        Assert.True(pending.Hold(state));
        pending.Clear();
        Assert.Equal(default, pending.Take(7));
        Assert.False(pending.Hold(state));
    }

    [Fact]
    public void WorldSpawnSitesAreHostOnlyAndPreserveCoLocatedEggs()
    {
        using var host = Peer(1);
        using var client = Peer(2);
        var cell = new WorldSpawn(WorldSpawnKind.Egg, 145, 222);
        var plan = new SpawnSites(412, 0, cell.Kind,
            [new(cell, "S_WallEggWorm", false, false, 142, 218),
             new(cell with { Ordinal = 1 }, "S_WallEggWorm", false, false, 151, 218)]);
        var wire = plan.Pack();
        Receive(host, wire, 2);
        Receive(client, wire, 3);
        Assert.False(host.TryConsumeSpawnSites(out _));
        Assert.False(client.TryConsumeSpawnSites(out _));
        Receive(client, wire);
        Assert.True(client.TryConsumeSpawnSites(out var messages));
        Assert.Equal(wire, Assert.Single(messages).Pack());
        NetNode.ReleaseConsumedList(messages);

        Assert.False(SpawnSites.TryRead(wire.Replace(",1,S_", ",0,S_"), out _));
        Assert.False(SpawnSites.TryRead(wire.Replace("S_WallEggWorm", "Zombie"), out _));
        Assert.False(SpawnSites.TryRead(wire.Replace("145,", "-1,"), out _));
    }

    [Fact]
    public void WorldSpawnSitesDistinguishAnAwakenedTempleFromAnInvalidTable()
    {
        var cell = new WorldSpawn(WorldSpawnKind.Statue, 7, 39);
        var plan = new SpawnSites(42, 17, cell.Kind, [new(cell, "Duelist", true, true, 7, 39)]);
        Assert.True(SpawnSites.TryRead(plan.Pack(), out var copy));
        Assert.Equal(plan.Sites, copy.Sites);
        Assert.False(SpawnSites.TryRead(plan.Pack().Replace("Duelist", "Dooku"), out _));
        Assert.False(SpawnSites.TryRead(plan.Pack() + "|", out _));
        Assert.True(SpawnSites.TryRead((plan with { Sites = [] }).Pack(), out var spent));
        Assert.Empty(spent.Sites);
    }

    [Fact]
    public void WorldWaveDefersBothImpsUntilTheOuterFactoryReturns()
    {
        WorldWave<object> wave = new();
        var first = new object();
        var second = new object();
        wave.Capture(new object());
        wave.Begin();
        wave.Capture(first);
        wave.Begin();
        wave.Capture(second);
        Assert.Null(wave.End());
        Assert.Collection(wave.End()!, actor => Assert.Same(first, actor), actor => Assert.Same(second, actor));

        wave.Capture(new object());
        wave.Begin();
        Assert.Null(wave.End());
    }

    [Fact]
    public void WorldSpawnRequestsAreBoundToSenderMapAndObjectType()
    {
        using var host = Peer(1);
        using var client = Peer(2);
        foreach (var kind in Enum.GetValues<WorldSpawnKind>())
        {
            var pulse = new WorldSpawnPulse(4242, kind == WorldSpawnKind.RequestSites
                ? new(kind, 0, 0) : new(kind, 7, 391));
            Assert.Null(Receive(host, pulse.Pack(), 1));
            Assert.Null(Receive(host, pulse.Pack(), 7));
            Assert.False(host.TryConsumeWorldSpawns(out _));
            Receive(host, pulse.Pack(), 6);
            if (kind is WorldSpawnKind.CastleCleared or WorldSpawnKind.TempleSwitch)
                Assert.False(host.TryConsumeWorldSpawns(out _));
            else
            {
                Assert.True(host.TryConsumeWorldSpawns(out var request));
                Assert.Equal(pulse, Assert.Single(request));
                NetNode.ReleaseConsumedList(request);
            }

            Receive(client, pulse.Pack(), 3);
            Assert.False(client.TryConsumeWorldSpawns(out _));
            Receive(client, pulse.Pack());
            if (kind == WorldSpawnKind.RequestSites)
            {
                Assert.False(client.TryConsumeWorldSpawns(out _));
                continue;
            }
            Assert.True(client.TryConsumeWorldSpawns(out var incoming));
            Assert.Equal(pulse, Assert.Single(incoming));
            NetNode.ReleaseConsumedList(incoming);
            Receive(client, pulse.Pack());
            client.ClearMobSyncQueues();
            Assert.False(client.TryConsumeWorldSpawns(out _));
        }
    }

    [Theory]
    [InlineData("0|1|2|3|0")]
    [InlineData("1|0|2|3|0")]
    [InlineData("1|10|2|3|0")]
    [InlineData("1|10|0|0|9")]
    [InlineData("1|11|2|3|9")]
    [InlineData("1|12|2|3|0")]
    [InlineData("1|7.1|2|3|0")]
    [InlineData("1|6.1|2|3|0")]
    [InlineData("1|1.65536|2|3|0")]
    [InlineData("1|3.1|2|3|0")]
    [InlineData("1|2|65536|3|0")]
    [InlineData("1|2|-1|3|0")]
    [InlineData("1|2|3|4|5|6")]
    [InlineData("1|2|3|4|-1")]
    [InlineData("1|2|3|4")]
    public void WorldSpawnRejectsUnknownEventsAndInvalidCells(string payload) =>
        Assert.False(WorldSpawnPulse.TryParse(payload, out _));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void WorldSpawnCanPlaceAMissingOrMisplacedClientAltarFromEitherMessage(int count)
    {
        var cell = new WorldSpawn(WorldSpawnKind.ImpAltarPlacement, 97, 86);
        Assert.True(cell.CanPlaceAltar(false, count, false, 200, 100));
        Assert.True((cell with { Kind = WorldSpawnKind.ImpAltar }).CanPlaceAltar(false, count, false, 200, 100));
        Assert.False((cell with { Kind = WorldSpawnKind.Statue }).CanPlaceAltar(false, count, false, 200, 100));
        Assert.False(cell.CanPlaceAltar(true, count, false, 200, 100));
        Assert.False(cell.CanPlaceAltar(false, count, true, 200, 100));
        Assert.False(cell.CanPlaceAltar(false, 2, false, 200, 100));
        Assert.False(cell.CanPlaceAltar(false, count, false, 97, 100));
        Assert.False(cell.CanPlaceAltar(false, count, false, 200, 86));
    }

    [Fact]
    public void WorldSpawnKeepsPackMembersInTheSameCellSeparate()
    {
        var first = new WorldSpawn(WorldSpawnKind.Egg, 420, 111);
        var second = first with { Ordinal = 1 };
        Assert.True(WorldSpawn.TryRead(second.Tag("Zombie|Zombie"), out var cell, out _));
        Assert.NotEqual(first, cell);
        Assert.Equal(second, cell);
        var pulse = new WorldSpawnPulse(753, second);
        Assert.True(WorldSpawnPulse.TryParse(pulse.Pack()[8..], out var request));
        Assert.Equal(pulse, request);
    }

    [Fact]
    public void WorldSpawnBindsTheOriginalStatueRegardlessOfAnimationOrderOrMovement()
    {
        using var guest = Peer(2);
        var cell = new WorldSpawn(WorldSpawnKind.Statue, 419, 17);
        var tag = cell.Tag("Zombie|Zombie");
        Receive(guest, MobWireCodec.BuildMobRegistryLine(135, [new(7, 135, tag, 1700, 88, elite: true)]));
        Receive(guest, MobWireCodec.BuildMobRegistryLine(135, [new(7, 135, tag, 2881, 72, elite: true)]));
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(2, entries.Count);
        var first = new WorldVisit<object> { Actor = new() };
        var second = new WorldVisit<object>();
        foreach (var entry in entries)
        {
            Assert.True(WorldSpawn.TryRead(entry.Type, out var origin, out var type));
            Assert.Equal(cell, origin);
            Assert.Equal("Zombie|Zombie", type);
            Assert.True(entry.Elite);
            Assert.True(first.Register(entry.NetId, false));
            Assert.True(second.Register(entry.NetId, false));
        }
        NetNode.ReleaseConsumedList(entries);
        Assert.True(first.CanBind(false));
        Assert.False(second.CanBind(false));
        second.Actor = new();
        Assert.True(second.CanBind(false));
        Assert.False(second.Register(8, false));
        Assert.Equal(first.NetId, second.NetId);
    }

    [Fact]
    public void WorldSpawnEarlyEggDeathDisarmsTheSiteWithoutCreatingALiveMob()
    {
        var cell = new WorldSpawn(WorldSpawnKind.Egg, 17, 21);
        const string death = "!dead:S_WallEggWorm|S_WallEggWorm";
        Assert.True(WorldSpawn.TryRead(cell.Tag(death), out var origin, out var type));
        Assert.Equal(cell, origin);
        Assert.Equal(death, type);
        Assert.False(WorldSpawn.TryRead(death, out _, out _));
        Assert.False(WorldSpawn.TryRead(cell.Tag("!dead:!world:1:2:3:Zombie"), out _, out _));
        var visit = new WorldVisit<object>();
        Assert.True(visit.Register(33, true));
        Assert.False(visit.CanBind(true));
        Assert.True(visit.Register(33, false));
        visit.Actor = new();
        Assert.False(visit.CanBind(false));
        Assert.True(visit.CanBind(true));
    }
}

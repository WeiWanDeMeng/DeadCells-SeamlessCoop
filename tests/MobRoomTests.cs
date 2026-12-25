using SeamlessCoop.Interaction;
using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData("INTERCHEST")]
    [InlineData("INTERTELEPORT")]
    [InlineData("INTERVINELADDER")]
    [InlineData("INTERPORTAL|show")]
    [InlineData("INTERPORTAL|close")]
    [InlineData("INTERBREAK")]
    public void RoomFixtureKeepsAttemptRoomAndCellOnRelay(string kind)
    {
        using var host = Peer(1);
        const string key = "Cemetery#983345678@190803567";
        string line = $"{kind}|23|42|{key}";
        Assert.Equal(line, Receive(host, line, 2)?.TrimEnd());
    }

    [Theory]
    [InlineData("", BreakableKind.Ground)]
    [InlineData("|1", BreakableKind.SecretWall)]
    [InlineData("|2", BreakableKind.SecretFloor)]
    public void BreakableRelayKeepsRoomAndDoesNotChangeKind(string suffix, BreakableKind kind)
    {
        using var host = Peer(1);
        using var other = Peer(3);
        const string room = "Tumulus#17306@485";
        var packet = $"INTERBREAK|64|32|{room}{suffix}";
        var relay = Receive(host, packet, 2);
        Assert.Equal(packet, relay?.TrimEnd());
        Receive(other, relay!);
        foreach (var peer in new[] { host, other })
        {
            Assert.True(peer.TryConsumeInterBreakableGroundEvents(out var events));
            var cell = Assert.Single(events);
            Assert.Equal((kind, room, 64d, 32d), (cell.Kind, cell.LevelId, cell.X, cell.Y));
            NetNode.ReleaseConsumedList(events);
        }
    }

    [Theory]
    [InlineData("23|42|Tumulus#9@0|3")]
    [InlineData("23|42|Tumulus#9@0|1|2")]
    [InlineData("23|42|Tumulus#9@0|1|2|0")]
    [InlineData("23|42|Tumulus#9@0|2|2|1")]
    [InlineData("23|42||1")]
    [InlineData("23.5|42|Tumulus#9@0|1")]
    public void InvalidBreakDoesNotOpenAnOrdinaryFloor(string payload)
    {
        using var host = Peer(1);
        Assert.Null(Receive(host, "INTERBREAK|" + payload, 2));
        Assert.False(host.TryConsumeInterBreakableGroundEvents(out _));
    }

    [Fact]
    public void SharedWallHitsBelongToTheActualAttacker()
    {
        using var host = Peer(1);
        using var other = Peer(3);
        var wire = Receive(host, "INTERBREAK|23|42|PrisonStart#3@0|1|1|2", 2);
        Assert.Equal("INTERBREAK|23|42|PrisonStart#3@0|1|2|2", wire?.TrimEnd());
        Receive(other, wire!);
        foreach (var peer in new[] { host, other })
        {
            Assert.True(peer.TryConsumeInterBreakableGroundEvents(out var events));
            var hit = Assert.Single(events);
            Assert.Equal((BreakableKind.SecretWall, 2, 2), (hit.Kind, hit.UserId, hit.WallHits));
            NetNode.ReleaseConsumedList(events);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(712065224)]
    [InlineData(1073741831)]
    public void EncounterMessagesKeepSameTileInSeparateRooms(int room)
    {
        using var host = Peer(1);
        var shrine = new ShrinePulse(int.MaxValue, new(65535, 65535), false, room);
        Receive(host, shrine.Pack(), 2);
        Assert.True(host.TryConsumeShrines(out var shrines));
        Assert.Equal(shrine, Assert.Single(shrines));
        NetNode.ReleaseConsumedList(shrines);

        var world = new WorldSpawnPulse(int.MaxValue, new(WorldSpawnKind.Statue, 65535, 65535, 65535), room);
        Receive(host, world.Pack(), 2);
        Assert.True(host.TryConsumeWorldSpawns(out var spawns));
        Assert.Equal(world, Assert.Single(spawns));
        NetNode.ReleaseConsumedList(spawns);
    }

    [Theory]
    [InlineData("ClockTower#2131079312@0@plate")]
    [InlineData("ClockTower@pulse")]
    [InlineData("Castle@70596604@plate")]
    [InlineData("Castle@70596604@button")]
    public void MechanismRelayRetainsRoomCellAndRealSender(string key)
    {
        using var host = Peer(1);
        using var other = Peer(3);
        var wire = Receive(host, $"INTERPLATE|1|239|39|17|{key}", 2);
        Assert.NotNull(wire);
        Receive(other, wire);
        foreach (var peer in new[] { host, other })
        {
            Assert.True(peer.TryConsumeInterPressurePlateEvents(out var pulses));
            var pulse = Assert.Single(pulses);
            Assert.Equal((2, 239d, 39d, 17L, key),
                (pulse.UserId, pulse.X, pulse.Y, pulse.Sequence, pulse.LevelId));
            NetNode.ReleaseConsumedList(pulses);
        }
    }

    [Fact]
    public void RelayedDoorRepairCannotClaimTheHostsIdentity()
    {
        using var host = Peer(1);
        using var other = Peer(3);
        var wire = Receive(host, "INTERDOOR|1|5640|936|state_plate_open|0|ClockTower", 2);
        Assert.NotNull(wire);
        Receive(other, wire);
        Assert.True(other.TryConsumeInterDoorEvents(out var events));
        var door = Assert.Single(events);
        Assert.Equal(2, door.UserId);
        Assert.Equal("state_plate_open", door.Action);
        NetNode.ReleaseConsumedList(events);
    }

    [Fact]
    public void RegistryKeepsIdenticalSpawnsInDifferentRooms()
    {
        using var guest = Peer(2);
        Receive(guest, MobWireCodec.BuildMobRegistryLine(51, [
            new(577, 51, "Shield|Shield", 504, 1488),
            new(578, 51, "Shield|Shield", 504, 1488, room: 418),
            new(579, 51, "Shield|Shield", 504, 1488, 578, elite: true, hostSpawn: true, room: 418)
        ]));
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(new[] { 0, 418, 418 }, entries.Select(e => e.Room));
        Assert.Equal(578, entries[2].SummonerId);
        Assert.True(entries[2].Elite && entries[2].HostSpawn);
        NetNode.ReleaseConsumedList(entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(418)]
    [InlineData(1073741825)]
    public void DelayedHitKeepsItsOriginalRoomAndDamage(int room)
    {
        using var host = Peer(1);
        var pending = new UnboundMobHits<object>();
        pending.Add(new object(), 51, 10, new ClientHitIntent(1550, 130, 504, 1488, "Shield", room));
        pending.Drain(51, 210, _ => 578, (id, hit) =>
            Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(id, 51)]), 3));
        Assert.True(host.TryConsumeMobHits(out var hits));
        var hit = Assert.Single(hits);
        Assert.Equal(room, hit.Room);
        Assert.Equal(130, hit.DamageHint);
        Assert.Equal(1550, hit.Hp);
        NetNode.ReleaseConsumedList(hits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameTileDeathSelectsOnlyTheEnemyInTheRegisteredRoom(bool first)
    {
        var deaths = new EarlyMobDeaths<object>();
        var main = new object();
        var side = new object();
        var other = new object();
        void Die() => deaths.Confirm(new(1, 578, 504, 1488, 51, "Shield"),
            [new(main, 504, 1488), new(side, 504, 1488, 418), new(other, 504, 1488, 420)], 10);
        if (first) Die();
        var type = first ? "Shield" : EarlyMobDeaths<object>.Marker + "Shield";
        Assert.True(deaths.Intercept(new(578, 51, type, 504, 1488, room: 418), first, 11));
        if (!first) Die();
        var applied = new List<object>();
        deaths.Resolve(51, 210, _ => false, (_, actor, _) => applied.Add(actor));
        Assert.Same(side, Assert.Single(applied));
    }
}

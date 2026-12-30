using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void SummonsAtOnePositionKeepDistinctIdsAndOnlyTheHostsParent()
    {
        using var guest = Peer(2);
        using var host = Peer(1);
        var batch = MobWireCodec.BuildMobRegistryLine(51, [
            new(17, 51, "S_Fly|S_Fly", 240, 48, 9),
            new(18, 51, "S_Fly|S_Fly", 240, 48, 9),
            new(19, 51, "S_Fly|S_Fly", 240, 48, 10),
            new(20, 51, "S_Fly|S_Fly", 240, 48),
            new(9, 51, "Hammer|Hammer", 240, 48)
        ]);
        Receive(host, batch, 2);
        Assert.False(host.TryConsumeMobRegistry(out _));
        Receive(guest, batch);
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(new[] { 17, 18, 19, 20, 9 }, entries.Select(e => e.NetId));
        Assert.Equal(new[] { 9, 9, 10, 0, 0 }, entries.Select(e => e.SummonerId));
        Assert.All(entries, entry => Assert.Equal(51, entry.Generation));
        NetNode.ReleaseConsumedList(entries);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("18")]
    [InlineData("invalid")]
    public void SummonWithInvalidParentStillHasItsOwnNetworkId(string field)
    {
        using var guest = Peer(2);
        Receive(guest, $"MOBREG|51|18,S_Fly%7CS_Fly,240,48,{field}");
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        var child = Assert.Single(entries);
        Assert.Equal(18, child.NetId);
        Assert.Equal(0, child.SummonerId);
        NetNode.ReleaseConsumedList(entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EarlyMobDeathRequiresBothReliableMessagesAndOnlyUsesSpawnCoordinates(bool deathFirst)
    {
        using var guest = Peer(2);
        const string type = "Zombie|Zombie";
        var wireType = deathFirst ? type : EarlyMobDeaths<object>.Marker + type;
        Receive(guest, MobWireCodec.BuildMobRegistryLine(19, [new(17, 19, wireType, 120, 240)]));
        Receive(guest, MobWireCodec.BuildMobDieLine(new(1, 17, 126, 241, 19, type)));
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.True(guest.TryConsumeMobDies(out var deaths));
        var entry = Assert.Single(entries);
        var die = Assert.Single(deaths);
        NetNode.ReleaseConsumedList(entries);
        NetNode.ReleaseConsumedList(deaths);
        Assert.Equal(wireType, entry.Type);

        var tracker = new EarlyMobDeaths<object>();
        var victim = new object();
        var neighbour = new object();
        var killed = new List<(int, object)>();
        void Confirm() => tracker.Confirm(die, [new(victim, 120, 240), new(neighbour, 126, 241)], 0);
        void Register() => Assert.True(tracker.Intercept(entry, deathFirst, 0));
        void Resolve() => tracker.Resolve(19, 200, _ => false, (id, mob, _) => killed.Add((id, mob)));
        if (deathFirst) Confirm(); else Register();
        Resolve();
        Assert.Empty(killed);
        if (deathFirst) Register(); else Confirm();
        Resolve();
        Resolve();
        Assert.Equal((17, victim), Assert.Single(killed));
        Assert.False(tracker.Contains(19, 17));
    }

    [Fact]
    public void OrdinaryDeathAtTheSameSpawnDoesNotRewardAnExtraRoamingElite()
    {
        const string type = "Werewolf|Werewolf";
        var tracker = new EarlyMobDeaths<object>();
        var ordinary = new object();
        var extraElite = new object();
        tracker.Confirm(new(1, 4, 200, 24, 19, type),
            [new(extraElite, 60, 24, InitialElite: true), new(ordinary, 60, 24)], 0);
        Assert.True(tracker.Intercept(new(4, 19, type, 60, 24), true, 150));
        var killed = new List<object>();
        tracker.Resolve(19, 160, _ => false, (_, mob, _) => killed.Add(mob));
        Assert.Same(ordinary, Assert.Single(killed));
    }

    [Fact]
    public void EarlyMobDeathDoesNotKillAnUnboundKeyGuardianForAMissingOrdinaryEnemy()
    {
        var tracker = new EarlyMobDeaths<object>();
        var guardian = new object();
        tracker.Confirm(new(1, 4, 200, 24, 19, "Ninja"), [new(guardian, 60, 24, InitialElite: true)], 0);
        Assert.True(tracker.Intercept(new(4, 19, "Ninja", 60, 24), true, 150));
        tracker.Resolve(19, 160, _ => false, (_, _, _) => Assert.Fail("ordinary kill claimed the guardian"));
    }

    [Fact]
    public void EarlyMobDeathKeepsIdenticalTwinsUntilTheSurvivorBinds()
    {
        var tracker = new EarlyMobDeaths<object>();
        var first = new object();
        var second = new object();
        tracker.Confirm(new(1, 4, 200, 24, 19, "Fly"), [new(first, 60, 24), new(second, 60, 24)], 0);
        Assert.True(tracker.Intercept(new(4, 19, "Fly", 60, 24), true, 150));
        tracker.Resolve(19, 160, _ => false, (_, _, _) => Assert.Fail("ambiguous"));
        var killed = new List<object>();
        tracker.Resolve(19, 200, mob => mob == first, (_, mob, _) => killed.Add(mob));
        Assert.Same(second, Assert.Single(killed));
    }

    [Theory]
    [InlineData(5, 19, "Zombie", 100, 0)]
    [InlineData(4, 20, "Zombie", 100, 0)]
    [InlineData(4, 19, "ZombieElite", 100, 0)]
    [InlineData(4, 19, "Zombie", 101, 0)]
    [InlineData(4, 19, "Zombie", 100, 3100)]
    public void EarlyMobDeathRejectsNearbyStaleAndUnrelatedRegistrations(int id, int generation, string type, double x, long ms)
    {
        var tracker = new EarlyMobDeaths<object>();
        tracker.Confirm(new(1, 4, 100, 10, 19, "Zombie"), [new(new object(), 100, 10)], 0);
        tracker.Intercept(new(id, generation, type, x, 10), true, ms);
        tracker.Resolve(19, ms, _ => false, (_, _, _) => Assert.Fail("unexpected death"));
        tracker.Clear();
        Assert.False(tracker.Contains(19, 4));
    }
}

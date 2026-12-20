using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WeaponKillBelongsToTheConfirmedAttackerOnly(bool direct, bool scaling)
    {
        using var host = Peer(1);
        using var guest = Peer(3);
        var first = new WeaponKillReceipts<string>();
        var other = new WeaponKillReceipts<string>();
        int token = first.Record(88, 999, 0, "spear");
        Assert.Equal(token, other.Record(88, 999, 0, "other spear"));
        var source = new NetNode.HitSource(8, scaling, 1.25, 1, 0, Direct: direct) { WeaponStrike = token };
        var hit = new ClientHitIntent(12, 10.5, 55, 70, "Archer", 29, Source: source);
        Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(999, 88)]), 3);
        Assert.True(host.TryConsumeMobHits(out var hits));
        var result = Assert.Single(hits);
        Assert.Equal(source, result.Source);
        NetNode.ReleaseConsumedList(hits);

        string death = MobWireCodec.BuildMobDieLine(new(1, 999, 55, 70, 88, "Archer",
            killerSeat: 3, weaponStrike: result.Source.WeaponStrike));
        Receive(guest, death);
        Assert.True(guest.TryConsumeMobDies(out var dies));
        var confirmed = Assert.Single(dies);
        NetNode.ReleaseConsumedList(dies);
        Assert.Null(other.Take(confirmed, 2, 88, 150));
        Assert.Null(first.Take(confirmed, 3, 89, 150));
        Assert.Equal("spear", first.Take(confirmed, 3, 88, 150));
        Assert.Null(first.Take(confirmed, 3, 88, 160));
    }

    [Fact]
    public void WeaponKillRequiresTheMatchingDeathAndAnActiveStrike()
    {
        var kills = new WeaponKillReceipts<string>();
        int token = kills.Record(88, 999, 1000, "first");
        NetNode.MobDie Die(int id = 999, bool remove = false) =>
            new(1, id, 55, 70, 88, "Archer", remove, killerSeat: 3, weaponStrike: token);
        Assert.Null(kills.Take(Die(998), 3, 88, 1100));
        Assert.Null(kills.Take(Die(remove: true), 3, 88, 1200));
        Assert.Null(kills.Take(Die(), 3, 88, 5000));
        token = kills.Record(88, 999, 6000, "second");
        kills.Clear();
        Assert.Null(kills.Take(Die(), 3, 88, 6100));
        Assert.NotEqual(token, kills.Record(88, 999, 6150, "next level"));
        Assert.Null(kills.Take(Die(), 3, 88, 6200));
    }
}

using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData("fallback")]
    [InlineData("scissors")]
    [InlineData("melee")]
    public void SoreLoserCurseRequiresTheExactLethalStrike(string kind)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var receipts = new WeaponKillReceipts<string>();
        int token = receipts.Record(88, 71, 0, "curse");
        NetNode.HitSource source = kind switch
        {
            "fallback" => default,
            "scissors" => new(2, true, 0, 1, 0, ScissorSwing: -8),
            _ => new(2, true, 0, 1, 0)
        };
        source = source with { WeaponStrike = token };
        const string type = "SoreLooser|SoreLooser";
        var intent = new ClientHitIntent(30, 40, 3, 4, type, 7, Perks: NetNode.ExecutionPerks.NoMercy, Source: source);
        Receive(host, MobWireCodec.BuildMobEventsLine([intent.ToEvent(71, 88)]), 2);
        Assert.True(host.TryConsumeMobHits(out var hits));
        var hit = Assert.Single(hits);
        Assert.Equal(source, hit.Source);
        Assert.Equal(intent.Perks, hit.Perks);
        NetNode.ReleaseConsumedList(hits);
        // An environmental kill reported by the very same client has no
        // strike, even when that player previously attacked this target.
        Assert.Null(receipts.Take(new(1, 71, 3, 4, 88, type, killerSeat: 2), 2, 88, 100));
        Receive(guest, MobWireCodec.BuildMobDieLine(new(1, 71, 3, 4, 88, type,
            killerSeat: 2, weaponStrike: hit.Source.WeaponStrike)));
        Assert.True(guest.TryConsumeMobDies(out var deaths));
        var die = Assert.Single(deaths);
        NetNode.ReleaseConsumedList(deaths);
        Assert.Null(receipts.Take(die, 3, 88, 180));
        Assert.Equal("curse", receipts.Take(die, 2, 88, 200));
        Assert.Null(receipts.Take(die, 2, 88, 201));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    public void PersonalKillCreditSurvivesAZeroSnapshotAndDoesNotPayAWeapon(int killer)
    {
        using var guest = Peer(3);
        var line = MobWireCodec.BuildMobDieLine(new(1, 28, 60, 120, 31, "Zombie", killerSeat: killer));
        Receive(guest, line);
        Assert.True(guest.TryConsumeMobDies(out var deaths));
        var death = Assert.Single(deaths);
        NetNode.ReleaseConsumedList(deaths);
        Assert.Equal(0, death.WeaponStrike);
        var observation = new DeathObservation(7, true).WithConfirmation(death);
        Assert.Equal(killer, observation.KillerSeat);
        Assert.Equal(DeathCredit.Personal, observation.ForRoom(7));
        Assert.Equal(DeathCredit.WorldOnly, observation.ForRoom(9));
        Assert.Equal(killer, observation.WithConfirmation(new(1, 28, 60, 120, 31, "Zombie")).KillerSeat);
        Assert.Equal(0, new NetNode.MobDie(1, 28, 0, 0, 31, "Zombie", despawn: true, killerSeat: killer).KillerSeat);
    }

    [Fact]
    public void SoreLoserFallbackCannotReplaceAnExistingStrikeOrTagOtherMonsters()
    {
        using var host = Peer(1);
        void Report(string type, string origin)
        {
            var update = new NetNode.MobEventUpdate(71, 3, 4, 0, ["hit|0|52|7|" + origin], type, 88);
            Receive(host, MobWireCodec.BuildMobEventsLine([update]), 2);
        }
        Report("Zombie", "k1.strike");
        foreach (var invalid in new[] { "k0.strike", "k1", "k1.guard", "k2.k1.strike",
                     "k1.strike|2|1k21|0|1|0", "k1.strike|2|x|0|1|0" })
            Report("SoreLooser", invalid);
        Assert.False(host.TryConsumeMobHits(out _));
        Report("SoreLooser", "k1.strike");
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(1, Assert.Single(hits).Source.WeaponStrike);
        NetNode.ReleaseConsumedList(hits);
    }

    [Fact]
    public void OnlyAnUnconfirmedSnapshotWaitsForAHitReceipt()
    {
        var death = new ReplicaDeath<string>(16, "mob", (a, b) => a == b) { CreditDeadline = 1250 };
        Assert.True(death.WaitingForCredit(1249));
        Assert.False(death.WaitingForCredit(1250));
        death.Observation = death.Observation.WithConfirmation(new(1, 16, 0, 0, 7, "Zombie"));
        Assert.False(death.WaitingForCredit(1130));
    }

    [Fact]
    public void BatFinisherOnlyTravelsWithItsOwnWeaponStrike()
    {
        using var host = Peer(1);
        var source = new NetNode.HitSource(3, true, 0, 1, 0) { WeaponStrike = 77, BatStun = true };
        var bat = new ClientHitIntent(0, 12, 41, 60, "Zombie", 0, Source: source);
        var ordinary = bat with { Source = source with { WeaponStrike = 78, BatStun = false } };
        Receive(host, MobWireCodec.BuildMobEventsLine([bat.ToEvent(21, 30), ordinary.ToEvent(22, 30)]), 3);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.Equal(source, hits[0].Source);
        Assert.Equal(ordinary.Source, hits[1].Source);
        NetNode.ReleaseConsumedList(hits);
    }

    [Fact]
    public void InvalidKillerCannotClaimADeath()
    {
        using var guest = Peer(2);
        foreach (var id in new[] { "0", "-1", "7", "junk", "2|1" })
            Receive(guest, $"MOBDIE|1|28|60|120|31|Wm9tYmll|by|{id}\n");
        Assert.False(guest.TryConsumeMobDies(out _));
    }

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

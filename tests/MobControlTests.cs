using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(7, true)]
    public void MobControlDeathAffixesStayWithOneGuestHit(int mask, bool rolled)
    {
        using var host = Peer(1);
        using var spectator = Peer(2);
        NetNode.HitSource source = rolled ? new(4, true, 0, 1, 0) { WeaponStrike = 53 } : default;
        var perks = rolled ? NetNode.ExecutionPerks.NoMercy : NetNode.ExecutionPerks.None;
        var marked = new ClientHitIntent(0, 123, 40, 50, "Zombie", 4, Perks: perks,
            Source: source with { OnDeath = (NetNode.DeathControl)mask });
        var other = marked with { Source = source };
        var line = MobWireCodec.BuildMobEventsLine([marked.ToEvent(15, 26), other.ToEvent(16, 26)]);
        Receive(host, line, 3);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.Equal((3, 4, perks, marked.Source), (hits[0].UserId, hits[0].Room, hits[0].Perks, hits[0].Source));
        Assert.Equal(source, hits[1].Source);
        NetNode.ReleaseConsumedList(hits);
        Receive(spectator, MobWireCodec.BuildMobEventsLine([marked.ToEvent(15, 26)]));
        Assert.False(spectator.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData("a0strike")]
    [InlineData("a8strike")]
    [InlineData("a1guard")]
    [InlineData("a7strike|1|x|0|1|0")]
    public void MobControlRejectsInvalidDeathAffixes(string tag)
    {
        using var host = Peer(1);
        var update = new NetNode.MobEventUpdate(11, 5, 6, 0, ["hit|0|20|0|" + tag], "Zombie", 7);
        Receive(host, MobWireCodec.BuildMobEventsLine([update]), 2);
        Assert.False(host.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData(94, 1200, 0)]
    [InlineData(106, 900, 52)]
    [InlineData(107, 24, 11.22)]
    public void MobControlOnlyHostReceivesDamageBonus(int id, int frames, double power)
    {
        using var host = Peer(1);
        using var spectator = Peer(2);
        var effect = new NetNode.MobControl(id, frames, 0, power);
        var request = new ClientHitIntent(0, 0, 40, 50, "Zombie", 4) { Control = effect };
        var line = MobWireCodec.BuildMobEventsLine([request.ToEvent(15, 26)]);
        Receive(host, line, 3);
        Receive(spectator, line);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(effect, Assert.Single(hits).Control);
        NetNode.ReleaseConsumedList(hits);
        Assert.False(spectator.TryConsumeMobHits(out _));
        Assert.True(NetNode.MobControl.TryReadTime($"{id}:{frames}", id, out var clock));
        Assert.Equal(0, clock.Power);
    }

    [Theory]
    [InlineData("control|0|106|900|0")]
    [InlineData("control|0|107|24|NaN")]
    [InlineData("control|0|106|900|1E99")]
    [InlineData("control|0|94|1200|1")]
    [InlineData("control|0|89|60|0")]
    public void MobControlRejectsInvalidOrDisplayOnlyApplications(string payload)
    {
        var update = new NetNode.MobEventUpdate(11, 5, 6, 0, [payload], "Zombie", 7);
        Assert.False(NetNode.MobControl.TryRead(payload, 2, update, out _));
    }

    [Theory]
    [InlineData(88, 120)]
    [InlineData(89, 60)]
    [InlineData(90, 900)]
    [InlineData(91, 178)]
    [InlineData(91, 0)]
    [InlineData(99, 0)]
    public void GuestStrikePreservesElementAndWeaponReceipt(int id, int frames)
    {
        using var host = Peer(1);
        var source = new NetNode.HitSource(1, true, 0, 1, 0) { WeaponStrike = 12, Element = new(id, frames) };
        var hit = new ClientHitIntent(44, 8.1, 7, 8, "Zombie", 2, Source: source);
        var next = hit with { Source = source with { Element = default } };
        Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(27, 21), next.ToEvent(27, 21)]), 3);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(2, hits.Count);
        Assert.Equal(source, hits[0].Source);
        Assert.Equal(next.Source, hits[1].Source);
        NetNode.ReleaseConsumedList(hits);
    }

    [Theory]
    [InlineData("1e5:60")]
    [InlineData("1e88:1201")]
    [InlineData("0e89:-1")]
    [InlineData("xe90:20")]
    [InlineData("1e91:3e91:3")]
    [InlineData("1e99:1")]
    public void GuestStrikeRejectsMalformedElement(string origin) =>
        Assert.False(NetNode.ElementalHit.TryRead(ref origin, out _));

    [Fact]
    public void MobControlBossMarkersExcludeAiAndPhaseFlags()
    {
        Assert.Equal(new[] { 88, 89, 90, 91, 94, 106, 107 }, NetNode.MobControl.BossMarkers.ToArray());
        foreach (int id in NetNode.MobControl.BossMarkers)
            Assert.True(NetNode.MobControl.TryReadTime($"{id}:120", id, out _));
    }

    [Fact]
    public void MobControlGuestBleedBurstOnlyConsumesTheAttackersTimer()
    {
        var timers = new NetNode.GuestBleeds();
        Assert.Equal(180, timers.Update(2, 10, 180));
        Assert.Equal(720, timers.Update(6, 20, 720));
        Assert.Equal(150, timers.Update(6, 40, 0));
        Assert.Equal(0, timers.Update(2, 50, 0));
        Assert.Equal(30, timers.Update(3, 80, 30));
        Assert.Equal(0, timers.Update(6, 111, 0));
    }

    [Fact]
    public void MobControlPreviewProtectsOnlyUntilConfirmationOrTimeout()
    {
        var preview = new ControlPreview();
        preview.Start(23, true, 0);
        Assert.True(preview.Waiting(false, 200));
        Assert.False(preview.Waiting(true, 200));
        preview.Start(23, false, 205);
        Assert.True(preview.Waiting(true, 300));
        Assert.False(preview.Waiting(false, 300));
        Assert.False(preview.Waiting(true, 505));
    }

    [Fact]
    public void MobControlRepeatedTrapDurationRenewsWithoutTreatingPassiveFlagsAsTimers()
    {
        Assert.True(NetNode.MobControl.HasTimer("8.15:24.49"));
        Assert.True(NetNode.MobControl.HasTimer("133:60:2.49"));
        Assert.False(NetNode.MobControl.HasTimer("8.15.49"));
        Assert.False(NetNode.MobControl.HasTimer("5:99999.49.15:0"));
    }

    [Fact]
    public void MobControlStaysBetweenHitsEvenWhenRegistrationIsLate()
    {
        using var host = Peer(1);
        using var other = Peer(3);
        var pending = new UnboundMobHits<object>();
        var mob = new object();
        var strike = new ClientHitIntent(30, 19, 64, 80, "Zombie", 7,
            Source: new NetNode.HitSource(2, true, 0, 1, 0));
        var ice = new NetNode.MobControl(23, 180, 0);
        pending.Add(mob, 4, 10, strike);
        pending.Add(mob, 4, 10, strike with { Damage = 0, Source = default, Control = ice });
        pending.Add(mob, 4, 11, strike with { Damage = 20 });
        pending.Drain(4, 120, _ => 0, (_, _) => Assert.Fail("Unbound"));
        pending.Drain(4, 210, target => ReferenceEquals(target, mob) ? 11 : -1, (id, value) =>
        {
            string line = MobWireCodec.BuildMobEventsLine([value.ToEvent(id, 4)]);
            Receive(host, line, 2);
            Receive(other, line);
        });
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal(3, hits.Count);
        Assert.Equal(19, hits[0].DamageHint);
        Assert.Equal(ice, hits[1].Control);
        Assert.Equal((2, 11, 4, 7, 0d), (hits[1].UserId, hits[1].MobIndex, hits[1].Generation,
            hits[1].Room, hits[1].DamageHint));
        Assert.Equal(20, hits[2].DamageHint);
        Assert.False(hits[2].Control.Valid);
        NetNode.ReleaseConsumedList(hits);
        Assert.False(other.TryConsumeMobHits(out _));
    }

    [Theory]
    [InlineData(23, 180, 0, true)]
    [InlineData(133, 120, 3, true)]
    [InlineData(23, 99999, 0, false)]
    [InlineData(8, 0, 0, false)]
    [InlineData(5, 60, 0, false)]
    [InlineData(15, 60, 1, false)]
    [InlineData(133, 180, 9, false)]
    public void MobControlAllowsOnlyFiniteCombatTimers(int id, int frames, int stacks, bool valid)
    {
        var control = new NetNode.MobControl(id, frames, stacks);
        var message = new NetNode.MobEventUpdate(8, 64, 80, 0, [control.Payload(0)], "Zombie", 4);
        Assert.Equal(valid, NetNode.MobControl.TryRead(control.Payload(0), 2, message, out _));
        Assert.False(NetNode.MobControl.TryRead(control.Payload(0), 1, message, out _));
        Assert.False(NetNode.MobControl.TryRead(control.Payload(-1), 2, message, out _));
        string token = stacks == 0 ? $"{id}:{frames}" : $"{id}:{frames}:{stacks}";
        Assert.Equal(valid, NetNode.MobControl.TryReadTime(token, id, out var timer));
        if (valid) Assert.Equal(control, timer);
        Assert.False(NetNode.MobControl.TryReadTime(token, id + 1, out _));
    }
}

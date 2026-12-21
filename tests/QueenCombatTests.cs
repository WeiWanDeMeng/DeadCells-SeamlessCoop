using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void DraculaRequiresTheCurrentGrabAndPaysEachDrainTickOnce()
    {
        var grip = new BloodGrip();
        grip.Release(23, 900);
        Assert.False(grip.Confirm(23, 1, 920));
        Assert.False(grip.Confirm(22, 2, 925));
        Assert.Equal(0, grip.HealTicks(.5, 10));
        Assert.True(grip.Confirm(23, 2, 1300));
        Assert.True(grip.Confirm(23, 3, 1310));
        Assert.True(grip.Victims.Has(2) && grip.Victims.Has(3));
        Assert.False(grip.Victims.Has(1));
        Assert.False(grip.Confirm(23, 2, 1340));
        Assert.Equal(2, grip.HealTicks(.29, 10));
        Assert.Equal(0, grip.HealTicks(.22, 10));
        Assert.Equal(3, grip.HealTicks(.50, 10));
        Assert.Equal(5, grip.HealTicks(1, 10));
        Assert.Equal(0, grip.HealTicks(1, 10));
        grip.Release(24, 3000);
        Assert.False(grip.Victims.Any);
        Assert.False(grip.Confirm(24, 6, 4000));
        Assert.Equal(0, grip.HealTicks(1, 10));
    }

    [Fact]
    public void BossVictimsSurviveAnotherPlayersRelease()
    {
        var victims = new BossVictims().With(6).With(4).With(1).With(4);
        Assert.True(victims.Valid);
        Assert.Equal(41, victims.Mask);
        Assert.False(victims.Has(7));
        Assert.False(new BossVictims(64).Valid);
        Assert.False(new BossVictims(-1).Valid);
        var others = victims.Without(1);
        Assert.Equal(4, others.First);
        Assert.True(others.Has(6));
        Assert.False(others.Without(4).Without(6).Any);
    }

    [Fact]
    public void BossVictimReceiptsDoNotChoosePlayerOrAmount()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var packet = new NetNode.MobEventUpdate(43, 17, 1, 1,
            ["soulHit|7", "bloodGrip|17", "clockHook|28", "clockHook|28|2", "soulHit|1|3", "bloodGrip|0", "soulHit|-1",
             "clockMiss|41", "bloodGrip|17|6", "soulHit|99999999999", "bloodGrip|", "soulHit|+15",
             "gazeHit|93", "gazeHit|93|6", "gazeHit|0", "frenzyHit|101", "slashMiss|102",
             "frenzyHit|101|2", "slashMiss|0"], "Death", 43);
        var line = MobWireCodec.BuildMobEventsLine([packet]);
        Receive(host, line, 6);
        Receive(guest, line);
        Assert.False(guest.TryConsumeMobAttacks(out _));
        Assert.True(host.TryConsumeMobAttacks(out var hits));
        Assert.Equal(new[] { NetNode.SoulReport, NetNode.BloodReport, NetNode.HookReport, NetNode.HookMiss,
            NetNode.GazeReport, NetNode.FrenzyReport, NetNode.FrenzyMiss }, hits.Select(x => x.SkillId));
        Assert.Equal(new[] { 7, 17, 28, 41, 93, 101, 102 }, hits.Select(x => x.AttackSeq));
        Assert.All(hits, x => Assert.True(x.TargetUserId == 6 && x.Generation == 43 && x.Index == 43));
        NetNode.ReleaseConsumedList(hits);
    }

    [Fact]
    public void MedusaConsumesOneResultPerSwingEvenWithLateHitsAndMultipleVictims()
    {
        var swing = new FrenzyStrike();
        var players = new BossVictims().With(2).With(3).With(6);
        swing.Release(14, players, 0);
        Assert.False(swing.Confirm(14, 2, false, 55));
        Assert.False(swing.Confirm(14, 2, true, 65));
        Assert.False(swing.Confirm(14, 5, true, 122));
        Assert.True(swing.Awaiting(200));
        Assert.True(swing.Confirm(14, 6, true, 240));
        Assert.False(swing.Confirm(14, 3, true, 360));
        Assert.False(swing.Awaiting(360));
        swing.Release(17, players, 400);
        Assert.False(swing.Hit);
        Assert.False(swing.Confirm(14, 3, true, 410));
        Assert.False(swing.Confirm(17, 2, true, 901));
        Assert.False(swing.Awaiting(901));
        swing.Release(20, players.Without(6), 1000);
        Assert.False(swing.Confirm(20, 3, false, 1070));
        Assert.False(swing.Confirm(20, 2, false, 1150));
        Assert.False(swing.Awaiting(1160));
    }

    [Fact]
    public void QueenCountsOneReplyPerBladeAndPerGuestUntilComboResets()
    {
        var combo = new QueenCombo();
        Assert.False(combo.Accept(12, 2));
        combo.Released(12);
        combo.Released(15);
        Assert.False(combo.Accept(12, 1));
        Assert.True(combo.Accept(15, 3));
        Assert.True(combo.Accept(12, 2));
        Assert.True(combo.Accept(12, 3));
        Assert.False(combo.Accept(12, 2));
        Assert.True(combo.Accept(15, 6));
        Assert.False(combo.Accept(15, 7));
        combo.Reset();
        Assert.False(combo.Accept(15, 2));
        combo.Released(31);
        Assert.True(combo.Accept(31, 2));
    }

    [Fact]
    public void QueenSourceSurvivesWeaponReceiptsElementsAndScissors()
    {
        using var host = Peer(1);
        foreach (var kind in Enum.GetValues<NetNode.QueenSource>())
        {
            var source = new NetNode.HitSource(2, true, .4, 1.2, 5)
            {
                QueenAttack = kind, WeaponStrike = 19, Element = new(90, 111)
            };
            var scissor = source with { WeaponStrike = 0, ScissorSwing = -23 };
            var hit = new ClientHitIntent(44, 9, 5, 66, "Queen", 1, Source: source);
            Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(12, 6),
                (hit with { Source = scissor }).ToEvent(12, 6)]), 3);
            Assert.True(host.TryConsumeMobHits(out var hits));
            Assert.Equal(2, hits.Count);
            Assert.Equal(source, hits[0].Source);
            Assert.Equal(scissor, hits[1].Source);
            NetNode.ReleaseConsumedList(hits);
        }
    }

    [Fact]
    public void QueenAndServantFeedbackIsHostOnlyAndBoundToSender()
    {
        using var host = Peer(1);
        using var other = Peer(2);
        var packet = new NetNode.MobEventUpdate(42, 12, 18, 1,
            ["queen|4|17", "queen|9|20", "queen|3|0", "queen|12|2", "queen|4|17|6",
             "queen|10|34", "queen|10|0", "queen|10|", "queen|11|5", "flailHit|3", "flailHit|-1", "javelinStop|45"], "Queen", 11);
        var line = MobWireCodec.BuildMobEventsLine([packet]);
        Receive(host, line, 3);
        Receive(other, line);
        Assert.False(other.TryConsumeMobAttacks(out _));
        Assert.False(host.TryConsumeMobHits(out _));
        Assert.True(host.TryConsumeMobAttacks(out var reports));
        Assert.Equal(new[] { "queen", "queen", "queen", "flailHit", "javelinStop" }, reports.Select(r => r.SkillId));
        Assert.Equal(new[] { 17, 20, 34, 3, 45 }, reports.Select(r => r.AttackSeq));
        Assert.Equal((int)NetNode.QueenReaction.Grabbed, reports[2].Data);
        Assert.All(reports, r => Assert.True(r.TargetUserId == 3 && r.Generation == 11 && r.Index == 42));
        NetNode.ReleaseConsumedList(reports);
    }

    [Theory]
    [InlineData(23, "23:112", "affectFrost")]
    [InlineData(8, "8:7", "affectStun")]
    [InlineData(15, "15:70", "affectRoot")]
    [InlineData(46, "46:21", "affectPetrify")]
    [InlineData(133, "133:60:3", "affectSlow")]
    public void BossControlArtworkOnlyAcceptsBoundedClocks(int id, string token, string icon)
    {
        Assert.Equal(icon, NetNode.MobControl.BossIcon(id));
        Assert.False(NetNode.MobControl.BossMarkers.Contains(id));
        Assert.True(NetNode.MobControl.TryReadTime(token, id, out _));
        Assert.False(NetNode.MobControl.TryReadTime(id + ":99999", id, out _));
        Assert.Null(NetNode.MobControl.BossIcon(5));
    }
}

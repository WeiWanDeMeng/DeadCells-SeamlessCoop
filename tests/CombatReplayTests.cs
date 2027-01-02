using SeamlessCoop.Ghost;
using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void RemoteCameraSuppressionEndsWithTheImpactEvenOnFailure()
    {
        Assert.True(WeaponCamera.ShouldSuppress(true));
        Assert.False(WeaponCamera.ShouldSuppress(false));
        using (new WeaponCamera.Impact(false)) Assert.False(WeaponCamera.ShouldSuppress(false));
        static void InterruptImpact()
        {
            using var remote = new WeaponCamera.Impact(true);
            Assert.True(WeaponCamera.ShouldSuppress(false));
            using (new WeaponCamera.Impact(false)) Assert.True(WeaponCamera.ShouldSuppress(false));
            using (new WeaponCamera.Impact(true)) Assert.True(WeaponCamera.ShouldSuppress(false));
            Assert.True(WeaponCamera.ShouldSuppress(false));
            throw new InvalidOperationException("interrupted projectile");
        }
        Assert.Throws<InvalidOperationException>(InterruptImpact);
        Assert.False(WeaponCamera.ShouldSuppress(false));
    }

    [Theory]
    [InlineData(true, true, "PrisonStart", null, true)]
    [InlineData(true, true, "PrisonStart", "PrisonArmory", false)]
    [InlineData(true, false, "PrisonStart", null, false)]
    [InlineData(true, false, "PrisonStart", "PrisonArmory", false)]
    [InlineData(false, true, "PrisonStart", null, false)]
    [InlineData(true, true, "TrainingDojo", null, false)]
    [InlineData(true, true, "PrisonStart", "TrainingArmory", false)]
    [InlineData(true, true, "BossRush", null, false)]
    public void OrdinaryWeaponsOnlyForGuestsMissingTheirStartingRoom(bool guest, bool unlocked,
        string biome, string? room, bool expected) =>
        Assert.Equal(expected, StartingEquipment.NeedsOrdinaryStart(guest, unlocked, biome,
            ["PrisonStart", "PrisonIntro", null, room, "PrisonCombat"]));

    [Theory]
    [InlineData("Lightning", true)]
    [InlineData("LightningBolt", true)]
    [InlineData("LightningWhip", false)]
    [InlineData("LightningRod", false)]
    [InlineData("ThunderShield", false)]
    public void BeamGuardDoesNotDisableOtherElectricItems(string kind, bool beam) =>
        Assert.Equal(beam, LightningArc.IsBeam(kind));

    [Theory]
    [InlineData("KingScepter")]
    [InlineData("kingscepter")]
    [InlineData("Katana")]
    [InlineData("Scissor")]
    [InlineData("ElbowBlades")]
    [InlineData("HandHook")]
    [InlineData("TentacleWhip")]
    [InlineData("HeavyAxe")]
    [InlineData("WreckingBall")]
    [InlineData("BarrelLauncher")]
    [InlineData("AdeleScythe")]
    [InlineData("NunchuckPan")]
    [InlineData("QueenRapier")]
    [InlineData("QuickFists")]
    [InlineData("Burner")]
    [InlineData("ThrowingSpear")]
    [InlineData("Bible")]
    [InlineData("FlameThrower")]
    [InlineData("OilSword")]
    [InlineData("Freeze")]
    [InlineData("LightningWhip")]
    [InlineData("BehemothHammer")]
    [InlineData("GoldDigger")]
    [InlineData("GoldDiggerEvolved")]
    [InlineData("golddiggerevolved")]
    [InlineData("GiantStaff")]
    [InlineData("PureNail")]
    [InlineData("Trident")]
    [InlineData("SnakeFang")]
    [InlineData("TPSword")]
    [InlineData("Club")]
    [InlineData("ClubBroken")]
    [InlineData("SnakeSwordWeapon")]
    [InlineData("SnakeSwordWeaponAlt")]
    [InlineData("SnakeSwordSwap")]
    [InlineData("CombinedTickScythe")]
    [InlineData("TickScytheLeft")]
    [InlineData("TickScytheRight")]
    [InlineData("CrossBowOffHand")]
    [InlineData("MultiCrossBowOffHand")]
    [InlineData("FrostCrossBowOffHand")]
    [InlineData("HardLightSword")]
    [InlineData("HardLightGun")]
    [InlineData("AlchemicGun")]
    [InlineData("ThrowingTorch")]
    [InlineData("Lantern")]
    [InlineData("LanternOffHand")]
    [InlineData("EvilSword")]
    public void RemoteControllersWithOwnerCallbacksMustStayOnTheWielder(string kind) =>
        Assert.True(RemoteWeaponReplay.NeedsOwner(kind));

    [Theory]
    [InlineData("StartShield", "blockWoodenShield")]
    [InlineData("WarriorShield", "blockEndWarriorShield")]
    [InlineData("Shield", "block")]
    [InlineData("AreaShield", "blockPunishementShield")]
    [InlineData("BumpShield", "blockEndBump")]
    [InlineData("Rampart", "blockRampart")]
    [InlineData("DashShield", "blockEndDashShield")]
    [InlineData("BloodShield", "blockBloodShield")]
    [InlineData("GreedShield", "blockEndGreedShield")]
    [InlineData("SpikeShield", "blockSpikeShield")]
    [InlineData("ParryShield", "blockEndParryShield")]
    [InlineData("HoldShield", "blockHoldShield")]
    [InlineData("ThunderShield", "blockEndLightningShield")]
    [InlineData("IceShield", "blockIceShield")]
    [InlineData("AlucardShield", "blockEndAAlucardShieldwithSword")]
    public void EveryShieldReplaysOnlyTheBodyPose(string kind, string pose)
    {
        Assert.True(RemoteWeaponReplay.NeedsOwner(kind));
        Assert.True(RemoteWeaponReplay.IsShieldPose(pose));
    }

    [Theory]
    [InlineData("blockedHit")]
    [InlineData("blockTeleport")]
    [InlineData("idle")]
    [InlineData("atkPureNailDownA")]
    [InlineData(null)]
    public void UnrelatedPosesDoNotRetireAWeapon(string? pose) =>
        Assert.False(RemoteWeaponReplay.IsShieldPose(pose));

    [Fact]
    public void FallingKeepsTheNativeTimerAndRecoversOnlyAMissingReturn()
    {
        var watch = new FallReturnCheck();
        Assert.Equal(FallReturn.Wait, watch.Observe(true, true, false));
        Assert.Equal(FallReturn.Wait, watch.Observe(true, false, false));
        Assert.Equal(FallReturn.Wait, watch.Observe(true, true, false));
        Assert.Equal(FallReturn.Wait, watch.Observe(true, false, true));
        Assert.Equal(FallReturn.Wait, watch.Observe(true, false, false));
        Assert.Equal(FallReturn.Resume, watch.Observe(true, false, false));
    }

    [Fact]
    public void NormalReturnDeathOrLevelChangeCancelsFallRecovery()
    {
        var watch = new FallReturnCheck();
        Assert.Equal(FallReturn.Wait, watch.Observe(true, false, false));
        Assert.Equal(FallReturn.Forget, watch.Observe(false, false, false));
    }

    [Theory]
    [InlineData("KingsSpear")]
    [InlineData("ParryBlade")]
    [InlineData("CrossBow")]
    [InlineData("MultiCrossBow")]
    [InlineData("FrostCrossBow")]
    [InlineData("ExplosiveCrossBowOffHand")]
    [InlineData("StartSword")]
    [InlineData("GodAxe")]
    [InlineData(null)]
    public void OrdinaryReplaysKeepWorkingForUnrelatedKinds(string? kind) =>
        Assert.False(RemoteWeaponReplay.NeedsOwner(kind));

    [Fact]
    public void SameFrameWeaponUpdatesKeepBothSlotsAndOnlyLatestAmmoPerSlot()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        foreach (var message in new[] { "INV|6|Lightning|1|83", "INV|6|Misericord|0|72",
                     "INV|6|Anathema|1|84|2", "INV|6|Anathema|1|84|1" })
            Receive(guest, Receive(host, message, 6)!);

        // A burst can arrive before the first position. Keep it until the ghost exists.
        Assert.False(guest.TryConsumeRemoteWeaponSnapshots(out _));
        Receive(guest, NetNode.BuildPosLine(6, 1, 2, 1, "A", 1, 0, 0, 0));
        Assert.True(guest.TryConsumeRemoteWeaponSnapshots(out var updates));
        Assert.Equal(2, updates.Count);
        Assert.Contains(updates, w => w.Id == 6 && w.Slot == 0 && w.Kind == "Misericord" &&
            w.PermanentId == 72 && w.Ammo == null);
        Assert.Contains(updates, w => w.Id == 6 && w.Slot == 1 && w.Kind == "Anathema" &&
            w.PermanentId == 84 && w.Ammo == 1);
        NetNode.ReleaseConsumedList(updates);
        Assert.False(guest.TryConsumeRemoteWeaponSnapshots(out _));
    }

    [Fact]
    public void EggExplosionReachesAnotherGuestOnlyAsASameRoomEffect()
    {
        using var host = Peer(1);
        using var observer = Peer(3);
        var burst = new EggBurst(600, 155);
        Receive(observer, Receive(host, $"ATK|2|{burst.Pack()}|-1|409|8|ATK", 2)!);
        foreach (var peer in new[] { host, observer })
        {
            Assert.True(peer.TryConsumeRemoteAttacks(out var attacks));
            var fx = Assert.Single(attacks);
            Assert.Equal(2, fx.Id);
            Assert.True(EggBurst.TryRead(fx, 409, 8, out var received));
            Assert.Equal(burst, received);
            Assert.False(EggBurst.TryRead(fx, 409, 0, out _));
            Assert.False(EggBurst.TryRead(fx, 410, 8, out _));
            Assert.False(peer.TryConsumeRemoteAttacks(out _));
            Assert.False(peer.TryConsumeRemoteWeaponSnapshots(out _));
        }
    }

    [Theory]
    [InlineData("__sc_egg,1,")]
    [InlineData("__sc_egg,0,1,2")]
    [InlineData("__sc_egg,100001,2")]
    [InlineData("__sc_egg,0,-100001")]
    public void InvalidEggExplosionsAreIgnored(string text) =>
        Assert.False(EggBurst.TryRead(new(2, text, -1, 25, 0, RemoteAttackAction.Attack), 25, 0, out _));

    [Theory]
    [InlineData((int)LightningEffect.Beam)]
    [InlineData((int)LightningEffect.Whip)]
    [InlineData((int)LightningEffect.WhipFront)]
    [InlineData((int)LightningEffect.ThunderShield)]
    [InlineData((int)LightningEffect.AreaShield)]
    public void RemoteBoltIsJustOneFxEventEvenIfNoInterruptFollows(int effectId)
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var baseline = Receive(host, "HP|6|93|120|93|0|0", 6);
        Receive(guest, baseline!);
        var effect = (LightningEffect)effectId;
        int start = effect == LightningEffect.WhipFront ? 164 : 15;
        var arc = new LightningArc(start, -18, 121, -23, -12, 0xE4F6FF, 0x68BDFF, effect);
        var forwarded = Receive(host, $"ATK|1|{arc.Pack()}|-1|833|9|ATK", 6);
        Assert.NotNull(forwarded);
        Receive(guest, forwarded);
        foreach (var peer in new[] {host, guest})
        {
            Assert.True(peer.TryConsumeRemoteAttacks(out var events));
            var visual = Assert.Single(events);
            Assert.Equal(6, visual.Id);
            Assert.True(LightningArc.TryRead(visual, 833, 9, out var decoded));
            Assert.Equal(arc, decoded);
            Assert.False(LightningArc.TryRead(visual, 833, 0, out _));
            Assert.False(LightningArc.TryRead(visual, 834, 9, out _));
            NetNode.ReleaseConsumedList(events);
            Assert.False(peer.TryConsumeRemoteAttacks(out _));
            Assert.False(peer.TryConsumeMobHits(out _));
            Assert.True(peer.TryGetRemoteHpSnapshots(out var health));
            Assert.Equal(93, Assert.Single(health).Life);
            NetNode.ReleaseConsumedList(health);
        }
    }

    [Theory]
    [InlineData("__sc_arc,0,0,0,0,8,12,45")]
    [InlineData("__sc_arc,0,0,100000,0,8,12,45")]
    [InlineData("__sc_arc,0,0,-23,0,8,12,45,13")]
    [InlineData("__sc_arc,0,0,-23,0,8,12,45,5")]
    [InlineData("__sc_arc,721,0,-23,0,8,12,45,2")]
    [InlineData("__sc_arc,0,0,0,12,-9,broken")]
    [InlineData("Lightning")]
    public void OnlyBoundedNonEmptyParticleSegmentsAreAccepted(string text) =>
        Assert.False(LightningArc.TryRead(new(2, text, -1, 25, 0, RemoteAttackAction.Attack), 25, 0, out _));

    [Theory]
    [InlineData(20)]
    [InlineData(120)]
    [InlineData(200)]
    public void HitsBeforeTheRegistryArrivesReachTheHostExactlyOnce(int delay)
    {
        using var host = Peer(1);
        var pending = new UnboundMobHits<object>();
        var mob = new object();
        var other = new object();
        var first = new ClientHitIntent(72, 28.5, 192, 240, "Archer");
        pending.Add(mob, 43, 0, first);
        pending.Add(other, 43, 2, first);
        // A position correction can make the next hit report the same absolute life.
        pending.Add(mob, 43, 10, first);
        pending.Add(mob, 43, 15, first with { Life = 0, Damage = 90 });
        void Send(int id, ClientHitIntent hit) =>
            Receive(host, MobWireCodec.BuildMobEventsLine([hit.ToEvent(id, 43)]), 2);
        pending.Drain(43, delay, _ => 0, Send);
        Assert.False(host.TryConsumeMobHits(out _));
        pending.Drain(43, delay * 2, target => ReferenceEquals(target, mob) ? 28 : -1, Send);
        Assert.Equal(0, pending.Count);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Equal([28.5, 28.5, 90.0], hits.Select(h => h.DamageHint));
        Assert.Equal([72, 72, 0], hits.Select(h => h.Hp));
        Assert.All(hits, h =>
        {
            Assert.Equal(2, h.UserId);
            Assert.Equal(28, h.MobIndex);
            Assert.Equal(43, h.Generation);
        });
        NetNode.ReleaseConsumedList(hits);
        pending.Drain(43, 900, _ => 28, Send);
        Assert.False(host.TryConsumeMobHits(out _));
    }

    [Fact]
    public void NoDelayedDamageAfterMapChangeDisposalOrTimeout()
    {
        var queue = new UnboundMobHits<object>();
        var mob = new object();
        var hit = new ClientHitIntent(16, 4, 10, 32, "Archer");
        void Unexpected(int id, ClientHitIntent value) => Assert.Fail("Stale hit");
        queue.Add(mob, 1, 0, hit);
        queue.Drain(2, 100, _ => 8, Unexpected);
        queue.Add(mob, 2, 100, hit);
        queue.Drain(2, 2101, _ => 8, Unexpected);
        queue.Add(mob, 2, 2200, hit);
        queue.Drain(2, 2210, _ => -1, Unexpected);
        for (int i = 0; i < 200; i++) queue.Add(mob, 2, 2300, hit);
        Assert.Equal(128, queue.Count);
        queue.Clear();
        queue.Drain(2, 2350, _ => 8, Unexpected);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void HealthDoesNotFollowMovementOrRewindWhenTheHitQueueRunsLast()
    {
        using var guest = Peer(4);
        void State(int life, double frame) => Receive(guest, MobWireCodec.BuildMobStatesLine(
            [new(7, 10, 20, -1, life, 180, "idle", "Archer", "", 42, frame)]));
        void Hit(int life) => Receive(guest, MobWireCodec.BuildMobEventsLine(
            [new(7, 10, 20, -1, [$"hit|{life}"], "Archer", 42)]));

        State(180, 1);
        Hit(150);
        Receive(guest, MobWireCodec.BuildMobMovesLine([new(7, 35, 20, 1, "run", 42, 18)]));
        Assert.True(guest.TryConsumeMobStates(out var states));
        var hp = new ClientMobHealth().WithState(Assert.Single(states));
        Assert.True(guest.TryConsumeMobHits(out var hits));
        Assert.True(hp.TryHit(Assert.Single(hits), 180, out var afterFirst));
        Assert.Equal(150, afterFirst.Life);

        Hit(126);
        State(96, 9);
        Assert.True(guest.TryConsumeMobMoves(out var moves));
        Assert.True(guest.TryConsumeMobStates(out var later));
        var latest = Assert.Single(later);
        Assert.True(Assert.Single(moves).Time > latest.Time);
        hp = afterFirst.WithState(latest);
        Assert.Equal(96, hp.Life);
        Assert.True(guest.TryConsumeMobHits(out var older));
        Assert.False(hp.TryHit(Assert.Single(older), 180, out var kept));
        Assert.Equal(hp, kept);
        Hit(50);
        Assert.True(guest.TryConsumeMobHits(out var newest));
        Assert.True(hp.TryHit(Assert.Single(newest), 180, out var final));
        Assert.Equal(50, final.Life);
        Assert.Equal(50, final.WithState(latest).Life);
        State(172, 20);
        Assert.True(guest.TryConsumeMobStates(out var phase));
        Assert.Equal(172, final.WithState(Assert.Single(phase)).Life);
    }
}

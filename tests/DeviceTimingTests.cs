using SeamlessCoop.Interaction;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class DeviceTimingTests
{
    [Fact]
    public void ClockRepairsDriftWithoutRewindingOnQueuedOrStaleSamples()
    {
        var time = new DeviceTiming();
        Assert.False(time.Ready);
        time.Observe(330, 90);
        Assert.Equal(240, time.Shift);
        time.Observe(375, 147); // 200 ms later
        time.Observe(360, 151);
        Assert.Equal(240, time.Shift);
        time.Observe(465, 225); // one heartbeat missing
        Assert.Equal(240, time.Shift);
        time.Observe(510, 90);
        Assert.Equal(420, time.Shift);
    }

    [Fact]
    public void QueuedSamplesAndBackwardOffsetsDoNotReplayTheLastShot()
    {
        var time = new DeviceTiming();
        time.Observe(600, 300);
        time.Observe(645, 492);
        time.Observe(690, 492);
        time.Observe(735, 492);
        time.Advance(492);
        double previous = 492 + time.Shift;
        for (int local = 493; local < 740; local++)
        {
            time.Advance(local);
            Assert.True(local + time.Shift > previous);
            previous = local + time.Shift;
        }
        double high = -1;
        Assert.Equal(115, DeviceTiming.PriorShot(ref high, 115));
        Assert.Equal(115, DeviceTiming.PriorShot(ref high, 121));
        Assert.Equal(117, DeviceTiming.PriorShot(ref high, 117));
        Assert.Equal(121, DeviceTiming.PriorShot(ref high, 122));
        Assert.Equal(760, DeviceTiming.PriorShot(ref high, 760));
    }

    [Fact]
    public void PivotVariationIsSharedAcrossPeersAndKeepsTheNativeRange()
    {
        var atPivot = DeviceTiming.PivotOffset(500730, 104, 229, 2);
        Assert.InRange(atPivot, -.2, .2);
        Assert.NotEqual(atPivot, DeviceTiming.PivotOffset(500730, 112, 225, 1));
        Assert.NotEqual(atPivot, DeviceTiming.PivotOffset(500731, 104, 229, 2));
        Assert.Equal(atPivot, DeviceTiming.PivotOffset(500730, 104, 229, 2));
    }

    [Fact]
    public void WallSawRecalibrationCannotForceAnImmediateSecondShot()
    {
        Assert.InRange(DeviceTiming.SawCooldown(58, 60, 59), 58.6, 59.4);
        Assert.Equal(0, DeviceTiming.SawCooldown(10, 60, 0));
        Assert.Equal(1, DeviceTiming.SawCooldown(60, 60, 1));
        Assert.Equal(50, DeviceTiming.SawCooldown(130, 60, 0, waking: true));
        Assert.Equal(0, DeviceTiming.SawCooldown(120, 60, 0, waking: true));
        Assert.Equal(59, DeviceTiming.SawCooldown(122, 60, 59, waking: true));
    }

    [Fact]
    public void MarkerCannotReissueAPreviousBarrelAfterReentry()
    {
        int high = -1;
        double last = -1;
        var fired = new List<int>();
        foreach (var frame in new[] { 14593d, 14679.9, 14745.2, 14802.9, 14897.1, 14981.2, 14897.1, 15049.3 })
        {
            var (cycle, step) = DeviceTiming.BarrelPhase(frame, 0, 2.5);
            if (DeviceTiming.ReleaseBarrel(cycle, step, high, last, frame)) fired.Add(cycle);
            high = Math.Max(high, cycle);
            last = frame;
        }
        Assert.Equal([97, 98, 99, 100], fired);
    }

    [Fact]
    public void SpikesRetainNativeDurationsAndOneTransitionAtTheBoundary()
    {
        Assert.Equal(17, DeviceTiming.SpikeTimer(43, 60, 30, true, 1));
        Assert.Equal(.001, DeviceTiming.SpikeTimer(68, 60, 30, true, 51));
        Assert.Equal(22, DeviceTiming.SpikeTimer(68, 60, 30, false, 30));
        Assert.Equal(29, DeviceTiming.SpikeTimer(59, 60, 30, false, 29));
        Assert.Equal(75, DeviceTiming.SpikeTimer(150, 90, 45, true, 4));
    }

    [Fact]
    public void WallKeepsItsStaggerAndFullPreviewAfterDifferentLoadTimes()
    {
        const double half = 78, quiet = 60;
        foreach (var first in new double[] { 78, 138, 216 })
        {
            foreach (var drift in new double[] { -70, -17, 0, 12, 53, 78 })
            {
                double now = first + 1560 + drift;
                for (int i = 0; i < 4; i++)
                {
                    var shift = DeviceTiming.WallGapShift(now, first, half, quiet, true);
                    Assert.InRange(quiet + shift, 30, 90);
                    Assert.Equal(18, (half + shift) - (quiet + shift));
                    now += 2 * half + shift;
                }
                Assert.Equal(0, System.Math.IEEERemainder(now - first, 2 * half));
            }
        }
        Assert.Equal(-9, DeviceTiming.WallGapShift(99, 78, half, quiet, false));
        Assert.Equal(0, DeviceTiming.WallGapShift(78.5, 78, half, quiet, false));
    }

    [Fact]
    public void BarrelReentryMaintainsTheResetTickAndReleaseIdentity()
    {
        Assert.Equal((0, -1), DeviceTiming.BarrelPhase(28, .5, 2));
        Assert.Equal((1, 0), DeviceTiming.BarrelPhase(30, .5, 2));
        Assert.Equal((1, 60), DeviceTiming.BarrelPhase(150, .5, 2));
        Assert.Equal((2, 0), DeviceTiming.BarrelPhase(152, .5, 2));
        Assert.Equal((6, 0), DeviceTiming.BarrelPhase(640, .5, 2));
    }

    [Fact]
    public void RemoteActivationIsScopedToOriginalMarkerFloorAndRelease()
    {
        var p = new DevicePulse(2, DeviceKind.BarrelHit, "Distillery#47326@33", 20, 10, 326.2,
            10, new(21.6, 12.8, -.2, .11, .7, -.13, 2.3, 7));
        var payload = p.Pack(3, p.Seat)["SCTRAP|3|".Length..];
        Assert.True(DevicePulse.TryRead(payload, out var received));
        Assert.Equal(p, received);
        Assert.False(DevicePulse.TryRead(payload.Replace("|-0.20000|", "|NaN|"), out _));
        Assert.False(DevicePulse.TryRead("7|1|Tumulus#2@0|1|3|200|0", out _));
        Assert.False(DevicePulse.TryRead("2|0|Tumulus#2@0|1|3|Infinity|0", out _));
        Assert.False(DevicePulse.TryRead("1|1|Tumulus#2@0|-1|3|201|0", out _));
        Assert.False(DevicePulse.TryRead("1|6|Tumulus#2@0|1|3|201|5", out _));
        Assert.True(DevicePulse.TryRead("1|1|Tumulus#2@0|1|3|201|0", out _));
    }
}

public partial class NetworkReplayTests
{
    [Fact]
    public void DevicePulseAuthenticatesOriginAndRelaysOnceAcrossRooms()
    {
        using var host = Peer(1);
        using var source = Peer(2);
        using var observer = Peer(3);
        var bomb = new DevicePulse(6, DeviceKind.Bomb, "Distillery#2771@8", 8, 15, 6827, 319_247);
        string relay = Assert.IsType<string>(Receive(host, bomb.Pack(0, 6), 2));
        Assert.True(host.TryReadDevices(out var local));
        Assert.Equal(bomb with { Seat = 2 }, Assert.Single(local));
        NetNode.ReleaseConsumedList(local);
        Assert.Null(Receive(observer, relay));
        Assert.True(observer.TryReadDevices(out var remote));
        Assert.Equal(bomb with { Seat = 2 }, Assert.Single(remote));
        NetNode.ReleaseConsumedList(remote);
        Assert.Null(Receive(source, relay));
        Assert.False(source.TryReadDevices(out _));

        var clock = new DevicePulse(1, DeviceKind.Clock, bomb.Room, 0, 0, 6831);
        Assert.Null(Receive(host, clock.Pack(0, 1), 2));
        Assert.False(host.TryReadDevices(out _));
        Assert.Null(Receive(observer, clock.Pack(0, 2)));
        Assert.False(observer.TryReadDevices(out _));
        Assert.Null(Receive(observer, clock.Pack(0, 1)));
        Assert.True(observer.TryReadDevices(out var valid));
        Assert.Equal(clock, Assert.Single(valid));
        NetNode.ReleaseConsumedList(valid);

        Receive(observer, relay);
        observer.BeginRetry();
        Assert.False(observer.TryReadDevices(out _));
        Receive(observer, relay);
        Assert.False(observer.TryReadDevices(out _));
        Assert.Equal(Steamworks.EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType(relay));
    }
}

using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void ShrineGuestsRequestButCannotConfirmOrSettleAnotherPlayersShrine()
    {
        using var host = Peer(1);
        using var guest = Peer(2);
        var pulse = new ShrinePulse(9812, new(202, 33), false);
        var spent = pulse with { Spent = true };
        Assert.Null(Receive(host, spent.Pack(), 2));
        Assert.Null(Receive(host, pulse.Pack(), 7));
        Assert.False(host.TryConsumeShrines(out _));
        Assert.Null(Receive(host, pulse.Pack(), 2));
        Assert.True(host.TryConsumeShrines(out var requests));
        Assert.Equal(pulse, Assert.Single(requests));
        NetNode.ReleaseConsumedList(requests);

        Receive(guest, spent.Pack(), 3);
        Assert.False(guest.TryConsumeShrines(out _));
        Receive(guest, spent.Pack());
        Assert.True(guest.TryConsumeShrines(out var confirmations));
        Assert.Equal(spent, Assert.Single(confirmations));
        NetNode.ReleaseConsumedList(confirmations);
        Receive(guest, pulse.Pack());
        guest.ClearMobSyncQueues();
        Assert.False(guest.TryConsumeShrines(out _));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    public void ShrineUsesOriginalCellAndOneAttachAcrossRepeatedRegistrationAndRequests(int delay)
    {
        using var guest = Peer(2);
        var cell = new ShrineCell(19, 96);
        var visit = new ShrineVisit();
        Assert.True(visit.RequestDue(0));
        for (int t = 1; t <= delay * 2; t += 16) Assert.False(visit.RequestDue(t));
        Assert.True(visit.RequestDue(600));
        string marker = cell.Tag("Zombie|Zombie");
        // The elite has teleported off its fixed cell before the second MOBREG.
        Receive(guest, MobWireCodec.BuildMobRegistryLine(14, [new(7, 14, marker, 468, 2328)]));
        Receive(guest, MobWireCodec.BuildMobRegistryLine(14, [new(7, 14, marker, 2700, 492)]));
        Assert.True(guest.TryConsumeMobRegistry(out var entries));
        Assert.Equal(2, entries.Count);
        int attached = 0;
        foreach (var entry in entries)
        {
            Assert.True(ShrineCell.TryRead(entry.Type, out var origin, out var type));
            Assert.Equal(cell, origin);
            Assert.Equal("Zombie|Zombie", type);
            if (visit.TryAttach(false)) attached++;
        }
        NetNode.ReleaseConsumedList(entries);
        Assert.Equal(1, attached);
        Assert.False(new ShrineVisit().TryAttach(true));
        Assert.True(new ShrineVisit().TryAttach(false));
    }

    [Theory]
    [InlineData("0|1|2|0|0")]
    [InlineData("1|-1|3|0|0")]
    [InlineData("1|2|65536|0|0")]
    [InlineData("1|2|3|2|0")]
    [InlineData("1|2|3|0|-4")]
    [InlineData("1|2|3|0|4|5")]
    public void ShrineRejectsInvalidGenerationCellOrAction(string payload)
    {
        Assert.False(ShrinePulse.TryParse(payload, false, out _));
    }
}

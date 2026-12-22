using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class SharedDropTests
{
    private static DropEvent Offer() => new(Guid.NewGuid(), 4, 7123, Guid.NewGuid(), DropOp.Offer, 2,
        X: 42.5, Y: 79.95, Gear: new(new("Bow", 7, 3, null, ["Damage", "Poison"], ["Ammo"]), true));

    private static DropEvent Ask(DropEvent offer, int player) =>
        offer with { Op = DropOp.Request, Ticket = Guid.NewGuid(), Seat = player, Gear = null };

    [Fact]
    public void FoodFromOneKillRetainsEveryPersonalDropAndAllowsSharingAllThree()
    {
        var host = new DropAuthority();
        var original = Offer() with { Gear = new(new("LargeMeat", 1, 0, null,
            ["InfectedFood"], []), true, Healing: true) };
        var meals = new[] { 1, 2, 3 }.Select(seat =>
        {
            var food = original with { Seat = seat, Id = Guid.NewGuid() };
            var echo = DropEvent.Parse(host.Handle(seat, food)!.Pack())!;
            Assert.True(echo.Gear!.Healing);
            Assert.Equal("InfectedFood", Assert.Single(echo.Gear.Main.Affixes));
            Assert.Null(host.Handle(seat, food)); // resending a packet is not another portion
            return echo;
        }).ToArray();
        Assert.Null(DropEvent.Parse((original with
        {
            Gear = original.Gear! with { Offhand = Offer().Gear!.Main }
        }).Pack()));
        foreach (var food in meals)
        {
            var first = Ask(food, 1);
            Assert.Equal(DropOp.Grant, host.Handle(1, first)?.Op);
            // Vanilla refuses a full-life meal. Leave the same portion available.
            Assert.Equal(DropOp.Released, host.Handle(1, first with { Op = DropOp.Release })?.Op);
            var take = Ask(food, 3);
            Assert.Equal(DropOp.Grant, host.Handle(3, take)?.Op);
            Assert.Equal(DropOp.Busy, host.Handle(2, Ask(food, 2))?.Op);
            Assert.Equal(DropOp.Gone, host.Handle(3, take with { Op = DropOp.Take })?.Op);
            Assert.Equal(DropOp.Gone, host.Handle(food.Seat, food)?.Op);
        }
    }

    [Fact]
    public void OnlyOneOfSixSimultaneousPickupsCanCommit()
    {
        var host = new DropAuthority();
        var offer = Offer();
        Assert.Equal(offer, host.Handle(2, offer));
        var requests = new[] { 6, 2, 3, 5, 4, 1 }.Select(i => Ask(offer, i)).ToArray();
        var decisions = requests.Select(r => host.Handle(r.Seat, r)!).ToArray();
        Assert.Equal(6, Assert.Single(decisions, d => d.Op == DropOp.Grant).Seat);
        Assert.Equal(5, decisions.Count(d => d.Op == DropOp.Busy));
        Assert.Null(host.Handle(2, requests[1] with { Op = DropOp.Take }));
        var take = requests[0] with { Op = DropOp.Take };
        var receipt = host.Handle(6, take);
        Assert.Equal(DropOp.Gone, receipt?.Op);
        // A lost receipt must be repeatable without granting ownership again.
        Assert.Equal(receipt, host.Handle(6, take));
        Assert.Equal(DropOp.Gone, host.Handle(2, offer)?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(4, Ask(offer, 4))?.Op);
    }

    [Fact]
    public void BusyRetryCannotLockAnItemAfterTheHolderCancels()
    {
        var host = new DropAuthority();
        var offer = Offer();
        host.Handle(2, offer);
        var held = Ask(offer, 3);
        var waiting = Ask(offer, 4);
        Assert.Equal(DropOp.Grant, host.Handle(3, held)?.Op);
        Assert.Equal(DropOp.Busy, host.Handle(4, waiting)?.Op);
        host.Handle(3, held with { Op = DropOp.Release });
        Assert.Equal(DropOp.Busy, host.Handle(4, waiting)?.Op);
        Assert.Equal(DropOp.Grant, host.Handle(4, Ask(offer, 4))?.Op);
    }

    [Fact]
    public void LostOfferEchoAndThirdPartyReceiptAreRetriedWithTheSameId()
    {
        var host = new DropAuthority();
        var offer = Offer() with { Room = 13 };
        var owner = new DropDelivery(offer, 0, [1]);
        Assert.False(owner.Retry(1499, null));
        Assert.True(owner.Retry(1500, null)); // First write failed.
        var echo = DropEvent.Parse(host.Handle(2, offer)!.Pack())!;
        var relay = new DropDelivery(echo, 1500, [2, 3]);
        Assert.True(relay.Retry(3000, _ => true)); // First broadcast failed.
        Assert.True(owner.Retry(4500, null));
        Assert.Null(host.Handle(2, offer)); // No second reservation or actor.
        owner.Confirm(1, echo with { Room = 0 });
        Assert.True(owner.Pending);
        owner.Confirm(1, echo);
        Assert.False(owner.Pending);

        var seen = DropEvent.Parse((echo with { Op = DropOp.Seen, Gear = null }).Pack())!;
        relay.Confirm(2, seen);
        relay.Confirm(3, seen); // Wrong seat.
        relay.Confirm(3, seen with { Seat = 3, Attempt = 1 });
        Assert.True(relay.Retry(6000, _ => true));
        relay.Confirm(3, seen with { Seat = 3 });
        Assert.False(relay.Retry(12000, _ => true));
        Assert.False(relay.Pending);
    }

    [Fact]
    public void OfflineRecipientsAndRetiredItemsStopOfferDelivery()
    {
        var host = new DropAuthority();
        var offer = Offer();
        host.Handle(2, offer);
        var relay = new DropDelivery(offer, 0, [2]);
        Assert.True(relay.Retry(1500, _ => true));
        Assert.False(relay.Retry(3000, _ => true));
        Assert.True(relay.Retry(4500, _ => true));
        Assert.True(relay.Retry(10500, _ => true));
        Assert.True(relay.Retry(22500, _ => true));
        Assert.False(relay.Retry(34500, _ => false));
        Assert.False(relay.Pending);
        host.Retire(offer.Id);
        var stale = DropEvent.Parse(host.Handle(2, offer)!.Pack())!;
        Assert.Equal(DropOp.Gone, stale.Op);
        Assert.Equal(DropOp.Gone, host.Handle(3, Ask(offer, 3))?.Op);
    }

    [Fact]
    public void LostGrantCanBeRetriedWithoutCreatingASecondReservation()
    {
        var host = new DropAuthority();
        var item = Offer();
        host.Handle(2, item);
        var request = Ask(item, 6);
        var grant = host.Handle(6, request);
        Assert.Equal(DropOp.Grant, grant?.Op);
        Assert.Equal(grant, host.Handle(6, request));
        Assert.Equal(DropOp.Busy, host.Handle(6, Ask(item, 6))?.Op);
        Assert.Equal(DropOp.Busy, host.Handle(4, Ask(item, 4))?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(6, request with { Op = DropOp.Take })?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(6, request)?.Op);
    }

    [Fact]
    public void CancelAndDisconnectFreeTheItemButAnOldDialogCannotClaimIt()
    {
        var host = new DropAuthority();
        var offer = Offer();
        host.Handle(2, offer);
        var first = Ask(offer, 3);
        host.Handle(3, first);
        host.Handle(3, first with { Op = DropOp.Release });
        Assert.Equal(DropOp.Grant, host.Handle(3, Ask(offer, 3))?.Op);
        Assert.Null(host.Handle(3, first with { Op = DropOp.Take }));
        host.ReleaseDeparted([2, 4]);
        Assert.Equal(DropOp.Grant, host.Handle(4, Ask(offer, 4))?.Op);
    }

    [Fact]
    public void OnlyOwnerCanPositionDropAndClaimsNeedAuthenticatedSenderAndMap()
    {
        var host = new DropAuthority();
        var offer = Offer();
        Assert.Null(host.Handle(4, offer));
        host.Handle(2, offer);
        var move = offer with { Gear = null, Op = DropOp.Land, X = 45.5 };
        Assert.Null(host.Handle(4, move with { Seat = 4 }));
        Assert.Equal(move, host.Handle(2, move));
        Assert.Null(host.Handle(4, Ask(offer, 1)));
        Assert.Equal(DropOp.Busy, host.Handle(4, Ask(offer, 4) with { Map = 22 })?.Op);
        Assert.Null(host.Handle(4, Ask(offer, 4) with { Op = DropOp.Grant }));
    }

    [Fact]
    public void SideRoomOfferWaitsForItsOwnLayerAndKeepsOneReservation()
    {
        var host = new DropAuthority();
        var offer = Offer() with { Room = 5732 };
        var relayed = DropEvent.Parse(host.Handle(2, offer)!.Pack())!;
        Assert.False(relayed.InRoom(offer.Map, 0));
        Assert.False(relayed.InRoom(offer.Map, 5733));
        Assert.False(relayed.InRoom(offer.Map + 1, offer.Room));
        Assert.True(relayed.InRoom(offer.Map, offer.Room));
        Assert.Null(DropEvent.Parse((offer with { Room = -1 }).Pack()));

        var land = relayed with { Gear = null, Op = DropOp.Land, X = 63.5 };
        Assert.Null(host.Handle(2, land with { Room = 0 }));
        Assert.Equal(land, host.Handle(2, land));
        var request = Ask(relayed, 3);
        Assert.Equal(DropOp.Busy, host.Handle(3, request with { Room = 0 })?.Op);
        Assert.Equal(DropOp.Grant, host.Handle(3, request)?.Op);
        var taken = request with { Op = DropOp.Take };
        Assert.Null(host.Handle(3, taken with { Room = 5733 }));
        Assert.Equal(DropOp.Gone, host.Handle(3, taken)?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(1, Ask(relayed, 1))?.Op);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void SettlementSurvivesLostWriteOrLostReceipt(bool taken, bool loseFirstWrite)
    {
        var host = new DropAuthority();
        var item = Offer();
        host.Handle(2, item);
        var request = Ask(item, 3);
        Assert.Equal(DropOp.Grant, host.Handle(3, request)?.Op);
        var result = request with { Op = taken ? DropOp.Take : DropOp.Release };
        var queue = new DropSettlements();
        queue.Track(result, 0);
        if (!loseFirstWrite) host.Handle(3, result); // Lose the response instead.
        queue.Retry(1499, _ => Assert.Fail("Retried early"));
        var sent = new List<DropEvent>();
        queue.Retry(1500, sent.Add);
        Assert.Equal(result, Assert.Single(sent));
        var receipt = host.Handle(3, sent[0])!;
        Assert.Equal(taken ? DropOp.Gone : DropOp.Released, receipt.Op);
        queue.Confirm(receipt with { Ticket = Guid.NewGuid() });
        queue.Confirm(receipt with { Attempt = 1 });
        queue.Confirm(receipt with { Room = 5732 });
        Assert.True(queue.Contains(item.Id));
        queue.Confirm(receipt);
        queue.Retry(10000, sent.Add);
        Assert.Single(sent);
        Assert.False(queue.HasPending);
        Assert.Equal(taken ? DropOp.Gone : DropOp.Grant, host.Handle(4, Ask(item, 4))?.Op);
    }

    [Fact]
    public void OldCancellationCannotReopenOrReleaseANewReservation()
    {
        var host = new DropAuthority();
        var item = Offer();
        host.Handle(2, item);
        var first = Ask(item, 3);
        var cancel = first with { Op = DropOp.Release };
        host.Handle(3, first);
        Assert.Equal(DropOp.Released, host.Handle(3, cancel)?.Op);
        Assert.Equal(DropOp.Released, host.Handle(3, first)?.Op);
        var next = Ask(item, 4);
        Assert.Equal(DropOp.Grant, host.Handle(4, next)?.Op);
        Assert.Equal(DropOp.Released, host.Handle(3, cancel)?.Op);
        Assert.Equal(DropOp.Busy, host.Handle(5, Ask(item, 5))?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(4, next with { Op = DropOp.Take })?.Op);
    }

    [Fact]
    public void BothWeaponRollsTravelUnderOneReservation()
    {
        var host = new DropAuthority();
        var item = Offer() with
        {
            Gear = new(new("CrossBow", 6, 2, null, ["Damage"], []), false,
                new("CrossBowOffHand", 7, 1, 42, ["Poison", "Ammo"], ["Fire"]))
        };
        var relayed = DropEvent.Parse(host.Handle(2, item)!.Pack())!;
        Assert.Equal(item.Pack(), relayed.Pack());
        var request = Ask(relayed, 3);
        Assert.Equal(DropOp.Grant, host.Handle(3, request)?.Op);
        Assert.Equal(DropOp.Busy, host.Handle(4, Ask(relayed, 4))?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(3, request with { Op = DropOp.Take })?.Op);
        Assert.Equal(DropOp.Gone, host.Handle(4, Ask(relayed, 4))?.Op);
    }

    [Fact]
    public void WireRoundTripRetainsRollAndRejectsMalformedItems()
    {
        var offer = Offer();
        var gear = offer.Gear!;
        Assert.Equal(offer.Pack(), DropEvent.Parse(offer.Pack())?.Pack());
        Assert.Null(DropEvent.Parse((offer with { Gear = gear with { Main = gear.Main with { Kind = "../bad" } } }).Pack()));
        Assert.Null(DropEvent.Parse((offer with { Gear = gear with { Main = gear.Main with { Affixes = new string[100] } } }).Pack()));
        Assert.Null(DropEvent.Parse((offer with { Gear = gear with { Offhand = gear.Main } }).Pack()));
        Assert.Null(DropEvent.Parse((offer with { Gear = gear with { Offhand = gear.Main with { Kind = "CrossBowOffHand", Level = -1 } } }).Pack()));
        Assert.Null(DropEvent.Parse((offer with { Gear = null }).Pack()));
        Assert.Null(DropEvent.Parse("garbage"));
        Assert.Null(DropEvent.Parse(new string('x', DropEvent.MaxWire + 1)));
    }
}

using SeamlessCoop.Mobs.MobsSynchronization;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class PylonTests
{
    [Fact]
    public void HitsAndFullStatesUseOrderedReliableSteamDelivery()
    {
        var hit = new PylonHit(2, 31, 110, 42, 9, 13, 48.5);
        Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType(hit.Pack() + "\n"));
        Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType("MOBSTATE2|abc\n"));
        Assert.Equal(EP2PSend.k_EP2PSendReliable, NetNode.ResolveSteamSendType("MOBSTATE|abc\n"));
        Assert.True(PylonHit.TryRead(hit.Pack(), 6, out var fromSix));
        Assert.Equal(hit with { Sender = 6 }, fromSix);
        Assert.False(PylonHit.TryRead(hit.Pack(), 1, out _));
    }

    [Fact]
    public void LateHitCannotTargetAnotherCrystalOrRoom()
    {
        var hit = new PylonHit(2, 3, 0, 22, 56, 4, 200);
        Assert.True(hit.Targets(3, 0, 22, 56));
        Assert.False(hit.Targets(4, 0, 22, 56));
        Assert.False(hit.Targets(3, 115, 22, 56));
        Assert.False(hit.Targets(3, 0, 23, 56));
        Assert.False(hit.Targets(3, 0, 22, 57));
    }

    [Fact]
    public void HealthResyncKeepsTheIdentityOfEachCrystal()
    {
        var a = new PylonState(2, 178, 101, 47, 200);
        var b = a with { Id = 3, Hp = 200 };
        string payload = $"28.49.{a.Pack()}.{b.Pack()}";
        var rows = payload.Split('.').Skip(2).Select(token =>
        {
            Assert.True(PylonState.TryRead(token, out var row));
            return row;
        });
        Assert.Equal(new[] { a, b }, rows);
        Assert.False(PylonState.TryRead("py:1:1:1:0:200", out _));
        Assert.False(PylonState.TryRead("py:1:1:1:201:200", out _));
        Assert.False(PylonState.TryRead("py:1:1:-1:1:200", out _));
    }

    [Theory]
    [InlineData("SCPYLON|1|0|13|5|8|NaN")]
    [InlineData("SCPYLON|1|0|13|5|8|Infinity")]
    [InlineData("SCPYLON|1|0|13|5|8|-9")]
    [InlineData("SCPYLON|1|0|13|5|0|3")]
    [InlineData("SCPYLON|1|0|13|5|8|3|2")]
    public void InvalidHitIsIgnored(string wire) => Assert.False(PylonHit.TryRead(wire, 2, out _));
}

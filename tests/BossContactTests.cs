using SeamlessCoop.Mobs.MobsSynchronization;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class BossContactTests
{
    [Fact]
    public void WallTurnIsNotAnotherFullCharge()
    {
        var host = new ContactWindow();
        var guest = new ContactWindow();
        Assert.Null(host.Change(ContactStage.Shield, 2));
        Assert.Null(host.Change(ContactStage.Shield, 2));
        Assert.Equal(ContactSignal.PauseShield, host.Change(ContactStage.Pause));
        Assert.False(guest.AcceptTurn(ContactSignal.PauseShield));
        Assert.Null(host.Change(ContactStage.Pause));
        Assert.Equal(ContactSignal.ResumeLast, host.Change(ContactStage.Shield));
        Assert.True(guest.AcceptTurn(ContactSignal.ResumeLast));
        Assert.False(guest.AcceptTurn(ContactSignal.ResumeLast));
        Assert.Equal(ContactSignal.StopShield, host.Change(ContactStage.Idle));
        Assert.Null(host.Change(ContactStage.Idle));
    }

    [Fact]
    public void ParryKeepsBothLegsButInterruptedTurnCannotRestart()
    {
        var host = new ContactWindow();
        var guest = new ContactWindow();
        host.Change(ContactStage.Shield, 2);
        Assert.Equal(ContactSignal.PauseShield, host.Change(ContactStage.Pause, 2));
        Assert.Equal(ContactSignal.ResumePair, host.Change(ContactStage.Shield, 2));
        guest.AcceptTurn(ContactSignal.PauseShield);
        guest.AcceptTurn(ContactSignal.StopShield);
        Assert.False(guest.AcceptTurn(ContactSignal.ResumePair));
    }

    [Fact]
    public void StopSignalsRemainDistinctAndNeverUseNullWireValue()
    {
        var host = new ContactWindow();
        Assert.Null(host.Change(ContactStage.Dash));
        Assert.Equal(ContactSignal.StopDash, host.Change(ContactStage.Spin));
        Assert.Equal(ContactSignal.StopSpin, host.Change(ContactStage.Idle));
        Assert.Null(host.Change(ContactStage.Combo));
        Assert.Equal(ContactSignal.StopCombo, host.Change(ContactStage.Idle));
        Assert.All(Enum.GetValues<ContactSignal>(), signal => Assert.NotEqual(0, (int)signal));
    }
}

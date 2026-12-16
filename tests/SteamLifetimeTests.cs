using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public class SteamLifetimeTests
{
    [Fact]
    public async Task DisconnectRejectsQueuedPollAndAllowsRejoining()
    {
        var pipe = new SteamCallGate();
        var client = new SteamCallGate(pipe);
        using var queued = new ManualResetEventSlim();
        Task<bool> poll;
        var calls = 0;
        lock (pipe.Sync)
        {
            poll = Task.Run(() =>
            {
                // The outer availability check succeeded before disconnect.
                if (!client.Blocked) queued.Set();
                return client.Run(() => ++calls > 0);
            });
            Assert.True(queued.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(client.Stop());
        }
        Assert.False(await poll);
        Assert.False(client.Stop());
        pipe.Run(() => { calls++; }); // normal LeaveLobby
        var next = new SteamCallGate(pipe);
        Assert.True(next.Run(() => ++calls > 0));
        Assert.False(client.Run(() => ++calls > 0));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ExitDrainsNativeCallsBeforeBootShutsSteamDown()
    {
        var pipe = new SteamCallGate();
        var session = new SteamCallGate(pipe);
        var calls = 0;
        Assert.True(pipe.RequestExit(() =>
        {
            Assert.False(Monitor.IsEntered(pipe.Sync));
            Assert.False(session.Run(() => ++calls > 0));
            pipe.Run(() => { calls++; });
            return true;
        }));
        Assert.False(pipe.Stop()); // ModCore and ProcessExit fallback
        Assert.True(session.Stop());
        pipe.Run(() => { calls++; }); // CloseP2PSession after shutdown
        Assert.False(new SteamCallGate(pipe).Run(() => ++calls > 0));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void RefusedWindowCloseResumesTheSameSession()
    {
        var pipe = new SteamCallGate();
        var session = new SteamCallGate(pipe);
        Assert.False(pipe.RequestExit(() => false));
        Assert.True(session.Run(() => true));
        Assert.Throws<InvalidOperationException>(() =>
            pipe.RequestExit(() => throw new InvalidOperationException()));
        Assert.True(session.Run(() => true));
        Assert.True(pipe.Stop()); // direct ModCore exit without Boot.onExit
        Assert.False(session.Run(() => true));
    }
}

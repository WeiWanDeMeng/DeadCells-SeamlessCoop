using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.Network;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public partial class NetworkReplayTests
{
    [Fact]
    public void PetPoseReplacesOnlyItsOwnersVisibleSetAcrossRecallRoomChangesAndRetry()
    {
        using var host = Peer(1);
        using var observer = Peer(3);
        var pet = PetPose.Capture(22, PetKind.Leghugger, "staphy_1_idleA", 2,
            153.25, 89.5, -1, 1, 0, 1)!;
        pet.AddPart("paw", 11, -5, 18, 1, 0);
        var owl = PetPose.Capture(23, PetKind.Owl, "owl", 4, 140, 60, 1, 1, 0, 1)!;
        string Packet(int sequence, params PetPose[] poses) =>
            NetNode.BuildPetLine(0, 2, sequence, "A", 0, poses);
        void Move(int sequence, int room) => Receive(observer, Receive(host,
            NetNode.BuildPosLine(2, 150, 100, 1, "A", sequence, room, 0, 0), 2)!);
        NetNode.RemoteSnapshot Snapshot()
        {
            Assert.True(observer.TryConsumeRemoteSnapshot(out var views));
            var result = Assert.Single(views);
            NetNode.ReleaseConsumedList(views);
            return result;
        }

        var pair = Packet(2, pet, owl);
        Assert.Equal(EP2PSend.k_EP2PSendUnreliable, NetNode.ResolveSteamSendType(pair));
        Assert.Null(Receive(host, pair, 2)); // No player pose yet.
        Move(1, 0);
        Assert.Null(Receive(host, pair, 3));
        Assert.Null(Receive(host, Packet(2, pet, pet), 2));
        Receive(observer, Receive(host, pair, 2)!);
        var view = Snapshot();
        Assert.Equal((150d, 100d, 1L), (view.X, view.Y, view.PositionSequence));
        Assert.Collection(view.Pets!, p =>
        {
            Assert.Equal((22, 153.25, 89.5, -1d, 2), (p.Id, p.X, p.Y, p.ScaleX, p.Frame));
            Assert.Equal(("paw", 11, -5, 18, 1d, 0d), p.Part(0));
        }, p => Assert.Equal("owl", p.Group));
        Receive(observer, Receive(host, Packet(3, owl), 2)!);
        Receive(observer, pair);
        Assert.Equal(23, Assert.Single(Snapshot().Pets!).Id);
        Receive(observer, Receive(host, Packet(4), 2)!);
        Receive(observer, pair);
        Assert.Null(Snapshot().Pets);
        Receive(observer, Receive(host, Packet(5, pet), 2)!);
        Move(6, 1);
        Assert.Null(Snapshot().Pets);
        Assert.Null(Receive(host, Packet(7, owl), 2));
        Move(8, 0);
        Receive(observer, pair);
        Assert.Null(Snapshot().Pets);
        host.BeginRetry();
        Receive(host, NetNode.BuildPosLine(2, 150, 100, 1, "A", 9, 0, 0, 1), 2);
        Assert.Null(Receive(host, Packet(10, pet), 2));
    }

    [Fact]
    public void PolloFormEndsWhileBombsAndPetRemainVisible()
    {
        using var host = Peer(1);
        using var observer = Peer(3);
        Receive(observer, Receive(host, NetNode.BuildPosLine(2, 150, 100, 1, "A", 1, 0, 0, 0), 2)!);
        var chicken = PetPose.Capture(1, PetKind.Pollo, "chicken_run", 4, 150, 100, 1, 1, 0, 1)!;
        var owl = PetPose.Capture(2, PetKind.Owl, "owl", 4, 135, 95, 1, 1, 0, 1)!;
        var eggs = Enumerable.Range(3, 8).Select(i => PetPose.Capture(i, PetKind.PolloEgg,
            "chicken_egg", 0, 150 - 4 * i, 100, 1, 1, 0, 1)!).ToArray();
        PetPose[] View(int sequence, params PetPose[] poses)
        {
            var line = NetNode.BuildPetLine(0, 2, sequence, "A", 0, poses);
            Assert.True(line.Length <= ProtocolWire.SteamDatagramLimit);
            Receive(observer, Receive(host, line, 2)!);
            Assert.True(observer.TryConsumeRemoteSnapshot(out var views));
            var view = Assert.Single(views);
            NetNode.ReleaseConsumedList(views);
            return view.Pets!;
        }
        var all = View(2, [chicken, owl, .. eggs]);
        Assert.Equal(10, all.Length);
        Assert.Equal("chicken_run", all[0].Group);
        var remaining = View(3, owl, eggs[^1]);
        Assert.Collection(remaining, p => Assert.Equal(PetKind.Owl, p.Kind),
            p => Assert.Equal(PetKind.PolloEgg, p.Kind));
        Assert.Equal(PetKind.Owl, Assert.Single(View(4, owl)).Kind);
        Assert.Null(PetPose.Capture(1, PetKind.Pollo, "chicken_egg", 0, 0, 0, 1, 1, 0, 1));
    }

    [Fact]
    public void PetFramesBoundEveryAssetAndFitOneDatagram()
    {
        Assert.Null(PetPose.Capture(1, PetKind.Owl, "unknown", 0, 0, 0, 1, 1, 0, 1));
        var pose = PetPose.Capture(2, PetKind.Leghugger, "staphy_2_idleA", 1, 0, 0, 1, 1, 0, 1)!;
        for (int i = 0; i < 79; ++i) pose.AddPart("paw", 11, 0, 0, 1, 0);
        pose.AddPart("claw", 0, 82, -63, 1.5, 0);
        Assert.Equal(("claw", 0, 82, -63, 1.5, 0d), PetPose.Read(pose.Pack())!.Part(79));
        var line = NetNode.BuildPetLine(0, 1, 1, "A", 0, Enumerable.Repeat(pose, 6).ToArray());
        Assert.True(line.Length <= ProtocolWire.SteamDatagramLimit);
        Assert.Equal(8, line.Split('|').Length); // Header plus two complete adults.
        var bytes = Convert.FromBase64String(pose.Pack());
        Assert.Null(PetPose.Read(Convert.ToBase64String(bytes[..^1])));
        bytes[12] = byte.MaxValue;
        Assert.Null(PetPose.Read(Convert.ToBase64String(bytes)));
    }
}

using System.Buffers.Binary;

namespace SeamlessCoop.Ghost.GhostBase;

internal enum PetKind : byte
{
    Leghugger, Mushroom, Cat, BigCat, Owl, Sword, Chicken, Runner, HeroWorm, HeroChicken,
    Pollo, PolloEgg
}

// Only the owner's final draw pose goes on the wire. No entity, skill, asset
// path or animation command is reconstructed from another player's packet.
internal sealed class PetPose
{
    private static readonly string[] CatGroups =
        ["AtkA", "AtkB", "AtkSpecialLaunch", "AtkSpecialLoop", "FallLocked", "Idle", "IdleGround",
         "jumpFly", "jumpLand", "jumpLoad", "LoadAtkA", "Petting", "run", "trot", "TrottoRun"];
    private static readonly string[][] Groups =
    [
        ["staphy_1_atk", "staphy_1_atkB", "staphy_1_idleA", "staphy_1_idleB", "staphy_2_atk",
         "staphy_2_atkB", "staphy_2_idleA", "staphy_2_idleB", "staphy_evolution"],
        ["charge", "chargeload", "fall", "idle", "idleJumpLoad", "jump", "jumpLoad", "land",
         "rise", "run", "shield", "stun", "stunIdle", "walk"],
        CatGroups, CatGroups, ["owl"], ["atkA", "atkB", "atkC", "idle", "stun", "walk"],
        ["chickenFlyFront", "chickenFlySide", "chickenIdleFront", "chickenIdleLook", "chickenIdleSide", "chickenPick"],
        ["shard"], ["friendlyWorm", "friendlyWormAtk", "friendlyWormAtkLoad"], ["chickenBlue_fly"],
        ["chicken_idle", "chicken_run", "chicken_jump"], ["chicken_egg"]
    ];

    private const int Header = 20, Segment = 4, MaxSegments = 80;
    private readonly byte[] _data;
    private PetPose(byte[] data) => _data = data;

    internal int Id => BinaryPrimitives.ReadInt32LittleEndian(_data);
    internal double X => BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(4)) / 4d;
    internal double Y => BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(8)) / 4d;
    internal PetKind Kind => (PetKind)_data[12];
    internal string Group => Groups[_data[12]][_data[13]];
    internal int Frame => _data[14];
    internal double ScaleX => (_data[15] - 128) / 32d;
    internal double ScaleY => (_data[16] - 128) / 32d;
    internal double Rotation => _data[17] * (Math.Tau / 256);
    internal double Alpha => _data[18] / 255d;
    internal int PartCount => _data[19];

    private static byte Signed(double n) => (byte)(128 + Math.Clamp(Math.Round(n), -128, 127));
    private static byte Angle(double n) => unchecked((byte)(int)Math.Round(n * (256 / Math.Tau)));

    internal static PetPose? Capture(int id, PetKind kind, string? group, int frame, double x, double y,
        double sx, double sy, double rotation, double alpha)
    {
        if (id == 0 || frame is < 0 or > 63 || x is not (>= -100000 and <= 100000) ||
            y is not (>= -100000 and <= 100000) || !double.IsFinite(sx + sy + rotation + alpha) ||
            alpha <= 0 || (int)kind >= Groups.Length) return null;
        int anim = Array.IndexOf(Groups[(int)kind], group);
        if (anim < 0) return null;
        var data = new byte[Header + (kind == PetKind.Leghugger ? MaxSegments * Segment : 0)];
        BinaryPrimitives.WriteInt32LittleEndian(data, id);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), (int)Math.Round(x * 4));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), (int)Math.Round(y * 4));
        data[12] = (byte)kind;
        data[13] = (byte)anim;
        data[14] = (byte)frame;
        data[15] = Signed(sx * 32);
        data[16] = Signed(sy * 32);
        data[17] = Angle(rotation);
        data[18] = (byte)Math.Round(Math.Min(1, alpha) * 255);
        return new PetPose(data);
    }

    // Four legs become eight after evolution. Native segments have length
    // 8 or 12 and use 8- or 11-pixel tiles. Packing the four scales and
    // claw variants keeps two adult companions within one Steam datagram.
    internal void AddPart(string? group, int frame, double dx, double dy, double scale, double rotation)
    {
        int i = Header + PartCount * Segment;
        int tile = group switch
        {
            "paw" when frame is >= 0 and < 18 => frame,
            "claw" => 18,
            "clawGlow" => 19,
            _ => -1
        };
        if (i >= _data.Length || tile < 0) return;
        _data[19]++;
        int size = scale switch { < 0.86 => 0, < 1.05 => 1, < 1.3 => 2, _ => 3 };
        _data[i] = (byte)(tile | size << 5);
        _data[i + 1] = Signed(dx);
        _data[i + 2] = Signed(dy);
        _data[i + 3] = Angle(rotation);
    }

    internal (string Group, int Frame, int X, int Y, double Scale, double Rotation) Part(int index)
    {
        int i = Header + index * Segment;
        int tile = _data[i] & 31;
        var group = tile switch { 18 => "claw", 19 => "clawGlow", _ => "paw" };
        double scale = (_data[i] >> 5) switch { 0 => 8d / 11, 1 => 1, 2 => 12d / 11, _ => 1.5 };
        return (group, tile < 18 ? tile : 0, _data[i + 1] - 128, _data[i + 2] - 128,
            scale, _data[i + 3] * (Math.Tau / 256));
    }

    internal string Pack() => Convert.ToBase64String(_data, 0, Header + PartCount * Segment);

    internal static PetPose? Read(string text)
    {
        if (text.Length > (Header + Segment * MaxSegments + 2) / 3 * 4) return null;
        var data = new byte[text.Length / 4 * 3];
        if (!Convert.TryFromBase64String(text, data, out int n) || n < Header || data[19] > MaxSegments ||
            n != Header + data[19] * Segment || data[12] >= Groups.Length ||
            data[13] >= Groups[data[12]].Length || data[14] > 63 ||
            data[19] > 0 && data[12] != (byte)PetKind.Leghugger) return null;
        for (int i = Header; i < n; i += Segment)
            if (data[i] > 127 || (data[i] & 31) > 19) return null;
        var pose = new PetPose(data);
        return pose.Id == 0 || Math.Abs(pose.X) > 100000 || Math.Abs(pose.Y) > 100000 ? null : pose;
    }
}

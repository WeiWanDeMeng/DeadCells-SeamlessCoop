using System.Buffers.Binary;

namespace SeamlessCoop.PortableCore;

// Only a playable homunculus adds this field to a position sample. The form and
// every sprite offset share its room, attempt and sequence, including on recall.
internal sealed class HomunculusPose
{
    internal const int LayerSize = 9, Eye = LayerSize * 2;
    private const int Header = 5, Size = Header + (Eye + 1) * 4;
    private readonly byte[] _data = new byte[Size];

    private HomunculusPose() { }

    internal HomunculusPose(bool attached, double dx, double dy)
    {
        _data.AsSpan(Header).Fill(128);
        if (!attached) return;
        _data[0] = 1;
        BinaryPrimitives.WriteInt16LittleEndian(_data.AsSpan(1), (short)Math.Clamp(Math.Round(dx * 4), short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(_data.AsSpan(3), (short)Math.Clamp(Math.Round(dy * 4), short.MinValue, short.MaxValue));
    }

    internal bool Attached => _data[0] == 1;
    internal double OffsetX => BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(1)) / 4d;
    internal double OffsetY => BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(3)) / 4d;

    private static byte Quantize(double value) => (byte)(128 + Math.Clamp(Math.Round(value), -128, 127));

    internal void SetPart(int index, double x, double y, double sx, double sy)
    {
        int i = Header + 4 * index;
        _data[i] = Quantize(x * 2);
        _data[i + 1] = Quantize(y * 2);
        _data[i + 2] = Quantize(sx * 32);
        _data[i + 3] = Quantize(sy * 32);
    }

    internal (double X, double Y, double ScaleX, double ScaleY) Part(int index)
    {
        int i = Header + 4 * index;
        return ((_data[i] - 128) / 2d, (_data[i + 1] - 128) / 2d,
            (_data[i + 2] - 128) / 32d, (_data[i + 3] - 128) / 32d);
    }

    internal string Pack() => Convert.ToBase64String(_data);

    internal static bool TryParse(string value, out HomunculusPose? pose)
    {
        pose = null;
        if (value.Length != (Size + 2) / 3 * 4) return false;
        var sample = new HomunculusPose();
        if (!Convert.TryFromBase64String(value, sample._data, out int n) || n != Size ||
            sample._data[0] > 1 || (!sample.Attached && (sample.OffsetX != 0 || sample.OffsetY != 0))) return false;
        pose = sample;
        return true;
    }
}

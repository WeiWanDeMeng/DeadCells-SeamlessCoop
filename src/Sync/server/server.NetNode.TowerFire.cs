using System.Globalization;
using SeamlessCoop.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private TowerFireFrame _towerFire;
    private long _towerSequence;

    internal void SendTowerFire(int generation, int stage, double y, double speed)
    {
        if (_role != NetRole.Host || !HasAnyConnection()) return;
        var sample = new TowerFireFrame(generation, ++_towerSequence, stage, y, speed);
        SendRaw(sample.Pack());
    }

    private bool TryQueueTowerFire(string line, int? senderId)
    {
        if (!line.StartsWith("SCFIRE|", StringComparison.Ordinal)) return false;
        if (_role != NetRole.Client || senderId is not (null or 1) ||
            !TowerFireFrame.TryParse(line, out var frame)) return true;
        lock (_sync)
        {
            if (frame.Sequence > _towerFire.Sequence) _towerFire = frame;
        }
        return true;
    }

    internal TowerFireFrame LatestTowerFire()
    {
        lock (_sync) return _towerFire;
    }
}

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    internal readonly record struct TowerFireFrame(int Generation, long Sequence, int Stage, double Y, double Speed)
    {
        internal string Pack() => FormattableString.Invariant(
            $"SCFIRE|{Generation}|{Sequence}|{Stage}|{Y:F2}|{Speed:F3}");

        internal static bool TryParse(string line, out TowerFireFrame frame)
        {
            frame = default;
            if (line.Length > 85) return false;
            var parts = line.Split('|');
            var culture = CultureInfo.InvariantCulture;
            const NumberStyles digits = NumberStyles.None;
            const NumberStyles number = NumberStyles.AllowDecimalPoint;
            if (parts.Length != 6 || parts[0] != "SCFIRE" ||
                !int.TryParse(parts[1], digits, culture, out var gen) || gen <= 0 ||
                !long.TryParse(parts[2], digits, culture, out var seq) || seq <= 0 ||
                !int.TryParse(parts[3], digits, culture, out var stage) || stage > 3 ||
                !double.TryParse(parts[4], number, culture, out var y) || y is not (> 0 and <= 100000) ||
                !double.TryParse(parts[5], number, culture, out var speed) || speed is not (>= 0 and <= 100000))
                return false;
            frame = new(gen, seq, stage, y, speed);
            return true;
        }
    }
}

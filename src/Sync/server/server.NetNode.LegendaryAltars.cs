using System.Globalization;
using SeamlessCoop.Interaction;

public sealed partial class NetNode
{
    private LegendaryAltarFrame _legendaryAltar;
    private long _altarSequence;

    internal void SendLegendaryAltar(LegendaryAltarFrame altar)
    {
        if (IsHost && HasAnyConnection()) SendRaw(altar.Pack(Attempt, ++_altarSequence));
    }

    private bool TryQueueLegendaryAltar(string line, int? senderId)
    {
        const string prefix = "SCLEGEND|";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (_role != NetRole.Client || senderId is not (null or 1) || line.Length > 96 ||
            !TryReadAttempt(line, prefix.Length, out var payload) ||
            !LegendaryAltarFrame.TryRead(payload, out long seq, out var altar)) return true;
        lock (_sync)
        {
            if (seq <= _altarSequence) return true;
            _altarSequence = seq;
            _legendaryAltar = altar;
        }
        return true;
    }

    internal LegendaryAltarFrame LatestLegendaryAltar(int generation)
    {
        lock (_sync) return _legendaryAltar.Generation == generation ? _legendaryAltar : default;
    }
}

namespace SeamlessCoop.Interaction
{
    // A deliberate empty result is distinct from a layout that has not arrived yet.
    // Neither the item nor the player's claim ever travels on this channel.
    internal readonly record struct LegendaryAltarFrame(int Generation, int Room, int X, int Y, bool Locked, int Bonus)
    {
        internal bool Present => Generation > 0 && Room >= 0;

        internal string Pack(int attempt, long seq) => FormattableString.Invariant(
            $"SCLEGEND|{attempt}|{seq}|{Generation}|{Room}|{X}|{Y}|{(Locked ? 1 : 0)}|{Bonus}");

        internal static bool TryRead(string payload, out long seq, out LegendaryAltarFrame frame)
        {
            frame = default;
            seq = 0;
            var p = payload.Split('|');
            const NumberStyles digits = NumberStyles.None;
            const NumberStyles signed = NumberStyles.AllowLeadingSign;
            var culture = CultureInfo.InvariantCulture;
            if (p.Length != 7 || !long.TryParse(p[0], digits, culture, out seq) || seq <= 0 ||
                !int.TryParse(p[1], digits, culture, out int map) || map <= 0 ||
                !int.TryParse(p[2], signed, culture, out int room) || room is < -1 or > 0x40000000 ||
                !int.TryParse(p[3], digits, culture, out int x) || x > 32767 ||
                !int.TryParse(p[4], digits, culture, out int y) || y > 32767 ||
                p[5] is not ("0" or "1") ||
                !int.TryParse(p[6], signed, culture, out int bonus) || bonus is < -999 or > 1000 ||
                room == -1 && (x != 0 || y != 0 || p[5] != "0")) return false;
            frame = new(map, room, x, y, p[5] == "1", bonus);
            return true;
        }
    }
}

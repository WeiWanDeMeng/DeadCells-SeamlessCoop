using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    // One report per local swing / volley, or one reply to a numbered host action.
    internal enum QueenReaction : byte
    {
        Swing = 1, Volley, Counter, Hit, HitAndParried, Parried, Dodged, RolledAcross, GotAway, Grabbed
    }

    internal static bool TryQueenReaction(string text, int seat, MobEventUpdate update, out MobAttack reaction)
    {
        reaction = default;
        if (!CoopParty.IsGuest(seat) || update.Generation <= 0 || update.Index <= 0 ||
            text.Length is < 9 or > 19 || !text.StartsWith("queen|", StringComparison.Ordinal))
            return false;
        int end = text.IndexOf('|', 6);
        if (end is < 7 or > 8 || text[6] == '0' ||
            !int.TryParse(text.AsSpan(6, end - 6), NumberStyles.None, CultureInfo.InvariantCulture, out int kind) ||
            kind is < (int)QueenReaction.Swing or > (int)QueenReaction.Grabbed ||
            !int.TryParse(text.AsSpan(end + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int seq) || seq <= 0)
            return false;
        reaction = new(update.Index, "queen", false, kind, update.X, update.Y, seat,
            generation: update.Generation, attackSeq: seq);
        return true;
    }
}

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    // Queen.resetAttackDealtMemory opens a new combo. Keep a bounded window of
    // releases so two guests may answer the same swing at different latencies.
    internal sealed class QueenCombo
    {
        private readonly (int Sequence, int Seats)[] _swings = new (int, int)[12];

        internal void Reset() => Array.Clear(_swings);

        internal void Released(int sequence)
        {
            if (sequence > 0) _swings[sequence % _swings.Length] = (sequence, 0);
        }

        internal bool Accept(int sequence, int seat)
        {
            if (sequence <= 0 || !CoopParty.IsGuest(seat)) return false;
            ref var swing = ref _swings[sequence % _swings.Length];
            int bit = 1 << seat;
            if (swing.Sequence != sequence || (swing.Seats & bit) != 0) return false;
            swing.Seats |= bit;
            return true;
        }
    }
}

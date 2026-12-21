using System.Globalization;
using SeamlessCoop;

public sealed partial class NetNode
{
    internal const string BloodReport = "bloodGrip", SoulReport = "soulHit",
        HookReport = "clockHook", HookMiss = "clockMiss", GazeReport = "gazeHit",
        FrenzyReport = "frenzyHit", FrenzyMiss = "slashMiss";

    // A guest reports an event on their own hero, never the amount of
    // health/souls to add, or the identity of another player.
    internal static bool TryBossVictim(string text, int seat, MobEventUpdate update, out MobAttack result)
    {
        result = default;
        if (!CoopParty.IsGuest(seat) || update.Generation <= 0 || update.Index <= 0 ||
            text.Length is < 9 or > 20) return false;
        int sep = text.IndexOf('|');
        if (sep <= 0 || text.AsSpan(0, sep) is not (BloodReport or SoulReport or HookReport or HookMiss or
                GazeReport or FrenzyReport or FrenzyMiss) ||
            !int.TryParse(text.AsSpan(sep + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int sequence) ||
            sequence <= 0) return false;
        result = new(update.Index, text[..sep], false, null,
            update.X, update.Y, seat, generation: update.Generation, attackSeq: sequence);
        return true;
    }
}

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    // Bits 0..5 identify participants in one cast, independently of aggro.
    internal readonly record struct BossVictims(int Mask)
    {
        internal bool Any => Mask != 0;
        internal static int Bit(int seat) => CoopParty.IsPlayer(seat) ? 1 << (seat - 1) : 0;
        internal bool Has(int seat) => (Mask & Bit(seat)) != 0;
        internal BossVictims With(int seat) => new(Mask | Bit(seat));
        internal BossVictims Without(int seat) => new(Mask & ~Bit(seat));
        internal int First => Any ? System.Numerics.BitOperations.TrailingZeroCount((uint)Mask) + 1 : 0;
        internal bool Valid => Mask > 0 && Mask < (1 << CoopParty.Capacity);
    }

    internal sealed class FrenzyStrike
    {
        private int _sequence;
        private long _expires;
        private BossVictims _pending;
        internal bool Hit, Deferred;
        internal int ProvisionalMiss;

        internal void Release(int sequence, BossVictims guests, long now)
        {
            _sequence = sequence;
            _pending = guests;
            _expires = now + 500;
            Hit = Deferred = false;
            ProvisionalMiss = 0;
        }

        internal bool Awaiting(long now) => !Hit && _pending.Any && now < _expires;

        internal bool Confirm(int sequence, int seat, bool landed, long now)
        {
            if (_sequence != sequence || !Awaiting(now) || !_pending.Has(seat)) return false;
            _pending = _pending.Without(seat);
            return Hit = landed;
        }
    }

    internal sealed class BloodGrip
    {
        private int _sequence;
        private long _expires;
        internal long LocalDeadline;
        internal BossVictims Victims;
        private int _healedTicks;

        internal void Release(int sequence, long now)
        {
            _sequence = sequence;
            _expires = now + 650;
            LocalDeadline = 0;
            Victims = default;
            _healedTicks = 0;
        }

        internal bool Confirm(int sequence, int seat, long now)
        {
            if (sequence <= 0 || sequence != _sequence || Victims.Has(seat) ||
                !CoopParty.IsGuest(seat) || now > _expires) return false;
            Victims = Victims.With(seat);
            return true;
        }

        internal int HealTicks(double ratio, double ticks)
        {
            if (!Victims.Any || ratio is not (> 0 and <= 1) || ticks is not (> 0 and <= 100)) return 0;
            int done = (int)Math.Floor(ratio * ticks);
            int add = Math.Max(0, done - _healedTicks);
            _healedTicks += add;
            return add;
        }
    }
}

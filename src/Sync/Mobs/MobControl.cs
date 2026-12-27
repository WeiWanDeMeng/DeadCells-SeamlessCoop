using System.Globalization;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    internal sealed class ControlPreview
    {
        internal int Id { get; private set; }
        private bool _active;
        private long _until;

        internal void Start(int id, bool active, long now)
        {
            Id = id;
            _active = active;
            _until = now + 300;
        }

        internal bool Waiting(bool present, long now) => now < _until && present != _active;
    }
}

// Only a timed application is a combat input. Never translate a replica's
// status list into an application: that list includes the host's own effects.
public sealed partial class NetNode
{
    internal readonly record struct MobControl(int Id, int Frames, int Stacks, double Power = 0)
    {
        internal const int Petrify = 46, Taunt = 85, Oil = 94, Hokuto = 106, TrapBonus = 107;
        internal const int Slow = 133;
        // Boss AI, movement and phase protection belong to the encounter.
        internal static ReadOnlySpan<int> BossMarkers =>
            [ElementalHit.Fire, ElementalHit.Bleed, ElementalHit.Poison, ElementalHit.Shock, Taunt, Oil, Hokuto, TrapBonus];
        // These have a visible native icon but applying them again can interrupt a
        // skill, change phase or cause a second thaw. Send only their display time.
        internal static string? BossIcon(int id) => id switch
        {
            8 => "affectStun", 15 => "affectRoot", 23 => "affectFrost",
            46 => "affectPetrify", Slow => "affectSlow", _ => null
        };
        internal static bool IsMark(int id) => id is Hokuto or TrapBonus;
        // OilBomb applies a 35-second coating. Other control effects
        // retain their existing 20-second bound.
        internal static int MaxSeconds(int id) => id == Oil ? 35 : 20;
        internal static bool Supports(int id) => id is 8 or 15 or 16 or 23 or 46 or Slow or Taunt or Oil || IsMark(id);
        internal static bool HasClock(int id) => Supports(id) || ElementalHit.Supports(id);
        internal bool Valid => Supports(Id) && Frames > 0 && Frames <= MaxSeconds(Id) * 60 &&
                               (IsMark(Id) ? Power is >= 0 and <= 100000000 : Power == 0) &&
                               (Id == Slow ? Stacks is >= 1 and <= 8 : Stacks == 0);
        internal string Payload(int room) => IsMark(Id)
            ? FormattableString.Invariant($"control|{room}|{Id}|{Frames}|{Power:R}")
            : FormattableString.Invariant($"control|{room}|{Id}|{Frames}|{Stacks}");

        // Identical remaining times on successive *full* snapshots are
        // renewals, unlike an identical list of passive status flags.
        internal static bool HasTimer(ReadOnlySpan<char> payload)
        {
            if (!payload.Contains(':')) return false;
            foreach (var range in payload.Split('.'))
            {
                var token = payload[range];
                int split = token.IndexOf(':');
                if (split > 0 && int.TryParse(token[..split], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var id) && HasClock(id) && TryReadTime(token, id, out _))
                    return true;
            }
            return false;
        }

        internal static bool TryReadTime(ReadOnlySpan<char> token, int id, out MobControl timer)
        {
            timer = default;
            Span<Range> fields = stackalloc Range[4];
            if (token.Split(fields, ':') != (id == Slow ? 3 : 2) ||
                !int.TryParse(token[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture, out int kind) ||
                kind != id || !int.TryParse(token[fields[1]], NumberStyles.None, CultureInfo.InvariantCulture, out int frames))
                return false;
            int stacks = 0;
            if (id == Slow && !int.TryParse(token[fields[2]], NumberStyles.None, CultureInfo.InvariantCulture, out stacks))
                return false;
            timer = new(id, frames, stacks);
            return timer.Valid || ElementalHit.Supports(id) && frames is > 0 and <= 1200;
        }

        internal static bool TryRead(string text, int seat, MobEventUpdate update, out MobHit hit)
        {
            hit = default;
            if (!SeamlessCoop.CoopParty.IsGuest(seat) || update.Generation <= 0 || update.Index <= 0 ||
                string.IsNullOrEmpty(update.Type) || text.Length > 108) return false;
            var parts = text.Split('|');
            if (parts.Length is < 5 or > 7 || parts[0] != "control" ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var room)) return false;
            if (parts.Length == 7)
            {
                if (!WeaponPush.TryRead(parts, 2, out var push) || !push.CanStandAlone ||
                    parts[6] is not [>= '0' and <= '3']) return false;
                hit = new(seat, update.Index, 0, update.X, update.Y, update.Type, update.Generation, room: room)
                {
                    Source = new() { Push = push },
                    Perks = (ExecutionPerks)(parts[6][0] - '0')
                };
                return true;
            }
            if (text.Length > 56 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var frames)) return false;
            int stacks = 0;
            double power = 0;
            if (IsMark(id))
            {
                // A marker without a damage value is display-only. A client
                // cannot send it back to overwrite a real mark on the host.
                if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out power) ||
                    power <= 0) return false;
            }
            else if (!int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out stacks)) return false;
            var control = new MobControl(id, frames, stacks, power);
            if (!control.Valid) return false;
            if (parts.Length == 6 && (id != Petrify || parts[5] is not ['p', >= '1' and <= '3'])) return false;
            hit = new(seat, update.Index, 0, update.X, update.Y, update.Type, update.Generation, room: room)
            {
                Control = control,
                Perks = parts.Length == 6 ? (ExecutionPerks)(parts[5][1] - '0') : default
            };
            return true;
        }
    }
}

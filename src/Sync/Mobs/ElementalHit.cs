using System.Globalization;

public sealed partial class NetNode
{
    // The damage is already in the strike. A positive timer identifies
    // an ongoing stack on the attacker's side, not a new damaging stack.
    internal readonly record struct ElementalHit(int Id, int Frames)
    {
        internal const int Fire = 88, Bleed = 89, Poison = 90, Shock = 91;
        internal const int PhysicalTick = 97, OilFire = 98, Burst = 99; // Wire only, never affect IDs.
        internal static bool Supports(int id) => id is Fire or Bleed or Poison or Shock;
        internal bool Valid => Id is PhysicalTick or OilFire or Burst ? Frames == 0 : Supports(Id) && Frames is >= 0 and <= 1200;
        internal string Encode(string origin) =>
            Valid ? FormattableString.Invariant($"{origin}e{Id}:{Frames}") : origin;

        internal static bool TryRead(ref string origin, out ElementalHit element)
        {
            element = default;
            int separator = origin.IndexOf('e');
            if (separator < 0) return true;
            var tail = origin.AsSpan(separator + 1);
            if (separator == 0 || origin[0] == 'x' || tail.Length is < 4 or > 7 || tail[2] != ':' ||
                !int.TryParse(tail[..2], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                !int.TryParse(tail[3..], NumberStyles.None, CultureInfo.InvariantCulture, out int frames)) return false;
            element = new(id, frames);
            if (!element.Valid) return false;
            origin = origin[..separator];
            return true;
        }
    }

    // One display marker can represent several guests. Consuming one
    // player's stacks must leave the other players' bleed time intact.
    internal sealed class GuestBleeds
    {
        private readonly double[] _until = new double[SeamlessCoop.CoopParty.Capacity + 1];

        internal int Update(int seat, double now, int frames)
        {
            if (SeamlessCoop.CoopParty.IsGuest(seat))
                _until[seat] = frames > 0 ? now + frames : 0;
            double end = now;
            for (int i = 2; i < _until.Length; ++i) end = System.Math.Max(end, _until[i]);
            return System.Math.Clamp((int)System.Math.Ceiling(end - now), 0, 1200);
        }
    }
}

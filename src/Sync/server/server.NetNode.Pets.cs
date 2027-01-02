using System.Globalization;
using System.Text;
using SeamlessCoop;
using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.Network;

public sealed partial class NetNode
{
    // Pollo Power can display the transformed player and eight eggs at
    // once, alongside existing pets. Keep the one-datagram byte cap.
    internal const int PetLimit = 16;
    private long _nextPetSample;
    private int _petClears;

    internal bool PetSampleDue(long now)
    {
        if (now < _nextPetSample) return false;
        _nextPetSample = now + 50;
        return ID > 0 && HasAnyConnection();
    }

    internal void SendPets(string level, int room, List<PetPose>? poses)
    {
        // A full set replaces the previous set. Repeat a recall in case of
        // loss, then stop sending entirely when the owner has no companions.
        if (poses is { Count: > 0 }) _petClears = 3;
        else if (_petClears == 0) return;
        else _petClears--;
        var line = BuildPetLine(Attempt, ID, Interlocked.Increment(ref _nextPositionSequence), level, room, poses);
        if (Encoding.UTF8.GetByteCount(line) <= ProtocolWire.SteamDatagramLimit)
            _ = SendLineSafe(line);
    }

    internal static string BuildPetLine(int attempt, int seat, long sequence, string level, int room,
        IReadOnlyList<PetPose>? poses)
    {
        var line = new StringBuilder(FormattableString.Invariant(
            $"SCPET|{attempt}|{seat}|{sequence}|{SanitizeWireToken(level)}|{room}"));
        int size = Encoding.UTF8.GetByteCount(line.ToString()) + 1;
        if (poses != null)
            for (int i = 0; i < Math.Min(PetLimit, poses.Count); ++i)
            {
                var data = poses[i].Pack();
                size += 1 + data.Length;
                if (size > ProtocolWire.SteamDatagramLimit) break;
                line.Append('|').Append(data);
            }
        return line.Append('\n').ToString();
    }

    // Pets must never create a peer, make a hidden owner visible, change the
    // owner's position or transfer an old-room pose to a replacement actor.
    private string? ReceivePets(string line, int? senderId, SteamClientConnection? sender)
    {
        if (line.Length >= ProtocolWire.SteamDatagramLimit ||
            Encoding.UTF8.GetByteCount(line) >= ProtocolWire.SteamDatagramLimit ||
            line.AsSpan().ContainsAny('\r', '\n')) return null;
        var p = line.Split('|', 7 + PetLimit);
        const NumberStyles digits = NumberStyles.None;
        var culture = CultureInfo.InvariantCulture;
        if (p.Length is < 6 or > 6 + PetLimit ||
            !int.TryParse(p[1], digits, culture, out var attempt) ||
            !int.TryParse(p[2], digits, culture, out var seat) || !CoopParty.IsPlayer(seat) || seat == ID ||
            (IsHost ? senderId != seat : senderId is not (null or 1)) ||
            !long.TryParse(p[3], digits, culture, out var sequence) || sequence <= 0 ||
            !int.TryParse(p[5], digits, culture, out var room)) return null;
        var poses = new PetPose[p.Length - 6];
        for (int i = 0; i < poses.Length; ++i)
        {
            if (PetPose.Read(p[i + 6]) is not { } pose) return null;
            for (int j = 0; j < i; ++j)
                if (poses[j].Id == pose.Id) return null;
            poses[i] = pose;
        }
        lock (_sync)
        {
            if (_disposed || sender is { Closed: true } || attempt != Attempt || _departedGuests.Contains(seat) ||
                !_remotes.TryGetValue(seat, out var state) || !state.HasPosition ||
                state.LevelId != p[4] || state.RoomId != room || sequence <= state.LastPetSequence) return null;
            state.LastPetSequence = sequence;
            state.Pets = poses.Length == 0 ? null : poses;
            state.PetsUntil = Environment.TickCount64 + 900;
            return IsHost ? line + "\n" : null;
        }
    }
}

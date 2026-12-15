namespace SeamlessCoop.PortableCore;

internal static class RoomVisibility
{
    // Choose a canonical route from the main map, independent of each machine's
    // sublevel order, door IDs and the entrance the player actually used.
    internal static int Branch(int root, int target, Func<int, IEnumerable<(int X, int Y, int To)>> doors)
    {
        if (target < 0) return -1;
        if (root == target) return 0;
        var seen = new HashSet<int> { root };
        var queue = new Queue<(int Layer, uint Hash)>();
        if (root >= 0) queue.Enqueue((root, 2166136261u));
        while (queue.TryDequeue(out var parent))
        {
            foreach (var door in doors(parent.Layer).OrderBy(d => d.X).ThenBy(d => d.Y))
            {
                if (!seen.Add(door.To)) continue;
                var hash = unchecked(((parent.Hash ^ (uint)door.X) * 16777619u ^ (uint)door.Y) * 16777619u);
                if (door.To == target) return (int)(hash & 0x3fffffff) + 1;
                queue.Enqueue((door.To, hash));
            }
        }

        // Non-door sublevels retain the original slot fallback in a separate range.
        return 0x40000001 + target;
    }

    // The parent floor is 0. A missing marker is tolerated only while spawning
    // on that floor, never as permission to draw someone in a reward room.
    internal static bool Matches(string level, int local, string? otherLevel, int? other)
    {
        if (local < 0 || string.IsNullOrEmpty(level)) return false;
        if (!string.IsNullOrEmpty(otherLevel) &&
            !string.Equals(level, otherLevel, StringComparison.Ordinal)) return false;
        return other.HasValue ? other == local : local == 0;
    }
}

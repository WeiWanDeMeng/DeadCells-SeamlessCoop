using Serilog;

namespace SeamlessCoop;

internal static partial class RunFiles
{
    // Only confirmed slot deletion and manual import use this path.
    // The payload and retired files stay on the same volume as the slot.
    // Moving the payload to .dat (import) or .empty (delete) commits the
    // operation. Its presence after an interruption means roll back.
    private const string ChangeSuffix = ".coop-change";
    private const string Payload = "replacement.pending";

    private static IEnumerable<string> SlotFiles(string live, bool clearProgress)
    {
        yield return Path.ChangeExtension(live, ".outfit.json");
        yield return Path.ChangeExtension(live, ".coop.json");
        if (clearProgress)
        {
            string progress = Path.ChangeExtension(live, ".progress");
            yield return progress;
            yield return progress + ".bak";
            yield return progress + ".tmp";
        }
        var file = Path.ChangeExtension(live, ".resume");
        yield return file + Recent;
        yield return file + Recent + ".tmp";
        foreach (var path in Receipts(file)) yield return path;
        foreach (var path in Receipts(file, ".ended")) yield return path;
        foreach (var suffix in new[] { "", Pending, Live, Offline, Castle, ".loading", Solo })
        {
            yield return file + suffix;
            yield return file + suffix + ".tmp";
        }
    }

    private static FileStream LockSlot(string live) =>
        new(live + ChangeSuffix + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);

    internal static void ChangeSlot(string live, byte[]? import, bool clearProgress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(live)!);
        using var lease = LockSlot(live);
        string directory = live + ChangeSuffix;
        if (Directory.Exists(directory)) FinishChange(live);
        var file = Path.ChangeExtension(live, ".resume");
        Task? writing;
        lock (RecentLock) writing = LatestWrites.GetValueOrDefault(file)?.Finished.Task;
        if (writing != null && !writing.Wait(TimeSpan.FromSeconds(2)))
            throw new IOException("The last character save is still in progress.");

        bool deleting = import == null;
        string pending = Path.Combine(directory, Payload);
        var paths = SlotFiles(live, deleting || clearProgress).ToList();
        if (deleting) paths.Add(live);
        Directory.CreateDirectory(directory);
        try
        {
            WriteTemporary(pending, import ?? []);
            foreach (string path in paths)
            {
                if (!File.Exists(path)) continue;
                if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Cannot replace protected slot file: " + path);
                File.Move(path, Path.Combine(directory, Path.GetFileName(path)));
            }
            File.Move(pending, deleting ? live + ".empty" : live, true);
        }
        catch
        {
            FinishChange(live);
            throw;
        }
        // An antivirus temporarily locking a retired file cannot undo the
        // commit. Cleanup can safely be retried on the next game launch.
        try { FinishChange(live); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "[Resume] Cleanup deferred for {File}", live);
        }
    }

    private static void FinishChange(string live)
    {
        string directory = live + ChangeSuffix;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected slot staging directory.");
        string pending = Path.Combine(directory, Payload);
        bool rollback = File.Exists(pending);
        string staged = Path.Combine(directory, Path.GetFileName(live));
        foreach (string path in SlotFiles(staged, true).Append(staged).ToArray())
        {
            if (!File.Exists(path)) continue;
            if (rollback) File.Move(path, Path.Combine(Path.GetDirectoryName(live)!, Path.GetFileName(path)));
            else File.Delete(path);
        }
        if (rollback) File.Delete(pending);
        Directory.Delete(directory);
    }

    internal static void RecoverSlotChanges(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var dir in Directory.EnumerateDirectories(folder, "user_*.dat" + ChangeSuffix).ToArray())
        {
            string live = dir[..^ChangeSuffix.Length];
            string name = Path.GetFileNameWithoutExtension(live);
            if (!name.StartsWith("user_", StringComparison.Ordinal) ||
                !int.TryParse(name.AsSpan(5), out int slot) || slot < 0 || name != $"user_{slot}") continue;
            try
            {
                using var lease = LockSlot(live);
                FinishChange(live);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "[Resume] Could not finish slot change for {File}", live);
            }
        }
    }
}

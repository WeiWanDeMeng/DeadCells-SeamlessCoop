using Bytes = dc.haxe.io.Bytes;
using ModCore.Utilities;
using SaveIO = dc.tool.Hook__File;
using IO = System.IO.File;

namespace SeamlessCoop;

// Never upload a co-op world via the game's Steam Cloud wrapper. Use the game's original
// reader once for a vanilla slot, including when its only copy lives in Steam Cloud.
internal static class LocalSlots
{
    // The title may display a slot before the game's first Save.tryLoad. Materialise
    // the copy now so a new co-op run cannot be the first writer to an existing slot.
    internal static void ImportSelected()
    {
        if (!LobbySession.ShouldUseMultiplayerSaveStore()) return;
        var slot = LobbySession.ResolveSaveSlotNumber(null);
        var file = LobbySession.GetMultiplayerSaveLivePath(slot);
        if (IO.Exists(file) || !CanImport(file, LobbySession.GetOriginalSaveRelativeFilePath(slot))) return;
        var name = LobbySession.GetMultiplayerSaveRelativeFilePath(slot).AsHaxeString();
        if (dc.tool.File.Class.exists.Invoke(name))
            _ = dc.tool.File.Class.getBytes.Invoke(name);
    }

    internal static void Install()
    {
        SaveIO.exists += (orig, name) =>
        {
            if (!Resolve(name, out string file, out var source)) return orig(name);
            if (IsCustomLaunchFile(source)) return true;
            return IO.Exists(file) || (CanImport(file, source) && orig(source.AsHaxeString()));
        };
        SaveIO.getBytes += (orig, name) =>
        {
            if (!Resolve(name, out string file, out var source)) return orig(name);
            if (IsCustomLaunchFile(source)) return Bytes.Create(LobbySession.CustomLaunchBytes!);
            if (TrySlot(source, out int slot) && slot == LobbySession.ResolveSaveSlotNumber(null) &&
                WorldSync.TakeRichterReturn() is { } castle)
                return Bytes.Create(castle);
            if (IO.Exists(file)) return Bytes.Create(IO.ReadAllBytes(file));
            if (!CanImport(file, source)) return null!;
            var original = source.AsHaxeString();
            if (!dc.tool.File.Class.exists.Invoke(original)) return null!;
            var data = orig(original);
            if (data != null && data.length > 0) Store(file, data.AsSpan());
            return data!;
        };
        SaveIO.saveBytes += (orig, name, bytes) =>
        {
            if (name == null || TrySlot(name.ToString(), out _)) return;
            if (Resolve(name, out var file, out var source))
            {
                if (IsCustomLaunchFile(source)) return;
                Store(file, bytes.AsSpan());
                LobbySession.NoteCustomSave(source);
            }
            else orig(name, bytes);
        };
        SaveIO.delete += (orig, name) =>
        {
            if (name == null || TrySlot(name.ToString(), out _)) return;
            if (!Resolve(name, out var file, out var source)) { orig(name); return; }
            if (TrySlot(source, out int slot))
            {
                // Do this only on a confirmed game delete, never as the confirmation dialog opens.
                Store(file + ".empty", []);
                SharedProgress.ClearSlot(slot);
                MUser.ClearCoopId(slot);
            }
            IO.Delete(file);
        };
    }

    private static bool IsCustomLaunchFile(string source) =>
        LobbySession.CustomLaunchBytes != null && source.StartsWith("customGameData_", StringComparison.Ordinal) &&
        !source.Contains("_customPreset_", StringComparison.Ordinal);

    private static bool Resolve(dc.String name, out string local, out string source)
    {
        const string prefix = LobbySession.MultiplayerSaveFolderName + "/";
        string path = name?.ToString()?.Replace('\\', '/') ?? "";
        local = source = "";
        if (path.StartsWith(prefix, StringComparison.Ordinal)) source = path[prefix.Length..];
        else if (path is "dc_options.json" or "options.json" ||
                 path.StartsWith("customGameData_", StringComparison.Ordinal)) source = path;
        else return false;
        if (source is "" or "." or ".." || source.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid save path.");
        if (source.StartsWith("customGameData_", StringComparison.Ordinal))
            source = LobbySession.EditorFile(source);
        local = LobbySession.GetAbsoluteSavePath(prefix + source);
        return true;
    }

    private static bool TrySlot(string source, out int slot)
    {
        slot = -1;
        return source.StartsWith("user_", StringComparison.Ordinal) && source.EndsWith(".dat", StringComparison.Ordinal)
            && int.TryParse(source.AsSpan(5, source.Length - 9), out slot) && slot >= 0;
    }

    // A previous client may have earned progress before ever saving a native world.
    // The journal layers on top of the original profile and does not replace it.
    internal static bool CanImport(string file, string source) =>
        (source is "dc_options.json" or "options.json" || TrySlot(source, out _)) &&
        !IO.Exists(file) && !IO.Exists(file + ".empty");

    private static void Store(string file, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".writing";
        using (var writer = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            writer.Write(bytes);
            writer.Flush(true);
        }
        IO.Move(temp, file, true);
    }
}

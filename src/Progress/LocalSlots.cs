using Bytes = dc.haxe.io.Bytes;
using ModCore.Utilities;
using System.Text.Json;
using SeamlessCoop.KingHead;
using SaveIO = dc.tool.Hook__File;
using IO = System.IO.File;

namespace SeamlessCoop;

// Never upload a co-op world via the game's Steam Cloud wrapper. Use the game's original
// reader once for a vanilla slot, including when its only copy lives in Steam Cloud.
internal static class LocalSlots
{
    // The native slot may not exist yet for someone who has only joined
    // friends. Keep the two personal choices independent of the saved world.
    internal readonly record struct Outfit(string Body, string Head)
    {
        internal static Outfit Read(dc.User user) => new(
            user.heroSkin?.ToString() ?? "PrisonerDefault",
            user.heroHeadSkin?.ToString() ?? "BaseFlame");

        internal bool Valid => Body is { Length: > 0 and <= 128 } && Head is { Length: > 0 and <= 128 } &&
            dc.Cdb.Class.getSkinInfo(Body.AsHaxeString())?.item?.ToString() == Body &&
            HeadSkinData.Find(Head) != null;

        internal void Apply(dc.User user)
        {
            user.heroSkin = Body.AsHaxeString();
            user.heroHeadSkin = Head.AsHaxeString();
        }
    }

    private static int _outfitSlot = -1;
    private static Outfit? _outfit;

    internal static string OutfitPath(int slot) =>
        Path.ChangeExtension(LobbySession.GetMultiplayerSaveLivePath(slot), ".outfit.json");

    internal static Outfit? SelectedOutfit()
    {
        if (!LobbySession.ShouldUseMultiplayerSaveStore() || WorldSync.customHeads == null) return null;
        int slot = LobbySession.ResolveSaveSlotNumber(null);
        if (_outfitSlot == slot) return _outfit;
        _outfit = null;
        _outfitSlot = slot;
        try
        {
            string file = OutfitPath(slot);
            if (IO.Exists(file) && new FileInfo(file).Length <= 2048)
            {
                var look = JsonSerializer.Deserialize<Outfit>(IO.ReadAllBytes(file));
                if (look.Valid) _outfit = look;
            }
        }
        catch (Exception ex)
        {
            WorldSync.Instance?.Logger.Warning(ex, "[Seamless] Could not read outfit for slot {Slot}", slot + 1);
        }
        return _outfit;
    }

    internal static void SaveOutfit(int slot, Outfit look)
    {
        _outfitSlot = slot;
        _outfit = look;
        Store(OutfitPath(slot), JsonSerializer.SerializeToUtf8Bytes(look));
    }

    internal static void Replace(int slot, Bytes? imported, bool clearProgress)
    {
        RunFiles.ChangeSlot(LobbySession.GetMultiplayerSaveLivePath(slot), imported?.AsSpan().ToArray(), clearProgress);
        if (_outfitSlot == slot) _outfitSlot = -1;
        RunResume.SlotReplaced(slot);
        MUser.ClearCoopId(slot);
    }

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
            if (TrySlot(source, out int selected) && RunResume.TakeNative(selected) is { } resume)
                return Bytes.Create(resume);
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
            bool deletingSlot = TrySlot(source, out int slot);
            if (deletingSlot)
            {
                // Do this only on a confirmed game delete, never as the confirmation dialog opens.
                try { Replace(slot, null, true); }
                catch (Exception ex)
                {
                    WorldSync.Instance?.Logger.Warning(ex, "[Seamless] Could not delete slot {Slot}", slot + 1);
                    LobbySession.SlotChangeFailed();
                    return;
                }
            }
            else IO.Delete(file);
            // SaveChoice.onDelete may only have opened a confirmation. Refresh
            // the lobby after the actual delete, outside the file callback.
            if (deletingSlot && slot == LobbySession.ResolveSaveSlotNumber(null))
                MainThreadPump.EnqueueCriticalMainThreadCoalesced("save:refresh-after-delete",
                    LobbySession.NotifyMultiplayerSaveSlotChanged);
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

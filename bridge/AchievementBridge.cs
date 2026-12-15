using System.Runtime.InteropServices;
using ModCore.Events;
using ModCore.Events.Interfaces.VM;
using ModCore.Modules;
using ModCore.Plugins;
using ModCore.Storage;

namespace SeamlessCoop.Achievements;

// The VM binds natives before normal mods load. Resolve only the two Steam
// achievement primitives ahead of DCCM's always-true stubs. The game and
// platform hooks still block unlocking until the mod enables it locally.
[Plugin]
public sealed class AchievementBridge : PluginBase, IOnResolveNativeFunction
{
    public override int Priority => ModulePriorities.NativeModuleResolver - 1;
    private nint _steam;
    private bool _read, _write;

    protected override void Initialize() { }

    public EventResult<nint> OnResolveNativeFunction(IOnResolveNativeFunction.NativeFunctionInfo info)
    {
        if (info.libname != "steam" || info.name is not ("get_achievement" or "set_achievement"))
            return default;

        // Keep the same library as the VM loaded for the lifetime of the process.
        if (_steam == 0 && !NativeLibrary.TryLoad(FolderInfo.CurrentNativeRoot.GetFilePath("steam.hdll"), out _steam))
            return default;
        if (!NativeLibrary.TryGetExport(_steam, "steam_" + info.name, out var entry))
            return default;

        if (info.name == "get_achievement") _read = true;
        else _write = true;
        if (_read && _write) AppContext.SetSwitch("SeamlessCoop.SteamAchievementBindings", true);
        return entry;
    }
}

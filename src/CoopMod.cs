using CineHookInitialize;
using ModCore.Events;
using ModCore.Mods;
using SeamlessCoop.Interaction;
using SeamlessCoop.Interface.ModuleInitializing;
using SeamlessCoop.Mobs.Levelinit;
using SeamlessCoop.Mobs.MobsSynchronization;
using SeamlessCoop.MultiplayerModUI.Connection;
using SeamlessCoop.MultiplayerModUI.LevelExit;
using SeamlessCoop.MultiplayerModUI.Minimap;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using SeamlessCoop.Tools.ModLang;

namespace SeamlessCoop;

public sealed class CoopMod(ModInfo info) : ModBase(info)
{
    public override string GetDisplayName() => "Seamless Co-op · 无缝联机";

    public override void Initialize()
    {
        SteamAchievements.Initialize(Logger);
        var sync = new WorldSync(Info);
        sync.Attach();
        LocalSlots.Install();
        LobbySession.RunMultiplayerSaveStartupRecovery(Logger);
        LobbySession.SanitizeMultiplayerJsonSaves(Logger);

        _ = new MultiplayerModLang(sync);
        _ = new CineHooks();
        _ = new MultiplayerUI(sync, 0);
        _ = new Levelinit();
        _ = new MobsSynchronization(sync);
        _ = new Minimapreveal();
        _ = new LevelExitSync(sync);
        _ = new InteractionSync(sync);
        ConnectionUI.Initialize(sync);
        LobbySession.Initialize(Logger);
        EventSystem.BroadcastEvent<IOnAdvancedModuleInitializing, WorldSync>(sync);
        SharedProgress.Install(Logger);
        StartingEquipment.Install();
        SharedDrops.Install();
        Logger.Information("[Seamless] Ready {Version}, protocol {Protocol}", BuildInfo.Version, BuildInfo.NetworkProtocolVersion);
    }
}

internal static class BuildInfo
{
    internal const string Version = "1.9.1";
    internal const string NetworkBuild = Version;
    internal const string SourceMarker = "SeamlessCoop-" + Version;
    internal const int NetworkProtocolVersion = 65036;
}

internal static class MultiplayerSettingsStorage
{
    public static bool EnableMobsSync => true;
    public static double MobsInterpolationQuality => 0.20;
    public static bool SyncVerticalPosition => true;
    public static bool DebugMobsSyncTrace => false;
    public static bool DebugBossSyncTrace => false;
    public static bool ShowPerfLogs => false;
    public static double MobsHpMultiplier { get; set; } = 1.0;
    public static double BossesHpMultiplier { get; set; } = 1.0;
}

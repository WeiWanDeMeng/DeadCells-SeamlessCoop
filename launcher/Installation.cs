using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Steamworks;

internal sealed record Installation(string Package, string Game, string State, bool Workshop)
{
    internal const string AppId = "588650";
    private const EItemState Updating = EItemState.k_EItemStateDownloading |
        EItemState.k_EItemStateDownloadPending | EItemState.k_EItemStateNeedsUpdate;

    internal static bool TryWorkshopId(string package, out ulong id)
    {
        var folder = new DirectoryInfo(package);
        id = 0;
        return folder.Parent?.Name == AppId &&
            string.Equals(folder.Parent.Parent?.Name, "content", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(folder.Name, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    internal static bool Ready(EItemState state) =>
        (state & (EItemState.k_EItemStateInstalled | Updating)) == EItemState.k_EItemStateInstalled;

    internal static Installation Locate(string package)
    {
        if (!TryWorkshopId(package, out var item))
            return new(package, Path.GetFullPath(Path.Combine(package, "..")), package, false);

        // The game and the subscription need not be on the same Steam library drive.
        Environment.SetEnvironmentVariable("SteamAppId", AppId);
        Environment.SetEnvironmentVariable("SteamGameId", AppId);
        string native = Path.Combine(package, "core", "native", "win-x64", "steam_api64.dll");
        var library = NativeLibrary.Load(native);
        try
        {
            var result = SteamAPI.InitEx(out var error);
            if (result != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
                throw new InvalidOperationException(Tr.Of("无法连接 Steam。请登录 Steam，等游戏库加载完成后再启动。\n", "Cannot reach Steam. Log in, wait for your library to load and try again.\n", "Нет связи со Steam. Войдите в Steam, дождитесь загрузки библиотеки и запустите снова.\n") + error);
            try
            {
                var game = new AppId_t(588650);
                var id = new PublishedFileId_t(item);
                if (SteamUtils.GetAppID() != game || SteamApps.GetAppInstallDir(game, out var path, 4096) == 0 ||
                    !Path.IsPathFullyQualified(path))
                    throw new InvalidOperationException(Tr.Of("未找到 Steam 版《死亡细胞》，请先安装游戏。", "The Steam version of Dead Cells was not found. Install the game first.", "Не найдена Steam-версия Dead Cells. Сначала установите игру."));
                var state = (EItemState)SteamUGC.GetItemState(id);
                if (!Ready(state))
                {
                    if (state.HasFlag(EItemState.k_EItemStateNeedsUpdate)) SteamUGC.DownloadItem(id, true);
                    throw new InvalidOperationException(Tr.Of("联机 MOD 尚未安装完成或有更新。请在 Steam 下载页面等待工坊下载完成，再打开 PlayCoop.exe。", "The mod is still downloading or updating. Wait for Steam to finish, then start PlayCoop.exe again.", "Мод еще скачивается или обновляется. Дождитесь окончания загрузки в Steam и запустите снова."));
                }
                if (!SteamUGC.GetItemInstallInfo(id, out _, out string installed, 4096, out _) ||
                    !Path.TrimEndingDirectorySeparator(Path.GetFullPath(installed)).Equals(package, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(Tr.Of("请从 Steam 当前订阅的无缝联机目录中打开 PlayCoop.exe。", "Start PlayCoop.exe from the folder of the mod you are subscribed to in Steam.", "Запускайте PlayCoop.exe из папки мода, на который вы подписаны в Steam."));
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) throw new IOException(Tr.Of("找不到本机应用数据目录。", "The local application data folder was not found.", "Не найдена папка данных приложений Windows."));
                return new(package, Path.GetFullPath(path), Path.Combine(local, "DeadCells", "SeamlessCoop", "Workshop"), true);
            }
            finally { SteamAPI.Shutdown(); }
        }
        finally { NativeLibrary.Free(library); }
    }

    internal string Logs => Path.Combine(State, "logs");
    internal string Config => Path.Combine(State, "config");

    internal void PrepareState()
    {
        Directory.CreateDirectory(Logs);
        if (!Workshop) return;
        Directory.CreateDirectory(Config);
        // Match a fresh full package's personal achievement default on each update.
        var stamp = Path.Combine(State, "installed-version.txt");
        var version = typeof(Installation).Assembly.GetName().Version!.ToString(3);
        if (File.Exists(stamp) && File.ReadAllText(stamp, System.Text.Encoding.UTF8).Trim() == version) return;
        File.Copy(Path.Combine(Package, "config", "SteamAchievements.json"), Path.Combine(Config, "SteamAchievements.json"), true);
        File.WriteAllText(stamp, version, new System.Text.UTF8Encoding(false));
    }

    internal void Configure(ProcessStartInfo start)
    {
        start.WorkingDirectory = Game;
        var env = start.Environment;
        env["SteamAppId"] = AppId;
        env["SteamGameId"] = AppId;
        env["DEAD_CELLS_GAME_PATH"] = Game;
        env["DCCM_OverridePath_GAME_ROOT"] = Game;
        env["DCCM_OverridePath_SAVE_ROOT"] = Path.Combine(Game, "save");
        env["DCCM_OverridePath_CORE_ROOT"] = Package;
        env["DCCM_OverridePath_CORE_LOGS"] = Logs;
        env["DCCM_OverridePath_CORE_CACHE"] = Path.Combine(State, "cache");
        env["DCCM_OverridePath_CORE_CONFIG"] = Config;
        env["DCCM_OverridePath_CORE_DATA"] = Path.Combine(State, "data");
        env["DCCM_OverridePath_CORE_MODS"] = Path.Combine(Package, "mods");
        env["DCCM_OverridePath_CORE_PLUGINS"] = Path.Combine(Package, "plugins");
        env.Remove("DCCM_EXTRA_MODS_PATHS");
        env.Remove("DCCM_EXTRA_PLUGINS_PATHS");
    }
}

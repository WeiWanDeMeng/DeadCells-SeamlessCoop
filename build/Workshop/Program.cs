using Steamworks;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

internal static class Workshop
{
    private static readonly AppId_t Game = new(588650);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static void Check(bool ok, string action)
    {
        if (!ok) throw new InvalidOperationException(action);
    }

    private static T Wait<T>(SteamAPICall_t call, Action? progress = null) where T : struct
    {
        Check(call != SteamAPICall_t.Invalid, "Steam rejected " + typeof(T).Name);
        bool failed = false, done = false;
        T result = default;
        using var callback = CallResult<T>.Create((value, io) => { result = value; failed = io; done = true; });
        callback.Set(call);
        long start = Environment.TickCount64, next = start;
        while (!done)
        {
            SteamAPI.RunCallbacks();
            long now = Environment.TickCount64;
            if (now >= next && !done) { progress?.Invoke(); next = now + 5000; }
            if (now - start > 1200000) throw new TimeoutException(typeof(T).Name);
            Thread.Sleep(50);
        }
        Check(!failed, "Steam I/O failure, check item status before retrying");
        return result;
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Utf8;
        if (args.Length == 0)
        {
            Console.WriteLine("account | create | info ID | subscribe ID | stage ID ZIP NOTES | publish ID | update ID ZIP NOTES");
            return 2;
        }
        Environment.SetEnvironmentVariable("SteamAppId", "588650");
        if (SteamAPI.InitEx(out var error) != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        try
        {
            Check(SteamUtils.GetAppID() == Game && SteamUser.BLoggedOn() && SteamApps.BIsSubscribedApp(Game),
                "Log in to Steam with an account that owns Dead Cells.");
            Console.WriteLine($"Steam account: {SteamFriends.GetPersonaName()}");
            if (args is ["account"]) return 0;
            if (args is ["create"])
            {
                var item = Wait<CreateItemResult_t>(SteamUGC.CreateItem(Game, EWorkshopFileType.k_EWorkshopFileTypeCommunity));
                Check(item.m_eResult == EResult.k_EResultOK, item.m_eResult.ToString());
                Console.WriteLine($"Item ID {item.m_nPublishedFileId}, agreement required: {item.m_bUserNeedsToAcceptWorkshopLegalAgreement}");
                return 0;
            }
            Check(args.Length >= 2 && ulong.TryParse(args[1], out _), "A Workshop item ID is required.");
            var id = new PublishedFileId_t(ulong.Parse(args[1]));
            if (args is ["info", _] or ["subscribe", _])
            {
                if (args[0] == "subscribe")
                {
                    var sub = Wait<RemoteStorageSubscribePublishedFileResult_t>(SteamUGC.SubscribeItem(id));
                    Check(sub.m_eResult == EResult.k_EResultOK, sub.m_eResult.ToString());
                    Console.WriteLine("Download requested: " + SteamUGC.DownloadItem(id, true));
                }
                Console.WriteLine($"State: {(EItemState)SteamUGC.GetItemState(id)}");
                if (SteamUGC.GetItemDownloadInfo(id, out var downloaded, out var total))
                    Console.WriteLine($"Downloaded: {downloaded}/{total}");
                if (SteamUGC.GetItemInstallInfo(id, out var bytes, out var path, 2048, out _))
                    Console.WriteLine($"Installed: {path} ({bytes} bytes)");
                var d = Wait<SteamUGCRequestUGCDetailsResult_t>(SteamUGC.RequestUGCDetails(id, 0)).m_details;
                Console.WriteLine($"{d.m_eResult} {d.m_eVisibility} {d.m_rgchTitle} owner={d.m_ulSteamIDOwner == SteamUser.GetSteamID().m_SteamID} app={d.m_nConsumerAppID} banned={d.m_bBanned} deps={d.m_unNumChildren}");
                return 0;
            }

            bool publish = args is ["publish", _];
            Check(publish || args is ["stage" or "update", _, _, _], "Unknown command");
            var handle = SteamUGC.StartItemUpdate(Game, id);
            Check(handle != UGCUpdateHandle_t.Invalid, "Update handle");
            var visibility = args[0] == "stage"
                ? ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPrivate
                : ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPublic;
            Check(SteamUGC.SetItemVisibility(handle, visibility), "Visibility");
            string notes = "";
            if (!publish)
            {
                // Only upload a fresh extraction of the distribution. Never upload a live install.
                var root = Path.GetFullPath(Path.Combine(".work", "workshop-" + Guid.NewGuid().ToString("N")));
                ZipFile.ExtractToDirectory(args[2], root);
                string folder = Path.Combine(root, "SeamlessCoop");
                foreach (var name in new[] { "PlayCoop.exe", "core/host/DCCMShell.dll", "mods/SeamlessCoop/SeamlessCoop.dll", "runtime/dotnet.exe", "LICENSE" })
                    Check(File.Exists(Path.Combine(folder, name)), "Missing " + name);
                Check(File.ReadAllText(Path.Combine(folder, "ModCoreVersion.txt"), Utf8).Trim() == "35.16.4", "DCCM version");
                using var info = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "mods/SeamlessCoop/modinfo.json"), Utf8));
                var version = info.RootElement.GetProperty("version").GetString();
                Check(info.RootElement.GetProperty("name").GetString() == "SeamlessCoop" &&
                    Path.GetFileName(args[2]) == $"SeamlessCoop-{version}-win-x64.zip", "Package mismatch");
                var preview = Path.GetFullPath("workshop/preview.jpg");
                var description = File.ReadAllText("workshop/description.txt", Utf8).Replace("{version}", version).Trim();
                notes = File.ReadAllText(args[3], Utf8).Trim();
                Check(new FileInfo(preview).Length < 1024 * 1024 && notes.Length > 0, "Preview or notes");
                Check(SteamUGC.SetItemTitle(handle, "死亡细胞 · 无缝联机 | Seamless Co-op (2–6 Players)"), "Title");
                Check(SteamUGC.SetItemDescription(handle, description), "Description");
                Check(SteamUGC.SetItemTags(handle, new[] { "Gameplay" }), "Tags");
                Check(SteamUGC.SetItemPreview(handle, preview), "Preview");
                Check(SteamUGC.SetItemContent(handle, folder), "Content");
                Console.WriteLine("Staging " + folder);
            }
            var response = Wait<SubmitItemUpdateResult_t>(SteamUGC.SubmitItemUpdate(handle, notes), () =>
            {
                var stage = SteamUGC.GetItemUpdateProgress(handle, out var done, out var total);
                Console.WriteLine($"{stage} {done}/{total}");
            });
            Console.WriteLine($"{response.m_eResult} visibility={visibility} agreement required: {response.m_bUserNeedsToAcceptWorkshopLegalAgreement}");
            Check(response.m_eResult == EResult.k_EResultOK, "Update failed");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        finally { SteamAPI.Shutdown(); }
    }
}

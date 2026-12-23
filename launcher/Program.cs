using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr owner, string message, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            using var mutex = new Mutex(true, @"Local\DeadCells_SeamlessCoop_588650", out bool owner);
            if (!owner) return Error("联机版已在运行。");
            if (Process.GetProcessesByName("deadcells").Length > 0 || Process.GetProcessesByName("deadcells_gl").Length > 0)
                return Error("请先退出正在运行的《死亡细胞》。");
            if (Process.GetProcessesByName("steam").Length == 0)
                return Error("请先打开 Steam 并登录，再双击 PlayCoop.exe。");
            var install = Installation.Locate(folder);
            var game = install.Game;
            var runtime = Path.Combine(folder, "runtime");
            var native = Path.Combine(folder, "core", "native", "win-x64");
            var shell = Path.Combine(folder, "core", "host", "DCCMShell.dll");
            var exe = Path.Combine(game, "deadcells_gl.exe");
            if (!File.Exists(exe) || !File.Exists(Path.Combine(game, "res.pak")) ||
                !File.Exists(Path.Combine(game, "steam.hdll")))
                return Error(install.Workshop ? "游戏文件不完整，请通过 Steam 验证《死亡细胞》游戏文件。" :
                    "请把整个 SeamlessCoop 文件夹放入 Steam 的 Dead Cells 目录，和 deadcells_gl.exe 放在同一级。");
            using (var file = File.OpenRead(exe))
                if (Convert.ToHexString(SHA256.HashData(file)) != "D29F14E50D0E29217C11309674787411A25ACA1696F329DFCB6BAB64AFB69E0B")
                    return Error("游戏版本与联机包不匹配。此版本适用于 Windows Steam build 23762174。");
            if (!File.Exists(shell) || !File.Exists(Path.Combine(runtime, "dotnet.exe")) ||
                !File.Exists(Path.Combine(folder, "mods", "SeamlessCoop", "SeamlessCoop.dll")) ||
                !File.Exists(Path.Combine(folder, "plugins", "SeamlessCoop.Achievements", "SeamlessCoop.Achievements.dll")))
                return Error(install.Workshop ? "联机组件不完整，请在 Steam 中检查订阅下载进度。" : "文件缺失，请完整解压联机包。");
            if (args is ["--check-install"]) return 0;
            install.PrepareState();
            if (install.Workshop && args.Length == 0) OfferShortcut(install);

            var start = new ProcessStartInfo(Path.Combine(runtime, "dotnet.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add(shell);
            if (args.Length == 2 && args[0] == "+connect_lobby" && ulong.TryParse(args[1], out _))
            {
                start.ArgumentList.Add(args[0]);
                start.ArgumentList.Add(args[1]);
            }
            install.Configure(start);
            start.Environment["DOTNET_ROOT"] = runtime;
            start.Environment["DOTNET_ROOT_X64"] = runtime;
            start.Environment["PATH"] = native + ";" + start.Environment["PATH"];

            string logFile = Path.Combine(install.Logs, "launch.log");
            using var log = new StreamWriter(logFile, false, new UTF8Encoding(false)) { AutoFlush = true };
            log.WriteLine($"[Launcher] source={(install.Workshop ? "Workshop" : "Manual")} version={typeof(Program).Assembly.GetName().Version?.ToString(3)}");
            using var child = new Process { StartInfo = start };
            void Write(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null) lock (log) log.WriteLine(e.Data);
            }
            child.OutputDataReceived += Write;
            child.ErrorDataReceived += Write;
            child.Start();
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            child.WaitForExit();
            return child.ExitCode == 0 ? 0 : Error($"游戏异常退出 ({child.ExitCode})。请查看 {logFile}");
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    private static void OfferShortcut(Installation install)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var stamp = Path.Combine(install.State, "shortcut-prompted");
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (File.Exists(stamp) || string.IsNullOrEmpty(desktop)) return;
            var path = Path.Combine(desktop, "死亡细胞 · 无缝联机.lnk");
            if (File.Exists(path)) return;
            if (MessageBox(IntPtr.Zero, "是否创建联机版桌面快捷方式？\nCreate a desktop shortcut for Seamless Co-op?",
                "死亡细胞 · 无缝联机", 0x24) == 6)
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
                dynamic shortcut = shell.CreateShortcut(path);
                shortcut.TargetPath = Path.Combine(install.Package, "PlayCoop.exe");
                shortcut.WorkingDirectory = install.Package;
                shortcut.IconLocation = Path.Combine(install.Game, "deadcells.exe") + ",0";
                shortcut.Save();
            }
            File.WriteAllText(stamp, "", new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            MessageBox(IntPtr.Zero, "未能创建快捷方式，游戏将继续启动。\n" + ex.Message, "死亡细胞 · 无缝联机", 0x30);
        }
    }

    private static int Error(string text)
    {
        MessageBox(IntPtr.Zero, text, "Dead Cells · 无缝联机", 0x30);
        return 1;
    }
}

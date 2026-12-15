using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr owner, string message, string caption, uint type);

    private static int Main(string[] args)
    {
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            var game = Path.GetFullPath(Path.Combine(folder, ".."));
            var runtime = Path.Combine(folder, "runtime");
            var native = Path.Combine(folder, "core", "native", "win-x64");
            var shell = Path.Combine(folder, "core", "host", "DCCMShell.dll");
            var exe = Path.Combine(game, "deadcells_gl.exe");
            if (!File.Exists(exe) || !File.Exists(Path.Combine(game, "res.pak")) ||
                !File.Exists(Path.Combine(game, "steam.hdll")))
                return Error("请把整个 SeamlessCoop 文件夹放入 Steam 的 Dead Cells 目录，和 deadcells_gl.exe 放在同一级。");
            using (var file = File.OpenRead(exe))
                if (Convert.ToHexString(SHA256.HashData(file)) != "D29F14E50D0E29217C11309674787411A25ACA1696F329DFCB6BAB64AFB69E0B")
                    return Error("游戏版本与联机包不匹配。此版本适用于 Windows Steam build 23762174。");
            if (!File.Exists(shell) || !File.Exists(Path.Combine(folder,"mods","SeamlessCoop","SeamlessCoop.dll")))
                return Error("文件缺失，请完整解压联机包。");
            using var mutex = new Mutex(true, @"Local\DeadCells_SeamlessCoop_588650", out bool owner);
            if (!owner) return Error("联机版已在运行。");
            if (Process.GetProcessesByName("deadcells").Length > 0 || Process.GetProcessesByName("deadcells_gl").Length > 0)
                return Error("请先退出正在运行的《死亡细胞》。");
            if (Process.GetProcessesByName("steam").Length == 0)
                return Error("请先打开 Steam 并登录，再双击 PlayCoop.exe。");

            var start = new ProcessStartInfo(Path.Combine(runtime, "dotnet.exe"))
            {
                WorkingDirectory = game, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add(shell);
            if (args.Length == 2 && args[0] == "+connect_lobby" && ulong.TryParse(args[1], out _))
            {
                start.ArgumentList.Add(args[0]);
                start.ArgumentList.Add(args[1]);
            }
            start.Environment["SteamAppId"] = "588650";
            start.Environment["SteamGameId"] = "588650";
            start.Environment["DOTNET_ROOT"] = runtime;
            start.Environment["DOTNET_ROOT_X64"] = runtime;
            start.Environment["DEAD_CELLS_GAME_PATH"] = game;
            start.Environment["PATH"] = native + ";" + start.Environment["PATH"];
            start.Environment["DCCM_OverridePath_GAME_ROOT"] = game;
            start.Environment["DCCM_OverridePath_CORE_ROOT"] = folder;

            var logs = Directory.CreateDirectory(Path.Combine(folder, "logs")).FullName;
            string logFile = Path.Combine(logs, "launch.log");
            using var log = new StreamWriter(logFile, false, new UTF8Encoding(false)) { AutoFlush = true };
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

    private static int Error(string text)
    {
        MessageBox(IntPtr.Zero, text, "Dead Cells · 无缝联机", 0x30);
        return 1;
    }
}

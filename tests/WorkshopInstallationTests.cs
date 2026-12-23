using System.Diagnostics;
using Steamworks;
using Xunit;

public sealed class WorkshopInstallationTests
{
    [Fact]
    public void OnlyTheDeadCellsWorkshopUsesSteamLookup()
    {
        Assert.True(Installation.TryWorkshopId(@"E:\Steam\steamapps\workshop\content\588650\3861553814\", out var item));
        Assert.Equal(3861553814UL, item);
        Assert.False(Installation.TryWorkshopId(@"E:\Steam\steamapps\workshop\content\42\3861553814", out _));
        Assert.False(Installation.TryWorkshopId(@"E:\Steam\steamapps\common\Dead Cells\SeamlessCoop", out _));
        Assert.False(Installation.TryWorkshopId(@"E:\Steam\steamapps\workshop\content\588650\0", out _));
    }

    [Fact]
    public void PartialOrStaleWorkshopContentCannotLaunch()
    {
        const EItemState ready = EItemState.k_EItemStateInstalled | EItemState.k_EItemStateSubscribed;
        Assert.True(Installation.Ready(ready));
        Assert.False(Installation.Ready(EItemState.k_EItemStateSubscribed));
        Assert.False(Installation.Ready(ready | EItemState.k_EItemStateDownloading));
        Assert.False(Installation.Ready(ready | EItemState.k_EItemStateDownloadPending));
        Assert.False(Installation.Ready(ready | EItemState.k_EItemStateNeedsUpdate));
    }

    [Fact]
    public void DifferentLibrariesShareSavePathButLoadOnlyOnePackage()
    {
        var game = Path.GetFullPath(@"E:\Steam\steamapps\common\Dead Cells");
        var manual = Installation.Locate(Path.Combine(game, "SeamlessCoop"));
        var workshop = new Installation(@"D:\Steam\steamapps\workshop\content\588650\3861553814", game, @"C:\Local\Workshop", true);
        foreach (var source in new[] { manual, workshop })
        {
            var proc = new ProcessStartInfo();
            proc.Environment["DCCM_EXTRA_MODS_PATHS"] = "old";
            source.Configure(proc);
            Assert.Equal(game, proc.WorkingDirectory);
            Assert.Equal(Path.Combine(game, "save"), proc.Environment["DCCM_OverridePath_SAVE_ROOT"]);
            Assert.Equal(Path.Combine(source.Package, "mods"), proc.Environment["DCCM_OverridePath_CORE_MODS"]);
            Assert.False(proc.Environment.ContainsKey("DCCM_EXTRA_MODS_PATHS"));
        }
        Assert.Equal(Path.Combine(manual.Package, "logs"), manual.Logs);
        Assert.Equal(Path.Combine(workshop.State, "config"), workshop.Config);
        Assert.NotEqual(workshop.Package, workshop.State);
    }
}

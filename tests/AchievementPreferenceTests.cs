using System.Text;
using System.Text.Json;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class AchievementPreferenceTests
{
    [Fact]
    public void DefaultOnAndLocalToEachInstallation()
    {
        var root = Directory.CreateTempSubdirectory("coop-preference-");
        try
        {
            var host = Path.Combine(root.FullName, "host", "SteamAchievements.json");
            var guest = Path.Combine(root.FullName, "guest", "SteamAchievements.json");
            Assert.True(AchievementPreference.Load(host));
            AchievementPreference.Save(host, false);
            Assert.False(AchievementPreference.Load(host));
            Assert.True(AchievementPreference.Load(guest));
            AchievementPreference.Save(host, true);
            Assert.True(AchievementPreference.Load(host));
            Assert.Empty(root.GetFiles("*.tmp", SearchOption.AllDirectories));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void BrokenPreferenceIsNotSilentlyReplacedWithEnabled()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{", Encoding.UTF8);
            Assert.ThrowsAny<JsonException>(() => AchievementPreference.Load(path));
            Assert.Equal("{", File.ReadAllText(path, Encoding.UTF8));
            AchievementPreference.Save(path, false);
            Assert.False(AchievementPreference.Load(path));
        }
        finally { File.Delete(path); }
    }
}

using System.Text;
using System.Text.Json;

namespace SeamlessCoop;

internal static class AchievementPreference
{
    // Local to this installation. Each full package supplies a fresh enabled setting.
    internal static bool Load(string path)
    {
        if (!File.Exists(path))
        {
            Save(path, true);
            return true;
        }

        using var settings = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        return settings.RootElement.GetProperty("enabled").GetBoolean();
    }

    internal static void Save(string path, bool enabled)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new { enabled }), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}

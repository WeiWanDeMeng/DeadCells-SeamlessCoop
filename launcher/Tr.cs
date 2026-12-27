using System.Runtime.InteropServices;

/// <summary>Launcher text follows the Windows display language, the game is not running yet.</summary>
internal static class Tr
{
    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    internal static string Of(string zh, string en, string ru) => Pick(GetUserDefaultUILanguage(), zh, en, ru);

    internal static string Pick(ushort langId, string zh, string en, string ru) => (langId & 0x3FF) switch
    {
        0x04 => zh,
        0x19 => ru,
        _ => en
    };
}

using dc;

namespace SeamlessCoop;

/// <summary>Picks interface text for the language the game runs in. Everything but Chinese and Russian gets English.</summary>
internal static class Tr
{
    // The game font for a language only covers that language, so never mix them.
    internal static string Of(string zh, string en, string ru)
    {
        string? lang = null;
        try { lang = Lang.Class.LANG?.ToString(); } catch { }
        return Pick(lang, zh, en, ru);
    }

    internal static string Pick(string? lang, string zh, string en, string ru) =>
        lang == null ? en :
        lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? zh :
        lang.StartsWith("ru", StringComparison.OrdinalIgnoreCase) ? ru : en;
}

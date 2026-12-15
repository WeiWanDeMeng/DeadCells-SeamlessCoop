using SeamlessCoop.Core.Abstractions;
using SeamlessCoop.Core.Constants;

namespace SeamlessCoop.Core.Services;

/// <summary>
/// Provides cached display scaling based on window display mode.
/// </summary>
public sealed class DisplayScaleProvider : IDisplayScaleProvider
{
    private int _cachedDisplayMode = int.MinValue;
    private int _cachedFullScreenMode = int.MinValue;
    private (double Nickname, double Plate) _scales = ResolveScales(0, 0);

    public double GetNicknameScale() => Current().Nickname;
    internal double GetPartyPlateScale() => Current().Plate;

    private (double Nickname, double Plate) Current()
    {
        try
        {
            var win = dc.hxd.Window.Class.getInstance();
            if (win == null) return _scales;
            var displayMode = win.window?.displayMode ?? int.MinValue;
            var mode = win.fullScreenMode;
            if (_cachedDisplayMode != displayMode || _cachedFullScreenMode != mode)
            {
                _cachedDisplayMode = displayMode;
                _cachedFullScreenMode = mode;
                _scales = ResolveScales(displayMode, mode);
            }
        }
        catch { /* Preserve the last usable mode during a window reset. */ }
        return _scales;
    }

    public void InvalidateCache()
    {
        _cachedDisplayMode = int.MinValue;
        _cachedFullScreenMode = int.MinValue;
    }

    internal static (double Nickname, double Plate) ResolveScales(int displayMode, int fullScreenMode)
    {
        // SDL reports the live mode. The option kept by Heaps may be the previous mode.
        var mode = displayMode is GameConstants.WindowedDisplayMode or GameConstants.FullscreenDisplayMode
            or GameConstants.BorderlessDisplayMode ? displayMode : fullScreenMode;
        return mode switch
        {
            GameConstants.FullscreenDisplayMode or GameConstants.BorderlessDisplayMode
                => (GameConstants.NicknameScaleFullscreen, GameConstants.PartyPlateScaleFullscreen),
            _ => (GameConstants.NicknameScaleWindowed, GameConstants.PartyPlateScale)
        };
    }
}

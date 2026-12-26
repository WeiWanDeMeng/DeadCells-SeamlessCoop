using System.Runtime.InteropServices;
using Serilog;

namespace SeamlessCoop;

// SDL can still deliver keys to the foreground game when Windows has no
// keyboard target. Windows then also emits WM_SYSCHAR for ordinary letters.
internal static class GameKeyboard
{
    private static nint _pendingWindow;
    private static long _checkAfter;
    private static bool _disabled = !OperatingSystem.IsWindows();

    // Called from the game window's owning thread. Never activate a window or
    // redirect input from an existing focus target (including child windows).
    internal static void Tick()
    {
        if (_disabled) return;
        var active = GetFocus() == 0 ? GetActiveWindow() : 0;
        if (active == 0 || active != GetForegroundWindow())
        {
            _pendingWindow = 0;
            return;
        }

        // Ignore transient gaps while activating, switching or resizing.
        long now = Environment.TickCount64;
        if (_pendingWindow != active)
        {
            _pendingWindow = active;
            _checkAfter = now + 50;
            return;
        }
        if (now < _checkAfter) return;
        _checkAfter = now + 500;

        try
        {
            var window = SDL_GetKeyboardFocus();
            if (window == 0 || window != dc.hxd.Window.Class.getInstance()?.window?.win ||
                SDL_GetPointerProperty(SDL_GetWindowProperties(window), "SDL.window.win32.hwnd", 0) != active)
                return;

            var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            if (!GetGUIThreadInfo(0, ref gui) || gui.Active != active || gui.Focus != 0 ||
                gui.Capture != 0 || (gui.Flags & MenuOrMove) != 0 ||
                IsIconic(active) || !IsWindowEnabled(active) || !IsWindowVisible(active) ||
                GetFocus() != 0 || GetForegroundWindow() != active) return;

            SetFocus(active);
            if (GetFocus() == active)
                Log.Information("[Seamless] Restored missing keyboard focus in the foreground game window");
        }
        catch (Exception ex)
        {
            _disabled = true;
            Log.Warning(ex, "[Seamless] Game keyboard focus recovery unavailable");
        }
    }

    private const uint MenuOrMove = 0x02 | 0x04 | 0x08 | 0x10;
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("SDL3")] private static extern nint SDL_GetKeyboardFocus();
    [DllImport("SDL3")] private static extern uint SDL_GetWindowProperties(nint window);
    [DllImport("SDL3")] private static extern nint SDL_GetPointerProperty(uint props, string key, nint fallback);
}

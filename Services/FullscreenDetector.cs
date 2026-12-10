using System.Runtime.InteropServices;
using System.Text;

namespace OpenCodeWidget.Services;

public static class FullscreenDetector
{
    private const int MonitorDefaultToNearest = 2;
    private const int Tolerance = 4;
    private const int DwmwaCloaked = 14;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080;

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "TaskListThumbnailWnd",
        "DV2ControlHost",
    };

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    /// <summary>
    /// True when any visible fullscreen window (video, game, presentation) covers
    /// the monitor our window is on. The window does not have to be foreground:
    /// a fullscreen video keeps playing while the user works in another app.
    /// </summary>
    public static bool IsFullscreenOnSameMonitor(IntPtr ourWindow)
    {
        if (ourWindow == IntPtr.Zero)
            return false;

        return IsFullscreenOnMonitor(MonitorFromWindow(ourWindow, MonitorDefaultToNearest));
    }

    /// <summary>True when a fullscreen window covers the given monitor.</summary>
    public static bool IsFullscreenOnMonitor(IntPtr monitorHandle)
    {
        if (monitorHandle == IntPtr.Zero)
            return false;

        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitorHandle, ref monitorInfo))
            return false;

        var monitor = monitorInfo.rcMonitor;
        var ourProcessId = (uint)Environment.ProcessId;
        var fullscreen = false;

        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || IsIconic(window) || IsCloaked(window))
                return true;

            GetWindowThreadProcessId(window, out var processId);
            if (processId == ourProcessId)
                return true;

            // Skip transparent tool overlays (NVIDIA, Steam, recording widgets):
            // they cover the screen but are not content worth hiding for.
            var exStyle = GetWindowLongPtr(window, GwlExStyle).ToInt64();
            if ((exStyle & WsExToolWindow) != 0)
                return true;

            var className = new StringBuilder(256);
            if (GetClassName(window, className, className.Capacity) > 0 &&
                ShellClasses.Contains(className.ToString()))
            {
                return true;
            }

            if (MonitorFromWindow(window, MonitorDefaultToNearest) != monitorHandle)
                return true;

            if (!GetWindowRect(window, out var windowRect))
                return true;

            if (windowRect.Left <= monitor.Left + Tolerance &&
                windowRect.Top <= monitor.Top + Tolerance &&
                windowRect.Right >= monitor.Right - Tolerance &&
                windowRect.Bottom >= monitor.Bottom - Tolerance)
            {
                fullscreen = true;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return fullscreen;
    }

    private static bool IsCloaked(IntPtr window)
    {
        try
        {
            return DwmGetWindowAttribute(window, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 &&
                   cloaked != 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }
}

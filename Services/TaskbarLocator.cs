using System.Runtime.InteropServices;
using System.Text;

namespace OpenCodeWidget.Services;

public sealed record TaskbarInfo(
    IntPtr Handle,
    int Left,
    int Top,
    int Width,
    int Height,
    double Scale,
    bool Primary,
    bool Native);

public sealed record MonitorInfo(
    IntPtr Handle,
    int Left,
    int Top,
    int Width,
    int Height,
    double Scale,
    bool Primary);

public static class TaskbarLocator
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr parent,
        IntPtr childAfter,
        string? className,
        string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessage(string lpString);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    public const uint GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, MonitorEnumProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    private const int GwlpHwndParent = -8;
    private const int MonitorDefaultToNearest = 2;
    private const int MonitorDefaultToPrimary = 1;
    private const uint MonitorInfoPrimary = 0x1;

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

    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    public static double GetScale(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return 1.0;

        var dpi = GetDpiForWindow(window);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var monitors = new List<MonitorInfo>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMonitor, ref info))
            {
                monitors.Add(new MonitorInfo(
                    hMonitor,
                    info.rcMonitor.Left,
                    info.rcMonitor.Top,
                    info.rcMonitor.Right - info.rcMonitor.Left,
                    info.rcMonitor.Bottom - info.rcMonitor.Top,
                    GetMonitorScale(hMonitor),
                    (info.dwFlags & MonitorInfoPrimary) != 0));
            }

            return true;
        }, IntPtr.Zero);

        return monitors
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.Left)
            .ThenBy(m => m.Top)
            .ToList();
    }

    public static MonitorInfo? GetMonitor(int monitorIndex)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
            return null;

        return monitors[Math.Clamp(monitorIndex, 0, monitors.Count - 1)];
    }

    /// <summary>
    /// Returns the taskbar of the selected monitor in physical pixels.
    /// Panels are ordered primary first, then left-to-right.
    /// Native Windows taskbars and DisplayFusion taskbars are supported.
    /// </summary>
    public static TaskbarInfo? GetTaskbar(int monitorIndex)
    {
        var monitor = GetMonitor(monitorIndex);
        if (monitor is null)
            return null;

        var handle = IntPtr.Zero;
        var native = true;

        if (monitor.Primary)
        {
            handle = FindWindow("Shell_TrayWnd", null);
        }
        else
        {
            handle = FindSecondaryTaskbar(monitor.Handle);
            if (handle == IntPtr.Zero)
            {
                handle = FindDisplayFusionTaskbar(monitor.Handle);
                native = false;
            }
        }

        if (handle == IntPtr.Zero || !IsWindowVisible(handle) || !GetWindowRect(handle, out var rect))
            return null;

        if (MonitorFromWindow(handle, MonitorDefaultToPrimary) != monitor.Handle &&
            FindSecondaryTaskbar(monitor.Handle) != handle)
        {
            return null;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0 || height >= width)
            return null;

        return new TaskbarInfo(
            handle,
            rect.Left,
            rect.Top,
            width,
            height,
            GetScale(handle),
            monitor.Primary,
            native);
    }

    /// <summary>Left edge of the notification area of the given taskbar, in physical pixels.</summary>
    public static double? GetTrayLeft(IntPtr taskbarHandle)
    {
        var className = GetClassName(taskbarHandle);
        if (className is not null &&
            className.StartsWith("DFTaskbar", StringComparison.Ordinal))
        {
            return GetDisplayFusionTrayLeft(taskbarHandle);
        }

        var tray = FindWindowEx(taskbarHandle, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out var rect))
            return null;

        return rect.Left;
    }

    public static void KeepOnTop(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return;

        SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    public static void MoveWindow(IntPtr window, int x, int y)
    {
        if (window == IntPtr.Zero)
            return;

        SetWindowPos(window, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    public static void SetOwner(IntPtr window, IntPtr owner)
    {
        if (window == IntPtr.Zero)
            return;

        SetWindowLongPtr(window, GwlpHwndParent, owner);
    }

    /// <summary>
    /// Marks the window as a tool window so taskbars (including DisplayFusion)
    /// and Alt+Tab do not treat the widget as a regular application window.
    /// </summary>
    public static void HideFromTaskbar(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return;

        const int gwlExStyle = -20;
        const long wsExToolWindow = 0x00000080;

        var exStyle = GetWindowLongPtr(window, gwlExStyle).ToInt64();
        if ((exStyle & wsExToolWindow) != 0)
            return;

        SetWindowLongPtr(window, gwlExStyle, new IntPtr(exStyle | wsExToolWindow));
    }

    public static void ClampToWorkArea(IntPtr window)
    {
        if (window == IntPtr.Zero || !GetWindowRect(window, out var rect))
            return;

        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            return;

        var work = info.rcWork;
        var dx = 0;
        var dy = 0;

        if (rect.Right > work.Right)
            dx = work.Right - rect.Right;
        if (rect.Left + dx < work.Left)
            dx = work.Left - rect.Left;
        if (rect.Bottom > work.Bottom)
            dy = work.Bottom - rect.Bottom;
        if (rect.Top + dy < work.Top)
            dy = work.Top - rect.Top;

        if (dx == 0 && dy == 0)
            return;

        SetWindowPos(
            window,
            IntPtr.Zero,
            rect.Left + dx,
            rect.Top + dy,
            0,
            0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private static IntPtr FindSecondaryTaskbar(IntPtr monitor)
    {
        var handle = IntPtr.Zero;
        while ((handle = FindWindowEx(IntPtr.Zero, handle, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            if (MonitorFromWindow(handle, MonitorDefaultToNearest) == monitor)
                return handle;
        }

        return IntPtr.Zero;
    }

    private static IntPtr FindDisplayFusionTaskbar(IntPtr monitor)
    {
        var result = IntPtr.Zero;

        EnumWindows((handle, _, _, _) =>
        {
            if (!IsWindowVisible(handle))
                return true;

            var className = GetClassName(handle);
            if (className is null ||
                !className.StartsWith("DFTaskbar", StringComparison.Ordinal) ||
                className.StartsWith("DFTaskbarItem", StringComparison.Ordinal))
            {
                return true;
            }

            if (MonitorFromWindow(handle, MonitorDefaultToNearest) == monitor)
            {
                result = handle;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return result;
    }

    private static double? GetDisplayFusionTrayLeft(IntPtr taskbar)
    {
        if (!GetWindowRect(taskbar, out var bar))
            return null;

        double? left = null;

        EnumChildWindows(taskbar, (child, _, _, _) =>
        {
            if (!IsWindowVisible(child) || !GetWindowRect(child, out var rect))
                return true;

            var className = GetClassName(child);
            if (className is null ||
                (!className.StartsWith("DFTaskbarItem:Tray", StringComparison.Ordinal) &&
                 !className.StartsWith("DFTaskbarItem:NetworkVolumePower", StringComparison.Ordinal) &&
                 !className.StartsWith("DFTaskbarItem:Microphone", StringComparison.Ordinal)))
            {
                return true;
            }

            // Skip placeholders that DisplayFusion parks off-screen.
            if (rect.Left < bar.Left || rect.Right > bar.Right ||
                rect.Top < bar.Top || rect.Bottom > bar.Bottom)
            {
                return true;
            }

            if (left is null || rect.Left < left.Value)
                left = rect.Left;

            return true;
        }, IntPtr.Zero);

        return left;
    }

    private static string? GetClassName(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return null;

        var buffer = new StringBuilder(256);
        var length = GetClassName(window, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : null;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(MonitorEnumProc lpEnumFunc, IntPtr lParam);

    private static double GetMonitorScale(IntPtr monitor)
    {
        try
        {
            if (GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                return dpiX / 96.0;
        }
        catch (DllNotFoundException)
        {
            // Windows 8 and older: fall back to 100%.
        }
        catch (EntryPointNotFoundException)
        {
            // Same as above.
        }

        return 1.0;
    }
}

using System.Runtime.InteropServices;
using System.Text;
using Mechrevo.Hardware.Core;
using Microsoft.Win32;

namespace Mechrevo.TrayOsd;

internal sealed record TaskbarEnvironmentSnapshot(
    bool TaskbarAvailable,
    bool TaskbarCollapsedOrHidden,
    bool IsFullscreenActive,
    bool IsLightTaskbar,
    float DpiScale,
    IntPtr ShellTrayHwnd,
    ScreenRect MonitorRect,
    ScreenRect TaskbarRect,
    ScreenRect TrayNotifyRect,
    IReadOnlyList<ScreenRect> NeighborObstacles);

/// <summary>
/// Zero-injection Win32 taskbar geometry, sibling pinned-icon obstacle detection,
/// fullscreen suppression, DPI, and Dark/Light taskbar theme probe (ADR-0008).
/// </summary>
internal static class TaskbarProbeHelper
{
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private static readonly HashSet<string> IgnoredShellChildClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TrayNotifyWnd",
        "ReBarWindow32",
        "MSTaskSwWClass",
        "MSTaskListWClass",
        "Start",
        "TrayButton",
        "TrayShowDesktopButtonWClass",
        "InputIndicatorButton",
        "TrayClockWClass",
        "ClockButton",
        "SysPager",
        "ToolbarWindow32",
        "Button",
        "DesktopWindowXamlSource",
        "Windows.UI.Input.InputSite.WindowClass",
        "Windows.UI.Core.CoreWindow",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "WorkerW",
        "Progman"
    };

    private static readonly HashSet<string> IgnoredTopLevelClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Windows.UI.Core.CoreWindow",
        "ApplicationFrameWindow",
        "Xaml_WindowedPopupClass",
        "tooltips_class32",
        "#32768"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public ScreenRect ToScreenRect() => new(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public static TaskbarEnvironmentSnapshot Probe(params IntPtr[] excludedHwnds)
    {
        bool isLight = IsWindowsTaskbarLightTheme();
        IntPtr trayHwnd = FindWindowW("Shell_TrayWnd", null);
        if (trayHwnd == IntPtr.Zero || !GetWindowRect(trayHwnd, out var trayRectRaw))
        {
            var fallbackScreen = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            var mon = new ScreenRect(fallbackScreen.Left, fallbackScreen.Top, fallbackScreen.Right, fallbackScreen.Bottom);
            return new TaskbarEnvironmentSnapshot(
                false, true, false, isLight, 1.0f, IntPtr.Zero, mon, default, default, Array.Empty<ScreenRect>());
        }

        var taskbarRect = trayRectRaw.ToScreenRect();
        uint dpi = GetDpiForWindow(trayHwnd);
        float scale = dpi >= 96 ? dpi / 96f : 1.0f;

        ScreenRect monitorRect = GetMonitorRectForWindow(trayHwnd);
        bool collapsed = !IsWindowVisible(trayHwnd) ||
                         taskbarRect.Width < 200 ||
                         taskbarRect.Height < 20 ||
                         taskbarRect.Top >= monitorRect.Bottom - 6 ||
                         taskbarRect.Bottom <= monitorRect.Top + 6;

        // Locate TrayNotifyWnd (starts at Windows '^' overflow chevron + system tray cluster)
        ScreenRect trayNotifyRect = default;
        IntPtr notifyHwnd = FindWindowExW(trayHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        if (notifyHwnd != IntPtr.Zero && GetWindowRect(notifyHwnd, out var notifyRaw))
        {
            trayNotifyRect = notifyRaw.ToScreenRect();

            // On some Win11/Win10 builds, check if the overflow '^' button extends slightly further left
            IntPtr chevronBtn = FindWindowExW(notifyHwnd, IntPtr.Zero, "Button", null);
            if (chevronBtn != IntPtr.Zero && IsWindowVisible(chevronBtn) && GetWindowRect(chevronBtn, out var btnRaw))
            {
                var btnRect = btnRaw.ToScreenRect();
                if (!btnRect.IsEmpty && btnRect.Left > taskbarRect.Left && btnRect.Left < trayNotifyRect.Left)
                    trayNotifyRect = new ScreenRect(btnRect.Left, trayNotifyRect.Top, trayNotifyRect.Right, trayNotifyRect.Bottom);
            }
        }

        bool isFullscreen = IsFullscreenForegroundActive(trayHwnd, monitorRect);
        var obstacles = collapsed
            ? Array.Empty<ScreenRect>()
            : CollectTaskbarObstacles(trayHwnd, notifyHwnd, taskbarRect, trayNotifyRect, excludedHwnds);

        return new TaskbarEnvironmentSnapshot(
            TaskbarAvailable: true,
            TaskbarCollapsedOrHidden: collapsed,
            IsFullscreenActive: isFullscreen,
            IsLightTaskbar: isLight,
            DpiScale: scale,
            ShellTrayHwnd: trayHwnd,
            MonitorRect: monitorRect,
            TaskbarRect: taskbarRect,
            TrayNotifyRect: trayNotifyRect,
            NeighborObstacles: obstacles);
    }

    public static bool IsWindowsTaskbarLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("SystemUsesLightTheme") is int sysLight)
                return sysLight != 0;
        }
        catch { }
        return false;
    }

    private static ScreenRect GetMonitorRectForWindow(IntPtr hwnd)
    {
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero) hMon = MonitorFromWindow(IntPtr.Zero, MONITOR_DEFAULTTOPRIMARY);
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfoW(hMon, ref mi))
                return mi.rcMonitor.ToScreenRect();
        }
        catch { }
        var b = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        return new ScreenRect(b.Left, b.Top, b.Right, b.Bottom);
    }

    private static bool IsFullscreenForegroundActive(IntPtr shellTrayHwnd, ScreenRect primaryMonitor)
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                // 2 = QUNS_BUSY (fullscreen), 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 4 = QUNS_PRESENTATION_MODE
                if (state is 2 or 3 or 4)
                    return true;
            }

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == shellTrayHwnd)
                return false;

            string cls = GetWindowClassName(fg);
            if (cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
                return false;

            if (GetWindowRect(fg, out var r))
            {
                var fgRect = r.ToScreenRect();
                bool coversMonitor =
                    fgRect.Left <= primaryMonitor.Left + 2 &&
                    fgRect.Top <= primaryMonitor.Top + 2 &&
                    fgRect.Right >= primaryMonitor.Right - 2 &&
                    fgRect.Bottom >= primaryMonitor.Bottom - 2;
                if (coversMonitor)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static IReadOnlyList<ScreenRect> CollectTaskbarObstacles(
        IntPtr shellTrayHwnd,
        IntPtr trayNotifyHwnd,
        ScreenRect taskbarRect,
        ScreenRect trayNotifyRect,
        IntPtr[] excludedHwnds)
    {
        var excluded = new HashSet<IntPtr>(excludedHwnds) { shellTrayHwnd, trayNotifyHwnd };
        var results = new List<ScreenRect>();
        int notifyLeft = !trayNotifyRect.IsEmpty ? trayNotifyRect.Left : taskbarRect.Right - 180;
        int rightHalfMinX = taskbarRect.Left + (int)(taskbarRect.Width * 0.48);

        // 1. Third-party child toolbars / DeskBands embedded inside Shell_TrayWnd or ReBarWindow32
        //    (e.g., TrafficMonitor taskbar bar, NetSpeedMonitor, Everything Toolbar, etc.)
        EnumChildWindows(shellTrayHwnd, (hChild, _) =>
        {
            if (excluded.Contains(hChild) || !IsWindowVisible(hChild))
                return true;

            string cls = GetWindowClassName(hChild);
            if (IgnoredShellChildClasses.Contains(cls))
                return true;

            if (GetWindowRect(hChild, out var r))
            {
                var rect = r.ToScreenRect();
                if (IsQualifyingObstacleRect(rect, taskbarRect, notifyLeft, rightHalfMinX))
                    results.Add(rect);
            }
            return true;
        }, IntPtr.Zero);

        // 2. Third-party top-level overlay windows pinned onto the right area of the taskbar
        //    (e.g., TrafficMonitor Win11 overlay mode, system monitors, pinned battery widgets)
        EnumWindows((hWin, _) =>
        {
            if (excluded.Contains(hWin) || !IsWindowVisible(hWin) || IsIconic(hWin))
                return true;

            string cls = GetWindowClassName(hWin);
            if (IgnoredTopLevelClasses.Contains(cls))
                return true;

            if (IsWindowCloaked(hWin))
                return true;

            if (GetWindowRect(hWin, out var r))
            {
                var rect = r.ToScreenRect();
                if (IsQualifyingObstacleRect(rect, taskbarRect, notifyLeft, rightHalfMinX))
                    results.Add(rect);
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    private static bool IsQualifyingObstacleRect(ScreenRect rect, ScreenRect taskbarRect, int notifyLeft, int rightHalfMinX)
    {
        if (rect.IsEmpty) return false;
        int maxW = Math.Max(420, (int)(taskbarRect.Width * 0.30));
        return rect.Width >= 14 &&
               rect.Width <= maxW &&
               rect.Height >= 14 &&
               rect.Height <= taskbarRect.Height + 20 &&
               rect.OverlapsVerticalBand(taskbarRect.Top, taskbarRect.Bottom, tolerancePx: 8) &&
               rect.Right <= notifyLeft + 24 &&
               rect.Left >= rightHalfMinX;
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch { return false; }
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }
}

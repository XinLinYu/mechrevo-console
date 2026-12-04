using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Mechrevo.Console.Services;
using Mechrevo.Console.ViewModels;
using Mechrevo.Console.Views;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace Mechrevo.Console;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    private readonly Dictionary<string, UserControl> _pageCache = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _toastHideTimer;
    private readonly List<string> _navOrder = new() { "overview", "general", "performance", "bindings", "lighting", "battery", "display", "bluetooth", "device" };
    private readonly UISettings _uiSettings = new();
    private List<CommandPaletteItem> _allCommands = new();

    private IntPtr _hwnd;
    private AppWindow _appWindow = null!;
    private bool _railCollapsed;
    private bool _isCustomMaximized;
    private RectInt32 _restoreBounds;
    private RectInt32 _preMinimizeBounds;
    private CancellationTokenSource? _windowBoundsAnimCts;
    private bool _isMinimizedTransitionActive;
    private bool _isMinimizedHidden;
    private bool _isClosingTransitionActive;
    private bool _hasPlayedStartupEnter;
    private int _badgeAmbientMode; // 0=none, 1=downloading, 2=ready
    private bool _allowRealClose;
    private bool _borderStripVerifiedOnActivate;
    private bool _suppressRailAutoStart;
    private bool _driverBannerDismissed;
    private bool _skipOemPromptCli;
    private bool _skipUpdateCheckCli;
    private bool _postUnlockStartupRan;
    private bool _startupHandoffToastShown;
    private bool _diagPrivilegeBusy;
    private PrivilegeElevationRequest? _activePrivilegeRequest;
    private string? _lastTimedOutExitToken;
    private SubclassProc? _subclassProc;
    private MuxDisplayMode _pendingMuxTarget = MuxDisplayMode.DiscreteOnly;

    // Double-click titlebar detection, smooth frameless drag & custom 8-direction resize state
    private long _lastTitleClickTicks;
    private POINT _lastTitleClickPt;
    private bool _isDraggingTitleBar;
    private POINT _dragStartCursor;
    private PointInt32 _dragStartWindowPos;
    private string? _activeResizeEdge;
    private POINT _resizeStartCursor;
    private RectInt32 _resizeStartBounds;

    public MainWindow()
    {
        InitializeComponent();
        ConfigureFramelessWindow();

        ViewModel = new MainViewModel(DispatcherQueue);
        ViewModel.StateRefreshed += OnStateRefreshed;
        ViewModel.TelemetrySampled += OnTelemetrySampled;
        ViewModel.OsdRequested += ShowToast;
        ViewModel.NavigateRequested += key =>
        {
            if (string.Equals(key, "bluetooth:taskbar", StringComparison.OrdinalIgnoreCase))
            {
                NavigateTo("bluetooth", animate: true);
                if (_pageCache.TryGetValue("bluetooth", out var p) && p is BluetoothPage bp)
                    bp.OpenTaskbarSettingsModal();
            }
            else
            {
                NavigateTo(key, animate: true);
            }
        };
        ViewModel.UpdateStateChanged += OnUpdateStateChanged;
        ViewModel.UpdateModalRequested += OpenUpdateModal;
        ViewModel.BluetoothSummaryChanged += OnBluetoothSummaryChanged;
        ViewModel.HardwareLockStateChanged += OnHardwareLockStateChanged;
        ViewModel.ExperimentalModalRequested += OpenUnsupportedModal;
        ViewModel.CopyDiagnosticsRequested += () => _ = RequestCopyDiagnosticsAsync(null);
        ViewModel.PrivilegeElevationRequested += OpenPrivilegeElevationModal;

        _toastHideTimer = DispatcherQueue.CreateTimer();
        _toastHideTimer.Interval = TimeSpan.FromMilliseconds(2200);
        _toastHideTimer.IsRepeating = false;
        _toastHideTimer.Tick += (_, _) => HideToast();

        _appWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) =>
        {
            if (_hwnd != IntPtr.Zero && _subclassProc is not null)
            {
                try { RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId); } catch { }
            }
            _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged;
            // NEVER block the UI STA thread on WMI/COM ManagementEventWatcher.Stop() during process exit!
            _ = Task.Run(() => { try { ViewModel.Dispose(); } catch { } });
            Environment.Exit(0);
        };
        Activated += (_, e) =>
        {
            if (!_borderStripVerifiedOnActivate)
            {
                _borderStripVerifiedOnActivate = true;
                ApplyTrueZeroBorderWin32Styles();
                DispatcherQueue.TryEnqueue(ApplyTrueZeroBorderWin32Styles);
            }
            ViewModel.SetWindowMinimized(e.WindowActivationState == WindowActivationState.Deactivated);
        };

        // Real-time Windows System Theme listener (#9 Follow System)
        _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;

        // Attach signature micro-interactions
        BezierMotionSystem.AttachUnderlineExpand(CommandSearchButton, SearchHoverUnderline);
        BezierMotionSystem.AttachFlatButtonMotion(CollapseRailBtn);
        BezierMotionSystem.AttachFlatButtonMotion(TitleUpgradeBtn, pressScale: 0.90f);
        BezierMotionSystem.AttachFlatButtonMotion(TopUnsupportedPill, pressScale: 0.94f);
        BezierMotionSystem.AttachFlatButtonMotion(TopExperimentalPill, pressScale: 0.94f);
        BezierMotionSystem.AttachWindowCaptionMotion(WinMinBtn, WinMinIco, "min");
        BezierMotionSystem.AttachWindowCaptionMotion(WinMaxBtn, WinMaxIco, "max");
        BezierMotionSystem.AttachWindowCaptionMotion(WinCloseBtn, WinCloseIco, "close");
        BezierMotionSystem.StartBreathingPulse(LiveDotHalo);

        RootShell.Loaded += (_, _) =>
        {
            if (_hasPlayedStartupEnter) return;
            _hasPlayedStartupEnter = true;
            BezierMotionSystem.AnimateWindowContentEnter(RootShell, fromOffsetY: 10f, fromScale: 0.985f);
        };

        ThemeSwitchGrid.SizeChanged += (_, _) => UpdateThemeSwitcherVisuals(animate: false);

        // Default Follow System until config loads
        if (SandboxRuntime.IsPureMock)
            Title = "机械革命控制台 · 纯测试模拟版";
        if (SandboxRuntime.IsWirelessLive)
            Title = "机械革命控制台 · 无线外设实机测试版";
        ApplyThemePreference(ThemePreference.System, animate: false, showToast: false, persist: false);
        NavigateTo(SandboxRuntime.IsWirelessLive ? "bluetooth" : "overview", animate: false);
        _ = InitializeBackendAndConflictCheckAsync();
    }

    #region Win32 Frameless Window, Drag, Snap & 8-Direction Resize

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct STYLESTRUCT { public uint styleOld; public uint styleNew; }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string lpString);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("comctl32.dll", SetLastError = true)] private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);
    [DllImport("comctl32.dll", SetLastError = true)] private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly UIntPtr SubclassId = new(0x4D435256);
    private readonly uint _wmMechrevoNavigatePage = RegisterWindowMessageW(SandboxRuntime.NavigateWindowMessageName);
    private const uint WM_SIZE = 0x0005;
    private const int SIZE_RESTORED = 0;
    private const int SIZE_MINIMIZED = 1;
    private const int SW_RESTORE = 9;
    private const uint WM_STYLECHANGING = 0x007C;
    private const uint WM_NCCALCSIZE = 0x0083;
    private const uint WM_NCPAINT = 0x0085;
    private const uint WM_NCACTIVATE = 0x0086;
    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const int SW_HIDE = 0;
    private const int SW_MINIMIZE = 6;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WS_CAPTION = 0x00C00000u;
    private const uint WS_THICKFRAME = 0x00040000u;
    private const uint WS_BORDER = 0x00800000u;
    private const uint WS_DLGFRAME = 0x00400000u;
    private const uint StripStyleMask = WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME;
    private const uint WS_EX_DLGMODALFRAME = 0x00000001u;
    private const uint WS_EX_WINDOWEDGE = 0x00000100u;
    private const uint WS_EX_CLIENTEDGE = 0x00000200u;
    private const uint StripExStyleMask = WS_EX_DLGMODALFRAME | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private const int DWMWA_NCRENDERING_POLICY = 2;
    private const int DWMNCRP_DISABLED = 1;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private long _lastDisplayChangeTickMs;

    private void ConfigureFramelessWindow()
    {
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        // Remove Windows native titlebar AND native outer border completely (#1).
        // Set IsResizable=false on OverlappedPresenter and subclass WM_NCCALCSIZE/WM_STYLECHANGING
        // so Windows 11 DWM can NEVER re-add WS_DLGFRAME/WS_THICKFRAME or paint an accent-colored outer border.
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = true;
        _appWindow.SetPresenter(presenter);

        // Install Win32 subclass BEFORE Show/Activate so non-client frame stays strictly 0px forever
        _subclassProc = FramelessWndProc;
        SetWindowSubclass(_hwnd, _subclassProc, SubclassId, IntPtr.Zero);

        ApplyTrueZeroBorderWin32Styles();

        // Apply unified Hexagon-M icon to window & taskbar (#5)
        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath))
        {
            try { _appWindow.SetIcon(icoPath); } catch { }
        }

        // Size & center cleanly inside monitor work area
        var area = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        uint dpi = GetDpiForWindow(_hwnd);
        double scale = dpi >= 96 ? dpi / 96.0 : 1.0;

        int targetW = Math.Min((int)(area.WorkArea.Width * 0.94), (int)Math.Round(1360 * scale));
        int targetH = Math.Min((int)(area.WorkArea.Height * 0.94), (int)Math.Round(840 * scale));
        int x = area.WorkArea.X + (area.WorkArea.Width - targetW) / 2;
        int y = area.WorkArea.Y + (area.WorkArea.Height - targetH) / 2;
        _restoreBounds = new RectInt32(Math.Max(area.WorkArea.X, x), Math.Max(area.WorkArea.Y, y), targetW, targetH);
        _appWindow.MoveAndResize(_restoreBounds);
        ApplyTrueZeroBorderWin32Styles();

        ConfigureResizeCursors();
    }

    private IntPtr FramelessWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (_wmMechrevoNavigatePage != 0 && uMsg == _wmMechrevoNavigatePage)
        {
            int targetCode = unchecked((int)wParam.ToInt64());
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hwnd != IntPtr.Zero)
                {
                    ShowWindow(_hwnd, SW_RESTORE);
                    SetForegroundWindow(_hwnd);
                }
                if (targetCode == 1 && !ViewModel.IsHardwareLocked)
                    NavigateTo("bluetooth", animate: true);
            });
            return IntPtr.Zero;
        }

        switch (uMsg)
        {
            case WM_SIZE:
                int sizeType = unchecked((int)wParam.ToInt64());
                if (sizeType == SIZE_MINIMIZED)
                {
                    _isMinimizedHidden = true;
                }
                else if (sizeType == SIZE_RESTORED && _isMinimizedHidden)
                {
                    _isMinimizedHidden = false;
                    var targetRestore = _preMinimizeBounds;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        BezierMotionSystem.ResetWindowContentTransform(RootShell);
                        BezierMotionSystem.AnimateWindowContentEnter(RootShell, fromOffsetY: 16f, fromScale: 0.968f);
                        if (targetRestore.Width > 0 && targetRestore.Height > 0)
                        {
                            var cur = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
                            _ = AnimateWindowBoundsAsync(cur, targetRestore, MotionTier.T2ExpressiveEnter, 190);
                        }
                    });
                }
                break;

            case WM_DISPLAYCHANGE:
                NotifyDisplayTopologyChangedDebounced();
                break;

            case WM_DEVICECHANGE:
                if (unchecked((int)wParam.ToInt64()) == DBT_DEVNODES_CHANGED)
                    NotifyDisplayTopologyChangedDebounced();
                break;

            case WM_NCCALCSIZE:
                // Returning 0 makes the client area fill 100% of WindowRect (Top=0, Left=0, Right=0, Bottom=0)
                return IntPtr.Zero;

            case WM_NCPAINT:
                return IntPtr.Zero;

            case WM_NCACTIVATE:
                // Keep activation state updated without letting Win32/DWM repaint any native border
                return new IntPtr(1);

            case WM_STYLECHANGING:
                if (lParam != IntPtr.Zero)
                {
                    int idx = unchecked((int)wParam.ToInt64());
                    if (idx == GWL_STYLE)
                    {
                        var ss = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
                        ss.styleNew &= ~StripStyleMask;
                        Marshal.StructureToPtr(ss, lParam, false);
                    }
                    else if (idx == GWL_EXSTYLE)
                    {
                        var ss = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
                        ss.styleNew &= ~StripExStyleMask;
                        Marshal.StructureToPtr(ss, lParam, false);
                    }
                }
                break;
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void NotifyDisplayTopologyChangedDebounced()
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Exchange(ref _lastDisplayChangeTickMs, now);
        if (now - prev < 500) return;
        ViewModel.NotifyDisplayTopologyChanged();
    }

    private void ApplyTrueZeroBorderWin32Styles()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            uint style = unchecked((uint)GetWindowLongPtr(_hwnd, GWL_STYLE).ToInt64());
            uint cleanStyle = style & ~StripStyleMask;
            if (cleanStyle != style)
                SetWindowLongPtr(_hwnd, GWL_STYLE, new IntPtr(unchecked((int)cleanStyle)));

            uint exStyle = unchecked((uint)GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64());
            uint cleanExStyle = exStyle & ~StripExStyleMask;
            if (cleanExStyle != exStyle)
                SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(unchecked((int)cleanExStyle)));

            // Disable DWM non-client rendering, rounded corners, AND accent border color completely
            int ncPolicy = DWMNCRP_DISABLED;
            DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref ncPolicy, sizeof(int));

            int cornerPref = DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

            int noBorderColor = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref noBorderColor, sizeof(int));

            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch { }
    }

    private void ConfigureResizeCursors()
    {
        static void SetCursor(UIElement el, InputSystemCursorShape shape)
        {
            var prop = typeof(UIElement).GetProperty("ProtectedCursor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop?.SetValue(el, InputSystemCursor.Create(shape));
        }
        try
        {
            SetCursor(GripTop, InputSystemCursorShape.SizeNorthSouth);
            SetCursor(GripBottom, InputSystemCursorShape.SizeNorthSouth);
            SetCursor(GripLeft, InputSystemCursorShape.SizeWestEast);
            SetCursor(GripRight, InputSystemCursorShape.SizeWestEast);
            SetCursor(GripTL, InputSystemCursorShape.SizeNorthwestSoutheast);
            SetCursor(GripBR, InputSystemCursorShape.SizeNorthwestSoutheast);
            SetCursor(GripTR, InputSystemCursorShape.SizeNortheastSouthwest);
            SetCursor(GripBL, InputSystemCursorShape.SizeNortheastSouthwest);
        }
        catch { }
    }

    private void TitleBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(CustomTitleBar).Properties;
        if (!props.IsLeftButtonPressed) return;

        // Ignore if click came from an interactive button inside titlebar
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;

        GetCursorPos(out var curPt);
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastTitleClickTicks <= GetDoubleClickTime() &&
            Math.Abs(curPt.X - _lastTitleClickPt.X) <= 6 &&
            Math.Abs(curPt.Y - _lastTitleClickPt.Y) <= 6)
        {
            _lastTitleClickTicks = 0;
            ToggleMaximizeRestore();
            e.Handled = true;
            return;
        }
        _lastTitleClickTicks = nowMs;
        _lastTitleClickPt = curPt;

        // If dragging while maximized, smoothly restore under cursor before moving
        CancelWindowBoundsAnimation();
        if (_isCustomMaximized)
        {
            double fracX = Math.Clamp((curPt.X - _appWindow.Position.X) / (double)Math.Max(1, _appWindow.Size.Width), 0.15, 0.85);
            int newX = curPt.X - (int)(_restoreBounds.Width * fracX);
            int newY = curPt.Y - 22;
            _isCustomMaximized = false;
            ApplyMaximizedChromeVisuals(false);
            _appWindow.MoveAndResize(new RectInt32(newX, newY, _restoreBounds.Width, _restoreBounds.Height));
        }

        // Pure client-side pointer-captured drag (zero Win32 NC frame flash, silky 240Hz tracking)
        if (CustomTitleBar.CapturePointer(e.Pointer))
        {
            _isDraggingTitleBar = true;
            _dragStartCursor = curPt;
            _dragStartWindowPos = _appWindow.Position;
            e.Handled = true;
        }
    }

    private void TitleBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTitleBar) return;
        if (!e.GetCurrentPoint(CustomTitleBar).Properties.IsLeftButtonPressed)
        {
            _isDraggingTitleBar = false;
            CustomTitleBar.ReleasePointerCapture(e.Pointer);
            return;
        }
        GetCursorPos(out var curPt);
        int nextX = _dragStartWindowPos.X + (curPt.X - _dragStartCursor.X);
        int nextY = _dragStartWindowPos.Y + (curPt.Y - _dragStartCursor.Y);
        _appWindow.Move(new PointInt32(nextX, nextY));
        e.Handled = true;
    }

    private void TitleBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTitleBar) return;
        _isDraggingTitleBar = false;
        CustomTitleBar.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void TitleBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingTitleBar = false;
    }

    private static bool IsInsideButton(DependencyObject obj)
    {
        DependencyObject? cur = obj;
        while (cur is not null)
        {
            if (cur is Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void CancelWindowBoundsAnimation()
    {
        if (_windowBoundsAnimCts is not null)
        {
            try { _windowBoundsAnimCts.Cancel(); } catch { }
            _windowBoundsAnimCts.Dispose();
            _windowBoundsAnimCts = null;
        }
    }

    /// <summary>
    /// Drives VSync-locked Win32 window position/size morphing along an exact Cubic-Bezier tier curve
    /// (CompositionTarget.Rendering + Stopwatch), cancelling cleanly if interrupted by user drag or toggle.
    /// </summary>
    private Task<bool> AnimateWindowBoundsAsync(RectInt32 from, RectInt32 to, MotionTier tier, int durationMs)
    {
        CancelWindowBoundsAnimation();

        if (!BezierMotionSystem.AnimationsEnabled || durationMs <= 0 || _hwnd == IntPtr.Zero)
        {
            _appWindow.MoveAndResize(to);
            return Task.FromResult(true);
        }

        var cts = new CancellationTokenSource();
        _windowBoundsAnimCts = cts;
        var token = cts.Token;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        double totalMs = Math.Max(40.0, durationMs * BezierMotionSystem.DurationMultiplier);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        EventHandler<object>? onFrame = null;
        void Detach(bool completed)
        {
            if (onFrame is not null)
            {
                CompositionTarget.Rendering -= onFrame;
                onFrame = null;
            }
            if (ReferenceEquals(_windowBoundsAnimCts, cts))
            {
                _windowBoundsAnimCts = null;
            }
            tcs.TrySetResult(completed);
        }

        token.Register(() => DispatcherQueue.TryEnqueue(() => Detach(false)));

        onFrame = (_, _) =>
        {
            if (token.IsCancellationRequested || _hwnd == IntPtr.Zero)
            {
                Detach(false);
                return;
            }

            double linear = Math.Clamp(sw.Elapsed.TotalMilliseconds / totalMs, 0.0, 1.0);
            double eased = BezierMotionSystem.EvaluateTier(tier, linear);

            int x = (int)Math.Round(from.X + (to.X - from.X) * eased);
            int y = (int)Math.Round(from.Y + (to.Y - from.Y) * eased);
            int w = Math.Max(200, (int)Math.Round(from.Width + (to.Width - from.Width) * eased));
            int h = Math.Max(140, (int)Math.Round(from.Height + (to.Height - from.Height) * eased));

            SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);

            if (linear >= 1.0)
            {
                SetWindowPos(_hwnd, IntPtr.Zero, to.X, to.Y, to.Width, to.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                Detach(true);
            }
        };

        CompositionTarget.Rendering += onFrame;
        return tcs.Task;
    }

    private void ToggleMaximizeRestore()
    {
        var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        var current = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);

        if (!_isCustomMaximized)
        {
            // Preserve valid non-maximized restore bounds even if user double-clicked mid-animation
            if (_windowBoundsAnimCts is null)
                _restoreBounds = current;

            _isCustomMaximized = true;
            ApplyMaximizedChromeVisuals(true);
            BezierMotionSystem.AnimateCaptionGlyphSwap(WinMaxIco);
            _ = AnimateWindowBoundsAsync(current, area.WorkArea, MotionTier.T2ExpressiveEnter, 220);
        }
        else
        {
            _isCustomMaximized = false;
            ApplyMaximizedChromeVisuals(false);
            BezierMotionSystem.AnimateCaptionGlyphSwap(WinMaxIco);
            _ = AnimateWindowBoundsAsync(current, _restoreBounds, MotionTier.T2ExpressiveEnter, 200);
        }
    }

    private void ApplyMaximizedChromeVisuals(bool maximized)
    {
        OuterWindowFrame.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
        ResizeGripsOverlay.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        WinMaxIco.Glyph = maximized ? LucideGlyph.Restore : LucideGlyph.Maximize;
        ToolTipService.SetToolTip(WinMaxBtn, maximized ? "还原窗口" : "最大化");
    }

    private void ResizeGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isCustomMaximized || sender is not Border { Tag: string edge }) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        _activeResizeEdge = edge;
        GetCursorPos(out _resizeStartCursor);
        _resizeStartBounds = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
        ((UIElement)sender).CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ResizeGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activeResizeEdge is null) return;
        GetCursorPos(out var pt);
        int dx = pt.X - _resizeStartCursor.X;
        int dy = pt.Y - _resizeStartCursor.Y;

        uint dpi = GetDpiForWindow(_hwnd);
        double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
        int minW = (int)Math.Round(1024 * scale);
        int minH = (int)Math.Round(660 * scale);

        int x = _resizeStartBounds.X;
        int y = _resizeStartBounds.Y;
        int w = _resizeStartBounds.Width;
        int h = _resizeStartBounds.Height;

        if (_activeResizeEdge.Contains('R')) w = Math.Max(minW, _resizeStartBounds.Width + dx);
        if (_activeResizeEdge.Contains('B')) h = Math.Max(minH, _resizeStartBounds.Height + dy);
        if (_activeResizeEdge.Contains('L'))
        {
            int nextW = Math.Max(minW, _resizeStartBounds.Width - dx);
            x = _resizeStartBounds.X + (_resizeStartBounds.Width - nextW);
            w = nextW;
        }
        if (_activeResizeEdge.Contains('T'))
        {
            int nextH = Math.Max(minH, _resizeStartBounds.Height - dy);
            y = _resizeStartBounds.Y + (_resizeStartBounds.Height - nextH);
            h = nextH;
        }

        _appWindow.MoveAndResize(new RectInt32(x, y, w, h));
        e.Handled = true;
    }

    private void ResizeGrip_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_activeResizeEdge is null) return;
        _activeResizeEdge = null;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void ResizeGrip_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _activeResizeEdge = null;
    }

    private async void WinMinBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isMinimizedTransitionActive || _isClosingTransitionActive) return;
        _isMinimizedTransitionActive = true;
        try
        {
            CancelWindowBoundsAnimation();
            var cur = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
            _preMinimizeBounds = cur;

            if (BezierMotionSystem.AnimationsEnabled && _hwnd != IntPtr.Zero)
            {
                int shrinkW = Math.Max(420, (int)Math.Round(cur.Width * 0.94));
                int shrinkH = Math.Max(280, (int)Math.Round(cur.Height * 0.94));
                var minTarget = new RectInt32(
                    cur.X + (cur.Width - shrinkW) / 2,
                    cur.Y + (cur.Height - shrinkH) / 2 + 40,
                    shrinkW,
                    shrinkH);

                BezierMotionSystem.AnimateWindowContentExit(RootShell, targetScale: 0.955f, targetOffsetX: 0f, targetOffsetY: 20f, durationMs: 155);
                await AnimateWindowBoundsAsync(cur, minTarget, MotionTier.T3CrispExit, 155);
            }

            _isMinimizedHidden = true;
            if (_hwnd != IntPtr.Zero)
                ShowWindow(_hwnd, SW_MINIMIZE);
            else if (_appWindow.Presenter is OverlappedPresenter op)
                op.Minimize();

            BezierMotionSystem.ResetWindowContentTransform(RootShell);
        }
        finally
        {
            _isMinimizedTransitionActive = false;
        }
    }

    private void WinMaxBtn_Click(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void WinCloseBtn_PointerEntered(object sender, PointerRoutedEventArgs e)
        => WinCloseIco.Foreground = new SolidColorBrush(Colors.White);

    private void WinCloseBtn_PointerExited(object sender, PointerRoutedEventArgs e)
        => WinCloseIco.Foreground = ThemeBrushHelper.Get("TextSecondaryBrush", ViewModel.IsLightTheme);

    private void WinCloseBtn_Click(object sender, RoutedEventArgs e) => HandleWindowCloseRequest();

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowRealClose) return;
        args.Cancel = true;
        HandleWindowCloseRequest();
    }

    private void HandleWindowCloseRequest()
    {
        if (ViewModel.IsHardwareLocked || SandboxRuntime.IsPureMock)
        {
            ExecuteExitCompletely();
            return;
        }

        var pref = ViewModel.State.Preferences.CloseBehavior;
        if (pref == CloseWindowBehavior.MinimizeToTray)
        {
            ExecuteMinimizeToTrayDaemon();
            return;
        }
        if (pref == CloseWindowBehavior.ExitCompletely)
        {
            ExecuteExitCompletely();
            return;
        }

        RememberCloseChoiceCheck.IsChecked = false;
        BezierMotionSystem.ShowModal(CloseConfirmBackdrop, CloseConfirmPanel);
    }

    private void CloseConfirmCancel_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(CloseConfirmBackdrop, CloseConfirmPanel);
    }

    private async void CloseToTray_Click(object sender, RoutedEventArgs e)
    {
        CloseChoiceTrayBtn.IsEnabled = false;
        CloseChoiceExitBtn.IsEnabled = false;
        if (RememberCloseChoiceCheck.IsChecked == true)
        {
            try
            {
                var saveTask = ViewModel.PatchPreferencesAsync(new AppPreferencesPatch { CloseBehavior = CloseWindowBehavior.MinimizeToTray });
                await Task.WhenAny(saveTask, Task.Delay(1200));
            }
            catch { }
        }
        ExecuteMinimizeToTrayDaemon();
    }

    private async void CloseExitAll_Click(object sender, RoutedEventArgs e)
    {
        CloseChoiceTrayBtn.IsEnabled = false;
        CloseChoiceExitBtn.IsEnabled = false;
        if (RememberCloseChoiceCheck.IsChecked == true)
        {
            try
            {
                var saveTask = ViewModel.PatchPreferencesAsync(new AppPreferencesPatch { CloseBehavior = CloseWindowBehavior.ExitCompletely });
                await Task.WhenAny(saveTask, Task.Delay(1200));
            }
            catch { }
        }
        ExecuteExitCompletely();
    }

    private async void ExecuteMinimizeToTrayDaemon()
    {
        if (_isClosingTransitionActive) return;
        _isClosingTransitionActive = true;
        await PlayWindowCloseExitAnimationAsync(towardTray: true);
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
        if (SandboxRuntime.IsWirelessLive)
        {
            SandboxRuntime.EnsureWirelessSandboxTrayRunning();
            ShutdownProcessCleanly();
            return;
        }
        if (SandboxRuntime.IsPureMock)
        {
            ShutdownProcessCleanly();
            return;
        }
        OemTakeoverManager.EnsureTrayOsdRunning();
        ShutdownProcessCleanly();
    }

    private async void ExecuteExitCompletely(bool forceExit = false, string? existingToken = null)
    {
        if (_isClosingTransitionActive) return;
        _isClosingTransitionActive = true;

        if (CloseConfirmBackdrop.Visibility == Visibility.Visible)
            BezierMotionSystem.HideModal(CloseConfirmBackdrop, CloseConfirmPanel);

        if (SandboxRuntime.IsWirelessLive)
        {
            await PlayWindowCloseExitAnimationAsync(towardTray: false);
            if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
            await Task.Run(SandboxRuntime.StopWirelessSandboxTray);
            ShutdownProcessCleanly();
            return;
        }
        if (SandboxRuntime.IsPureMock)
        {
            await PlayWindowCloseExitAnimationAsync(towardTray: false);
            if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
            ShutdownProcessCleanly();
            return;
        }

        // ADR-0015 hard gate: confirm OEM handoff BEFORE hiding the window or exiting.
        bool isReadOnlyReverify = !forceExit && !string.IsNullOrWhiteSpace(existingToken);
        ShowToast(new HardwareOsdEvent
        {
            Title = forceExit
                ? "正在强制退出本软件…"
                : isReadOnlyReverify
                    ? "正在重新核验原厂交接结果…"
                    : "正在交接原厂后台服务并退出…",
            Subtitle = forceExit
                ? "跳过原厂恢复，正在停止本软件进程"
                : isReadOnlyReverify
                    ? "仅查询原操作状态，不重复发起交接或唤醒服务"
                    : "先锁定硬件写入并恢复原厂服务，请稍候",
            AccentHex = "#14B8A6"
        });

        var exitRes = await Task.Run(() =>
            OemTakeoverManager.TerminateAllAppProcessesDetailed(
                excludeCurrentProcess: true,
                forceExit: forceExit,
                existingToken: existingToken));

        if (!exitRes.ShouldExitApp)
        {
            _isClosingTransitionActive = false;
            CloseChoiceTrayBtn.IsEnabled = true;
            CloseChoiceExitBtn.IsEnabled = true;
            _lastTimedOutExitToken = exitRes.Readiness == OemHandoffReadiness.TimedOutUncertain
                ? exitRes.OperationToken
                : null;

            ExitHandoffFailTitle.Text = exitRes.Readiness == OemHandoffReadiness.TimedOutUncertain
                ? "退出交接响应超时（状态未确认）"
                : "原厂运行权交接未确认成功";
            ExitHandoffFailBody.Text = exitRes.ReadOnlyLocked
                ? "本次交接未确认成功，且回滚状态未完全核实；本软件已锁定为只读保护以防止双写 EC。您可以重试确认交接结果，或仅强制退出本软件。"
                : "未能确认原厂后台服务恢复运行，已阻止静默退出。您可以重试交接，或仅强制退出本软件（不恢复原厂）。";
            ExitHandoffFailDetail.Text = string.IsNullOrWhiteSpace(exitRes.Message) ? "未知交接失败" : exitRes.Message;
            ExitHandoffRetryText.Text = _lastTimedOutExitToken is not null ? "重新核验交接结果" : "重试交接并退出";
            ExitHandoffRetryBtn.IsEnabled = true;
            ExitHandoffForceBtn.IsEnabled = true;
            ExitHandoffCancelBtn.IsEnabled = true;
            BezierMotionSystem.ShowModal(ExitHandoffFailBackdrop, ExitHandoffFailPanel);
            return;
        }

        if (exitRes.Readiness is OemHandoffReadiness.ServiceRunningNoListener or OemHandoffReadiness.ListenerDetectedUnverified)
        {
            WindowsToastNotifier.ShowNotification("机械革命控制台已彻底退出", exitRes.Message, "complete-exit");
        }

        await PlayWindowCloseExitAnimationAsync(towardTray: false);
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
        ShutdownProcessCleanly();
    }

    private void ExitHandoffCancel_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(ExitHandoffFailBackdrop, ExitHandoffFailPanel);
    }

    private void ExitHandoffRetry_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(ExitHandoffFailBackdrop, ExitHandoffFailPanel);
        ExecuteExitCompletely(forceExit: false, existingToken: _lastTimedOutExitToken);
    }

    private void ExitHandoffForce_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(ExitHandoffFailBackdrop, ExitHandoffFailPanel);
        ExecuteExitCompletely(forceExit: true, existingToken: _lastTimedOutExitToken);
    }

    private async Task PlayWindowCloseExitAnimationAsync(bool towardTray)
    {
        CancelWindowBoundsAnimation();
        if (!BezierMotionSystem.AnimationsEnabled || _hwnd == IntPtr.Zero) return;

        try
        {
            var cur = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
            double ratio = towardTray ? 0.945 : 0.96;
            int nextW = Math.Max(420, (int)Math.Round(cur.Width * ratio));
            int nextH = Math.Max(280, (int)Math.Round(cur.Height * ratio));
            int dx = towardTray ? 34 : 0;
            int dy = towardTray ? 28 : 10;

            var target = new RectInt32(
                cur.X + (cur.Width - nextW) / 2 + dx,
                cur.Y + (cur.Height - nextH) / 2 + dy,
                nextW,
                nextH);

            BezierMotionSystem.AnimateWindowContentExit(
                RootShell,
                targetScale: 0.955f,
                targetOffsetX: towardTray ? 18f : 0f,
                targetOffsetY: towardTray ? 18f : 8f,
                durationMs: 155);
            await AnimateWindowBoundsAsync(cur, target, MotionTier.T3CrispExit, 155);
        }
        catch { }
    }

    private void ShutdownProcessCleanly()
    {
        _allowRealClose = true;
        if (_hwnd != IntPtr.Zero && _subclassProc is not null)
        {
            try { RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId); } catch { }
            _subclassProc = null;
        }
        try { _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged; } catch { }
        // Dispose WMI/COM resources off the UI STA thread so ManagementEventWatcher.Stop() can NEVER deadlock shutdown
        _ = Task.Run(() => { try { ViewModel.Dispose(); } catch { } });
        Environment.Exit(0);
    }

    #endregion

    #region Backend Init & Startup OEM Conflict Check (Q3 & Q11)

    private async Task InitializeBackendAndConflictCheckAsync()
    {
        try
        {
            var cliArgs = Environment.GetCommandLineArgs();
            ViewModel.ForceCompatibleOverride = cliArgs.Any(a => string.Equals(a, "--force-compatible", StringComparison.OrdinalIgnoreCase));

            await ViewModel.InitializeAsync();
            _allCommands = ViewModel.BuildCommandCatalog();

            // Apply persisted Theme preference (defaults to Follow System)
            ApplyThemePreference(ViewModel.State.Preferences.Theme, animate: false, showToast: false, persist: false);
            RefreshShellBindings(ViewModel.State);

            bool skipOemPrompt = cliArgs.Any(a => string.Equals(a, "--skip-oem-check", StringComparison.OrdinalIgnoreCase));
            bool skipUpdateCheck = cliArgs.Any(a => string.Equals(a, "--no-update-check", StringComparison.OrdinalIgnoreCase));
            _skipOemPromptCli = skipOemPrompt;
            _skipUpdateCheckCli = skipUpdateCheck;
            bool previewUpdateUi = cliArgs.Any(a => string.Equals(a, "--preview-update-ui", StringComparison.OrdinalIgnoreCase));
            bool previewTaskbarSettings = cliArgs.Any(a => string.Equals(a, "--preview-taskbar-settings", StringComparison.OrdinalIgnoreCase));
            bool autoCopyDiagnostics = cliArgs.Any(a => string.Equals(a, "--auto-copy-diagnostics", StringComparison.OrdinalIgnoreCase));
            foreach (var a in cliArgs)
            {
                if (a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase) && !ViewModel.IsHardwareLocked)
                    NavigateTo(a["--page=".Length..].Trim().ToLowerInvariant(), animate: false);
                else if (string.Equals(a, "--theme=light", StringComparison.OrdinalIgnoreCase))
                    ApplyThemePreference(ThemePreference.Light, animate: false, showToast: false, persist: false);
                else if (string.Equals(a, "--theme=dark", StringComparison.OrdinalIgnoreCase))
                    ApplyThemePreference(ThemePreference.Dark, animate: false, showToast: false, persist: false);
                else if (string.Equals(a, "--maximize", StringComparison.OrdinalIgnoreCase))
                    ToggleMaximizeRestore();
            }

            // Hardware Compatibility Gate (ADR-0007 / ADR-0009): lock all feature modules & prompt immediately on unadapted/candidate PCs
            if (ViewModel.IsHardwareLocked)
            {
                ApplyUnadaptedHardwareLockout(ViewModel.State.Capabilities);
                OpenUnsupportedModal();
                if (autoCopyDiagnostics)
                    await CopyDiagnosticsDirectAsync(triggerButton: null);
                return;
            }

            if (previewTaskbarSettings)
            {
                NavigateTo("bluetooth", animate: false);
                if (_pageCache.TryGetValue("bluetooth", out var btObj) && btObj is BluetoothPage btPage)
                    btPage.OpenTaskbarSettingsModal();
            }

            if (autoCopyDiagnostics)
                await CopyDiagnosticsDirectAsync(triggerButton: null);

            await RunPostUnlockStartupChecksAsync(previewUpdateUi, cliArgs);
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(ConsolePaths.LogsDirectory);
                File.AppendAllText(ConsolePaths.UiErrorLogPath, $"[{DateTime.Now:O}] InitBackend: {ex}\n");
            }
            catch { }
        }
    }

    private async Task RunPostUnlockStartupChecksAsync(bool previewUpdateUi, string[]? cliArgs = null)
    {
        if (_postUnlockStartupRan) return;
        _postUnlockStartupRan = true;

        if (SandboxRuntime.IsSandbox)
        {
            if (SandboxRuntime.IsWirelessLive && (ViewModel.State.Preferences.TaskbarBluetooth?.Enabled ?? true))
                _ = Task.Run(SandboxRuntime.EnsureWirelessSandboxTrayRunning);
            return;
        }

        // Ensure background TrayOsd is running when taskbar Bluetooth battery display is enabled on compatible hardware
        if (!ViewModel.ForceCompatibleOverride && (ViewModel.State.Preferences.TaskbarBluetooth?.Enabled ?? true))
        {
            _ = Task.Run(OemTakeoverManager.EnsureTrayOsdRunning);
        }

        if (previewUpdateUi && cliArgs is not null)
        {
            bool previewDownloading = cliArgs.Any(a => string.Equals(a, "--preview-downloading", StringComparison.OrdinalIgnoreCase));
            ApplyPreviewUpdateState(previewDownloading);
        }
        else if (!_skipUpdateCheckCli)
        {
            _ = ViewModel.CheckForUpdatesAsync(isManual: false);
        }

        if (!_skipOemPromptCli)
        {
            if (ViewModel.State.Takeover.AutoHandoffOccurredOnStartup && !_startupHandoffToastShown)
            {
                _startupHandoffToastShown = true;
                ShowToast(new HardwareOsdEvent
                {
                    Title = "已自动接管原厂控制台",
                    Subtitle = "原厂后台服务与进程已安全切换，无需重复授权",
                    AccentHex = "#14B8A6"
                });
            }

            var (hasConflict, items) = await Task.Run(OemTakeoverManager.DetectConflictingOem);
            if (hasConflict)
            {
                if (ViewModel.IsConnectedToElevatedService && OemServiceHandoff.IsHardwareServiceInstalled())
                {
                    var (silentOk, _) = await ViewModel.AcquireOemTakeoverSilentAsync();
                    var (stillConflict, remaining) = await Task.Run(OemTakeoverManager.DetectConflictingOem);
                    if (silentOk && !stillConflict)
                    {
                        if (!_startupHandoffToastShown)
                        {
                            _startupHandoffToastShown = true;
                            ShowToast(new HardwareOsdEvent
                            {
                                Title = "已自动接管原厂控制台",
                                Subtitle = "原厂后台服务与进程已安全切换，无需重复授权",
                                AccentHex = "#14B8A6"
                            });
                        }
                        return;
                    }
                    items = remaining.Count > 0 ? remaining : items;
                }

                OemConflictDetailList.Text = "检测到冲突组件：" + string.Join("、", items);
                BezierMotionSystem.ShowModal(OemConflictBackdrop, OemConflictPanel);
            }
        }
    }

    private void OnHardwareLockStateChanged(bool locked)
    {
        if (locked)
        {
            ApplyUnadaptedHardwareLockout(ViewModel.State.Capabilities);
            if (!ViewModel.CanUnlockExperimental)
                OpenUnsupportedModal();
            return;
        }

        ClearUnadaptedHardwareLockout();
        RefreshShellBindings(ViewModel.State);
        if (PageContentHost.Content is IConsoleModuleView mv)
            mv.RefreshFromState(ViewModel.State);
        _ = RunPostUnlockStartupChecksAsync(previewUpdateUi: false);
    }

    private void ApplyUnadaptedHardwareLockout(HardwareCapabilities caps)
    {
        bool light = ViewModel.IsLightTheme;
        bool canUnlock = caps.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
        string model = string.IsNullOrWhiteSpace(caps.DeviceModel)
            ? (string.IsNullOrWhiteSpace(caps.ShortModelName) ? "当前电脑" : caps.ShortModelName)
            : caps.DeviceModel;

        var accent = ThemeBrushHelper.Get(canUnlock ? "AccentTealBrush" : "AccentRoseBrush", light);
        var accentWash = ThemeBrushHelper.Get(canUnlock ? "AccentTealWashBrush" : "AccentRoseWashBrush", light);
        var rose = ThemeBrushHelper.Get("AccentRoseBrush", light);
        var roseWash = ThemeBrushHelper.Get("AccentRoseWashBrush", light);

        UnsupportedWriteErrorBox.Visibility = Visibility.Collapsed;
        UnsupportedModelValue.Text = model;
        UnsupportedCompatPanel.BorderBrush = accent;
        UnsupportedModalIconBox.Background = accentWash;
        UnsupportedModalIconBox.BorderBrush = accent;
        UnsupportedModalIcon.Foreground = accent;
        UnsupportedStatusValue.Foreground = accent;

        UnsupportedModalTitle.Text = canUnlock ? "检测到同品牌未验证机型" : "当前电脑暂未适配";
        UnsupportedModalSub.Text = canUnlock
            ? "可开启试验性兼容模式先行体验，或复制诊断信息协助收录"
            : "为保护您的电脑硬件，控制功能已自动停用";
        UnsupportedModalBody.Text = canUnlock
            ? "检测到您的电脑属于机械革命同平台机型，但尚未完成官方逐项实机测试。不同型号在风扇曲线、灯光或高级显卡切换上可能存在细微差异。您可以开启「试验性兼容模式」先行使用，内置硬件安全保护仍会全程生效；如遇异常可随时在「我的设备」中关闭或一键还原原厂控制台。"
            : "检测到当前电脑型号暂不在本软件的支持范围内。不同品牌与机型的底层散热及电源控制方式存在差异，为避免误操作带来风险，软件已自动停用全部功能与交互按钮，也不会在后台运行。";
        UnsupportedStatusValue.Text = canUnlock ? "同平台待验证 · 可开启试验性兼容模式" : "暂不支持此机型";
        UnsupportedCancelText.Text = canUnlock ? "暂不开启" : "取消";
        UnsupportedExitBtn.BorderThickness = canUnlock ? new Thickness(0, 0, 1, 0) : new Thickness(0);
        UnsupportedExitBtn.Background = canUnlock ? new SolidColorBrush(Colors.Transparent) : roseWash;
        UnsupportedExitText.Foreground = canUnlock ? ThemeBrushHelper.Get("TextSecondaryBrush", light) : rose;
        UnsupportedUnlockCol.Width = canUnlock ? new GridLength(1.85, GridUnitType.Star) : new GridLength(0);
        UnsupportedUnlockBtn.Visibility = canUnlock ? Visibility.Visible : Visibility.Collapsed;
        UnsupportedUnlockText.Text = "知悉风险并开启试验性兼容模式";

        TopUnsupportedPillText.Text = canUnlock ? "待验证" : "暂未适配";
        TopUnsupportedPill.Background = canUnlock ? accentWash : roseWash;
        TopUnsupportedPill.BorderBrush = canUnlock ? accent : rose;
        TopUnsupportedPillText.Foreground = canUnlock ? accent : rose;
        ToolTipService.SetToolTip(
            TopUnsupportedPill,
            canUnlock ? "同平台待验证机型，点击开启试验性兼容模式或查看说明" : "当前电脑暂未适配，点击查看说明");

        UnsupportedTopBanner.Background = canUnlock ? accentWash : roseWash;
        UnsupportedTopBanner.BorderBrush = canUnlock ? accent : rose;
        UnsupportedBannerIcon.Foreground = canUnlock ? accent : rose;
        UnsupportedBannerText.Text = canUnlock
            ? $"检测到机械革命未验证机型（{model}），当前处于只读保护态，可随时开启试验性兼容模式"
            : $"当前电脑（{model}）暂未适配，为保护硬件已自动停用全部功能";
        BannerShowDetailBtn.BorderBrush = canUnlock ? accent : rose;
        BannerShowDetailText.Text = canUnlock ? "开启试验性兼容模式" : "查看说明";
        BannerShowDetailText.Foreground = canUnlock ? accent : rose;

        TopUnsupportedPill.Visibility = Visibility.Visible;
        TopExperimentalPill.Visibility = Visibility.Collapsed;
        UnsupportedTopBanner.Visibility = Visibility.Visible;
        DriverWarningBanner.Visibility = Visibility.Collapsed;

        // Disable hardware-control modules; allow read-only DeviceInfoPage & safe palette for ExperimentalCandidate (ADR-0013)
        PageContentLockHost.IsEnabled = canUnlock;
        PageContentLockHost.IsHitTestVisible = canUnlock;
        PageContentLockHost.Opacity = canUnlock ? 1.0 : 0.44;
        CommandSearchButton.IsEnabled = canUnlock;
        CommandSearchButton.Opacity = canUnlock ? 1.0 : 0.45;
        CollapseRailBtn.IsEnabled = canUnlock;
        RailAutoStartSwitch.IsEnabled = false;
        BtnDayMode.IsEnabled = canUnlock;
        BtnDarkMode.IsEnabled = canUnlock;
        BtnAutoMode.IsEnabled = canUnlock;
        TitleUpgradeBtn.IsEnabled = false;
        TitleUpgradeHost.Visibility = Visibility.Collapsed;

        Button[] navButtons =
        {
            NavBtn_overview, NavBtn_general, NavBtn_performance, NavBtn_bindings,
            NavBtn_lighting, NavBtn_battery, NavBtn_display, NavBtn_bluetooth, NavBtn_device
        };
        foreach (var b in navButtons)
            b.IsEnabled = false;

        if (canUnlock)
        {
            NavBtn_device.IsEnabled = true;
            if (!string.Equals(ViewModel.CurrentPageKey, "device", StringComparison.OrdinalIgnoreCase) ||
                PageContentHost.Content is not DeviceInfoPage)
            {
                NavigateTo("device", animate: false);
            }
            if (_pageCache.TryGetValue("device", out var devObj) && devObj is DeviceInfoPage devPage)
                devPage.SetHardwareLockedReadOnly(true);
        }

        LiveDotCore.Fill = accent;
        LiveDotHalo.Fill = accent;
        RailStatusPrimary.Text = canUnlock ? "待验证机型" : "暂未适配";
        string statusDetail = canUnlock ? "已开放只读设备页 · 确认后即可解锁" : "功能已自动停用";
        ToolTipService.SetToolTip(RailStatusFooter, $"{RailStatusPrimary.Text} · {statusDetail}");
    }

    private void ClearUnadaptedHardwareLockout()
    {
        bool light = ViewModel.IsLightTheme;
        TopUnsupportedPill.Visibility = Visibility.Collapsed;
        UnsupportedTopBanner.Visibility = Visibility.Collapsed;
        UnsupportedWriteErrorBox.Visibility = Visibility.Collapsed;

        PageContentLockHost.IsEnabled = true;
        PageContentLockHost.IsHitTestVisible = true;
        PageContentLockHost.Opacity = 1.0;
        CommandSearchButton.IsEnabled = true;
        CommandSearchButton.Opacity = 1.0;
        CollapseRailBtn.IsEnabled = true;
        RailAutoStartSwitch.IsEnabled = true;
        BtnDayMode.IsEnabled = true;
        BtnDarkMode.IsEnabled = true;
        BtnAutoMode.IsEnabled = true;
        TitleUpgradeBtn.IsEnabled = true;

        Button[] navButtons =
        {
            NavBtn_overview, NavBtn_general, NavBtn_performance, NavBtn_bindings,
            NavBtn_lighting, NavBtn_battery, NavBtn_display, NavBtn_bluetooth, NavBtn_device
        };
        foreach (var b in navButtons)
            b.IsEnabled = true;

        if (_pageCache.TryGetValue("device", out var devObj) && devObj is DeviceInfoPage devPage)
            devPage.SetHardwareLockedReadOnly(false);

        var green = ThemeBrushHelper.Get("AccentGreenBrush", light);
        LiveDotCore.Fill = green;
        LiveDotHalo.Fill = green;
        UpdateUpgradeBadgeVisuals(EffectiveUpdateState);
    }

    private async void UnsupportedUnlockExperimental_Click(object sender, RoutedEventArgs e)
    {
        UnsupportedWriteErrorBox.Visibility = Visibility.Collapsed;
        UnsupportedUnlockBtn.IsEnabled = false;
        UnsupportedUnlockText.Text = "正在启用...";
        try
        {
            var (ok, msg) = await ViewModel.SetExperimentalCompatibilityAsync(true);
            if (ok && !ViewModel.IsHardwareLocked)
            {
                UnsupportedCancel_Click(this, new RoutedEventArgs());
                ShowToast(new HardwareOsdEvent
                {
                    Title = "试验性兼容模式已开启",
                    Subtitle = "内置安全保护已生效，可随时在「我的设备」中关闭",
                    AccentHex = "#14B8A6"
                });
                return;
            }

            string errText = string.IsNullOrWhiteSpace(msg)
                ? "未能保存试验性兼容模式配置，请以管理员身份运行或检查配置文件写入权限。"
                : msg;
            UnsupportedWriteErrorText.Text = errText;
            UnsupportedWriteErrorBox.Visibility = Visibility.Visible;
            ShowToast(new HardwareOsdEvent
            {
                Title = "未能开启试验性兼容模式",
                Subtitle = errText,
                AccentHex = "#F43F5E"
            });
        }
        finally
        {
            UnsupportedUnlockText.Text = "知悉风险并开启试验性兼容模式";
            UnsupportedUnlockBtn.IsEnabled = true;
        }
    }

    private static bool IsCurrentProcessAdministrator()
    {
        try
        {
            return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private bool HasFullDiagnosticPrivilege =>
        ViewModel.IsConnectedToElevatedService || IsCurrentProcessAdministrator();

    /// <summary>
    /// Unified entry point for copying hardware adaptation diagnostics from any page or modal.
    /// Copies immediately when elevated service or Administrator privileges are active;
    /// otherwise shows a friendly modal guiding the user to enable full-privilege reading
    /// while still allowing one-click direct export on cancel.
    /// </summary>
    public async Task RequestCopyDiagnosticsAsync(Button? triggerButton = null)
    {
        if (HasFullDiagnosticPrivilege)
        {
            await CopyDiagnosticsDirectAsync(triggerButton);
            return;
        }

        OpenDiagPrivilegeModal();
    }

    private async Task CopyDiagnosticsDirectAsync(Button? triggerButton)
    {
        if (triggerButton is not null) triggerButton.IsEnabled = false;
        try
        {
            var (report, outcome) = await ViewModel.BuildDiagnosticReportDetailedAsync();
            var dp = new DataPackage();
            dp.SetText(report);
            Clipboard.SetContent(dp);
            try { Clipboard.Flush(); } catch { }
            ShowToast(new HardwareOsdEvent
            {
                Title = outcome.ToastTitle,
                Subtitle = outcome.ToastSubtitle,
                AccentHex = "#14B8A6"
            });
        }
        catch
        {
            ShowToast(new HardwareOsdEvent
            {
                Title = "剪贴板暂时被占用",
                Subtitle = "请稍后重试复制适配诊断信息",
                AccentHex = "#F43F5E"
            });
        }
        finally
        {
            if (triggerButton is not null) triggerButton.IsEnabled = true;
        }
    }

    private void ConfigureDiagPrivilegeModalVisuals(PrivilegeElevationRequest request)
    {
        bool light = ViewModel.IsLightTheme;
        bool isDiag = request.Reason == PrivilegeElevationReason.Diagnostics;
        bool showTakeover = !ViewModel.IsHardwareLocked && !ViewModel.IsConnectedToElevatedService;
        var teal = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var borderStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var primaryText = ThemeBrushHelper.Get("TextPrimaryBrush", light);

        DiagPrivTitleText.Text = request.Title;
        DiagPrivSubText.Text = request.Subtitle;
        DiagPrivTakeoverBtn.Visibility = showTakeover ? Visibility.Visible : Visibility.Collapsed;
        DiagPrivTakeoverBtn.BorderBrush = teal;
        DiagPrivTakeoverBtn.Background = tealWash;

        if (isDiag)
        {
            DiagPrivTakeoverTitle.Text = "启用独立接管并复制完整报告";
            DiagPrivTakeoverDesc.Text = "自动开启后台硬件服务并采集完整硬件信息，后续控制散热与性能也更稳定，随时可在「我的设备」一键恢复原厂。";
            DiagPrivAdminTitle.Text = "以管理员身份重新打开并自动复制";
            DiagPrivAdminDesc.Text = "通过系统授权以管理员权限重启本软件，打开后将自动复制完整诊断报告，全程仅做安全只读检测，不会改动原厂程序或硬件设置。";
            DiagPrivCancelText.Text = "取消，直接复制当前诊断信息";
            DiagPrivBodyText.Text = showTakeover
                ? "当前尚未开启独立接管，且软件以普通权限运行，直接导出仅能包含基础配置信息。建议优先开启「独立接管」或以管理员身份运行，以便安全只读获取更完整的散热、功耗与硬件规格，帮开发者一次性精准适配。"
                : "当前软件以普通权限运行，直接导出仅能包含基础配置信息。建议以管理员身份重新打开本软件，以便安全只读获取更完整的散热、功耗与硬件规格（全程仅作只读检测，不会修改任何硬件设置或影响原厂控制台）。";
        }
        if (!isDiag)
        {
            DiagPrivBodyText.Text = request.Body;
            DiagPrivTakeoverTitle.Text = "开启独立接管（推荐）";
            DiagPrivTakeoverDesc.Text = "自动启动后台硬件服务并在就绪后直接继续当前操作，无需重启界面；随时可在「我的设备」一键恢复原厂。";
            DiagPrivAdminTitle.Text = "仅本次以管理员身份重启";
            DiagPrivAdminDesc.Text = "通过系统授权以管理员权限重新打开本软件并自动回到当前页面，重启后不会自动修改任何硬件设置。";
            DiagPrivCancelText.Text = "取消";
        }

        DiagPrivAdminBtn.BorderBrush = showTakeover ? borderStrong : teal;
        DiagPrivAdminBtn.Background = showTakeover ? new SolidColorBrush(Colors.Transparent) : tealWash;
        DiagPrivAdminTitle.Foreground = showTakeover ? primaryText : teal;
    }

    private void OpenDiagPrivilegeModal() =>
        OpenPrivilegeElevationModal(new PrivilegeElevationRequest(
            PrivilegeElevationReason.Diagnostics,
            "获取更完整的适配诊断信息",
            "开启更高读取权限可采集完整硬件规格，提升适配准确度",
            ""));

    private void OpenPrivilegeElevationModal(PrivilegeElevationRequest request)
    {
        _activePrivilegeRequest = request;
        _diagPrivilegeBusy = false;
        DiagPrivTakeoverBtn.IsEnabled = true;
        DiagPrivAdminBtn.IsEnabled = true;
        DiagPrivCancelCopyBtn.IsEnabled = true;
        DiagPrivCloseXBtn.IsEnabled = true;
        DiagPrivStatusText.Visibility = Visibility.Collapsed;
        DiagPrivStatusText.Text = "";
        ConfigureDiagPrivilegeModalVisuals(request);
        BezierMotionSystem.ShowModal(DiagPrivilegeBackdrop, DiagPrivilegePanel);
    }

    private void DiagPrivilegeDismiss_Click(object sender, RoutedEventArgs e)
    {
        if (_diagPrivilegeBusy) return;
        _activePrivilegeRequest = null;
        BezierMotionSystem.HideModal(DiagPrivilegeBackdrop, DiagPrivilegePanel);
    }

    private async void DiagPrivilegeCancelAndCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_diagPrivilegeBusy) return;
        var req = _activePrivilegeRequest;
        _activePrivilegeRequest = null;
        BezierMotionSystem.HideModal(DiagPrivilegeBackdrop, DiagPrivilegePanel);
        if (req?.Reason == PrivilegeElevationReason.Diagnostics)
        {
            await CopyDiagnosticsDirectAsync(triggerButton: null);
        }
    }

    private async void DiagPrivilegeTakeover_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox || _diagPrivilegeBusy) return;
        var req = _activePrivilegeRequest;
        bool isDiag = req?.Reason == PrivilegeElevationReason.Diagnostics;
        _diagPrivilegeBusy = true;
        DiagPrivTakeoverBtn.IsEnabled = false;
        DiagPrivAdminBtn.IsEnabled = false;
        DiagPrivCancelCopyBtn.IsEnabled = false;
        DiagPrivCloseXBtn.IsEnabled = false;
        DiagPrivStatusText.Foreground = ThemeBrushHelper.Get("AccentTealBrush", ViewModel.IsLightTheme);
        DiagPrivStatusText.Text = isDiag
            ? "正在请求系统授权并开启独立接管，完成后将自动复制完整诊断报告..."
            : "正在请求系统授权并开启独立接管，服务就绪后将自动继续操作...";
        DiagPrivStatusText.Visibility = Visibility.Visible;

        try
        {
            bool keepAutoStart = ViewModel.State.Preferences.AutoStartEnabled || OemTakeoverManager.IsAutoStartEnabled();
            var (ok, msg) = await OemTakeoverManager.RunElevatedTakeoverAsync(registerAutoStart: keepAutoStart);
            if (ok)
            {
                await Task.Delay(450);
                await ViewModel.ReconnectBackendAsync();
                OemTakeoverManager.EnsureTrayOsdRunning();
                _diagPrivilegeBusy = false;
                _activePrivilegeRequest = null;
                BezierMotionSystem.HideModal(DiagPrivilegeBackdrop, DiagPrivilegePanel);

                if (isDiag)
                {
                    await CopyDiagnosticsDirectAsync(triggerButton: null);
                    return;
                }
                if (req?.ContinueAfterTakeoverAsync is not null)
                {
                    await req.ContinueAfterTakeoverAsync();
                }
                return;
            }

            DiagPrivStatusText.Foreground = ThemeBrushHelper.Get("AccentRoseBrush", ViewModel.IsLightTheme);
            DiagPrivStatusText.Text = isDiag
                ? $"未能开启独立接管（{msg}）。您可以重试、选择管理员重启，或点击下方直接复制当前信息。"
                : $"未能开启独立接管（{msg}）。您可以重试、选择仅本次管理员重启，或取消返回。";
        }
        finally
        {
            _diagPrivilegeBusy = false;
            DiagPrivTakeoverBtn.IsEnabled = true;
            DiagPrivAdminBtn.IsEnabled = true;
            DiagPrivCancelCopyBtn.IsEnabled = true;
            DiagPrivCloseXBtn.IsEnabled = true;
        }
    }

    private void DiagPrivilegeRelaunchAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox || _diagPrivilegeBusy) return;
        bool isDiag = _activePrivilegeRequest?.Reason == PrivilegeElevationReason.Diagnostics;
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            DiagPrivStatusText.Foreground = ThemeBrushHelper.Get("AccentRoseBrush", ViewModel.IsLightTheme);
            DiagPrivStatusText.Text = "未找到当前程序路径，请右键程序图标选择「以管理员身份运行」。";
            DiagPrivStatusText.Visibility = Visibility.Visible;
            return;
        }

        var args = new List<string>();
        if (isDiag) args.Add("--auto-copy-diagnostics");
        if (ViewModel.ForceCompatibleOverride) args.Add("--force-compatible");
        if (_skipOemPromptCli) args.Add("--skip-oem-check");
        if (_skipUpdateCheckCli) args.Add("--no-update-check");
        if (!ViewModel.IsHardwareLocked && !string.IsNullOrWhiteSpace(ViewModel.CurrentPageKey))
            args.Add($"--page={ViewModel.CurrentPageKey}");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.Join(" ", args),
                UseShellExecute = true,
                Verb = "runas"
            };
            var started = Process.Start(psi);
            if (started is not null)
            {
                ShutdownProcessCleanly();
                return;
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            DiagPrivStatusText.Foreground = ThemeBrushHelper.Get("AccentRoseBrush", ViewModel.IsLightTheme);
            DiagPrivStatusText.Text = isDiag
                ? "您取消了管理员授权，可以重新尝试，或点击下方直接复制当前诊断信息。"
                : "您取消了管理员授权，可以重新尝试，或点击取消返回。";
            DiagPrivStatusText.Visibility = Visibility.Visible;
            return;
        }
        catch (Exception ex)
        {
            DiagPrivStatusText.Foreground = ThemeBrushHelper.Get("AccentRoseBrush", ViewModel.IsLightTheme);
            DiagPrivStatusText.Text = $"未能以管理员身份重启（{ex.Message}）。";
            DiagPrivStatusText.Visibility = Visibility.Visible;
            return;
        }
    }

    private async void CopyDiagnosticsFromModal_Click(object sender, RoutedEventArgs e)
    {
        await RequestCopyDiagnosticsAsync(sender as Button);
    }

    private void OpenDriverGuideModal_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.ShowModal(DriverGuideBackdrop, DriverGuidePanel);
    }

    private void DriverGuideClose_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(DriverGuideBackdrop, DriverGuidePanel);
    }

    private void DismissDriverBanner_Click(object sender, RoutedEventArgs e)
    {
        _driverBannerDismissed = true;
        DriverWarningBanner.Visibility = Visibility.Collapsed;
    }

    private void OpenUnsupportedModal()
    {
        UnsupportedWriteErrorBox.Visibility = Visibility.Collapsed;
        BezierMotionSystem.ShowModal(UnsupportedCompatBackdrop, UnsupportedCompatPanel);
    }

    private void OpenUnsupportedModal_Click(object sender, RoutedEventArgs e) => OpenUnsupportedModal();

    private void TopUnsupportedPill_Click(object sender, RoutedEventArgs e) => OpenUnsupportedModal();

    private void TopExperimentalPill_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox || ViewModel.IsHardwareLocked) return;
        NavigateTo("device", animate: true);
    }

    private void UnsupportedCancel_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(UnsupportedCompatBackdrop, UnsupportedCompatPanel);
    }

    private void UnsupportedExit_Click(object sender, RoutedEventArgs e) => ExecuteExitCompletely();

    private void OemKeepOriginal_Click(object sender, RoutedEventArgs e)
    {
        _allowRealClose = true;
        Close();
    }

    private async void OemTakeoverStart_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox) return;
        OemTakeoverBtn.IsEnabled = false;
        OemKeepOriginalBtn.IsEnabled = false;
        OemConflictBusyText.Visibility = Visibility.Visible;
        OemTakeoverBtnText.Text = "正在安全切换...";

        bool keepAutoStart = ViewModel.State.Preferences.AutoStartEnabled || OemTakeoverManager.IsAutoStartEnabled();
        var (ok, msg) = await OemTakeoverManager.RunElevatedTakeoverAsync(registerAutoStart: keepAutoStart);
        if (ok)
        {
            await Task.Delay(450);
            await ViewModel.ReconnectBackendAsync();
            OemTakeoverManager.EnsureTrayOsdRunning();

            BezierMotionSystem.HideModal(OemConflictBackdrop, OemConflictPanel);

            ShowToast(new HardwareOsdEvent
            {
                Title = "已无缝切换至当前控制台",
                Subtitle = "原厂后台服务已安全停止，全部硬件控制权限已就绪",
                AccentHex = "#14B8A6"
            });
        }
        else
        {
            OemTakeoverBtn.IsEnabled = true;
            OemKeepOriginalBtn.IsEnabled = true;
            OemTakeoverBtnText.Text = "关闭原厂控制台并启动";
            OemConflictBusyText.Text = $"未能完成切换：{msg}";
        }
    }

    #endregion

    #region Navigation & 3-Way Theme Engine (#9)

    public void NavigateTo(string pageKey, bool animate = true)
    {
        if (ViewModel.IsHardwareLocked)
        {
            bool allowReadOnlyDevice =
                ViewModel.IsExperimentalReadOnlyLocked &&
                string.Equals(pageKey, "device", StringComparison.OrdinalIgnoreCase);
            if (!allowReadOnlyDevice) return;
        }

        ViewModel.CurrentPageKey = pageKey;
        UserControl view = GetOrCreatePage(pageKey);
        PageContentHost.Content = view;

        UpdateNavHighlight(pageKey, animate);

        if (view is DeviceInfoPage devicePage)
            devicePage.SetHardwareLockedReadOnly(ViewModel.IsExperimentalReadOnlyLocked);

        if (view is IConsoleModuleView moduleView)
        {
            moduleView.RefreshFromState(ViewModel.State);
            moduleView.OnThemeChanged(ViewModel.IsLightTheme);
        }
    }

    private UserControl GetOrCreatePage(string key)
    {
        if (_pageCache.TryGetValue(key, out var cached)) return cached;
        UserControl created = key switch
        {
            "general"     => new GeneralSettingsPage(ViewModel, k => NavigateTo(k, true), OpenMuxConfirmModal),
            "performance" => new PerformancePage(ViewModel, k => NavigateTo(k, true)),
            "bindings"    => new AppBindingsPage(ViewModel, k => NavigateTo(k, true)),
            "lighting"    => new LightingPage(ViewModel, k => NavigateTo(k, true)),
            "battery"     => new BatteryPage(ViewModel, k => NavigateTo(k, true)),
            "display"     => new DisplayPage(ViewModel, k => NavigateTo(k, true)),
            "bluetooth"   => new BluetoothPage(ViewModel, k => NavigateTo(k, true)),
            "device"      => new DeviceInfoPage(ViewModel, k => NavigateTo(k, true), OpenUnsupportedModal),
            _             => new OverviewBentoPage(ViewModel, k => NavigateTo(k, true), OpenMuxConfirmModal)
        };
        _pageCache[key] = created;
        return created;
    }

    private void UpdateNavHighlight(string activeKey, bool animate)
    {
        int idx = _navOrder.IndexOf(activeKey);
        if (idx < 0) idx = 0;

        float barY = idx == 0 ? 0f : (idx * 44f + 1f);
        BezierMotionSystem.AnimateVerticalPill(NavActiveBar, barY, animate);

        bool light = ViewModel.IsLightTheme;
        var activeBg = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var activeFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var normalFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var accentFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        Button[] buttons = { NavBtn_overview, NavBtn_general, NavBtn_performance, NavBtn_bindings, NavBtn_lighting, NavBtn_battery, NavBtn_display, NavBtn_bluetooth, NavBtn_device };
        LucideIcon[] icons = { NavIco_overview, NavIco_general, NavIco_performance, NavIco_bindings, NavIco_lighting, NavIco_battery, NavIco_display, NavIco_bluetooth, NavIco_device };
        TextBlock[] labels = { NavLbl_overview, NavLbl_general, NavLbl_performance, NavLbl_bindings, NavLbl_lighting, NavLbl_battery, NavLbl_display, NavLbl_bluetooth, NavLbl_device };
        TextBlock?[] metas = { null, NavMeta_general, NavMeta_performance, NavMeta_bindings, NavMeta_lighting, NavMeta_battery, NavMeta_display, NavMeta_bluetooth, null };

        for (int i = 0; i < buttons.Length; i++)
        {
            bool isAct = i == idx;
            buttons[i].Background = isAct ? activeBg : transparent;
            icons[i].Foreground = isAct ? accentFg : normalFg;
            labels[i].Foreground = isAct ? activeFg : normalFg;
            labels[i].FontWeight = isAct ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
            if (metas[i] is TextBlock m) m.Foreground = isAct ? accentFg : mutedFg;
        }
    }

    private static bool ReadWindowsUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v != 0;
        }
        catch { }
        return false;
    }

    private void OnSystemColorValuesChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel.ThemePreference == ThemePreference.System)
            {
                bool sysLight = ReadWindowsUsesLightTheme();
                if (sysLight != ViewModel.IsLightTheme)
                    ApplyResolvedTheme(sysLight, animate: true, showToast: false, ThemePreference.System);
            }
        });
    }

    private void ApplyThemePreference(ThemePreference pref, bool animate, bool showToast, bool persist)
    {
        ViewModel.ThemePreference = pref;
        bool resolvedLight = pref switch
        {
            ThemePreference.Light => true,
            ThemePreference.Dark => false,
            _ => ReadWindowsUsesLightTheme()
        };

        ApplyResolvedTheme(resolvedLight, animate, showToast, pref);

        if (persist && !ViewModel.IsHardwareLocked && ViewModel.State.Preferences.Theme != pref)
            _ = ViewModel.PatchPreferencesAsync(new AppPreferencesPatch { Theme = pref });
    }

    private void ApplyResolvedTheme(bool isLight, bool animate, bool showToast, ThemePreference pref)
    {
        ViewModel.IsLightTheme = isLight;
        RootShell.RequestedTheme = isLight ? ElementTheme.Light : ElementTheme.Dark;
        OuterWindowFrame.BorderBrush = ThemeBrushHelper.Get("HairlineStrongBrush", isLight);
        OuterWindowFrame.Background = ThemeBrushHelper.Get("SurfaceBrush", isLight);

        var capFg = ThemeBrushHelper.Get("TextSecondaryBrush", isLight);
        WinMinIco.Foreground = capFg;
        WinMaxIco.Foreground = capFg;
        WinCloseIco.Foreground = capFg;

        if (animate)
        {
            var animIcon = pref switch
            {
                ThemePreference.Light => DayModeIcon,
                ThemePreference.Dark => DarkModeIcon,
                _ => AutoModeIcon
            };
            BezierMotionSystem.AnimateThemeIconChoreography(animIcon, isSun: isLight);
            BezierMotionSystem.AnimateThemeCrossFade(PageContentHost);
        }

        UpdateThemeSwitcherVisuals(animate);
        RailAutoStartSwitch.IsLightTheme = isLight;
        UpdateUpgradeBadgeVisuals(EffectiveUpdateState);
        UpdateNavHighlight(ViewModel.CurrentPageKey, animate: false);
        RefreshTelemetryHeader(ViewModel.State.Telemetry);
        if (ViewModel.IsHardwareLocked)
            ApplyUnadaptedHardwareLockout(ViewModel.State.Capabilities);
        if (DiagPrivilegeBackdrop.Visibility == Visibility.Visible && _activePrivilegeRequest is not null)
            ConfigureDiagPrivilegeModalVisuals(_activePrivilegeRequest);

        foreach (var page in _pageCache.Values.OfType<IConsoleModuleView>())
            page.OnThemeChanged(isLight);

        if (showToast)
        {
            var (title, sub) = pref switch
            {
                ThemePreference.Light => ("已切换至日间模式", "清晰明亮的纯净纸白外观"),
                ThemePreference.Dark => ("已切换至暗黑模式", "沉稳舒适的暗黑扁平外观"),
                _ => ("已切换至跟随系统", $"当前已同步 Windows {(isLight ? "浅色" : "深色")}外观")
            };
            ShowToast(new HardwareOsdEvent
            {
                Title = title,
                Subtitle = sub,
                AccentHex = isLight ? "#0D9488" : "#14B8A6"
            });
        }
    }

    private void UpdateThemeSwitcherVisuals(bool animate)
    {
        bool light = ViewModel.IsLightTheme;
        var pref = ViewModel.ThemePreference;
        var actBg = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        void StyleBtn(Button b, LucideIcon ico, TextBlock lbl, bool act)
        {
            b.Background = act ? actBg : transparent;
            ico.Foreground = act ? actFg : normFg;
            lbl.Foreground = act ? actFg : normFg;
            lbl.FontWeight = act ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
        }

        StyleBtn(BtnDayMode, DayModeIcon, DayModeLabel, pref == ThemePreference.Light);
        StyleBtn(BtnDarkMode, DarkModeIcon, DarkModeLabel, pref == ThemePreference.Dark);
        StyleBtn(BtnAutoMode, AutoModeIcon, AutoModeLabel, pref == ThemePreference.System);

        if (_railCollapsed)
        {
            ThemeDayCol.Width  = pref == ThemePreference.Light  ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ThemeDarkCol.Width = pref == ThemePreference.Dark   ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ThemeAutoCol.Width = pref == ThemePreference.System ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            BtnDayMode.Visibility  = pref == ThemePreference.Light  ? Visibility.Visible : Visibility.Collapsed;
            BtnDarkMode.Visibility = pref == ThemePreference.Dark   ? Visibility.Visible : Visibility.Collapsed;
            BtnAutoMode.Visibility = pref == ThemePreference.System ? Visibility.Visible : Visibility.Collapsed;
            BtnDayMode.BorderThickness = new Thickness(0);
            BtnDarkMode.BorderThickness = new Thickness(0);
            FlushStripHelper.UpdateSlidingIndicator(ThemeSwitchGrid, ThemeRailBar, 0, 1, animate: false);
        }
        else
        {
            ThemeDayCol.Width  = new GridLength(1, GridUnitType.Star);
            ThemeDarkCol.Width = new GridLength(1, GridUnitType.Star);
            ThemeAutoCol.Width = new GridLength(1, GridUnitType.Star);
            BtnDayMode.Visibility = Visibility.Visible;
            BtnDarkMode.Visibility = Visibility.Visible;
            BtnAutoMode.Visibility = Visibility.Visible;
            BtnDayMode.BorderThickness = new Thickness(0, 0, 1, 0);
            BtnDarkMode.BorderThickness = new Thickness(0, 0, 1, 0);
            int idx = pref switch { ThemePreference.Light => 0, ThemePreference.Dark => 1, _ => 2 };
            FlushStripHelper.UpdateSlidingIndicator(ThemeSwitchGrid, ThemeRailBar, idx, 3, animate);
        }
    }

    private void CycleCollapsedTheme()
    {
        var next = ViewModel.ThemePreference switch
        {
            ThemePreference.Light => ThemePreference.Dark,
            ThemePreference.Dark => ThemePreference.System,
            _ => ThemePreference.Light
        };
        ApplyThemePreference(next, animate: true, showToast: true, persist: true);
    }

    private void BtnDayMode_Click(object sender, RoutedEventArgs e)
    {
        if (_railCollapsed) { CycleCollapsedTheme(); return; }
        ApplyThemePreference(ThemePreference.Light, animate: true, showToast: true, persist: true);
    }

    private void BtnDarkMode_Click(object sender, RoutedEventArgs e)
    {
        if (_railCollapsed) { CycleCollapsedTheme(); return; }
        ApplyThemePreference(ThemePreference.Dark, animate: true, showToast: true, persist: true);
    }

    private void BtnAutoMode_Click(object sender, RoutedEventArgs e)
    {
        if (_railCollapsed) { CycleCollapsedTheme(); return; }
        ApplyThemePreference(ThemePreference.System, animate: true, showToast: true, persist: true);
    }

    #endregion

    #region State & Telemetry Refresh (#3 Battery Current %)

    private void OnStateRefreshed(ConsoleFullState st)
    {
        RefreshShellBindings(st);
        if (PageContentHost.Content is IConsoleModuleView mv)
            mv.RefreshFromState(st);
    }

    private void OnTelemetrySampled(TelemetrySnapshot snap)
    {
        RefreshTelemetryHeader(snap);
        if (PageContentHost.Content is IConsoleModuleView mv)
            mv.RefreshTelemetry(snap);
    }

    private void OnBluetoothSummaryChanged(int activeCount, bool isEnabled)
    {
        NavMeta_bluetooth.Text = activeCount > 0
            ? $"{activeCount} 在线"
            : (!isEnabled ? "蓝牙关" : "0 在线");
    }

    private void RefreshShellBindings(ConsoleFullState st)
    {
        RefreshTelemetryHeader(st.Telemetry);

        string topModel = !string.IsNullOrWhiteSpace(st.Capabilities.ShortModelName)
            ? st.Capabilities.ShortModelName
            : (!string.IsNullOrWhiteSpace(st.Capabilities.DeviceModel) ? st.Capabilities.DeviceModel : "当前电脑");
        TopModelNameText.Text = topModel;
        ToolTipService.SetToolTip(TopModelNameText, string.IsNullOrWhiteSpace(st.Capabilities.DeviceModel) ? topModel : st.Capabilities.DeviceModel);

        NavMeta_general.Text = st.General.CurrentMuxMode switch
        {
            MuxDisplayMode.DiscreteOnly => "独显",
            MuxDisplayMode.HybridDynamic => "混合",
            MuxDisplayMode.IntegratedOnly => "纯核显",
            _ => st.General.MuxStatus == HardwareItemStatus.Unsupported ? "不支持" : "暂未获取"
        };
        NavMeta_performance.Text = MainViewModel.GetModeShortTitle(st.Performance.Mode);
        NavMeta_lighting.Text = st.Lighting.PowerOn ? "开启" : "关闭";

        if (!string.IsNullOrWhiteSpace(st.Capabilities.DisplaySummary))
        {
            int hzIdx = st.Capabilities.DisplaySummary.LastIndexOf("·", StringComparison.Ordinal);
            NavMeta_display.Text = hzIdx >= 0 ? st.Capabilities.DisplaySummary[(hzIdx + 1)..].Trim() : "标准";
        }

        int enabledRules = st.AppBinding.Rules.Count(r => r.Enabled);
        NavMeta_bindings.Text = !st.AppBinding.GlobalEnabled
            ? "暂停"
            : (!string.IsNullOrEmpty(ViewModel.ActiveBindingRuleId) ? "生效中" : $"{enabledRules} 条");

        if (!ViewModel.IsHardwareLocked)
        {
            if (SandboxRuntime.IsSandbox)
            {
                bool wirelessLive = SandboxRuntime.IsWirelessLive;
                TopExperimentalPill.Visibility = Visibility.Visible;
                TopExperimentalPillText.Text = wirelessLive ? "无线外设实机" : "纯测试模拟";
                ToolTipService.SetToolTip(
                    TopExperimentalPill,
                    wirelessLive
                        ? "仅「无线外设」与任务栏外设电量对接本机实机，其余功能全量模拟且不影响电脑"
                        : "全功能纯内存模拟预览模式，不触及本机任何硬件、驱动、注册表与系统设置");
                TopUnsupportedPill.Visibility = Visibility.Collapsed;
                DriverWarningBanner.Visibility = Visibility.Collapsed;

                var accent = ThemeBrushHelper.Get("AccentTealBrush", ViewModel.IsLightTheme);
                LiveDotCore.Fill = accent;
                LiveDotHalo.Fill = accent;
                RailStatusPrimary.Text = wirelessLive ? "无线外设实机" : "纯测试模拟";
                string sandboxTip = wirelessLive
                    ? "无线外设实机测试中 · 其余页面安全模拟"
                    : "纯沙箱安全预览 · 零系统与硬件影响";
                ToolTipService.SetToolTip(RailStatusFooter, $"{RailStatusPrimary.Text} · {sandboxTip}");
                goto SyncRailAutoStart;
            }

            bool isExp = st.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked;
            TopExperimentalPill.Visibility = isExp ? Visibility.Visible : Visibility.Collapsed;
            if (isExp)
            {
                TopExperimentalPillText.Text = "试验性兼容";
                ToolTipService.SetToolTip(TopExperimentalPill, "当前机型正以试验性兼容模式运行，点击前往「我的设备」查看或关闭");
            }
            TopUnsupportedPill.Visibility = Visibility.Collapsed;

            bool driverMissing = st.Capabilities.IsCompatibilityEvaluated && !st.Capabilities.AcpiDriverReady;
            DriverWarningBanner.Visibility = (driverMissing && !_driverBannerDismissed) ? Visibility.Visible : Visibility.Collapsed;

            bool svcUp = ViewModel.IsConnectedToElevatedService;
            string statusDetail;
            if (driverMissing)
            {
                var rose = ThemeBrushHelper.Get("AccentRoseBrush", ViewModel.IsLightTheme);
                LiveDotCore.Fill = rose;
                LiveDotHalo.Fill = rose;
                RailStatusPrimary.Text = "驱动未就绪";
                statusDetail = "请检查系统 ACPI 驱动";
            }
            else
            {
                var green = ThemeBrushHelper.Get("AccentGreenBrush", ViewModel.IsLightTheme);
                LiveDotCore.Fill = green;
                LiveDotHalo.Fill = green;
                RailStatusPrimary.Text = svcUp ? "硬件服务就绪" : "硬件已连接";
                statusDetail = svcUp
                    ? (isExp ? "试验性兼容 · 通道已接管" : "完整硬件通道已接管")
                    : "基础直通模式 · 传感器在线";
            }
            ToolTipService.SetToolTip(RailStatusFooter, $"{RailStatusPrimary.Text} · {statusDetail}");
        }

    SyncRailAutoStart:
        // Sync bottom-left quick preference (Autostart)
        _suppressRailAutoStart = true;
        RailAutoStartSwitch.IsLightTheme = ViewModel.IsLightTheme;
        RailAutoStartSwitch.SetStateSilently(st.Preferences.AutoStartEnabled);
        _suppressRailAutoStart = false;
    }

    private async void RailAutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressRailAutoStart) return;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { RailAutoStartSwitch },
            () => ViewModel.SetAutoStartAsync(RailAutoStartSwitch.IsOn));
    }

    private void RefreshTelemetryHeader(TelemetrySnapshot tel)
    {
        bool onBat = ViewModel.EffectiveOnBattery;
        TopPowerText.Text = onBat ? $"电池供电 · {tel.BatteryPercent}%" : $"电源已接通 · {tel.BatteryPercent}%";
        TopPowerIcon.Foreground = ThemeBrushHelper.Get(onBat ? "AccentSkyBrush" : "AccentGreenBrush", ViewModel.IsLightTheme);

        // #3 FIX: Sidebar "电池养护" right badge displays REAL current battery level %
        NavMeta_battery.Text = $"{tel.BatteryPercent}%";
    }

    #endregion

    #region Toasts, MUX Modal, Rail Collapse & Command Palette

    public void ShowToast(HardwareOsdEvent evt)
    {
        ToastTitleText.Text = evt.Title;
        ToastSubText.Text = evt.Subtitle;
        bool isError = evt.AccentHex.Contains("F43F5E", StringComparison.OrdinalIgnoreCase)
                    || evt.AccentHex.Contains("E11D48", StringComparison.OrdinalIgnoreCase);
        ToastIcon.Glyph = isError ? LucideGlyph.AlertTriangle : LucideGlyph.Check;
        var accent = ParseHexColor(evt.AccentHex, ThemeBrushHelper.GetColor("AccentTealBrush", ViewModel.IsLightTheme));
        ToastIcon.Foreground = new SolidColorBrush(accent);
        FlatToastBar.BorderBrush = new SolidColorBrush(accent);

        BezierMotionSystem.ShowOsd(FlatToastBar);
        _toastHideTimer.Stop();
        _toastHideTimer.Start();
    }

    private void HideToast()
    {
        BezierMotionSystem.HideOsd(FlatToastBar);
    }

    public Task OpenMuxConfirmModal(MuxDisplayMode targetMode)
    {
        var g = ViewModel.State.General;
        if (g.MuxSwitchCapability == MuxSwitchCapability.ServiceConnecting)
        {
            ShowToast(new HardwareOsdEvent
            {
                Title = "后台硬件服务连接中",
                Subtitle = "正在连接独立硬件服务以确认本机显卡切换通道，请稍候重试",
                AccentHex = "#14B8A6"
            });
            return Task.CompletedTask;
        }

        if (g.MuxSwitchCapability == MuxSwitchCapability.ChannelNotIntegrated || g.MuxStatus == HardwareItemStatus.ViewOnly)
        {
            ShowToast(new HardwareOsdEvent
            {
                Title = "本软件暂未接入切换通道",
                Subtitle = string.IsNullOrWhiteSpace(g.MuxStatusReason)
                    ? "已识别内屏当前输出，本软件暂未接入此机型显卡切换通道（可前往原厂控制台或 BIOS 调整）"
                    : g.MuxStatusReason,
                AccentHex = "#14B8A6"
            });
            return Task.CompletedTask;
        }

        if (g.MuxSwitchCapability == MuxSwitchCapability.Unsupported || g.MuxStatus == HardwareItemStatus.Unsupported)
        {
            ShowToast(new HardwareOsdEvent
            {
                Title = "当前机型不支持",
                Subtitle = string.IsNullOrWhiteSpace(g.MuxStatusReason)
                    ? "当前机型未开放显卡直连切换通道"
                    : g.MuxStatusReason,
                AccentHex = "#F43F5E"
            });
            return Task.CompletedTask;
        }

        if ((g.MuxSwitchCapability == MuxSwitchCapability.NeedsPrivilege || g.MuxStatus == HardwareItemStatus.UnavailableRetryable) && !HasFullDiagnosticPrivilege)
        {
            OpenPrivilegeElevationModal(new PrivilegeElevationRequest(
                PrivilegeElevationReason.MuxSwitch,
                "切换显卡直连需要更高权限",
                "读取和修改主板显卡直连配置需要独立硬件服务或管理员权限",
                "当前软件未持有主板 UEFI 读写权限。开启独立接管（推荐）后将自动校验本机显卡通道并继续本次操作，或仅本次以管理员身份重启。",
                ContinueAfterTakeoverAsync: async () =>
                {
                    var latest = ViewModel.State.General;
                    var postAction = GeneralDevicesEngine.ResolveMuxSelectionAction(latest.CurrentMuxMode, latest.PendingMuxMode, targetMode);
                    if (latest.MuxSwitchCapability == MuxSwitchCapability.Available &&
                        postAction is MuxSelectionAction.SwitchToTarget or MuxSelectionAction.CancelPendingSwitch)
                    {
                        await OpenMuxConfirmModal(targetMode);
                        return;
                    }
                    if (latest.MuxSwitchCapability == MuxSwitchCapability.ChannelNotIntegrated)
                    {
                        ShowToast(new HardwareOsdEvent
                        {
                            Title = "本软件暂未接入切换通道",
                            Subtitle = "已识别内屏当前输出，本软件暂未接入此机型切换通道（可前往原厂控制台或 BIOS 调整）",
                            AccentHex = "#14B8A6"
                        });
                    }
                }));
            return Task.CompletedTask;
        }

        var action = GeneralDevicesEngine.ResolveMuxSelectionAction(g.CurrentMuxMode, g.PendingMuxMode, targetMode);
        string targetName = targetMode switch
        {
            MuxDisplayMode.DiscreteOnly => "独显直连",
            MuxDisplayMode.IntegratedOnly => "纯核显",
            _ => "混合输出"
        };
        if (action == MuxSelectionAction.AlreadyActive)
        {
            ShowToast(new HardwareOsdEvent
            {
                Title = $"当前已是{targetName}",
                Subtitle = "无需重复切换",
                AccentHex = "#14B8A6"
            });
            return Task.CompletedTask;
        }

        if (action == MuxSelectionAction.AlreadyPending)
        {
            ShowToast(new HardwareOsdEvent
            {
                Title = $"已保存重启切至{targetName}",
                Subtitle = "重新启动电脑即可生效，无需重复写入",
                AccentHex = "#14B8A6"
            });
            return Task.CompletedTask;
        }

        _pendingMuxTarget = targetMode;
        bool toDiscrete = targetMode == MuxDisplayMode.DiscreteOnly;
        bool isCancelPending = action == MuxSelectionAction.CancelPendingSwitch;
        string pendingName = g.PendingMuxMode switch
        {
            MuxDisplayMode.DiscreteOnly => "独显直连",
            MuxDisplayMode.IntegratedOnly => "纯核显",
            _ => "混合输出"
        };
        MuxModalTitle.Text = isCancelPending
            ? "撤销待重启显卡切换"
            : $"切换至{targetName}模式";
        string baseBody = isCancelPending
            ? $"当前已保存重启后切换至「{pendingName}」。确认撤销后，将把主板启动配置恢复为当前正在使用的「{targetName}」，下次开机不再切换。"
            : toDiscrete
                ? "确认切换后，系统将在下次开机时由独立显卡直接输出画面，游戏帧率更高、延迟更低。请先保存正在编辑的文档。"
                : "确认切换后，系统将在下次开机时恢复混合输出模式，日常办公更省电，大型游戏自动调用独立显卡。请先保存正在编辑的文档。";

        if (ViewModel.State.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked)
            baseBody += "\n\n提示：当前电脑处于试验性兼容模式，修改显卡输出模式会写入主板启动配置，请先确认原厂控制台支持独显直连后再操作。";

        MuxModalBody.Text = baseBody;
        BezierMotionSystem.ShowModal(MuxConfirmBackdrop, MuxConfirmPanel);
        return Task.CompletedTask;
    }

    private void MuxCancel_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(MuxConfirmBackdrop, MuxConfirmPanel);
    }

    private async void MuxConfirmOk_Click(object sender, RoutedEventArgs e)
    {
        MuxCancel_Click(sender, e);
        await ViewModel.ApplyMuxModeAsync(_pendingMuxTarget);
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
            NavigateTo(key, animate: true);
    }

    private void ToggleRail_Click(object sender, RoutedEventArgs e)
    {
        _railCollapsed = !_railCollapsed;
        NavRailColumn.Width = new GridLength(_railCollapsed ? 58 : 212);
        var vis = _railCollapsed ? Visibility.Collapsed : Visibility.Visible;
        RailFooterTextStack.Visibility = vis;
        RailQuickPrefsPanel.Visibility = vis;
        DayModeLabel.Visibility = vis;
        DarkModeLabel.Visibility = vis;
        AutoModeLabel.Visibility = vis;

        // Center hamburger button, nav icons, and live green status dot along the exact 28.5px rail center axis
        RailHeaderGrid.Padding = _railCollapsed ? new Thickness(0) : new Thickness(14, 0, 14, 0);
        CollapseRailBtn.HorizontalAlignment = _railCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;

        RailStatusFooter.Padding = _railCollapsed ? new Thickness(0, 12, 0, 12) : new Thickness(16, 10, 16, 10);
        RailStatusStack.HorizontalAlignment = _railCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        RailStatusStack.Spacing = _railCollapsed ? 0 : 10;

        Button[] navBtns = { NavBtn_overview, NavBtn_general, NavBtn_performance, NavBtn_bindings, NavBtn_lighting, NavBtn_battery, NavBtn_display, NavBtn_bluetooth, NavBtn_device };
        TextBlock[] lbls = { NavLbl_overview, NavLbl_general, NavLbl_performance, NavLbl_bindings, NavLbl_lighting, NavLbl_battery, NavLbl_display, NavLbl_bluetooth, NavLbl_device };
        var navPad = _railCollapsed ? new Thickness(20.5, 0, 0, 0) : new Thickness(18, 0, 16, 0);
        for (int i = 0; i < navBtns.Length; i++)
        {
            navBtns[i].Padding = navPad;
            ToolTipService.SetToolTip(navBtns[i], _railCollapsed ? lbls[i].Text : null);
        }

        TextBlock[] metas = { NavMeta_general, NavMeta_performance, NavMeta_bindings, NavMeta_lighting, NavMeta_battery, NavMeta_display, NavMeta_bluetooth };
        foreach (var l in lbls) l.Visibility = vis;
        foreach (var m in metas) m.Visibility = vis;
        UpdateThemeSwitcherVisuals(animate: false);
    }

    #region Auto-Update Badge & Summary Modal

    private bool _launchingUpdateInstaller;
    private UpdateStateSnapshot? _previewUpdateState;

    private UpdateStateSnapshot EffectiveUpdateState => _previewUpdateState ?? ViewModel.UpdateState;

    private void ApplyPreviewUpdateState(bool downloading = false)
    {
        _previewUpdateState = new UpdateStateSnapshot
        {
            Stage = downloading ? UpdateStage.Downloading : UpdateStage.ReadyToInstall,
            CurrentVersion = AppVersionInfo.CurrentSemVersion,
            DownloadProgressPercent = downloading ? 62 : 100,
            DownloadedBytes = downloading ? 89_000_000 : 143_548_109,
            TotalBytes = 143_548_109,
            StatusMessage = downloading ? "正在后台下载 v1.1.0 (62%)..." : "新版本 v1.1.0 已下载就绪，点击即可升级",
            Release = new UpdateReleaseInfo
            {
                TagName = "v1.1.0",
                Version = new SemVersion(1, 1, 0),
                Title = "机械革命控制台 v1.1.0",
                InstallerAssetName = "MechrevoConsole-Setup-v1.1.0-x64.exe",
                ReleaseNotes = "- 全新翡翠青极简圆形 Lucide 升级微标与柔和空心波纹动效\n- 窗口最大化、还原缩小、最小化与关闭全链路接入 GPU 贝塞尔动效\n- 支持覆盖安装与条件式卸载重装安全提醒"
            }
        };
        OnUpdateStateChanged(_previewUpdateState);
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot snap)
    {
        UpdateUpgradeBadgeVisuals(snap);
        if (UpdateModalBackdrop.Visibility == Visibility.Visible)
            RefreshUpdateModalContent(snap);
    }

    private void UpdateUpgradeBadgeVisuals(UpdateStateSnapshot snap)
    {
        bool show = snap.HasActiveUpdate;
        bool wasHidden = TitleUpgradeHost.Visibility != Visibility.Visible;
        TitleUpgradeHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            if (_badgeAmbientMode != 0)
            {
                _badgeAmbientMode = 0;
                BezierMotionSystem.StopUpdateBadgeAmbientMotion(TitleUpgradeSonarRing, TitleUpgradeIcon);
            }
            return;
        }

        bool light = ViewModel.IsLightTheme;
        bool ready = snap.Stage == UpdateStage.ReadyToInstall;
        var teal = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var tealWashStrong = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var chromeBg = ThemeBrushHelper.Get("SurfaceChromeBrush", light);

        TitleUpgradeBtn.Background = ready ? tealWashStrong : tealWash;
        TitleUpgradeBtn.BorderBrush = teal;
        TitleUpgradeIcon.Foreground = teal;
        TitleUpgradeSonarRing.Stroke = teal;
        TitleUpgradeDotCutout.Background = chromeBg;
        TitleUpgradeDot.Fill = teal;
        TitleUpgradeIcon.Glyph = ready ? LucideGlyph.ArrowUp : LucideGlyph.ArrowDown;
        TitleUpgradeBtn.Opacity = 1.0;

        if (wasHidden)
            BezierMotionSystem.AnimateUpdateBadgeEnter(TitleUpgradeHost);

        int desiredMode = ready ? 2 : 1;
        if (_badgeAmbientMode != desiredMode)
        {
            _badgeAmbientMode = desiredMode;
            BezierMotionSystem.StartUpdateBadgeAmbientMotion(TitleUpgradeSonarRing, TitleUpgradeIcon, isDownloading: !ready);
        }

        string targetVer = snap.Release?.Version.ToDisplayString() ?? "";
        string tip = snap.Stage switch
        {
            UpdateStage.Downloading => $"正在后台下载新版本 {targetVer} ({snap.DownloadProgressPercent:0}%)，点击查看详情",
            UpdateStage.Verifying => $"正在校验新版本 {targetVer} 安装包，点击查看详情",
            UpdateStage.ReadyToInstall => $"新版本 {targetVer} 已下载就绪，点击立即升级",
            _ => $"发现新版本 {targetVer}，点击查看更新详情"
        };
        ToolTipService.SetToolTip(TitleUpgradeBtn, tip);
    }

    private void TitleUpgradeBtn_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(TitleUpgradeBtn, scalePeak: 1.12f);
        OpenUpdateModal();
    }

    private void OpenUpdateModal()
    {
        var snap = EffectiveUpdateState;
        if (snap.Release is null) return;

        RefreshUpdateModalContent(snap);
        BezierMotionSystem.ShowModal(UpdateModalBackdrop, UpdateModalPanel);
    }

    private void RefreshUpdateModalContent(UpdateStateSnapshot snap)
    {
        var rel = snap.Release;
        if (rel is null) return;

        bool ready = snap.Stage == UpdateStage.ReadyToInstall && !_launchingUpdateInstaller;
        UpdateModalTitle.Text = ready ? $"新版本 {rel.Version.ToDisplayString()} 已就绪" : $"正在准备新版本 {rel.Version.ToDisplayString()}";
        UpdateModalVersionMeta.Text = $"{snap.CurrentVersion.ToDisplayString()}  →  {rel.Version.ToDisplayString()}";
        UpdateModalHeaderIcon.Glyph = ready ? LucideGlyph.ArrowUpCircle : LucideGlyph.Download;

        string formattedNotes = GitHubReleaseUpdater.FormatReleaseNotesForDisplay(rel.ReleaseNotes);
        UpdateModalNotesText.Text = string.IsNullOrWhiteSpace(formattedNotes)
            ? $"包含最新版本 {rel.Version.ToDisplayString()} 的功能更新与稳定性改进。"
            : formattedNotes;

        if (_launchingUpdateInstaller)
        {
            UpdateModalStatusText.Text = "已启动安装程序，请按系统授权与安装提示完成升级...";
            UpdateModalPercentText.Text = "";
            UpdateModalProgressBar.IsIndeterminate = true;
            UpdateInstallNowBtn.IsEnabled = false;
            UpdateInstallNowText.Text = "安装程序运行中...";
            return;
        }

        switch (snap.Stage)
        {
            case UpdateStage.ReadyToInstall:
                long readyBytes = snap.TotalBytes > 0 ? snap.TotalBytes : rel.InstallerSizeBytes;
                string sizeNote = readyBytes > 0 ? $"（{GitHubReleaseUpdater.FormatMegabytes(readyBytes)} MB）" : "";
                UpdateModalStatusText.Text = $"安装包{sizeNote}已通过 SHA-256 校验，随时可一键升级";
                UpdateModalPercentText.Text = "已就绪";
                UpdateModalProgressBar.IsIndeterminate = false;
                UpdateModalProgressBar.Value = 100;
                UpdateInstallNowBtn.IsEnabled = true;
                UpdateInstallNowText.Text = "立即安装升级";
                break;

            case UpdateStage.Verifying:
                UpdateModalStatusText.Text = "下载完成，正在进行 SHA-256 完整性校验...";
                UpdateModalPercentText.Text = "校验中";
                UpdateModalProgressBar.IsIndeterminate = true;
                UpdateInstallNowBtn.IsEnabled = false;
                UpdateInstallNowText.Text = "正在校验...";
                break;

            case UpdateStage.Downloading:
                UpdateModalStatusText.Text = snap.TotalBytes > 0
                    ? $"正在后台下载安装包 ({GitHubReleaseUpdater.FormatMegabytes(snap.DownloadedBytes)} / {GitHubReleaseUpdater.FormatMegabytes(snap.TotalBytes)} MB)..."
                    : $"正在后台下载安装包 ({GitHubReleaseUpdater.FormatMegabytes(snap.DownloadedBytes)} MB)...";
                UpdateModalPercentText.Text = $"{snap.DownloadProgressPercent:0}%";
                UpdateModalProgressBar.IsIndeterminate = snap.TotalBytes <= 0;
                UpdateModalProgressBar.Value = snap.DownloadProgressPercent;
                UpdateInstallNowBtn.IsEnabled = false;
                UpdateInstallNowText.Text = $"后台下载中 ({snap.DownloadProgressPercent:0}%)";
                break;

            default:
                UpdateModalStatusText.Text = string.IsNullOrWhiteSpace(snap.StatusMessage) ? "正在准备下载安装包..." : snap.StatusMessage;
                UpdateModalPercentText.Text = "";
                UpdateModalProgressBar.IsIndeterminate = true;
                UpdateInstallNowBtn.IsEnabled = false;
                UpdateInstallNowText.Text = "准备下载中...";
                break;
        }
    }

    private void UpdateModalLater_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.HideModal(UpdateModalBackdrop, UpdateModalPanel);
    }

    private void UpdateOpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        string url = ViewModel.UpdateState.Release?.HtmlUrl ?? AppVersionInfo.ReleasesPageUrl;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private async void UpdateInstallNow_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox) return;
        var snap = ViewModel.UpdateState;
        if (_launchingUpdateInstaller || snap.Stage != UpdateStage.ReadyToInstall || snap.Release is null)
            return;

        _launchingUpdateInstaller = true;
        RefreshUpdateModalContent(snap);

        var (launched, cancelledUac, msg, proc) = await GitHubReleaseUpdater.LaunchVerifiedInstallerAsync(
            snap.VerifiedInstallerPath,
            snap.Release.ExpectedSha256,
            silentOverwriteMode: true);

        if (!launched || proc is null)
        {
            _launchingUpdateInstaller = false;
            RefreshUpdateModalContent(ViewModel.UpdateState);
            ShowToast(new HardwareOsdEvent
            {
                Title = cancelledUac ? "已取消安装更新" : "无法启动升级程序",
                Subtitle = msg,
                AccentHex = cancelledUac ? "#14B8A6" : "#F43F5E"
            });
            return;
        }

        // Wait asynchronously: if user cancels an Uninstall-Reinstall prompt inside Setup,
        // Setup exits quickly with non-zero and Console remains open cleanly.
        // If user confirms / overwrite proceeds, Setup's PrepareToInstall stops old Console & launches the new one.
        try
        {
            using (proc)
            {
                await proc.WaitForExitAsync();
            }
            _launchingUpdateInstaller = false;
            RefreshUpdateModalContent(ViewModel.UpdateState);
            ShowToast(new HardwareOsdEvent
            {
                Title = "安装程序已退出",
                Subtitle = "如需继续升级，可随时再次点击左上角升级图标",
                AccentHex = "#14B8A6"
            });
        }
        catch
        {
            _launchingUpdateInstaller = false;
            RefreshUpdateModalContent(ViewModel.UpdateState);
        }
    }

    #endregion

    private void RootShell_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if (ViewModel.IsHardwareLocked)
        {
            if (ViewModel.IsExperimentalReadOnlyLocked && e.Key == VirtualKey.K && ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                OpenCommandPalette();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Escape)
            {
                if (DiagPrivilegeBackdrop.Visibility == Visibility.Visible)
                {
                    DiagPrivilegeDismiss_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                }
                if (CommandPaletteBackdrop.Visibility == Visibility.Visible)
                {
                    CloseCommandPalette();
                    e.Handled = true;
                    return;
                }
                if (ExitHandoffFailBackdrop.Visibility == Visibility.Visible)
                {
                    ExitHandoffCancel_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                }
                if (UpdateModalBackdrop.Visibility == Visibility.Visible)
                {
                    UpdateModalLater_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                }
                if (UnsupportedCompatBackdrop.Visibility == Visibility.Visible)
                {
                    UnsupportedCancel_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
            }
            return;
        }

        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
        if (e.Key == VirtualKey.K && ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            OpenCommandPalette();
            e.Handled = true;
        }
        else if (alt.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            switch (e.Key)
            {
                case VirtualKey.Number1: NavigateTo("overview"); e.Handled = true; break;
                case VirtualKey.Number2: NavigateTo("general"); e.Handled = true; break;
                case VirtualKey.Number3: NavigateTo("performance"); e.Handled = true; break;
                case VirtualKey.Number4: NavigateTo("bindings"); e.Handled = true; break;
                case VirtualKey.Number5: NavigateTo("lighting"); e.Handled = true; break;
                case VirtualKey.Number6: NavigateTo("battery"); e.Handled = true; break;
                case VirtualKey.Number7: NavigateTo("display"); e.Handled = true; break;
                case VirtualKey.Number8: NavigateTo("bluetooth"); e.Handled = true; break;
                case VirtualKey.Number9: NavigateTo("device"); e.Handled = true; break;
                case VirtualKey.T: CycleCollapsedTheme(); e.Handled = true; break;
            }
        }
        else if (e.Key == VirtualKey.Escape)
        {
            if (PageContentHost.Content is BluetoothPage btPage && btPage.TryCloseModalOnEscape()) { e.Handled = true; return; }
            if (PageContentHost.Content is AppBindingsPage bindPage && bindPage.TryCloseModalOnEscape()) { e.Handled = true; return; }
            if (DiagPrivilegeBackdrop.Visibility == Visibility.Visible) { DiagPrivilegeDismiss_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
            if (ExitHandoffFailBackdrop.Visibility == Visibility.Visible) { ExitHandoffCancel_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
            if (CommandPaletteBackdrop.Visibility == Visibility.Visible) CloseCommandPalette();
            if (MuxConfirmBackdrop.Visibility == Visibility.Visible) MuxCancel_Click(this, new RoutedEventArgs());
            if (CloseConfirmBackdrop.Visibility == Visibility.Visible) CloseConfirmCancel_Click(this, new RoutedEventArgs());
            if (UpdateModalBackdrop.Visibility == Visibility.Visible) UpdateModalLater_Click(this, new RoutedEventArgs());
            if (DriverGuideBackdrop.Visibility == Visibility.Visible) DriverGuideClose_Click(this, new RoutedEventArgs());
        }
    }

    private void OpenCommandPalette_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

    private void OpenCommandPalette()
    {
        if (ViewModel.IsHardwareLocked && !ViewModel.IsExperimentalReadOnlyLocked) return;
        _allCommands = ViewModel.BuildCommandCatalog();
        CommandSearchBox.Text = "";
        CommandResultsList.ItemsSource = _allCommands;
        BezierMotionSystem.ShowModal(CommandPaletteBackdrop, CommandPalettePanel);
        CommandSearchBox.Focus(FocusState.Programmatic);
    }

    private void CloseCommandPalette()
    {
        BezierMotionSystem.HideModal(CommandPaletteBackdrop, CommandPalettePanel);
    }

    private void CommandSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = CommandSearchBox.Text.Trim();
        CommandResultsList.ItemsSource = string.IsNullOrEmpty(q)
            ? _allCommands
            : _allCommands.Where(c =>
                c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Category.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void CommandSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && CommandResultsList.ItemsSource is IEnumerable<CommandPaletteItem> list)
        {
            var first = list.FirstOrDefault();
            if (first is not null) ExecuteCommandItem(first);
        }
        else if (e.Key == VirtualKey.Escape)
            CloseCommandPalette();
    }

    private void CommandResultsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CommandPaletteItem item) ExecuteCommandItem(item);
    }

    private void ExecuteCommandItem(CommandPaletteItem item)
    {
        CloseCommandPalette();
        item.Execute();
    }

    private void CommandPaletteBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseCommandPalette();
    private void StopPropagation_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private static Color ParseHexColor(string hex, Color fallback)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            return Color.FromArgb(255, r, g, b);
        return fallback;
    }

    #endregion
}

using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;

namespace Mechrevo.TrayOsd;

/// <summary>
/// Zero-injection, per-pixel alpha layered taskbar widget (WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST).
/// Draws crisp anti-aliased device SVGs + battery readouts directly onto the Windows taskbar with true transparency,
/// per-chip hover highlighting &amp; tooltips, left-click exact-icon anchoring, and right-click live style menu.
/// </summary>
internal sealed class TaskbarBluetoothWidgetForm : Form
{
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int CX, CY; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private readonly ToolTip _toolTip;
    private readonly System.Windows.Forms.Timer _pulseTimer;
    private readonly Font _menuFont = new("Microsoft YaHei UI", 9f, FontStyle.Regular);
    private ContextMenuStrip? _activeContextMenu;

    private IReadOnlyList<BluetoothDeviceSnapshot> _visibleDevices = Array.Empty<BluetoothDeviceSnapshot>();
    private int _overflowCount;
    private TaskbarBluetoothSettings _settings = new();
    private bool _isLightTaskbar;
    private float _dpiScale = 1.0f;
    private IReadOnlyList<TaskbarChipLayout> _chips = Array.Empty<TaskbarChipLayout>();
    private int _hoveredIndex = -1;
    private int _activeChipIndex = -1;
    private string _lastTipText = "";
    private int _currentX;
    private int _currentY;
    private int _currentW = 60;
    private int _currentH = 36;
    private double _pulseRad;
    private bool _isShown;

    public event Action<int, ScreenRect>? ChipLeftClicked;
    public event Action<TaskbarBluetoothBatteryStyle>? StyleSelected;
    public event Action? RefreshRequested;
    public event Action? OpenBluetoothPageRequested;
    public event Action? HideWidgetRequested;

    public int RenderedWidth => _currentW;
    public int RenderedHeight => _currentH;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    public TaskbarBluetoothWidgetForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Size = new Size(60, 36);
        Cursor = Cursors.Hand;

        _toolTip = new ToolTip
        {
            InitialDelay = 360,
            ReshowDelay = 120,
            AutoPopDelay = 5000,
            ShowAlways = true
        };

        // Low-overhead 120ms pulse timer that ONLY runs when visible AND at least one visible device is charging
        _pulseTimer = new System.Windows.Forms.Timer { Interval = 120 };
        _pulseTimer.Tick += (_, _) =>
        {
            _pulseRad += 0.28;
            if (_pulseRad > Math.PI * 2) _pulseRad -= Math.PI * 2;
            RedrawLayeredSurface();
        };

        // Force HWND creation early so exclusions & UpdateLayeredWindow work smoothly
        _ = Handle;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = new IntPtr(MA_NOACTIVATE);
            return;
        }
        base.WndProc(ref m);
    }

    public Size MeasureAndPrepare(
        IReadOnlyList<BluetoothDeviceSnapshot> visibleDevices,
        int overflowCount,
        TaskbarBluetoothSettings settings,
        bool isLightTaskbar,
        float dpiScale)
    {
        _visibleDevices = visibleDevices;
        _overflowCount = overflowCount;
        _settings = settings.Normalized();
        _isLightTaskbar = isLightTaskbar;
        _dpiScale = Math.Clamp(dpiScale, 1.0f, 3.0f);

        if (_hoveredIndex >= _visibleDevices.Count + (_overflowCount > 0 ? 1 : 0))
            _hoveredIndex = -1;
        if (_activeChipIndex >= _visibleDevices.Count + (_overflowCount > 0 ? 1 : 0))
            _activeChipIndex = -1;

        var res = RenderCurrentBitmap();
        using (res.Bitmap)
        {
            _chips = res.Chips;
            _currentW = res.Bitmap.Width;
            _currentH = res.Bitmap.Height;
        }
        return new Size(_currentW, _currentH);
    }

    public void ShowAt(int x, int y)
    {
        _currentX = x;
        _currentY = y;

        RedrawLayeredSurface();

        if (!_isShown)
        {
            _isShown = true;
            ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
        }
        SetWindowPos(Handle, HWND_TOPMOST, _currentX, _currentY, _currentW, _currentH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        UpdatePulseTimerState();
    }

    public void EnsureTopMostZOrder(IntPtr shellTrayHwnd = default)
    {
        if (!_isShown || !IsHandleCreated) return;
        const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;

        // If Windows 11 raised Shell_TrayWnd above our layered strip (e.g. after clicking taskbar/tray),
        // demote-then-promote once so DWM reliably restores our strip above the taskbar without stealing focus.
        if (shellTrayHwnd != IntPtr.Zero &&
            !TaskbarProbeHelper.IsTaskbarForeground(shellTrayHwnd) &&
            TaskbarProbeHelper.IsWindowCoveredByTaskbar(Handle, shellTrayHwnd))
        {
            SetWindowPos(Handle, HWND_NOTOPMOST, _currentX, _currentY, _currentW, _currentH, flags);
        }

        SetWindowPos(Handle, HWND_TOPMOST, _currentX, _currentY, _currentW, _currentH, flags);
    }

    public void HideWidget()
    {
        if (!_isShown) return;
        _isShown = false;
        _hoveredIndex = -1;
        _activeChipIndex = -1;
        _pulseTimer.Stop();
        _toolTip.Hide(this);
        ShowWindow(Handle, 0); // SW_HIDE
    }

    public void SetActiveChipIndex(int index)
    {
        if (_activeChipIndex == index) return;
        _activeChipIndex = index;
        if (_isShown) RedrawLayeredSurface();
    }

    private void UpdatePulseTimerState()
    {
        bool anyCharging = _isShown && _visibleDevices.Any(d => d.IsCharging);
        if (anyCharging && !_pulseTimer.Enabled)
            _pulseTimer.Start();
        else if (!anyCharging && _pulseTimer.Enabled)
            _pulseTimer.Stop();
    }

    private TaskbarWidgetRenderResult RenderCurrentBitmap()
    {
        float pulse = _visibleDevices.Any(d => d.IsCharging)
            ? 0.72f + 0.28f * (0.5f + 0.5f * (float)Math.Sin(_pulseRad))
            : 1.0f;

        return TaskbarBluetoothRenderer.RenderTaskbarStrip(
            _visibleDevices,
            _overflowCount,
            _settings,
            _isLightTaskbar,
            _dpiScale,
            _hoveredIndex,
            _activeChipIndex,
            pulse);
    }

    private void RedrawLayeredSurface()
    {
        if (!IsHandleCreated) return;
        var res = RenderCurrentBitmap();
        _chips = res.Chips;
        _currentW = res.Bitmap.Width;
        _currentH = res.Bitmap.Height;

        using (res.Bitmap)
        {
            ApplyBitmapToLayeredWindow(res.Bitmap, _currentX, _currentY);
        }
    }

    private void ApplyBitmapToLayeredWindow(Bitmap bmp, int x, int y)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var size = new SIZE { CX = bmp.Width, CY = bmp.Height };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var ptDst = new POINT { X = x, Y = y };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(Handle, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hit = HitTestChip(e.Location);
        if (hit != _hoveredIndex)
        {
            _hoveredIndex = hit;
            RedrawLayeredSurface();
            UpdateHoverTooltip(hit);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            _lastTipText = "";
            _toolTip.SetToolTip(this, "");
            RedrawLayeredSurface();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = HitTestChip(e.Location);
        if (e.Button == MouseButtons.Left)
        {
            if (hit < 0 && _chips.Count > 0) hit = 0;
            if (hit >= 0 && hit < _chips.Count)
            {
                var r = _chips[hit].LocalRect;
                var screenRect = ScreenRect.FromBounds(_currentX + r.X, _currentY + r.Y, r.Width, r.Height);
                ChipLeftClicked?.Invoke(hit, screenRect);
            }
        }
        else if (e.Button == MouseButtons.Right)
        {
            ShowQuickStyleContextMenu(Cursor.Position);
        }
    }

    public void ShowQuickStyleContextMenu(Point screenPos)
    {
        var previousMenu = _activeContextMenu;
        _activeContextMenu = null;
        if (previousMenu is not null && !previousMenu.IsDisposed)
        {
            previousMenu.Close();
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() => { if (!previousMenu.IsDisposed) previousMenu.Dispose(); });
        }

        var pal = TaskbarBluetoothRenderer.GetPalette(_isLightTaskbar);
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
            BackColor = pal.FlyoutChrome,
            ForeColor = pal.TextPrimary,
            Font = _menuFont,
            Renderer = new FlatMenuRenderer(pal)
        };

        var header = new ToolStripMenuItem("电量显示样式") { Enabled = false };
        menu.Items.Add(header);

        foreach (var style in Enum.GetValues<TaskbarBluetoothBatteryStyle>())
        {
            var captured = style;
            var item = new ToolStripMenuItem(TaskbarBluetoothGeometry.GetStyleDisplayName(style))
            {
                Checked = _settings.Style == style
            };
            item.Click += (_, _) => StyleSelected?.Invoke(captured);
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("立即刷新电量", null, (_, _) => RefreshRequested?.Invoke());
        menu.Items.Add("打开无线外设页", null, (_, _) => OpenBluetoothPageRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("隐藏任务栏外设电量", null, (_, _) => HideWidgetRequested?.Invoke());

        // Defer disposal until after WinForms ToolStripDropDown.SetVisibleCore(false) unwinds;
        // synchronous Dispose() inside Closed throws ObjectDisposedException on item click.
        menu.Closed += (_, _) =>
        {
            if (IsHandleCreated && !IsDisposed)
            {
                BeginInvoke(() =>
                {
                    if (ReferenceEquals(_activeContextMenu, menu))
                        _activeContextMenu = null;
                    if (!menu.IsDisposed)
                        menu.Dispose();
                });
            }
        };

        _activeContextMenu = menu;
        menu.Show(screenPos);
    }

    private int HitTestChip(Point localPt)
    {
        for (int i = 0; i < _chips.Count; i++)
        {
            if (_chips[i].LocalRect.Contains(localPt))
                return i;
        }
        return -1;
    }

    private void UpdateHoverTooltip(int hitIndex)
    {
        string tip = "";
        if (hitIndex >= 0 && hitIndex < _chips.Count)
        {
            var chip = _chips[hitIndex];
            if (chip.IsOverflowPill)
            {
                tip = $"还有 {chip.OverflowCount} 台在线无线外设，点击查看全部";
            }
            else if (chip.Device is not null)
            {
                var d = chip.Device;
                string proto = BluetoothDeviceClassifier.GetShortProtocolBadge(d.Transport);
                string bat = d.BatteryPercent.HasValue
                    ? $"{d.BatteryPercent.Value}%{(d.IsCharging ? "（充电中）" : "")}"
                    : (d.EffectiveConnectionState == WirelessConnectionState.ReceiverPresent ? "接收器已接入（暂不支持电量）" : "电量暂未上报");
                tip = string.IsNullOrEmpty(proto) ? $"{d.Name} - {bat}" : $"{d.Name} ({proto}) - {bat}";
            }
        }
        if (!string.Equals(tip, _lastTipText, StringComparison.Ordinal))
        {
            _lastTipText = tip;
            _toolTip.SetToolTip(this, tip);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pulseTimer.Stop();
            _pulseTimer.Dispose();
            if (_activeContextMenu is not null && !_activeContextMenu.IsDisposed)
                _activeContextMenu.Dispose();
            _activeContextMenu = null;
            _menuFont.Dispose();
            _toolTip.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class FlatMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly TaskbarBluetoothRenderer.ThemePalette _pal;

    public FlatMenuRenderer(TaskbarBluetoothRenderer.ThemePalette pal) : base(new FlatColorTable(pal))
    {
        _pal = pal;
        RoundedEdges = false;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? _pal.TextPrimary : _pal.TextSub;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (e.Item.Selected && e.Item.Enabled)
        {
            using var br = new SolidBrush(_pal.AccentTealWash);
            e.Graphics.FillRectangle(br, new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2));
        }
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        using var br = new SolidBrush(_pal.AccentTeal);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        e.Graphics.FillEllipse(br, r.X + 4, r.Y + 4, 7, 7);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(_pal.FlyoutBorder, 1f);
        int y = e.Item.Height / 2;
        e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
    }

    private sealed class FlatColorTable : ProfessionalColorTable
    {
        private readonly TaskbarBluetoothRenderer.ThemePalette _p;
        public FlatColorTable(TaskbarBluetoothRenderer.ThemePalette p) => _p = p;
        public override Color ToolStripDropDownBackground => _p.FlyoutChrome;
        public override Color MenuBorder => _p.FlyoutBorderStrong;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => _p.AccentTealWash;
        public override Color ImageMarginGradientBegin => _p.FlyoutChrome;
        public override Color ImageMarginGradientMiddle => _p.FlyoutChrome;
        public override Color ImageMarginGradientEnd => _p.FlyoutChrome;
    }
}

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;

namespace Mechrevo.TrayOsd;

/// <summary>
/// Architectural Flat (Zero-Card) quick battery flyout anchored horizontally centered
/// directly above the clicked Bluetooth taskbar icon (with automatic monitor edge clamping).
/// </summary>
internal sealed class TaskbarBluetoothFlyoutForm : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private IReadOnlyList<BluetoothDeviceSnapshot> _devices = Array.Empty<BluetoothDeviceSnapshot>();
    private TaskbarBluetoothSettings _settings = new();
    private bool _isLight;
    private float _dpiScale = 1.0f;
    private int _pointerOffsetX = 160;
    private bool _placedAboveTaskbar = true;
    private int _scrollOffsetPx;
    private int _maxScrollPx;

    private Rectangle _refreshBtnRect;
    private Rectangle _closeBtnRect;
    private Rectangle _styleBtnRect;
    private Rectangle _openPageBtnRect;
    private Rectangle _listViewportRect;
    private string _hoveredZone = "";

    private readonly System.Windows.Forms.Timer _enterTimer;
    private DateTime _enterStartUtc;
    private int _targetTop;
    private int _enterOffsetPx;

    public DateTime LastDeactivatedUtc { get; private set; } = DateTime.MinValue;
    public int AnchoredChipIndex { get; private set; } = -1;

    public event Action? RefreshRequested;
    public event Action<Point>? StyleMenuRequested;
    public event Action? OpenBluetoothPageRequested;
    public event Action? FlyoutDismissed;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
            return cp;
        }
    }

    public TaskbarBluetoothFlyoutForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Size = new Size(340, 260);

        _enterTimer = new System.Windows.Forms.Timer { Interval = 8 };
        _enterTimer.Tick += OnEnterTick;
    }

    private void OnEnterTick(object? sender, EventArgs e)
    {
        double t = Math.Clamp((DateTime.UtcNow - _enterStartUtc).TotalMilliseconds / 150.0, 0.0, 1.0);
        double inv = 1.0 - t;
        double eased = 1.0 - inv * inv * inv;
        Opacity = eased;
        Top = _targetTop + (int)Math.Round((1.0 - eased) * _enterOffsetPx);
        if (t >= 1.0)
        {
            Opacity = 1.0;
            Top = _targetTop;
            _enterTimer.Stop();
        }
    }

    private void HideImmediate()
    {
        _enterTimer.Stop();
        Opacity = 1.0;
        Hide();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int pref = DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    public void ShowCenteredAboveIcon(
        int chipIndex,
        ScreenRect clickedIconRect,
        ScreenRect taskbarRect,
        ScreenRect monitorRect,
        IReadOnlyList<BluetoothDeviceSnapshot> connectedDevices,
        TaskbarBluetoothSettings settings,
        bool isLight,
        float dpiScale)
    {
        AnchoredChipIndex = chipIndex;
        _devices = connectedDevices;
        _settings = settings.Normalized();
        _isLight = isLight;
        _dpiScale = Math.Clamp(dpiScale, 1.0f, 3.0f);
        _scrollOffsetPx = 0;

        int width = (int)Math.Round(344 * _dpiScale);
        int height = ComputeDesiredHeight(out int contentHeight);
        int maxH = Math.Min((int)Math.Round(460 * _dpiScale), Math.Max(220, monitorRect.Height - taskbarRect.Height - 40));
        int finalH = Math.Min(height, maxH);

        int headerH = (int)Math.Round(42 * _dpiScale);
        int footerH = (int)Math.Round(38 * _dpiScale);
        int viewportH = Math.Max(48, finalH - headerH - footerH);
        _maxScrollPx = Math.Max(0, contentHeight - viewportH);

        var placement = TaskbarBluetoothGeometry.ComputeFlyoutPlacement(
            clickedIconRect,
            taskbarRect,
            monitorRect,
            width,
            finalH,
            edgeMarginPx: (int)Math.Round(8 * _dpiScale),
            verticalGapPx: (int)Math.Round(8 * _dpiScale));

        _pointerOffsetX = placement.PointerCenterOffsetX;
        _placedAboveTaskbar = placement.PlacedAboveTaskbar;

        _targetTop = placement.Bounds.Top;
        _enterOffsetPx = _placedAboveTaskbar ? (int)Math.Round(10 * _dpiScale) : -(int)Math.Round(10 * _dpiScale);

        bool wasVisible = Visible;
        Bounds = new Rectangle(placement.Bounds.Left, wasVisible ? _targetTop : _targetTop + _enterOffsetPx, placement.Bounds.Width, placement.Bounds.Height);
        UpdateHitRects();

        if (!wasVisible)
        {
            Opacity = 0.0;
            _enterStartUtc = DateTime.UtcNow;
            Show();
            _enterTimer.Start();
        }
        Activate();
        Invalidate();
    }

    public void UpdateDevicesIfVisible(
        IReadOnlyList<BluetoothDeviceSnapshot> connectedDevices,
        TaskbarBluetoothSettings settings,
        bool isLight)
    {
        _devices = connectedDevices;
        _settings = settings.Normalized();
        _isLight = isLight;
        if (!Visible) return;
        Invalidate();
    }

    private int ComputeDesiredHeight(out int listContentHeight)
    {
        float sc = _dpiScale;
        int headerH = (int)Math.Round(42 * sc);
        int footerH = (int)Math.Round(38 * sc);

        if (_devices.Count == 0)
        {
            listContentHeight = (int)Math.Round(88 * sc);
            return headerH + listContentHeight + footerH;
        }

        int total = 0;
        foreach (var d in _devices)
        {
            total += (int)Math.Round((d.BatteryCells.Count >= 2 ? 96 : 62) * sc);
        }
        listContentHeight = total;
        return headerH + total + footerH;
    }

    private void UpdateHitRects()
    {
        float sc = _dpiScale;
        int headerH = (int)Math.Round(42 * sc);
        int footerH = (int)Math.Round(38 * sc);
        int btnSz = (int)Math.Round(26 * sc);
        int btnY = (headerH - btnSz) / 2;

        _closeBtnRect = new Rectangle(Width - (int)Math.Round(10 * sc) - btnSz, btnY, btnSz, btnSz);
        _refreshBtnRect = new Rectangle(_closeBtnRect.Left - (int)Math.Round(4 * sc) - btnSz, btnY, btnSz, btnSz);
        _listViewportRect = new Rectangle(1, headerH, Math.Max(1, Width - 2), Math.Max(1, Height - headerH - footerH));

        int halfW = Width / 2;
        _styleBtnRect = new Rectangle(1, Height - footerH, halfW - 1, footerH - 1);
        _openPageBtnRect = new Rectangle(halfW, Height - footerH, Width - halfW - 1, footerH - 1);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateHitRects();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        LastDeactivatedUtc = DateTime.UtcNow;
        if (Visible)
        {
            HideImmediate();
            FlyoutDismissed?.Invoke();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            HideImmediate();
            FlyoutDismissed?.Invoke();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_maxScrollPx <= 0) return;
        int step = (int)Math.Round(36 * _dpiScale);
        _scrollOffsetPx = Math.Clamp(_scrollOffsetPx - (e.Delta > 0 ? step : -step), 0, _maxScrollPx);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        string next = "";
        if (_refreshBtnRect.Contains(e.Location)) next = "refresh";
        else if (_closeBtnRect.Contains(e.Location)) next = "close";
        else if (_styleBtnRect.Contains(e.Location)) next = "style";
        else if (_openPageBtnRect.Contains(e.Location)) next = "open";

        Cursor = string.IsNullOrEmpty(next) ? Cursors.Default : Cursors.Hand;
        if (next != _hoveredZone)
        {
            _hoveredZone = next;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!string.IsNullOrEmpty(_hoveredZone))
        {
            _hoveredZone = "";
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;

        if (_refreshBtnRect.Contains(e.Location))
        {
            RefreshRequested?.Invoke();
        }
        else if (_closeBtnRect.Contains(e.Location))
        {
            HideImmediate();
            FlyoutDismissed?.Invoke();
        }
        else if (_styleBtnRect.Contains(e.Location))
        {
            var pt = PointToScreen(new Point(_styleBtnRect.Left, _styleBtnRect.Top));
            StyleMenuRequested?.Invoke(pt);
        }
        else if (_openPageBtnRect.Contains(e.Location))
        {
            HideImmediate();
            FlyoutDismissed?.Invoke();
            OpenBluetoothPageRequested?.Invoke();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        TaskbarBluetoothRenderer.ConfigureGraphics(g);
        var pal = TaskbarBluetoothRenderer.GetPalette(_isLight);
        float sc = _dpiScale;
        int headerH = (int)Math.Round(42 * sc);
        int footerH = (int)Math.Round(38 * sc);

        g.Clear(pal.FlyoutBg);

        // 1. Header Band
        using (var chromeBr = new SolidBrush(pal.FlyoutChrome))
            g.FillRectangle(chromeBr, 0, 0, Width, headerH);

        float padX = 14f * sc;
        TaskbarBluetoothRenderer.DrawMiniDeviceIcon(
            g,
            BluetoothDeviceCategory.Generic,
            new RectangleF(padX, (headerH - 14f * sc) / 2f, 14f * sc, 14f * sc),
            pal.AccentTeal,
            sc);

        using var titleFont = new Font("Microsoft YaHei UI", 12.5f * sc, FontStyle.Bold, GraphicsUnit.Pixel);
        using var subFont = new Font("Microsoft YaHei UI", 10.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var monoFont = TaskbarBluetoothRenderer.CreateMonoFont(11f * sc, FontStyle.Bold);
        using var smallMonoFont = TaskbarBluetoothRenderer.CreateMonoFont(10f * sc, FontStyle.Bold);
        using var txtBr = new SolidBrush(pal.TextPrimary);
        using var subBr = new SolidBrush(pal.TextSub);
        using var tealBr = new SolidBrush(pal.AccentTeal);
        using var borderPen = new Pen(pal.FlyoutBorder, 1f);
        using var strongBorderPen = new Pen(pal.FlyoutBorderStrong, 1f);

        float titleX = padX + 19f * sc;
        TaskbarBluetoothRenderer.DrawLeftCenteredText(g, "无线外设电量", titleFont, txtBr, titleX, headerH / 2f);

        // Count Pill
        string countLabel = $"{_devices.Count} 在线";
        var countSz = TaskbarBluetoothRenderer.MeasureTextTight(g, countLabel, smallMonoFont);
        float pillW = countSz.Width + 10f * sc;
        float pillH = 18f * sc;
        float pillX = titleX + TaskbarBluetoothRenderer.MeasureTextTight(g, "无线外设电量", titleFont).Width + 8f * sc;
        float pillY = (headerH - pillH) / 2f;
        using (var pillPath = TaskbarBluetoothRenderer.CreateRoundedRectPath(new RectangleF(pillX, pillY, pillW, pillH), 3f * sc))
        using (var pillBg = new SolidBrush(pal.AccentTealWash))
            g.FillPath(pillBg, pillPath);
        TaskbarBluetoothRenderer.DrawCenteredText(g, countLabel, smallMonoFont, tealBr, new RectangleF(pillX, pillY, pillW, pillH));

        // Header Refresh & Close Icon Buttons
        DrawHeaderActionIcon(g, _refreshBtnRect, isClose: false, hovered: _hoveredZone == "refresh", pal, sc);
        DrawHeaderActionIcon(g, _closeBtnRect, isClose: true, hovered: _hoveredZone == "close", pal, sc);

        g.DrawLine(borderPen, 0, headerH - 1, Width, headerH - 1);

        // 2. Device Rows Viewport
        var savedClip = g.Save();
        g.SetClip(_listViewportRect);

        if (_devices.Count == 0)
        {
            TaskbarBluetoothRenderer.DrawCenteredText(g, "当前暂无在线的无线外设", subFont, subBr, _listViewportRect);
        }
        else
        {
            int curY = _listViewportRect.Top - _scrollOffsetPx;
            foreach (var dev in _devices)
            {
                bool hasCells = dev.BatteryCells.Count >= 2;
                int rowH = (int)Math.Round((hasCells ? 96 : 62) * sc);
                DrawDeviceRow(g, dev, new Rectangle(1, curY, Width - 2, rowH), pal, titleFont, subFont, monoFont, smallMonoFont, sc);
                curY += rowH;
            }
        }
        g.Restore(savedClip);

        // 3. Footer 2-Column Flush Action Bar
        int footerTop = Height - footerH;
        using (var chromeBr = new SolidBrush(pal.FlyoutChrome))
            g.FillRectangle(chromeBr, 0, footerTop, Width, footerH);

        if (_hoveredZone == "style")
        {
            using var hb = new SolidBrush(pal.HoverBg);
            g.FillRectangle(hb, _styleBtnRect);
        }
        else if (_hoveredZone == "open")
        {
            using var hb = new SolidBrush(pal.HoverBg);
            g.FillRectangle(hb, _openPageBtnRect);
        }

        g.DrawLine(borderPen, 0, footerTop, Width, footerTop);
        g.DrawLine(borderPen, Width / 2, footerTop, Width / 2, Height);

        using var footerFont = new Font("Microsoft YaHei UI", 11.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var footerBoldFont = new Font("Microsoft YaHei UI", 11.5f * sc, FontStyle.Bold, GraphicsUnit.Pixel);
        TaskbarBluetoothRenderer.DrawCenteredText(g, "切换显示样式", footerFont, subBr, _styleBtnRect);

        const string openLabel = "打开无线外设页";
        var openSz = TaskbarBluetoothRenderer.MeasureTextTight(g, openLabel, footerBoldFont);
        float arrowSz = 8f * sc;
        float arrowGap = 5f * sc;
        float totalOpenW = openSz.Width + arrowGap + arrowSz;
        float openStartX = _openPageBtnRect.X + (_openPageBtnRect.Width - totalOpenW) / 2f;
        float openMidY = _openPageBtnRect.Y + _openPageBtnRect.Height / 2f;
        TaskbarBluetoothRenderer.DrawLeftCenteredText(g, openLabel, footerBoldFont, tealBr, openStartX, openMidY);

        float ax = openStartX + openSz.Width + arrowGap;
        float ay = openMidY - arrowSz / 2f;
        using (var arrowPen = new Pen(pal.AccentTeal, Math.Max(1.3f, 1.55f * sc))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        })
        {
            g.DrawLine(arrowPen, ax, ay + arrowSz, ax + arrowSz, ay);
            g.DrawLine(arrowPen, ax + arrowSz * 0.25f, ay, ax + arrowSz, ay);
            g.DrawLine(arrowPen, ax + arrowSz, ay, ax + arrowSz, ay + arrowSz * 0.75f);
        }

        // 4. Crisp 1px Architectural Outer Frame + Subtle Clicked-Icon Center Anchor Tick!
        g.DrawRectangle(strongBorderPen, 0, 0, Width - 1, Height - 1);

        int tickW = (int)Math.Round(30 * sc);
        int tickX = Math.Clamp(_pointerOffsetX - tickW / 2, 10, Math.Max(10, Width - tickW - 10));
        int tickY = _placedAboveTaskbar ? Height - 2 : 0;
        using (var tickBr = new SolidBrush(pal.AccentTeal))
            g.FillRectangle(tickBr, tickX, tickY, tickW, 2);
    }

    private void DrawDeviceRow(
        Graphics g,
        BluetoothDeviceSnapshot dev,
        Rectangle rowRect,
        TaskbarBluetoothRenderer.ThemePalette pal,
        Font titleFont,
        Font subFont,
        Font monoFont,
        Font smallMonoFont,
        float sc)
    {
        int lowTh = _settings.LowBatteryThresholdPercent;
        Color semCol = dev.BatteryPercent.HasValue
            ? TaskbarBluetoothRenderer.GetSemanticColor(dev.BatteryPercent, dev.IsCharging, lowTh, pal)
            : pal.TextSub;

        float padX = 14f * sc;
        float topPartH = 62f * sc;
        float cy = rowRect.Top + topPartH / 2f;

        // Device Icon Box (Zero-Card 1px bordered square)
        float boxSz = 30f * sc;
        var boxRect = new RectangleF(padX, cy - boxSz / 2f, boxSz, boxSz);
        using (var boxBg = new SolidBrush(pal.FlyoutSubtle))
            g.FillRectangle(boxBg, boxRect);
        using (var boxPen = new Pen(pal.FlyoutBorderStrong, 1f))
            g.DrawRectangle(boxPen, boxRect.X, boxRect.Y, boxRect.Width, boxRect.Height);

        float icoSz = 16f * sc;
        TaskbarBluetoothRenderer.DrawMiniDeviceIcon(
            g,
            dev.Category,
            new RectangleF(boxRect.X + (boxSz - icoSz) / 2f, boxRect.Y + (boxSz - icoSz) / 2f, icoSz, icoSz),
            semCol,
            sc);

        // Right Battery Readout + Micro Bar
        float rightAreaW = 72f * sc;
        float rightEdge = rowRect.Right - padX;
        float textLeft = boxRect.Right + 10f * sc;
        float textMaxW = Math.Max(80f, rightEdge - rightAreaW - textLeft - 8f * sc);

        // Device Name + Sub Status
        using (var nameBr = new SolidBrush(pal.TextPrimary))
        using (var subBr = new SolidBrush(pal.TextSub))
        using (var trimSf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString(dev.Name, titleFont, nameBr, new RectangleF(textLeft, cy - 15f * sc, textMaxW, 18f * sc), trimSf);
            string protoTag = BluetoothDeviceClassifier.GetShortProtocolBadge(dev.Transport);
            string stateLabel = dev.EffectiveConnectionState == WirelessConnectionState.ReceiverPresent
                ? "接收器已接入"
                : (dev.IsCharging ? "充电中" : "已连接");
            string sub = string.IsNullOrEmpty(protoTag)
                ? $"{dev.CategoryLabel} / {stateLabel}"
                : $"{dev.CategoryLabel} / {protoTag} / {stateLabel}";
            g.DrawString(sub, subFont, subBr, new RectangleF(textLeft, cy + 3f * sc, textMaxW, 16f * sc), trimSf);
        }

        // Right side battery % and progress bar
        if (dev.BatteryPercent.HasValue)
        {
            int pct = Math.Clamp(dev.BatteryPercent.Value, 0, 100);
            string pctTxt = $"{pct}%";
            var pctSz = TaskbarBluetoothRenderer.MeasureTextTight(g, pctTxt, monoFont);
            float txtX = rightEdge - pctSz.Width;
            if (dev.IsCharging)
            {
                TaskbarBluetoothRenderer.DrawMiniBolt(g, txtX - 11f * sc, cy - 11f * sc, 9.5f * sc, pal.AccentGreen);
            }
            using (var pctBr = new SolidBrush(semCol))
                TaskbarBluetoothRenderer.DrawLeftCenteredText(g, pctTxt, monoFont, pctBr, txtX, cy - 6f * sc);

            float barW = 54f * sc;
            float barH = 3.5f * sc;
            float barX = rightEdge - barW;
            float barY = cy + 6.5f * sc;
            using (var trk = TaskbarBluetoothRenderer.CreateRoundedRectPath(new RectangleF(barX, barY, barW, barH), barH / 2f))
            using (var trkBr = new SolidBrush(pal.Track))
                g.FillPath(trkBr, trk);

            if (pct > 0)
            {
                float fw = Math.Max(barH, barW * (pct / 100f));
                using var fill = TaskbarBluetoothRenderer.CreateRoundedRectPath(new RectangleF(barX, barY, fw, barH), barH / 2f);
                using var fillBr = new SolidBrush(semCol);
                g.FillPath(fillBr, fill);
            }
        }
        else
        {
            using var naBr = new SolidBrush(pal.TextSub);
            var naSz = TaskbarBluetoothRenderer.MeasureTextTight(g, "暂无电量", subFont);
            TaskbarBluetoothRenderer.DrawLeftCenteredText(g, "暂无电量", subFont, naBr, rightEdge - naSz.Width, cy);
        }

        // Optional Multi-Cell Strip (e.g. TWS Left / Right / Charging Case)
        if (dev.BatteryCells.Count >= 2)
        {
            float cellTop = rowRect.Top + topPartH;
            using var cellSep = new Pen(pal.FlyoutBorder, 1f);
            g.DrawLine(cellSep, padX, cellTop, rowRect.Right - padX, cellTop);

            int count = Math.Min(3, dev.BatteryCells.Count);
            float colW = (rowRect.Width - padX * 2) / count;
            for (int i = 0; i < count; i++)
            {
                var c = dev.BatteryCells[i];
                float cx = padX + i * colW;
                float cw = colW - (i < count - 1 ? 10f * sc : 0f);
                Color cCol = TaskbarBluetoothRenderer.GetSemanticColor(c.Percent, c.IsCharging, lowTh, pal);

                using var lblBr = new SolidBrush(pal.TextSub);
                using var valBr = new SolidBrush(cCol);
                TaskbarBluetoothRenderer.DrawLeftCenteredText(g, c.Label, subFont, lblBr, cx, cellTop + 16f * sc);

                string cv = $"{Math.Clamp(c.Percent, 0, 100)}%";
                var cvSz = TaskbarBluetoothRenderer.MeasureTextTight(g, cv, smallMonoFont);
                TaskbarBluetoothRenderer.DrawLeftCenteredText(g, cv, smallMonoFont, valBr, cx + cw - cvSz.Width, cellTop + 16f * sc);
            }
        }

        // Row bottom hairline
        using var rowSep = new Pen(pal.FlyoutBorder, 1f);
        g.DrawLine(rowSep, 0, rowRect.Bottom - 1, rowRect.Right, rowRect.Bottom - 1);
    }

    private static void DrawHeaderActionIcon(Graphics g, Rectangle rect, bool isClose, bool hovered, TaskbarBluetoothRenderer.ThemePalette pal, float sc)
    {
        if (hovered)
        {
            using var path = TaskbarBluetoothRenderer.CreateRoundedRectPath(rect, 4f * sc);
            using var bg = new SolidBrush(pal.HoverBg);
            g.FillPath(bg, path);
        }

        using var pen = new Pen(hovered ? pal.TextPrimary : pal.TextSub, Math.Max(1.3f, 1.45f * sc))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float r = 4.6f * sc;

        if (isClose)
        {
            g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
            g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
        }
        else
        {
            g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, -45f, 285f);
            // Tiny refresh arrow tip
            float ax = cx + r * 0.72f;
            float ay = cy - r * 0.72f;
            g.DrawLine(pen, ax, ay, ax - 3.0f * sc, ay - 0.6f * sc);
            g.DrawLine(pen, ax, ay, ax + 0.5f * sc, ay - 3.2f * sc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _enterTimer.Stop();
            _enterTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}

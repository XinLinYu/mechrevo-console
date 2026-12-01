using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;

namespace Mechrevo.TrayOsd;

internal sealed record TaskbarChipLayout(
    int Index,
    BluetoothDeviceSnapshot? Device,
    bool IsOverflowPill,
    int OverflowCount,
    Rectangle LocalRect);

internal sealed record TaskbarWidgetRenderResult(
    Bitmap Bitmap,
    IReadOnlyList<TaskbarChipLayout> Chips);

/// <summary>
/// High-DPI per-pixel alpha GDI+ vector renderer for the Windows taskbar Bluetooth battery strip:
/// renders all 10 minimalist device SVGs and all 6 selectable battery styles across Dark/Light
/// Windows taskbar themes with crisp anti-aliased strokes and zero jagged TransparencyKey edges.
/// </summary>
internal static class TaskbarBluetoothRenderer
{
    public sealed record ThemePalette(
        Color TextPrimary,
        Color TextSub,
        Color IconStroke,
        Color Track,
        Color Divider,
        Color HoverBg,
        Color AccentTeal,
        Color AccentTealWash,
        Color AccentGreen,
        Color AccentRose,
        Color FlyoutBg,
        Color FlyoutChrome,
        Color FlyoutSubtle,
        Color FlyoutBorder,
        Color FlyoutBorderStrong);

    public static ThemePalette GetPalette(bool isLight) => isLight
        ? new ThemePalette(
            TextPrimary: Color.FromArgb(255, 17, 24, 39),
            TextSub: Color.FromArgb(255, 75, 85, 99),
            IconStroke: Color.FromArgb(255, 31, 41, 55),
            Track: Color.FromArgb(52, 15, 23, 42),
            Divider: Color.FromArgb(34, 15, 23, 42),
            HoverBg: Color.FromArgb(20, 15, 23, 42),
            AccentTeal: Color.FromArgb(255, 13, 148, 136),
            AccentTealWash: Color.FromArgb(32, 13, 148, 136),
            AccentGreen: Color.FromArgb(255, 22, 163, 74),
            AccentRose: Color.FromArgb(255, 225, 29, 72),
            FlyoutBg: Color.FromArgb(255, 255, 255, 255),
            FlyoutChrome: Color.FromArgb(255, 250, 251, 253),
            FlyoutSubtle: Color.FromArgb(255, 248, 250, 252),
            FlyoutBorder: Color.FromArgb(255, 229, 231, 235),
            FlyoutBorderStrong: Color.FromArgb(255, 209, 213, 219))
        : new ThemePalette(
            TextPrimary: Color.FromArgb(255, 243, 244, 246),
            TextSub: Color.FromArgb(255, 156, 163, 175),
            IconStroke: Color.FromArgb(255, 229, 231, 235),
            Track: Color.FromArgb(56, 255, 255, 255),
            Divider: Color.FromArgb(32, 255, 255, 255),
            HoverBg: Color.FromArgb(24, 255, 255, 255),
            AccentTeal: Color.FromArgb(255, 20, 184, 166),
            AccentTealWash: Color.FromArgb(38, 20, 184, 166),
            AccentGreen: Color.FromArgb(255, 34, 197, 94),
            AccentRose: Color.FromArgb(255, 244, 63, 94),
            FlyoutBg: Color.FromArgb(255, 17, 19, 24),
            FlyoutChrome: Color.FromArgb(255, 19, 22, 28),
            FlyoutSubtle: Color.FromArgb(255, 21, 24, 32),
            FlyoutBorder: Color.FromArgb(255, 35, 40, 51),
            FlyoutBorderStrong: Color.FromArgb(255, 50, 57, 71));

    public static Color GetSemanticColor(int? pct, bool charging, int lowThreshold, ThemePalette pal)
    {
        if (charging) return pal.AccentGreen;
        if (pct.HasValue && pct.Value <= lowThreshold) return pal.AccentRose;
        return pal.AccentTeal;
    }

    public static TaskbarWidgetRenderResult RenderTaskbarStrip(
        IReadOnlyList<BluetoothDeviceSnapshot> visibleDevices,
        int overflowCount,
        TaskbarBluetoothSettings settings,
        bool isLightTaskbar,
        float dpiScale,
        int hoveredChipIndex = -1,
        int activeChipIndex = -1,
        float chargingPulsePhase = 1f)
    {
        var s = settings.Normalized();
        float sc = Math.Clamp(dpiScale, 1.0f, 3.0f);
        var pal = GetPalette(isLightTaskbar);

        int height = Math.Max(30, (int)Math.Round(36 * sc));
        int outerPadX = Math.Max(4, (int)Math.Round(5 * sc));
        int chipPadX = Math.Max(6, (int)Math.Round(7 * sc));
        int chipGap = Math.Max(6, (int)Math.Round(7 * sc));
        int chipY = Math.Max(2, (int)Math.Round(3 * sc));
        int chipH = height - chipY * 2;

        // First measure each chip width accurately
        var chips = new List<TaskbarChipLayout>();
        int curX = outerPadX;

        using (var measureBmp = new Bitmap(8, 8, PixelFormat.Format32bppPArgb))
        using (var mg = Graphics.FromImage(measureBmp))
        {
            ConfigureGraphics(mg);
            for (int i = 0; i < visibleDevices.Count; i++)
            {
                int contentW = MeasureDeviceChipContentWidth(mg, visibleDevices[i], s.Style, sc);
                int w = contentW + chipPadX * 2;
                chips.Add(new TaskbarChipLayout(i, visibleDevices[i], false, 0, new Rectangle(curX, chipY, w, chipH)));
                curX += w;
                if (i < visibleDevices.Count - 1 || overflowCount > 0)
                    curX += chipGap;
            }

            if (overflowCount > 0)
            {
                string ovText = $"+{overflowCount}";
                using var ovFont = CreateMonoFont(10.5f * sc, FontStyle.Bold);
                var ovSz = MeasureTextTight(mg, ovText, ovFont);
                int w = Math.Max((int)Math.Round(24 * sc), (int)Math.Ceiling(ovSz.Width) + (int)Math.Round(12 * sc));
                chips.Add(new TaskbarChipLayout(visibleDevices.Count, null, true, overflowCount, new Rectangle(curX, chipY, w, chipH)));
                curX += w;
            }
        }

        int totalW = Math.Max((int)Math.Round(44 * sc), curX + outerPadX);
        var bmp = new Bitmap(totalW, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            ConfigureGraphics(g);
            g.Clear(Color.Transparent);

            for (int i = 0; i < chips.Count; i++)
            {
                var chip = chips[i];
                bool isHovered = i == hoveredChipIndex;
                bool isActive = i == activeChipIndex;

                // Subtle alpha=1 invisible hit backdrop ensures 100% reliable layered mouse hit-testing
                // without any visible box; hover/active draws native Win11 taskbar highlight pill.
                using var chipPath = CreateRoundedRectPath(chip.LocalRect, 4.5f * sc);
                Color bg = isActive
                    ? Color.FromArgb(isLightTaskbar ? 30 : 34, pal.HoverBg.R, pal.HoverBg.G, pal.HoverBg.B)
                    : isHovered
                        ? pal.HoverBg
                        : Color.FromArgb(1, 0, 0, 0);
                using (var bgBrush = new SolidBrush(bg))
                    g.FillPath(bgBrush, chipPath);

                if (chip.IsOverflowPill)
                {
                    var pillRect = new RectangleF(
                        chip.LocalRect.X + 1f * sc,
                        chip.LocalRect.Y + 4f * sc,
                        chip.LocalRect.Width - 2f * sc,
                        chip.LocalRect.Height - 8f * sc);
                    using var pillPath = CreateRoundedRectPath(pillRect, 4f * sc);
                    using var pillBrush = new SolidBrush(pal.AccentTealWash);
                    g.FillPath(pillBrush, pillPath);

                    using var ovFont = CreateMonoFont(10.5f * sc, FontStyle.Bold);
                    using var ovBrush = new SolidBrush(pal.AccentTeal);
                    DrawCenteredText(g, $"+{chip.OverflowCount}", ovFont, ovBrush, pillRect);
                }
                else if (chip.Device is not null)
                {
                    DrawDeviceChipContent(
                        g,
                        chip.Device,
                        s.Style,
                        s.LowBatteryThresholdPercent,
                        new RectangleF(chip.LocalRect.X + chipPadX, chip.LocalRect.Y, chip.LocalRect.Width - chipPadX * 2, chip.LocalRect.Height),
                        pal,
                        sc,
                        chargingPulsePhase);
                }

                // Hairline vertical divider between items
                if (i < chips.Count - 1)
                {
                    float divX = chip.LocalRect.Right + chipGap / 2f;
                    float divH = 14f * sc;
                    float divY = (height - divH) / 2f;
                    using var divPen = new Pen(pal.Divider, Math.Max(1f, 1f * sc));
                    g.DrawLine(divPen, divX, divY, divX, divY + divH);
                }
            }
        }

        return new TaskbarWidgetRenderResult(bmp, chips);
    }

    /// <summary>
    /// Renders a clean multi-style showcase strip (used for automated visual verification and previewing).
    /// </summary>
    public static Bitmap RenderStylePreviewSheet(bool isLight, float dpiScale = 1.5f)
    {
        var pal = GetPalette(isLight);
        float sc = dpiScale;
        int w = (int)Math.Round(760 * sc);
        int rowH = (int)Math.Round(54 * sc);
        int headerH = (int)Math.Round(42 * sc);
        int h = headerH + rowH * 6 + (int)Math.Round(12 * sc);

        var samples = new[]
        {
            new BluetoothDeviceSnapshot { Id = "1", Name = "PRO X SUPERLIGHT 2", Category = BluetoothDeviceCategory.Mouse, Transport = BluetoothTransportKind.UsbWireless24G, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 82, IsCharging = false },
            new BluetoothDeviceSnapshot { Id = "2", Name = "WH-1000XM5", Category = BluetoothDeviceCategory.Headphones, Transport = BluetoothTransportKind.Classic, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 68, IsCharging = true },
            new BluetoothDeviceSnapshot { Id = "3", Name = "MX Master 3S", Category = BluetoothDeviceCategory.Mouse, Transport = BluetoothTransportKind.Ble, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 18, IsCharging = false }
        };

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        ConfigureGraphics(g);
        g.Clear(isLight ? Color.FromArgb(243, 245, 249) : Color.FromArgb(24, 27, 34));

        using var hdrFont = new Font("Microsoft YaHei UI", 10.5f * sc, FontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new Font("Microsoft YaHei UI", 11f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var txtBrush = new SolidBrush(pal.TextPrimary);
        using var subBrush = new SolidBrush(pal.TextSub);
        using var linePen = new Pen(pal.Divider, 1f);

        g.DrawString(isLight ? "Windows 11 浅色任务栏 | 6 种外设电量样式实机绘制预览" : "Windows 11 深色任务栏 | 6 种外设电量样式实机绘制预览",
            hdrFont, txtBrush, 16 * sc, 13 * sc);
        g.DrawLine(linePen, 0, headerH - 1, w, headerH - 1);

        var styles = Enum.GetValues<TaskbarBluetoothBatteryStyle>();
        for (int i = 0; i < styles.Length; i++)
        {
            var st = styles[i];
            int y = headerH + i * rowH;
            g.DrawString($"{i + 1}. {TaskbarBluetoothGeometry.GetStyleDisplayName(st)}", labelFont, subBrush, 16 * sc, y + 18 * sc);

            var rendered = RenderTaskbarStrip(
                samples,
                overflowCount: 1,
                new TaskbarBluetoothSettings { Enabled = true, Style = st, MaxVisibleDevices = 3, LowBatteryThresholdPercent = 20 },
                isLight,
                sc,
                hoveredChipIndex: 0);

            using (rendered.Bitmap)
            {
                int drawX = w - rendered.Bitmap.Width - (int)Math.Round(18 * sc);
                int drawY = y + (rowH - rendered.Bitmap.Height) / 2;
                g.DrawImageUnscaled(rendered.Bitmap, drawX, drawY);
            }
            g.DrawLine(linePen, 16 * sc, y + rowH - 1, w - 16 * sc, y + rowH - 1);
        }

        return bmp;
    }

    private static int MeasureDeviceChipContentWidth(Graphics g, BluetoothDeviceSnapshot dev, TaskbarBluetoothBatteryStyle style, float sc)
    {
        float iconW = 15f * sc;
        float gap = 5f * sc;
        bool chg = dev.IsCharging;
        string pctStr = dev.BatteryPercent.HasValue ? $"{dev.BatteryPercent.Value}%" : "--";

        switch (style)
        {
            case TaskbarBluetoothBatteryStyle.Percentage:
            {
                using var f = CreateMonoFont(11.5f * sc, FontStyle.Bold);
                float txtW = MeasureTextTight(g, pctStr, f).Width;
                float boltW = chg ? 9.5f * sc : 0f;
                return (int)Math.Ceiling(iconW + gap + boltW + txtW);
            }

            case TaskbarBluetoothBatteryStyle.BatteryWithPercent:
            {
                using var f = CreateMonoFont(11f * sc, FontStyle.Bold);
                float txtW = MeasureTextTight(g, pctStr, f).Width;
                float batW = 20.5f * sc;
                float boltW = chg ? 9f * sc : 0f;
                return (int)Math.Ceiling(iconW + gap + batW + 4f * sc + boltW + txtW);
            }

            case TaskbarBluetoothBatteryStyle.HollowBatteryInside:
            case TaskbarBluetoothBatteryStyle.SolidBatteryInside:
            {
                float batW = 28.5f * sc;
                float boltW = chg ? 9.5f * sc : 0f;
                return (int)Math.Ceiling(iconW + gap + batW + boltW);
            }

            case TaskbarBluetoothBatteryStyle.RingInside:
            {
                float ringD = 23f * sc;
                float boltW = chg ? 9f * sc : 0f;
                return (int)Math.Ceiling(iconW + gap + ringD + boltW);
            }

            case TaskbarBluetoothBatteryStyle.CompactBar:
            {
                using var f = CreateMonoFont(10f * sc, FontStyle.Bold);
                float txtW = MeasureTextTight(g, pctStr, f).Width + (chg ? 8.5f * sc : 0f);
                float colW = Math.Max(26f * sc, txtW);
                return (int)Math.Ceiling(iconW + gap + colW);
            }

            default:
                return (int)Math.Ceiling(iconW + 42f * sc);
        }
    }

    private static void DrawDeviceChipContent(
        Graphics g,
        BluetoothDeviceSnapshot dev,
        TaskbarBluetoothBatteryStyle style,
        int lowThreshold,
        RectangleF bounds,
        ThemePalette pal,
        float sc,
        float chargingPulsePhase)
    {
        int? pct = dev.BatteryPercent;
        int clampedPct = Math.Clamp(pct ?? 0, 0, 100);
        bool chg = dev.IsCharging;
        bool isLow = pct.HasValue && pct.Value <= lowThreshold && !chg;
        Color semCol = pct.HasValue ? GetSemanticColor(pct, chg, lowThreshold, pal) : pal.TextSub;
        Color iconCol = chg ? pal.AccentGreen : (isLow ? pal.AccentRose : pal.IconStroke);
        Color textCol = (chg || isLow) ? semCol : pal.TextPrimary;

        float iconSize = 15f * sc;
        float x = bounds.Left;
        float cy = bounds.Top + bounds.Height / 2f;

        // 1. Minimalist Device Type Vector SVG
        DrawMiniDeviceIcon(g, dev.Category, new RectangleF(x, cy - iconSize / 2f, iconSize, iconSize), iconCol, sc);
        x += iconSize + 5f * sc;

        Color boltColor = Color.FromArgb(
            (int)Math.Round(255 * Math.Clamp(chargingPulsePhase, 0.55f, 1.0f)),
            pal.AccentGreen);

        string pctWithSign = pct.HasValue ? $"{clampedPct}%" : "--";
        string pctDigitsOnly = pct.HasValue ? clampedPct.ToString() : "--";

        switch (style)
        {
            case TaskbarBluetoothBatteryStyle.Percentage:
            {
                if (chg)
                {
                    DrawMiniBolt(g, x, cy - 4.5f * sc, 8.5f * sc, boltColor);
                    x += 9.5f * sc;
                }
                using var f = CreateMonoFont(11.5f * sc, FontStyle.Bold);
                using var br = new SolidBrush(textCol);
                DrawLeftCenteredText(g, pctWithSign, f, br, x, cy);
                break;
            }

            case TaskbarBluetoothBatteryStyle.BatteryWithPercent:
            {
                float bw = 17.5f * sc;
                float bh = 9.8f * sc;
                float by = cy - bh / 2f;
                Color frameCol = (chg || isLow) ? semCol : pal.TextSub;
                DrawBatteryShell(g, x, by, bw, bh, frameCol, null, sc, strokeWidth: 1.3f * sc);

                if (pct.HasValue)
                {
                    float innerMaxW = bw - 3.2f * sc;
                    float fillW = Math.Max(1.6f * sc, innerMaxW * (clampedPct / 100f));
                    using var fillPath = CreateRoundedRectPath(
                        new RectangleF(x + 1.6f * sc, by + 1.6f * sc, fillW, bh - 3.2f * sc),
                        0.9f * sc);
                    using var fillBrush = new SolidBrush(semCol);
                    g.FillPath(fillBrush, fillPath);
                }

                x += (bw + 3f * sc) + 4f * sc;
                if (chg)
                {
                    DrawMiniBolt(g, x, cy - 4.2f * sc, 8f * sc, boltColor);
                    x += 9f * sc;
                }
                using var f = CreateMonoFont(11f * sc, FontStyle.Bold);
                using var br = new SolidBrush(textCol);
                DrawLeftCenteredText(g, pctWithSign, f, br, x, cy);
                break;
            }

            case TaskbarBluetoothBatteryStyle.HollowBatteryInside:
            {
                float bw = 24.5f * sc;
                float bh = 13.6f * sc;
                float by = cy - bh / 2f;
                Color frameCol = (chg || isLow) ? semCol : pal.IconStroke;
                DrawBatteryShell(g, x, by, bw, bh, frameCol, null, sc, strokeWidth: 1.35f * sc);

                float fontPx = clampedPct >= 100 ? 8.6f * sc : 9.8f * sc;
                using var f = CreateMonoFont(fontPx, FontStyle.Bold);
                using var br = new SolidBrush(textCol);
                DrawCenteredText(g, pctDigitsOnly, f, br, new RectangleF(x, by, bw, bh));

                if (chg)
                {
                    DrawMiniBolt(g, x + bw + 3.5f * sc, cy - 4.2f * sc, 8f * sc, boltColor);
                }
                break;
            }

            case TaskbarBluetoothBatteryStyle.SolidBatteryInside:
            {
                float bw = 24.5f * sc;
                float bh = 13.6f * sc;
                float by = cy - bh / 2f;
                bool lightPalette = pal.FlyoutBg.R > 200;
                Color solidTrack = lightPalette
                    ? Color.FromArgb(255, 71, 85, 105)
                    : Color.FromArgb(255, 48, 55, 68);

                // High-contrast dark slate body ensures crisp white digits at every battery ratio (1%..100%) in both Dark & Light modes
                using (var bodyPath = CreateRoundedRectPath(new RectangleF(x, by, bw, bh), 2.6f * sc))
                {
                    using var trackBr = new SolidBrush(solidTrack);
                    g.FillPath(trackBr, bodyPath);

                    if (pct.HasValue && clampedPct > 0)
                    {
                        var savedState = g.Save();
                        g.SetClip(bodyPath, CombineMode.Intersect);
                        float fillW = Math.Max(3f * sc, bw * (clampedPct / 100f));
                        using var fillBr = new SolidBrush(semCol);
                        g.FillRectangle(fillBr, x, by, fillW, bh);
                        g.Restore(savedState);
                    }

                    using var borderPen = new Pen(Color.FromArgb(185, semCol), Math.Max(1f, 1.0f * sc));
                    g.DrawPath(borderPen, bodyPath);
                }

                // Battery cap nub
                using (var capPath = CreateRoundedRectPath(
                    new RectangleF(x + bw + 0.9f * sc, by + bh * 0.28f, 2.0f * sc, bh * 0.44f), 0.8f * sc))
                using (var capBr = new SolidBrush(Color.FromArgb(220, semCol)))
                    g.FillPath(capBr, capPath);

                // Crisp high-contrast inside digits (no % sign)
                float fontPx = clampedPct >= 100 ? 8.6f * sc : 9.8f * sc;
                using var f = CreateMonoFont(fontPx, FontStyle.Bold);
                var numRect = new RectangleF(x, by, bw, bh);
                using (var shadowBr = new SolidBrush(Color.FromArgb(130, 0, 0, 0)))
                    DrawCenteredText(g, pctDigitsOnly, f, shadowBr, new RectangleF(numRect.X, numRect.Y + 0.7f * sc, numRect.Width, numRect.Height));
                using (var numBr = new SolidBrush(Color.White))
                    DrawCenteredText(g, pctDigitsOnly, f, numBr, numRect);

                if (chg)
                {
                    DrawMiniBolt(g, x + bw + 3.5f * sc, cy - 4.2f * sc, 8f * sc, boltColor);
                }
                break;
            }

            case TaskbarBluetoothBatteryStyle.RingInside:
            {
                float d = 22f * sc;
                float rx = x;
                float ry = cy - d / 2f;
                float sw = 2.0f * sc;
                var arcRect = new RectangleF(rx + sw / 2f, ry + sw / 2f, d - sw, d - sw);

                using (var trackPen = new Pen(pal.Track, sw))
                    g.DrawEllipse(trackPen, arcRect);

                if (pct.HasValue && clampedPct > 0)
                {
                    using var arcPen = new Pen(semCol, sw) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    float sweep = 360f * (clampedPct / 100f);
                    g.DrawArc(arcPen, arcRect, -90f, sweep);
                }

                float fontPx = clampedPct >= 100 ? 7.8f * sc : 9.2f * sc;
                using var f = CreateMonoFont(fontPx, FontStyle.Bold);
                using var br = new SolidBrush(textCol);
                DrawCenteredText(g, pctDigitsOnly, f, br, new RectangleF(rx, ry, d, d));

                if (chg)
                {
                    DrawMiniBolt(g, rx + d + 2f * sc, cy - 4f * sc, 7.6f * sc, boltColor);
                }
                break;
            }

            case TaskbarBluetoothBatteryStyle.CompactBar:
            {
                using var f = CreateMonoFont(10f * sc, FontStyle.Bold);
                float txtW = MeasureTextTight(g, pctWithSign, f).Width + (chg ? 8.5f * sc : 0f);
                float barW = Math.Max(26f * sc, txtW);
                float topY = cy - 7.5f * sc;
                float tx = x;

                if (chg)
                {
                    DrawMiniBolt(g, tx, topY + 1f * sc, 7.6f * sc, boltColor);
                    tx += 8.2f * sc;
                }
                using (var br = new SolidBrush(textCol))
                    DrawLeftCenteredText(g, pctWithSign, f, br, tx, topY + 4.8f * sc);

                float barY = cy + 4.2f * sc;
                float barH = 3.0f * sc;
                using (var trkPath = CreateRoundedRectPath(new RectangleF(x, barY, barW, barH), barH / 2f))
                using (var trkBr = new SolidBrush(pal.Track))
                    g.FillPath(trkBr, trkPath);

                if (pct.HasValue && clampedPct > 0)
                {
                    float fw = Math.Max(barH, barW * (clampedPct / 100f));
                    using var fillPath = CreateRoundedRectPath(new RectangleF(x, barY, fw, barH), barH / 2f);
                    using var fillBr = new SolidBrush(semCol);
                    g.FillPath(fillBr, fillPath);
                }
                break;
            }
        }
    }

    /// <summary>
    /// Draws a crisp, minimalist vector device icon for all 10 Bluetooth peripheral categories,
    /// matching Mechrevo Console's BluetoothDeviceIllustration geometric family on a 24x24 grid.
    /// </summary>
    public static void DrawMiniDeviceIcon(Graphics g, BluetoothDeviceCategory category, RectangleF rect, Color strokeColor, float dpiScale)
    {
        var saved = g.Save();
        g.TranslateTransform(rect.X, rect.Y);
        float u = rect.Width / 24f;
        float sw = Math.Max(1.25f, 1.8f * u);

        using var pen = new Pen(strokeColor, sw)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var thinPen = new Pen(strokeColor, Math.Max(1.0f, 1.35f * u))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var fillBr = new SolidBrush(strokeColor);

        switch (category)
        {
            case BluetoothDeviceCategory.Headphones:
                g.DrawArc(pen, 4f * u, 3.5f * u, 16f * u, 16f * u, 180f, 180f);
                g.DrawLine(pen, 4f * u, 11.5f * u, 4f * u, 13f * u);
                g.DrawLine(pen, 20f * u, 11.5f * u, 20f * u, 13f * u);
                DrawRoundedRect(g, pen, 2.4f * u, 12.2f * u, 4.2f * u, 7.4f * u, 1.8f * u);
                DrawRoundedRect(g, pen, 17.4f * u, 12.2f * u, 4.2f * u, 7.4f * u, 1.8f * u);
                break;

            case BluetoothDeviceCategory.Earbuds:
                DrawRoundedRect(g, pen, 4f * u, 13f * u, 16f * u, 8f * u, 2.8f * u);
                g.DrawLine(thinPen, 4.5f * u, 16.5f * u, 19.5f * u, 16.5f * u);
                g.DrawEllipse(pen, 5.6f * u, 4.8f * u, 4.8f * u, 4.8f * u);
                g.DrawLine(pen, 9.2f * u, 9.2f * u, 9.2f * u, 12.6f * u);
                g.DrawEllipse(pen, 13.6f * u, 4.8f * u, 4.8f * u, 4.8f * u);
                g.DrawLine(pen, 14.8f * u, 9.2f * u, 14.8f * u, 12.6f * u);
                break;

            case BluetoothDeviceCategory.Speaker:
                DrawRoundedRect(g, pen, 3f * u, 5.5f * u, 18f * u, 13f * u, 2.6f * u);
                g.DrawEllipse(thinPen, 5.8f * u, 8.8f * u, 5.4f * u, 5.4f * u);
                g.FillEllipse(fillBr, 7.6f * u, 10.6f * u, 1.8f * u, 1.8f * u);
                g.DrawEllipse(thinPen, 12.8f * u, 8.8f * u, 5.4f * u, 5.4f * u);
                g.FillEllipse(fillBr, 14.6f * u, 10.6f * u, 1.8f * u, 1.8f * u);
                break;

            case BluetoothDeviceCategory.Mouse:
                DrawRoundedRect(g, pen, 6.4f * u, 2.4f * u, 11.2f * u, 19.2f * u, 5.6f * u);
                g.DrawLine(pen, 12f * u, 6.2f * u, 12f * u, 10.4f * u);
                break;

            case BluetoothDeviceCategory.Keyboard:
                DrawRoundedRect(g, pen, 2.2f * u, 5.5f * u, 19.6f * u, 13f * u, 2.2f * u);
                g.FillEllipse(fillBr, 5.5f * u, 9.2f * u, 1.7f * u, 1.7f * u);
                g.FillEllipse(fillBr, 9.3f * u, 9.2f * u, 1.7f * u, 1.7f * u);
                g.FillEllipse(fillBr, 13.1f * u, 9.2f * u, 1.7f * u, 1.7f * u);
                g.FillEllipse(fillBr, 16.9f * u, 9.2f * u, 1.7f * u, 1.7f * u);
                g.DrawLine(pen, 7.2f * u, 14.5f * u, 16.8f * u, 14.5f * u);
                break;

            case BluetoothDeviceCategory.Gamepad:
            {
                using var path = new GraphicsPath();
                path.AddBezier(6.5f * u, 6.8f * u, 9f * u, 6.8f * u, 15f * u, 6.8f * u, 17.5f * u, 6.8f * u);
                path.AddBezier(17.5f * u, 6.8f * u, 19.8f * u, 6.8f * u, 21.1f * u, 8.5f * u, 21.5f * u, 11f * u);
                path.AddLine(21.5f * u, 11f * u, 22.1f * u, 15.2f * u);
                path.AddBezier(22.3f * u, 17.0f * u, 20.8f * u, 18.4f * u, 19.1f * u, 17.9f * u, 16.6f * u, 15.4f * u);
                path.AddLine(16.6f * u, 15.4f * u, 7.4f * u, 15.4f * u);
                path.AddBezier(4.9f * u, 17.9f * u, 3.2f * u, 18.4f * u, 1.7f * u, 17.0f * u, 1.9f * u, 15.2f * u);
                path.AddLine(1.9f * u, 15.2f * u, 2.5f * u, 11f * u);
                path.AddBezier(2.9f * u, 8.5f * u, 4.2f * u, 6.8f * u, 6.5f * u, 6.8f * u, 6.5f * u, 6.8f * u);
                path.CloseFigure();
                g.DrawPath(pen, path);

                // D-pad & ABXY dots
                g.DrawLine(thinPen, 7.2f * u, 10.0f * u, 7.2f * u, 13.0f * u);
                g.DrawLine(thinPen, 5.7f * u, 11.5f * u, 8.7f * u, 11.5f * u);
                g.FillEllipse(fillBr, 15.6f * u, 9.7f * u, 1.9f * u, 1.9f * u);
                g.FillEllipse(fillBr, 17.6f * u, 11.5f * u, 1.9f * u, 1.9f * u);
                break;
            }

            case BluetoothDeviceCategory.Phone:
                DrawRoundedRect(g, pen, 6.2f * u, 2.5f * u, 11.6f * u, 19f * u, 2.4f * u);
                g.DrawLine(thinPen, 10f * u, 5.5f * u, 14f * u, 5.5f * u);
                g.DrawLine(pen, 10f * u, 18.2f * u, 14f * u, 18.2f * u);
                break;

            case BluetoothDeviceCategory.TabletLaptop:
                DrawRoundedRect(g, pen, 4f * u, 5f * u, 16f * u, 11.5f * u, 1.6f * u);
                g.DrawLine(pen, 2f * u, 19f * u, 22f * u, 19f * u);
                break;

            case BluetoothDeviceCategory.Wearable:
                DrawRoundedRect(g, pen, 6.5f * u, 6.2f * u, 11f * u, 11.6f * u, 3f * u);
                g.DrawLine(thinPen, 9f * u, 2.6f * u, 15f * u, 2.6f * u);
                g.DrawLine(thinPen, 9f * u, 21.4f * u, 15f * u, 21.4f * u);
                g.DrawLine(thinPen, 12f * u, 9.6f * u, 12f * u, 12.2f * u);
                g.DrawLine(thinPen, 12f * u, 12.2f * u, 14.2f * u, 13.4f * u);
                break;

            default:
                // Crisp Bluetooth rune
                g.DrawLines(pen, new[]
                {
                    new PointF(7f * u, 7f * u),
                    new PointF(17f * u, 17f * u),
                    new PointF(12f * u, 21.5f * u),
                    new PointF(12f * u, 2.5f * u),
                    new PointF(17f * u, 7f * u),
                    new PointF(7f * u, 17f * u)
                });
                break;
        }

        g.Restore(saved);
    }

    public static void DrawMiniBolt(Graphics g, float x, float y, float size, Color color)
    {
        float u = size / 24f;
        var pts = new[]
        {
            new PointF(x + 13.5f * u, y + 1.5f * u),
            new PointF(x + 4.5f * u, y + 13.5f * u),
            new PointF(x + 11.2f * u, y + 13.5f * u),
            new PointF(x + 10.0f * u, y + 22.5f * u),
            new PointF(x + 19.5f * u, y + 10.5f * u),
            new PointF(x + 12.8f * u, y + 10.5f * u)
        };
        using var br = new SolidBrush(color);
        g.FillPolygon(br, pts);
    }

    private static void DrawBatteryShell(Graphics g, float x, float y, float bw, float bh, Color strokeColor, Color? fillColor, float sc, float strokeWidth)
    {
        using var bodyPath = CreateRoundedRectPath(new RectangleF(x, y, bw, bh), 2.3f * sc);
        if (fillColor.HasValue)
        {
            using var br = new SolidBrush(fillColor.Value);
            g.FillPath(br, bodyPath);
        }
        using var pen = new Pen(strokeColor, strokeWidth);
        g.DrawPath(pen, bodyPath);

        // Positive terminal nub
        using var capPath = CreateRoundedRectPath(
            new RectangleF(x + bw + 0.9f * sc, y + bh * 0.28f, 1.9f * sc, bh * 0.44f), 0.7f * sc);
        using var capBr = new SolidBrush(strokeColor);
        g.FillPath(capBr, capPath);
    }

    public static void ConfigureGraphics(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        // AntiAliasGridFit (NOT ClearType) avoids subpixel RGB alpha halos on UpdateLayeredWindow transparent surfaces!
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    public static Font CreateMonoFont(float pixelSize, FontStyle style = FontStyle.Regular)
    {
        try
        {
            return new Font("Cascadia Mono", pixelSize, style, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Consolas", pixelSize, style, GraphicsUnit.Pixel);
        }
    }

    public static SizeF MeasureTextTight(Graphics g, string text, Font font)
    {
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        return g.MeasureString(text, font, 1000, sf);
    }

    public static void DrawLeftCenteredText(Graphics g, string text, Font font, Brush brush, float x, float centerY)
    {
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        var sz = g.MeasureString(text, font, 1000, sf);
        g.DrawString(text, font, brush, x, centerY - sz.Height / 2f, sf);
    }

    public static void DrawCenteredText(Graphics g, string text, Font font, Brush brush, RectangleF rect)
    {
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        var sz = g.MeasureString(text, font, 1000, sf);
        float tx = rect.X + (rect.Width - sz.Width) / 2f;
        float ty = rect.Y + (rect.Height - sz.Height) / 2f;
        g.DrawString(text, font, brush, tx, ty, sf);
    }

    private static void DrawRoundedRect(Graphics g, Pen pen, float x, float y, float w, float h, float r)
    {
        using var p = CreateRoundedRectPath(new RectangleF(x, y, w, h), r);
        g.DrawPath(pen, p);
    }

    public static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float r = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        if (r <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }
        float d = r * 2f;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

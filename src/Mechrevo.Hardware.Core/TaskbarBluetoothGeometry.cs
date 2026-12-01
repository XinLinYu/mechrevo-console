using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static ScreenRect FromBounds(int x, int y, int width, int height) =>
        new(x, y, x + Math.Max(0, width), y + Math.Max(0, height));

    public bool IntersectsHorizontal(int left, int right) =>
        !IsEmpty && Left < right && Right > left;

    public bool OverlapsVerticalBand(int bandTop, int bandBottom, int tolerancePx = 8) =>
        !IsEmpty && Bottom > bandTop - tolerancePx && Top < bandBottom + tolerancePx;
}

public sealed record TaskbarBluetoothDisplayProjection(
    bool ShouldShow,
    IReadOnlyList<BluetoothDeviceSnapshot> VisibleDevices,
    int OverflowCount,
    IReadOnlyList<BluetoothDeviceSnapshot> AllConnectedDevices);

public sealed record TaskbarFlyoutPlacement(
    ScreenRect Bounds,
    int PointerCenterOffsetX,
    bool PlacedAboveTaskbar);

/// <summary>
/// Pure, deterministic layout and collision-avoidance solver for the Windows taskbar
/// Bluetooth battery widget and its clicked-icon-centered quick flyout (ADR-0008).
/// </summary>
public static class TaskbarBluetoothGeometry
{
    public static string GetStyleDisplayName(TaskbarBluetoothBatteryStyle style) => style switch
    {
        TaskbarBluetoothBatteryStyle.BatteryWithPercent => "电池 + 右侧百分比",
        TaskbarBluetoothBatteryStyle.Percentage => "纯净百分比",
        TaskbarBluetoothBatteryStyle.HollowBatteryInside => "空心电池 + 内部数字",
        TaskbarBluetoothBatteryStyle.SolidBatteryInside => "实心电池 + 内部数字",
        TaskbarBluetoothBatteryStyle.RingInside => "圆圈总量 + 内部数字",
        TaskbarBluetoothBatteryStyle.CompactBar => "数字 + 底部细电量条",
        _ => "电池 + 右侧百分比"
    };

    public static string GetStyleDescription(TaskbarBluetoothBatteryStyle style) => style switch
    {
        TaskbarBluetoothBatteryStyle.BatteryWithPercent => "电池格搭配右侧精准百分比，经典直观",
        TaskbarBluetoothBatteryStyle.Percentage => "横向占位最窄，多设备并排更清爽",
        TaskbarBluetoothBatteryStyle.HollowBatteryInside => "线框电池内嵌电量数字，去除百分号",
        TaskbarBluetoothBatteryStyle.SolidBatteryInside => "按电量比例实心填充电池，醒目清晰",
        TaskbarBluetoothBatteryStyle.RingInside => "环形电量圈内嵌数字，与无线外设详情页呼应",
        TaskbarBluetoothBatteryStyle.CompactBar => "上方百分比搭配底部细电量条，轻盈紧凑",
        _ => "电池格搭配右侧精准百分比，经典直观"
    };

    /// <summary>
    /// Projects the latest unified wireless peripheral snapshot (Bluetooth + USB wireless receivers)
    /// and user settings into the visible taskbar strip and quick flyout (ADR-0008 / ADR-0011).
    /// Bluetooth peripherals respect Bluetooth radio power state; USB wireless receivers remain visible
    /// even when Bluetooth is turned off or absent.
    /// </summary>
    public static TaskbarBluetoothDisplayProjection ProjectDevices(
        BluetoothSnapshot? snapshot,
        TaskbarBluetoothSettings? rawSettings)
    {
        var settings = (rawSettings ?? new TaskbarBluetoothSettings()).Normalized();
        if (!settings.Enabled || snapshot is null)
        {
            return new TaskbarBluetoothDisplayProjection(
                false,
                Array.Empty<BluetoothDeviceSnapshot>(),
                0,
                Array.Empty<BluetoothDeviceSnapshot>());
        }

        bool btRadioActive = snapshot.HasBluetoothAdapter && snapshot.IsBluetoothEnabled;

        // Per-bus eligibility (ADR-0011):
        // - Bluetooth: requires BT radio ON + Connected
        // - USB wireless receiver: independent of BT radio; Connected always eligible,
        //   L1 ReceiverPresent eligible only when it has live battery or ShowDevicesWithoutBattery is enabled.
        var active = snapshot.Devices
            .Where(d =>
            {
                if (!d.IsUsbWireless)
                    return btRadioActive && d.EffectiveConnectionState == WirelessConnectionState.Connected;

                return d.EffectiveConnectionState switch
                {
                    WirelessConnectionState.Connected => true,
                    WirelessConnectionState.ReceiverPresent => d.BatteryPercent.HasValue || settings.ShowDevicesWithoutBattery,
                    _ => false
                };
            })
            .OrderByDescending(d => d.BatteryPercent.HasValue)
            .ThenByDescending(d => d.EffectiveConnectionState == WirelessConnectionState.Connected)
            .ThenByDescending(d => d.IsCharging)
            .ToList();

        var qualifying = active
            .Where(d => d.BatteryPercent.HasValue || settings.ShowDevicesWithoutBattery)
            .ToList();

        if (qualifying.Count == 0)
        {
            return new TaskbarBluetoothDisplayProjection(
                false,
                Array.Empty<BluetoothDeviceSnapshot>(),
                0,
                active);
        }

        var visible = qualifying.Take(settings.MaxVisibleDevices).ToList();
        int overflow = Math.Max(0, qualifying.Count - visible.Count);

        return new TaskbarBluetoothDisplayProjection(
            true,
            visible,
            overflow,
            active);
    }

    /// <summary>
    /// Computes the exact screen rectangle for the taskbar Bluetooth battery widget:
    /// anchored immediately to the left of the system overflow chevron (TrayNotifyWnd),
    /// automatically cascading left past any existing third-party pinned icons/toolbars
    /// in the right half of the taskbar, plus user fine-tune horizontal offset.
    /// </summary>
    public static ScreenRect ComputeWidgetRect(
        ScreenRect taskbarRect,
        ScreenRect trayNotifyRect,
        IReadOnlyList<ScreenRect> neighborObstacles,
        int widgetWidthPx,
        int widgetHeightPx,
        int gapPx = 6,
        int adjacentChainGapPx = 28,
        int userHorizontalOffsetPx = 0,
        int? leftSafetyBoundaryX = null)
    {
        if (taskbarRect.IsEmpty || widgetWidthPx <= 0 || widgetHeightPx <= 0)
            return default;

        int safeGap = Math.Max(2, gapPx);
        int clampedH = Math.Min(widgetHeightPx, Math.Max(24, taskbarRect.Height - 4));
        int top = taskbarRect.Top + (taskbarRect.Height - clampedH) / 2;

        // Baseline anchor: immediately left of Windows TrayNotifyWnd (which starts at '^' overflow chevron)
        int notifyLeft = !trayNotifyRect.IsEmpty && trayNotifyRect.Left > taskbarRect.Left && trayNotifyRect.Left < taskbarRect.Right
            ? trayNotifyRect.Left
            : Math.Max(taskbarRect.Left + widgetWidthPx + safeGap, taskbarRect.Right - 220);

        // Minimum X so we stay in the right half of the taskbar and never crash into Start / centered icons
        int minSafeLeft = leftSafetyBoundaryX.HasValue
            ? Math.Max(taskbarRect.Left + 8, leftSafetyBoundaryX.Value)
            : taskbarRect.Left + Math.Max(80, (int)Math.Round(taskbarRect.Width * 0.50));

        // Filter valid neighbor widgets/pinned icons sitting inside the right portion of the taskbar band
        // and to the left of TrayNotifyWnd.
        int maxObstacleWidth = Math.Max(420, (int)Math.Round(taskbarRect.Width * 0.32));
        var obstacles = neighborObstacles
            .Where(o =>
                !o.IsEmpty &&
                o.Width >= 14 &&
                o.Width <= maxObstacleWidth &&
                o.Height <= taskbarRect.Height + 24 &&
                o.OverlapsVerticalBand(taskbarRect.Top, taskbarRect.Bottom, tolerancePx: 10) &&
                o.Right <= notifyLeft + 24 &&
                o.Left >= minSafeLeft - 60)
            .OrderByDescending(o => o.Right)
            .ToList();

        int anchorRight = notifyLeft - safeGap;
        int chainGap = Math.Max(safeGap, adjacentChainGapPx);

        // Cascading left-avoidance: if another software's pinned icon sits to the left of '^'
        // (adjacent to our right anchor or overlapping our proposed box), shift cleanly to its left!
        bool shifted = true;
        int guard = 0;
        while (shifted && guard++ < 16)
        {
            shifted = false;
            int proposedLeft = anchorRight - widgetWidthPx;

            foreach (var obs in obstacles)
            {
                bool overlapsProposed = obs.IntersectsHorizontal(proposedLeft - safeGap, anchorRight + safeGap);
                bool immediatelyLeftOfAnchor = obs.Right <= anchorRight + safeGap && (anchorRight - obs.Right) <= chainGap;

                if (overlapsProposed || immediatelyLeftOfAnchor)
                {
                    int candidateRight = obs.Left - safeGap;
                    if (candidateRight < anchorRight && candidateRight - widgetWidthPx >= minSafeLeft)
                    {
                        anchorRight = candidateRight;
                        shifted = true;
                        break;
                    }
                }
            }
        }

        // Apply optional user fine-tune horizontal offset (positive shifts further left, negative shifts right)
        int finalRight = anchorRight - userHorizontalOffsetPx;
        int maxRight = Math.Max(taskbarRect.Left + widgetWidthPx, notifyLeft - 2);
        if (userHorizontalOffsetPx < 0)
            maxRight = Math.Min(taskbarRect.Right - 4, notifyLeft - 2 - userHorizontalOffsetPx);

        int finalLeft = finalRight - widgetWidthPx;
        if (finalLeft < minSafeLeft)
            finalLeft = Math.Min(minSafeLeft, Math.Max(taskbarRect.Left + 8, maxRight - widgetWidthPx));
        if (finalLeft + widgetWidthPx > maxRight)
            finalLeft = Math.Max(taskbarRect.Left + 8, maxRight - widgetWidthPx);

        return ScreenRect.FromBounds(finalLeft, top, widgetWidthPx, clampedH);
    }

    /// <summary>
    /// Computes the screen position for the Bluetooth battery quick flyout so it appears
    /// horizontally centered directly above the clicked Bluetooth taskbar icon (clamped cleanly
    /// within monitor work-area margins so it never clips off-screen).
    /// </summary>
    public static TaskbarFlyoutPlacement ComputeFlyoutPlacement(
        ScreenRect clickedIconRect,
        ScreenRect taskbarRect,
        ScreenRect monitorRect,
        int flyoutWidthPx,
        int flyoutHeightPx,
        int edgeMarginPx = 8,
        int verticalGapPx = 8)
    {
        int w = Math.Max(220, flyoutWidthPx);
        int h = Math.Max(120, flyoutHeightPx);
        int margin = Math.Max(4, edgeMarginPx);
        int gap = Math.Max(2, verticalGapPx);

        int targetCenterX = clickedIconRect.CenterX;
        int desiredLeft = targetCenterX - w / 2;

        int minLeft = monitorRect.Left + margin;
        int maxLeft = Math.Max(minLeft, monitorRect.Right - w - margin);
        int clampedLeft = Math.Clamp(desiredLeft, minLeft, maxLeft);

        bool taskbarAtBottom = taskbarRect.CenterY >= monitorRect.CenterY;
        int top;
        if (taskbarAtBottom)
        {
            top = taskbarRect.Top - h - gap;
            if (top < monitorRect.Top + margin)
                top = monitorRect.Top + margin;
        }
        else
        {
            top = taskbarRect.Bottom + gap;
            if (top + h > monitorRect.Bottom - margin)
                top = Math.Max(monitorRect.Top + margin, monitorRect.Bottom - h - margin);
        }

        int pointerOffset = Math.Clamp(targetCenterX - clampedLeft, 18, Math.Max(18, w - 18));

        return new TaskbarFlyoutPlacement(
            ScreenRect.FromBounds(clampedLeft, top, w, h),
            pointerOffset,
            taskbarAtBottom);
    }
}

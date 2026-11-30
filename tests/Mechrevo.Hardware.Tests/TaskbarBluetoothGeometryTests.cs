using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

public class TaskbarBluetoothGeometryTests
{
    private static readonly ScreenRect Taskbar1080p = new(0, 1032, 1920, 1080);
    private static readonly ScreenRect TrayNotify1080p = new(1690, 1032, 1920, 1080);
    private static readonly ScreenRect Monitor1080p = new(0, 0, 1920, 1080);

    [Fact]
    public void ComputeWidgetRect_NoNeighbors_AnchorsDirectlyLeftOfTrayNotifyChevron()
    {
        var rect = TaskbarBluetoothGeometry.ComputeWidgetRect(
            Taskbar1080p,
            TrayNotify1080p,
            Array.Empty<ScreenRect>(),
            widgetWidthPx: 180,
            widgetHeightPx: 36,
            gapPx: 6);

        Assert.Equal(1690 - 6, rect.Right);
        Assert.Equal(180, rect.Width);
        Assert.Equal(36, rect.Height);
        Assert.Equal(1032 + (48 - 36) / 2, rect.Top);
    }

    [Fact]
    public void ComputeWidgetRect_SingleNeighborLeftOfChevron_ShiftsToItsLeftZeroOverlap()
    {
        // Third-party pinned icon (e.g., TrafficMonitor) sitting directly left of '^'
        var trafficMonitor = new ScreenRect(1580, 1036, 1682, 1076);

        var rect = TaskbarBluetoothGeometry.ComputeWidgetRect(
            Taskbar1080p,
            TrayNotify1080p,
            new[] { trafficMonitor },
            widgetWidthPx: 160,
            widgetHeightPx: 36,
            gapPx: 6);

        Assert.Equal(1580 - 6, rect.Right);
        Assert.True(rect.Right < trafficMonitor.Left);
        Assert.Equal(160, rect.Width);
    }

    [Fact]
    public void ComputeWidgetRect_TwoChainedNeighborsLeftOfChevron_CascadesLeftPastBoth()
    {
        var widgetA = new ScreenRect(1590, 1036, 1684, 1076);
        var widgetB = new ScreenRect(1510, 1036, 1582, 1076);

        var rect = TaskbarBluetoothGeometry.ComputeWidgetRect(
            Taskbar1080p,
            TrayNotify1080p,
            new[] { widgetB, widgetA },
            widgetWidthPx: 150,
            widgetHeightPx: 36,
            gapPx: 6);

        Assert.Equal(1510 - 6, rect.Right);
        Assert.False(rect.IntersectsHorizontal(widgetA.Left, widgetA.Right));
        Assert.False(rect.IntersectsHorizontal(widgetB.Left, widgetB.Right));
    }

    [Fact]
    public void ComputeWidgetRect_IgnoresUnrelatedDesktopWindowsAndRespectsUserOffset()
    {
        // Window above taskbar & wide center window should be ignored
        var desktopApp = new ScreenRect(1400, 200, 1800, 900);
        var leftWeather = new ScreenRect(10, 1034, 140, 1076);

        var rect = TaskbarBluetoothGeometry.ComputeWidgetRect(
            Taskbar1080p,
            TrayNotify1080p,
            new[] { desktopApp, leftWeather },
            widgetWidthPx: 140,
            widgetHeightPx: 36,
            gapPx: 6,
            userHorizontalOffsetPx: 24);

        Assert.Equal(1690 - 6 - 24, rect.Right);
    }

    [Fact]
    public void ComputeFlyoutPlacement_CentersHorizontallyDirectlyAboveClickedBluetoothIcon()
    {
        var clickedChip = ScreenRect.FromBounds(1420, 1038, 72, 36); // CenterX = 1456

        var placement = TaskbarBluetoothGeometry.ComputeFlyoutPlacement(
            clickedChip,
            Taskbar1080p,
            Monitor1080p,
            flyoutWidthPx: 340,
            flyoutHeightPx: 260,
            edgeMarginPx: 8,
            verticalGapPx: 8);

        Assert.True(placement.PlacedAboveTaskbar);
        Assert.Equal(1456 - 170, placement.Bounds.Left);
        Assert.Equal(1456, placement.Bounds.CenterX);
        Assert.Equal(1032 - 8 - 260, placement.Bounds.Top);
        Assert.Equal(170, placement.PointerCenterOffsetX);
    }

    [Fact]
    public void ComputeFlyoutPlacement_NearRightMonitorEdge_ClampsCleanlyWhileTrackingIconPointer()
    {
        // Clicked chip very close to right edge (CenterX = 1830)
        var clickedChip = ScreenRect.FromBounds(1800, 1038, 60, 36);

        var placement = TaskbarBluetoothGeometry.ComputeFlyoutPlacement(
            clickedChip,
            Taskbar1080p,
            Monitor1080p,
            flyoutWidthPx: 340,
            flyoutHeightPx: 260,
            edgeMarginPx: 8,
            verticalGapPx: 8);

        Assert.Equal(1920 - 8, placement.Bounds.Right);
        Assert.Equal(1830 - placement.Bounds.Left, placement.PointerCenterOffsetX);
    }

    [Fact]
    public void ComputeFlyoutPlacement_TopDockedTaskbar_PlacesBelowTaskbar()
    {
        var topTaskbar = new ScreenRect(0, 0, 1920, 48);
        var clickedChip = ScreenRect.FromBounds(1500, 6, 70, 36);

        var placement = TaskbarBluetoothGeometry.ComputeFlyoutPlacement(
            clickedChip,
            topTaskbar,
            Monitor1080p,
            flyoutWidthPx: 340,
            flyoutHeightPx: 240,
            edgeMarginPx: 8,
            verticalGapPx: 8);

        Assert.False(placement.PlacedAboveTaskbar);
        Assert.Equal(48 + 8, placement.Bounds.Top);
        Assert.Equal(clickedChip.CenterX, placement.Bounds.CenterX);
    }

    [Fact]
    public void ProjectDevices_RespectsMaxVisibleOverflowAndBatteryFilter()
    {
        var snap = new BluetoothSnapshot
        {
            HasBluetoothAdapter = true,
            IsBluetoothEnabled = true,
            Devices = new List<BluetoothDeviceSnapshot>
            {
                new() { Id = "1", Name = "XM5", IsConnected = true, BatteryPercent = 68, IsCharging = true },
                new() { Id = "2", Name = "Xbox", IsConnected = true, BatteryPercent = 50 },
                new() { Id = "3", Name = "Mouse", IsConnected = true, BatteryPercent = 18 },
                new() { Id = "4", Name = "AirPods", IsConnected = true, BatteryPercent = 86 },
                new() { Id = "5", Name = "OldKeyboard", IsConnected = true, BatteryPercent = null },
                new() { Id = "6", Name = "OfflineBuds", IsConnected = false, BatteryPercent = 90 }
            }
        };

        var projDefault = TaskbarBluetoothGeometry.ProjectDevices(snap, new TaskbarBluetoothSettings { Enabled = true, MaxVisibleDevices = 3 });
        Assert.True(projDefault.ShouldShow);
        Assert.Equal(3, projDefault.VisibleDevices.Count);
        Assert.Equal(1, projDefault.OverflowCount); // 4 devices with battery -> 3 visible + 1 overflow
        Assert.Equal(5, projDefault.AllConnectedDevices.Count); // Flyout still sees all 5 connected devices

        var projIncludeNoBat = TaskbarBluetoothGeometry.ProjectDevices(snap, new TaskbarBluetoothSettings { Enabled = true, MaxVisibleDevices = 3, ShowDevicesWithoutBattery = true });
        Assert.Equal(2, projIncludeNoBat.OverflowCount); // 5 qualifying -> 3 visible + 2 overflow

        var projOff = TaskbarBluetoothGeometry.ProjectDevices(snap with { IsBluetoothEnabled = false }, new TaskbarBluetoothSettings { Enabled = true });
        Assert.False(projOff.ShouldShow);
        Assert.Empty(projOff.VisibleDevices);
    }

    [Fact]
    public void TaskbarBluetoothSettings_NormalizationAndJsonRoundTrip_PreservesValues()
    {
        var raw = new TaskbarBluetoothSettings
        {
            Enabled = true,
            Style = TaskbarBluetoothBatteryStyle.RingInside,
            MaxVisibleDevices = 99,
            LowBatteryThresholdPercent = 1,
            ShowDevicesWithoutBattery = true,
            HorizontalOffsetPx = 999
        };

        var norm = raw.Normalized();
        Assert.Equal(6, norm.MaxVisibleDevices);
        Assert.Equal(5, norm.LowBatteryThresholdPercent);
        Assert.Equal(320, norm.HorizontalOffsetPx);

        var prefs = new AppPreferences { TaskbarBluetooth = norm };
        string json = JsonSerializer.Serialize(prefs);
        var back = JsonSerializer.Deserialize<AppPreferences>(json);
        Assert.NotNull(back);
        Assert.Equal(TaskbarBluetoothBatteryStyle.RingInside, back!.TaskbarBluetooth.Style);
        Assert.Equal(6, back.TaskbarBluetooth.MaxVisibleDevices);
        Assert.True(back.TaskbarBluetooth.ShowDevicesWithoutBattery);
    }

    [Fact]
    public void ComputeWidgetRect_4k200PercentDpi_AvoidsScaledNeighborAndCentersVertically()
    {
        var taskbar4k = new ScreenRect(0, 2064, 3840, 2160);
        var notify4k = new ScreenRect(3380, 2064, 3840, 2160);
        var neighbor4k = new ScreenRect(3140, 2072, 3364, 2152);

        var rect = TaskbarBluetoothGeometry.ComputeWidgetRect(
            taskbar4k,
            notify4k,
            new[] { neighbor4k },
            widgetWidthPx: 320,
            widgetHeightPx: 72,
            gapPx: 12,
            adjacentChainGapPx: 56);

        Assert.Equal(3140 - 12, rect.Right);
        Assert.Equal(320, rect.Width);
        Assert.Equal(2064 + (96 - 72) / 2, rect.Top);
        Assert.False(rect.IntersectsHorizontal(neighbor4k.Left, neighbor4k.Right));
    }

    [Fact]
    public void StyleMetadata_AllSixStylesHaveFriendlyChineseCopyWithoutDevJargon()
    {
        var styles = Enum.GetValues<TaskbarBluetoothBatteryStyle>();
        Assert.Equal(6, styles.Length);
        foreach (var st in styles)
        {
            string name = TaskbarBluetoothGeometry.GetStyleDisplayName(st);
            string desc = TaskbarBluetoothGeometry.GetStyleDescription(st);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.False(string.IsNullOrWhiteSpace(desc));
            Assert.DoesNotContain("GATT", desc, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("HWND", desc, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TrayNotify", desc, StringComparison.OrdinalIgnoreCase);
        }
    }
}

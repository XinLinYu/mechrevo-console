using System.Diagnostics;
using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace Mechrevo.Console.Views;

public sealed partial class BluetoothPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly BluetoothDeviceService _btService = new();
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly DispatcherQueueTimer _debounceTimer;

    private DeviceWatcher? _classicWatcher;
    private DeviceWatcher? _bleWatcher;
    private CancellationTokenSource? _refreshCts;
    private BluetoothSnapshot _snapshot = new();
    private string? _selectedDeviceId;
    private string _activeFilter = "All";
    private DateTime _lastGattEnrichUtc = DateTime.MinValue;
    private bool _suppressSwitch;
    private bool _suppressTaskbarControls;
    private bool _hasLoadedOnce;
    private bool _isVisible;
    private bool _refreshInFlight;

    public BluetoothPage(MainViewModel vm, Action<string> navigate)
    {
        InitializeComponent();
        _vm = vm;
        _navigate = navigate;

        BezierMotionSystem.AttachFlatButtonMotion(BackBtn, BackIco, hoverNudgeX: -3f, hoverNudgeY: 0f);
        BezierMotionSystem.AttachFlatButtonMotion(TaskbarSettingsBtn, TaskbarSettingsIco);
        BezierMotionSystem.AttachFlatButtonMotion(RefreshBtBtn, RefreshBtIco);
        BezierMotionSystem.AttachFlatButtonMotion(OpenSysBtBtn, OpenSysBtIco);
        BezierMotionSystem.AttachFlatButtonMotion(CopyBtInfoBtn, CopyBtInfoIco);

        // Adaptive 30s lightweight PnP refresh ONLY while BluetoothPage is active & foreground
        _pollTimer = DispatcherQueue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(30);
        _pollTimer.IsRepeating = true;
        _pollTimer.Tick += (_, _) =>
        {
            if (_isVisible && !_vm.IsHardwareLocked)
                _ = RefreshAsync(allowBleGatt: (DateTime.UtcNow - _lastGattEnrichUtc).TotalSeconds >= 60, showSpinner: false);
        };

        // 400ms event debounce for OS Bluetooth device arrival/removal/update notifications
        _debounceTimer = DispatcherQueue.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(400);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += (_, _) =>
        {
            if (_isVisible && !_vm.IsHardwareLocked)
                _ = RefreshAsync(allowBleGatt: true, showSpinner: false);
        };

        Loaded += (_, _) =>
        {
            _isVisible = true;
            HeroBatteryOrb.SetExternalPaused(false);
            if (_hasLoadedOnce)
                BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandSummary, BandStage });
            _hasLoadedOnce = true;

            if (!_vm.IsHardwareLocked)
            {
                StartWatchers();
                _pollTimer.Start();
                _ = RefreshAsync(allowBleGatt: true, showSpinner: _snapshot.Devices.Count == 0);
            }
            else
            {
                RenderAll();
            }
        };

        Unloaded += (_, _) =>
        {
            _isVisible = false;
            _pollTimer.Stop();
            _debounceTimer.Stop();
            StopWatchers();
            CancelRefresh();
            HeroBatteryOrb.SetExternalPaused(true);
        };
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppressSwitch = true;
        BtMasterSwitch.IsLightTheme = _vm.IsLightTheme;
        if (!_hasLoadedOnce)
            BtMasterSwitch.SetStateSilently(st.General.BluetoothEnabled);
        _suppressSwitch = false;
        SyncTaskbarSettingsUi(st.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings());
    }

    public void RefreshTelemetry(TelemetrySnapshot telemetry)
    {
        // Bluetooth cadence is decoupled from 1.1s CPU/GPU polling to guarantee zero UI lag and save peripheral battery
    }

    public void OnThemeChanged(bool isLightTheme)
    {
        BtMasterSwitch.IsLightTheme = isLightTheme;
        TaskbarEnabledSwitch.IsLightTheme = isLightTheme;
        TaskbarShowNoBatSwitch.IsLightTheme = isLightTheme;
        EmptyStateIllus.IsLightTheme = isLightTheme;
        HeroDeviceIllus.IsLightTheme = isLightTheme;
        HeroBatteryOrb.IsLightTheme = isLightTheme;
        RenderAll();
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    private void StartWatchers()
    {
        if (_classicWatcher is not null) return;
        try
        {
            _classicWatcher = DeviceInformation.CreateWatcher(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                new[] { "System.Devices.Aep.IsConnected" },
                DeviceInformationKind.AssociationEndpoint);
            _classicWatcher.Added += (_, _) => TriggerDebouncedRefresh();
            _classicWatcher.Updated += (_, _) => TriggerDebouncedRefresh();
            _classicWatcher.Removed += (_, _) => TriggerDebouncedRefresh();
            _classicWatcher.Start();
        }
        catch { }

        try
        {
            _bleWatcher = DeviceInformation.CreateWatcher(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                new[] { "System.Devices.Aep.IsConnected" },
                DeviceInformationKind.AssociationEndpoint);
            _bleWatcher.Added += (_, _) => TriggerDebouncedRefresh();
            _bleWatcher.Updated += (_, _) => TriggerDebouncedRefresh();
            _bleWatcher.Removed += (_, _) => TriggerDebouncedRefresh();
            _bleWatcher.Start();
        }
        catch { }
    }

    private void StopWatchers()
    {
        static void StopOne(ref DeviceWatcher? w)
        {
            if (w is null) return;
            try
            {
                if (w.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    w.Stop();
            }
            catch { }
            w = null;
        }
        StopOne(ref _classicWatcher);
        StopOne(ref _bleWatcher);
    }

    private void TriggerDebouncedRefresh()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVisible || _vm.IsHardwareLocked) return;
            _debounceTimer.Stop();
            _debounceTimer.Start();
        });
    }

    private void CancelRefresh()
    {
        var cts = _refreshCts;
        _refreshCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private async Task RefreshAsync(bool allowBleGatt, bool showSpinner)
    {
        if (_refreshInFlight) return;
        _refreshInFlight = true;
        CancelRefresh();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var ct = cts.Token;

        bool startedHeaderSpin = false;
        if (showSpinner && _snapshot.Devices.Count == 0)
        {
            ListLoadingPanel.Visibility = Visibility.Visible;
            ListEmptyPanel.Visibility = Visibility.Collapsed;
            DeviceListScroll.Visibility = Visibility.Collapsed;
            BezierMotionSystem.StartSpinnerRotation(ListLoadingSpinner);
        }
        else if (showSpinner)
        {
            startedHeaderSpin = true;
            RefreshBtBtn.IsEnabled = false;
            BezierMotionSystem.StartSpinnerRotation(RefreshBtIco);
        }

        try
        {
            // Stage 1: Fast zero-wakeup PnP + AEP snapshot (<200ms typical, 2.5s hard timeout)
            var snap = await _btService.CaptureFastSnapshotAsync(ct);
            if (ct.IsCancellationRequested || !_isVisible) return;

            _snapshot = snap;
            _vm.NotifyBluetoothSummary(snap.Devices.Count(d => d.IsConnected), snap.IsBluetoothEnabled);
            EnsureValidSelection();
            RenderAll();

            // Stage 2: Bounded-concurrency BLE GATT enrichment ONLY for connected BLE devices
            if (allowBleGatt && snap.IsBluetoothEnabled && snap.Devices.Any(d => d.IsConnected))
            {
                _lastGattEnrichUtc = DateTime.UtcNow;
                await _btService.EnrichConnectedBleDevicesAsync(
                    snap.Devices,
                    enriched =>
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (ct.IsCancellationRequested || !_isVisible) return;
                            int idx = _snapshot.Devices.FindIndex(d => d.Id == enriched.Id);
                            if (idx >= 0)
                            {
                                var updatedList = _snapshot.Devices.ToList();
                                updatedList[idx] = enriched;
                                _snapshot = _snapshot with { Devices = updatedList, UpdatedAtLocal = DateTime.Now };
                                RenderAll();
                            }
                        });
                    },
                    ct);
            }
        }
        catch { }
        finally
        {
            BezierMotionSystem.StopSpinnerRotation(ListLoadingSpinner);
            ListLoadingPanel.Visibility = Visibility.Collapsed;
            if (startedHeaderSpin)
            {
                BezierMotionSystem.StopSpinnerRotation(RefreshBtIco);
                RefreshBtBtn.IsEnabled = !_vm.IsHardwareLocked;
            }
            _refreshInFlight = false;
        }
    }

    private void EnsureValidSelection()
    {
        if (_snapshot.Devices.Count == 0)
        {
            _selectedDeviceId = null;
            return;
        }
        if (string.IsNullOrEmpty(_selectedDeviceId) || !_snapshot.Devices.Any(d => d.Id == _selectedDeviceId))
            _selectedDeviceId = _snapshot.Devices[0].Id;
    }

    private void RenderAll()
    {
        bool light = _vm.IsLightTheme;
        var snap = _snapshot;

        _suppressSwitch = true;
        BtMasterSwitch.IsLightTheme = light;
        BtMasterSwitch.SetStateSilently(snap.IsBluetoothEnabled);
        _suppressSwitch = false;

        SummaryAdapterText.Text = string.IsNullOrWhiteSpace(snap.AdapterName) ? "未检测到蓝牙" : snap.AdapterName;

        int connectedCount = snap.Devices.Count(d => d.IsConnected);
        int totalCount = snap.Devices.Count;
        SummaryConnText.Text = !snap.HasBluetoothAdapter
            ? "未检测到适配器"
            : (!snap.IsBluetoothEnabled ? "蓝牙已关闭" : $"{connectedCount} 台已连接 · 共 {totalCount} 台");
        SummaryConnText.Foreground = ThemeBrushHelper.Get(
            snap.IsBluetoothEnabled && connectedCount > 0 ? "AccentTealBrush" : "TextMutedBrush", light);

        var connectedWithBat = snap.Devices.Where(d => d.IsConnected && d.BatteryPercent.HasValue).ToList();
        int chargingCount = connectedWithBat.Count(d => d.IsCharging);
        if (!snap.IsBluetoothEnabled)
        {
            SummaryBatText.Text = "—";
            SummaryBatText.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
        }
        else if (connectedWithBat.Count == 0)
        {
            SummaryBatText.Text = connectedCount > 0 ? "暂无电量信息" : "—";
            SummaryBatText.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
        }
        else
        {
            int minBat = connectedWithBat.Min(d => d.BatteryPercent!.Value);
            SummaryBatText.Text = chargingCount > 0
                ? $"{chargingCount} 台充电中 · 最低 {minBat}%"
                : (minBat <= 20 ? $"最低电量 {minBat}% · 建议充电" : $"最低电量 {minBat}% · 电量充足");
            SummaryBatText.Foreground = ThemeBrushHelper.Get(
                minBat <= 20 ? "AccentRoseBrush" : (chargingCount > 0 ? "AccentGreenBrush" : "AccentTealBrush"), light);
        }

        LastUpdatedText.Text = snap.UpdatedAtLocal == default ? "等待刷新" : $"{snap.UpdatedAtLocal:HH:mm:ss} 更新";

        RenderFilterStrip(connectedCount, totalCount - connectedCount, light);
        RenderDeviceList(light);
        RenderSelectedDetail(light);
    }

    private void RenderFilterStrip(int connected, int offline, bool light)
    {
        FilterAllBtn.Content = $"全部 ({connected + offline})";
        FilterConnBtn.Content = $"已连接 ({connected})";
        FilterOffBtn.Content = $"未连接 ({offline})";

        var actBg = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var normBorder = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        foreach (var btn in new[] { FilterAllBtn, FilterConnBtn, FilterOffBtn })
        {
            bool act = string.Equals(btn.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase);
            btn.Background = act ? actBg : transparent;
            btn.BorderBrush = act ? actFg : normBorder;
            btn.Foreground = act ? actFg : normFg;
        }
    }

    private void RenderDeviceList(bool light)
    {
        DeviceListPanel.Children.Clear();
        EmptyStateIllus.IsLightTheme = light;

        if (!_snapshot.HasBluetoothAdapter)
        {
            DeviceListScroll.Visibility = Visibility.Collapsed;
            ListEmptyPanel.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = "未检测到蓝牙模块";
            EmptyStateSub.Text = "请确认电脑已配备蓝牙硬件并正常安装驱动";
            return;
        }

        if (!_snapshot.IsBluetoothEnabled && _snapshot.Devices.Count == 0)
        {
            DeviceListScroll.Visibility = Visibility.Collapsed;
            ListEmptyPanel.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = "蓝牙已关闭";
            EmptyStateSub.Text = "打开右上角蓝牙开关后即可查看已连接设备与实时电量";
            return;
        }

        var filtered = _activeFilter switch
        {
            "Connected" => _snapshot.Devices.Where(d => d.IsConnected).ToList(),
            "Offline" => _snapshot.Devices.Where(d => !d.IsConnected).ToList(),
            _ => _snapshot.Devices
        };

        if (filtered.Count == 0)
        {
            DeviceListScroll.Visibility = Visibility.Collapsed;
            ListEmptyPanel.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = _activeFilter == "Connected" ? "当前没有已连接的蓝牙设备" : "暂未发现已配对设备";
            EmptyStateSub.Text = "可点击右上角「系统蓝牙设置」连接或配对新的外设";
            return;
        }

        ListEmptyPanel.Visibility = Visibility.Collapsed;
        DeviceListScroll.Visibility = Visibility.Visible;

        var connectedList = filtered.Where(d => d.IsConnected).ToList();
        var offlineList = filtered.Where(d => !d.IsConnected).ToList();

        if (connectedList.Count > 0)
        {
            DeviceListPanel.Children.Add(BuildSectionHeader($"已连接 ({connectedList.Count})", light));
            foreach (var dev in connectedList)
                DeviceListPanel.Children.Add(BuildDeviceRow(dev, light));
        }

        if (offlineList.Count > 0)
        {
            DeviceListPanel.Children.Add(BuildSectionHeader($"未连接 ({offlineList.Count})", light));
            foreach (var dev in offlineList)
                DeviceListPanel.Children.Add(BuildDeviceRow(dev, light));
        }
    }

    private UIElement BuildSectionHeader(string title, bool light) => new Border
    {
        Background = ThemeBrushHelper.Get("SurfaceChromeBrush", light),
        BorderBrush = ThemeBrushHelper.Get("HairlineBrush", light),
        BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(18, 7, 18, 7),
        Child = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeBrushHelper.Get("TextMutedBrush", light)
        }
    };

    private UIElement BuildDeviceRow(BluetoothDeviceSnapshot dev, bool light)
    {
        bool isSelected = string.Equals(dev.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase);
        bool isLow = dev.IsConnected && dev.BatteryPercent.HasValue && dev.BatteryPercent.Value <= 20;

        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var trackBg = ThemeBrushHelper.Get("TrackBgBrush", light);
        var batBrush = GetSemanticBatteryBrush(dev, light);

        var outerBtn = new Button
        {
            Style = (Style)Application.Current.Resources["FlushCellButtonStyle"],
            BorderBrush = hairline,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = isSelected ? tealWash : new SolidColorBrush(Colors.Transparent),
            Opacity = dev.IsConnected ? 1.0 : 0.72
        };

        var grid = new Grid { Padding = new Thickness(0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (isSelected)
        {
            var bar = new Border { Width = 2.5, Background = tealFg, HorizontalAlignment = HorizontalAlignment.Left };
            Grid.SetColumn(bar, 0);
            grid.Children.Add(bar);
        }

        var inner = new Grid { Padding = new Thickness(15, 12, 18, 12), ColumnSpacing = 12 };
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbBox = new Border
        {
            Width = 38,
            Height = 38,
            Background = subtleBg,
            BorderBrush = isSelected ? tealFg : hairlineStrong,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new BluetoothDeviceIllustration
            {
                Category = dev.Category,
                GraphicSize = 26,
                IsConnected = dev.IsConnected,
                IsCharging = dev.IsCharging,
                IsLowBattery = isLow,
                IsLightTheme = light
            }
        };
        Grid.SetColumn(thumbBox, 0);
        inner.Children.Add(thumbBox);

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        topLine.Children.Add(new TextBlock
        {
            Text = dev.Name,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = primaryFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 175
        });

        string shortProto = dev.Transport switch
        {
            BluetoothTransportKind.DualMode => "双模",
            BluetoothTransportKind.Ble => "低功耗",
            BluetoothTransportKind.Classic => "经典",
            _ => ""
        };
        if (!string.IsNullOrEmpty(shortProto))
        {
            topLine.Children.Add(new Border
            {
                Background = subtleBg,
                BorderBrush = hairline,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = shortProto,
                    FontSize = 10,
                    Foreground = dev.IsConnected ? tealFg : mutedFg
                }
            });
        }
        textCol.Children.Add(topLine);

        string subStatus = dev.IsConnected
            ? (dev.IsCharging ? "充电中" : "已连接")
            : FormatLastConnectedShort(dev.LastConnectedLocal);
        textCol.Children.Add(new TextBlock
        {
            Text = $"{dev.CategoryLabel} · {subStatus}",
            FontSize = 11.5,
            Foreground = mutedFg,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textCol, 1);
        inner.Children.Add(textCol);

        // Right Battery Readout + Micro Bar
        if (dev.BatteryPercent.HasValue)
        {
            var batStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
            var batRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Right };
            if (dev.IsCharging)
                batRow.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 11, Foreground = batBrush });
            batRow.Children.Add(new TextBlock
            {
                Text = $"{dev.BatteryPercent.Value}%",
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = batBrush
            });
            batStack.Children.Add(batRow);

            var barHost = new Border { Width = 60, Height = 4, CornerRadius = new CornerRadius(2), Background = trackBg };
            var fill = new Border
            {
                Width = Math.Max(3, 60.0 * dev.BatteryPercent.Value / 100.0),
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = batBrush,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            barHost.Child = fill;
            batStack.Children.Add(barHost);
            Grid.SetColumn(batStack, 2);
            inner.Children.Add(batStack);
        }
        else
        {
            var na = new TextBlock
            {
                Text = "暂不支持",
                FontSize = 11,
                Foreground = mutedFg,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(na, 2);
            inner.Children.Add(na);
        }

        Grid.SetColumn(inner, 1);
        grid.Children.Add(inner);
        outerBtn.Content = grid;

        string capturedId = dev.Id;
        outerBtn.Click += (_, _) =>
        {
            if (_selectedDeviceId != capturedId)
            {
                _selectedDeviceId = capturedId;
                RenderDeviceList(_vm.IsLightTheme);
                RenderSelectedDetail(_vm.IsLightTheme);
                BezierMotionSystem.AnimatePageEnter(DetailContentGrid, fromOffsetY: 5f, fromScale: 1f);
            }
        };

        return outerBtn;
    }

    private void RenderSelectedDetail(bool light)
    {
        var dev = _snapshot.Devices.FirstOrDefault(d => string.Equals(d.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));
        if (dev is null)
        {
            DetailContentGrid.Visibility = Visibility.Collapsed;
            DetailEmptyPanel.Visibility = Visibility.Visible;
            DetailEmptyText.Text = !_snapshot.HasBluetoothAdapter
                ? "当前未检测到可用蓝牙适配器"
                : (!_snapshot.IsBluetoothEnabled ? "打开蓝牙后即可查看设备详情" : "在左侧选择任意蓝牙设备查看详情");
            HeroBatteryOrb.SetExternalPaused(true);
            return;
        }

        DetailEmptyPanel.Visibility = Visibility.Collapsed;
        DetailContentGrid.Visibility = Visibility.Visible;
        HeroBatteryOrb.SetExternalPaused(false);

        bool isLow = dev.IsConnected && dev.BatteryPercent.HasValue && dev.BatteryPercent.Value <= 20;
        var accentBrush = GetSemanticBatteryBrush(dev, light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var secondaryFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);

        HeroDeviceIllus.Category = dev.Category;
        HeroDeviceIllus.IsConnected = dev.IsConnected;
        HeroDeviceIllus.IsCharging = dev.IsCharging;
        HeroDeviceIllus.IsLowBattery = isLow;
        HeroDeviceIllus.IsLightTheme = light;
        HeroStatusDot.Fill = accentBrush;

        HeroDeviceName.Text = dev.Name;
        HeroConnBadgeText.Text = dev.IsConnected ? (dev.IsCharging ? "已连接 · 充电中" : "已连接") : "未连接";
        HeroConnBadgeText.Foreground = accentBrush;
        HeroConnBadge.BorderBrush = dev.IsConnected ? accentBrush : hairlineStrong;
        HeroConnBadge.Background = !dev.IsConnected
            ? subtleBg
            : ThemeBrushHelper.Get(dev.IsCharging ? "AccentGreenWashBrush" : (isLow ? "AccentTealWashBrush" : "AccentTealWashStrongBrush"), light);

        string vendor = string.IsNullOrWhiteSpace(dev.Manufacturer) ? "蓝牙外设" : dev.Manufacturer;
        string model = string.IsNullOrWhiteSpace(dev.ModelName) ? dev.CategoryLabel : dev.ModelName;
        HeroVendorModel.Text = string.Equals(vendor, model, StringComparison.OrdinalIgnoreCase) ? model : $"{vendor} · {model}";

        HeroCapabilitiesPanel.Children.Clear();
        foreach (var cap in dev.FriendlyCapabilities.Take(4))
        {
            HeroCapabilitiesPanel.Children.Add(new Border
            {
                Background = subtleBg,
                BorderBrush = hairline,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = cap, FontSize = 11, Foreground = secondaryFg }
            });
        }

        // Update Dual-Layer Interleaved Liquid Wave Battery Orb
        HeroBatteryOrb.SetBatteryState(dev.BatteryPercent, dev.IsConnected, dev.IsCharging, light);

        // Optional Multi-Battery Cells (e.g. TWS Left / Right / Charging Case)
        MultiBatteryStrip.Children.Clear();
        MultiBatteryStrip.ColumnDefinitions.Clear();
        if (dev.BatteryCells.Count >= 2)
        {
            MultiBatteryStrip.Visibility = Visibility.Visible;
            var trackBg = ThemeBrushHelper.Get("TrackBgBrush", light);
            for (int i = 0; i < dev.BatteryCells.Count; i++)
            {
                var cell = dev.BatteryCells[i];
                MultiBatteryStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cellBrush = cell.IsCharging
                    ? ThemeBrushHelper.Get("AccentGreenBrush", light)
                    : (cell.Percent <= 20 ? ThemeBrushHelper.Get("AccentRoseBrush", light) : ThemeBrushHelper.Get("AccentTealBrush", light));

                var cellGrid = new Grid
                {
                    Padding = new Thickness(24, 10, 24, 10),
                    BorderBrush = hairline,
                    BorderThickness = new Thickness(0, 0, i < dev.BatteryCells.Count - 1 ? 1 : 0, 0)
                };
                var stack = new StackPanel { Spacing = 6 };
                var topRow = new Grid();
                topRow.Children.Add(new TextBlock { Text = cell.Label, FontSize = 11.5, Foreground = secondaryFg, HorizontalAlignment = HorizontalAlignment.Left });
                topRow.Children.Add(new TextBlock
                {
                    Text = cell.IsCharging ? $"{cell.Percent}% 充电中" : $"{cell.Percent}%",
                    FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                    FontSize = 11.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = cellBrush,
                    HorizontalAlignment = HorizontalAlignment.Right
                });
                stack.Children.Add(topRow);

                var barHost = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = trackBg };
                barHost.Child = new Border
                {
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = cellBrush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Width = Math.Max(4, 140.0 * Math.Clamp(cell.Percent, 0, 100) / 100.0)
                };
                stack.Children.Add(barHost);
                cellGrid.Children.Add(stack);
                Grid.SetColumn(cellGrid, i);
                MultiBatteryStrip.Children.Add(cellGrid);
            }
        }
        else
        {
            MultiBatteryStrip.Visibility = Visibility.Collapsed;
        }

        // Friendly specification matrix
        SpecCategory.Text = dev.CategoryLabel;
        SpecTransport.Text = dev.TransportLabel;
        SpecMac.Text = string.IsNullOrWhiteSpace(dev.MacAddress) ? "—" : dev.MacAddress;
        SpecManufacturer.Text = string.IsNullOrWhiteSpace(dev.Manufacturer) ? "—" : dev.Manufacturer;
        SpecModel.Text = string.IsNullOrWhiteSpace(dev.ModelName) ? "—" : dev.ModelName;
        SpecFirmware.Text = string.IsNullOrWhiteSpace(dev.FirmwareVersion) ? "—" : dev.FirmwareVersion;
        SpecSignal.Text = dev.IsConnected ? (string.IsNullOrWhiteSpace(dev.SignalLabel) ? "连接稳定" : dev.SignalLabel) : "—";
        SpecLastConnected.Text = dev.IsConnected ? "当前在线" : FormatLastConnectedFull(dev.LastConnectedLocal);
    }

    private static Brush GetSemanticBatteryBrush(BluetoothDeviceSnapshot dev, bool light)
    {
        if (!dev.IsConnected) return ThemeBrushHelper.Get("TextMutedBrush", light);
        if (dev.IsCharging) return ThemeBrushHelper.Get("AccentGreenBrush", light);
        if (dev.BatteryPercent.HasValue && dev.BatteryPercent.Value <= 20) return ThemeBrushHelper.Get("AccentRoseBrush", light);
        return ThemeBrushHelper.Get("AccentTealBrush", light);
    }

    private static string FormatLastConnectedShort(DateTime? dt)
    {
        if (!dt.HasValue) return "未连接";
        var span = DateTime.Now - dt.Value;
        if (span.TotalMinutes < 60) return $"{Math.Max(1, (int)span.TotalMinutes)} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays} 天前";
        return dt.Value.ToString("yyyy-MM-dd");
    }

    private static string FormatLastConnectedFull(DateTime? dt) =>
        dt.HasValue ? dt.Value.ToString("yyyy-MM-dd HH:mm") : "暂无记录";

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private void FilterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _activeFilter = tag;
            RenderAll();
        }
    }

    private async void RefreshBt_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(RefreshBtIco, scalePeak: 1.15f);
        await RefreshAsync(allowBleGatt: true, showSpinner: true);
    }

    private async void BtMasterSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressSwitch) return;
        bool target = BtMasterSwitch.IsOn;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { BtMasterSwitch, RefreshBtBtn },
            async () =>
            {
                bool ok = await _btService.SetBluetoothRadioEnabledAsync(target);
                if (!ok)
                {
                    _vm.TriggerOsd(new HardwareOsdEvent
                    {
                        Title = "蓝牙开关未能生效",
                        Subtitle = "请在系统蓝牙设置中调整状态",
                        AccentHex = "#F43F5E"
                    });
                }
                else
                {
                    await Task.Delay(350);
                    await RefreshAsync(allowBleGatt: target, showSpinner: false);
                }
            });
    }

    private void OpenSystemBluetooth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch { }
    }

    private void CopyBtInfo_Click(object sender, RoutedEventArgs e)
    {
        var dev = _snapshot.Devices.FirstOrDefault(d => string.Equals(d.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));
        if (dev is null) return;
        BezierMotionSystem.TriggerIconImpulse(CopyBtInfoIco, scalePeak: 1.16f);

        string batStr = dev.BatteryPercent.HasValue
            ? $"{dev.BatteryPercent.Value}%{(dev.IsCharging ? "（充电中）" : "")}"
            : "暂不支持";
        string text = $"{dev.Name}\n设备类型：{dev.CategoryLabel}\n连接方式：{dev.TransportLabel}\n蓝牙地址：{SpecMac.Text}\n品牌厂商：{SpecManufacturer.Text}\n设备型号：{SpecModel.Text}\n固件版本：{SpecFirmware.Text}\n剩余电量：{batStr}";
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        _vm.TriggerOsd(new HardwareOsdEvent
        {
            Title = "设备信息已复制",
            Subtitle = $"已复制「{dev.Name}」的详细参数"
        });
    }

    #region Taskbar Bluetooth Battery Display Settings Modal

    private TaskbarBluetoothSettings GetCurrentTaskbarSettings() =>
        (_vm.State.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();

    public void OpenTaskbarSettingsModal()
    {
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
        TaskbarSettingsBackdrop.Visibility = Visibility.Visible;
        BezierMotionSystem.AnimateModalVisibility(TaskbarSettingsBackdrop, TaskbarSettingsPanel, show: true);
    }

    public bool TryCloseModalOnEscape()
    {
        if (TaskbarSettingsBackdrop.Visibility != Visibility.Visible) return false;
        CloseTaskbarSettingsModal();
        return true;
    }

    private async void OpenTaskbarSettings_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(TaskbarSettingsIco, scalePeak: 1.14f);
        OpenTaskbarSettingsModal();
        // Sync silently in case user switched style from the Windows taskbar right-click menu
        await _vm.RefreshFullStateSilentAsync();
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    private void CloseTaskbarSettingsModal()
    {
        if (TaskbarSettingsBackdrop.Visibility != Visibility.Visible) return;
        BezierMotionSystem.AnimateModalVisibility(TaskbarSettingsBackdrop, TaskbarSettingsPanel, show: false);
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(160);
        t.IsRepeating = false;
        t.Tick += (_, _) => TaskbarSettingsBackdrop.Visibility = Visibility.Collapsed;
        t.Start();
    }

    private void CloseTaskbarSettings_Click(object sender, RoutedEventArgs e) => CloseTaskbarSettingsModal();

    private void TaskbarSettingsBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseTaskbarSettingsModal();

    private void TaskbarSettingsPanel_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void SyncTaskbarSettingsUi(TaskbarBluetoothSettings raw)
    {
        var s = raw.Normalized();
        bool light = _vm.IsLightTheme;

        _suppressTaskbarControls = true;
        try
        {
            TaskbarStatusDot.Fill = ThemeBrushHelper.Get(s.Enabled ? "AccentTealBrush" : "TextMutedBrush", light);
            TaskbarEnabledSwitch.IsLightTheme = light;
            TaskbarEnabledSwitch.SetStateSilently(s.Enabled);

            TaskbarShowNoBatSwitch.IsLightTheme = light;
            TaskbarShowNoBatSwitch.SetStateSilently(s.ShowDevicesWithoutBattery);

            TaskbarOptionsHost.Opacity = s.Enabled ? 1.0 : 0.48;
            TaskbarOptionsHost.IsHitTestVisible = s.Enabled;
            SelectedStyleLabel.Text = $"当前：{TaskbarBluetoothGeometry.GetStyleDisplayName(s.Style)}";

            SelectComboByIntTag(TaskbarMaxDevicesCombo, s.MaxVisibleDevices);
            SelectComboByIntTag(TaskbarLowBatCombo, s.LowBatteryThresholdPercent);

            TaskbarOffsetText.Text = s.HorizontalOffsetPx == 0 ? "0 px" : $"{(s.HorizontalOffsetPx > 0 ? "+" : "")}{s.HorizontalOffsetPx} px";
            TaskbarOffsetResetBtn.Visibility = s.HorizontalOffsetPx == 0 ? Visibility.Collapsed : Visibility.Visible;

            RebuildStylePickerGrid(s, light);
        }
        finally
        {
            _suppressTaskbarControls = false;
        }
    }

    private static void SelectComboByIntTag(ComboBox combo, int target)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out int val) &&
                val == target)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void RebuildStylePickerGrid(TaskbarBluetoothSettings settings, bool light)
    {
        TaskbarStylesGrid.Children.Clear();
        var styles = Enum.GetValues<TaskbarBluetoothBatteryStyle>();
        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var stripBg = new SolidColorBrush(light ? Color.FromArgb(255, 243, 245, 249) : Color.FromArgb(255, 24, 27, 34));

        for (int i = 0; i < styles.Length; i++)
        {
            var style = styles[i];
            bool isSelected = settings.Style == style;
            int row = i / 3;
            int col = i % 3;

            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["FlushCellButtonStyle"],
                Background = isSelected ? tealWash : new SolidColorBrush(Colors.Transparent),
                BorderBrush = hairline,
                BorderThickness = new Thickness(0, 0, col < 2 ? 1 : 0, row == 0 ? 1 : 0),
                Padding = new Thickness(14, 12, 14, 12)
            };

            var content = new StackPanel { Spacing = 9 };

            // Top Title + Selected Pill
            var topRow = new Grid();
            topRow.Children.Add(new TextBlock
            {
                Text = TaskbarBluetoothGeometry.GetStyleDisplayName(style),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primaryFg,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            });

            if (isSelected)
            {
                topRow.Children.Add(new Border
                {
                    Background = tealFg,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(6, 1, 6, 1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "已选用", FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) }
                });
            }
            content.Children.Add(topRow);

            // Simulated Taskbar Visual Preview Pill (Normal 76% + Charging 68%)
            var previewBox = new Border
            {
                Background = stripBg,
                BorderBrush = isSelected ? tealFg : hairlineStrong,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Height = 44,
                Padding = new Thickness(10, 0, 10, 0),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 12,
                    Children =
                    {
                        BuildStylePreviewChip(style, BluetoothDeviceCategory.Gamepad, 76, charging: false, isLow: false, light),
                        new Rectangle { Width = 1, Height = 14, Fill = hairlineStrong },
                        BuildStylePreviewChip(style, BluetoothDeviceCategory.Headphones, 68, charging: true, isLow: false, light)
                    }
                }
            };
            content.Children.Add(previewBox);

            content.Children.Add(new TextBlock
            {
                Text = TaskbarBluetoothGeometry.GetStyleDescription(style),
                FontSize = 10.5,
                Foreground = mutedFg,
                TextWrapping = TextWrapping.Wrap
            });

            btn.Content = content;
            var captured = style;
            btn.Click += async (_, _) =>
            {
                var next = GetCurrentTaskbarSettings() with { Style = captured };
                SyncTaskbarSettingsUi(next);
                await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
            };

            Grid.SetRow(btn, row);
            Grid.SetColumn(btn, col);
            TaskbarStylesGrid.Children.Add(btn);
        }
    }

    private static UIElement BuildStylePreviewChip(
        TaskbarBluetoothBatteryStyle style,
        BluetoothDeviceCategory category,
        int pct,
        bool charging,
        bool isLow,
        bool light)
    {
        var mono = (FontFamily)Application.Current.Resources["MonoFont"];
        var textFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var subFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var trackBg = ThemeBrushHelper.Get("TrackBgBrush", light);
        var greenFg = ThemeBrushHelper.Get("AccentGreenBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var roseFg = ThemeBrushHelper.Get("AccentRoseBrush", light);
        var semFg = charging ? greenFg : (isLow ? roseFg : tealFg);
        var valFg = (charging || isLow) ? semFg : textFg;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new BluetoothDeviceIllustration
        {
            Category = category,
            GraphicSize = 17,
            IsConnected = true,
            IsCharging = charging,
            IsLowBattery = isLow,
            IsLightTheme = light
        });

        switch (style)
        {
            case TaskbarBluetoothBatteryStyle.Percentage:
                if (charging) row.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 9.5, Foreground = greenFg });
                row.Children.Add(new TextBlock { Text = $"{pct}%", FontFamily = mono, FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = valFg, VerticalAlignment = VerticalAlignment.Center });
                break;

            case TaskbarBluetoothBatteryStyle.BatteryWithPercent:
            {
                var batWrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                var body = new Border
                {
                    Width = 17, Height = 10, CornerRadius = new CornerRadius(2),
                    BorderBrush = (charging || isLow) ? semFg : subFg, BorderThickness = new Thickness(1.2), Padding = new Thickness(1.2)
                };
                body.Child = new Border { Width = Math.Max(2, 12.2 * pct / 100.0), CornerRadius = new CornerRadius(0.8), Background = semFg, HorizontalAlignment = HorizontalAlignment.Left };
                batWrap.Children.Add(body);
                batWrap.Children.Add(new Border { Width = 1.8, Height = 4.5, CornerRadius = new CornerRadius(0.6), Background = (charging || isLow) ? semFg : subFg, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(batWrap);
                if (charging) row.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 9, Foreground = greenFg });
                row.Children.Add(new TextBlock { Text = $"{pct}%", FontFamily = mono, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = valFg, VerticalAlignment = VerticalAlignment.Center });
                break;
            }

            case TaskbarBluetoothBatteryStyle.HollowBatteryInside:
            {
                var batWrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                var body = new Border
                {
                    Width = 24, Height = 14, CornerRadius = new CornerRadius(2.4),
                    BorderBrush = (charging || isLow) ? semFg : textFg, BorderThickness = new Thickness(1.25),
                    Child = new TextBlock { Text = $"{pct}", FontFamily = mono, FontSize = 9.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = valFg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };
                batWrap.Children.Add(body);
                batWrap.Children.Add(new Border { Width = 1.8, Height = 5.5, CornerRadius = new CornerRadius(0.7), Background = (charging || isLow) ? semFg : textFg, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(batWrap);
                if (charging) row.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 9, Foreground = greenFg });
                break;
            }

            case TaskbarBluetoothBatteryStyle.SolidBatteryInside:
            {
                var solidTrack = new SolidColorBrush(light ? Color.FromArgb(255, 71, 85, 105) : Color.FromArgb(255, 48, 55, 68));
                var batWrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                var body = new Border
                {
                    Width = 25, Height = 14, CornerRadius = new CornerRadius(2.4),
                    Background = solidTrack, BorderBrush = semFg, BorderThickness = new Thickness(0.8)
                };
                var g = new Grid();
                g.Children.Add(new Border { Width = Math.Max(4, 23.4 * pct / 100.0), CornerRadius = new CornerRadius(1.6), Background = semFg, HorizontalAlignment = HorizontalAlignment.Left });
                g.Children.Add(new TextBlock { Text = $"{pct}", FontFamily = mono, FontSize = 9.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                body.Child = g;
                batWrap.Children.Add(body);
                batWrap.Children.Add(new Border { Width = 1.8, Height = 5.5, CornerRadius = new CornerRadius(0.7), Background = semFg, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(batWrap);
                if (charging) row.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 9, Foreground = greenFg });
                break;
            }

            case TaskbarBluetoothBatteryStyle.RingInside:
            {
                const double size = 23.0;
                const double r = 9.5;
                const double cx = size / 2.0;
                const double cy = size / 2.0;
                double sweepDeg = Math.Clamp(pct, 1, 99.5) * 3.6;
                double rad = (sweepDeg - 90.0) * Math.PI / 180.0;
                double endX = cx + r * Math.Cos(rad);
                double endY = cy + r * Math.Sin(rad);

                var figure = new PathFigure { StartPoint = new Windows.Foundation.Point(cx, cy - r), IsClosed = false };
                figure.Segments.Add(new ArcSegment
                {
                    Point = new Windows.Foundation.Point(endX, endY),
                    Size = new Windows.Foundation.Size(r, r),
                    IsLargeArc = sweepDeg > 180.0,
                    SweepDirection = SweepDirection.Clockwise
                });
                var geo = new PathGeometry();
                geo.Figures.Add(figure);

                var ring = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
                ring.Children.Add(new Ellipse { Width = r * 2, Height = r * 2, Stroke = trackBg, StrokeThickness = 2.1 });
                ring.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = geo,
                    Stroke = semFg,
                    StrokeThickness = 2.1,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
                ring.Children.Add(new TextBlock { Text = $"{pct}", FontFamily = mono, FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = valFg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(ring);
                if (charging) row.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 8.5, Foreground = greenFg });
                break;
            }

            case TaskbarBluetoothBatteryStyle.CompactBar:
            {
                var col = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var numRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
                if (charging) numRow.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 8.5, Foreground = greenFg });
                numRow.Children.Add(new TextBlock { Text = $"{pct}%", FontFamily = mono, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = valFg });
                col.Children.Add(numRow);
                var barHost = new Border { Width = 24, Height = 3, CornerRadius = new CornerRadius(1.5), Background = trackBg };
                barHost.Child = new Border { Width = Math.Max(3, 24.0 * pct / 100.0), CornerRadius = new CornerRadius(1.5), Background = semFg, HorizontalAlignment = HorizontalAlignment.Left };
                col.Children.Add(barHost);
                row.Children.Add(col);
                break;
            }
        }

        return row;
    }

    private async void TaskbarEnabledSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        var next = GetCurrentTaskbarSettings() with { Enabled = TaskbarEnabledSwitch.IsOn };
        SyncTaskbarSettingsUi(next);
        await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
    }

    private async void TaskbarShowNoBatSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        var next = GetCurrentTaskbarSettings() with { ShowDevicesWithoutBattery = TaskbarShowNoBatSwitch.IsOn };
        SyncTaskbarSettingsUi(next);
        await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
    }

    private async void TaskbarMaxDevicesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        if (TaskbarMaxDevicesCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int val))
        {
            var next = GetCurrentTaskbarSettings() with { MaxVisibleDevices = val };
            await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
        }
    }

    private async void TaskbarLowBatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        if (TaskbarLowBatCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int val))
        {
            var next = GetCurrentTaskbarSettings() with { LowBatteryThresholdPercent = val };
            await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
        }
    }

    private async void TaskbarOffsetLeft_Click(object sender, RoutedEventArgs e)
    {
        var cur = GetCurrentTaskbarSettings();
        var next = (cur with { HorizontalOffsetPx = cur.HorizontalOffsetPx + 8 }).Normalized();
        SyncTaskbarSettingsUi(next);
        await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
    }

    private async void TaskbarOffsetRight_Click(object sender, RoutedEventArgs e)
    {
        var cur = GetCurrentTaskbarSettings();
        var next = (cur with { HorizontalOffsetPx = cur.HorizontalOffsetPx - 8 }).Normalized();
        SyncTaskbarSettingsUi(next);
        await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
    }

    private async void TaskbarOffsetReset_Click(object sender, RoutedEventArgs e)
    {
        var next = GetCurrentTaskbarSettings() with { HorizontalOffsetPx = 0 };
        SyncTaskbarSettingsUi(next);
        await _vm.UpdateTaskbarBluetoothSettingsAsync(next);
    }

    #endregion
}

using System.Diagnostics;
using Mechrevo.Console.Services;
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

namespace Mechrevo.Console.Views;

public sealed partial class BluetoothPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly BluetoothDeviceService _btService = new();
    private readonly WirelessL2GraceTracker _usbGraceTracker = new();
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly DispatcherQueueTimer _debounceTimer;
    private readonly DispatcherQueueTimer _settleTimer;

    private WirelessDeviceEventMonitor? _eventMonitor;
    private CancellationTokenSource? _refreshCts;
    private BluetoothSnapshot _snapshot = new();
    private string? _selectedDeviceId;
    private string _activeFilter = "All";
    private DateTime _lastDeepEnrichUtc = DateTime.MinValue;
    private int _settleRetryStage;
    private bool _suppressSwitch;
    private bool _suppressTaskbarControls;
    private bool _hasLoadedOnce;
    private bool _isVisible;
    private bool _refreshInFlight;
    private bool _pendingRefresh;
    private bool _pendingAllowBleGatt;
    private bool _pendingForceFullUsbProbe;

    public BluetoothPage(MainViewModel vm, Action<string> navigate)
    {
        InitializeComponent();
        _vm = vm;
        _navigate = navigate;

        BezierMotionSystem.AttachFlatButtonMotion(ManageUsbBtn, ManageUsbIco);
        BezierMotionSystem.AttachFlatButtonMotion(TaskbarSettingsBtn, TaskbarSettingsIco);
        BezierMotionSystem.AttachFlatButtonMotion(RefreshBtBtn, RefreshBtIco);
        BezierMotionSystem.AttachFlatButtonMotion(OpenSysBtBtn, OpenSysBtIco);
        BezierMotionSystem.AttachFlatButtonMotion(CopyBtInfoBtn, CopyBtInfoIco);
        BezierMotionSystem.AttachFlatButtonMotion(CopyUsbDiagBtn, CopyUsbDiagIco);

        // Foreground-active cadence (ADR-0012): 5s fast Stage 1 (PnP + XInput) / 15s deep Stage 2 (BLE GATT + USB L2)
        _pollTimer = DispatcherQueue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(5);
        _pollTimer.IsRepeating = true;
        _pollTimer.Tick += (_, _) =>
        {
            if (_isVisible && !_vm.IsHardwareLocked)
            {
                bool allowDeep = (DateTime.UtcNow - _lastDeepEnrichUtc).TotalSeconds >= 13.5;
                _ = RefreshAsync(allowBleGatt: allowDeep, showSpinner: false, forceFullUsbProbe: allowDeep);
            }
        };

        // 350ms event debounce for OS Bluetooth / USB / XInput / PnP notifications (incremental USB L2)
        _debounceTimer = DispatcherQueue.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(350);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += (_, _) =>
        {
            if (_isVisible && !_vm.IsHardwareLocked)
                _ = RefreshAsync(allowBleGatt: true, showSpinner: false, forceFullUsbProbe: false);
        };

        // Post-arrival staggered settle retries (+1.6s, +4.2s) so Xbox GIP battery & BLE GATT finish handshaking
        _settleTimer = DispatcherQueue.CreateTimer();
        _settleTimer.IsRepeating = false;
        _settleTimer.Tick += (_, _) =>
        {
            if (!_isVisible || _vm.IsHardwareLocked) return;
            _ = RefreshAsync(allowBleGatt: true, showSpinner: false, forceFullUsbProbe: false);
            if (_settleRetryStage == 1)
            {
                _settleRetryStage = 2;
                _settleTimer.Interval = TimeSpan.FromMilliseconds(2600);
                _settleTimer.Start();
            }
            else
            {
                _settleRetryStage = 0;
            }
        };

        Loaded += (_, _) =>
        {
            _isVisible = true;
            HeroBatteryOrb.SetExternalPaused(false);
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
            _settleTimer.Stop();
            _settleRetryStage = 0;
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
        if (UsbManageBackdrop.Visibility == Visibility.Visible)
            RebuildUsbCandidatesList();
    }

    private void StartWatchers()
    {
        if (SandboxRuntime.IsPureMock || _eventMonitor is not null) return;
        _eventMonitor = new WirelessDeviceEventMonitor(TriggerDebouncedRefresh);
        _eventMonitor.Start();
    }

    private void StopWatchers()
    {
        _eventMonitor?.Dispose();
        _eventMonitor = null;
    }

    private void TriggerDebouncedRefresh(bool needsSettleRetry)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVisible || _vm.IsHardwareLocked) return;
            _debounceTimer.Stop();
            _debounceTimer.Start();

            if (needsSettleRetry)
            {
                _settleTimer.Stop();
                _settleRetryStage = 1;
                _settleTimer.Interval = TimeSpan.FromMilliseconds(1600);
                _settleTimer.Start();
            }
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

    private async Task RefreshAsync(bool allowBleGatt, bool showSpinner, bool forceFullUsbProbe = true)
    {
        if (_refreshInFlight)
        {
            _pendingRefresh = true;
            _pendingAllowBleGatt |= allowBleGatt;
            _pendingForceFullUsbProbe |= forceFullUsbProbe;
            return;
        }
        _refreshInFlight = true;
        _pendingRefresh = false;
        _pendingAllowBleGatt = false;
        _pendingForceFullUsbProbe = false;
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
            if (SandboxRuntime.IsPureMock)
            {
                var mockSnap = SandboxBluetoothProvider.BuildSnapshot(_vm.State.Preferences?.WirelessUsbOverrides);
                _snapshot = mockSnap;
                _vm.NotifyBluetoothSummary(
                    mockSnap.Devices.Count(d => d.IsOnlineOrReceiverPresent && (d.IsUsbWireless || mockSnap.IsBluetoothEnabled)),
                    mockSnap.IsBluetoothEnabled);
                BezierMotionSystem.StopSpinnerRotation(ListLoadingSpinner);
                ListLoadingPanel.Visibility = Visibility.Collapsed;
                EnsureValidSelection();
                RenderAll();
                if (UsbManageBackdrop.Visibility == Visibility.Visible)
                    RebuildUsbCandidatesList();
                return;
            }

            // Stage 1: Multi-channel zero-wakeup Bluetooth + USB L1 wireless receiver snapshot
            var usbOverrides = _vm.State.Preferences?.WirelessUsbOverrides;
            var snap = await _btService.CaptureFastSnapshotAsync(usbOverrides, ct);
            if (ct.IsCancellationRequested || !_isVisible) return;

            var rawFreshDevices = snap.Devices;
            var priorDevicesSnapshot = _snapshot.Devices;
            var mergedStage1 = BluetoothDeviceService.MergeWithPriorUsbEnrichment(rawFreshDevices, priorDevicesSnapshot);
            _snapshot = snap with { Devices = mergedStage1 };
            _vm.NotifyBluetoothSummary(
                _snapshot.Devices.Count(d => d.IsOnlineOrReceiverPresent && (d.IsUsbWireless || _snapshot.IsBluetoothEnabled)),
                snap.IsBluetoothEnabled);
            BezierMotionSystem.StopSpinnerRotation(ListLoadingSpinner);
            ListLoadingPanel.Visibility = Visibility.Collapsed;
            EnsureValidSelection();
            RenderAll();
            if (UsbManageBackdrop.Visibility == Visibility.Visible)
                RebuildUsbCandidatesList();

            // Stage 2: Concurrency-capped BLE GATT (if BT on) + USB L2 protocol enrichment (independent of BT switch!)
            if (allowBleGatt)
            {
                if (forceFullUsbProbe)
                    _lastDeepEnrichUtc = DateTime.UtcNow;
                var enrichTasks = new List<Task>(2);

                if (snap.IsBluetoothEnabled && rawFreshDevices.Any(d => !d.IsUsbWireless && d.IsConnected))
                {
                    enrichTasks.Add(_btService.EnrichConnectedBleDevicesAsync(
                        rawFreshDevices,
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
                                    _snapshot = _snapshot with { Devices = BluetoothDeviceService.SortUnifiedDevices(updatedList), UpdatedAtLocal = DateTime.Now };
                                    RenderAll();
                                }
                            });
                        },
                        ct));
                }

                if (rawFreshDevices.Any(d => d.IsUsbWireless))
                {
                    var presentUsbReceiverIds = rawFreshDevices
                        .Where(d => d.IsUsbWireless)
                        .Select(d => d.Id)
                        .ToList();

                    enrichTasks.Add(Task.Run(async () =>
                    {
                        var enrichedAll = await _btService
                            .EnrichUsbWirelessDevicesAsync(rawFreshDevices, ct, priorDevicesSnapshot, forceFullUsbProbe)
                            .ConfigureAwait(false);
                        if (ct.IsCancellationRequested) return;
                        var enrichedUsb = enrichedAll.Where(d => d.IsUsbWireless).ToList();
                        var gracedUsb = _usbGraceTracker.Apply(enrichedUsb, presentUsbReceiverIds);
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (ct.IsCancellationRequested || !_isVisible) return;
                            var currentBt = _snapshot.Devices.Where(d => !d.IsUsbWireless);
                            var merged = BluetoothDeviceService.SortUnifiedDevices(currentBt.Concat(gracedUsb));
                            _snapshot = _snapshot with { Devices = merged, UpdatedAtLocal = DateTime.Now };
                            _vm.NotifyBluetoothSummary(
                                merged.Count(d => d.IsOnlineOrReceiverPresent && (d.IsUsbWireless || _snapshot.IsBluetoothEnabled)),
                                _snapshot.IsBluetoothEnabled);
                            EnsureValidSelection();
                            RenderAll();
                        });
                    }, ct));
                }

                if (enrichTasks.Count > 0)
                    await Task.WhenAll(enrichTasks);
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

            if (_pendingRefresh && _isVisible && !_vm.IsHardwareLocked)
            {
                bool nextGatt = _pendingAllowBleGatt;
                bool nextFullUsb = _pendingForceFullUsbProbe;
                _pendingRefresh = false;
                _pendingAllowBleGatt = false;
                _pendingForceFullUsbProbe = false;
                DispatcherQueue.TryEnqueue(() => _ = RefreshAsync(allowBleGatt: nextGatt, showSpinner: false, forceFullUsbProbe: nextFullUsb));
            }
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

        string btPart = !snap.HasBluetoothAdapter
            ? "无蓝牙模块"
            : (!snap.IsBluetoothEnabled ? "系统蓝牙已关闭" : (string.IsNullOrWhiteSpace(snap.AdapterName) ? "本机蓝牙" : snap.AdapterName));
        SummaryAdapterText.Text = snap.UsbReceiverCount > 0
            ? $"{btPart} / {snap.UsbReceiverCount} 个接收器"
            : btPart;

        int connectedCount = snap.Devices.Count(d => d.EffectiveConnectionState == WirelessConnectionState.Connected);
        int receiverPresentCount = snap.Devices.Count(d => d.EffectiveConnectionState == WirelessConnectionState.ReceiverPresent);
        int activeCount = connectedCount + receiverPresentCount;
        int offlineCount = snap.Devices.Count - activeCount;

        if (activeCount > 0)
        {
            SummaryConnText.Text = receiverPresentCount > 0
                ? $"{connectedCount} 台已连接 / {receiverPresentCount} 台接收器已接入"
                : $"{connectedCount} 台已连接 / 共 {snap.Devices.Count} 台";
            SummaryConnText.Foreground = ThemeBrushHelper.Get(connectedCount > 0 ? "AccentTealBrush" : "TextPrimaryBrush", light);
        }
        else if (!snap.HasBluetoothAdapter && snap.UsbReceiverCount == 0)
        {
            SummaryConnText.Text = "未检测到蓝牙与接收器";
            SummaryConnText.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
        }
        else
        {
            SummaryConnText.Text = !snap.IsBluetoothEnabled && snap.UsbReceiverCount == 0 ? "蓝牙已关闭" : $"0 台在线 / 共 {snap.Devices.Count} 台";
            SummaryConnText.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
        }

        // Battery summary covers ALL active peripherals (Bluetooth when BT is on + USB wireless regardless of BT switch!)
        var activeWithBat = snap.Devices
            .Where(d => d.IsOnlineOrReceiverPresent && d.BatteryPercent.HasValue && (d.IsUsbWireless || snap.IsBluetoothEnabled))
            .ToList();
        int chargingCount = activeWithBat.Count(d => d.IsCharging);
        if (activeWithBat.Count == 0)
        {
            SummaryBatText.Text = activeCount > 0 ? "暂无电量信息" : "—";
            SummaryBatText.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
        }
        else
        {
            int minBat = activeWithBat.Min(d => d.BatteryPercent!.Value);
            SummaryBatText.Text = chargingCount > 0
                ? $"{chargingCount} 台充电中 / 最低 {minBat}%"
                : (minBat <= 20 ? $"最低电量 {minBat}% / 建议充电" : $"最低电量 {minBat}% / 电量充足");
            SummaryBatText.Foreground = ThemeBrushHelper.Get(
                minBat <= 20 ? "AccentRoseBrush" : (chargingCount > 0 ? "AccentGreenBrush" : "AccentTealBrush"), light);
        }

        LastUpdatedText.Text = snap.UpdatedAtLocal == default ? "等待刷新" : $"{snap.UpdatedAtLocal:HH:mm:ss} 更新";

        RenderFilterStrip(activeCount, offlineCount, light);
        RenderDeviceList(light);
        RenderSelectedDetail(light);
    }

    private void RenderFilterStrip(int onlineOrPresent, int offline, bool light)
    {
        FilterAllBtn.Content = $"全部 ({onlineOrPresent + offline})";
        FilterConnBtn.Content = $"在线 ({onlineOrPresent})";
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

        // Only show empty state when BOTH Bluetooth and USB wireless lists are empty (BT off must NEVER hide USB receivers!)
        if (_snapshot.Devices.Count == 0)
        {
            DeviceListScroll.Visibility = Visibility.Collapsed;
            ListEmptyPanel.Visibility = Visibility.Visible;
            if (!_snapshot.HasBluetoothAdapter)
            {
                EmptyStateTitle.Text = "未检测到蓝牙或无线接收器";
                EmptyStateSub.Text = "插入 2.4G / 5.8G / 星闪 USB 接收器即可观测；若未自动识别可点击右上角「USB 接收器」手动纳管";
            }
            else if (!_snapshot.IsBluetoothEnabled)
            {
                EmptyStateTitle.Text = "系统蓝牙已关闭，且未接入 USB 接收器";
                EmptyStateSub.Text = "打开右上角「系统蓝牙」开关，或插入 USB 无线接收器后即可查看实时状态与电量";
            }
            else
            {
                EmptyStateTitle.Text = "暂未发现无线外设";
                EmptyStateSub.Text = "可在系统蓝牙设置中添加配对设备，或插入 USB 无线接收器";
            }
            return;
        }

        var filtered = _activeFilter switch
        {
            "Connected" => _snapshot.Devices.Where(d => d.IsOnlineOrReceiverPresent).ToList(),
            "Offline" => _snapshot.Devices.Where(d => !d.IsOnlineOrReceiverPresent).ToList(),
            _ => _snapshot.Devices
        };

        if (filtered.Count == 0)
        {
            DeviceListScroll.Visibility = Visibility.Collapsed;
            ListEmptyPanel.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = _activeFilter == "Connected" ? "当前没有在线的无线外设" : "当前没有未连接的设备";
            EmptyStateSub.Text = "可切换筛选查看全部设备，或点击右上角「USB 接收器」管理外部 USB 外设";
            return;
        }

        ListEmptyPanel.Visibility = Visibility.Collapsed;
        DeviceListScroll.Visibility = Visibility.Visible;

        var connectedList = filtered.Where(d => d.EffectiveConnectionState == WirelessConnectionState.Connected).ToList();
        var receiverPresentList = filtered.Where(d => d.EffectiveConnectionState == WirelessConnectionState.ReceiverPresent).ToList();
        var offlineList = filtered.Where(d => d.EffectiveConnectionState == WirelessConnectionState.Offline).ToList();

        if (connectedList.Count > 0)
        {
            DeviceListPanel.Children.Add(BuildSectionHeader($"已连接 ({connectedList.Count})", light));
            foreach (var dev in connectedList)
                DeviceListPanel.Children.Add(BuildDeviceRow(dev, light));
        }

        if (receiverPresentList.Count > 0)
        {
            DeviceListPanel.Children.Add(BuildSectionHeader($"接收器已接入 ({receiverPresentList.Count})", light));
            foreach (var dev in receiverPresentList)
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
        var state = dev.EffectiveConnectionState;
        bool isConn = state == WirelessConnectionState.Connected;
        bool isRxPresent = state == WirelessConnectionState.ReceiverPresent;
        bool isSelected = string.Equals(dev.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase);
        bool isLow = (isConn || isRxPresent) && dev.BatteryPercent.HasValue && dev.BatteryPercent.Value <= 20;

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
            Opacity = isConn ? 1.0 : (isRxPresent ? 0.92 : 0.72)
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
                IsConnected = isConn,
                IsCharging = dev.IsCharging,
                IsLowBattery = isLow,
                IsLightTheme = light
            }
        };
        Grid.SetColumn(thumbBox, 0);
        inner.Children.Add(thumbBox);

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        topLine.Children.Add(new TextBlock
        {
            Text = dev.Name,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = primaryFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 165
        });

        string shortProto = BluetoothDeviceClassifier.GetShortProtocolBadge(dev.Transport);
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
                    Foreground = isConn ? tealFg : (isRxPresent ? primaryFg : mutedFg)
                }
            });
        }
        textCol.Children.Add(topLine);

        string subStatus = state switch
        {
            WirelessConnectionState.Connected => dev.IsCharging ? "充电中" : "已连接",
            WirelessConnectionState.ReceiverPresent => "接收器已接入",
            _ => FormatLastConnectedShort(dev.LastConnectedLocal)
        };
        textCol.Children.Add(new TextBlock
        {
            Text = $"{dev.CategoryLabel} / {subStatus}",
            FontSize = 11.5,
            Foreground = mutedFg,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textCol, 1);
        inner.Children.Add(textCol);

        // Right Battery Readout + Micro Bar
        if ((isConn || isRxPresent) && dev.BatteryPercent.HasValue)
        {
            var batStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
            var batRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            if (dev.IsCharging)
                batRow.Children.Add(new LucideIcon { Glyph = LucideGlyph.Zap, IconSize = 11, Foreground = batBrush });
            batRow.Children.Add(new TextBlock
            {
                Text = $"{dev.BatteryPercent.Value}%",
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = batBrush,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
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
                Text = isRxPresent ? "暂不支持电量" : (isConn ? "暂不支持" : "—"),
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
            DetailEmptyText.Text = _snapshot.Devices.Count == 0
                ? "暂未发现无线外设或已接入的 USB 无线接收器"
                : "在左侧选择任意无线外设查看详情";
            HeroBatteryOrb.SetExternalPaused(true);
            return;
        }

        DetailEmptyPanel.Visibility = Visibility.Collapsed;
        DetailContentGrid.Visibility = Visibility.Visible;
        HeroBatteryOrb.SetExternalPaused(false);

        var state = dev.EffectiveConnectionState;
        bool isConn = state == WirelessConnectionState.Connected;
        bool isRxPresent = state == WirelessConnectionState.ReceiverPresent;
        bool isLow = (isConn || isRxPresent) && dev.BatteryPercent.HasValue && dev.BatteryPercent.Value <= 20;
        var accentBrush = GetSemanticBatteryBrush(dev, light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var secondaryFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);

        HeroDeviceIllus.Category = dev.Category;
        HeroDeviceIllus.IsConnected = isConn;
        HeroDeviceIllus.IsCharging = dev.IsCharging;
        HeroDeviceIllus.IsLowBattery = isLow;
        HeroDeviceIllus.IsLightTheme = light;
        HeroStatusDot.Fill = accentBrush;

        HeroDeviceName.Text = dev.Name;
        HeroConnBadgeText.Text = state switch
        {
            WirelessConnectionState.Connected => dev.IsCharging ? "已连接 / 充电中" : "已连接",
            WirelessConnectionState.ReceiverPresent => dev.BatteryPercent.HasValue ? "接收器已接入 / 标准电量" : "接收器已接入",
            _ => "未连接"
        };
        HeroConnBadgeText.Foreground = isConn ? accentBrush : (isRxPresent ? secondaryFg : ThemeBrushHelper.Get("TextMutedBrush", light));
        HeroConnBadge.BorderBrush = isConn ? accentBrush : hairlineStrong;
        HeroConnBadge.Background = !isConn
            ? subtleBg
            : ThemeBrushHelper.Get(dev.IsCharging ? "AccentGreenWashBrush" : (isLow ? "AccentTealWashBrush" : "AccentTealWashStrongBrush"), light);

        string vendor = string.IsNullOrWhiteSpace(dev.Manufacturer) ? (dev.IsUsbWireless ? "USB 无线外设" : "蓝牙外设") : dev.Manufacturer;
        string model = string.IsNullOrWhiteSpace(dev.ModelName) ? dev.CategoryLabel : dev.ModelName;
        HeroVendorModel.Text = string.Equals(vendor, model, StringComparison.OrdinalIgnoreCase) ? model : $"{vendor} / {model}";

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
        HeroBatteryOrb.SetBatteryState(dev.BatteryPercent, isConn || (isRxPresent && dev.BatteryPercent.HasValue), dev.IsCharging, light);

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
                    : (cell.Percent <= 15
                        ? ThemeBrushHelper.Get("AccentRoseBrush", light)
                        : (cell.Percent <= 25
                            ? ThemeBrushHelper.Get("AccentAmberBrush", light)
                            : ThemeBrushHelper.Get("AccentTealBrush", light)));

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

                double fillPct = Math.Clamp(cell.Percent, 0, 100);
                var barGrid = new Grid { Height = 4, Background = trackBg };
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(fillPct, 0.01), GridUnitType.Star) });
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100.0 - fillPct, 0.01), GridUnitType.Star) });
                if (fillPct > 0)
                {
                    var fillBar = new Border
                    {
                        Height = 4,
                        CornerRadius = new CornerRadius(2),
                        Background = cellBrush
                    };
                    Grid.SetColumn(fillBar, 0);
                    barGrid.Children.Add(fillBar);
                }
                var barHost = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = trackBg, Child = barGrid };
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

        CopyUsbDiagBtn.Visibility = dev.IsUsbWireless && !string.IsNullOrWhiteSpace(dev.DiagnosticDescriptor)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Friendly adaptive specification matrix
        SpecCategory.Text = dev.CategoryLabel;
        SpecTransport.Text = dev.TransportLabel;
        SpecManufacturer.Text = string.IsNullOrWhiteSpace(dev.Manufacturer) ? "—" : dev.Manufacturer;
        SpecFirmware.Text = string.IsNullOrWhiteSpace(dev.FirmwareVersion) ? "—" : dev.FirmwareVersion;

        if (dev.IsUsbWireless)
        {
            SpecMacLabel.Text = "硬件标识 (VID/PID)";
            SpecMac.Text = string.IsNullOrWhiteSpace(dev.UsbHardwareKey) ? "—" : dev.UsbHardwareKey;
            SpecModel.Text = dev.ReceiverSlotIndex.HasValue
                ? $"{(string.IsNullOrWhiteSpace(dev.ModelName) ? dev.Name : dev.ModelName)}（槽位 #{dev.ReceiverSlotIndex.Value}）"
                : (string.IsNullOrWhiteSpace(dev.ModelName) ? "—" : dev.ModelName);

            SpecSignalLabel.Text = "协议通道";
            string protoText = string.IsNullOrWhiteSpace(dev.ProtocolFamily) ? "L1 通用 USB 枚举" : dev.ProtocolFamily;
            if (dev.BatteryVoltageMv.HasValue)
                protoText += $" ({dev.BatteryVoltageMv.Value / 1000.0:F2}V)";
            else if (!string.IsNullOrWhiteSpace(dev.SignalLabel))
                protoText += $" / {dev.SignalLabel}";
            SpecSignal.Text = protoText;

            SpecLastConnectedLabel.Text = "接收器状态";
            SpecLastConnected.Text = state switch
            {
                WirelessConnectionState.Connected => string.IsNullOrWhiteSpace(dev.ReceiverName)
                    ? "无线链路在线"
                    : $"在线（{dev.ReceiverName}）",
                WirelessConnectionState.ReceiverPresent => dev.BatteryPercent.HasValue
                    ? "接收器在位（已读取标准电量，远端链路待确认）"
                    : "接收器在位（远端链路与电量暂不支持读取）",
                _ => "接收器在位，外设已关机或休眠"
            };
        }
        else
        {
            SpecMacLabel.Text = "蓝牙地址";
            SpecMac.Text = string.IsNullOrWhiteSpace(dev.MacAddress) ? "—" : dev.MacAddress;
            SpecModel.Text = string.IsNullOrWhiteSpace(dev.ModelName) ? "—" : dev.ModelName;
            SpecSignalLabel.Text = "信号状态";
            SpecSignal.Text = isConn ? (string.IsNullOrWhiteSpace(dev.SignalLabel) ? "连接稳定" : dev.SignalLabel) : "—";
            SpecLastConnectedLabel.Text = "最近连接";
            string lastConnText = FormatLastConnectedFull(dev.LastConnectedLocal);
            SpecLastConnected.Text = isConn
                ? "当前在线"
                : (dev.LastKnownBatteryPercent.HasValue ? $"{lastConnText}（上次电量 {dev.LastKnownBatteryPercent.Value}%）" : lastConnText);
        }
    }

    private static Brush GetSemanticBatteryBrush(BluetoothDeviceSnapshot dev, bool light)
    {
        var state = dev.EffectiveConnectionState;
        if (state == WirelessConnectionState.Offline) return ThemeBrushHelper.Get("TextMutedBrush", light);
        if (state == WirelessConnectionState.ReceiverPresent && !dev.BatteryPercent.HasValue)
            return ThemeBrushHelper.Get("TextSecondaryBrush", light);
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
        if (SandboxRuntime.IsPureMock)
        {
            SandboxBluetoothProvider.SetMockBluetoothEnabled(target);
            await RefreshAsync(allowBleGatt: false, showSpinner: false);
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = target ? "已模拟开启蓝牙" : "已模拟关闭蓝牙",
                Subtitle = "纯测试模式仅更新界面预览，未修改本机系统蓝牙开关",
                AccentHex = "#14B8A6"
            });
            return;
        }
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
                    await RefreshAsync(allowBleGatt: target, showSpinner: false, forceFullUsbProbe: false);
                }
            });
    }

    private void OpenSystemBluetooth_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsPureMock)
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "纯测试模式未跳转系统设置",
                Subtitle = "如需对接本机真实蓝牙与接收器，请打开无线外设实机测试版",
                AccentHex = "#14B8A6"
            });
            return;
        }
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
        string text = dev.IsUsbWireless
            ? $"{dev.Name}\n设备类型：{dev.CategoryLabel}\n连接方式：{dev.TransportLabel}\n硬件标识：{SpecMac.Text}\n品牌厂商：{SpecManufacturer.Text}\n设备型号：{SpecModel.Text}\n固件版本：{SpecFirmware.Text}\n协议通道：{SpecSignal.Text}\n剩余电量：{batStr}\n诊断特征：{dev.DiagnosticDescriptor}"
            : $"{dev.Name}\n设备类型：{dev.CategoryLabel}\n连接方式：{dev.TransportLabel}\n蓝牙地址：{SpecMac.Text}\n品牌厂商：{SpecManufacturer.Text}\n设备型号：{SpecModel.Text}\n固件版本：{SpecFirmware.Text}\n剩余电量：{batStr}";
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        _vm.TriggerOsd(new HardwareOsdEvent
        {
            Title = "设备信息已复制",
            Subtitle = $"已复制「{dev.Name}」的详细参数"
        });
    }

    private void CopyUsbDiag_Click(object sender, RoutedEventArgs e)
    {
        var dev = _snapshot.Devices.FirstOrDefault(d => string.Equals(d.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));
        if (dev is null || string.IsNullOrWhiteSpace(dev.DiagnosticDescriptor)) return;
        BezierMotionSystem.TriggerIconImpulse(CopyUsbDiagIco, scalePeak: 1.16f);

        var dp = new DataPackage();
        dp.SetText($"{dev.Name} | {dev.TransportLabel} | {dev.ProtocolFamily} | {dev.DiagnosticDescriptor}");
        Clipboard.SetContent(dp);
        _vm.TriggerOsd(new HardwareOsdEvent
        {
            Title = "USB 诊断特征已复制",
            Subtitle = "已复制去敏 VID/PID 与 HID 接口摘要，可用于补充新协议"
        });
    }

    #region Manage External USB Receivers Modal (ADR-0011 Q9)

    private WirelessUsbOverrideSettings GetCurrentUsbOverrides() =>
        (_vm.State.Preferences.WirelessUsbOverrides ?? new WirelessUsbOverrideSettings()).Normalized();

    private void OpenUsbManage_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(ManageUsbIco, scalePeak: 1.14f);
        RebuildUsbCandidatesList();
        BezierMotionSystem.ShowModal(UsbManageBackdrop, UsbManagePanel);
    }

    private void CloseUsbManageModal() =>
        BezierMotionSystem.HideModal(UsbManageBackdrop, UsbManagePanel);

    private void CloseUsbManage_Click(object sender, RoutedEventArgs e) => CloseUsbManageModal();
    private void UsbManageBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseUsbManageModal();
    private void UsbManagePanel_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void RebuildUsbCandidatesList()
    {
        UsbCandidatesPanel.Children.Clear();
        bool light = _vm.IsLightTheme;
        var overrides = GetCurrentUsbOverrides();
        var incSet = new HashSet<string>(overrides.IncludedHardwareKeys, StringComparer.OrdinalIgnoreCase);
        var ignSet = new HashSet<string>(overrides.IgnoredHardwareKeys, StringComparer.OrdinalIgnoreCase);

        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var secondaryFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);

        var list = _snapshot.ExternalUsbCandidates;
        UsbManageCountText.Text = $"检测到 {list.Count} 个外部 USB 外设候选";

        if (list.Count == 0)
        {
            UsbCandidatesPanel.Children.Add(new TextBlock
            {
                Text = "当前未检测到外接 USB 键鼠、耳机或手柄设备。插入无线接收器后点击「刷新」即可查看。",
                FontSize = 12,
                Foreground = mutedFg,
                Margin = new Thickness(20, 28, 20, 28),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return;
        }

        foreach (var cand in list)
        {
            bool isManInc = incSet.Contains(cand.HardwareKey);
            bool isManIgn = ignSet.Contains(cand.HardwareKey);
            bool effectiveIncluded = (cand.AutoDetectedAsWireless && !isManIgn) || isManInc;

            var row = new Grid
            {
                Padding = new Thickness(20, 12, 20, 12),
                BorderBrush = hairline,
                BorderThickness = new Thickness(0, 0, 0, 1),
                ColumnSpacing = 12
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleLine.Children.Add(new TextBlock
            {
                Text = cand.Name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primaryFg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 300
            });

            string statusTag = isManInc
                ? "已手动纳管"
                : (isManIgn ? "已手动忽略" : (cand.AutoDetectedAsWireless ? "自动识别无线" : "自动排除（有线/普通）"));
            titleLine.Children.Add(new Border
            {
                Background = effectiveIncluded ? tealWash : subtleBg,
                BorderBrush = effectiveIncluded ? tealFg : hairline,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = statusTag, FontSize = 10, Foreground = effectiveIncluded ? tealFg : mutedFg, VerticalAlignment = VerticalAlignment.Center }
            });
            left.Children.Add(titleLine);

            string mfgPart = string.IsNullOrWhiteSpace(cand.Manufacturer) ? "" : $"{cand.Manufacturer} / ";
            left.Children.Add(new TextBlock
            {
                Text = $"{mfgPart}{cand.CategoryLabel} / {cand.HardwareKey}",
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 11,
                Foreground = secondaryFg,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(left, 0);
            row.Children.Add(left);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            string capturedKey = cand.HardwareKey;
            string capturedDiag = cand.DiagnosticSummary;
            string capturedName = cand.Name;

            if (isManInc || isManIgn)
            {
                var resetBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                    Height = 26,
                    Padding = new Thickness(10, 0, 10, 0),
                    Content = "恢复自动",
                    FontSize = 11.5
                };
                resetBtn.Click += async (_, _) => await ApplyUsbOverrideAsync(capturedKey, include: null);
                actions.Children.Add(resetBtn);
            }

            if (!effectiveIncluded)
            {
                var incBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                    Height = 26,
                    Padding = new Thickness(10, 0, 10, 0),
                    BorderBrush = tealFg,
                    Background = tealWash,
                    Foreground = tealFg,
                    Content = "标为无线接收器",
                    FontSize = 11.5
                };
                incBtn.Click += async (_, _) => await ApplyUsbOverrideAsync(capturedKey, include: true);
                actions.Children.Add(incBtn);
            }
            else
            {
                var ignBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                    Height = 26,
                    Padding = new Thickness(10, 0, 10, 0),
                    Content = "忽略",
                    FontSize = 11.5
                };
                ignBtn.Click += async (_, _) => await ApplyUsbOverrideAsync(capturedKey, include: false);
                actions.Children.Add(ignBtn);
            }

            if (!string.IsNullOrWhiteSpace(capturedDiag))
            {
                var copyBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Content = "复制特征",
                    FontSize = 11
                };
                copyBtn.Click += (_, _) =>
                {
                    var dp = new DataPackage();
                    dp.SetText($"{capturedName} | {capturedDiag}");
                    Clipboard.SetContent(dp);
                    _vm.TriggerOsd(new HardwareOsdEvent { Title = "特征已复制", Subtitle = capturedKey });
                };
                actions.Children.Add(copyBtn);
            }

            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            UsbCandidatesPanel.Children.Add(row);
        }
    }

    private async Task ApplyUsbOverrideAsync(string hardwareKey, bool? include)
    {
        var cur = GetCurrentUsbOverrides();
        var inc = cur.IncludedHardwareKeys.Where(k => !string.Equals(k, hardwareKey, StringComparison.OrdinalIgnoreCase)).ToList();
        var ign = cur.IgnoredHardwareKeys.Where(k => !string.Equals(k, hardwareKey, StringComparison.OrdinalIgnoreCase)).ToList();

        if (include == true) inc.Add(hardwareKey);
        else if (include == false) ign.Add(hardwareKey);

        var next = new WirelessUsbOverrideSettings { IncludedHardwareKeys = inc, IgnoredHardwareKeys = ign }.Normalized();
        await _vm.UpdateWirelessUsbOverridesAsync(next);
        await RefreshAsync(allowBleGatt: true, showSpinner: false);
        RebuildUsbCandidatesList();
    }

    #endregion

    #region Taskbar Bluetooth Battery Display Settings Modal

    private TaskbarBluetoothSettings GetCurrentTaskbarSettings() =>
        (_vm.State.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();

    public void OpenTaskbarSettingsModal()
    {
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
        BezierMotionSystem.ShowModal(TaskbarSettingsBackdrop, TaskbarSettingsPanel);
    }

    public bool TryCloseModalOnEscape()
    {
        if (UsbManageBackdrop.Visibility == Visibility.Visible)
        {
            CloseUsbManageModal();
            return true;
        }
        if (TaskbarSettingsBackdrop.Visibility == Visibility.Visible)
        {
            CloseTaskbarSettingsModal();
            return true;
        }
        return false;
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
        BezierMotionSystem.HideModal(TaskbarSettingsBackdrop, TaskbarSettingsPanel);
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
            SelectedStyleLabel.Text = TaskbarBluetoothGeometry.GetStyleDisplayName(s.Style);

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

            var content = new StackPanel { Spacing = 10 };

            // Top Title (Selected state conveyed cleanly via Teal title + Teal preview frame + Teal cell wash)
            content.Children.Add(new TextBlock
            {
                Text = TaskbarBluetoothGeometry.GetStyleDisplayName(style),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = isSelected ? tealFg : primaryFg,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            });

            // Simulated Taskbar Visual Preview Pill (Normal 76% + Charging 68%)
            var previewBox = new Border
            {
                Background = stripBg,
                BorderBrush = isSelected ? tealFg : hairlineStrong,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Height = 46,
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

            btn.Content = content;
            var captured = style;
            btn.Click += async (_, _) =>
            {
                SyncTaskbarSettingsUi(GetCurrentTaskbarSettings() with { Style = captured });
                await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { Style = captured });
                SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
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
                numRow.Children.Add(new TextBlock { Text = $"{pct}%", FontFamily = mono, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = valFg, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center });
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
        bool enabled = TaskbarEnabledSwitch.IsOn;
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings() with { Enabled = enabled });
        await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { Enabled = enabled });
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    private async void TaskbarShowNoBatSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        bool showNoBat = TaskbarShowNoBatSwitch.IsOn;
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings() with { ShowDevicesWithoutBattery = showNoBat });
        await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { ShowDevicesWithoutBattery = showNoBat });
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    private async void TaskbarMaxDevicesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        if (TaskbarMaxDevicesCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int val))
        {
            await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { MaxVisibleDevices = val });
            SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
        }
    }

    private async void TaskbarLowBatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskbarControls) return;
        if (TaskbarLowBatCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int val))
        {
            await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { LowBatteryThresholdPercent = val });
            SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
        }
    }

    private async void TaskbarOffsetLeft_Click(object sender, RoutedEventArgs e)
    {
        var cur = GetCurrentTaskbarSettings();
        int nextOffset = Math.Clamp(cur.HorizontalOffsetPx + 8, -240, 320);
        SyncTaskbarSettingsUi(cur with { HorizontalOffsetPx = nextOffset });
        await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { HorizontalOffsetPx = nextOffset });
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    private async void TaskbarOffsetRight_Click(object sender, RoutedEventArgs e)
    {
        var cur = GetCurrentTaskbarSettings();
        int nextOffset = Math.Clamp(cur.HorizontalOffsetPx - 8, -240, 320);
        SyncTaskbarSettingsUi(cur with { HorizontalOffsetPx = nextOffset });
        await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { HorizontalOffsetPx = nextOffset });
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    private async void TaskbarOffsetReset_Click(object sender, RoutedEventArgs e)
    {
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings() with { HorizontalOffsetPx = 0 });
        await _vm.PatchTaskbarBluetoothSettingsAsync(new TaskbarBluetoothSettingsPatch { HorizontalOffsetPx = 0 });
        SyncTaskbarSettingsUi(GetCurrentTaskbarSettings());
    }

    #endregion
}

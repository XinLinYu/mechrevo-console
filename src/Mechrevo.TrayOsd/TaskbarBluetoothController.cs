using System.Diagnostics;
using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace Mechrevo.TrayOsd;

/// <summary>
/// Orchestrates the Windows taskbar Bluetooth battery widget, clicked-icon-centered quick flyout,
/// non-blocking Bluetooth polling (30s PnP / 60s connected BLE GATT, paused when fullscreen/hidden),
/// and real-time bidirectional settings synchronization with Mechrevo.Console (ADR-0008).
/// </summary>
internal sealed class TaskbarBluetoothController : IDisposable
{
    private readonly ConsoleIpcClient _ipc;
    private readonly Action<Action> _invokeUi;
    private readonly Action<string?> _openConsolePage;
    private readonly BluetoothDeviceService _btService = new();
    private readonly TaskbarBluetoothWidgetForm _widgetForm;
    private readonly TaskbarBluetoothFlyoutForm _flyoutForm;
    private readonly System.Windows.Forms.Timer _geometryTimer;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _btDebounceTimer;
    private readonly System.Windows.Forms.Timer _fileDebounceTimer;

    private FileSystemWatcher? _stateWatcher;
    private DeviceWatcher? _classicWatcher;
    private DeviceWatcher? _bleWatcher;
    private DeviceWatcher? _usbHidWatcher;
    private CancellationTokenSource? _refreshCts;

    private ConsoleFullState _latestState = new();
    private TaskbarBluetoothSettings _settings = new();
    private WirelessUsbOverrideSettings _usbOverrides = new();
    private BluetoothSnapshot _snapshot = new();
    private TaskbarEnvironmentSnapshot? _lastEnv;
    private DateTime _lastGattEnrichUtc = DateTime.MinValue;
    private DateTime _lastUsbL2EnrichUtc = DateTime.MinValue;
    private bool _refreshInFlight;
    private bool _pendingRefresh;
    private bool _pendingAllowBleGatt;
    private bool _disposed;

    public TaskbarBluetoothController(
        ConsoleIpcClient ipc,
        Action<Action> invokeUi,
        Action<string?> openConsolePage)
    {
        _ipc = ipc;
        _invokeUi = invokeUi;
        _openConsolePage = openConsolePage;

        _widgetForm = new TaskbarBluetoothWidgetForm();
        _flyoutForm = new TaskbarBluetoothFlyoutForm();

        _widgetForm.ChipLeftClicked += OnChipLeftClicked;
        _widgetForm.StyleSelected += style => _ = ApplySettingsChangeAsync(_settings with { Style = style });
        _widgetForm.RefreshRequested += () => _ = RefreshBluetoothAsync(allowBleGatt: true);
        _widgetForm.OpenBluetoothPageRequested += () => _openConsolePage("bluetooth");
        _widgetForm.HideWidgetRequested += () => _ = ApplySettingsChangeAsync(_settings with { Enabled = false });

        _flyoutForm.RefreshRequested += () => _ = RefreshBluetoothAsync(allowBleGatt: true);
        _flyoutForm.StyleMenuRequested += pt => _widgetForm.ShowQuickStyleContextMenu(pt);
        _flyoutForm.OpenBluetoothPageRequested += () => _openConsolePage("bluetooth");
        _flyoutForm.FlyoutDismissed += () => _widgetForm.SetActiveChipIndex(-1);

        // 750ms lightweight taskbar geometry / third-party icon avoidance / fullscreen / theme tracker
        _geometryTimer = new System.Windows.Forms.Timer { Interval = 750 };
        _geometryTimer.Tick += (_, _) => UpdateLayoutAndVisibility();

        // 30s PnP / 60s connected BLE GATT & USB L2 polling (completely skipped when disabled or fullscreen!)
        _pollTimer = new System.Windows.Forms.Timer { Interval = 30_000 };
        _pollTimer.Tick += (_, _) =>
        {
            if (!_settings.Enabled || (_lastEnv?.IsFullscreenActive ?? false))
                return;
            bool allowDeep = (DateTime.UtcNow - _lastGattEnrichUtc).TotalSeconds >= 60 ||
                             (DateTime.UtcNow - _lastUsbL2EnrichUtc).TotalSeconds >= 60;
            _ = RefreshBluetoothAsync(allowBleGatt: allowDeep);
        };

        // 450ms debounce for OS Bluetooth connection/disconnection events
        _btDebounceTimer = new System.Windows.Forms.Timer { Interval = 450 };
        _btDebounceTimer.Tick += (_, _) =>
        {
            _btDebounceTimer.Stop();
            if (_settings.Enabled && !(_lastEnv?.IsFullscreenActive ?? false))
                _ = RefreshBluetoothAsync(allowBleGatt: true);
        };

        // 150ms debounce for Console -> TrayOsd instant state-file sync
        _fileDebounceTimer = new System.Windows.Forms.Timer { Interval = 150 };
        _fileDebounceTimer.Tick += (_, _) =>
        {
            _fileDebounceTimer.Stop();
            ReloadSettingsFromDisk();
        };

        StartStateFileWatcher();
        ReloadSettingsFromDisk();
        StartBluetoothWatchers();

        _geometryTimer.Start();
        _pollTimer.Start();
        _ = RefreshBluetoothAsync(allowBleGatt: true);
    }

    public void SyncFullState(ConsoleFullState state)
    {
        if (_disposed) return;
        _latestState = state;
        var next = (state.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        var nextOverrides = (state.Preferences.WirelessUsbOverrides ?? new WirelessUsbOverrideSettings()).Normalized();
        bool overridesChanged =
            !nextOverrides.IncludedHardwareKeys.SequenceEqual(_usbOverrides.IncludedHardwareKeys, StringComparer.OrdinalIgnoreCase) ||
            !nextOverrides.IgnoredHardwareKeys.SequenceEqual(_usbOverrides.IgnoredHardwareKeys, StringComparer.OrdinalIgnoreCase);

        if (overridesChanged)
            _usbOverrides = nextOverrides;

        if (next != _settings || overridesChanged)
        {
            bool turnedOn = !_settings.Enabled && next.Enabled;
            _settings = next;
            _invokeUi(() =>
            {
                if (!_settings.Enabled && _flyoutForm.Visible)
                    _flyoutForm.Hide();
                UpdateLayoutAndVisibility();
                if (turnedOn || (overridesChanged && _settings.Enabled))
                    _ = RefreshBluetoothAsync(allowBleGatt: true);
            });
        }
    }

    private void StartStateFileWatcher()
    {
        try
        {
            string? dir = Path.GetDirectoryName(ConsolePaths.StateFilePath);
            string file = Path.GetFileName(ConsolePaths.StateFilePath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file)) return;
            Directory.CreateDirectory(dir);

            _stateWatcher = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler onChanged = (_, _) =>
            {
                if (_disposed) return;
                _invokeUi(() =>
                {
                    _fileDebounceTimer.Stop();
                    _fileDebounceTimer.Start();
                });
            };
            _stateWatcher.Changed += onChanged;
            _stateWatcher.Created += onChanged;
        }
        catch { }
    }

    private void ReloadSettingsFromDisk()
    {
        var st = ConsoleStateStore.TryReadSnapshot(ConsolePaths.StateFilePath);
        if (st is not null)
            SyncFullState(st);
    }

    private async Task ApplySettingsChangeAsync(TaskbarBluetoothSettings updated)
    {
        var normalized = updated.Normalized();
        _settings = normalized;
        var nextPrefs = (_latestState.Preferences ?? new AppPreferences()) with { TaskbarBluetooth = normalized };
        _latestState = _latestState with { Preferences = nextPrefs };

        _invokeUi(() =>
        {
            if (!_settings.Enabled && _flyoutForm.Visible)
                _flyoutForm.Hide();
            UpdateLayoutAndVisibility();
        });

        // Persist through elevated service IPC first; fall back to atomic read-modify-write if service is offline
        try
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdatePreferences, nextPrefs, 900);
            if (resp is { Success: true })
                return;
        }
        catch { }

        await Task.Run(() => ConsoleStateStore.TryUpdateAtomic(
            ConsolePaths.StateFilePath,
            existing => existing with
            {
                Preferences = (existing.Preferences ?? new AppPreferences()) with { TaskbarBluetooth = normalized }
            }));
    }

    private void StartBluetoothWatchers()
    {
        try
        {
            _classicWatcher = DeviceInformation.CreateWatcher(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                new[] { "System.Devices.Aep.IsConnected" },
                DeviceInformationKind.AssociationEndpoint);
            _classicWatcher.Added += (_, _) => TriggerDebouncedBtRefresh();
            _classicWatcher.Updated += (_, _) => TriggerDebouncedBtRefresh();
            _classicWatcher.Removed += (_, _) => TriggerDebouncedBtRefresh();
            _classicWatcher.Start();
        }
        catch { }

        try
        {
            _bleWatcher = DeviceInformation.CreateWatcher(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                new[] { "System.Devices.Aep.IsConnected" },
                DeviceInformationKind.AssociationEndpoint);
            _bleWatcher.Added += (_, _) => TriggerDebouncedBtRefresh();
            _bleWatcher.Updated += (_, _) => TriggerDebouncedBtRefresh();
            _bleWatcher.Removed += (_, _) => TriggerDebouncedBtRefresh();
            _bleWatcher.Start();
        }
        catch { }

        try
        {
            // Watch USB HID arrival/removal so plugging/unplugging 2.4G / 5.8G / NearLink dongles refreshes immediately
            const string hidSelector = "System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\" AND System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True";
            _usbHidWatcher = DeviceInformation.CreateWatcher(hidSelector);
            _usbHidWatcher.Added += (_, _) => TriggerDebouncedBtRefresh();
            _usbHidWatcher.Removed += (_, _) => TriggerDebouncedBtRefresh();
            _usbHidWatcher.Start();
        }
        catch { }
    }

    private void TriggerDebouncedBtRefresh()
    {
        if (_disposed || !_settings.Enabled) return;
        _invokeUi(() =>
        {
            _btDebounceTimer.Stop();
            _btDebounceTimer.Start();
        });
    }

    private async Task RefreshBluetoothAsync(bool allowBleGatt)
    {
        if (_disposed || !_settings.Enabled) return;
        if (_refreshInFlight)
        {
            _pendingRefresh = true;
            _pendingAllowBleGatt |= allowBleGatt;
            return;
        }
        _refreshInFlight = true;
        _pendingRefresh = false;
        _pendingAllowBleGatt = false;

        var oldCts = _refreshCts;
        _refreshCts = new CancellationTokenSource();
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }
        var ct = _refreshCts.Token;

        try
        {
            var snap = await _btService.CaptureFastSnapshotAsync(_usbOverrides, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed) return;

            var rawFreshDevices = snap.Devices;
            var mergedStage1 = BluetoothDeviceService.MergeWithPriorUsbEnrichment(rawFreshDevices, _snapshot.Devices);
            _snapshot = snap with { Devices = mergedStage1 };
            _invokeUi(UpdateLayoutAndVisibility);

            if (allowBleGatt)
            {
                var enrichTasks = new List<Task>(2);

                // Stage 2A: BLE GATT enrichment (only when Bluetooth radio is ON and BLE device connected)
                if (snap.IsBluetoothEnabled && rawFreshDevices.Any(d => !d.IsUsbWireless && d.IsConnected))
                {
                    _lastGattEnrichUtc = DateTime.UtcNow;
                    enrichTasks.Add(_btService.EnrichConnectedBleDevicesAsync(
                        rawFreshDevices,
                        enriched =>
                        {
                            if (ct.IsCancellationRequested || _disposed) return;
                            _invokeUi(() =>
                            {
                                int idx = _snapshot.Devices.FindIndex(d => d.Id == enriched.Id);
                                if (idx >= 0)
                                {
                                    var updatedList = _snapshot.Devices.ToList();
                                    updatedList[idx] = enriched;
                                    _snapshot = _snapshot with { Devices = BluetoothDeviceService.SortUnifiedDevices(updatedList), UpdatedAtLocal = DateTime.Now };
                                    UpdateLayoutAndVisibility();
                                }
                            });
                        },
                        ct));
                }

                // Stage 2B: USB wireless receiver L2 enrichment (independent of Bluetooth radio state!)
                if (rawFreshDevices.Any(d => d.IsUsbWireless))
                {
                    _lastUsbL2EnrichUtc = DateTime.UtcNow;
                    enrichTasks.Add(Task.Run(async () =>
                    {
                        var enrichedAll = await _btService.EnrichUsbWirelessDevicesAsync(rawFreshDevices, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || _disposed) return;
                        _invokeUi(() =>
                        {
                            // Preserve any concurrent BLE GATT updates while swapping USB wireless items
                            var currentBt = _snapshot.Devices.Where(d => !d.IsUsbWireless);
                            var updatedUsb = enrichedAll.Where(d => d.IsUsbWireless);
                            _snapshot = _snapshot with
                            {
                                Devices = BluetoothDeviceService.SortUnifiedDevices(currentBt.Concat(updatedUsb)),
                                UpdatedAtLocal = DateTime.Now
                            };
                            UpdateLayoutAndVisibility();
                        });
                    }, ct));
                }

                if (enrichTasks.Count > 0)
                    await Task.WhenAll(enrichTasks).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            _refreshInFlight = false;
            if (_pendingRefresh && !_disposed && _settings.Enabled && !(_lastEnv?.IsFullscreenActive ?? false))
            {
                bool nextGatt = _pendingAllowBleGatt;
                _pendingRefresh = false;
                _pendingAllowBleGatt = false;
                _invokeUi(() => _ = RefreshBluetoothAsync(allowBleGatt: nextGatt));
            }
        }
    }

    private void UpdateLayoutAndVisibility()
    {
        if (_disposed) return;

        var env = TaskbarProbeHelper.Probe(_widgetForm.Handle, _flyoutForm.Handle);
        _lastEnv = env;

        var projection = TaskbarBluetoothGeometry.ProjectDevices(_snapshot, _settings);

        if (!projection.ShouldShow ||
            !env.TaskbarAvailable ||
            env.TaskbarCollapsedOrHidden ||
            env.IsFullscreenActive)
        {
            _widgetForm.HideWidget();
            if (_flyoutForm.Visible)
                _flyoutForm.Hide();
            return;
        }

        var measured = _widgetForm.MeasureAndPrepare(
            projection.VisibleDevices,
            projection.OverflowCount,
            _settings,
            env.IsLightTaskbar,
            env.DpiScale);

        int gapPx = Math.Max(4, (int)Math.Round(6 * env.DpiScale));
        int chainGapPx = Math.Max(18, (int)Math.Round(28 * env.DpiScale));
        int userOffsetPx = (int)Math.Round(_settings.HorizontalOffsetPx * env.DpiScale);

        var targetRect = TaskbarBluetoothGeometry.ComputeWidgetRect(
            env.TaskbarRect,
            env.TrayNotifyRect,
            env.NeighborObstacles,
            measured.Width,
            measured.Height,
            gapPx: gapPx,
            adjacentChainGapPx: chainGapPx,
            userHorizontalOffsetPx: userOffsetPx);

        if (targetRect.IsEmpty)
        {
            _widgetForm.HideWidget();
            return;
        }

        _widgetForm.ShowAt(targetRect.Left, targetRect.Top);
        _widgetForm.EnsureTopMostZOrder();

        if (_flyoutForm.Visible)
            _flyoutForm.UpdateDevicesIfVisible(projection.AllConnectedDevices, _settings, env.IsLightTaskbar);
    }

    private void OnChipLeftClicked(int chipIndex, ScreenRect chipScreenRect)
    {
        if (_disposed) return;

        // If flyout was JUST dismissed by clicking this same taskbar icon (Deactivate fires before MouseUp), toggle closed cleanly!
        bool justClosedSameChip =
            (DateTime.UtcNow - _flyoutForm.LastDeactivatedUtc).TotalMilliseconds < 240 &&
            _flyoutForm.AnchoredChipIndex == chipIndex;
        if (justClosedSameChip)
        {
            _widgetForm.SetActiveChipIndex(-1);
            return;
        }

        if (_flyoutForm.Visible && _flyoutForm.AnchoredChipIndex == chipIndex)
        {
            _flyoutForm.Hide();
            _widgetForm.SetActiveChipIndex(-1);
            return;
        }

        var env = _lastEnv ?? TaskbarProbeHelper.Probe(_widgetForm.Handle, _flyoutForm.Handle);
        var projection = TaskbarBluetoothGeometry.ProjectDevices(_snapshot, _settings);

        _widgetForm.SetActiveChipIndex(chipIndex);
        _flyoutForm.ShowCenteredAboveIcon(
            chipIndex,
            chipScreenRect,
            env.TaskbarRect,
            env.MonitorRect,
            projection.AllConnectedDevices,
            _settings,
            env.IsLightTaskbar,
            env.DpiScale);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _geometryTimer.Stop();
        _geometryTimer.Dispose();
        _pollTimer.Stop();
        _pollTimer.Dispose();
        _btDebounceTimer.Stop();
        _btDebounceTimer.Dispose();
        _fileDebounceTimer.Stop();
        _fileDebounceTimer.Dispose();

        try { _stateWatcher?.Dispose(); } catch { }
        StopWatcher(ref _classicWatcher);
        StopWatcher(ref _bleWatcher);
        StopWatcher(ref _usbHidWatcher);

        if (_refreshCts is not null)
        {
            try { _refreshCts.Cancel(); } catch { }
            _refreshCts.Dispose();
        }

        _flyoutForm.Dispose();
        _widgetForm.Dispose();
    }

    private static void StopWatcher(ref DeviceWatcher? watcher)
    {
        if (watcher is null) return;
        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
        catch { }
        watcher = null;
    }
}

using System.Diagnostics;
using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;

namespace Mechrevo.TrayOsd;

/// <summary>
/// Orchestrates the Windows taskbar wireless peripheral battery widget, clicked-icon-centered quick flyout,
/// event-driven + non-blocking polling (15s fast Stage 1 / 30s deep BLE GATT &amp; USB L2 with short-sleep grace,
/// paused when fullscreen/hidden with instant exit catch-up), and bidirectional settings sync (ADR-0008 / ADR-0012).
/// </summary>
internal sealed class TaskbarBluetoothController : IDisposable
{
    private readonly ConsoleIpcClient _ipc;
    private readonly Action<Action> _invokeUi;
    private readonly Action<string?> _openConsolePage;
    private readonly bool _sandboxWirelessOnly;
    private readonly BluetoothDeviceService _btService = new();
    private readonly WirelessL2GraceTracker _usbGraceTracker = new();
    private readonly TaskbarBluetoothWidgetForm _widgetForm;
    private readonly TaskbarBluetoothFlyoutForm _flyoutForm;
    private readonly System.Windows.Forms.Timer _geometryTimer;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _btDebounceTimer;
    private readonly System.Windows.Forms.Timer _settleTimer;
    private readonly System.Windows.Forms.Timer _fileDebounceTimer;

    private FileSystemWatcher? _stateWatcher;
    private WirelessDeviceEventMonitor? _eventMonitor;
    private CancellationTokenSource? _refreshCts;

    private ConsoleFullState _latestState = new();
    private bool _hasSyncedState;
    private TaskbarBluetoothSettings _settings = new();
    private long _appliedTaskbarRevision;
    private WirelessUsbOverrideSettings _usbOverrides = new();
    private BluetoothSnapshot _snapshot = new();
    private TaskbarEnvironmentSnapshot? _lastEnv;
    private ScreenRect _lastValidTaskbarRect;
    private ScreenRect _lastValidTrayNotifyRect;
    private DateTime _lastDeepEnrichUtc = DateTime.MinValue;
    private int _settleRetryStage;
    private bool _wasFullscreenActive;
    private bool _refreshInFlight;
    private bool _pendingRefresh;
    private bool _pendingAllowBleGatt;
    private bool _pendingForceFullUsbProbe;
    private int _pendingPatchCount;
    private bool _disposed;

    public TaskbarBluetoothController(
        ConsoleIpcClient ipc,
        Action<Action> invokeUi,
        Action<string?> openConsolePage,
        bool sandboxWirelessOnly = false)
    {
        _ipc = ipc;
        _invokeUi = invokeUi;
        _openConsolePage = openConsolePage;
        _sandboxWirelessOnly = sandboxWirelessOnly;

        _widgetForm = new TaskbarBluetoothWidgetForm();
        _flyoutForm = new TaskbarBluetoothFlyoutForm();

        _widgetForm.ChipLeftClicked += OnChipLeftClicked;
        _widgetForm.StyleSelected += style => _ = ApplySettingsPatchAsync(new TaskbarBluetoothSettingsPatch { Style = style });
        _widgetForm.RefreshRequested += () => _ = RefreshBluetoothAsync(allowBleGatt: true);
        _widgetForm.OpenBluetoothPageRequested += () => _openConsolePage("bluetooth");
        _widgetForm.HideWidgetRequested += () => _ = ApplySettingsPatchAsync(new TaskbarBluetoothSettingsPatch { Enabled = false });

        _flyoutForm.RefreshRequested += () => _ = RefreshBluetoothAsync(allowBleGatt: true);
        _flyoutForm.StyleMenuRequested += pt => _widgetForm.ShowQuickStyleContextMenu(pt);
        _flyoutForm.OpenBluetoothPageRequested += () => _openConsolePage("bluetooth");
        _flyoutForm.FlyoutDismissed += () => _widgetForm.SetActiveChipIndex(-1);

        // 750ms lightweight taskbar geometry / third-party icon avoidance / Z-order / fullscreen / theme tracker
        _geometryTimer = new System.Windows.Forms.Timer { Interval = 750 };
        _geometryTimer.Tick += (_, _) => UpdateLayoutAndVisibility();

        // 15s fast Stage 1 / 30s deep BLE GATT & USB L2 polling (skipped when disabled or fullscreen, ADR-0012)
        _pollTimer = new System.Windows.Forms.Timer { Interval = 15_000 };
        _pollTimer.Tick += (_, _) =>
        {
            if (!_settings.Enabled || (_lastEnv?.IsFullscreenActive ?? false))
                return;
            bool allowDeep = (DateTime.UtcNow - _lastDeepEnrichUtc).TotalSeconds >= 28.0;
            _ = RefreshBluetoothAsync(allowBleGatt: allowDeep, forceFullUsbProbe: allowDeep);
        };

        // 400ms debounce for OS Bluetooth / USB / XInput / PnP notifications (incremental USB L2)
        _btDebounceTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _btDebounceTimer.Tick += (_, _) =>
        {
            _btDebounceTimer.Stop();
            if (_settings.Enabled && !(_lastEnv?.IsFullscreenActive ?? false))
                _ = RefreshBluetoothAsync(allowBleGatt: true, forceFullUsbProbe: false);
        };

        // Post-arrival staggered settle retries (+1.6s, +4.2s) for Xbox GIP battery & BLE GATT handshake
        _settleTimer = new System.Windows.Forms.Timer { Interval = 1600 };
        _settleTimer.Tick += (_, _) =>
        {
            _settleTimer.Stop();
            if (_disposed || !_settings.Enabled || (_lastEnv?.IsFullscreenActive ?? false))
            {
                _settleRetryStage = 0;
                return;
            }
            _ = RefreshBluetoothAsync(allowBleGatt: true, forceFullUsbProbe: false);
            if (_settleRetryStage == 1)
            {
                _settleRetryStage = 2;
                _settleTimer.Interval = 2600;
                _settleTimer.Start();
            }
            else
            {
                _settleRetryStage = 0;
            }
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

    public void SyncFullState(ConsoleFullState state, bool forceAdoptTaskbar = false)
    {
        if (_disposed) return;
        _invokeUi(() => ApplySyncedFullStateOnUi(state, forceAdoptTaskbar));
    }

    private void ApplySyncedFullStateOnUi(ConsoleFullState state, bool forceAdoptTaskbar)
    {
        if (_disposed) return;
        long incomingRev = state.Preferences.TaskbarBluetoothRevision;
        bool staleTaskbarSnapshot = !forceAdoptTaskbar && (_pendingPatchCount > 0 || incomingRev < _appliedTaskbarRevision);

        _latestState = staleTaskbarSnapshot
            ? state with
            {
                Preferences = state.Preferences with
                {
                    TaskbarBluetooth = _settings,
                    TaskbarBluetoothRevision = _appliedTaskbarRevision
                }
            }
            : state;
        _hasSyncedState = true;

        var next = staleTaskbarSnapshot
            ? _settings
            : (state.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        if (!staleTaskbarSnapshot)
            _appliedTaskbarRevision = incomingRev;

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
            if (!_settings.Enabled && _flyoutForm.Visible)
                _flyoutForm.Hide();
            UpdateLayoutAndVisibility();
            if (turnedOn || (overridesChanged && _settings.Enabled))
                _ = RefreshBluetoothAsync(allowBleGatt: true);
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
            ApplySyncedFullStateOnUi(st, forceAdoptTaskbar: false);
    }

    private async Task ApplySettingsPatchAsync(TaskbarBluetoothSettingsPatch taskbarPatch)
    {
        var normalized = taskbarPatch.ApplyTo(_settings);
        _settings = normalized;
        _pendingPatchCount++;

        if (!_hasSyncedState)
        {
            var disk = ConsoleStateStore.TryReadSnapshot(ConsolePaths.StateFilePath);
            if (disk is not null)
            {
                _latestState = disk;
                _hasSyncedState = true;
            }
        }

        _invokeUi(() =>
        {
            if (!_settings.Enabled && _flyoutForm.Visible)
                _flyoutForm.Hide();
            UpdateLayoutAndVisibility();
        });

        TaskbarPatchPersistenceResult result;
        try
        {
            result = await TaskbarBluetoothPersistence.PersistPatchAsync(
                taskbarPatch,
                ConsolePaths.StateFilePath,
                offlineOnly: _sandboxWirelessOnly,
                sendPatchAsync: patch => _ipc.SendDetailedAsync(IpcConstants.CmdPatchPreferences, patch, connectTimeoutMs: 450, totalTimeoutMs: 1500),
                queryStateAsync: () => _ipc.SendDetailedAsync(IpcConstants.CmdGetFullState, null, connectTimeoutMs: 450, totalTimeoutMs: 1500));
        }
        finally
        {
            _pendingPatchCount = Math.Max(0, _pendingPatchCount - 1);
        }

        if (_pendingPatchCount > 0)
            return;

        if (result.AuthoritativeState is { } authState)
        {
            SyncFullState(authState, forceAdoptTaskbar: true);
            return;
        }

        if (result.Outcome != TaskbarPatchPersistenceOutcome.AppliedByService)
            ReloadSettingsFromDisk();
    }

    private void StartBluetoothWatchers()
    {
        _eventMonitor = new WirelessDeviceEventMonitor(TriggerDebouncedBtRefresh);
        _eventMonitor.Start();
    }

    private void TriggerDebouncedBtRefresh(bool needsSettleRetry)
    {
        if (_disposed || !_settings.Enabled) return;
        _invokeUi(() =>
        {
            if (_disposed || !_settings.Enabled) return;
            _btDebounceTimer.Stop();
            _btDebounceTimer.Start();

            if (needsSettleRetry)
            {
                _settleTimer.Stop();
                _settleRetryStage = 1;
                _settleTimer.Interval = 1600;
                _settleTimer.Start();
            }
        });
    }

    private async Task RefreshBluetoothAsync(bool allowBleGatt, bool forceFullUsbProbe = true)
    {
        if (_disposed || !_settings.Enabled) return;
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
            var priorDevicesSnapshot = _snapshot.Devices;
            var mergedStage1 = BluetoothDeviceService.MergeWithPriorUsbEnrichment(rawFreshDevices, priorDevicesSnapshot);
            _snapshot = snap with { Devices = mergedStage1 };
            _invokeUi(UpdateLayoutAndVisibility);

            if (allowBleGatt)
            {
                if (forceFullUsbProbe)
                    _lastDeepEnrichUtc = DateTime.UtcNow;
                var enrichTasks = new List<Task>(2);

                // Stage 2A: BLE GATT enrichment (only when Bluetooth radio is ON and BLE device connected)
                if (snap.IsBluetoothEnabled && rawFreshDevices.Any(d => !d.IsUsbWireless && d.IsConnected))
                {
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

                // Stage 2B: USB wireless receiver L2 enrichment with incremental filtering & short-sleep grace retention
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
                        if (ct.IsCancellationRequested || _disposed) return;
                        var enrichedUsb = enrichedAll.Where(d => d.IsUsbWireless).ToList();
                        var gracedUsb = _usbGraceTracker.Apply(enrichedUsb, presentUsbReceiverIds);
                        _invokeUi(() =>
                        {
                            // Preserve any concurrent BLE GATT updates while swapping USB wireless items
                            var currentBt = _snapshot.Devices.Where(d => !d.IsUsbWireless);
                            _snapshot = _snapshot with
                            {
                                Devices = BluetoothDeviceService.SortUnifiedDevices(currentBt.Concat(gracedUsb)),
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
                bool nextFullUsb = _pendingForceFullUsbProbe;
                _pendingRefresh = false;
                _pendingAllowBleGatt = false;
                _pendingForceFullUsbProbe = false;
                _invokeUi(() => _ = RefreshBluetoothAsync(allowBleGatt: nextGatt, forceFullUsbProbe: nextFullUsb));
            }
        }
    }

    private void UpdateLayoutAndVisibility()
    {
        if (_disposed) return;

        var env = TaskbarProbeHelper.Probe(_widgetForm.Handle, _flyoutForm.Handle);
        bool exitedFullscreen = _wasFullscreenActive && !env.IsFullscreenActive;
        _wasFullscreenActive = env.IsFullscreenActive;
        _lastEnv = env;

        if (exitedFullscreen && _settings.Enabled)
            _ = RefreshBluetoothAsync(allowBleGatt: true);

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

        var effectiveTrayNotifyRect = env.TrayNotifyRect;
        if (!effectiveTrayNotifyRect.IsEmpty)
        {
            _lastValidTaskbarRect = env.TaskbarRect;
            _lastValidTrayNotifyRect = effectiveTrayNotifyRect;
        }
        else if (env.TaskbarRect == _lastValidTaskbarRect && !_lastValidTrayNotifyRect.IsEmpty)
        {
            effectiveTrayNotifyRect = _lastValidTrayNotifyRect;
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
            effectiveTrayNotifyRect,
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
        _widgetForm.EnsureTopMostZOrder(env.ShellTrayHwnd);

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
        _settleTimer.Stop();
        _settleTimer.Dispose();
        _fileDebounceTimer.Stop();
        _fileDebounceTimer.Dispose();

        try { _stateWatcher?.Dispose(); } catch { }
        _eventMonitor?.Dispose();
        _eventMonitor = null;

        if (_refreshCts is not null)
        {
            try { _refreshCts.Cancel(); } catch { }
            _refreshCts.Dispose();
        }

        _flyoutForm.Dispose();
        _widgetForm.Dispose();
    }
}

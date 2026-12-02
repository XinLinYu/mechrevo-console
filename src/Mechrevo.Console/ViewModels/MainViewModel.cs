using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Mechrevo.Console.Services;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace Mechrevo.Console.ViewModels;

public sealed record CommandPaletteItem(string Id, string Title, string Subtitle, string Category, LucideGlyph Icon, string TargetPage, Action Execute);

public enum PrivilegeElevationReason
{
    Diagnostics = 0,
    MuxSwitch = 1,
    GeneralToggle = 2,
    RetryHardwareRead = 3
}

public sealed record PrivilegeElevationRequest(
    PrivilegeElevationReason Reason,
    string Title,
    string Subtitle,
    string Body,
    Func<Task>? ContinueAfterTakeoverAsync = null);

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ConsoleBackendClient _backend;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly DispatcherQueueTimer _backgroundGuardianTimer;
    private readonly AppBindingEvaluator _localBindingEvaluator = new();
    private readonly SystemPowerSuspendWatcher _suspendWatcher = new();
    private readonly GitHubReleaseUpdater _updater = new();
    private bool _isWindowMinimized;
    private bool _pollingBusy;
    private bool _guardianBusy;
    private bool _kbIdleAsleep;
    private bool _lastAcOnline = true;
    private bool _acStateInitialized;

    [ObservableProperty] private ConsoleFullState _state = new();
    [ObservableProperty] private string _currentPageKey = "overview";
    [ObservableProperty] private bool _isLightTheme;
    [ObservableProperty] private ThemePreference _themePreference = ThemePreference.System;
    [ObservableProperty] private bool _isBatterySimulated;
    [ObservableProperty] private bool _isConnectedToElevatedService;
    [ObservableProperty] private bool _isHardwareLocked;
    [ObservableProperty] private string _statusBannerText = "";
    [ObservableProperty] private bool _isStatusBannerVisible;
    [ObservableProperty] private HardwareOsdEvent? _activeOsdEvent;

    public event Action<ConsoleFullState>? StateRefreshed;
    public event Action<TelemetrySnapshot>? TelemetrySampled;
    public event Action<HardwareOsdEvent>? OsdRequested;
    public event Action<string>? NavigateRequested;
    public event Action<UpdateStateSnapshot>? UpdateStateChanged;
    public event Action? UpdateModalRequested;
    public event Action<int, bool>? BluetoothSummaryChanged;
    public event Action<bool>? HardwareLockStateChanged;
    public event Action? ExperimentalModalRequested;
    public event Action? CopyDiagnosticsRequested;
    public event Action<PrivilegeElevationRequest>? PrivilegeElevationRequested;

    public void RequestPrivilegeElevation(PrivilegeElevationRequest request) =>
        PrivilegeElevationRequested?.Invoke(request);

    public bool ForceCompatibleOverride { get; set; }
    public int BluetoothConnectedCount { get; private set; }
    public bool BluetoothRadioEnabled { get; private set; } = true;

    public ConsoleBackendClient Backend => _backend;
    public UpdateStateSnapshot UpdateState => _updater.CurrentState;
    public string AppVersionDisplay => AppVersionInfo.DisplayVersion;
    public bool EffectiveOnBattery => IsBatterySimulated || !State.Telemetry.AcOnline;
    public bool CanUnlockExperimental => State.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
    public bool IsExperimentalReadOnlyLocked => IsHardwareLocked && CanUnlockExperimental;
    public string? ActiveBindingRuleId => _localBindingEvaluator.ActiveRuleId;

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _backend = new ConsoleBackendClient();
        _backend.OsdEventReceived += evt => _dispatcher.TryEnqueue(() =>
        {
            // External hardware Fn-key event: refresh full state & show toast once if OSD enabled
            _ = RefreshFullStateSilentAsync();
            if (State.General.OsdEnabled)
                TriggerOsd(evt);
        });

        _pollTimer = _dispatcher.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _pollTimer.Tick += async (_, _) => await PollTelemetryAsync();

        _backgroundGuardianTimer = _dispatcher.CreateTimer();
        _backgroundGuardianTimer.Interval = TimeSpan.FromSeconds(2);
        _backgroundGuardianTimer.Tick += async (_, _) => await RunSessionGuardianTickAsync();

        _suspendWatcher.SuspendStateChanged += OnSystemSuspendChanged;
        _updater.StateChanged += snap => _dispatcher.TryEnqueue(() => UpdateStateChanged?.Invoke(snap));
    }

    public async Task<UpdateStateSnapshot> CheckForUpdatesAsync(bool isManual = false, CancellationToken ct = default)
    {
        if (SandboxRuntime.IsSandbox)
        {
            if (isManual)
            {
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "测试模式已屏蔽在线更新",
                    Subtitle = $"当前版本 {AppVersionInfo.DisplayVersion}（本地隔离测试环境）",
                    AccentHex = "#14B8A6"
                });
            }
            return _updater.CurrentState;
        }

        if (isManual && _updater.CurrentState.HasActiveUpdate)
        {
            UpdateModalRequested?.Invoke();
            return _updater.CurrentState;
        }

        var result = await _updater.CheckAndAutoDownloadAsync(isManual, ct);
        if (isManual)
        {
            if (result.HasActiveUpdate)
            {
                UpdateModalRequested?.Invoke();
            }
            else if (result.Stage == UpdateStage.UpToDate)
            {
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "当前已是最新版本",
                    Subtitle = $"当前版本 {AppVersionInfo.DisplayVersion}，无需升级",
                    AccentHex = "#14B8A6"
                });
            }
            else if (result.Stage == UpdateStage.Failed)
            {
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "检查更新未完成",
                    Subtitle = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "请稍后检查网络连接后重试" : result.ErrorMessage,
                    AccentHex = "#F43F5E"
                });
            }
        }
        return result;
    }

    public void RequestOpenUpdateModal() => UpdateModalRequested?.Invoke();

    public void NotifyBluetoothSummary(int connectedCount, bool isEnabled)
    {
        BluetoothConnectedCount = connectedCount;
        BluetoothRadioEnabled = isEnabled;
        BluetoothSummaryChanged?.Invoke(connectedCount, isEnabled);
    }

    public async Task RefreshBluetoothBadgeAsync()
    {
        if (IsHardwareLocked) return;
        if (SandboxRuntime.IsPureMock)
        {
            var mockSnap = SandboxBluetoothProvider.BuildSnapshot(State.Preferences?.WirelessUsbOverrides);
            int mockCount = mockSnap.Devices.Count(d => d.IsOnlineOrReceiverPresent && (d.IsUsbWireless || mockSnap.IsBluetoothEnabled));
            _dispatcher.TryEnqueue(() => NotifyBluetoothSummary(mockCount, mockSnap.IsBluetoothEnabled));
            return;
        }
        try
        {
            var svc = new BluetoothDeviceService();
            var overrides = State.Preferences?.WirelessUsbOverrides;
            var snap = await svc.CaptureFastSnapshotAsync(overrides);
            int activeCount = snap.Devices.Count(d => d.IsOnlineOrReceiverPresent && (d.IsUsbWireless || snap.IsBluetoothEnabled));
            _dispatcher.TryEnqueue(() => NotifyBluetoothSummary(activeCount, snap.IsBluetoothEnabled));
        }
        catch { }
    }

    public async Task InitializeAsync()
    {
        var full = await _backend.GetFullStateAsync();
        ThemePreference = full.Preferences.Theme;
        _lastAcOnline = full.Telemetry.AcOnline;
        _acStateInitialized = true;
        ApplyState(full, notifyLockTransition: false);
        if (!IsHardwareLocked)
            _ = RefreshBluetoothBadgeAsync();
    }

    public async Task ReconnectBackendAsync()
    {
        var full = await _backend.ReconnectAsync();
        ApplyState(full, notifyLockTransition: true);
    }

    public async Task<(bool Success, string Message)> SetExperimentalCompatibilityAsync(bool enable)
    {
        var (ok, msg, st) = await _backend.SetExperimentalCompatibilityAsync(enable);
        ApplyState(st, notifyLockTransition: true);
        return (ok, msg);
    }

    public string BuildDiagnosticReport() =>
        OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(State, AppVersionDisplay);

    public async Task<string> BuildDiagnosticReportAsync()
    {
        HardwareDiagnosticSnapshot? deep = null;
        try
        {
            deep = await _backend.GetDeepDiagnosticsAsync();
        }
        catch { }
        if (SandboxRuntime.IsSandbox)
        {
            return OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(
                State,
                AppVersionDisplay,
                oemEntries: Array.Empty<OemStartupDiagnosticEntry>(),
                deep: deep);
        }
        return OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(State, AppVersionDisplay, deep: deep);
    }

    public async Task RefreshFullStateSilentAsync()
    {
        try
        {
            var full = await _backend.GetFullStateAsync();
            ApplyState(full);
        }
        catch { }
    }

    public void SetWindowMinimized(bool minimized)
    {
        _isWindowMinimized = minimized;
        UpdatePollingCadence();
    }

    private void UpdatePollingCadence()
    {
        bool onBat = EffectiveOnBattery;
        BezierMotionSystem.BatteryPowerDisciplineActive = onBat;
        if (_isWindowMinimized)
            _pollTimer.Interval = TimeSpan.FromSeconds(4);
        else if (onBat)
            _pollTimer.Interval = TimeSpan.FromMilliseconds(2000);
        else
            _pollTimer.Interval = TimeSpan.FromMilliseconds(1100);
    }

    private async Task PollTelemetryAsync()
    {
        if (_pollingBusy) return;
        _pollingBusy = true;
        try
        {
            if (!_backend.ConnectedToElevatedService)
            {
                var promoted = await _backend.TryPromoteToElevatedServiceAsync();
                if (promoted is not null)
                {
                    ApplyState(promoted);
                    TelemetrySampled?.Invoke(promoted.Telemetry);
                    return;
                }
            }

            var snap = await _backend.GetTelemetryAsync();
            State = State with
            {
                Telemetry = snap,
                Safety = State.Safety with { OnBatteryPower = EffectiveOnBattery }
            };
            IsConnectedToElevatedService = _backend.ConnectedToElevatedService;
            UpdatePollingCadence();
            TelemetrySampled?.Invoke(snap);

            // Battery Auto-Save active enforcement when unplugging AC adapter
            if (!IsHardwareLocked && _acStateInitialized && _lastAcOnline && !snap.AcOnline &&
                State.Preferences.BatteryAutoSaveEnabled &&
                (State.Performance.Mode == OperatingMode.Turbo || State.Performance.Mode == OperatingMode.Custom))
            {
                var (_, _, nextSt) = await _backend.SetOperatingModeAsync(OperatingMode.Balanced);
                ApplyState(nextSt);
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "已切换至智能均衡",
                    Subtitle = "检测到拔掉电源，已开启电池节能保护",
                    AccentHex = "#14B8A6"
                });
            }
            _lastAcOnline = snap.AcOnline;
        }
        catch { }
        finally { _pollingBusy = false; }
    }

    /// <summary>
    /// Runs local Session-1 Keyboard Idle Auto-Off and fallback App Profile Binding ONLY when
    /// Mechrevo.TrayOsd is not already running (prevents double Toast / double EC writes!).
    /// </summary>
    private async Task RunSessionGuardianTickAsync()
    {
        if (SandboxRuntime.IsSandbox || _guardianBusy || IsHardwareLocked) return;
        _guardianBusy = true;
        try
        {
            // Run process check off the UI thread to prevent micro-stutters every 2 seconds!
            bool trayRunning = await Task.Run(OemTakeoverManager.IsTrayOsdRunning);
            if (trayRunning)
            {
                var running = await Task.Run(ShellShortcutHelper.SnapshotNormalizedRunningProcesses);
                _localBindingEvaluator.Evaluate(
                    State.AppBinding,
                    running,
                    State.Performance.Mode,
                    State.Performance.FanBoostEnabled,
                    EffectiveOnBattery,
                    State.Preferences.BatteryAutoSaveEnabled);
                return;
            }

            // 1. Keyboard Idle Auto-Off
            int sleepMins = State.General.KeyboardSleepMinutes;
            if (sleepMins > 0 && State.Lighting.PowerOn)
            {
                var idle = KeyboardIdleMonitor.GetIdleDuration();
                if (!_kbIdleAsleep && idle.TotalMinutes >= sleepMins)
                {
                    _kbIdleAsleep = true;
                    await _backend.SetKeyboardTempSleepAsync(true);
                }
                else if (_kbIdleAsleep && idle.TotalSeconds < 2.5)
                {
                    _kbIdleAsleep = false;
                    await _backend.SetKeyboardTempSleepAsync(false);
                }
            }
            else if (_kbIdleAsleep)
            {
                _kbIdleAsleep = false;
                await _backend.SetKeyboardTempSleepAsync(false);
            }

            // 2. Fallback App Profile Binding Watcher (process lifecycle)
            if (State.AppBinding.Rules.Count > 0)
            {
                var running = await Task.Run(ShellShortcutHelper.SnapshotNormalizedRunningProcesses);
                var action = _localBindingEvaluator.Evaluate(
                    State.AppBinding,
                    running,
                    State.Performance.Mode,
                    State.Performance.FanBoostEnabled,
                    EffectiveOnBattery,
                    State.Preferences.BatteryAutoSaveEnabled);

                if (action.ShouldApply)
                {
                    var (_, _, st1) = await _backend.SetOperatingModeAsync(action.TargetMode);
                    ApplyState(st1);
                    if (st1.Performance.FanBoostEnabled != action.TargetFanBoost)
                    {
                        var (_, _, st2) = await _backend.SetFanBoostAsync(action.TargetFanBoost);
                        ApplyState(st2);
                    }
                }
                if (State.AppBinding.NotifyOnSwitch && !string.IsNullOrEmpty(action.NotificationTitle))
                {
                    WindowsToastNotifier.ShowNotification(action.NotificationTitle, action.NotificationBody, "app-bind");
                }
            }
        }
        catch { }
        finally { _guardianBusy = false; }
    }

    private void OnSystemSuspendChanged(bool suspending)
    {
        if (SandboxRuntime.IsSandbox || IsHardwareLocked || !State.Preferences.SleepAutoOffBacklightEnabled) return;
        if (OemTakeoverManager.IsTrayOsdRunning()) return;
        _ = _backend.SetKeyboardTempSleepAsync(suspending);
    }

    private bool ComputeHardwareLocked(ConsoleFullState st) =>
        !SandboxRuntime.IsSandbox &&
        !ForceCompatibleOverride &&
        st.Capabilities.IsCompatibilityEvaluated &&
        !st.Capabilities.IsHardwareCompatible;

    private void SyncRuntimeTimersForLockState(ConsoleFullState st, bool locked)
    {
        bool allowReadOnlyPolling =
            !locked || st.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;

        if (allowReadOnlyPolling && !_pollTimer.IsRunning)
            _pollTimer.Start();
        if (!allowReadOnlyPolling && _pollTimer.IsRunning)
            _pollTimer.Stop();

        if (!locked)
        {
            if (!SandboxRuntime.IsSandbox && !_backgroundGuardianTimer.IsRunning)
                _backgroundGuardianTimer.Start();
            return;
        }

        if (_backgroundGuardianTimer.IsRunning)
            _backgroundGuardianTimer.Stop();
    }

    private void ApplyState(ConsoleFullState st, bool notifyLockTransition = true)
    {
        bool prevLocked = IsHardwareLocked;
        bool nextLocked = ComputeHardwareLocked(st);
        IsHardwareLocked = nextLocked;

        State = st with
        {
            Safety = st.Safety with { OnBatteryPower = EffectiveOnBattery }
        };
        IsConnectedToElevatedService = _backend.ConnectedToElevatedService;
        SyncRuntimeTimersForLockState(State, nextLocked);
        UpdatePollingCadence();
        StateRefreshed?.Invoke(State);

        if (!notifyLockTransition || prevLocked == nextLocked)
            return;

        if (!nextLocked)
        {
            _ = RefreshBluetoothBadgeAsync();
            if (!SandboxRuntime.IsSandbox && !ForceCompatibleOverride && (State.Preferences.TaskbarBluetooth?.Enabled ?? true))
                _ = Task.Run(OemTakeoverManager.EnsureTrayOsdRunning);
        }
        if (nextLocked && !SandboxRuntime.IsSandbox)
            _ = Task.Run(OemTakeoverManager.StopTrayOsd);

        HardwareLockStateChanged?.Invoke(nextLocked);
    }

    public async Task SetOperatingModeAsync(OperatingMode mode)
    {
        _localBindingEvaluator.NotifyManualOverride();

        if (EffectiveOnBattery && State.Preferences.BatteryAutoSaveEnabled &&
            (mode == OperatingMode.Turbo || mode == OperatingMode.Custom))
        {
            TriggerOsd(new HardwareOsdEvent
            {
                Title = "当前使用电池供电",
                Subtitle = "已启用电池节能保护，接入电源后可开启高性能模式",
                AccentHex = "#14B8A6"
            });
            return;
        }

        var (ok, msg, st) = await _backend.SetOperatingModeAsync(mode);
        ApplyState(st);
        if (ok)
        {
            var (t, s, hex) = mode switch
            {
                OperatingMode.Office => ("已切换至办公静音", "低噪运行，适合办公与外出续航", "#38BDF8"),
                OperatingMode.Turbo  => ("已切换至狂暴性能", "满血释放整机性能，高刷大型游戏首选", "#14B8A6"),
                OperatingMode.Custom => ("已切换至自定义模式", "应用您的自定义功耗与风扇曲线", "#14B8A6"),
                _                    => ("已切换至智能均衡", "性能与温控自动平衡，日常推荐", "#14B8A6")
            };
            TriggerOsd(new HardwareOsdEvent { Title = t, Subtitle = s, AccentHex = hex });
        }
        else
        {
            TriggerOsd(new HardwareOsdEvent { Title = "模式切换受保护", Subtitle = msg, AccentHex = "#F43F5E" });
        }
    }

    public async Task ToggleFanBoostAsync(bool? explicitState = null)
    {
        _localBindingEvaluator.NotifyManualOverride();
        bool next = explicitState ?? !State.Performance.FanBoostEnabled;
        var (ok, msg, st) = await _backend.SetFanBoostAsync(next);
        ApplyState(st);
        TriggerOsd(new HardwareOsdEvent
        {
            Title = ok ? (next ? "一键强冷已开启" : "一键强冷已关闭") : "一键强冷切换失败",
            Subtitle = ok ? (next ? "双风扇全速散热降温" : "已恢复智能温控调速") : msg,
            AccentHex = ok ? "#14B8A6" : "#F43F5E"
        });
    }

    public async Task<(bool Success, string Message)> UpdatePerformanceAsync(PerformanceSettings updated)
    {
        var (ok, msg, st) = await _backend.UpdatePerformanceDetailedAsync(updated);
        ApplyState(st);
        if (!ok && !string.IsNullOrWhiteSpace(msg))
        {
            TriggerOsd(new HardwareOsdEvent
            {
                Title = "风扇曲线未能生效",
                Subtitle = msg,
                AccentHex = "#F43F5E"
            });
        }
        return (ok, msg);
    }

    public async Task<bool> UpdateGeneralAsync(GeneralSettings updated, HardwareOsdEvent? osd = null)
    {
        var prev = State.General;
        var (ok, msg, st) = await _backend.UpdateGeneralAsync(updated, prev);
        ApplyState(st);
        if (!ok)
        {
            bool needsPriv = !IsConnectedToElevatedService &&
                             (msg.Contains("管理员权限", StringComparison.Ordinal) ||
                              msg.Contains("硬件服务权限", StringComparison.Ordinal) ||
                              msg.Contains("后台独立硬件服务", StringComparison.Ordinal));
            if (needsPriv)
            {
                RequestPrivilegeElevation(new PrivilegeElevationRequest(
                    PrivilegeElevationReason.GeneralToggle,
                    "需要管理员或硬件服务权限",
                    "当前硬件开关需要更高系统权限才能生效",
                    $"{msg}是否自动开启独立接管（推荐）并继续执行该操作，或仅本次以管理员身份重启？",
                    ContinueAfterTakeoverAsync: async () => await UpdateGeneralAsync(updated, osd)));
                return false;
            }
            TriggerOsd(new HardwareOsdEvent
            {
                Title = "操作未能生效",
                Subtitle = msg,
                AccentHex = "#F43F5E"
            });
            return false;
        }
        if (osd is not null && State.General.OsdEnabled)
            TriggerOsd(osd);
        return true;
    }

    public async Task<(bool Success, string Message)> ApplyMuxModeAsync(MuxDisplayMode target)
    {
        var res = await _backend.SetMuxModeDetailedAsync(target);
        if (res.State is not null)
            ApplyState(res.State);

        if (res.Success)
        {
            TriggerOsd(new HardwareOsdEvent
            {
                Title = "显卡输出模式已保存",
                Subtitle = "重新启动电脑后即可切换生效",
                AccentHex = "#14B8A6"
            });
            return (true, res.Message);
        }

        if (res.FailureKind == MuxFailureKind.NeedsPrivilege)
        {
            RequestPrivilegeElevation(new PrivilegeElevationRequest(
                PrivilegeElevationReason.MuxSwitch,
                "切换显卡直连需要更高权限",
                "读写主板 UEFI 显卡输出配置需要独立硬件服务或管理员权限",
                "当前软件未持有 UEFI 写入权限。您可以开启独立接管（推荐）并在就绪后自动完成本次切换，或仅本次以管理员身份重新打开本页面。",
                ContinueAfterTakeoverAsync: async () => await ApplyMuxModeAsync(target)));
            return (false, res.Message);
        }

        string title = res.FailureKind switch
        {
            MuxFailureKind.FirmwareUnsupported => "当前机型暂不支持软件切换",
            MuxFailureKind.ObservedHybridRequired => "为保护主板已拦截写入",
            _ => "显卡模式切换未能生效"
        };
        TriggerOsd(new HardwareOsdEvent
        {
            Title = title,
            Subtitle = res.Message,
            AccentHex = "#F43F5E"
        });
        return (false, res.Message);
    }

    public async Task UpdateLightingAsync(KeyboardLightingSettings updated)
    {
        var st = await _backend.UpdateLightingAsync(updated);
        ApplyState(st);
    }

    public async Task UpdateBatteryAsync(BatterySettings updated)
    {
        var (ok, msg, st) = await _backend.UpdateBatteryAsync(updated);
        ApplyState(st);
        if (!ok)
        {
            TriggerOsd(new HardwareOsdEvent { Title = "电池上限写入失败", Subtitle = msg, AccentHex = "#F43F5E" });
            return;
        }
        string sub = updated.HealthMode switch
        {
            BatteryHealthMode.Performance100 => "充电上限已设为 100%，获得最长外出续航",
            BatteryHealthMode.Balanced80 => "充电上限已设为 80%，兼顾日常与电芯寿命",
            BatteryHealthMode.Healthy60 => "充电上限已设为 60%，适合长期插电使用",
            _ => $"自定义充电区间：{updated.ChargeDownLimitPercent}% 至 {updated.ChargeUpLimitPercent}%"
        };
        TriggerOsd(new HardwareOsdEvent { Title = "电池养护策略已更新", Subtitle = sub, AccentHex = "#22C55E" });
    }

    public async Task UpdateDisplayAsync(DisplaySettings updated)
    {
        var st = await _backend.UpdateDisplayAsync(updated);
        ApplyState(st);
    }

    public async Task ApplyIccProfileAsync(string fileName)
    {
        var (ok, st) = await _backend.ApplyIccProfileAsync(fileName);
        ApplyState(st);
        TriggerOsd(new HardwareOsdEvent
        {
            Title = ok ? "出厂校色方案已启用" : "校色方案加载失败",
            Subtitle = ok ? "屏幕色彩已校准至出厂专业色准" : "未找到对应的出厂校色文件或系统拒绝写入",
            AccentHex = ok ? "#14B8A6" : "#F43F5E"
        });
    }

    public async Task ResetDisplayColorAsync()
    {
        var st = await _backend.ResetDisplayColorAsync();
        ApplyState(st);
        TriggerOsd(new HardwareOsdEvent { Title = "已恢复默认色彩", Subtitle = "屏幕色温与色彩参数已重置", AccentHex = "#14B8A6" });
    }

    public void UpdateDisplaySummaryLocally(string resolutionAndHz)
    {
        if (string.IsNullOrWhiteSpace(resolutionAndHz)) return;
        string panelId = State.Capabilities.PanelHardwareId;
        string desc = string.IsNullOrWhiteSpace(panelId)
            ? resolutionAndHz
            : $"{resolutionAndHz} ({panelId})";
        var nextCaps = State.Capabilities with
        {
            DisplaySummary = resolutionAndHz,
            PanelModel = desc
        };
        ApplyState(State with { Capabilities = nextCaps });
    }

    public Task SetStartupModeAsync(OperatingMode mode) => SetStartupModeAsync(applyOnBoot: true, mode);

    public async Task SetStartupModeAsync(bool applyOnBoot, OperatingMode mode)
    {
        var st = await _backend.SetStartupModeAsync(applyOnBoot, mode);
        ApplyState(st);
        TriggerOsd(new HardwareOsdEvent
        {
            Title = "开机默认性能模式已保存",
            Subtitle = applyOnBoot
                ? $"下次开机将自动切换至{GetModeFullTitle(mode)}"
                : "开机时将保持当前电脑现有性能模式与散热策略",
            AccentHex = "#14B8A6"
        });
    }

    public async Task RetrySyncHardwareAsync()
    {
        await ReconnectBackendAsync();
        TriggerOsd(new HardwareOsdEvent
        {
            Title = "已重新同步本机硬件状态",
            Subtitle = "界面状态已刷新为当前硬件实态",
            AccentHex = "#14B8A6"
        });
    }

    public async Task UpdatePreferencesAsync(AppPreferences prefs, HardwareOsdEvent? toast = null)
    {
        ThemePreference = prefs.Theme;
        var st = await _backend.UpdatePreferencesAsync(prefs);
        ApplyState(st);
        if (toast is not null) TriggerOsd(toast);
    }

    public async Task UpdateTaskbarBluetoothSettingsAsync(TaskbarBluetoothSettings updated, HardwareOsdEvent? toast = null)
    {
        var normalized = updated.Normalized();
        var nextPrefs = (State.Preferences ?? new AppPreferences()) with { TaskbarBluetooth = normalized };
        var st = await _backend.UpdatePreferencesAsync(nextPrefs);
        ApplyState(st);

        if (SandboxRuntime.IsWirelessLive)
        {
            if (normalized.Enabled)
                _ = Task.Run(SandboxRuntime.EnsureWirelessSandboxTrayRunning);
            if (toast is not null) TriggerOsd(toast);
            return;
        }

        if (!SandboxRuntime.IsSandbox && normalized.Enabled && !IsHardwareLocked && !ForceCompatibleOverride)
            _ = Task.Run(OemTakeoverManager.EnsureTrayOsdRunning);

        if (toast is not null) TriggerOsd(toast);
    }

    public async Task UpdateWirelessUsbOverridesAsync(WirelessUsbOverrideSettings updated, HardwareOsdEvent? toast = null)
    {
        var normalized = updated.Normalized();
        var nextPrefs = (State.Preferences ?? new AppPreferences()) with { WirelessUsbOverrides = normalized };
        var st = await _backend.UpdatePreferencesAsync(nextPrefs);
        ApplyState(st);
        if (toast is not null) TriggerOsd(toast);
    }

    public async Task UpdateAppBindingsAsync(AppBindingConfig config, HardwareOsdEvent? toast = null)
    {
        var st = await _backend.UpdateAppBindingsAsync(config);
        ApplyState(st);
        if (toast is not null) TriggerOsd(toast);
    }

    public async Task<(bool Success, string Message)> SetAutoStartAsync(bool enable)
    {
        if (SandboxRuntime.IsSandbox)
        {
            var mockUpdated = await _backend.UpdatePreferencesAsync(State.Preferences with { AutoStartEnabled = enable });
            ApplyState(mockUpdated);
            TriggerOsd(new HardwareOsdEvent
            {
                Title = enable ? "已模拟开启开机自启" : "已模拟关闭开机自启",
                Subtitle = "测试模式仅演示开关状态，未写入系统启动项与注册表",
                AccentHex = "#14B8A6"
            });
            return (true, "ok");
        }

        var (ok, needsElevation) = OemTakeoverManager.SetAutoStart(enable);
        if (!ok)
        {
            ApplyState(State with { Preferences = State.Preferences with { AutoStartEnabled = OemTakeoverManager.IsAutoStartEnabled() } });
            TriggerOsd(new HardwareOsdEvent { Title = "开机自启设置失败", Subtitle = "未找到托盘守护程序或注册表写入被拒绝", AccentHex = "#F43F5E" });
            return (false, "未找到托盘守护程序");
        }

        if (enable && needsElevation)
        {
            var (tkOk, tkMsg) = await OemTakeoverManager.RunElevatedTakeoverAsync(registerAutoStart: true);
            if (!tkOk)
            {
                // Revert autostart if user cancelled blocking OEM autostart so two consoles don't fight on boot
                OemTakeoverManager.SetAutoStart(false);
                var stRevert = await _backend.UpdatePreferencesAsync(State.Preferences with { AutoStartEnabled = false });
                ApplyState(stRevert);
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "未启用开机自启",
                    Subtitle = $"需要管理员权限屏蔽原厂控制台自启：{tkMsg}",
                    AccentHex = "#F43F5E"
                });
                return (false, tkMsg);
            }
            await ReconnectBackendAsync();
        }

        var updated = await _backend.UpdatePreferencesAsync(State.Preferences with { AutoStartEnabled = enable });
        ApplyState(updated);
        TriggerOsd(new HardwareOsdEvent
        {
            Title = enable ? "已开启开机自启" : "已关闭开机自启",
            Subtitle = enable ? "开机将自动启动本控制台后台守护，并已阻止原厂控制台自启" : "已取消开机自动启动",
            AccentHex = "#14B8A6"
        });
        return (true, "ok");
    }

    public void TriggerOsd(HardwareOsdEvent evt)
    {
        ActiveOsdEvent = evt;
        OsdRequested?.Invoke(evt);
    }

    public void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            var dp = new DataPackage();
            dp.SetText(url);
            Clipboard.SetContent(dp);
            TriggerOsd(new HardwareOsdEvent
            {
                Title = "无法自动打开浏览器，已复制链接",
                Subtitle = url,
                AccentHex = "#14B8A6"
            });
        }
    }

    public void DismissBanner() => IsStatusBannerVisible = false;

    public List<CommandPaletteItem> BuildCommandCatalog()
    {
        if (IsHardwareLocked)
        {
            var lockedItems = new List<CommandPaletteItem>();
            if (CanUnlockExperimental)
            {
                lockedItems.Add(new("exp-unlock", "开启试验性兼容模式", "查看风险提示并解锁本机全部硬件控制功能", "兼容模式", LucideGlyph.Shield, "device", () => ExperimentalModalRequested?.Invoke()));
                lockedItems.Add(new("go-info", "前往：我的设备", "查看整机硬件配置清单、实时温度与原厂恢复", "页面", LucideGlyph.Cpu, "device", () => NavigateRequested?.Invoke("device")));
            }
            lockedItems.Add(new("copy-diag", "复制机型适配诊断信息", "导出去敏硬件诊断报告，协助官方收录适配", "诊断", LucideGlyph.Activity, "device", () => CopyDiagnosticsRequested?.Invoke()));
            lockedItems.Add(new("check-update", "检查软件更新", $"当前版本 {AppVersionInfo.DisplayVersion}，查询 GitHub 最新正式版", "系统", LucideGlyph.ArrowUpCircle, "device", () => _ = CheckForUpdatesAsync(isManual: true)));
            lockedItems.Add(new("open-github", "前往：GitHub 项目主页", $"{AppVersionInfo.GitHubRepoSlug} · 查看源码、发布版与反馈问题", "开源", LucideGlyph.Github, "device", () => OpenExternalUrl(AppVersionInfo.GitHubRepoUrl)));
            return lockedItems;
        }

        var items = new List<CommandPaletteItem>
        {
            new("go-overview", "前往：首页总览", "查看核心温度、双风扇转速与快捷开关", "页面", LucideGlyph.Grid, "overview", () => NavigateRequested?.Invoke("overview")),
            new("go-general", "前往：常规与显卡", "独显直连、Win 键锁定、触控板与摄像头开关", "页面", LucideGlyph.Sliders, "general", () => NavigateRequested?.Invoke("general")),
            new("go-perf", "前往：性能与散热", "四档运行模式、功耗调节与自定义风扇曲线", "页面", LucideGlyph.Gauge, "performance", () => NavigateRequested?.Invoke("performance")),
            new("go-bindings", "前往：应用绑定", "打开软件或游戏时自动切换性能模式，支持一键导入平台游戏", "页面", LucideGlyph.Layers, "bindings", () => NavigateRequested?.Invoke("bindings")),
            new("go-light", "前往：键盘背光", "自定义键盘灯光色彩、动态灯效与亮度", "页面", LucideGlyph.Keyboard, "lighting", () => NavigateRequested?.Invoke("lighting")),
            new("go-bat", "前往：电池养护", "设置 100% / 80% / 60% 充电保护上限", "页面", LucideGlyph.Battery, "battery", () => NavigateRequested?.Invoke("battery")),
            new("go-disp", "前往：显示与色彩", "护眼低蓝光、色温调节与出厂专业校色", "页面", LucideGlyph.Monitor, "display", () => NavigateRequested?.Invoke("display")),
            new("go-bt", "前往：无线外设", "查看蓝牙与 2.4G / 5.8G / 星闪 USB 无线接收器外设状态及实时电量", "页面", LucideGlyph.Bluetooth, "bluetooth", () => NavigateRequested?.Invoke("bluetooth")),
            new("go-bt-taskbar", "配置：任务栏外设电量显示", "自定义任务栏右侧无线外设电量样式、同屏数量与避让微调", "页面", LucideGlyph.Monitor, "bluetooth", () => NavigateRequested?.Invoke("bluetooth:taskbar")),
            new("go-info", "前往：我的设备", "整机硬件配置清单、开机自启与原厂恢复设置", "页面", LucideGlyph.Cpu, "device", () => NavigateRequested?.Invoke("device")),
            new("mode-office", "切换至：办公静音", "安静低噪，适合会议办公与长续航", "快捷操作", LucideGlyph.Gauge, "performance", () => _ = SetOperatingModeAsync(OperatingMode.Office)),
            new("mode-bal", "切换至：智能均衡", "日常推荐，自动平衡性能与温控", "快捷操作", LucideGlyph.Gauge, "performance", () => _ = SetOperatingModeAsync(OperatingMode.Balanced)),
            new("mode-turbo", "切换至：狂暴性能", "游戏满血释放，强劲性能输出", "快捷操作", LucideGlyph.Zap, "performance", () => _ = SetOperatingModeAsync(OperatingMode.Turbo)),
            new("fan-boost", "切换一键强冷散热", "双风扇全速运转快速降温", "快捷操作", LucideGlyph.Wind, "performance", () => _ = ToggleFanBoostAsync()),
            new("win-lock", "切换 Win 键锁定", "游戏时防止误触弹出开始菜单", "快捷操作", LucideGlyph.Lock, "general", () => _ = UpdateGeneralAsync(State.General with { WinKeyLocked = !State.General.WinKeyLocked }, new HardwareOsdEvent { Title = !State.General.WinKeyLocked ? "Win 键已锁定" : "Win 键已解锁", Subtitle = "游戏防误触状态已更新" })),
            new("bat-80", "开启电池 80% 均衡养护", "插电使用更护电芯，延长电池寿命", "快捷操作", LucideGlyph.Battery, "battery", () => _ = UpdateBatteryAsync(new BatterySettings { HealthMode = BatteryHealthMode.Balanced80, ChargeUpLimitPercent = 80, ChargeDownLimitPercent = 70 })),
            new("disp-off", "立即熄灭屏幕", "移动鼠标或轻按任意键即可唤醒", "快捷操作", LucideGlyph.Moon, "general", () => _ = _backend.TriggerDisplayOffAsync()),
            new("copy-diag", "复制机型适配诊断信息", "导出去敏硬件诊断报告，协助反馈与适配", "诊断", LucideGlyph.Activity, "device", () => CopyDiagnosticsRequested?.Invoke()),
            new("check-update", "检查软件更新", $"当前版本 {AppVersionInfo.DisplayVersion}，查询 GitHub 最新正式版", "系统", LucideGlyph.ArrowUpCircle, "device", () => _ = CheckForUpdatesAsync(isManual: true)),
            new("open-github", "前往：GitHub 项目主页", $"{AppVersionInfo.GitHubRepoSlug} · 查看源码、发布版与反馈问题", "开源", LucideGlyph.Github, "device", () => OpenExternalUrl(AppVersionInfo.GitHubRepoUrl))
        };

        if (State.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked)
        {
            items.Insert(0, new("exp-revoke", "关闭试验性兼容模式", "停用兼容模式并恢复锁定保护", "兼容模式", LucideGlyph.Shield, "device", () => _ = SetExperimentalCompatibilityAsync(false)));
        }

        return items;
    }

    public static string GetModeShortTitle(OperatingMode mode) => mode switch
    {
        OperatingMode.Office => "静音",
        OperatingMode.Turbo => "狂暴",
        OperatingMode.Custom => "自定义",
        _ => "均衡"
    };

    public static string GetModeFullTitle(OperatingMode mode) => mode switch
    {
        OperatingMode.Office => "办公静音",
        OperatingMode.Turbo => "狂暴性能",
        OperatingMode.Custom => "自定义模式",
        _ => "智能均衡"
    };

    public static string GetModeTitle(OperatingMode mode) => GetModeShortTitle(mode);

    public void Dispose()
    {
        _suspendWatcher.SuspendStateChanged -= OnSystemSuspendChanged;
        _suspendWatcher.Dispose();
        _updater.Dispose();
        _pollTimer.Stop();
        _backgroundGuardianTimer.Stop();
        _backend.Dispose();
    }
}

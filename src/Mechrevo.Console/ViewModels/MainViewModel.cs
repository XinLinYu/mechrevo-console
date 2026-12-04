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
    private readonly List<GeneralSettingsPatch> _inFlightGeneralPatches = new();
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

    public void NotifyDisplayTopologyChanged()
    {
        if (SandboxRuntime.IsSandbox) return;
        _backend.InvalidateDisplayTopologyCache();
        _dispatcher.TryEnqueue(() => _ = RefreshFullStateSilentAsync());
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

    public async Task<string> BuildDiagnosticReportAsync() =>
        (await BuildDiagnosticReportDetailedAsync()).Report;

    public async Task<(string Report, DiagnosticCopyOutcome Outcome)> BuildDiagnosticReportDetailedAsync()
    {
        bool expectedElevatedService = _backend.ConnectedToElevatedService;
        HardwareDiagnosticSnapshot? deep = null;
        try
        {
            deep = await _backend.GetDeepDiagnosticsAsync();
        }
        catch { }

        string report = SandboxRuntime.IsSandbox
            ? OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(
                State,
                AppVersionDisplay,
                oemEntries: Array.Empty<OemStartupDiagnosticEntry>(),
                deep: deep)
            : OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(State, AppVersionDisplay, deep: deep);

        return (report, HardwareDiagnosticCollector.EvaluateCopyOutcome(deep, expectedElevatedService));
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
        if (!suspending && !SandboxRuntime.IsSandbox)
        {
            // Re-verify built-in panel active display path after sleep/hibernate resume
            _backend.InvalidateDisplayTopologyCache();
            _dispatcher.TryEnqueue(() => _ = RefreshFullStateSilentAsync());
        }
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

    private static bool IsSaveOnlyFailure(string message) =>
        !string.IsNullOrWhiteSpace(message) &&
        message.Contains("未保存", StringComparison.Ordinal) &&
        message.Contains("本次已生效", StringComparison.Ordinal);

    private static bool IsPersistenceFailure(string message) =>
        !string.IsNullOrWhiteSpace(message) &&
        message.Contains("未保存", StringComparison.Ordinal);

    private void TriggerPersistenceOrFailureOsd(string fallbackFailureTitle, string msg)
    {
        bool saveOnly = IsSaveOnlyFailure(msg);
        string title = saveOnly
            ? "本次已生效，但配置未保存"
            : IsPersistenceFailure(msg) ? "配置未保存" : fallbackFailureTitle;
        TriggerOsd(new HardwareOsdEvent
        {
            Title = title,
            Subtitle = msg,
            AccentHex = saveOnly ? "#F59E0B" : "#F43F5E"
        });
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
            bool whisperNote = msg.Contains("WhisperMode", StringComparison.Ordinal);
            TriggerOsd(new HardwareOsdEvent { Title = t, Subtitle = whisperNote ? msg : s, AccentHex = hex });
        }
        if (!ok)
        {
            if (IsSaveOnlyFailure(msg))
            {
                TriggerPersistenceOrFailureOsd("模式切换未生效", msg);
                return;
            }
            bool isBatteryGuard = msg.Contains("离电", StringComparison.Ordinal) ||
                                  msg.Contains("电池", StringComparison.Ordinal) ||
                                  msg.Contains("电源", StringComparison.Ordinal);
            string failTitle = st.Performance.ReadStatus == HardwareItemStatus.UnavailableRetryable
                ? "硬件状态未确认"
                : isBatteryGuard ? "模式切换受保护" : "模式切换未生效";
            TriggerOsd(new HardwareOsdEvent { Title = failTitle, Subtitle = msg, AccentHex = "#F43F5E" });
        }
    }

    public async Task ToggleFanBoostAsync(bool? explicitState = null)
    {
        _localBindingEvaluator.NotifyManualOverride();
        bool next = explicitState ?? !State.Performance.FanBoostEnabled;
        var (ok, msg, st) = await _backend.SetFanBoostAsync(next);
        ApplyState(st);
        if (!ok && IsSaveOnlyFailure(msg))
        {
            TriggerPersistenceOrFailureOsd("一键强冷切换失败", msg);
            return;
        }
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
            if (IsSaveOnlyFailure(msg))
            {
                TriggerPersistenceOrFailureOsd("性能参数未能生效", msg);
                return (ok, msg);
            }
            bool isBatteryGuard = msg.Contains("离电", StringComparison.Ordinal) ||
                                  msg.Contains("电池", StringComparison.Ordinal) ||
                                  msg.Contains("电源", StringComparison.Ordinal);
            string title = st.Performance.ReadStatus == HardwareItemStatus.UnavailableRetryable
                ? "硬件状态未确认"
                : isBatteryGuard ? "当前使用电池供电" : "性能参数未能生效";
            TriggerOsd(new HardwareOsdEvent
            {
                Title = title,
                Subtitle = msg,
                AccentHex = isBatteryGuard ? "#14B8A6" : "#F43F5E"
            });
        }
        return (ok, msg);
    }

    public Task<bool> UpdateGeneralAsync(GeneralSettings updated, HardwareOsdEvent? osd = null) =>
        PatchGeneralAsync(GeneralSettingsPatch.Diff(State.General, updated), osd);

    public async Task<bool> PatchGeneralAsync(GeneralSettingsPatch patch, HardwareOsdEvent? osd = null)
    {
        _inFlightGeneralPatches.Add(patch);
        (bool ok, string msg, ConsoleFullState st) result;
        try
        {
            result = await _backend.PatchGeneralAsync(patch);
        }
        finally
        {
            _inFlightGeneralPatches.Remove(patch);
        }

        var displayState = result.st;
        if (_inFlightGeneralPatches.Count > 0)
        {
            var projectedGeneral = displayState.General;
            foreach (var pending in _inFlightGeneralPatches)
                projectedGeneral = pending.ApplyTo(projectedGeneral);
            displayState = displayState with { General = projectedGeneral };
        }
        ApplyState(displayState);

        if (!result.ok)
        {
            bool needsPriv = !IsConnectedToElevatedService &&
                             !IsPersistenceFailure(result.msg) &&
                             (result.msg.Contains("管理员权限", StringComparison.Ordinal) ||
                              result.msg.Contains("硬件服务权限", StringComparison.Ordinal) ||
                              result.msg.Contains("后台独立硬件服务", StringComparison.Ordinal));
            if (needsPriv)
            {
                RequestPrivilegeElevation(new PrivilegeElevationRequest(
                    PrivilegeElevationReason.GeneralToggle,
                    "需要管理员或硬件服务权限",
                    "当前硬件开关需要更高系统权限才能生效",
                    $"{result.msg}是否自动开启独立接管（推荐）并继续执行该操作，或仅本次以管理员身份重启？",
                    ContinueAfterTakeoverAsync: async () => await PatchGeneralAsync(patch, osd)));
                return false;
            }
            TriggerPersistenceOrFailureOsd("操作未能生效", result.msg);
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
            bool cancelledPending = State.General.PendingMuxMode is null && State.General.CurrentMuxMode == target;
            string modeLabel = target switch
            {
                MuxDisplayMode.DiscreteOnly => "独显直连",
                MuxDisplayMode.IntegratedOnly => "纯核显",
                _ => "混合输出"
            };
            TriggerOsd(new HardwareOsdEvent
            {
                Title = cancelledPending ? "已撤销待重启切换" : "显卡输出模式已保存",
                Subtitle = cancelledPending
                    ? $"主板配置已恢复为当前{modeLabel}，下次开机不再切换"
                    : "重新启动电脑后即可切换生效",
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
        var (ok, msg, st) = await _backend.UpdateLightingDetailedAsync(updated);
        ApplyState(st);
        if (!ok)
            TriggerPersistenceOrFailureOsd("键盘背光未能生效", msg);
    }

    public async Task UpdateBatteryAsync(BatterySettings updated)
    {
        var (ok, msg, st) = await _backend.UpdateBatteryAsync(updated);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("电池上限写入失败", msg);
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
        var (ok, msg, st) = await _backend.UpdateDisplayDetailedAsync(updated);
        ApplyState(st);
        if (!ok)
            TriggerPersistenceOrFailureOsd("显示色彩未能生效", msg);
    }

    public async Task ApplyIccProfileAsync(string fileName)
    {
        var (ok, msg, st) = await _backend.ApplyIccProfileDetailedAsync(fileName);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("校色方案加载失败", msg);
            return;
        }
        TriggerOsd(new HardwareOsdEvent
        {
            Title = "出厂校色方案已启用",
            Subtitle = "屏幕色彩已校准至出厂专业色准",
            AccentHex = "#14B8A6"
        });
    }

    public async Task ResetDisplayColorAsync()
    {
        var (ok, msg, st) = await _backend.ResetDisplayColorDetailedAsync();
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("恢复默认色彩失败", msg);
            return;
        }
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
        var (ok, msg, st) = await _backend.SetStartupModeDetailedAsync(applyOnBoot, mode);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("开机默认模式未保存", msg);
            return;
        }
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
        var (ok, msg, st) = await _backend.UpdatePreferencesDetailedAsync(prefs);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("偏好设置未保存", msg);
            return;
        }
        if (toast is not null) TriggerOsd(toast);
    }

    public async Task PatchPreferencesAsync(AppPreferencesPatch patch, HardwareOsdEvent? toast = null)
    {
        if (patch.Theme.HasValue)
            ThemePreference = patch.Theme.Value;
        var (ok, msg, st) = await _backend.PatchPreferencesDetailedAsync(patch);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("偏好设置未保存", msg);
            return;
        }
        if (toast is not null) TriggerOsd(toast);
    }

    public async Task PatchTaskbarBluetoothSettingsAsync(TaskbarBluetoothSettingsPatch patch, HardwareOsdEvent? toast = null)
    {
        var (ok, msg, st) = await _backend.PatchPreferencesDetailedAsync(new AppPreferencesPatch { TaskbarBluetoothPatch = patch });
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("任务栏外设电量设置未保存", msg);
            return;
        }

        bool effectiveEnabled = (st.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Enabled;
        if (SandboxRuntime.IsWirelessLive)
        {
            if (effectiveEnabled)
                _ = Task.Run(SandboxRuntime.EnsureWirelessSandboxTrayRunning);
            if (toast is not null) TriggerOsd(toast);
            return;
        }

        if (!SandboxRuntime.IsSandbox && effectiveEnabled && !IsHardwareLocked && !ForceCompatibleOverride)
            _ = Task.Run(OemTakeoverManager.EnsureTrayOsdRunning);

        if (toast is not null) TriggerOsd(toast);
    }

    public async Task UpdateTaskbarBluetoothSettingsAsync(TaskbarBluetoothSettings updated, HardwareOsdEvent? toast = null)
    {
        var normalized = updated.Normalized();
        var current = (State.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        var diff = TaskbarBluetoothSettingsPatch.Diff(current, normalized);
        var prefPatch = diff.HasAnyChange
            ? new AppPreferencesPatch
            {
                TaskbarBluetoothPatch = diff,
                ExpectedTaskbarBluetoothRevision = State.Preferences.TaskbarBluetoothRevision
            }
            : new AppPreferencesPatch
            {
                TaskbarBluetooth = normalized,
                ExpectedTaskbarBluetoothRevision = State.Preferences.TaskbarBluetoothRevision
            };
        var (ok, msg, st) = await _backend.PatchPreferencesDetailedAsync(prefPatch);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("任务栏外设电量设置未保存", msg);
            return;
        }

        bool effectiveEnabled = (st.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Enabled;
        if (SandboxRuntime.IsWirelessLive)
        {
            if (effectiveEnabled)
                _ = Task.Run(SandboxRuntime.EnsureWirelessSandboxTrayRunning);
            if (toast is not null) TriggerOsd(toast);
            return;
        }

        if (!SandboxRuntime.IsSandbox && effectiveEnabled && !IsHardwareLocked && !ForceCompatibleOverride)
            _ = Task.Run(OemTakeoverManager.EnsureTrayOsdRunning);

        if (toast is not null) TriggerOsd(toast);
    }

    public async Task UpdateWirelessUsbOverridesAsync(WirelessUsbOverrideSettings updated, HardwareOsdEvent? toast = null)
    {
        var normalized = updated.Normalized();
        await PatchPreferencesAsync(new AppPreferencesPatch { WirelessUsbOverrides = normalized }, toast);
    }

    public async Task UpdateAppBindingsAsync(AppBindingConfig config, HardwareOsdEvent? toast = null)
    {
        var (ok, msg, st) = await _backend.UpdateAppBindingsDetailedAsync(config);
        ApplyState(st);
        if (!ok)
        {
            TriggerPersistenceOrFailureOsd("应用绑定未保存", msg);
            return;
        }
        if (toast is not null) TriggerOsd(toast);
    }

    public async Task<(bool Success, string Summary)> AcquireOemTakeoverSilentAsync()
    {
        if (SandboxRuntime.IsSandbox) return (false, "");
        bool autoStart = OemTakeoverManager.IsAutoStartEnabled();
        var (ok, summary) = await _backend.AcquireOemTakeoverAsync(autoStart);
        if (ok)
        {
            await RefreshFullStateSilentAsync();
        }
        return (ok, summary);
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

        bool prevAutoStart = OemTakeoverManager.IsAutoStartEnabled();
        if (enable && string.IsNullOrEmpty(OemTakeoverManager.ResolveTrayOsdExePath()))
        {
            ApplyState(State with { Preferences = State.Preferences with { AutoStartEnabled = prevAutoStart } });
            TriggerOsd(new HardwareOsdEvent { Title = "开机自启设置失败", Subtitle = "未找到托盘守护程序 Mechrevo.TrayOsd.exe", AccentHex = "#F43F5E" });
            return (false, "未找到托盘守护程序");
        }

        bool serviceInstalled = OemServiceHandoff.IsHardwareServiceInstalled();
        if (serviceInstalled)
        {
            // Ensure elevated service pipe is connected so BOTH Windows services can be synced atomically
            if (!_backend.ConnectedToElevatedService)
            {
                await ReconnectBackendAsync();
            }

            if (!_backend.ConnectedToElevatedService)
            {
                ApplyState(State with { Preferences = State.Preferences with { AutoStartEnabled = prevAutoStart } });
                const string errMsg = "未连接后台独立硬件服务，未能同步本软件服务与原厂服务自启配置；请在「我的设备」确认服务已运行后重试。";
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "开机自启同步失败",
                    Subtitle = errMsg,
                    AccentHex = "#F43F5E"
                });
                return (false, errMsg);
            }

            // 1. Sync BOTH Windows services first (with read-back verification + rollback inside service)
            var (svcOk, svcDetail) = await _backend.SetAutoStartModeAsync(enable);
            if (!svcOk)
            {
                RuntimeDiagnosticLog.Write("HANDOFF", $"SetAutoStartModeAsync({enable}) FAILED: {svcDetail}");
                ApplyState(State with { Preferences = State.Preferences with { AutoStartEnabled = prevAutoStart } });
                string errText = string.IsNullOrWhiteSpace(svcDetail)
                    ? "未能同步本软件与原厂后台服务启动类型，已取消本次修改"
                    : svcDetail;
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "开机自启同步失败",
                    Subtitle = errText,
                    AccentHex = "#F43F5E"
                });
                return (false, errText);
            }

            // 2. Sync Session-1 HKCU Run entry; if writing Run fails, roll back BOTH Windows services!
            bool runOk = OemTakeoverManager.TrySetAutoStartRunEntry(enable);
            if (!runOk)
            {
                var (rbOk, rbDetail) = await _backend.SetAutoStartModeAsync(prevAutoStart);
                RuntimeDiagnosticLog.Write("HANDOFF", $"Run entry write failed after service sync; service rollback ok={rbOk} detail={rbDetail}");
                ApplyState(State with { Preferences = State.Preferences with { AutoStartEnabled = prevAutoStart } });
                string runErr = rbOk
                    ? "写入登录托盘启动项被拒绝，已自动回滚两套后台服务配置"
                    : $"写入登录托盘启动项失败，且后台服务回滚未确认：{rbDetail}";
                TriggerOsd(new HardwareOsdEvent
                {
                    Title = "开机自启设置失败",
                    Subtitle = runErr,
                    AccentHex = "#F43F5E"
                });
                return (false, runErr);
            }

            if (enable)
            {
                OemTakeoverManager.SetOemUwpStartupBlocked(true);
                if (OemTakeoverManager.IsOemServiceAutoStart() || OemTakeoverManager.DetectConflictingOem().HasConflict)
                {
                    await _backend.AcquireOemTakeoverAsync(autoStartEnabled: true);
                }
            }

            var (_, _, syncedState) = await _backend.PatchPreferencesDetailedAsync(new AppPreferencesPatch { AutoStartEnabled = enable });
            ApplyState(syncedState);
            TriggerOsd(new HardwareOsdEvent
            {
                Title = enable ? "已开启开机自启" : "已关闭开机自启",
                Subtitle = enable
                    ? "已同步开启本软件后台服务并屏蔽原厂服务冲突（请始终在本软件内管理自启）"
                    : "已核验两套后台服务启动类型，重启后本软件不再驻留且原厂服务将自动就绪",
                AccentHex = "#14B8A6"
            });
            return (true, "ok");
        }

        // Portable/non-takeover fallback (MechrevoConsoleService is NOT installed)
        if (!enable && OemServiceHandoff.NeedsOemExitHandoff())
        {
            ApplyState(State with { Preferences = State.Preferences with { AutoStartEnabled = prevAutoStart } });
            const string oemDisabledErr = "检测到本软件后台服务未安装但原厂后台服务仍处于禁用态，请使用「我的设备 → 恢复原厂控制台」还原原厂服务。";
            TriggerOsd(new HardwareOsdEvent
            {
                Title = "原厂服务仍处于禁用态",
                Subtitle = oemDisabledErr,
                AccentHex = "#F43F5E"
            });
            return (false, oemDisabledErr);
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
                OemTakeoverManager.TrySetAutoStartRunEntry(false);
                var (_, _, stRevert) = await _backend.PatchPreferencesDetailedAsync(new AppPreferencesPatch { AutoStartEnabled = false });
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

        var (_, _, updated) = await _backend.PatchPreferencesDetailedAsync(new AppPreferencesPatch { AutoStartEnabled = enable });
        ApplyState(updated);
        TriggerOsd(new HardwareOsdEvent
        {
            Title = enable ? "已开启开机自启" : "已关闭开机自启",
            Subtitle = enable
                ? "开机将自动启动本控制台后台服务与托盘守护"
                : "已取消托盘登录开机自启",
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
            new("win-lock", "切换 Win 键锁定", "游戏时防止误触弹出开始菜单", "快捷操作", LucideGlyph.Lock, "general", () => _ = PatchGeneralAsync(new GeneralSettingsPatch { WinKeyLocked = !State.General.WinKeyLocked }, new HardwareOsdEvent { Title = !State.General.WinKeyLocked ? "Win 键已锁定" : "Win 键已解锁", Subtitle = "游戏防误触状态已更新" })),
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

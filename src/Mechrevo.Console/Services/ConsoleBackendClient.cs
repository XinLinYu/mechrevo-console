using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Radios;

namespace Mechrevo.Console.Services;

/// <summary>
/// Unified Hardware Backend Client enforcing ADR-0003 &amp; ADR-0006:
/// - Session 0 (MechrevoConsoleService over Named Pipe): EC registers, UEFI NVRAM MUX/Voltage, Camera PnP.
/// - Session 1 (Interactive User Session): Precision TouchPad, GDI32 Gamma / Magnification / WCS ICC,
///   Wi-Fi / Bluetooth WinRT Radios, Instant Display Off, and HKCU Autostart status.
/// - Never blocks the UI thread on disk/registry/radio enumeration and never falls back to a duplicate
///   local EC write when the elevated service pipe connected cleanly.
/// </summary>
public sealed class ConsoleBackendClient : IDisposable
{
    private const int ConnectTimeoutMs = 450;
    private const int WriteTimeoutMs = 6000;
    private const int ReadTimeoutMs = 2500;

    private readonly ConsoleIpcClient _ipc = new();
    private readonly DisplayColorEngine _sessionDisplay = new();
    private readonly SandboxHardwareBackend? _sandbox;
    private HardwareOrchestrator? _localFallback;
    private readonly object _fallbackLock = new();
    private readonly SemaphoreSlim _generalWriteGate = new(1, 1);
    private readonly SemaphoreSlim _prefsWriteGate = new(1, 1);

    // Cached Session-1 hardware values (refreshed off UI thread only when needed!)
    private bool _session1Initialized;
    private bool _cachedTouchpadEnabled = true;
    private bool _cachedTouchpadFromSession1;
    private bool _cachedWifiEnabled = true;
    private bool _cachedBluetoothEnabled = true;
    private List<string> _cachedIccProfiles = new();
    private string _cachedLiveActiveIcc = "";
    private bool _cachedLiveFactoryCalActive;
    private bool? _cachedLiveLinearGamma;
    private bool _cachedAutoStartEnabled;
    private DisplayGpuTopologyInfo? _cachedSessionTopology;
    private volatile bool _topologyDirty;
    private bool _autoStartReconciledWithService;
    private bool _hasValidState;
    private int _consecutiveTelemetryMisses;
    private long _lastReconnectAttemptTickMs;
    private ConsoleFullState _lastState = new();

    public bool ConnectedToElevatedService { get; private set; }

    public void InvalidateDisplayTopologyCache() => _topologyDirty = true;

    public event Action<HardwareOsdEvent>? OsdEventReceived;

    public ConsoleBackendClient()
    {
        if (SandboxRuntime.IsSandbox)
        {
            _sandbox = new SandboxHardwareBackend(SandboxRuntime.Mode);
            ConnectedToElevatedService = true;
        }
    }

    private HardwareOrchestrator EnsureLocalFallback()
    {
        lock (_fallbackLock)
        {
            if (_localFallback is null)
            {
                _localFallback = new HardwareOrchestrator();
                _localFallback.OsdEventRaised += evt => OsdEventReceived?.Invoke(evt);
            }
            return _localFallback;
        }
    }

    public async Task<ConsoleFullState> ReconnectAsync()
    {
        if (_sandbox is not null)
            return _sandbox.GetFullState();

        await Task.Run(() => OemTakeoverManager.TryEnsureServiceRunning(waitMs: 1800)).ConfigureAwait(false);

        bool anyPipeConnected = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSyncFromHardware, null, ConnectTimeoutMs + attempt * 200, ReadTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                ConnectedToElevatedService = true;
                DisposeLocalFallbackAsync();
                var state = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (state is not null)
                {
                    return await EnrichWithSession1HardwareStateAsync(state, refreshTouchpad: true, refreshRadios: true, refreshIcc: true, refreshAutoStart: true).ConfigureAwait(false);
                }
            }
            anyPipeConnected |= call.PipeConnected;
            if (attempt < 2)
                await Task.Delay(250 * (attempt + 1)).ConfigureAwait(false);
        }

        if (anyPipeConnected && _hasValidState)
            return _lastState;

        ConnectedToElevatedService = false;
        var local = await Task.Run(() => EnsureLocalFallback().SyncFromHardware()).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local, refreshTouchpad: true, refreshRadios: true, refreshIcc: true, refreshAutoStart: true).ConfigureAwait(false);
    }

    public async Task<ConsoleFullState> GetFullStateAsync()
    {
        if (_sandbox is not null)
            return _sandbox.GetFullState();

        bool coldOpen = !_hasValidState;
        bool serviceInstalled = coldOpen && OemServiceHandoff.IsHardwareServiceInstalled();
        if (coldOpen && serviceInstalled)
        {
            bool started = await Task.Run(() => OemTakeoverManager.TryEnsureServiceRunning(waitMs: 3500)).ConfigureAwait(false);
            RuntimeDiagnosticLog.Write("SERVICE", $"ColdOpen TryEnsureServiceRunning installed=True ready={started}");
        }

        string cmd = coldOpen ? IpcConstants.CmdSyncFromHardware : IpcConstants.CmdGetFullState;
        int readTimeout = coldOpen ? 5000 : ReadTimeoutMs;
        int maxAttempts = coldOpen ? (serviceInstalled ? 5 : 2) : 1;
        bool anyPipeConnected = false;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            int connectMs = attempt == 0 ? 550 : 850;
            var call = await _ipc.SendDetailedAsync(cmd, null, connectMs, readTimeout).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                ConnectedToElevatedService = true;
                _consecutiveTelemetryMisses = 0;
                DisposeLocalFallbackAsync();
                var state = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (state is not null)
                {
                    if (coldOpen)
                    {
                        RuntimeDiagnosticLog.Write(
                            "SERVICE",
                            $"ColdOpen connected to elevated service on attempt={attempt + 1} mux={state.General.CurrentMuxMode}/{state.General.MuxStatus} handoff={state.Takeover.AutoHandoffOccurredOnStartup}");
                    }
                    var enriched = await EnrichWithSession1HardwareStateAsync(state, refreshTouchpad: true, refreshRadios: true, refreshIcc: coldOpen || !_session1Initialized, refreshAutoStart: true).ConfigureAwait(false);
                    await ReconcileServiceAutoStartOnceAsync(enriched).ConfigureAwait(false);
                    return enriched;
                }
            }
            anyPipeConnected |= call.PipeConnected;
            if (attempt + 1 < maxAttempts)
                await Task.Delay(260 * (attempt + 1)).ConfigureAwait(false);
        }

        // CRITICAL GUARDRAIL (ADR-0010): NEVER return an uninitialized empty new ConsoleFullState()
        // when the pipe connected but timed out during cold startup!
        if (anyPipeConnected && _hasValidState)
            return _lastState;

        ConnectedToElevatedService = false;
        RuntimeDiagnosticLog.Write("SERVICE", $"Fallback to local Session-1 backend coldOpen={coldOpen} serviceInstalled={serviceInstalled} anyPipeConnected={anyPipeConnected}");
        var local = await Task.Run(() => coldOpen ? EnsureLocalFallback().SyncFromHardware() : EnsureLocalFallback().GetFullState()).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local, refreshTouchpad: true, refreshRadios: true, refreshIcc: coldOpen || !_session1Initialized, refreshAutoStart: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Periodically attempts to promote a fallback UI session back onto MechrevoConsoleService
    /// once the elevated service finishes starting (e.g. immediately after an upgrade).
    /// </summary>
    public async Task<ConsoleFullState?> TryPromoteToElevatedServiceAsync()
    {
        if (_sandbox is not null) return null;
        if (ConnectedToElevatedService) return null;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastReconnectAttemptTickMs) < 5000)
            return null;
        Interlocked.Exchange(ref _lastReconnectAttemptTickMs, now);

        var call = await _ipc.SendDetailedAsync(IpcConstants.CmdGetFullState, null, 250, ReadTimeoutMs).ConfigureAwait(false);
        if (call.Response is { Success: true, PayloadJson: not null })
        {
            var state = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
            if (state is not null)
            {
                ConnectedToElevatedService = true;
                DisposeLocalFallbackAsync();
                RuntimeDiagnosticLog.Write("SERVICE", $"Promoted fallback session to elevated service mux={state.General.CurrentMuxMode}/{state.General.MuxStatus}");
                var enriched = await EnrichWithSession1HardwareStateAsync(state, refreshTouchpad: true, refreshRadios: true, refreshIcc: true, refreshAutoStart: true).ConfigureAwait(false);
                await ReconcileServiceAutoStartOnceAsync(enriched).ConfigureAwait(false);
                return enriched;
            }
        }
        return null;
    }

    private async Task ReconcileServiceAutoStartOnceAsync(ConsoleFullState state)
    {
        if (_autoStartReconciledWithService || !ConnectedToElevatedService || !state.Capabilities.IsHardwareCompatible)
            return;
        _autoStartReconciledWithService = true;

        if (OemTakeoverManager.IsTrayStartupApprovedDisabled())
        {
            RuntimeDiagnosticLog.Write(
                "HANDOFF",
                "Detected MechrevoTrayOsd disabled in Windows Startup Apps while Run entry exists; per Q6-A policy Windows Startup Apps only affects tray icon, keeping Windows Service state untouched until user toggles in-app.");
            return;
        }

        bool session1AutoStart = OemTakeoverManager.IsAutoStartEnabled();
        bool serviceAutoStart = OemServiceHandoff.IsHardwareServiceAutoStart();
        if (session1AutoStart == serviceAutoStart)
            return;

        RuntimeDiagnosticLog.Write(
            "HANDOFF",
            $"Reconciling legacy AutoStart mismatch: serviceAutoStart={serviceAutoStart} -> session1AutoStart={session1AutoStart}");
        await SetAutoStartModeAsync(session1AutoStart).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Detail)> SetAutoStartModeAsync(bool enable)
    {
        if (_sandbox is not null)
            return (true, "sandbox");
        if (!ConnectedToElevatedService)
            return (false, "未连接后台独立硬件服务");

        var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSetAutoStartMode, enable, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
        if (call.Response is not null)
        {
            string detail = call.Response.Error ?? call.Response.PayloadJson ?? "";
            return (call.Response.Success, detail);
        }
        return (false, "后台服务未响应自启配置同步");
    }

    public async Task<(bool Success, string Summary)> AcquireOemTakeoverAsync(bool autoStartEnabled)
    {
        if (_sandbox is not null)
            return (false, "");
        if (!ConnectedToElevatedService)
            return (false, "");

        var call = await _ipc.SendDetailedAsync(IpcConstants.CmdAcquireOemTakeover, autoStartEnabled, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
        if (call.Response is not null)
        {
            string summary = "";
            if (!string.IsNullOrWhiteSpace(call.Response.PayloadJson))
            {
                try { summary = JsonSerializer.Deserialize<string>(call.Response.PayloadJson) ?? ""; }
                catch { summary = call.Response.PayloadJson; }
            }
            return (call.Response.Success, summary);
        }
        return (false, "");
    }

    private async Task<ConsoleFullState> EnrichWithSession1HardwareStateAsync(
        ConsoleFullState st,
        bool refreshTouchpad = false,
        bool refreshRadios = false,
        bool refreshIcc = false,
        bool refreshAutoStart = false)
    {
        bool needInit = !_session1Initialized;
        bool topologyInvalidated = _topologyDirty;
        bool needTopologyProbe = needInit || refreshIcc || topologyInvalidated || _cachedSessionTopology is null;

        if (needInit || refreshTouchpad || refreshIcc || refreshAutoStart || needTopologyProbe)
        {
            await Task.Run(() =>
            {
                if (needInit || refreshTouchpad)
                {
                    bool hasPrecisionKey = PrecisionTouchpadBridge.HasPrecisionTouchpadStatusKey();
                    _cachedTouchpadFromSession1 = hasPrecisionKey;
                    _cachedTouchpadEnabled = hasPrecisionKey
                        ? PrecisionTouchpadBridge.IsTouchpadEnabled(st.General.TouchpadEnabled)
                        : st.General.TouchpadEnabled;
                }
                if (needInit || refreshIcc)
                {
                    _cachedIccProfiles = _sessionDisplay.DiscoverIccProfiles(st.Capabilities.PanelHardwareId);
                    var liveColor = _sessionDisplay.QueryLiveColorState(_cachedIccProfiles);
                    _cachedLiveActiveIcc = liveColor.ActiveIccProfile;
                    _cachedLiveFactoryCalActive = liveColor.FactoryCalibrationActive;
                    _cachedLiveLinearGamma = liveColor.IsLinearNeutralGamma;
                }
                if (needTopologyProbe)
                {
                    _topologyDirty = false;
                    var probed = GeneralDevicesEngine.ProbeOsDisplayGpuTopology();
                    if (topologyInvalidated || probed.InferredMuxMode != MuxDisplayMode.Unknown || _cachedSessionTopology is null)
                    {
                        _cachedSessionTopology = probed;
                        RuntimeDiagnosticLog.Write(
                            "MUX",
                            $"Session1 internal-panel topology cached invalidated={topologyInvalidated} mode={probed.InferredMuxMode} summary=\"{probed.Summary}\" dGpu=\"{probed.DGpuName}\" iGpu=\"{probed.IGpuName}\" lines={probed.DiagnosticLines.Count}");
                    }
                }
                if (needInit || refreshAutoStart)
                {
                    _cachedAutoStartEnabled = OemTakeoverManager.IsAutoStartEnabled();
                }
            }).ConfigureAwait(false);
        }

        if (needInit || refreshRadios)
        {
            bool wifi = st.General.WifiEnabled;
            bool bt = st.General.BluetoothEnabled;
            try
            {
                var radios = await Radio.GetRadiosAsync().AsTask().ConfigureAwait(false);
                bool? wifiAnyOn = null;
                bool? btAnyOn = null;
                foreach (var r in radios)
                {
                    if (r.Kind == RadioKind.WiFi)
                        wifiAnyOn = (wifiAnyOn == true) || r.State == RadioState.On;
                    if (r.Kind == RadioKind.Bluetooth)
                        btAnyOn = (btAnyOn == true) || r.State == RadioState.On;
                }
                if (wifiAnyOn.HasValue) wifi = wifiAnyOn.Value;
                if (btAnyOn.HasValue) bt = btAnyOn.Value;

                // Align with BluetoothDeviceService Tier-2 probe when Radio.GetRadiosAsync omits or reports off
                if (btAnyOn != true)
                {
                    try
                    {
                        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask().ConfigureAwait(false);
                        var btRadio = adapter is not null ? await adapter.GetRadioAsync().AsTask().ConfigureAwait(false) : null;
                        if (btRadio is not null) bt = btRadio.State == RadioState.On;
                    }
                    catch { }
                }
            }
            catch { }
            _cachedWifiEnabled = wifi;
            _cachedBluetoothEnabled = bt;
        }

        _session1Initialized = true;

        var nextTouchpadStatus = _cachedTouchpadFromSession1
            ? HardwareItemStatus.Available
            : st.General.TouchpadStatus;
        var nextGeneral = st.General with
        {
            TouchpadEnabled = _cachedTouchpadEnabled,
            TouchpadStatus = nextTouchpadStatus,
            EcFlagsStatus = HardwareOrchestrator.ComputeAggregateEcFlagsStatus(
                st.General.WinKeyStatus,
                st.General.UsbSleepChargeStatus,
                st.General.FnKeyStatus,
                st.General.AcRecoveryStatus,
                nextTouchpadStatus),
            WifiEnabled = _cachedWifiEnabled,
            BluetoothEnabled = _cachedBluetoothEnabled
        };
        var nextCaps = st.Capabilities;
        var sessionTopology = _cachedSessionTopology;
        if (sessionTopology is not null)
        {
            if (!string.IsNullOrWhiteSpace(sessionTopology.Summary))
            {
                nextCaps = nextCaps with { ActiveDisplayTopology = sessionTopology.Summary };
            }

            // Dimension 1 (Current Active Output): ALWAYS authoritative from interactive Session-1 internal panel active path!
            // Only infer AMD Pure iGPU when backend UEFI actually confirmed 0x02 (never when dGPU is merely unenumerated in Hybrid mode).
            var nextMode = GeneralDevicesEngine.ResolveSessionDisplayMuxMode(
                nextCaps.IsAmdPlatform,
                st.General.CurrentMuxMode,
                nextGeneral.PendingMuxMode,
                nextGeneral.MuxSwitchCapability,
                sessionTopology);

            var nextStatus = nextGeneral.MuxStatus;
            var nextCap = nextGeneral.MuxSwitchCapability;
            string nextReason = nextGeneral.MuxStatusReason;

            // Dimension 3 (Software Switch Capability): if installed service is still starting on fallback,
            // show ServiceConnecting explicitly rather than flipping abruptly from NeedsPrivilege -> ChannelNotIntegrated!
            if (!ConnectedToElevatedService &&
                nextCap == MuxSwitchCapability.NeedsPrivilege &&
                OemServiceHandoff.IsHardwareServiceInstalled())
            {
                nextCap = MuxSwitchCapability.ServiceConnecting;
                nextStatus = HardwareItemStatus.UnavailableRetryable;
                nextReason = "正在连接后台硬件服务以确认软件切换通道…";
            }
            else if (nextMode != MuxDisplayMode.Unknown && nextCap == MuxSwitchCapability.Unsupported)
            {
                nextCap = MuxSwitchCapability.ChannelNotIntegrated;
                nextStatus = HardwareItemStatus.ViewOnly;
                nextReason = "本软件暂未接入此机型切换通道（可前往原厂控制台或 BIOS 调整）";
            }
            else if (nextCap == MuxSwitchCapability.ChannelNotIntegrated && string.IsNullOrWhiteSpace(nextReason))
            {
                nextReason = "本软件暂未接入此机型切换通道（可前往原厂控制台或 BIOS 调整）";
            }

            // Dimension 2 (Pending Reboot Target): only keep pending target when channel is switchable and differs from current internal output
            MuxDisplayMode? nextPending = nextCap == MuxSwitchCapability.Available &&
                                          nextGeneral.PendingMuxMode.HasValue &&
                                          nextGeneral.PendingMuxMode.Value != MuxDisplayMode.Unknown &&
                                          nextGeneral.PendingMuxMode.Value != nextMode
                ? nextGeneral.PendingMuxMode
                : null;

            nextGeneral = nextGeneral with
            {
                CurrentMuxMode = nextMode,
                PendingMuxMode = nextPending,
                MuxStatus = nextStatus,
                MuxSwitchCapability = nextCap,
                MuxStatusReason = nextReason
            };
        }

        if (!_hasValidState ||
            _lastState.General.CurrentMuxMode != nextGeneral.CurrentMuxMode ||
            _lastState.General.MuxSwitchCapability != nextGeneral.MuxSwitchCapability ||
            _lastState.General.MuxStatus != nextGeneral.MuxStatus)
        {
            RuntimeDiagnosticLog.Write(
                "MUX",
                $"UI state transition elevated={ConnectedToElevatedService} backend={st.General.CurrentMuxMode}/{st.General.MuxSwitchCapability} -> enriched={nextGeneral.CurrentMuxMode}/{nextGeneral.MuxSwitchCapability} pending={nextGeneral.PendingMuxMode} reason=\"{nextGeneral.MuxStatusReason}\"");
        }

        var nextDisplay = st.Display with
        {
            AvailableIccProfiles = _cachedIccProfiles.Count > 0 ? _cachedIccProfiles : st.Display.AvailableIccProfiles,
            ActiveIccProfile = !string.IsNullOrWhiteSpace(_cachedLiveActiveIcc) ? _cachedLiveActiveIcc : st.Display.ActiveIccProfile,
            FactoryCalibrationActive = refreshIcc || needInit ? _cachedLiveFactoryCalActive : st.Display.FactoryCalibrationActive
        };
        if ((refreshIcc || needInit) && _cachedLiveLinearGamma == true && nextDisplay.Preset != DisplayPresetMode.Standard)
        {
            nextDisplay = DisplayColorEngine.CreatePreset(DisplayPresetMode.Standard, nextDisplay);
        }

        var enriched = st with
        {
            Capabilities = nextCaps,
            General = nextGeneral,
            Display = nextDisplay,
            Preferences = st.Preferences with
            {
                AutoStartEnabled = _cachedAutoStartEnabled
            }
        };
        _lastState = enriched;
        _hasValidState = true;
        return enriched;
    }

    public async Task<TelemetrySnapshot> GetTelemetryAsync()
    {
        if (_sandbox is not null)
            return _sandbox.GetTelemetry();

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdGetTelemetry, null, 800, 2500).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                _consecutiveTelemetryMisses = 0;
                var snap = JsonSerializer.Deserialize<TelemetrySnapshot>(call.Response.PayloadJson);
                if (snap is not null) return snap;
            }
            // If the pipe connected but the service is busy writing EC fan tables, return last known telemetry
            // instead of dropping ConnectedToElevatedService and spawning a conflicting local orchestrator!
            if (call.PipeConnected)
            {
                _consecutiveTelemetryMisses = 0;
                return _lastState.Telemetry;
            }

            // ADR-0014: Require 3 consecutive non-connected misses before dropping ConnectedToElevatedService
            _consecutiveTelemetryMisses++;
            if (_consecutiveTelemetryMisses < 3 && _hasValidState)
                return _lastState.Telemetry;

            ConnectedToElevatedService = false;
        }
        return await Task.Run(() => EnsureLocalFallback().GetTelemetryOnly()).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetOperatingModeAsync(OperatingMode mode)
    {
        if (_sandbox is not null)
            return _sandbox.SetOperatingMode(mode);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSetOperatingMode, mode, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "已切换运行模式", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务正在繁忙处理中，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetOperatingMode(mode, raiseOsd: false)).ConfigureAwait(false);
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State).ConfigureAwait(false));
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetFanBoostAsync(bool enabled)
    {
        if (_sandbox is not null)
            return _sandbox.SetFanBoost(enabled);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSetFanBoost, enabled, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? (enabled ? "一键强冷已开启" : "一键强冷已关闭"), await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetFanBoost(enabled, raiseOsd: false)).ConfigureAwait(false);
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State).ConfigureAwait(false));
    }

    public async Task<ConsoleFullState> UpdatePerformanceAsync(PerformanceSettings perf) =>
        (await UpdatePerformanceDetailedAsync(perf).ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdatePerformanceDetailedAsync(PerformanceSettings perf)
    {
        if (_sandbox is not null)
            return _sandbox.UpdatePerformanceDetailed(perf);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdatePerformance, perf, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                {
                    return (call.Response.Success, call.Response.Error ?? "性能设置已生效", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
                }
            }
            if (call.PipeConnected)
                return (false, "硬件服务正在繁忙处理中，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdatePerformanceDetailed(perf)).ConfigureAwait(false);
        return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State).ConfigureAwait(false));
    }

    public Task<(bool Success, string Message, ConsoleFullState State)> UpdateGeneralAsync(GeneralSettings updated, GeneralSettings previous) =>
        PatchGeneralAsync(GeneralSettingsPatch.Diff(previous, updated));

    public async Task<(bool Success, string Message, ConsoleFullState State)> PatchGeneralAsync(GeneralSettingsPatch patch)
    {
        if (_sandbox is not null)
            return _sandbox.PatchGeneral(patch);

        await _generalWriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool sessionOk = true;
            var sessionErrors = new List<string>();
            var sanitized = patch;
            bool tpChanged = patch.TouchpadEnabled.HasValue;
            bool wifiChanged = patch.WifiEnabled.HasValue;
            bool btChanged = patch.BluetoothEnabled.HasValue;

            // 1. Session-1 Precision TouchPad toggle (must run in interactive user session!)
            if (tpChanged)
            {
                bool targetTp = patch.TouchpadEnabled!.Value;
                bool tpOk = await Task.Run(() => PrecisionTouchpadBridge.SetTouchpadEnabled(targetTp)).ConfigureAwait(false);
                bool hasPrecisionKey = PrecisionTouchpadBridge.HasPrecisionTouchpadStatusKey();
                if (!tpOk && hasPrecisionKey)
                {
                    sessionOk = false;
                    sessionErrors.Add("未能切换 Windows 精确式触控板状态");
                    sanitized = sanitized with { TouchpadEnabled = PrecisionTouchpadBridge.IsTouchpadEnabled(_cachedTouchpadEnabled) };
                }
                if (tpOk || !hasPrecisionKey)
                {
                    _cachedTouchpadEnabled = targetTp;
                }
            }

            // 2. Session-1 Wi-Fi Radio toggle
            if (wifiChanged)
            {
                bool targetWifi = patch.WifiEnabled!.Value;
                bool wifiOk = await SetSessionRadioAsync(RadioKind.WiFi, targetWifi).ConfigureAwait(false);
                if (!wifiOk)
                {
                    sessionOk = false;
                    sessionErrors.Add("Wi-Fi 开关切换被系统策略阻止");
                    sanitized = sanitized with { WifiEnabled = null };
                }
                if (wifiOk)
                {
                    _cachedWifiEnabled = targetWifi;
                }
            }

            // 3. Session-1 Bluetooth Radio toggle
            if (btChanged)
            {
                bool targetBt = patch.BluetoothEnabled!.Value;
                bool btOk = await SetSessionRadioAsync(RadioKind.Bluetooth, targetBt).ConfigureAwait(false);
                if (!btOk)
                {
                    sessionOk = false;
                    sessionErrors.Add("蓝牙开关切换被系统策略阻止");
                    sanitized = sanitized with { BluetoothEnabled = null };
                }
                if (btOk)
                {
                    _cachedBluetoothEnabled = targetBt;
                }
            }

            // 4. Forward narrow patch to Service or local fallback (never overwrites unrelated fields in flight!)
            (bool svcOk, string svcMsg, ConsoleFullState st) backendRes;
            if (ConnectedToElevatedService)
            {
                var call = await _ipc.SendDetailedAsync(IpcConstants.CmdPatchGeneral, sanitized, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
                if (call.Response?.PayloadJson is not null)
                {
                    var parsed = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                    if (parsed is not null)
                    {
                        backendRes = (call.Response.Success, call.Response.Error ?? "设置已生效", parsed);
                        goto FinalizeGeneral;
                    }
                }
                if (call.PipeConnected)
                {
                    backendRes = (false, "硬件服务响应超时，请稍后重试", _lastState);
                    goto FinalizeGeneral;
                }
                ConnectedToElevatedService = false;
            }
            backendRes = await Task.Run(() => EnsureLocalFallback().PatchGeneral(sanitized)).ConfigureAwait(false);

        FinalizeGeneral:
            var enriched = await EnrichWithSession1HardwareStateAsync(
                backendRes.st,
                refreshTouchpad: tpChanged,
                refreshRadios: wifiChanged || btChanged).ConfigureAwait(false);

            bool combinedOk = sessionOk && backendRes.svcOk;
            var allErrs = new List<string>(sessionErrors);
            if (!backendRes.svcOk && !string.IsNullOrWhiteSpace(backendRes.svcMsg))
                allErrs.Add(backendRes.svcMsg);
            return (combinedOk, combinedOk ? "设置已生效" : string.Join("；", allErrs), enriched);
        }
        finally
        {
            _generalWriteGate.Release();
        }
    }

    private static async Task<bool> SetSessionRadioAsync(RadioKind kind, bool enable)
    {
        try
        {
            var access = await Radio.RequestAccessAsync().AsTask().ConfigureAwait(false);
            if (access != RadioAccessStatus.Allowed) return false;
            var radios = await Radio.GetRadiosAsync().AsTask().ConfigureAwait(false);
            bool any = false;
            foreach (var r in radios.Where(x => x.Kind == kind))
            {
                var st = await r.SetStateAsync(enable ? RadioState.On : RadioState.Off).AsTask().ConfigureAwait(false);
                if (st == RadioAccessStatus.Allowed) any = true;
            }
            return any;
        }
        catch { return false; }
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetMuxModeAsync(MuxDisplayMode target)
    {
        var res = await SetMuxModeDetailedAsync(target).ConfigureAwait(false);
        return (res.Success, res.Message, res.State ?? _lastState);
    }

    public async Task<MuxSwitchResponse> SetMuxModeDetailedAsync(MuxDisplayMode target)
    {
        if (_sandbox is not null)
            return _sandbox.SetMuxModeDetailed(target);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSetMuxMode, target, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                try
                {
                    var structured = JsonSerializer.Deserialize<MuxSwitchResponse>(call.Response.PayloadJson);
                    if (structured is not null && (structured.State is not null || structured.FailureKind != MuxFailureKind.None || !string.IsNullOrWhiteSpace(structured.Message)))
                    {
                        var enrichedState = structured.State is not null
                            ? await EnrichWithSession1HardwareStateAsync(structured.State).ConfigureAwait(false)
                            : _lastState;
                        return structured with { State = enrichedState };
                    }
                }
                catch { }

                var legacyState = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (legacyState is not null)
                {
                    var enrichedLegacy = await EnrichWithSession1HardwareStateAsync(legacyState).ConfigureAwait(false);
                    var legacyKind = call.Response.Success ? MuxFailureKind.None : MuxFailureKind.FirmwareUnsupported;
                    return new MuxSwitchResponse(call.Response.Success, legacyKind, call.Response.Error ?? "UEFI 写入成功，重启生效", enrichedLegacy);
                }
            }
            if (call.PipeConnected)
                return new MuxSwitchResponse(false, MuxFailureKind.WriteRejected, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetMuxModeDetailed(target)).ConfigureAwait(false);
        var enrichedLocal = res.State is not null
            ? await EnrichWithSession1HardwareStateAsync(res.State).ConfigureAwait(false)
            : _lastState;
        return res with { State = enrichedLocal };
    }

    public Task TriggerDisplayOffAsync()
    {
        if (_sandbox is not null)
            return Task.CompletedTask;

        // Session-1 mandatory: SC_MONITORPOWER fails in Session 0!
        return Task.Run(() =>
        {
            SendMessageW(new IntPtr(0xFFFF), 0x0112, new IntPtr(0xF170), new IntPtr(2));
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public async Task<ConsoleFullState> UpdateLightingAsync(KeyboardLightingSettings lighting) =>
        (await UpdateLightingDetailedAsync(lighting).ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateLightingDetailedAsync(KeyboardLightingSettings lighting)
    {
        if (_sandbox is not null)
            return (true, "键盘背光已更新", _sandbox.UpdateLighting(lighting));

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateLighting, lighting, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "键盘背光已更新", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateLightingDetailed(lighting)).ConfigureAwait(false);
        return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State).ConfigureAwait(false));
    }

    public async Task SetKeyboardTempSleepAsync(bool sleepOff)
    {
        if (_sandbox is not null) return;

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSetKeyboardTempSleep, sleepOff, ConnectTimeoutMs, 1500).ConfigureAwait(false);
            if (call.Response is { Success: true } || call.PipeConnected) return;
            ConnectedToElevatedService = false;
        }
        await Task.Run(() => EnsureLocalFallback().SetKeyboardTempSleep(sleepOff)).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateBatteryAsync(BatterySettings battery)
    {
        if (_sandbox is not null)
            return _sandbox.UpdateBattery(battery);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateBattery, battery, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "电池养护策略已更新", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().UpdateBattery(battery)).ConfigureAwait(false);
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State).ConfigureAwait(false));
    }

    public async Task<ConsoleFullState> UpdateDisplayAsync(DisplaySettings display) =>
        (await UpdateDisplayDetailedAsync(display).ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateDisplayDetailedAsync(DisplaySettings display)
    {
        if (_sandbox is not null)
            return (true, "显示色彩已更新", _sandbox.UpdateDisplay(display));

        // Session-1 mandatory: GDI32 Gamma Ramp & Magnification MUST run on user desktop!
        await Task.Run(() => _sessionDisplay.ApplyColorSettings(display)).ConfigureAwait(false);
        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateDisplay, display, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "显示色彩已更新", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateDisplayDetailed(display)).ConfigureAwait(false);
        return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State).ConfigureAwait(false));
    }

    public async Task<(bool Success, ConsoleFullState State)> ApplyIccProfileAsync(string fileName)
    {
        var (ok, _, st) = await ApplyIccProfileDetailedAsync(fileName).ConfigureAwait(false);
        return (ok, st);
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> ApplyIccProfileDetailedAsync(string fileName)
    {
        if (_sandbox is not null)
        {
            var (sbOk, sbSt) = _sandbox.ApplyIccProfile(fileName);
            return (sbOk, sbOk ? "出厂校色方案已启用" : "校色方案加载失败", sbSt);
        }

        bool ok = await Task.Run(() => _sessionDisplay.ApplyFactoryIccProfile(fileName)).ConfigureAwait(false);
        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdApplyIccProfile, fileName, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                {
                    st = st with
                    {
                        Display = st.Display with
                        {
                            FactoryCalibrationActive = ok,
                            ColorFeatureEnabled = !ok && st.Display.ColorFeatureEnabled,
                            ActiveIccProfile = ok ? fileName : st.Display.ActiveIccProfile
                        }
                    };
                    bool saveFailed = !call.Response.Success && !string.IsNullOrWhiteSpace(call.Response.Error) &&
                                      call.Response.Error.Contains("未保存", StringComparison.Ordinal);
                    bool finalOk = ok && !saveFailed;
                    string msg = !ok
                        ? "未找到对应的出厂校色文件或系统拒绝写入"
                        : (saveFailed ? call.Response.Error! : "出厂校色方案已启用");
                    return (finalOk, msg, await EnrichWithSession1HardwareStateAsync(st, refreshIcc: true).ConfigureAwait(false));
                }
            }
            if (call.PipeConnected)
                return (ok, ok ? "出厂校色方案已启用" : "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().ApplyIccProfileDetailed(fileName)).ConfigureAwait(false);
        bool localSaveFailed = !res.Success && res.Message.Contains("未保存", StringComparison.Ordinal);
        bool combined = (ok || res.Success) && !localSaveFailed;
        string finalMsg = localSaveFailed ? res.Message : (combined ? "出厂校色方案已启用" : res.Message);
        return (combined, finalMsg, await EnrichWithSession1HardwareStateAsync(res.State, refreshIcc: true).ConfigureAwait(false));
    }

    public async Task<ConsoleFullState> ResetDisplayColorAsync() =>
        (await ResetDisplayColorDetailedAsync().ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> ResetDisplayColorDetailedAsync()
    {
        if (_sandbox is not null)
            return (true, "已恢复默认色彩", _sandbox.ResetDisplayColor());

        await Task.Run(() => _sessionDisplay.ResetToNeutral()).ConfigureAwait(false);
        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdResetDisplayColor, null, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "已恢复默认色彩", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().ResetDisplayColorDetailed()).ConfigureAwait(false);
        return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State).ConfigureAwait(false));
    }

    public Task<ConsoleFullState> SetStartupModeAsync(OperatingMode startupMode) =>
        SetStartupModeAsync(applyOnBoot: true, startupMode);

    public async Task<ConsoleFullState> SetStartupModeAsync(bool applyOnBoot, OperatingMode startupMode) =>
        (await SetStartupModeDetailedAsync(applyOnBoot, startupMode).ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetStartupModeDetailedAsync(bool applyOnBoot, OperatingMode startupMode)
    {
        if (_sandbox is not null)
            return (true, "开机默认性能模式已保存", _sandbox.SetStartupMode(applyOnBoot, startupMode));

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(
                IpcConstants.CmdSetStartupMode,
                new StartupModeConfig(applyOnBoot, startupMode),
                ConnectTimeoutMs,
                WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "开机默认性能模式已保存", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().SetStartupModeDetailed(applyOnBoot, startupMode)).ConfigureAwait(false);
        return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State).ConfigureAwait(false));
    }

    public async Task<ConsoleFullState> UpdatePreferencesAsync(AppPreferences prefs) =>
        (await UpdatePreferencesDetailedAsync(prefs).ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdatePreferencesDetailedAsync(AppPreferences prefs)
    {
        if (_sandbox is not null)
            return (true, "偏好设置已保存", _sandbox.UpdatePreferences(prefs));

        await _prefsWriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ConnectedToElevatedService)
            {
                var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdatePreferences, prefs, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
                if (call.Response?.PayloadJson is not null)
                {
                    var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                    if (st is not null)
                        return (call.Response.Success, call.Response.Error ?? "偏好设置已保存", await EnrichWithSession1HardwareStateAsync(st, refreshAutoStart: true).ConfigureAwait(false));
                }
                if (call.PipeConnected)
                    return (false, "硬件服务响应超时，请稍后重试", _lastState);
                ConnectedToElevatedService = false;
            }
            var local = await Task.Run(() => EnsureLocalFallback().UpdatePreferencesDetailed(prefs)).ConfigureAwait(false);
            return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State, refreshAutoStart: true).ConfigureAwait(false));
        }
        finally
        {
            _prefsWriteGate.Release();
        }
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> PatchPreferencesDetailedAsync(AppPreferencesPatch patch)
    {
        if (_sandbox is not null)
            return _sandbox.PatchPreferences(patch);

        await _prefsWriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ConnectedToElevatedService)
            {
                var call = await _ipc.SendDetailedAsync(IpcConstants.CmdPatchPreferences, patch, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
                if (call.Response?.PayloadJson is not null)
                {
                    var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                    if (st is not null)
                        return (call.Response.Success, call.Response.Error ?? "偏好设置已保存", await EnrichWithSession1HardwareStateAsync(st, refreshAutoStart: patch.AutoStartEnabled.HasValue).ConfigureAwait(false));
                }
                if (call.PipeConnected)
                    return (false, "硬件服务响应超时，请稍后重试", _lastState);
                ConnectedToElevatedService = false;
            }
            var local = await Task.Run(() => EnsureLocalFallback().PatchPreferences(patch)).ConfigureAwait(false);
            return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State, refreshAutoStart: patch.AutoStartEnabled.HasValue).ConfigureAwait(false));
        }
        finally
        {
            _prefsWriteGate.Release();
        }
    }

    public async Task<ConsoleFullState> UpdateAppBindingsAsync(AppBindingConfig config) =>
        (await UpdateAppBindingsDetailedAsync(config).ConfigureAwait(false)).State;

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateAppBindingsDetailedAsync(AppBindingConfig config)
    {
        if (_sandbox is not null)
            return (true, "应用绑定已保存", _sandbox.UpdateAppBindings(config));

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateAppBindings, config, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? "应用绑定已保存", await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务响应超时，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateAppBindingsDetailed(config)).ConfigureAwait(false);
        return (local.Success, local.Message, await EnrichWithSession1HardwareStateAsync(local.State).ConfigureAwait(false));
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetExperimentalCompatibilityAsync(bool enable)
    {
        if (_sandbox is not null)
            return (true, "测试模式默认已解锁全部页面", _sandbox.GetFullState());

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdSetExperimentalCompatibility, enable, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return (call.Response.Success, call.Response.Error ?? (enable ? "已开启试验性兼容模式" : "已关闭试验性兼容模式"), await EnrichWithSession1HardwareStateAsync(st, refreshIcc: true, refreshAutoStart: true).ConfigureAwait(false));
            }
            if (call.PipeConnected)
                return (false, "硬件服务正在繁忙处理中，请稍后重试", _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetExperimentalCompatibility(enable)).ConfigureAwait(false);
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State, refreshIcc: true, refreshAutoStart: true).ConfigureAwait(false));
    }

    public async Task<HardwareDiagnosticSnapshot> GetDeepDiagnosticsAsync()
    {
        if (_sandbox is not null)
            return _sandbox.BuildSimulatedDiagnostics();

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdGetDeepDiagnostics, null, ConnectTimeoutMs, 12000).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var snap = JsonSerializer.Deserialize<HardwareDiagnosticSnapshot>(call.Response.PayloadJson);
                if (snap is not null)
                    return await Task.Run(() => HardwareDiagnosticCollector.MergeSession1Data(snap)).ConfigureAwait(false);
            }
        }
        return await Task.Run(() => EnsureLocalFallback().CollectDeepDiagnostics(collectedByElevatedService: false)).ConfigureAwait(false);
    }

    private void DisposeLocalFallbackAsync()
    {
        HardwareOrchestrator? toDispose;
        lock (_fallbackLock)
        {
            toDispose = _localFallback;
            _localFallback = null;
        }
        if (toDispose is not null)
            _ = Task.Run(() => { try { toDispose.Dispose(); } catch { } });
    }

    public void Dispose() => DisposeLocalFallbackAsync();
}

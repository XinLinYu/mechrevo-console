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

    // Cached Session-1 hardware values (refreshed off UI thread only when needed!)
    private bool _session1Initialized;
    private bool _cachedTouchpadEnabled = true;
    private bool _cachedWifiEnabled = true;
    private bool _cachedBluetoothEnabled = true;
    private List<string> _cachedIccProfiles = new();
    private string _cachedLiveActiveIcc = "";
    private bool _cachedLiveFactoryCalActive;
    private bool? _cachedLiveLinearGamma;
    private bool _cachedAutoStartEnabled;
    private bool _hasValidState;
    private int _consecutiveTelemetryMisses;
    private long _lastReconnectAttemptTickMs;
    private ConsoleFullState _lastState = new();

    public bool ConnectedToElevatedService { get; private set; }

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
                    state = await ReconcileServiceExperimentalUnlockAsync(state).ConfigureAwait(false);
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
        if (coldOpen)
        {
            await Task.Run(() => OemTakeoverManager.TryEnsureServiceRunning(waitMs: 1800)).ConfigureAwait(false);
        }

        string cmd = coldOpen ? IpcConstants.CmdSyncFromHardware : IpcConstants.CmdGetFullState;
        int readTimeout = coldOpen ? 4500 : ReadTimeoutMs;
        int maxAttempts = coldOpen ? 3 : 1;
        bool anyPipeConnected = false;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            int connectMs = attempt == 0 ? 450 : 750;
            var call = await _ipc.SendDetailedAsync(cmd, null, connectMs, readTimeout).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                ConnectedToElevatedService = true;
                _consecutiveTelemetryMisses = 0;
                DisposeLocalFallbackAsync();
                var state = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (state is not null)
                {
                    state = await ReconcileServiceExperimentalUnlockAsync(state).ConfigureAwait(false);
                    return await EnrichWithSession1HardwareStateAsync(state, refreshTouchpad: true, refreshRadios: true, refreshIcc: coldOpen || !_session1Initialized, refreshAutoStart: true).ConfigureAwait(false);
                }
            }
            anyPipeConnected |= call.PipeConnected;
            if (attempt + 1 < maxAttempts)
                await Task.Delay(220 * (attempt + 1)).ConfigureAwait(false);
        }

        // CRITICAL GUARDRAIL (ADR-0010): NEVER return an uninitialized empty new ConsoleFullState()
        // when the pipe connected but timed out during cold startup!
        if (anyPipeConnected && _hasValidState)
            return _lastState;

        ConnectedToElevatedService = false;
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
                state = await ReconcileServiceExperimentalUnlockAsync(state).ConfigureAwait(false);
                ConnectedToElevatedService = true;
                DisposeLocalFallbackAsync();
                return await EnrichWithSession1HardwareStateAsync(state, refreshTouchpad: true, refreshRadios: true, refreshIcc: true, refreshAutoStart: true).ConfigureAwait(false);
            }
        }
        return null;
    }

    private async Task<ConsoleFullState> ReconcileServiceExperimentalUnlockAsync(ConsoleFullState serviceState)
    {
        bool localWasUnlocked =
            _hasValidState &&
            _lastState.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked;
        bool serviceStillLocked =
            serviceState.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate;
        if (!localWasUnlocked || !serviceStillLocked)
            return serviceState;

        var syncCall = await _ipc
            .SendDetailedAsync(IpcConstants.CmdSetExperimentalCompatibility, true, ConnectTimeoutMs, WriteTimeoutMs)
            .ConfigureAwait(false);
        if (syncCall.Response is { Success: true, PayloadJson: not null })
        {
            var synced = JsonSerializer.Deserialize<ConsoleFullState>(syncCall.Response.PayloadJson);
            if (synced is not null)
                return synced;
        }
        return serviceState;
    }

    private async Task<ConsoleFullState> EnrichWithSession1HardwareStateAsync(
        ConsoleFullState st,
        bool refreshTouchpad = false,
        bool refreshRadios = false,
        bool refreshIcc = false,
        bool refreshAutoStart = false)
    {
        bool needInit = !_session1Initialized;

        DisplayGpuTopologyInfo? sessionTopology = null;
        if (needInit || refreshTouchpad || refreshIcc || refreshAutoStart)
        {
            await Task.Run(() =>
            {
                if (needInit || refreshTouchpad)
                {
                    _cachedTouchpadEnabled = PrecisionTouchpadBridge.HasPrecisionTouchpadStatusKey()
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

                    if (st.General.MuxStatus != HardwareItemStatus.Available ||
                        st.General.CurrentMuxMode == MuxDisplayMode.Unknown ||
                        string.IsNullOrWhiteSpace(st.Capabilities.ActiveDisplayTopology))
                    {
                        sessionTopology = GeneralDevicesEngine.ProbeOsDisplayGpuTopology();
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

        var nextGeneral = st.General with
        {
            TouchpadEnabled = _cachedTouchpadEnabled,
            WifiEnabled = _cachedWifiEnabled,
            BluetoothEnabled = _cachedBluetoothEnabled
        };
        var nextCaps = st.Capabilities;
        if (sessionTopology is not null)
        {
            if (string.IsNullOrWhiteSpace(nextCaps.ActiveDisplayTopology) && !string.IsNullOrWhiteSpace(sessionTopology.Summary))
            {
                nextCaps = nextCaps with { ActiveDisplayTopology = sessionTopology.Summary };
            }
            if (nextGeneral.MuxStatus != HardwareItemStatus.Available &&
                sessionTopology.InferredMuxMode != MuxDisplayMode.Unknown)
            {
                var nextMuxStatus = nextGeneral.MuxStatus == HardwareItemStatus.Unsupported
                    ? HardwareItemStatus.ViewOnly
                    : nextGeneral.MuxStatus;
                string nextMuxReason = nextMuxStatus == HardwareItemStatus.ViewOnly && string.IsNullOrWhiteSpace(nextGeneral.MuxStatusReason)
                    ? "暂不支持软件切换（可前往 BIOS 调整）"
                    : nextGeneral.MuxStatusReason;
                nextGeneral = nextGeneral with
                {
                    CurrentMuxMode = sessionTopology.InferredMuxMode,
                    MuxStatus = nextMuxStatus,
                    MuxStatusReason = nextMuxReason
                };
            }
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

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateGeneralAsync(GeneralSettings updated, GeneralSettings previous)
    {
        if (_sandbox is not null)
            return _sandbox.UpdateGeneral(updated);

        bool sessionOk = true;
        var sessionErrors = new List<string>();
        var sanitized = updated;
        bool tpChanged = updated.TouchpadEnabled != previous.TouchpadEnabled;
        bool wifiChanged = updated.WifiEnabled != previous.WifiEnabled;
        bool btChanged = updated.BluetoothEnabled != previous.BluetoothEnabled;

        // 1. Session-1 Precision TouchPad toggle (must run in interactive user session!)
        if (tpChanged)
        {
            bool tpOk = await Task.Run(() => PrecisionTouchpadBridge.SetTouchpadEnabled(updated.TouchpadEnabled)).ConfigureAwait(false);
            if (!tpOk && PrecisionTouchpadBridge.HasPrecisionTouchpadStatusKey())
            {
                sessionOk = false;
                sessionErrors.Add("未能切换 Windows 精确式触控板状态");
                sanitized = sanitized with { TouchpadEnabled = PrecisionTouchpadBridge.IsTouchpadEnabled(previous.TouchpadEnabled) };
            }
            else
            {
                _cachedTouchpadEnabled = sanitized.TouchpadEnabled;
            }
        }

        // 2. Session-1 Wi-Fi Radio toggle
        if (wifiChanged)
        {
            bool wifiOk = await SetSessionRadioAsync(RadioKind.WiFi, updated.WifiEnabled).ConfigureAwait(false);
            if (!wifiOk)
            {
                sessionOk = false;
                sessionErrors.Add("Wi-Fi 开关切换被系统策略阻止");
                sanitized = sanitized with { WifiEnabled = previous.WifiEnabled };
            }
            else
            {
                _cachedWifiEnabled = sanitized.WifiEnabled;
            }
        }

        // 3. Session-1 Bluetooth Radio toggle
        if (btChanged)
        {
            bool btOk = await SetSessionRadioAsync(RadioKind.Bluetooth, updated.BluetoothEnabled).ConfigureAwait(false);
            if (!btOk)
            {
                sessionOk = false;
                sessionErrors.Add("蓝牙开关切换被系统策略阻止");
                sanitized = sanitized with { BluetoothEnabled = previous.BluetoothEnabled };
            }
            else
            {
                _cachedBluetoothEnabled = sanitized.BluetoothEnabled;
            }
        }

        // 4. Forward EC/UEFI/Camera/Brightness & persistence to Service or local fallback
        (bool svcOk, string svcMsg, ConsoleFullState st) backendRes;
        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateGeneral, sanitized, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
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
        backendRes = await Task.Run(() => EnsureLocalFallback().UpdateGeneral(sanitized)).ConfigureAwait(false);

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

    public async Task<ConsoleFullState> UpdateLightingAsync(KeyboardLightingSettings lighting)
    {
        if (_sandbox is not null)
            return _sandbox.UpdateLighting(lighting);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateLighting, lighting, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false);
            }
            if (call.PipeConnected)
                return _lastState;
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateLighting(lighting)).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local).ConfigureAwait(false);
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

    public async Task<ConsoleFullState> UpdateDisplayAsync(DisplaySettings display)
    {
        if (_sandbox is not null)
            return _sandbox.UpdateDisplay(display);

        // Session-1 mandatory: GDI32 Gamma Ramp & Magnification MUST run on user desktop!
        await Task.Run(() => _sessionDisplay.ApplyColorSettings(display)).ConfigureAwait(false);
        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateDisplay, display, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false);
            }
            if (call.PipeConnected)
                return _lastState;
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateDisplay(display)).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local).ConfigureAwait(false);
    }

    public async Task<(bool Success, ConsoleFullState State)> ApplyIccProfileAsync(string fileName)
    {
        if (_sandbox is not null)
            return _sandbox.ApplyIccProfile(fileName);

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
                    return (ok, await EnrichWithSession1HardwareStateAsync(st, refreshIcc: true).ConfigureAwait(false));
                }
            }
            if (call.PipeConnected)
                return (ok, _lastState);
            ConnectedToElevatedService = false;
        }
        var res = await Task.Run(() => EnsureLocalFallback().ApplyIccProfile(fileName)).ConfigureAwait(false);
        return (ok || res.Success, await EnrichWithSession1HardwareStateAsync(res.State, refreshIcc: true).ConfigureAwait(false));
    }

    public async Task<ConsoleFullState> ResetDisplayColorAsync()
    {
        if (_sandbox is not null)
            return _sandbox.ResetDisplayColor();

        await Task.Run(() => _sessionDisplay.ResetToNeutral()).ConfigureAwait(false);
        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdResetDisplayColor, null, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false);
            }
            if (call.PipeConnected)
                return _lastState;
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().ResetDisplayColor()).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local).ConfigureAwait(false);
    }

    public Task<ConsoleFullState> SetStartupModeAsync(OperatingMode startupMode) =>
        SetStartupModeAsync(applyOnBoot: true, startupMode);

    public async Task<ConsoleFullState> SetStartupModeAsync(bool applyOnBoot, OperatingMode startupMode)
    {
        if (_sandbox is not null)
            return _sandbox.SetStartupMode(applyOnBoot, startupMode);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(
                IpcConstants.CmdSetStartupMode,
                new StartupModeConfig(applyOnBoot, startupMode),
                ConnectTimeoutMs,
                WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false);
            }
            if (call.PipeConnected)
                return _lastState;
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().SetStartupMode(applyOnBoot, startupMode)).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local).ConfigureAwait(false);
    }

    public async Task<ConsoleFullState> UpdatePreferencesAsync(AppPreferences prefs)
    {
        if (_sandbox is not null)
            return _sandbox.UpdatePreferences(prefs);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdatePreferences, prefs, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return await EnrichWithSession1HardwareStateAsync(st, refreshAutoStart: true).ConfigureAwait(false);
            }
            if (call.PipeConnected)
                return _lastState;
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdatePreferences(prefs)).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local, refreshAutoStart: true).ConfigureAwait(false);
    }

    public async Task<ConsoleFullState> UpdateAppBindingsAsync(AppBindingConfig config)
    {
        if (_sandbox is not null)
            return _sandbox.UpdateAppBindings(config);

        if (ConnectedToElevatedService)
        {
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdUpdateAppBindings, config, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
            if (call.Response is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(call.Response.PayloadJson);
                if (st is not null)
                    return await EnrichWithSession1HardwareStateAsync(st).ConfigureAwait(false);
            }
            if (call.PipeConnected)
                return _lastState;
            ConnectedToElevatedService = false;
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateAppBindings(config)).ConfigureAwait(false);
        return await EnrichWithSession1HardwareStateAsync(local).ConfigureAwait(false);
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
            var call = await _ipc.SendDetailedAsync(IpcConstants.CmdGetDeepDiagnostics, null, ConnectTimeoutMs, WriteTimeoutMs).ConfigureAwait(false);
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

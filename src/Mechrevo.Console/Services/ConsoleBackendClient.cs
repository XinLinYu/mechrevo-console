using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Windows.Devices.Radios;

namespace Mechrevo.Console.Services;

/// <summary>
/// Unified Hardware Backend Client enforcing ADR-0003 Session-0 / Session-1 execution boundary:
/// - Session 0 (MechrevoConsoleService over Named Pipe): EC registers, UEFI NVRAM MUX/Voltage, Camera PnP.
/// - Session 1 (Interactive User Session here): Windows 11 Precision TouchPad, GDI32 Gamma / Magnification / WCS ICC,
///   Wi-Fi / Bluetooth WinRT Radios, Instant Display Off, and HKCU Autostart status.
/// </summary>
public sealed class ConsoleBackendClient : IDisposable
{
    private readonly ConsoleIpcClient _ipc = new();
    private readonly DisplayColorEngine _sessionDisplay = new();
    private HardwareOrchestrator? _localFallback;
    private readonly object _fallbackLock = new();

    public bool ConnectedToElevatedService { get; private set; }

    public event Action<HardwareOsdEvent>? OsdEventReceived;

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
        var resp = await _ipc.SendAsync(IpcConstants.CmdSyncFromHardware, null, 450);
        if (resp is { Success: true, PayloadJson: not null })
        {
            ConnectedToElevatedService = true;
            DisposeLocalFallbackAsync();
            var state = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
            if (state is not null)
                return await EnrichWithSession1HardwareStateAsync(state);
        }
        ConnectedToElevatedService = false;
        var local = await Task.Run(() => EnsureLocalFallback().SyncFromHardware());
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task<ConsoleFullState> GetFullStateAsync()
    {
        var resp = await _ipc.SendAsync(IpcConstants.CmdGetFullState, null, 200);
        if (resp is { Success: true, PayloadJson: not null })
        {
            ConnectedToElevatedService = true;
            DisposeLocalFallbackAsync();
            var state = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
            if (state is not null)
                return await EnrichWithSession1HardwareStateAsync(state);
        }
        ConnectedToElevatedService = false;
        var local = await Task.Run(() => EnsureLocalFallback().GetFullState());
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    private async Task<ConsoleFullState> EnrichWithSession1HardwareStateAsync(ConsoleFullState st)
    {
        // Always reflect true Session-1 Precision TouchPad, Wi-Fi/BT Radios, ICC list, and Autostart
        bool tpEnabled = PrecisionTouchpadBridge.HasPrecisionTouchpadStatusKey()
            ? PrecisionTouchpadBridge.IsTouchpadEnabled(st.General.TouchpadEnabled)
            : st.General.TouchpadEnabled;

        bool wifi = st.General.WifiEnabled;
        bool bt = st.General.BluetoothEnabled;
        try
        {
            var radios = await Radio.GetRadiosAsync();
            foreach (var r in radios)
            {
                if (r.Kind == RadioKind.WiFi) wifi = r.State == RadioState.On;
                else if (r.Kind == RadioKind.Bluetooth) bt = r.State == RadioState.On;
            }
        }
        catch { }

        var iccList = _sessionDisplay.DiscoverIccProfiles();
        bool autoStart = OemTakeoverManager.IsAutoStartEnabled();

        return st with
        {
            General = st.General with
            {
                TouchpadEnabled = tpEnabled,
                WifiEnabled = wifi,
                BluetoothEnabled = bt
            },
            Display = st.Display with
            {
                AvailableIccProfiles = iccList.Count > 0 ? iccList : st.Display.AvailableIccProfiles
            },
            Preferences = st.Preferences with
            {
                AutoStartEnabled = autoStart
            }
        };
    }

    public async Task<TelemetrySnapshot> GetTelemetryAsync()
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdGetTelemetry, null, 350);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var snap = JsonSerializer.Deserialize<TelemetrySnapshot>(resp.PayloadJson);
                if (snap is not null) return snap;
            }
            ConnectedToElevatedService = false;
        }
        return await Task.Run(() => EnsureLocalFallback().GetTelemetryOnly());
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetOperatingModeAsync(OperatingMode mode)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdSetOperatingMode, mode);
            if (resp?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return (resp.Success, resp.Error ?? "已切换运行模式", await EnrichWithSession1HardwareStateAsync(st));
            }
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetOperatingMode(mode, raiseOsd: false));
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State));
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetFanBoostAsync(bool enabled)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdSetFanBoost, enabled);
            if (resp?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return (resp.Success, resp.Error ?? (enabled ? "一键强冷已开启" : "一键强冷已关闭"), await EnrichWithSession1HardwareStateAsync(st));
            }
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetFanBoost(enabled, raiseOsd: false));
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State));
    }

    public async Task<ConsoleFullState> UpdatePerformanceAsync(PerformanceSettings perf)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdatePerformance, perf);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdatePerformance(perf));
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateGeneralAsync(GeneralSettings updated, GeneralSettings previous)
    {
        bool sessionOk = true;
        var sessionErrors = new List<string>();
        var sanitized = updated;

        // 1. Session-1 Precision TouchPad toggle (must run in interactive user session!)
        if (updated.TouchpadEnabled != previous.TouchpadEnabled)
        {
            bool tpOk = await Task.Run(() => PrecisionTouchpadBridge.SetTouchpadEnabled(updated.TouchpadEnabled));
            if (!tpOk && PrecisionTouchpadBridge.HasPrecisionTouchpadStatusKey())
            {
                sessionOk = false;
                sessionErrors.Add("未能切换 Windows 精确式触控板状态");
                sanitized = sanitized with { TouchpadEnabled = PrecisionTouchpadBridge.IsTouchpadEnabled(previous.TouchpadEnabled) };
            }
        }

        // 2. Session-1 Wi-Fi Radio toggle
        if (updated.WifiEnabled != previous.WifiEnabled)
        {
            bool wifiOk = await SetSessionRadioAsync(RadioKind.WiFi, updated.WifiEnabled);
            if (!wifiOk)
            {
                sessionOk = false;
                sessionErrors.Add("Wi-Fi 开关切换被系统策略阻止");
                sanitized = sanitized with { WifiEnabled = previous.WifiEnabled };
            }
        }

        // 3. Session-1 Bluetooth Radio toggle
        if (updated.BluetoothEnabled != previous.BluetoothEnabled)
        {
            bool btOk = await SetSessionRadioAsync(RadioKind.Bluetooth, updated.BluetoothEnabled);
            if (!btOk)
            {
                sessionOk = false;
                sessionErrors.Add("蓝牙开关切换被系统策略阻止");
                sanitized = sanitized with { BluetoothEnabled = previous.BluetoothEnabled };
            }
        }

        // 4. Forward EC/UEFI/Camera/Brightness & persistence to Service or local fallback
        (bool svcOk, string svcMsg, ConsoleFullState st) backendRes;
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdateGeneral, sanitized, timeoutMs: 4500);
            if (resp?.PayloadJson is not null)
            {
                var parsed = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (parsed is not null)
                {
                    backendRes = (resp.Success, resp.Error ?? "设置已生效", parsed);
                    goto FinalizeGeneral;
                }
            }
        }
        backendRes = await Task.Run(() => EnsureLocalFallback().UpdateGeneral(sanitized));

    FinalizeGeneral:
        var enriched = await EnrichWithSession1HardwareStateAsync(backendRes.st);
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
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed) return false;
            var radios = await Radio.GetRadiosAsync();
            bool any = false;
            foreach (var r in radios.Where(x => x.Kind == kind))
            {
                var st = await r.SetStateAsync(enable ? RadioState.On : RadioState.Off);
                if (st == RadioAccessStatus.Allowed) any = true;
            }
            return any;
        }
        catch { return false; }
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> SetMuxModeAsync(MuxDisplayMode target)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdSetMuxMode, target);
            if (resp?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return (resp.Success, resp.Error ?? "UEFI 写入成功，重启生效", await EnrichWithSession1HardwareStateAsync(st));
            }
        }
        var res = await Task.Run(() => EnsureLocalFallback().SetMuxMode(target));
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State));
    }

    public Task TriggerDisplayOffAsync()
    {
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
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdateLighting, lighting);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateLighting(lighting));
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task SetKeyboardTempSleepAsync(bool sleepOff)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdSetKeyboardTempSleep, sleepOff, 600);
            if (resp is { Success: true }) return;
        }
        await Task.Run(() => EnsureLocalFallback().SetKeyboardTempSleep(sleepOff));
    }

    public async Task<(bool Success, string Message, ConsoleFullState State)> UpdateBatteryAsync(BatterySettings battery)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdateBattery, battery);
            if (resp?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return (resp.Success, resp.Error ?? "电池养护策略已更新", await EnrichWithSession1HardwareStateAsync(st));
            }
        }
        var res = await Task.Run(() => EnsureLocalFallback().UpdateBattery(battery));
        return (res.Success, res.Message, await EnrichWithSession1HardwareStateAsync(res.State));
    }

    public async Task<ConsoleFullState> UpdateDisplayAsync(DisplaySettings display)
    {
        // Session-1 mandatory: GDI32 Gamma Ramp & Magnification MUST run on user desktop!
        await Task.Run(() => _sessionDisplay.ApplyColorSettings(display));
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdateDisplay, display);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateDisplay(display));
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task<(bool Success, ConsoleFullState State)> ApplyIccProfileAsync(string fileName)
    {
        bool ok = await Task.Run(() => _sessionDisplay.ApplyFactoryIccProfile(fileName));
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdApplyIccProfile, fileName);
            if (resp?.PayloadJson is not null)
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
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
                    return (ok, await EnrichWithSession1HardwareStateAsync(st));
                }
            }
        }
        var res = await Task.Run(() => EnsureLocalFallback().ApplyIccProfile(fileName));
        return (ok || res.Success, await EnrichWithSession1HardwareStateAsync(res.State));
    }

    public async Task<ConsoleFullState> ResetDisplayColorAsync()
    {
        await Task.Run(() => _sessionDisplay.ResetToNeutral());
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdResetDisplayColor);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().ResetDisplayColor());
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task<ConsoleFullState> SetStartupModeAsync(OperatingMode startupMode)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdSetStartupMode, startupMode);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().SetStartupMode(startupMode));
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task<ConsoleFullState> UpdatePreferencesAsync(AppPreferences prefs)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdatePreferences, prefs);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdatePreferences(prefs));
        return await EnrichWithSession1HardwareStateAsync(local);
    }

    public async Task<ConsoleFullState> UpdateAppBindingsAsync(AppBindingConfig config)
    {
        if (ConnectedToElevatedService)
        {
            var resp = await _ipc.SendAsync(IpcConstants.CmdUpdateAppBindings, config);
            if (resp is { Success: true, PayloadJson: not null })
            {
                var st = JsonSerializer.Deserialize<ConsoleFullState>(resp.PayloadJson);
                if (st is not null) return await EnrichWithSession1HardwareStateAsync(st);
            }
        }
        var local = await Task.Run(() => EnsureLocalFallback().UpdateAppBindings(config));
        return await EnrichWithSession1HardwareStateAsync(local);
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

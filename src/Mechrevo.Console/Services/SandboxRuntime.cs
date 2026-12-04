using System.Diagnostics;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;

namespace Mechrevo.Console.Services;

public enum SandboxMode
{
    None = 0,
    PureMock = 1,
    WirelessLive = 2
}

/// <summary>
/// Controls isolated local testing modes so non-Mechrevo machines can safely preview all pages
/// (PureMock) or test real Bluetooth / USB wireless peripherals + taskbar battery widget
/// while keeping every other hardware/system path simulated (WirelessLive).
/// Activated only by CLI flags or an adjacent sandbox.mode marker file.
/// </summary>
public static class SandboxRuntime
{
    public const string MarkerFileName = "sandbox.mode";
    public const string WirelessTrayMutexName = "Local\\Mechrevo.TrayOsd.SandboxWireless.v1";
    public const string WirelessTrayExitEventName = "Local\\Mechrevo.TrayOsd.SandboxWireless.Exit.v1";

    private static bool _initialized;

    public static SandboxMode Mode { get; private set; } = SandboxMode.None;
    public static bool IsSandbox => Mode != SandboxMode.None;
    public static bool IsPureMock => Mode == SandboxMode.PureMock;
    public static bool IsWirelessLive => Mode == SandboxMode.WirelessLive;
    public static string DataDirectory { get; private set; } = "";

    public static string SingleInstanceMutexName => Mode switch
    {
        SandboxMode.PureMock => "Local\\Mechrevo.Console.SandboxPure.v1",
        SandboxMode.WirelessLive => "Local\\Mechrevo.Console.SandboxWireless.v1",
        _ => "Local\\Mechrevo.Console.SingleInstance.v1"
    };

    public static string NavigateWindowMessageName => Mode switch
    {
        SandboxMode.PureMock => "Mechrevo.Console.NavigatePage.SandboxPure",
        SandboxMode.WirelessLive => "Mechrevo.Console.NavigatePage.SandboxWireless",
        _ => "Mechrevo.Console.NavigatePage"
    };

    public static void InitializeFromProcess()
    {
        if (_initialized) return;
        _initialized = true;

        Mode = ResolveMode();
        if (!IsSandbox) return;

        DataDirectory = ResolveSandboxDataDirectory();
        Environment.SetEnvironmentVariable(ConsolePaths.DataDirEnvVar, DataDirectory);
    }

    private static SandboxMode ResolveMode()
    {
        string[] args = Environment.GetCommandLineArgs();
        foreach (string arg in args)
        {
            if (string.Equals(arg, "--sandbox-wireless", StringComparison.OrdinalIgnoreCase))
                return SandboxMode.WirelessLive;
            if (string.Equals(arg, "--sandbox-pure", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "--sandbox", StringComparison.OrdinalIgnoreCase))
                return SandboxMode.PureMock;
        }

        string markerPath = Path.Combine(AppContext.BaseDirectory, MarkerFileName);
        if (!File.Exists(markerPath))
            return SandboxMode.None;

        try
        {
            string raw = File.ReadAllText(markerPath).Trim();
            if (string.Equals(raw, "wireless-live", StringComparison.OrdinalIgnoreCase))
                return SandboxMode.WirelessLive;
            if (string.Equals(raw, "pure", StringComparison.OrdinalIgnoreCase))
                return SandboxMode.PureMock;
        }
        catch { }

        return SandboxMode.None;
    }

    private static string ResolveSandboxDataDirectory()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(baseDir);
        string root = string.Equals(leaf, "Console", StringComparison.OrdinalIgnoreCase)
            ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
            : baseDir;
        return Path.Combine(root, "sandbox-data");
    }

    public static string ResolveWirelessSandboxTrayExePath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "..", "TrayOsd", "Mechrevo.TrayOsd.exe"),
            Path.Combine(baseDir, "Mechrevo.TrayOsd.exe")
        };

        foreach (string candidate in candidates)
        {
            string full = Path.GetFullPath(candidate);
            if (File.Exists(full))
                return full;
        }
        return "";
    }

    public static bool IsWirelessSandboxTrayRunning()
    {
        if (!IsWirelessLive) return false;
        try
        {
            if (Mutex.TryOpenExisting(WirelessTrayMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch { }
        return false;
    }

    public static bool EnsureWirelessSandboxTrayRunning()
    {
        if (!IsWirelessLive) return false;
        if (IsWirelessSandboxTrayRunning()) return true;

        string exe = ResolveWirelessSandboxTrayExePath();
        if (string.IsNullOrEmpty(exe)) return false;

        try
        {
            string dataArg = string.IsNullOrWhiteSpace(DataDirectory) ? "" : $" --data-dir=\"{DataDirectory}\"";
            Process.Start(new ProcessStartInfo(exe, $"--sandbox-wireless{dataArg}")
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void StopWirelessSandboxTray()
    {
        if (!IsWirelessLive) return;

        try
        {
            if (EventWaitHandle.TryOpenExisting(WirelessTrayExitEventName, out var exitEvent))
            {
                using (exitEvent)
                    exitEvent.Set();
            }
        }
        catch { }

        string expectedExe = ResolveWirelessSandboxTrayExePath();
        if (string.IsNullOrEmpty(expectedExe)) return;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (!IsWirelessSandboxTrayRunning()) return;
            Thread.Sleep(80);
        }

        try
        {
            var procs = Process.GetProcessesByName("Mechrevo.TrayOsd");
            foreach (var proc in procs)
            {
                try
                {
                    string? path = proc.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && string.Equals(path, expectedExe, StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(800);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
    }
}

/// <summary>
/// 100% safe in-memory hardware backend for sandbox preview & wireless-live testing.
/// Never touches EC, ACPI, UEFI, NVAPI, GDI32 gamma, ICC profiles, Wi-Fi/BT radios,
/// Precision TouchPad, Windows services, registry keys, or %ProgramData%.
/// In WirelessLive mode only, persists taskbar/USB override preferences inside the isolated sandbox-data folder.
/// </summary>
public sealed class SandboxHardwareBackend
{
    private readonly object _lock = new();
    private readonly bool _persistWirelessPrefs;
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private ConsoleFullState _state;

    public SandboxHardwareBackend(SandboxMode mode)
    {
        _persistWirelessPrefs = mode == SandboxMode.WirelessLive;
        _state = CreateInitialState(mode);

        if (!_persistWirelessPrefs) return;

        var saved = ConsoleStateStore.TryReadSnapshot(ConsolePaths.StateFilePath);
        if (saved is not null)
        {
            _state = _state with
            {
                Preferences = _state.Preferences with
                {
                    Theme = saved.Preferences.Theme,
                    TaskbarBluetooth = (saved.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized(),
                    WirelessUsbOverrides = (saved.Preferences.WirelessUsbOverrides ?? new WirelessUsbOverrideSettings()).Normalized()
                }
            };
        }
        SaveWirelessSandboxStateLocked();
    }

    public ConsoleFullState GetFullState()
    {
        lock (_lock)
        {
            SyncWirelessPrefsFromSandboxDiskLocked();
            _state = _state with { Telemetry = BuildSimulatedTelemetryLocked() };
            return _state;
        }
    }

    public TelemetrySnapshot GetTelemetry()
    {
        lock (_lock)
        {
            var snap = BuildSimulatedTelemetryLocked();
            _state = _state with { Telemetry = snap };
            return snap;
        }
    }

    private static PerformanceSettings CreateSimulatedPerformancePreset(OperatingMode mode)
    {
        var simSmartApc = new SmartApcTableData(
            Pl1: 140, Pl2: 165, Pl4: 250, TccOffset: 5,
            ConfigurableTgpRange: 0, DynamicBoost: 25,
            TargetTemperature: 87, DefaultTgp: 115, DynamicBoostCpuTdp: 45);
        var (gpuBase, gpuMax, gpuCtgp, gpuDb) = PerformanceEngine.ComputeGpuPowerProfile(mode, (115, 140), simSmartApc);
        return PerformanceEngine.CreatePreset(mode) with
        {
            GpuBaseTgpWatts = gpuBase,
            GpuMaxTgpWatts = gpuMax,
            GpuConfigurableTgpWatts = gpuCtgp,
            GpuDynamicBoostWatts = gpuDb
        };
    }

    public (bool Success, string Message, ConsoleFullState State) SetOperatingMode(OperatingMode mode)
    {
        lock (_lock)
        {
            var preset = CreateSimulatedPerformancePreset(mode) with
            {
                FanBoostEnabled = _state.Performance.FanBoostEnabled
            };
            _state = _state with
            {
                Performance = preset,
                Telemetry = BuildSimulatedTelemetryLocked()
            };
            return (true, "已模拟切换运行模式", _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) SetFanBoost(bool enabled)
    {
        lock (_lock)
        {
            _state = _state with
            {
                Performance = _state.Performance with { FanBoostEnabled = enabled },
                Telemetry = BuildSimulatedTelemetryLocked()
            };
            return (true, enabled ? "已模拟开启一键强冷" : "已模拟关闭一键强冷", _state);
        }
    }

    public ConsoleFullState UpdatePerformance(PerformanceSettings perf) => UpdatePerformanceDetailed(perf).State;

    public (bool Success, string Message, ConsoleFullState State) UpdatePerformanceDetailed(PerformanceSettings perf)
    {
        lock (_lock)
        {
            _state = _state with
            {
                Performance = perf,
                Telemetry = BuildSimulatedTelemetryLocked()
            };
            return (true, "测试模式已模拟生效", _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) UpdateGeneral(GeneralSettings updated)
    {
        lock (_lock)
        {
            _state = _state with { General = updated };
            return (true, "测试模式已模拟生效", _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) PatchGeneral(GeneralSettingsPatch patch)
    {
        lock (_lock)
        {
            _state = _state with { General = patch.ApplyTo(_state.General) };
            return (true, "测试模式已模拟生效", _state);
        }
    }

    public (bool Success, string Message, ConsoleFullState State) SetMuxMode(MuxDisplayMode target)
    {
        var res = SetMuxModeDetailed(target);
        return (res.Success, res.Message, res.State ?? _state);
    }

    public MuxSwitchResponse SetMuxModeDetailed(MuxDisplayMode target)
    {
        lock (_lock)
        {
            _state = _state with
            {
                General = _state.General with
                {
                    CurrentMuxMode = target,
                    PendingMuxMode = target,
                    MuxStatus = HardwareItemStatus.Available
                }
            };
            return new MuxSwitchResponse(true, MuxFailureKind.None, "测试模式已模拟保存显卡输出模式（未写入主板 UEFI）", _state);
        }
    }

    public ConsoleFullState UpdateLighting(KeyboardLightingSettings lighting)
    {
        lock (_lock)
        {
            _state = _state with { Lighting = lighting };
            return _state;
        }
    }

    public (bool Success, string Message, ConsoleFullState State) UpdateBattery(BatterySettings battery)
    {
        lock (_lock)
        {
            _state = _state with { Battery = battery };
            return (true, "测试模式已模拟更新电池养护策略", _state);
        }
    }

    public ConsoleFullState UpdateDisplay(DisplaySettings display)
    {
        lock (_lock)
        {
            _state = _state with
            {
                Display = display with
                {
                    FactoryCalibrationActive = false,
                    AvailableIccProfiles = _state.Display.AvailableIccProfiles
                }
            };
            return _state;
        }
    }

    public (bool Success, ConsoleFullState State) ApplyIccProfile(string fileName)
    {
        lock (_lock)
        {
            _state = _state with
            {
                Display = _state.Display with
                {
                    FactoryCalibrationActive = true,
                    ColorFeatureEnabled = false,
                    ActiveIccProfile = fileName
                }
            };
            return (true, _state);
        }
    }

    public ConsoleFullState ResetDisplayColor()
    {
        lock (_lock)
        {
            _state = _state with
            {
                Display = new DisplaySettings
                {
                    ColorFeatureEnabled = true,
                    Preset = DisplayPresetMode.Standard,
                    ColorTempKelvin = 6500,
                    AvailableIccProfiles = _state.Display.AvailableIccProfiles
                }
            };
            return _state;
        }
    }

    public ConsoleFullState SetStartupMode(OperatingMode startupMode) => SetStartupMode(true, startupMode);

    public ConsoleFullState SetStartupMode(bool applyOnBoot, OperatingMode startupMode)
    {
        lock (_lock)
        {
            _state = _state with
            {
                Takeover = _state.Takeover with
                {
                    ApplyStartupModeOnBoot = applyOnBoot,
                    ConfiguredStartupMode = startupMode
                }
            };
            return _state;
        }
    }

    public ConsoleFullState UpdatePreferences(AppPreferences prefs)
    {
        lock (_lock)
        {
            var normalized = prefs with
            {
                TaskbarBluetooth = (prefs.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized(),
                WirelessUsbOverrides = (prefs.WirelessUsbOverrides ?? new WirelessUsbOverrideSettings()).Normalized()
            };
            _state = _state with { Preferences = normalized };
            SaveWirelessSandboxStateLocked();
            return _state;
        }
    }

    public (bool Success, string Message, ConsoleFullState State) PatchPreferences(AppPreferencesPatch patch)
    {
        lock (_lock)
        {
            var next = _state.Preferences;
            if (patch.Theme.HasValue) next = next with { Theme = patch.Theme.Value };
            if (patch.CloseBehavior.HasValue) next = next with { CloseBehavior = patch.CloseBehavior.Value };
            if (patch.AutoStartEnabled.HasValue) next = next with { AutoStartEnabled = patch.AutoStartEnabled.Value };
            if (patch.BatteryAutoSaveEnabled.HasValue) next = next with { BatteryAutoSaveEnabled = patch.BatteryAutoSaveEnabled.Value };
            if (patch.AutoRestoreOnCrashEnabled.HasValue) next = next with { AutoRestoreOnCrashEnabled = patch.AutoRestoreOnCrashEnabled.Value };
            if (patch.SleepAutoOffBacklightEnabled.HasValue) next = next with { SleepAutoOffBacklightEnabled = patch.SleepAutoOffBacklightEnabled.Value };
            if (patch.TaskbarBluetoothPatch is { HasAnyChange: true })
            {
                var merged = patch.TaskbarBluetoothPatch.ApplyTo(next.TaskbarBluetooth ?? new TaskbarBluetoothSettings());
                next = next with
                {
                    TaskbarBluetooth = merged,
                    TaskbarBluetoothRevision = next.TaskbarBluetoothRevision + 1
                };
            }
            if (patch.TaskbarBluetoothPatch is null && patch.TaskbarBluetooth is not null)
            {
                next = next with
                {
                    TaskbarBluetooth = patch.TaskbarBluetooth.Normalized(),
                    TaskbarBluetoothRevision = next.TaskbarBluetoothRevision + 1
                };
            }
            if (patch.WirelessUsbOverrides is not null)
                next = next with { WirelessUsbOverrides = patch.WirelessUsbOverrides.Normalized() };

            _state = _state with { Preferences = next };
            SaveWirelessSandboxStateLocked();
            return (true, "测试模式已模拟保存", _state);
        }
    }

    public ConsoleFullState UpdateAppBindings(AppBindingConfig config)
    {
        lock (_lock)
        {
            _state = _state with { AppBinding = config };
            return _state;
        }
    }

    public HardwareDiagnosticSnapshot BuildSimulatedDiagnostics() => new()
    {
        CollectedByElevatedService = true,
        CollectorIsAdmin = false,
        OsVersion = Environment.OSVersion.VersionString,
        PlatformVendor = "SandboxMock (No Hardware Access)",
        NativeAcpiIoctlReady = true,
        BiosWmiEcReady = true,
        UefiStructAvailable = true,
        UefiVariableName = NativeUefiTransport.UniwillVarName,
        UefiRawSize = NativeUefiTransport.FullStructSize,
        UefiExpectedSize = NativeUefiTransport.FullStructSize,
        UefiCapabilities = new UefiCapabilityDiagnostic
        {
            VariableName = NativeUefiTransport.UniwillVarName,
            RawSize = NativeUefiTransport.FullStructSize,
            ExpectedSize = NativeUefiTransport.FullStructSize,
            ProjectId = 1,
            OemDisplayMode = GeneralDevicesEngine.MuxCodeIntelDynamic
        },
        EcRegisters = new EcRegisterDiagnostic
        {
            ProjectId = 1,
            FanModeControl = 0x00,
            ApOemByte = 0x81
        },
        NvControlDllReady = true,
        DiscoveredIccFiles = _state.Display.AvailableIccProfiles.ToList()
    };

    private void SyncWirelessPrefsFromSandboxDiskLocked()
    {
        if (!_persistWirelessPrefs) return;
        var saved = ConsoleStateStore.TryReadSnapshot(ConsolePaths.StateFilePath);
        if (saved is null) return;

        _state = _state with
        {
            Preferences = _state.Preferences with
            {
                TaskbarBluetooth = (saved.Preferences.TaskbarBluetooth ?? _state.Preferences.TaskbarBluetooth).Normalized(),
                WirelessUsbOverrides = (saved.Preferences.WirelessUsbOverrides ?? _state.Preferences.WirelessUsbOverrides).Normalized()
            }
        };
    }

    private void SaveWirelessSandboxStateLocked()
    {
        if (!_persistWirelessPrefs) return;
        ConsoleStateStore.SaveAtomic(ConsolePaths.StateFilePath, _state, allowEmptyAppBindingsOverwrite: true);
    }

    private TelemetrySnapshot BuildSimulatedTelemetryLocked()
    {
        double t = (DateTime.UtcNow - _startedUtc).TotalSeconds;
        double waveA = Math.Sin(t * 0.55);
        double waveB = Math.Cos(t * 0.37);

        bool boost = _state.Performance.FanBoostEnabled;
        var (baseCpuTemp, baseGpuTemp, baseCpuW, baseGpuW, baseCpuLoad, baseGpuLoad, baseRpm) = _state.Performance.Mode switch
        {
            OperatingMode.Office => (44.0, 38.0, 18.0, 8.0, 14.0, 6.0, 1950),
            OperatingMode.Turbo  => (76.0, 69.0, 88.0, 118.0, 64.0, 82.0, 4250),
            OperatingMode.Custom => (68.0, 63.0, 68.0, 92.0, 52.0, 66.0, 3650),
            _                    => (55.0, 48.0, 36.0, 34.0, 28.0, 26.0, 2750)
        };

        double cpuTemp = Math.Clamp(baseCpuTemp + waveA * 3.2 - (boost ? 7.0 : 0.0), 34.0, 94.0);
        double gpuTemp = Math.Clamp(baseGpuTemp + waveB * 2.8 - (boost ? 6.0 : 0.0), 32.0, 86.0);
        int cpuRpm = boost ? 5450 + (int)(waveA * 90) : baseRpm + (int)(waveA * 140);
        int gpuRpm = boost ? 5380 + (int)(waveB * 90) : baseRpm - 80 + (int)(waveB * 130);
        int cpuDuty = Math.Clamp((int)Math.Round(cpuRpm / 56.0), 15, 100);
        int gpuDuty = Math.Clamp((int)Math.Round(gpuRpm / 56.0), 15, 100);

        return new TelemetrySnapshot
        {
            TimestampUtc = DateTime.UtcNow,
            CpuTempC = Math.Round(cpuTemp, 1),
            CpuLoadPercent = Math.Clamp(Math.Round(baseCpuLoad + waveA * 6.5, 1), 4.0, 99.0),
            CpuFreqGhz = Math.Round(_state.Performance.Mode == OperatingMode.Office ? 2.45 + waveA * 0.25 : 4.65 + waveA * 0.45, 2),
            CpuPowerWatts = Math.Round(Math.Max(8.0, baseCpuW + waveA * 5.2), 1),
            GpuTempC = Math.Round(gpuTemp, 1),
            GpuLoadPercent = Math.Clamp(Math.Round(baseGpuLoad + waveB * 7.0, 1), 1.0, 99.0),
            GpuCoreClockMhz = _state.Performance.Mode == OperatingMode.Office ? 720 : 2130 + (int)(waveB * 90),
            GpuMemClockMhz = _state.Performance.Mode == OperatingMode.Office ? 405 : 8000,
            GpuPowerWatts = Math.Round(Math.Max(4.0, baseGpuW + waveB * 6.5), 1),
            GpuVramUsedGb = Math.Round(_state.Performance.Mode == OperatingMode.Turbo ? 5.8 + waveA * 0.3 : 2.4 + waveA * 0.15, 1),
            GpuVramTotalGb = 8.0,
            CpuFanRpm = cpuRpm,
            CpuFanDutyPercent = cpuDuty,
            GpuFanRpm = gpuRpm,
            GpuFanDutyPercent = gpuDuty,
            RamUsedGb = Math.Round(13.8 + waveB * 0.4, 1),
            RamTotalGb = 32.0,
            BatteryPercent = 82,
            AcOnline = true,
            BatteryPowerWatts = 0.0,
            BatteryVoltageV = 16.42,
            BatteryTempC = 32.4,
            BatteryDesignWh = 80.0,
            BatteryFullChargeWh = 77.6,
            BatteryHealthPercent = 97.0,
            BatteryCycleCount = 24,
            PrimaryDiskModel = "Samsung PM9A1 NVMe 1TB (模拟)",
            PrimaryDiskTempC = 38,
            PrimaryDiskHealthPercent = 99,
            NetDownloadMbps = Math.Round(Math.Max(0.2, 14.5 + waveA * 6.8), 1),
            NetUploadMbps = Math.Round(Math.Max(0.1, 2.8 + waveB * 1.4), 1)
        };
    }

    private static ConsoleFullState CreateInitialState(SandboxMode mode)
    {
        string modelSuffix = mode == SandboxMode.WirelessLive ? "（无线外设实机测试）" : "（纯测试模拟）";
        return new ConsoleFullState
        {
            Capabilities = new HardwareCapabilities
            {
                DeviceModel = $"机械革命 耀世 16 Pro {modelSuffix}",
                ShortModelName = "耀世 16 Pro",
                SystemManufacturer = "MECHREVO",
                SystemModel = "YaoShi 16 Pro (Sandbox)",
                ProductName = "YaoShi 16 Pro",
                BaseBoardManufacturer = "MECHREVO",
                BaseBoardProduct = "GM6IX0X-SANDBOX",
                CpuName = "Intel(R) Core(TM) i9-14900HX",
                DGpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
                IGpuName = "Intel(R) UHD Graphics",
                PanelModel = "BOE NE160QDM-NZ6 · 2560×1600 240Hz",
                PanelHardwareId = "BOE0A86",
                DisplaySummary = "2560×1600 · 240Hz",
                BiosVersion = "N.1.18MRO07",
                EcVersion = "1.32.00",
                AdapterWatts = 280,
                IsHardwareCompatible = true,
                IsCompatibilityEvaluated = true,
                CompatibilityTier = HardwareCompatibilityTier.Verified,
                IsElevatedBackend = true,
                AcpiDriverReady = true,
                NvApiReady = true,
                UefiReady = true,
                XtuServiceReady = true
            },
            General = new GeneralSettings
            {
                WinKeyLocked = false,
                TouchpadEnabled = true,
                UsbSleepChargeEnabled = false,
                OsdEnabled = true,
                AcRecoveryEnabled = false,
                FnKeyLocked = false,
                KeyboardSleepMinutes = 5,
                WifiEnabled = true,
                BluetoothEnabled = true,
                WebcamEnabled = true,
                ScreenBrightnessPercent = 78,
                CurrentMuxMode = MuxDisplayMode.HybridDynamic
            },
            Performance = CreateSimulatedPerformancePreset(OperatingMode.Balanced),
            Lighting = new KeyboardLightingSettings
            {
                PowerOn = true,
                Effect = KeyboardEffectMode.Static,
                Red = 20,
                Green = 184,
                Blue = 166,
                AcBrightnessLevel = 4,
                DcBrightnessLevel = 2,
                ManualIntervalSeconds = 5
            },
            Battery = new BatterySettings
            {
                HealthMode = BatteryHealthMode.Balanced80,
                ChargeUpLimitPercent = 80,
                ChargeDownLimitPercent = 70
            },
            Display = new DisplaySettings
            {
                ColorFeatureEnabled = true,
                Preset = DisplayPresetMode.Standard,
                ColorTempKelvin = 6500,
                AvailableIccProfiles = new List<string>
                {
                    "MECHREVO_BOE0A86_sRGB.icm",
                    "MECHREVO_BOE0A86_DCI-P3.icm",
                    "sRGB Color Space Profile.icm"
                }
            },
            Takeover = new TakeoverStatus
            {
                NewServiceInstalled = true,
                NewServiceRunning = true,
                ConfiguredStartupMode = OperatingMode.Balanced
            },
            AppBinding = new AppBindingConfig
            {
                GlobalEnabled = true,
                NotifyOnSwitch = true,
                Rules = new List<AppProfileBindingRule>
                {
                    new()
                    {
                        Id = "demo-cp77",
                        AppName = "Cyberpunk 2077",
                        ProcessName = "Cyberpunk2077.exe",
                        ExecutablePath = @"C:\Games\Steam\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe",
                        SourcePlatform = "Steam",
                        TargetMode = OperatingMode.Turbo,
                        EnableFanBoost = true,
                        Enabled = true
                    },
                    new()
                    {
                        Id = "demo-bmw",
                        AppName = "黑神话：悟空",
                        ProcessName = "b1-Win64-Shipping.exe",
                        ExecutablePath = @"C:\Games\Steam\BlackMythWukong\b1\Binaries\Win64\b1-Win64-Shipping.exe",
                        SourcePlatform = "Steam",
                        TargetMode = OperatingMode.Turbo,
                        EnableFanBoost = false,
                        Enabled = true
                    },
                    new()
                    {
                        Id = "demo-blender",
                        AppName = "Blender",
                        ProcessName = "blender.exe",
                        ExecutablePath = @"C:\Program Files\Blender Foundation\Blender 4.2\blender.exe",
                        TargetMode = OperatingMode.Custom,
                        EnableFanBoost = false,
                        Enabled = true
                    }
                }
            },
            Preferences = new AppPreferences
            {
                Theme = ThemePreference.System,
                CloseBehavior = CloseWindowBehavior.AskEveryTime,
                AutoStartEnabled = false,
                BatteryAutoSaveEnabled = true,
                AutoRestoreOnCrashEnabled = true,
                SleepAutoOffBacklightEnabled = true,
                TaskbarBluetooth = new TaskbarBluetoothSettings { Enabled = true }
            }
        };
    }
}

/// <summary>
/// Rich simulated wireless peripheral dataset used strictly in PureMock mode so every
/// card, multi-cell earbud strip, USB receiver modal, and filter state can be explored safely.
/// </summary>
public static class SandboxBluetoothProvider
{
    private static bool _mockBluetoothEnabled = true;

    public static bool IsMockBluetoothEnabled => _mockBluetoothEnabled;

    public static void SetMockBluetoothEnabled(bool enabled) => _mockBluetoothEnabled = enabled;

    public static BluetoothSnapshot BuildSnapshot(WirelessUsbOverrideSettings? rawOverrides)
    {
        var overrides = (rawOverrides ?? new WirelessUsbOverrideSettings()).Normalized();
        var incSet = new HashSet<string>(overrides.IncludedHardwareKeys, StringComparer.OrdinalIgnoreCase);
        var ignSet = new HashSet<string>(overrides.IgnoredHardwareKeys, StringComparer.OrdinalIgnoreCase);
        bool btOn = _mockBluetoothEnabled;

        var candidates = new List<ExternalUsbDeviceCandidate>
        {
            new()
            {
                HardwareKey = "VID_046D&PID_C547",
                VendorId = 0x046D,
                ProductId = 0xC547,
                Name = "PRO X SUPERLIGHT 2 Receiver",
                Manufacturer = "Logitech",
                Category = BluetoothDeviceCategory.Mouse,
                CategoryLabel = "无线鼠标",
                AutoDetectedAsWireless = true,
                IsManuallyIncluded = incSet.Contains("VID_046D&PID_C547"),
                IsManuallyIgnored = ignSet.Contains("VID_046D&PID_C547"),
                DiagnosticSummary = "VID=046D PID=C547 UP=FF00 HID++2.0 (Mock)"
            },
            new()
            {
                HardwareKey = "VID_3554&PID_F58E",
                VendorId = 0x3554,
                ProductId = 0xF58E,
                Name = "星闪三模机械键盘接收器",
                Manufacturer = "NearLink Peripheral",
                Category = BluetoothDeviceCategory.Keyboard,
                CategoryLabel = "无线键盘",
                AutoDetectedAsWireless = true,
                IsManuallyIncluded = incSet.Contains("VID_3554&PID_F58E"),
                IsManuallyIgnored = ignSet.Contains("VID_3554&PID_F58E"),
                DiagnosticSummary = "VID=3554 PID=F58E UP=FF01 NearLink L1 (Mock)"
            },
            new()
            {
                HardwareKey = "VID_1A2C&PID_4C5E",
                VendorId = 0x1A2C,
                ProductId = 0x4C5E,
                Name = "有线机械键盘 (示例候选)",
                Manufacturer = "Generic USB",
                Category = BluetoothDeviceCategory.Keyboard,
                CategoryLabel = "无线键盘",
                AutoDetectedAsWireless = false,
                IsManuallyIncluded = incSet.Contains("VID_1A2C&PID_4C5E"),
                IsManuallyIgnored = ignSet.Contains("VID_1A2C&PID_4C5E"),
                DiagnosticSummary = "VID=1A2C PID=4C5E UP=0001 Wired HID (Mock)"
            }
        };

        var devices = new List<BluetoothDeviceSnapshot>
        {
            new()
            {
                Id = "mock-bt-xm5",
                Name = "WH-1000XM5",
                Category = BluetoothDeviceCategory.Headphones,
                CategoryLabel = "头戴式耳机",
                Manufacturer = "Sony",
                ModelName = "WH-1000XM5",
                FirmwareVersion = "2.3.1",
                MacAddress = "AC:80:0A:4F:19:B2",
                Transport = BluetoothTransportKind.Classic,
                TransportLabel = "经典蓝牙",
                IsConnected = btOn,
                ConnectionState = btOn ? WirelessConnectionState.Connected : WirelessConnectionState.Offline,
                BatteryPercent = btOn ? 68 : null,
                LastKnownBatteryPercent = 68,
                IsCharging = btOn,
                SignalLabel = btOn ? "信号极佳" : "",
                LastConnectedLocal = DateTime.Now.AddMinutes(-2),
                FriendlyCapabilities = new List<string> { "HFP 电量", "LDAC 音频", "充电状态" }
            },
            new()
            {
                Id = "mock-bt-airpods",
                Name = "AirPods Pro 2",
                Category = BluetoothDeviceCategory.Earbuds,
                CategoryLabel = "真无线耳机",
                Manufacturer = "Apple",
                ModelName = "AirPods Pro (2nd Gen)",
                FirmwareVersion = "7B21",
                MacAddress = "D4:90:9C:82:E1:0A",
                Transport = BluetoothTransportKind.DualMode,
                TransportLabel = "双模蓝牙",
                IsConnected = btOn,
                ConnectionState = btOn ? WirelessConnectionState.Connected : WirelessConnectionState.Offline,
                BatteryPercent = btOn ? 86 : null,
                LastKnownBatteryPercent = 86,
                SignalLabel = btOn ? "信号良好" : "",
                LastConnectedLocal = DateTime.Now.AddMinutes(-1),
                FriendlyCapabilities = new List<string> { "三电量分仓", "空间音频", "低功耗 GATT" },
                BatteryCells = btOn
                    ? new List<BluetoothBatteryCell>
                    {
                        new("左耳", 90, false),
                        new("右耳", 86, false),
                        new("充电盒", 65, false)
                    }
                    : new List<BluetoothBatteryCell>()
            },
            new()
            {
                Id = "mock-bt-xbox",
                Name = "Xbox Wireless Controller",
                Category = BluetoothDeviceCategory.Gamepad,
                CategoryLabel = "游戏手柄",
                Manufacturer = "Microsoft",
                ModelName = "Model 1914",
                FirmwareVersion = "5.21.3241",
                MacAddress = "98:7A:14:6E:33:C9",
                Transport = BluetoothTransportKind.Ble,
                TransportLabel = "低功耗蓝牙",
                IsConnected = btOn,
                ConnectionState = btOn ? WirelessConnectionState.Connected : WirelessConnectionState.Offline,
                BatteryPercent = btOn ? 16 : null,
                LastKnownBatteryPercent = 16,
                SignalLabel = btOn ? "信号良好" : "",
                LastConnectedLocal = DateTime.Now.AddMinutes(-5),
                FriendlyCapabilities = new List<string> { "BLE GATT", "低电量提醒" }
            },
            new()
            {
                Id = "mock-bt-mx3s",
                Name = "MX Master 3S",
                Category = BluetoothDeviceCategory.Mouse,
                CategoryLabel = "无线鼠标",
                Manufacturer = "Logitech",
                ModelName = "MX Master 3S",
                FirmwareVersion = "22.1.6",
                MacAddress = "E8:6F:38:11:9A:50",
                Transport = BluetoothTransportKind.Ble,
                TransportLabel = "低功耗蓝牙",
                IsConnected = false,
                ConnectionState = WirelessConnectionState.Offline,
                BatteryPercent = null,
                LastKnownBatteryPercent = 54,
                LastConnectedLocal = DateTime.Now.AddHours(-3),
                FriendlyCapabilities = new List<string> { "BLE GATT", "多设备切换" }
            }
        };

        int usbCount = 0;

        if (!ignSet.Contains("VID_046D&PID_C547"))
        {
            usbCount++;
            devices.Add(new BluetoothDeviceSnapshot
            {
                Id = "mock-usb-gpx2",
                Name = "PRO X SUPERLIGHT 2",
                Category = BluetoothDeviceCategory.Mouse,
                CategoryLabel = "无线鼠标",
                Manufacturer = "Logitech",
                ModelName = "LIGHTSPEED 2.4G",
                FirmwareVersion = "32.2.19",
                Transport = BluetoothTransportKind.UsbWireless24G,
                TransportLabel = "2.4G 无线接收器",
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 82,
                LastKnownBatteryPercent = 82,
                BatteryVoltageMv = 3960,
                UsbHardwareKey = "VID_046D&PID_C547",
                ReceiverName = "LIGHTSPEED Receiver",
                ReceiverSlotIndex = 1,
                ProtocolFamily = "Logitech HID++ 2.0",
                SignalLabel = "2000Hz 轮询",
                DiagnosticDescriptor = "VID=046D PID=C547 UP=FF00 HID++2.0 (Mock)",
                FriendlyCapabilities = new List<string> { "L2 电量协议", "2.4G 接收器", "电池电压" }
            });
        }

        if (!ignSet.Contains("VID_3554&PID_F58E"))
        {
            usbCount++;
            devices.Add(new BluetoothDeviceSnapshot
            {
                Id = "mock-usb-nearlink",
                Name = "星闪三模机械键盘",
                Category = BluetoothDeviceCategory.Keyboard,
                CategoryLabel = "无线键盘",
                Manufacturer = "NearLink Peripheral",
                ModelName = "NearLink 8K Keyboard",
                Transport = BluetoothTransportKind.UsbWirelessNearLink,
                TransportLabel = "星闪无线接收器",
                IsConnected = false,
                ConnectionState = WirelessConnectionState.ReceiverPresent,
                UsbHardwareKey = "VID_3554&PID_F58E",
                ReceiverName = "NearLink Dongle",
                ProtocolFamily = "L1 通用 USB 枚举",
                DiagnosticDescriptor = "VID=3554 PID=F58E UP=FF01 NearLink L1 (Mock)",
                FriendlyCapabilities = new List<string> { "星闪接收器", "L1 在位识别" }
            });
        }

        if (incSet.Contains("VID_1A2C&PID_4C5E"))
        {
            usbCount++;
            devices.Add(new BluetoothDeviceSnapshot
            {
                Id = "mock-usb-manual",
                Name = "有线机械键盘 (手动纳管)",
                Category = BluetoothDeviceCategory.Keyboard,
                CategoryLabel = "无线键盘",
                Manufacturer = "Generic USB",
                ModelName = "Manual USB Override",
                Transport = BluetoothTransportKind.UsbWirelessReceiver,
                TransportLabel = "USB 无线接收器",
                IsConnected = false,
                ConnectionState = WirelessConnectionState.ReceiverPresent,
                UsbHardwareKey = "VID_1A2C&PID_4C5E",
                ReceiverName = "手动标记接收器",
                ProtocolFamily = "L1 手动纳管",
                DiagnosticDescriptor = "VID=1A2C PID=4C5E UP=0001 Wired HID (Mock)",
                FriendlyCapabilities = new List<string> { "手动纳管" }
            });
        }

        return new BluetoothSnapshot
        {
            HasBluetoothAdapter = true,
            IsBluetoothEnabled = btOn,
            AdapterName = "Intel(R) Wireless Bluetooth(R) (模拟)",
            UsbReceiverCount = usbCount,
            UpdatedAtLocal = DateTime.Now,
            Devices = BluetoothDeviceService.SortUnifiedDevices(devices),
            ExternalUsbCandidates = candidates
        };
    }
}

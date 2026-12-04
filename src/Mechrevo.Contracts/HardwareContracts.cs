using System.Text.Json.Serialization;

namespace Mechrevo.Contracts;

public enum OperatingMode
{
    Office = 0,
    Balanced = 1,
    Turbo = 2,
    Custom = 3
}

public enum MuxDisplayMode
{
    Unknown = 0,
    HybridDynamic = 4,     // Intel_Dynamic (0x04) / AMD Hybrid (0x00)
    DiscreteOnly = 2,      // Intel dGPU-only (0x02) / AMD dGPU-only (0x01)
    IntegratedOnly = 3     // AMD Pure iGPU (0x02)
}

public enum BatteryHealthMode
{
    Performance100 = 0,
    Balanced80 = 1,
    Healthy60 = 2,
    Custom = 3
}

public enum KeyboardEffectMode
{
    Static = 1,
    Breathing = 2,
    Rainbow = 5,
    ManualCycle = 64
}

public enum DisplayPresetMode
{
    Standard = 0,
    Vibrant = 1,
    Internet = 2,
    Video = 3,
    LowBlue = 4,
    Cinema = 5,
    Photo = 6,
    Custom = 7
}

public enum ThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum CloseWindowBehavior
{
    AskEveryTime = 0,
    MinimizeToTray = 1,
    ExitCompletely = 2
}

public enum HardwareCompatibilityTier
{
    Verified = 0,
    ExperimentalCandidate = 1,
    ExperimentalUnlocked = 2,
    Blocked = 3
}

public enum HardwareItemStatus
{
    Available = 0,
    UnavailableRetryable = 1,
    Unsupported = 2,
    ViewOnly = 3
}

public enum MuxFailureKind
{
    None = 0,
    NeedsPrivilege = 1,
    FirmwareUnsupported = 2,
    ObservedHybridRequired = 3,
    WriteRejected = 4
}

public enum MuxSwitchCapability
{
    Available = 0,
    ServiceConnecting = 1,
    NeedsPrivilege = 2,
    ChannelNotIntegrated = 3,
    Unsupported = 4
}

public enum OemHandoffReadiness
{
    NotRequired = 0,
    ListenerDetectedUnverified = 1,
    ServiceRunningNoListener = 2,
    Failed = 3,
    TimedOutUncertain = 4
}

public sealed record CompleteExitRequest(
    bool AutoStartEnabled,
    bool ForceExit = false,
    string OperationToken = "");

public sealed record CompleteExitHandoffResponse(
    bool Success,
    OemHandoffReadiness Readiness,
    bool ServiceStopping,
    bool RollbackVerifiedClean,
    bool ReadOnlyLocked,
    string Message,
    string OperationToken = "");

public sealed record HardwareCapabilities
{
    public string DeviceModel { get; init; } = "";
    public string ShortModelName { get; init; } = "";
    public string SystemManufacturer { get; init; } = "";
    public string SystemModel { get; init; } = "";
    public string ProductName { get; init; } = "";
    public string BaseBoardManufacturer { get; init; } = "";
    public string BaseBoardProduct { get; init; } = "";
    public string CpuName { get; init; } = "";
    public string DGpuName { get; init; } = "";
    public string IGpuName { get; init; } = "";
    public string PanelModel { get; init; } = "";
    public string PanelHardwareId { get; init; } = "";
    public string DisplaySummary { get; init; } = "";
    public string BiosVersion { get; init; } = "";
    public string EcVersion { get; init; } = "";
    public int ProjectId { get; init; }
    public int AdapterWatts { get; init; }
    public bool IsHardwareCompatible { get; init; } = true;
    public bool IsCompatibilityEvaluated { get; init; }
    public HardwareCompatibilityTier CompatibilityTier { get; init; } = HardwareCompatibilityTier.Verified;
    public string CompatibilityFingerprint { get; init; } = "";
    public bool OemEnvironmentDetected { get; init; }
    public string CompatibilityNotice { get; init; } = "";
    public bool SupportsRamFan1p5 { get; init; } = true;
    public bool SupportsTurboMode { get; init; } = true;
    public bool SupportsOcSettings { get; init; } = true;
    public bool SupportsMuxSwitch { get; init; } = true;
    public bool SupportsAcRecovery { get; init; } = true;
    public bool SupportsSingleZoneRgb { get; init; } = true;
    public bool SupportsColorCalibration { get; init; } = true;
    public bool SupportsWhisperMode { get; init; } = true;
    public bool IsElevatedBackend { get; init; }
    public bool AcpiDriverReady { get; init; }
    public bool NvApiReady { get; init; }
    public bool UefiReady { get; init; }
    public bool XtuServiceReady { get; init; }
    public bool IsAmdPlatform { get; init; }
    public bool SupportsCpuVoltageOffset { get; init; } = true;
    public string ActiveDisplayTopology { get; init; } = "";
}

public sealed record FanCurvePoint(int Index, byte UpTempC, byte DownTempC, byte DutyPercent);

public sealed record FanCurveTable
{
    public bool IndependentControl { get; init; }
    public int SmoothSwitchMs { get; init; } = 300;
    public bool SafetyFloorEnabled { get; init; } = true;
    public List<FanCurvePoint> CpuPoints { get; init; } = new();
    public List<FanCurvePoint> GpuPoints { get; init; } = new();
}

public sealed record PerformanceSettings
{
    public HardwareItemStatus ReadStatus { get; init; } = HardwareItemStatus.Available;
    public OperatingMode Mode { get; init; } = OperatingMode.Balanced;
    public int CustomProfileIndex { get; init; } = 1;
    public bool FanBoostEnabled { get; init; }
    public int CpuPl1Watts { get; init; } = 75;
    public int CpuPl2Watts { get; init; } = 75;
    public int CpuPl4Watts { get; init; } = 200;
    public int OfficeDefaultPl1Watts { get; init; } = 35;
    public int BalancedDefaultPl1Watts { get; init; } = 75;
    public int TurboDefaultPl1Watts { get; init; } = 120;
    public int CpuPl1MaxWatts { get; init; } = 150;
    public int CpuPl2MaxWatts { get; init; } = 175;
    public int CpuTccOffsetC { get; init; } = 5;
    public int CpuVoltageOffsetMv { get; init; } = 0;
    public int GpuCoreClockOffsetMhz { get; init; } = 0;
    public int GpuMemClockOffsetMhz { get; init; } = 0;
    public int GpuConfigurableTgpWatts { get; init; } = 0;
    public int GpuBaseTgpWatts { get; init; } = 0;
    public int GpuMaxTgpWatts { get; init; } = 0;
    public int GpuDynamicBoostWatts { get; init; } = 0;
    public int GpuTempLimitC { get; init; } = 85;
    public bool WhisperModeEnabled { get; init; }
    public int WhisperTargetFps { get; init; } = 60;
    public FanCurveTable FanCurve { get; init; } = new();
    public List<AppProfileBindingRule> AppBindings { get; init; } = new();
}

public sealed record AppProfileBindingRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string AppName { get; init; } = "";
    public string ProcessName { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string SourcePlatform { get; init; } = "";
    public OperatingMode TargetMode { get; init; } = OperatingMode.Turbo;
    public bool EnableFanBoost { get; init; }
    public bool Enabled { get; init; } = true;
}

public sealed record AppBindingConfig
{
    public bool GlobalEnabled { get; init; } = true;
    public bool NotifyOnSwitch { get; init; } = true;
    public List<AppProfileBindingRule> Rules { get; init; } = new();
}

public sealed record AppPreferences
{
    public ThemePreference Theme { get; init; } = ThemePreference.System;
    public CloseWindowBehavior CloseBehavior { get; init; } = CloseWindowBehavior.AskEveryTime;
    public bool AutoStartEnabled { get; init; }
    public bool BatteryAutoSaveEnabled { get; init; } = true;
    public bool AutoRestoreOnCrashEnabled { get; init; } = true;
    public bool SleepAutoOffBacklightEnabled { get; init; } = true;
    public string ExperimentalCompatibilityFingerprint { get; init; } = "";
    public long ExperimentalConsentRevision { get; init; }
    public byte ObservedHybridMuxCode { get; init; }
    public string ObservedHybridMuxFingerprint { get; init; } = "";
    public TaskbarBluetoothSettings TaskbarBluetooth { get; init; } = new();
    public long TaskbarBluetoothRevision { get; init; }
    public WirelessUsbOverrideSettings WirelessUsbOverrides { get; init; } = new();
}

public sealed record AppPreferencesPatch
{
    public ThemePreference? Theme { get; init; }
    public CloseWindowBehavior? CloseBehavior { get; init; }
    public bool? AutoStartEnabled { get; init; }
    public bool? BatteryAutoSaveEnabled { get; init; }
    public bool? AutoRestoreOnCrashEnabled { get; init; }
    public bool? SleepAutoOffBacklightEnabled { get; init; }
    public TaskbarBluetoothSettings? TaskbarBluetooth { get; init; }
    public TaskbarBluetoothSettingsPatch? TaskbarBluetoothPatch { get; init; }
    public long? ExpectedTaskbarBluetoothRevision { get; init; }
    public WirelessUsbOverrideSettings? WirelessUsbOverrides { get; init; }
}

public sealed record GeneralSettings
{
    public bool WinKeyLocked { get; init; }
    public bool TouchpadEnabled { get; init; } = true;
    public bool UsbSleepChargeEnabled { get; init; }
    public bool OsdEnabled { get; init; } = true;
    public bool AcRecoveryEnabled { get; init; }
    public bool FnKeyLocked { get; init; }
    public int KeyboardSleepMinutes { get; init; } = 0; // 0 = never
    public bool AudioMuted { get; init; }
    public bool MicMuted { get; init; }
    public bool AirplaneModeEnabled { get; init; }
    public bool WifiEnabled { get; init; } = true;
    public bool BluetoothEnabled { get; init; } = true;
    public bool WebcamEnabled { get; init; } = true;
    public int ScreenBrightnessPercent { get; init; } = 80;
    public bool DGpuHighPerfPowerMgmt { get; init; }
    public MuxDisplayMode CurrentMuxMode { get; init; } = MuxDisplayMode.Unknown;
    public MuxDisplayMode? PendingMuxMode { get; init; }
    public HardwareItemStatus MuxStatus { get; init; } = HardwareItemStatus.Available;
    public MuxSwitchCapability MuxSwitchCapability { get; init; } = MuxSwitchCapability.Available;
    public string MuxStatusReason { get; init; } = "";
    public HardwareItemStatus EcFlagsStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus WinKeyStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus TouchpadStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus UsbSleepChargeStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus FnKeyStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus AcRecoveryStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus WebcamStatus { get; init; } = HardwareItemStatus.Available;
    public HardwareItemStatus BrightnessStatus { get; init; } = HardwareItemStatus.Available;
}

public sealed record GeneralSettingsPatch
{
    public bool? WinKeyLocked { get; init; }
    public bool? TouchpadEnabled { get; init; }
    public bool? UsbSleepChargeEnabled { get; init; }
    public bool? OsdEnabled { get; init; }
    public bool? AcRecoveryEnabled { get; init; }
    public bool? FnKeyLocked { get; init; }
    public int? KeyboardSleepMinutes { get; init; }
    public bool? WifiEnabled { get; init; }
    public bool? BluetoothEnabled { get; init; }
    public bool? WebcamEnabled { get; init; }
    public int? ScreenBrightnessPercent { get; init; }

    public bool HasAnyChange =>
        WinKeyLocked.HasValue ||
        TouchpadEnabled.HasValue ||
        UsbSleepChargeEnabled.HasValue ||
        OsdEnabled.HasValue ||
        AcRecoveryEnabled.HasValue ||
        FnKeyLocked.HasValue ||
        KeyboardSleepMinutes.HasValue ||
        WifiEnabled.HasValue ||
        BluetoothEnabled.HasValue ||
        WebcamEnabled.HasValue ||
        ScreenBrightnessPercent.HasValue;

    public static GeneralSettingsPatch FromFull(GeneralSettings full) => new()
    {
        WinKeyLocked = full.WinKeyLocked,
        TouchpadEnabled = full.TouchpadEnabled,
        UsbSleepChargeEnabled = full.UsbSleepChargeEnabled,
        OsdEnabled = full.OsdEnabled,
        AcRecoveryEnabled = full.AcRecoveryEnabled,
        FnKeyLocked = full.FnKeyLocked,
        KeyboardSleepMinutes = full.KeyboardSleepMinutes,
        WifiEnabled = full.WifiEnabled,
        BluetoothEnabled = full.BluetoothEnabled,
        WebcamEnabled = full.WebcamEnabled,
        ScreenBrightnessPercent = full.ScreenBrightnessPercent
    };

    public static GeneralSettingsPatch Diff(GeneralSettings baseline, GeneralSettings updated) => new()
    {
        WinKeyLocked = updated.WinKeyLocked != baseline.WinKeyLocked ? updated.WinKeyLocked : null,
        TouchpadEnabled = updated.TouchpadEnabled != baseline.TouchpadEnabled ? updated.TouchpadEnabled : null,
        UsbSleepChargeEnabled = updated.UsbSleepChargeEnabled != baseline.UsbSleepChargeEnabled ? updated.UsbSleepChargeEnabled : null,
        OsdEnabled = updated.OsdEnabled != baseline.OsdEnabled ? updated.OsdEnabled : null,
        AcRecoveryEnabled = updated.AcRecoveryEnabled != baseline.AcRecoveryEnabled ? updated.AcRecoveryEnabled : null,
        FnKeyLocked = updated.FnKeyLocked != baseline.FnKeyLocked ? updated.FnKeyLocked : null,
        KeyboardSleepMinutes = updated.KeyboardSleepMinutes != baseline.KeyboardSleepMinutes ? updated.KeyboardSleepMinutes : null,
        WifiEnabled = updated.WifiEnabled != baseline.WifiEnabled ? updated.WifiEnabled : null,
        BluetoothEnabled = updated.BluetoothEnabled != baseline.BluetoothEnabled ? updated.BluetoothEnabled : null,
        WebcamEnabled = updated.WebcamEnabled != baseline.WebcamEnabled ? updated.WebcamEnabled : null,
        ScreenBrightnessPercent = updated.ScreenBrightnessPercent != baseline.ScreenBrightnessPercent ? updated.ScreenBrightnessPercent : null
    };

    public GeneralSettings ApplyTo(GeneralSettings current) => current with
    {
        WinKeyLocked = WinKeyLocked ?? current.WinKeyLocked,
        TouchpadEnabled = TouchpadEnabled ?? current.TouchpadEnabled,
        UsbSleepChargeEnabled = UsbSleepChargeEnabled ?? current.UsbSleepChargeEnabled,
        OsdEnabled = OsdEnabled ?? current.OsdEnabled,
        AcRecoveryEnabled = AcRecoveryEnabled ?? current.AcRecoveryEnabled,
        FnKeyLocked = FnKeyLocked ?? current.FnKeyLocked,
        KeyboardSleepMinutes = KeyboardSleepMinutes ?? current.KeyboardSleepMinutes,
        WifiEnabled = WifiEnabled ?? current.WifiEnabled,
        BluetoothEnabled = BluetoothEnabled ?? current.BluetoothEnabled,
        WebcamEnabled = WebcamEnabled ?? current.WebcamEnabled,
        ScreenBrightnessPercent = ScreenBrightnessPercent ?? current.ScreenBrightnessPercent
    };
}

public sealed record KeyboardLightingSettings
{
    public HardwareItemStatus ReadStatus { get; init; } = HardwareItemStatus.Available;
    public bool PowerOn { get; init; } = true;
    public KeyboardEffectMode Effect { get; init; } = KeyboardEffectMode.Static;
    public byte Red { get; init; } = 50;
    public byte Green { get; init; } = 219;
    public byte Blue { get; init; } = 190;
    public int AcBrightnessLevel { get; init; } = 4; // 0..4
    public int DcBrightnessLevel { get; init; } = 2; // 0..4
    public int BreathingColorIndex { get; init; } = 1; // 1..4
    public int ManualIntervalSeconds { get; init; } = 5;
    public List<string> ManualHexColors { get; init; } = new() { "#32DBBE", "#38BDF8", "#A78BFA", "#F97316", "#10B981", "#F43F5E" };
}

public sealed record BatterySettings
{
    public HardwareItemStatus ReadStatus { get; init; } = HardwareItemStatus.Available;
    public BatteryHealthMode HealthMode { get; init; } = BatteryHealthMode.Balanced80;
    public int ChargeUpLimitPercent { get; init; } = 80;
    public int ChargeDownLimitPercent { get; init; } = 70;
}

public sealed record DisplaySettings
{
    public bool ColorFeatureEnabled { get; init; } = true;
    public DisplayPresetMode Preset { get; init; } = DisplayPresetMode.Standard;
    public int ColorTempKelvin { get; init; } = 6500;
    public double RedGain { get; init; } = 128;
    public double GreenGain { get; init; } = 128;
    public double BlueGain { get; init; } = 128;
    public int Brightness { get; init; } = 50;
    public double Contrast { get; init; } = 1.0;
    public double Gamma { get; init; } = 1.0;
    public double Vibrance { get; init; } = 1.0;
    public bool FactoryCalibrationActive { get; init; }
    public string ActiveIccProfile { get; init; } = "";
    public List<string> AvailableIccProfiles { get; init; } = new();
}

public sealed record SafetyGuardrailStatus
{
    public bool OnBatteryPower { get; init; }
    public bool BatteryOcLockActive { get; init; }
    public bool BsodRollbackTriggered { get; init; }
    public DateTime? LastBsodEventUtc { get; init; }
    public bool FanSafetyFloorActive { get; init; } = true;
    public bool ThermalProtectionAlert { get; init; }
    public string LastGuardrailNotice { get; init; } = "";
}

public sealed record TelemetrySnapshot
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public double CpuTempC { get; init; }
    public double CpuLoadPercent { get; init; }
    public double CpuFreqGhz { get; init; }
    public double CpuPowerWatts { get; init; }

    public double GpuTempC { get; init; }
    public double GpuLoadPercent { get; init; }
    public int GpuCoreClockMhz { get; init; }
    public int GpuMemClockMhz { get; init; }
    public double GpuPowerWatts { get; init; }
    public double GpuVramUsedGb { get; init; }
    public double GpuVramTotalGb { get; init; } = 8.0;
    public int GpuPState { get; init; }

    public int CpuFanRpm { get; init; }
    public int CpuFanDutyPercent { get; init; }
    public int GpuFanRpm { get; init; }
    public int GpuFanDutyPercent { get; init; }
    public bool FanErrorAlert { get; init; }

    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; } = 32.0;

    public int BatteryPercent { get; init; }
    public bool AcOnline { get; init; } = true;
    public double BatteryPowerWatts { get; init; }
    public double BatteryVoltageV { get; init; }
    public double BatteryTempC { get; init; }
    public double BatteryDesignWh { get; init; }
    public double BatteryFullChargeWh { get; init; }
    public double BatteryHealthPercent { get; init; }
    public int BatteryCycleCount { get; init; }
    public bool BatteryAbnormal { get; init; }

    public string PrimaryDiskModel { get; init; } = "";
    public int PrimaryDiskTempC { get; init; }
    public int PrimaryDiskHealthPercent { get; init; } = 100;

    public double NetDownloadMbps { get; init; }
    public double NetUploadMbps { get; init; }
}

public sealed record TakeoverStatus
{
    public bool OriginalGcuBridgeInstalled { get; init; }
    public bool OriginalGcuBridgeRunning { get; init; }
    public bool NewServiceInstalled { get; init; }
    public bool NewServiceRunning { get; init; }
    public bool LegacyStartupBalancedTaskExists { get; init; }
    public bool ApplyStartupModeOnBoot { get; init; }
    public OperatingMode ConfiguredStartupMode { get; init; } = OperatingMode.Balanced;
    public bool AutoHandoffOccurredOnStartup { get; init; }
    public string LastAutoHandoffSummary { get; init; } = "";
}

public sealed record StartupModeConfig(bool ApplyOnBoot, OperatingMode Mode);

public sealed record MuxSwitchResponse(bool Success, MuxFailureKind FailureKind, string Message, ConsoleFullState? State = null);

public sealed record ConsoleFullState
{
    public HardwareCapabilities Capabilities { get; init; } = new();
    public GeneralSettings General { get; init; } = new();
    public PerformanceSettings Performance { get; init; } = new();
    public KeyboardLightingSettings Lighting { get; init; } = new();
    public BatterySettings Battery { get; init; } = new();
    public DisplaySettings Display { get; init; } = new();
    public SafetyGuardrailStatus Safety { get; init; } = new();
    public TelemetrySnapshot Telemetry { get; init; } = new();
    public TakeoverStatus Takeover { get; init; } = new();
    public AppBindingConfig AppBinding { get; init; } = new();
    public AppPreferences Preferences { get; init; } = new();
}

public sealed record HardwareOsdEvent
{
    public int ScanCode { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string IconGlyph { get; init; } = "\uE945";
    public string AccentHex { get; init; } = "#2DD4BF";
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

public sealed record IpcRequest
{
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N");
    public string Command { get; init; } = "";
    public string? PayloadJson { get; init; }
}

public sealed record IpcResponse
{
    public string RequestId { get; init; } = "";
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string? PayloadJson { get; init; }
}

public sealed record OemStartupDiagnosticRecord(string Kind, string Name, string State);

public sealed record UefiCapabilityDiagnostic
{
    public string VariableName { get; init; } = "";
    public int RawSize { get; init; }
    public int ExpectedSize { get; init; }
    public uint OemBoardSsid { get; init; }
    public ushort SupportByte { get; init; }
    public byte ProjectId { get; init; }
    public byte KeyboardType { get; init; }
    public byte CustomerList { get; init; }
    public byte RgbLightbarMode { get; init; }
    public byte ColorCalibrationSupport { get; init; }
    public byte PowerMode { get; init; }
    public byte BatteryLimitation { get; init; }
    public byte ChargeMaximumLimit { get; init; }
    public byte ChargeMinimumLimit { get; init; }
    public byte AcRecoverySupport { get; init; }
    public byte AcRecoveryStatus { get; init; }
    public byte OemDisplayMode { get; init; } = 0xFF;
    public bool? OemDisplayModePresent { get; init; }
    public byte FnKeyStatus { get; init; }
    public byte PowerPhase { get; init; }
    public byte ICpuCoreVoltageOffsetSupport { get; init; }
    public byte ICpuCoreVoltageOffsetRangeType { get; init; }
    public ushort ICpuCoreVoltageOffsetMax { get; init; }
    public ushort ICpuCoreVoltageOffsetMin { get; init; }
    public byte ACpuOverClockSupport { get; init; }
    public byte ApVersionCheck { get; init; }
    public byte MemoryOverClockSupport { get; init; }
    public byte CpuPerfOcMenuSupport { get; init; }
    public byte CpuPerfOcMenuSwitch { get; init; }
    public bool? HasValidStructure { get; init; }
    public string ValidationNote { get; init; } = "";
}

public sealed record EcRegisterDiagnostic
{
    public byte? SystemId { get; init; }
    public byte? AdapterWattInfo { get; init; }
    public byte? ProjectId { get; init; }
    public byte? BiosProjectId { get; init; }
    public byte? SupportByte1 { get; init; }
    public byte? SupportByte2 { get; init; }
    public byte? SupportByte5 { get; init; }
    public byte? SupportByte6 { get; init; }
    public byte? BiosOemByte { get; init; }
    public byte? BiosOemByte2 { get; init; }
    public byte? BiosOemByte8 { get; init; }
    public byte? ApBiosControl { get; init; }
    public byte? AcRecoveryEc { get; init; }
    public byte? ApOemByte10CustomLight { get; init; }
    public byte? ApOemByteB { get; init; }
    public byte? FanModeControl { get; init; }
    public byte? CpuVrmCurrentLimit { get; init; }
    public byte? CpuVrmMaxCurrentLimit { get; init; }
    public byte? ApOemByte { get; init; }
    public byte? ApOemByte3 { get; init; }
    public byte? ApOemByte4 { get; init; }
    public byte? ApOemByte5 { get; init; }
    public byte? ApOemByte6 { get; init; }
    public byte? EcDefaultMode { get; init; }
    public byte? PowerLightLedPwm { get; init; }
    public byte? TriggerByte { get; init; }
    public byte? StatusByte { get; init; }

    public byte? OfficePl1 { get; init; }
    public byte? OfficePl2 { get; init; }
    public byte? OfficePl4 { get; init; }
    public byte? GamingPl1 { get; init; }
    public byte? GamingPl2 { get; init; }
    public byte? GamingPl4 { get; init; }
    public byte? TurboPl1 { get; init; }
    public byte? TurboPl2 { get; init; }
    public byte? TurboPl4 { get; init; }
    public byte? ActivePl1 { get; init; }
    public byte? ActivePl2 { get; init; }
    public byte? ActivePl4 { get; init; }
    public byte? CpuTccOffsetRaw { get; init; }

    public byte? GpuCtgpDbCtrl { get; init; }
    public byte? GpuCtgpDelta { get; init; }
    public byte? GpuDbTotalPower { get; init; }
    public byte? GpuDbMaxBoost { get; init; }

    public int CpuFanRpm { get; init; } = -1;
    public int CpuFanDutyPercent { get; init; } = -1;
    public int GpuFanRpm { get; init; } = -1;
    public int GpuFanDutyPercent { get; init; } = -1;
    public byte? FanSwitchSpeedRaw { get; init; }
    public byte? RamFanStatus1 { get; init; }
    public byte? RamFanStatus2 { get; init; }
    public byte? RamFanCtrl { get; init; }
    public string RamFanCpuSample { get; init; } = "";
    public string RamFanGpuSample { get; init; } = "";
    public bool RamFan3TableActive { get; init; }

    public byte? BatteryChargeLimitUp { get; init; }
    public byte? BatteryChargeLimitDn { get; init; }
    public byte? KbPowerAndBright { get; init; }
    public byte? RgbLevelR { get; init; }
    public byte? RgbLevelG { get; init; }
    public byte? RgbLevelB { get; init; }
}

public sealed record GpuPowerDiagnostic
{
    public string Source { get; init; } = "";
    public string GpuName { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public string PciDeviceId { get; init; } = "";
    public string PciSubDeviceId { get; init; } = "";
    public double DefaultPowerLimitWatts { get; init; }
    public double MinPowerLimitWatts { get; init; }
    public double MaxPowerLimitWatts { get; init; }
    public double EnforcedPowerLimitWatts { get; init; }
    public int ThermalLimitDefaultC { get; init; }
    public int ThermalLimitMinC { get; init; }
    public int ThermalLimitMaxC { get; init; }
    public bool? WhisperModeSupported { get; init; }
}

public sealed record HardwareDiagnosticSnapshot
{
    public bool CollectedByElevatedService { get; init; }
    public bool CollectorIsAdmin { get; init; }
    public string OsVersion { get; init; } = "";
    public string PlatformVendor { get; init; } = "";
    public bool NativeAcpiIoctlReady { get; init; }
    public bool BiosWmiEcReady { get; init; }
    public bool UefiStructAvailable { get; init; }
    public string UefiVariableName { get; init; } = "";
    public int UefiRawSize { get; init; }
    public int UefiExpectedSize { get; init; }
    public uint UefiWin32Error { get; init; }
    public string UefiProbeDetail { get; init; } = "";
    public string UefiDgpuPresentSummary { get; init; } = "";
    public string SmartApcTableSummary { get; init; } = "";
    public bool OemGpuDllFound { get; init; }
    public bool NvControlDllReady { get; init; }
    public bool OemRegistryPresent { get; init; }
    public Dictionary<string, string> OemMetaValues { get; init; } = new();
    public Dictionary<string, string> OemItemSupport { get; init; } = new();
    public UefiCapabilityDiagnostic? UefiCapabilities { get; init; }
    public EcRegisterDiagnostic? EcRegisters { get; init; }
    public GpuPowerDiagnostic? GpuBounds { get; init; }
    public List<string> OemNativeModules { get; init; } = new();
    public List<string> AcpiWmiClasses { get; init; } = new();
    public List<string> DisplayTopologyLines { get; init; } = new();
    public List<string> HidLightingDevices { get; init; } = new();
    public List<string> DiscoveredIccFiles { get; init; } = new();
    public List<OemStartupDiagnosticRecord> OemStartupEntries { get; init; } = new();
    public BluetoothDiagnosticSummary? Bluetooth { get; init; }
}

public static class IpcConstants
{
    public const string PipeName = "MechrevoConsole.HardwareService.v1";
    public const string OsdEventPipeName = "MechrevoConsole.OsdEvents.v1";

    public const string CmdGetFullState = "GetFullState";
    public const string CmdGetTelemetry = "GetTelemetry";
    public const string CmdSetOperatingMode = "SetOperatingMode";
    public const string CmdSetFanBoost = "SetFanBoost";
    public const string CmdUpdatePerformance = "UpdatePerformance";
    public const string CmdUpdateFanCurve = "UpdateFanCurve";
    public const string CmdResetFanCurve = "ResetFanCurve";
    public const string CmdUpdateGeneral = "UpdateGeneral";
    public const string CmdPatchGeneral = "PatchGeneral";
    public const string CmdSetMuxMode = "SetMuxMode";
    public const string CmdTriggerDisplayOff = "TriggerDisplayOff";
    public const string CmdUpdateLighting = "UpdateLighting";
    public const string CmdUpdateBattery = "UpdateBattery";
    public const string CmdUpdateDisplay = "UpdateDisplay";
    public const string CmdApplyIccProfile = "ApplyIccProfile";
    public const string CmdResetDisplayColor = "ResetDisplayColor";
    public const string CmdSetStartupMode = "SetStartupMode";
    public const string CmdSimulateOsd = "SimulateOsd";
    public const string CmdUpdatePreferences = "UpdatePreferences";
    public const string CmdPatchPreferences = "PatchPreferences";
    public const string CmdUpdateAppBindings = "UpdateAppBindings";
    public const string CmdSetKeyboardTempSleep = "SetKeyboardTempSleep";
    public const string CmdSyncFromHardware = "SyncFromHardware";
    public const string CmdSetExperimentalCompatibility = "SetExperimentalCompatibility";
    public const string CmdGetDeepDiagnostics = "GetDeepDiagnostics";
    public const string CmdSetAutoStartMode = "SetAutoStartMode";
    public const string CmdAcquireOemTakeover = "AcquireOemTakeover";
    public const string CmdShutdownService = "ShutdownService";
}

[JsonSerializable(typeof(ConsoleFullState))]
[JsonSerializable(typeof(HardwareCompatibilityTier))]
[JsonSerializable(typeof(HardwareItemStatus))]
[JsonSerializable(typeof(MuxFailureKind))]
[JsonSerializable(typeof(MuxSwitchCapability))]
[JsonSerializable(typeof(OemHandoffReadiness))]
[JsonSerializable(typeof(CompleteExitRequest))]
[JsonSerializable(typeof(CompleteExitHandoffResponse))]
[JsonSerializable(typeof(StartupModeConfig))]
[JsonSerializable(typeof(MuxSwitchResponse))]
[JsonSerializable(typeof(HardwareDiagnosticSnapshot))]
[JsonSerializable(typeof(BluetoothDiagnosticSummary))]
[JsonSerializable(typeof(BluetoothChannelDiagnostic))]
[JsonSerializable(typeof(UefiCapabilityDiagnostic))]
[JsonSerializable(typeof(EcRegisterDiagnostic))]
[JsonSerializable(typeof(GpuPowerDiagnostic))]
[JsonSerializable(typeof(OemStartupDiagnosticRecord))]
[JsonSerializable(typeof(TelemetrySnapshot))]
[JsonSerializable(typeof(GeneralSettings))]
[JsonSerializable(typeof(GeneralSettingsPatch))]
[JsonSerializable(typeof(PerformanceSettings))]
[JsonSerializable(typeof(FanCurveTable))]
[JsonSerializable(typeof(KeyboardLightingSettings))]
[JsonSerializable(typeof(BatterySettings))]
[JsonSerializable(typeof(DisplaySettings))]
[JsonSerializable(typeof(AppBindingConfig))]
[JsonSerializable(typeof(AppProfileBindingRule))]
[JsonSerializable(typeof(AppPreferences))]
[JsonSerializable(typeof(AppPreferencesPatch))]
[JsonSerializable(typeof(TaskbarBluetoothSettings))]
[JsonSerializable(typeof(TaskbarBluetoothSettingsPatch))]
[JsonSerializable(typeof(TaskbarBluetoothBatteryStyle))]
[JsonSerializable(typeof(HardwareOsdEvent))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
public partial class ContractsJsonContext : JsonSerializerContext
{
}

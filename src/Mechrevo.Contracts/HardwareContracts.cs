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
    HybridDynamic = 4,     // Intel_Dynamic (0x04)
    DiscreteOnly = 2       // Intel_dGPU_only (0x02)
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

public sealed record HardwareCapabilities
{
    public string DeviceModel { get; init; } = "";
    public string ShortModelName { get; init; } = "";
    public string SystemManufacturer { get; init; } = "";
    public string BaseBoardProduct { get; init; } = "";
    public string CpuName { get; init; } = "";
    public string DGpuName { get; init; } = "";
    public string IGpuName { get; init; } = "";
    public string PanelModel { get; init; } = "";
    public string DisplaySummary { get; init; } = "";
    public string BiosVersion { get; init; } = "";
    public string EcVersion { get; init; } = "";
    public int ProjectId { get; init; }
    public int AdapterWatts { get; init; }
    public bool IsHardwareCompatible { get; init; } = true;
    public bool IsCompatibilityEvaluated { get; init; }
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
    public OperatingMode Mode { get; init; } = OperatingMode.Balanced;
    public int CustomProfileIndex { get; init; } = 1;
    public bool FanBoostEnabled { get; init; }
    public int CpuPl1Watts { get; init; } = 75;
    public int CpuPl2Watts { get; init; } = 75;
    public int CpuPl4Watts { get; init; } = 200;
    public int CpuTccOffsetC { get; init; } = 5;
    public int CpuVoltageOffsetMv { get; init; } = 0;
    public int GpuCoreClockOffsetMhz { get; init; } = 0;
    public int GpuMemClockOffsetMhz { get; init; } = 0;
    public int GpuConfigurableTgpWatts { get; init; } = 115;
    public int GpuDynamicBoostWatts { get; init; } = 15;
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
    public TaskbarBluetoothSettings TaskbarBluetooth { get; init; } = new();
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
    public MuxDisplayMode CurrentMuxMode { get; init; } = MuxDisplayMode.HybridDynamic;
    public MuxDisplayMode? PendingMuxMode { get; init; }
}

public sealed record KeyboardLightingSettings
{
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
    public OperatingMode ConfiguredStartupMode { get; init; } = OperatingMode.Balanced;
}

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
    public const string CmdUpdateAppBindings = "UpdateAppBindings";
    public const string CmdSetKeyboardTempSleep = "SetKeyboardTempSleep";
    public const string CmdSyncFromHardware = "SyncFromHardware";
}

[JsonSerializable(typeof(ConsoleFullState))]
[JsonSerializable(typeof(TelemetrySnapshot))]
[JsonSerializable(typeof(GeneralSettings))]
[JsonSerializable(typeof(PerformanceSettings))]
[JsonSerializable(typeof(FanCurveTable))]
[JsonSerializable(typeof(KeyboardLightingSettings))]
[JsonSerializable(typeof(BatterySettings))]
[JsonSerializable(typeof(DisplaySettings))]
[JsonSerializable(typeof(AppBindingConfig))]
[JsonSerializable(typeof(AppProfileBindingRule))]
[JsonSerializable(typeof(AppPreferences))]
[JsonSerializable(typeof(TaskbarBluetoothSettings))]
[JsonSerializable(typeof(TaskbarBluetoothBatteryStyle))]
[JsonSerializable(typeof(HardwareOsdEvent))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
public partial class ContractsJsonContext : JsonSerializerContext
{
}

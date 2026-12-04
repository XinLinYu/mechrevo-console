using System.Text.Json.Serialization;

namespace Mechrevo.Contracts;

public enum BluetoothDeviceCategory
{
    Generic = 0,
    Headphones = 1,
    Earbuds = 2,
    Speaker = 3,
    Mouse = 4,
    Keyboard = 5,
    Gamepad = 6,
    Phone = 7,
    TabletLaptop = 8,
    Wearable = 9
}

public enum BluetoothTransportKind
{
    Unknown = 0,
    Classic = 1,
    Ble = 2,
    DualMode = 3,
    UsbWirelessReceiver = 4,
    UsbWireless24G = 5,
    UsbWireless58G = 6,
    UsbWirelessNearLink = 7,
    UsbWirelessBolt = 8
}

/// <summary>
/// Honest 3-state connection semantics for unified wireless peripherals (ADR-0011):
/// - Connected: Bluetooth linked OR L2 USB wireless protocol confirmed remote peripheral active.
/// - ReceiverPresent: L1 USB wireless receiver plugged in, remote peripheral power/RF link unknown.
/// - Offline: Paired Bluetooth offline OR L2 receiver plugged in while remote peripheral is off/disconnected.
/// </summary>
public enum WirelessConnectionState
{
    Offline = 0,
    Connected = 1,
    ReceiverPresent = 2
}

public sealed record BluetoothBatteryCell(
    string Label,
    int Percent,
    bool IsCharging);

public sealed record ExternalUsbDeviceCandidate
{
    public string HardwareKey { get; init; } = "";
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public string Name { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public BluetoothDeviceCategory Category { get; init; } = BluetoothDeviceCategory.Generic;
    public string CategoryLabel { get; init; } = "其他外设";
    public bool AutoDetectedAsWireless { get; init; }
    public bool IsManuallyIncluded { get; init; }
    public bool IsManuallyIgnored { get; init; }
    public string DiagnosticSummary { get; init; } = "";
}

public sealed record WirelessUsbOverrideSettings
{
    public List<string> IncludedHardwareKeys { get; init; } = new();
    public List<string> IgnoredHardwareKeys { get; init; } = new();

    public WirelessUsbOverrideSettings Normalized()
    {
        static List<string> Clean(List<string>? src) =>
            (src ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        var inc = Clean(IncludedHardwareKeys);
        var ign = Clean(IgnoredHardwareKeys).Where(k => !inc.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        return new WirelessUsbOverrideSettings
        {
            IncludedHardwareKeys = inc,
            IgnoredHardwareKeys = ign
        };
    }
}

public sealed record BluetoothDeviceSnapshot
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public BluetoothDeviceCategory Category { get; init; } = BluetoothDeviceCategory.Generic;
    public string CategoryLabel { get; init; } = "其他无线外设";
    public string Manufacturer { get; init; } = "";
    public string ModelName { get; init; } = "";
    public string FirmwareVersion { get; init; } = "";
    public string HardwareVersion { get; init; } = "";
    public string MacAddress { get; init; } = "";
    public ulong RawBluetoothAddress { get; init; }
    public string? BleDeviceId { get; init; }
    public string? ClassicDeviceId { get; init; }
    public BluetoothTransportKind Transport { get; init; } = BluetoothTransportKind.Unknown;
    public string TransportLabel { get; init; } = "蓝牙设备";
    public bool IsConnected { get; init; }
    public WirelessConnectionState ConnectionState { get; init; } = WirelessConnectionState.Offline;
    public bool IsPaired { get; init; } = true;
    /// <summary>Live battery percentage (strictly populated only when connected or L1 standard battery reported).</summary>
    public int? BatteryPercent { get; init; }
    /// <summary>Last cached battery percentage reported by Windows PnP/GATT (may exist even when offline).</summary>
    public int? LastKnownBatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public string BatterySource { get; init; } = "";
    public List<string> DiscoverySources { get; init; } = new();
    public int? SignalStrengthDbm { get; init; }
    public string SignalLabel { get; init; } = "";
    public DateTime? LastConnectedLocal { get; init; }
    public List<string> FriendlyCapabilities { get; init; } = new();
    public List<BluetoothBatteryCell> BatteryCells { get; init; } = new();

    // USB wireless receiver metadata (ADR-0011)
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public string UsbHardwareKey { get; init; } = "";
    public string ReceiverName { get; init; } = "";
    public int? ReceiverSlotIndex { get; init; }
    public string ProtocolFamily { get; init; } = "";
    public int? BatteryVoltageMv { get; init; }
    public string DiagnosticDescriptor { get; init; } = "";

    [JsonIgnore]
    public bool IsUsbWireless => Transport >= BluetoothTransportKind.UsbWirelessReceiver;

    [JsonIgnore]
    public WirelessConnectionState EffectiveConnectionState =>
        ConnectionState != WirelessConnectionState.Offline
            ? ConnectionState
            : (IsConnected ? WirelessConnectionState.Connected : WirelessConnectionState.Offline);

    [JsonIgnore]
    public bool IsOnlineOrReceiverPresent =>
        EffectiveConnectionState is WirelessConnectionState.Connected or WirelessConnectionState.ReceiverPresent;
}

public sealed record BluetoothChannelDiagnostic(
    string Channel,
    bool Succeeded,
    long ElapsedMs,
    int NodeCount,
    string ErrorSummary = "");

public sealed record BluetoothDiagnosticSummary
{
    public bool HasBluetoothAdapter { get; init; }
    public bool IsBluetoothEnabled { get; init; }
    public string AdapterName { get; init; } = "";
    public string AdapterStateSource { get; init; } = "";
    public int TotalDevices { get; init; }
    public int ConnectedDevices { get; init; }
    public int ReceiverPresentDevices { get; init; }
    public int UsbReceiverCount { get; init; }
    public int ConnectedWithBattery { get; init; }
    public List<BluetoothChannelDiagnostic> Channels { get; init; } = new();
    /// <summary>Privacy-sanitized per-device lines (category/transport/state/sources/battery; no names or MACs).</summary>
    public List<string> SanitizedDeviceLines { get; init; } = new();
}

public sealed record BluetoothSnapshot
{
    public bool HasBluetoothAdapter { get; init; }
    public bool IsBluetoothEnabled { get; init; }
    public string AdapterName { get; init; } = "";
    public int UsbReceiverCount { get; init; }
    public DateTime UpdatedAtLocal { get; init; } = DateTime.Now;
    public List<BluetoothDeviceSnapshot> Devices { get; init; } = new();
    public List<ExternalUsbDeviceCandidate> ExternalUsbCandidates { get; init; } = new();
    public BluetoothDiagnosticSummary? Diagnostics { get; init; }
}

public enum TaskbarBluetoothBatteryStyle
{
    BatteryWithPercent = 0,
    Percentage = 1,
    HollowBatteryInside = 2,
    SolidBatteryInside = 3,
    RingInside = 4,
    CompactBar = 5
}

public sealed record TaskbarBluetoothSettings
{
    public bool Enabled { get; init; } = true;
    public TaskbarBluetoothBatteryStyle Style { get; init; } = TaskbarBluetoothBatteryStyle.BatteryWithPercent;
    public int MaxVisibleDevices { get; init; } = 3;
    public int LowBatteryThresholdPercent { get; init; } = 20;
    public bool ShowDevicesWithoutBattery { get; init; }
    public int HorizontalOffsetPx { get; init; }

    public TaskbarBluetoothSettings Normalized() => this with
    {
        MaxVisibleDevices = Math.Clamp(MaxVisibleDevices, 1, 6),
        LowBatteryThresholdPercent = Math.Clamp(LowBatteryThresholdPercent, 5, 40),
        HorizontalOffsetPx = Math.Clamp(HorizontalOffsetPx, -240, 320)
    };
}

public sealed record TaskbarBluetoothSettingsPatch
{
    public bool? Enabled { get; init; }
    public TaskbarBluetoothBatteryStyle? Style { get; init; }
    public int? MaxVisibleDevices { get; init; }
    public int? LowBatteryThresholdPercent { get; init; }
    public bool? ShowDevicesWithoutBattery { get; init; }
    public int? HorizontalOffsetPx { get; init; }

    public bool HasAnyChange =>
        Enabled.HasValue ||
        Style.HasValue ||
        MaxVisibleDevices.HasValue ||
        LowBatteryThresholdPercent.HasValue ||
        ShowDevicesWithoutBattery.HasValue ||
        HorizontalOffsetPx.HasValue;

    public static TaskbarBluetoothSettingsPatch Diff(TaskbarBluetoothSettings baseline, TaskbarBluetoothSettings updated)
    {
        var b = baseline.Normalized();
        var u = updated.Normalized();
        return new TaskbarBluetoothSettingsPatch
        {
            Enabled = u.Enabled != b.Enabled ? u.Enabled : null,
            Style = u.Style != b.Style ? u.Style : null,
            MaxVisibleDevices = u.MaxVisibleDevices != b.MaxVisibleDevices ? u.MaxVisibleDevices : null,
            LowBatteryThresholdPercent = u.LowBatteryThresholdPercent != b.LowBatteryThresholdPercent ? u.LowBatteryThresholdPercent : null,
            ShowDevicesWithoutBattery = u.ShowDevicesWithoutBattery != b.ShowDevicesWithoutBattery ? u.ShowDevicesWithoutBattery : null,
            HorizontalOffsetPx = u.HorizontalOffsetPx != b.HorizontalOffsetPx ? u.HorizontalOffsetPx : null
        };
    }

    public TaskbarBluetoothSettings ApplyTo(TaskbarBluetoothSettings current) => (current with
    {
        Enabled = Enabled ?? current.Enabled,
        Style = Style ?? current.Style,
        MaxVisibleDevices = MaxVisibleDevices ?? current.MaxVisibleDevices,
        LowBatteryThresholdPercent = LowBatteryThresholdPercent ?? current.LowBatteryThresholdPercent,
        ShowDevicesWithoutBattery = ShowDevicesWithoutBattery ?? current.ShowDevicesWithoutBattery,
        HorizontalOffsetPx = HorizontalOffsetPx ?? current.HorizontalOffsetPx
    }).Normalized();
}

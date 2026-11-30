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
    DualMode = 3
}

public sealed record BluetoothBatteryCell(
    string Label,
    int Percent,
    bool IsCharging);

public sealed record BluetoothDeviceSnapshot
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public BluetoothDeviceCategory Category { get; init; } = BluetoothDeviceCategory.Generic;
    public string CategoryLabel { get; init; } = "其他蓝牙设备";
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
    public bool IsPaired { get; init; } = true;
    public int? BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public int? SignalStrengthDbm { get; init; }
    public string SignalLabel { get; init; } = "";
    public DateTime? LastConnectedLocal { get; init; }
    public List<string> FriendlyCapabilities { get; init; } = new();
    public List<BluetoothBatteryCell> BatteryCells { get; init; } = new();
}

public sealed record BluetoothSnapshot
{
    public bool HasBluetoothAdapter { get; init; }
    public bool IsBluetoothEnabled { get; init; }
    public string AdapterName { get; init; } = "";
    public DateTime UpdatedAtLocal { get; init; } = DateTime.Now;
    public List<BluetoothDeviceSnapshot> Devices { get; init; } = new();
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

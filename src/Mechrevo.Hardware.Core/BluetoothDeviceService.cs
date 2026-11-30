using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Mechrevo.Contracts;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Mechrevo.Hardware.Core;

public sealed record RawBluetoothNode(
    string NodeId,
    string Name,
    string? ContainerId,
    string? MacAddress,
    bool IsBle,
    bool IsClassic,
    bool IsConnected,
    bool IsPaired,
    string? Manufacturer,
    string? ModelName,
    uint? ClassOfDevice,
    ushort? BleAppearance,
    IReadOnlyList<string> ContainerCategories,
    int? BatteryPercent,
    bool? IsCharging,
    int? SignalDbm,
    DateTime? LastConnectedLocal,
    string? BatterySubLabel,
    IReadOnlyList<string> ServiceHints);

/// <summary>
/// Pure, deterministic 4-tier Bluetooth device classifier, multi-node container deduplicator,
/// and BLE GATT battery/power-state parser (ADR-0007).
/// </summary>
public static partial class BluetoothDeviceClassifier
{
    public static string GetCategoryLabel(BluetoothDeviceCategory category) => category switch
    {
        BluetoothDeviceCategory.Headphones => "头戴式耳机",
        BluetoothDeviceCategory.Earbuds => "真无线耳机",
        BluetoothDeviceCategory.Speaker => "蓝牙音箱",
        BluetoothDeviceCategory.Mouse => "无线鼠标",
        BluetoothDeviceCategory.Keyboard => "无线键盘",
        BluetoothDeviceCategory.Gamepad => "游戏手柄",
        BluetoothDeviceCategory.Phone => "智能手机",
        BluetoothDeviceCategory.TabletLaptop => "平板 / 电脑",
        BluetoothDeviceCategory.Wearable => "手表 / 手环",
        _ => "其他蓝牙设备"
    };

    public static string GetTransportLabel(BluetoothTransportKind kind) => kind switch
    {
        BluetoothTransportKind.Classic => "经典蓝牙",
        BluetoothTransportKind.Ble => "低功耗蓝牙",
        BluetoothTransportKind.DualMode => "双模蓝牙",
        _ => "蓝牙连接"
    };

    public static string FormatSignalLabel(int? dbm)
    {
        if (!dbm.HasValue || dbm.Value == 0 || dbm.Value < -120 || dbm.Value > 10)
            return "";
        return dbm.Value switch
        {
            >= -55 => "信号极佳",
            >= -70 => "信号良好",
            >= -85 => "信号一般",
            _ => "信号较弱"
        };
    }

    public static string NormalizeMacAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string hex = NonHexRegex().Replace(raw.Trim(), "").ToUpperInvariant();
        if (hex.Length != 12) return "";
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    public static ulong ParseBluetoothAddressUInt64(string? formattedOrRaw)
    {
        if (string.IsNullOrWhiteSpace(formattedOrRaw)) return 0;
        string hex = NonHexRegex().Replace(formattedOrRaw.Trim(), "");
        if (hex.Length != 12) return 0;
        return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong val) ? val : 0;
    }

    /// <summary>
    /// Decodes Bluetooth SIG Battery Power State characteristic (UUID 0x2A1A).
    /// Bits 4-5: 0=Unknown, 1=Not Charging, 2=Charging, 3=Not Chargeable.
    /// </summary>
    public static bool? ParseGattBatteryPowerStateCharging(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 1) return null;
        int chargingBits = (bytes[0] >> 4) & 0x03;
        return chargingBits switch
        {
            2 => true,
            1 or 3 => false,
            _ => null
        };
    }

    /// <summary>
    /// Decodes Bluetooth SIG BAS v1.1 Battery Level Status characteristic (UUID 0x2BED).
    /// Byte 0 = Flags; Byte 1-2 = Power State bitfield (bits 5-6: ChargeState 1=Charging, 2=Discharging/Active, 3=Discharging/Inactive).
    /// </summary>
    public static (int? BatteryPercent, bool? IsCharging) ParseGattBatteryLevelStatus(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 3) return (null, null);
        byte flags = bytes[0];
        ushort powerState = (ushort)(bytes[1] | (bytes[2] << 8));
        int chargeState = (powerState >> 5) & 0x03;
        bool? charging = chargeState switch
        {
            1 => true,
            2 or 3 => false,
            _ => null
        };

        int? pct = null;
        // Bit 1 of flags indicates Battery Level field is present; Bit 0 indicates Identifier (2 bytes) precedes it
        if ((flags & 0x02) != 0)
        {
            int offset = 3 + ((flags & 0x01) != 0 ? 2 : 0);
            if (bytes.Length > offset && bytes[offset] <= 100)
                pct = bytes[offset];
        }
        return (pct, charging);
    }

    /// <summary>
    /// 4-tier deterministic category classification:
    /// L1 Windows DeviceContainer Category -> L2 Classic CoD -> L3 BLE Appearance -> L4 Name / Service Hints.
    /// </summary>
    public static BluetoothDeviceCategory Classify(
        string name,
        IReadOnlyList<string>? containerCategories,
        uint? classOfDevice,
        ushort? bleAppearance,
        IReadOnlyList<string>? serviceHints = null)
    {
        string lowerName = (name ?? "").ToLowerInvariant();

        // Distinguish TWS Earbuds early when explicit earbuds brand/keyword is present alongside generic Audio category
        if (IsEarbudsKeyword(lowerName))
            return BluetoothDeviceCategory.Earbuds;

        // L1: Windows PnP DEVPKEY_DeviceContainer_Category
        if (containerCategories is not null)
        {
            foreach (var rawCat in containerCategories)
            {
                if (string.IsNullOrWhiteSpace(rawCat)) continue;
                string c = rawCat.ToLowerInvariant();
                if (c.Contains("gamepad") || c.Contains("joystick") || c.Contains("gaming.controller"))
                    return BluetoothDeviceCategory.Gamepad;
                if (c.Contains("mouse") || c.Contains("pointing"))
                    return BluetoothDeviceCategory.Mouse;
                if (c.Contains("keyboard"))
                    return BluetoothDeviceCategory.Keyboard;
                if (c.Contains("headphone") || c.Contains("headset") || c.Contains("earphone"))
                    return BluetoothDeviceCategory.Headphones;
                if (c.Contains("speaker"))
                    return BluetoothDeviceCategory.Speaker;
                if (c.Contains("phone"))
                    return BluetoothDeviceCategory.Phone;
                if (c.Contains("wearable") || c.Contains("watch"))
                    return BluetoothDeviceCategory.Wearable;
                if (c.Contains("tablet") || c.Contains("computer.laptop") || c.Contains("computer.portable") || c.Contains("computer.desktop"))
                    return BluetoothDeviceCategory.TabletLaptop;
            }
        }

        // L2: Classic Bluetooth Class of Device (CoD)
        if (classOfDevice.HasValue && classOfDevice.Value != 0)
        {
            uint major = (classOfDevice.Value >> 8) & 0x1F;
            uint minor = (classOfDevice.Value >> 2) & 0x3F;
            switch (major)
            {
                case 0x01: // Computer
                    return BluetoothDeviceCategory.TabletLaptop;
                case 0x02: // Phone
                    return BluetoothDeviceCategory.Phone;
                case 0x04: // Audio/Video
                    if (minor is 0x01 or 0x02 or 0x06) return BluetoothDeviceCategory.Headphones;
                    if (minor is 0x05 or 0x08 or 0x0A) return BluetoothDeviceCategory.Speaker;
                    return BluetoothDeviceCategory.Headphones;
                case 0x05: // Peripheral
                    uint hi = (minor >> 4) & 0x03;
                    uint lo = minor & 0x0F;
                    if (lo is 0x01 or 0x02) return BluetoothDeviceCategory.Gamepad;
                    if (hi == 0x01) return BluetoothDeviceCategory.Keyboard;
                    if (hi == 0x02) return BluetoothDeviceCategory.Mouse;
                    if (hi == 0x03) return BluetoothDeviceCategory.Keyboard;
                    break;
                case 0x07: // Wearable
                    return BluetoothDeviceCategory.Wearable;
            }
        }

        // L3: BLE Appearance (SIG Assigned Numbers, 16-bit: category = appearance >> 6)
        if (bleAppearance.HasValue && bleAppearance.Value != 0)
        {
            int app = bleAppearance.Value;
            int cat = app >> 6;
            if (app == 0x03C1) return BluetoothDeviceCategory.Keyboard;
            if (app == 0x03C2) return BluetoothDeviceCategory.Mouse;
            if (app is 0x03C3 or 0x03C4) return BluetoothDeviceCategory.Gamepad;
            if (cat == 0x01) return BluetoothDeviceCategory.Phone;
            if (cat == 0x02) return BluetoothDeviceCategory.TabletLaptop;
            if (cat is 0x03 or 0x11) return BluetoothDeviceCategory.Wearable;
            if (cat == 0x0F) return BluetoothDeviceCategory.Keyboard; // Generic HID fallback refined by name below
            if (cat == 0x25) // Audio Sink
                return app == 0x0941 ? BluetoothDeviceCategory.Speaker : BluetoothDeviceCategory.Headphones;
        }

        // L4: Friendly name & service hints
        if (ContainsAny(lowerName, "xbox", "dualsense", "dualshock", "gamepad", "controller", "pro controller", "joy-con", "8bitdo", "flydigi", "手柄"))
            return BluetoothDeviceCategory.Gamepad;
        if (ContainsAny(lowerName, "mouse", "mx master", "mx anywhere", "g pro", "superlight", "deathadder", "viper", "basilisk", "magic mouse", "鼠标"))
            return BluetoothDeviceCategory.Mouse;
        if (ContainsAny(lowerName, "keyboard", "keychron", "hhkb", "mx keys", "nuphy", "magic keyboard", "键盘"))
            return BluetoothDeviceCategory.Keyboard;
        if (ContainsAny(lowerName, "wh-1000", "headphone", "headset", "quietcomfort", "qc35", "qc45", "airpods max", "beats studio", "momentum", "arctis", "cloud", "耳机", "头戴"))
            return BluetoothDeviceCategory.Headphones;
        if (ContainsAny(lowerName, "speaker", "soundlink", "homepod", "emberton", "jbl ", "flip ", "charge ", "bose sound", "音箱", "音响"))
            return BluetoothDeviceCategory.Speaker;
        if (ContainsAny(lowerName, "watch", "band", "garmin", "mi band", "fitbit", "手表", "手环"))
            return BluetoothDeviceCategory.Wearable;
        if (ContainsAny(lowerName, "iphone", "galaxy s", "pixel", "xiaomi", "huawei mate", "huawei p", "oneplus", "oppo", "vivo", "redmi", "手机"))
            return BluetoothDeviceCategory.Phone;
        if (ContainsAny(lowerName, "ipad", "macbook", "surface", "thinkpad", "laptop", "tablet", "平板"))
            return BluetoothDeviceCategory.TabletLaptop;

        if (serviceHints is not null)
        {
            string joined = string.Join(" ", serviceHints).ToLowerInvariant();
            if (joined.Contains("a2dp") || joined.Contains("hands-free") || joined.Contains("stereo"))
                return BluetoothDeviceCategory.Headphones;
        }

        return BluetoothDeviceCategory.Generic;
    }

    private static bool IsEarbudsKeyword(string lowerName) =>
        ContainsAny(lowerName,
            "airpods", "earbuds", "freebuds", "galaxy buds", "buds ", "buds2", "buds3",
            "wf-1000", "wf-", "encofree", "enco air", "flipbuds", "linkbuds",
            "beats fit", "powerbeats", "pods", "tws", "耳塞", "真无线");

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var n in needles)
        {
            if (text.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Merges multiple Windows AEP/PnP nodes belonging to the same physical Bluetooth peripheral
    /// (keyed by ContainerId or normalized MAC) into clean deduplicated snapshots.
    /// </summary>
    public static List<BluetoothDeviceSnapshot> MergeRawNodes(IEnumerable<RawBluetoothNode> nodes)
    {
        var groups = new Dictionary<string, List<RawBluetoothNode>>(StringComparer.OrdinalIgnoreCase);

        foreach (var n in nodes)
        {
            if (string.IsNullOrWhiteSpace(n.Name) && string.IsNullOrWhiteSpace(n.MacAddress))
                continue;

            string normMac = NormalizeMacAddress(n.MacAddress);
            string? normContainer = !string.IsNullOrWhiteSpace(n.ContainerId) &&
                                    !n.ContainerId.Equals("{00000000-0000-0000-0000-000000000000}", StringComparison.OrdinalIgnoreCase)
                ? n.ContainerId.Trim().ToLowerInvariant()
                : null;

            string key = !string.IsNullOrEmpty(normMac)
                ? $"mac:{normMac}"
                : (!string.IsNullOrEmpty(normContainer) ? $"cid:{normContainer}" : $"id:{n.NodeId}");

            // If we already have a group with matching ContainerId under a MAC key (or vice versa), merge them!
            if (!groups.ContainsKey(key) && !string.IsNullOrEmpty(normContainer))
            {
                string? existingByContainer = groups
                    .FirstOrDefault(kv => kv.Value.Any(x =>
                        !string.IsNullOrWhiteSpace(x.ContainerId) &&
                        x.ContainerId.Equals(n.ContainerId, StringComparison.OrdinalIgnoreCase)))
                    .Key;
                if (!string.IsNullOrEmpty(existingByContainer))
                    key = existingByContainer;
            }

            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<RawBluetoothNode>();
                groups[key] = list;
            }
            list.Add(n);
        }

        var results = new List<BluetoothDeviceSnapshot>(groups.Count);
        foreach (var (key, list) in groups)
        {
            string bestName = PickCleanDeviceName(list);
            if (string.IsNullOrWhiteSpace(bestName)) continue;

            bool hasBle = list.Any(x => x.IsBle);
            bool hasClassic = list.Any(x => x.IsClassic);
            var transport = (hasBle, hasClassic) switch
            {
                (true, true) => BluetoothTransportKind.DualMode,
                (true, false) => BluetoothTransportKind.Ble,
                (false, true) => BluetoothTransportKind.Classic,
                _ => BluetoothTransportKind.Unknown
            };

            string mac = list.Select(x => NormalizeMacAddress(x.MacAddress)).FirstOrDefault(m => !string.IsNullOrEmpty(m)) ?? "";
            string manufacturer = list.Select(x => CleanOptionalValue(x.Manufacturer)).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            string model = list.Select(x => CleanOptionalValue(x.ModelName)).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            bool connected = list.Any(x => x.IsConnected);
            bool paired = list.Any(x => x.IsPaired);
            uint? cod = list.Select(x => x.ClassOfDevice).FirstOrDefault(c => c.HasValue && c.Value != 0);
            ushort? appearance = list.Select(x => x.BleAppearance).FirstOrDefault(a => a.HasValue && a.Value != 0);
            int? signal = list.Select(x => x.SignalDbm).FirstOrDefault(s => s.HasValue && s.Value != 0);
            DateTime? lastConn = list.Where(x => x.LastConnectedLocal.HasValue).Select(x => x.LastConnectedLocal!.Value).DefaultIfEmpty().Max();
            if (lastConn == default(DateTime)) lastConn = null;

            var allCats = list.SelectMany(x => x.ContainerCategories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var allHints = list.SelectMany(x => x.ServiceHints).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var category = Classify(bestName, allCats, cod, appearance, allHints);

            // Aggregate battery (supports single battery + multi-cell Left/Right/Case when reported)
            var batteryNodes = list.Where(x => x.BatteryPercent.HasValue && x.BatteryPercent.Value is >= 0 and <= 100).ToList();
            var cells = new List<BluetoothBatteryCell>();
            var distinctSubLabels = batteryNodes
                .Where(x => !string.IsNullOrWhiteSpace(x.BatterySubLabel))
                .GroupBy(x => x.BatterySubLabel!, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctSubLabels.Count >= 2)
            {
                foreach (var g in distinctSubLabels)
                {
                    var sample = g.First();
                    cells.Add(new BluetoothBatteryCell(g.Key, sample.BatteryPercent!.Value, sample.IsCharging == true));
                }
            }

            int? mainBattery = batteryNodes.Count > 0 ? batteryNodes[0].BatteryPercent : null;
            bool isCharging = list.Any(x => x.IsCharging == true);

            var friendlyCaps = BuildFriendlyCapabilities(category, allHints, mainBattery.HasValue);

            string? bleId = list.FirstOrDefault(x => x.IsBle && x.NodeId.StartsWith("BluetoothLE#", StringComparison.OrdinalIgnoreCase))?.NodeId;
            string? classicId = list.FirstOrDefault(x => x.IsClassic && x.NodeId.StartsWith("Bluetooth#", StringComparison.OrdinalIgnoreCase))?.NodeId;

            results.Add(new BluetoothDeviceSnapshot
            {
                Id = key,
                Name = bestName,
                Category = category,
                CategoryLabel = GetCategoryLabel(category),
                Manufacturer = manufacturer,
                ModelName = string.IsNullOrEmpty(model) ? bestName : model,
                MacAddress = mac,
                RawBluetoothAddress = ParseBluetoothAddressUInt64(mac),
                BleDeviceId = bleId,
                ClassicDeviceId = classicId,
                Transport = transport,
                TransportLabel = GetTransportLabel(transport),
                IsConnected = connected,
                IsPaired = paired,
                BatteryPercent = mainBattery,
                IsCharging = connected && isCharging,
                SignalStrengthDbm = connected ? signal : null,
                SignalLabel = connected ? FormatSignalLabel(signal) : "",
                LastConnectedLocal = lastConn,
                FriendlyCapabilities = friendlyCaps,
                BatteryCells = cells
            });
        }

        return results
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.BatteryPercent.HasValue)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string PickCleanDeviceName(List<RawBluetoothNode> list)
    {
        // Prefer primary AEP node name without Windows profile suffixes like "Hands-Free AG Audio" or "Avrcp Transport"
        static bool IsProfileNoise(string s) =>
            s.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Avrcp", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Bluetooth LE Device", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Generic Attribute", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Service", StringComparison.OrdinalIgnoreCase) && s.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase);

        string? clean = list
            .Select(x => x.Name?.Trim() ?? "")
            .Where(s => !string.IsNullOrWhiteSpace(s) && !IsProfileNoise(s))
            .OrderBy(s => s.Length)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(clean))
            return clean;

        string fallback = list.Select(x => x.Name?.Trim() ?? "").FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
        return ProfileSuffixRegex().Replace(fallback, "").Trim();
    }

    private static string CleanOptionalValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)) return "Microsoft";
        if (s.Equals("Generic", StringComparison.OrdinalIgnoreCase) || s.Equals("(Standard system devices)", StringComparison.OrdinalIgnoreCase))
            return "";
        return s;
    }

    private static List<string> BuildFriendlyCapabilities(BluetoothDeviceCategory category, List<string> hints, bool hasBattery)
    {
        var tags = new List<string>();
        string all = string.Join(" ", hints).ToLowerInvariant();

        void Add(string label)
        {
            if (!tags.Contains(label)) tags.Add(label);
        }

        if (all.Contains("a2dp") || all.Contains("stereo") || category is BluetoothDeviceCategory.Headphones or BluetoothDeviceCategory.Earbuds or BluetoothDeviceCategory.Speaker)
            Add("高清音频");
        if (all.Contains("hands-free") || all.Contains("hfp") || all.Contains("headset"))
            Add("语音通话");
        if (all.Contains("avrcp") || all.Contains("media"))
            Add("媒体控制");
        if (category == BluetoothDeviceCategory.Gamepad)
            Add("游戏输入");
        else if (category is BluetoothDeviceCategory.Mouse or BluetoothDeviceCategory.Keyboard || all.Contains("hid") || all.Contains("hogp"))
            Add("键鼠输入");
        if (hasBattery || all.Contains("battery") || all.Contains("180f"))
            Add("电量显示");

        if (tags.Count == 0)
            Add("无线连接");
        return tags;
    }

    [GeneratedRegex(@"[^0-9A-Fa-f]")]
    private static partial Regex NonHexRegex();

    [GeneratedRegex(@"\s*(Hands-Free.*|Stereo|Avrcp.*|AG Audio)$", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileSuffixRegex();
}

/// <summary>
/// Session-1 Non-Blocking Two-Stage Bluetooth Device Observer (ADR-0007):
/// - Stage 1: Fast PnP + AEP metadata snapshot (hard timeout 2.5s, zero radio wakeups).
/// - Stage 2: Concurrency-capped (max 2) async BLE GATT battery/power-state/DIS enrichment
///            ONLY for currently connected BLE devices (hard timeout 1.8s per device).
/// </summary>
public sealed class BluetoothDeviceService
{
    private const string PropBatteryLevel = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const string PropBtAddress = "{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 1";
    private const string PropBtLastConnected = "{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 5";
    private const string PropBtCod = "{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 10";
    private const string PropDevIsConnected = "{83DA6326-97A6-4088-9453-A1923F573B29} 15";
    private const string PropContainerCategory = "{78C34FC8-104A-4ACA-9EA4-524D52996E57} 90";

    private static readonly Guid DisServiceUuid = GattServiceUuids.DeviceInformation; // 0x180A
    private static readonly Guid BatteryServiceUuid = GattServiceUuids.Battery;       // 0x180F
    private static readonly Guid CharBatteryLevelUuid = GattCharacteristicUuids.BatteryLevel; // 0x2A19
    private static readonly Guid CharBatteryPowerStateUuid = BluetoothUuidHelper.FromShortId(0x2A1A);
    private static readonly Guid CharBatteryLevelStatusUuid = BluetoothUuidHelper.FromShortId(0x2BED);
    private static readonly Guid CharManufacturerUuid = BluetoothUuidHelper.FromShortId(0x2A29);
    private static readonly Guid CharModelNumberUuid = BluetoothUuidHelper.FromShortId(0x2A24);
    private static readonly Guid CharFirmwareRevUuid = BluetoothUuidHelper.FromShortId(0x2A26);
    private static readonly Guid CharHardwareRevUuid = BluetoothUuidHelper.FromShortId(0x2A27);

    private static readonly string[] AepProps =
    {
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.ContainerId",
        "System.Devices.Aep.Category",
        "System.Devices.Aep.Bluetooth.Le.Appearance",
        "System.Devices.Aep.SignalStrength",
        "System.Devices.ContainerId",
        "System.Devices.Manufacturer",
        "System.Devices.ModelName",
        "System.Devices.ModelNumber",
        "System.Devices.BatteryPlusCharging",
        "System.Devices.BatteryPlusChargingText",
        PropBatteryLevel,
        PropBtAddress,
        PropBtLastConnected,
        PropBtCod
    };

    private static readonly string[] PnpProps =
    {
        "System.Devices.ContainerId",
        "System.Devices.DeviceInstanceId",
        "System.Devices.Manufacturer",
        "System.Devices.ModelName",
        "System.Devices.BatteryPlusCharging",
        "System.Devices.BatteryPlusChargingText",
        PropBatteryLevel,
        PropBtAddress,
        PropBtLastConnected,
        PropBtCod,
        PropDevIsConnected,
        PropContainerCategory
    };

    public async Task<BluetoothSnapshot> CaptureFastSnapshotAsync(CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(2500);
        var token = timeoutCts.Token;

        var (hasAdapter, btOn, adapterName) = await ProbeAdapterStateAsync(token).ConfigureAwait(false);
        var rawNodes = new List<RawBluetoothNode>();

        // Always query Windows AEP/PnP paired records so users can still see paired devices even if radio is off
        var classicTask = QueryAepNodesAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true), isBle: false, token);
        var bleTask = QueryAepNodesAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), isBle: true, token);
        var pnpTask = QueryPnpBluetoothNodesAsync(token);

        try
        {
            await Task.WhenAll(classicTask, bleTask, pnpTask).ConfigureAwait(false);
        }
        catch { }

        if (classicTask.Status == TaskStatus.RanToCompletion) rawNodes.AddRange(classicTask.Result);
        if (bleTask.Status == TaskStatus.RanToCompletion) rawNodes.AddRange(bleTask.Result);
        if (pnpTask.Status == TaskStatus.RanToCompletion) rawNodes.AddRange(pnpTask.Result);

        var merged = BluetoothDeviceClassifier.MergeRawNodes(rawNodes);
        if (!hasAdapter && merged.Count > 0)
            hasAdapter = true;

        return new BluetoothSnapshot
        {
            HasBluetoothAdapter = hasAdapter,
            IsBluetoothEnabled = btOn,
            AdapterName = string.IsNullOrWhiteSpace(adapterName) ? (hasAdapter ? "本机蓝牙适配器" : "未检测到蓝牙模块") : adapterName,
            UpdatedAtLocal = DateTime.Now,
            Devices = merged
        };
    }

    /// <summary>
    /// Stage 2: Concurrency-capped (max 2) async BLE GATT enrichment ONLY for connected BLE devices.
    /// Each device is isolated under a strict 1.8s timeout and reports progressively via callback.
    /// </summary>
    public async Task EnrichConnectedBleDevicesAsync(
        IReadOnlyList<BluetoothDeviceSnapshot> devices,
        Action<BluetoothDeviceSnapshot> onDeviceEnriched,
        CancellationToken ct = default)
    {
        var targets = devices
            .Where(d => d.IsConnected && (!string.IsNullOrEmpty(d.BleDeviceId) || d.RawBluetoothAddress != 0 && d.Transport != BluetoothTransportKind.Classic))
            .ToList();

        if (targets.Count == 0) return;

        using var gate = new SemaphoreSlim(2, 2);
        var tasks = targets.Select(async dev =>
        {
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch { return; }

            try
            {
                var enriched = await EnrichSingleBleDeviceAsync(dev, ct).ConfigureAwait(false);
                if (enriched is not null && !ct.IsCancellationRequested)
                    onDeviceEnriched(enriched);
            }
            catch { }
            finally
            {
                gate.Release();
            }
        });

        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
    }

    public async Task<bool> SetBluetoothRadioEnabledAsync(bool enable)
    {
        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask().ConfigureAwait(false);
            var bt = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (bt is null) return false;
            var res = await bt.SetStateAsync(enable ? RadioState.On : RadioState.Off).AsTask().ConfigureAwait(false);
            return res == RadioAccessStatus.Allowed;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(bool HasAdapter, bool IsOn, string AdapterName)> ProbeAdapterStateAsync(CancellationToken ct)
    {
        bool hasAdapter = false;
        bool isOn = false;
        string name = "";

        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask(ct).ConfigureAwait(false);
            var btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (btRadio is not null)
            {
                hasAdapter = true;
                isOn = btRadio.State == RadioState.On;
                name = CleanAdapterName(btRadio.Name);
            }
        }
        catch { }

        if (!hasAdapter)
        {
            try
            {
                var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct).ConfigureAwait(false);
                if (adapter is not null)
                {
                    hasAdapter = true;
                    var r = await adapter.GetRadioAsync().AsTask(ct).ConfigureAwait(false);
                    if (r is not null)
                    {
                        isOn = r.State == RadioState.On;
                        if (string.IsNullOrWhiteSpace(name))
                            name = CleanAdapterName(r.Name);
                    }
                }
            }
            catch { }
        }

        // Also inspect Bluetooth PnP class nodes so an installed-but-disabled adapter is still recognized cleanly
        if (!hasAdapter || string.IsNullOrWhiteSpace(name) || name.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                const string aqs = "System.Devices.ClassGuid:=\"{E0CBF06C-CD8B-4647-BB8A-263B43F0F974}\"";
                var infos = await DeviceInformation.FindAllAsync(aqs, new[] { "System.Devices.DeviceInstanceId" }, DeviceInformationKind.Device)
                    .AsTask(ct).ConfigureAwait(false);
                var radioDev = infos.FirstOrDefault(i =>
                    !string.IsNullOrWhiteSpace(i.Name) &&
                    !i.Name.Contains("Enumerator", StringComparison.OrdinalIgnoreCase) &&
                    !i.Name.Contains("枚举器", StringComparison.OrdinalIgnoreCase) &&
                    !i.Name.Contains("RFCOMM", StringComparison.OrdinalIgnoreCase) &&
                    !i.Name.Contains("协议", StringComparison.OrdinalIgnoreCase) &&
                    (i.Name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) || i.Name.Contains("蓝牙", StringComparison.OrdinalIgnoreCase)));
                if (radioDev is not null)
                {
                    hasAdapter = true;
                    if (string.IsNullOrWhiteSpace(name) || name.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
                        name = CleanAdapterName(radioDev.Name);
                }
            }
            catch { }
        }

        return (hasAdapter, isOn, name);
    }

    private static string CleanAdapterName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("  ", " ")
            .Trim();
    }

    private static async Task<List<RawBluetoothNode>> QueryAepNodesAsync(string selector, bool isBle, CancellationToken ct)
    {
        var nodes = new List<RawBluetoothNode>();
        try
        {
            var found = await DeviceInformation.FindAllAsync(selector, AepProps, DeviceInformationKind.AssociationEndpoint)
                .AsTask(ct).ConfigureAwait(false);
            foreach (var info in found)
            {
                if (ct.IsCancellationRequested) break;
                var props = info.Properties;
                string? addr = GetStringProp(props, "System.Devices.Aep.DeviceAddress") ?? GetStringProp(props, PropBtAddress);
                bool isConn = GetBoolProp(props, "System.Devices.Aep.IsConnected") ?? false;
                bool isPaired = GetBoolProp(props, "System.Devices.Aep.IsPaired") ?? true;
                string? containerId = GetGuidStringProp(props, "System.Devices.Aep.ContainerId") ?? GetGuidStringProp(props, "System.Devices.ContainerId");
                string? mfg = GetStringProp(props, "System.Devices.Manufacturer");
                string? model = GetStringProp(props, "System.Devices.ModelName") ?? GetStringProp(props, "System.Devices.ModelNumber");
                uint? cod = GetUInt32Prop(props, PropBtCod);
                ushort? appearance = GetUInt16Prop(props, "System.Devices.Aep.Bluetooth.Le.Appearance");
                int? rssi = GetInt32Prop(props, "System.Devices.Aep.SignalStrength");
                int? bat = GetBatteryByteProp(props, PropBatteryLevel);
                bool? charging = ParseChargingFromPnpProps(props);
                DateTime? lastConn = GetDateTimeProp(props, PropBtLastConnected);
                var cats = GetStringListProp(props, "System.Devices.Aep.Category");

                nodes.Add(new RawBluetoothNode(
                    NodeId: info.Id,
                    Name: info.Name,
                    ContainerId: containerId,
                    MacAddress: addr,
                    IsBle: isBle,
                    IsClassic: !isBle,
                    IsConnected: isConn,
                    IsPaired: isPaired,
                    Manufacturer: mfg,
                    ModelName: model,
                    ClassOfDevice: cod,
                    BleAppearance: appearance,
                    ContainerCategories: cats,
                    BatteryPercent: bat,
                    IsCharging: charging,
                    SignalDbm: rssi,
                    LastConnectedLocal: lastConn,
                    BatterySubLabel: null,
                    ServiceHints: Array.Empty<string>()));
            }
        }
        catch { }
        return nodes;
    }

    private static async Task<List<RawBluetoothNode>> QueryPnpBluetoothNodesAsync(CancellationToken ct)
    {
        var nodes = new List<RawBluetoothNode>();
        try
        {
            const string aqs = "System.Devices.EnumeratorName:=\"BTHENUM\" OR System.Devices.EnumeratorName:=\"BTHLE\" OR System.Devices.EnumeratorName:=\"BTHLEDevice\"";
            var found = await DeviceInformation.FindAllAsync(aqs, PnpProps, DeviceInformationKind.Device)
                .AsTask(ct).ConfigureAwait(false);

            foreach (var info in found)
            {
                if (ct.IsCancellationRequested) break;
                var props = info.Properties;
                string? instId = GetStringProp(props, "System.Devices.DeviceInstanceId") ?? info.Id;
                if (string.IsNullOrWhiteSpace(instId)) continue;

                bool isBle = instId.StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase);
                bool isClassic = instId.StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase);

                string? addr = GetStringProp(props, PropBtAddress) ?? ExtractMacFromInstanceId(instId);
                string? containerId = GetGuidStringProp(props, "System.Devices.ContainerId");
                if (string.IsNullOrWhiteSpace(addr) && string.IsNullOrWhiteSpace(containerId))
                    continue;

                bool isConn = GetBoolProp(props, PropDevIsConnected) ?? false;
                string? mfg = GetStringProp(props, "System.Devices.Manufacturer");
                string? model = GetStringProp(props, "System.Devices.ModelName");
                uint? cod = GetUInt32Prop(props, PropBtCod);
                int? bat = GetBatteryByteProp(props, PropBatteryLevel);
                bool? charging = ParseChargingFromPnpProps(props);
                DateTime? lastConn = GetDateTimeProp(props, PropBtLastConnected);
                var cats = GetStringListProp(props, PropContainerCategory);

                var hints = new List<string>();
                if (!string.IsNullOrWhiteSpace(info.Name)) hints.Add(info.Name);
                if (!string.IsNullOrWhiteSpace(instId)) hints.Add(instId);

                string? subLabel = DetectBatterySubLabel(info.Name);

                nodes.Add(new RawBluetoothNode(
                    NodeId: instId,
                    Name: info.Name,
                    ContainerId: containerId,
                    MacAddress: addr,
                    IsBle: isBle,
                    IsClassic: isClassic,
                    IsConnected: isConn,
                    IsPaired: true,
                    Manufacturer: mfg,
                    ModelName: model,
                    ClassOfDevice: cod,
                    BleAppearance: null,
                    ContainerCategories: cats,
                    BatteryPercent: bat,
                    IsCharging: charging,
                    SignalDbm: null,
                    LastConnectedLocal: lastConn,
                    BatterySubLabel: subLabel,
                    ServiceHints: hints));
            }
        }
        catch { }
        return nodes;
    }

    private static async Task<BluetoothDeviceSnapshot?> EnrichSingleBleDeviceAsync(BluetoothDeviceSnapshot dev, CancellationToken outerCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(1800);
        var ct = cts.Token;

        BluetoothLEDevice? bleDev = null;
        try
        {
            if (!string.IsNullOrEmpty(dev.BleDeviceId))
                bleDev = await BluetoothLEDevice.FromIdAsync(dev.BleDeviceId).AsTask(ct).ConfigureAwait(false);
            else if (dev.RawBluetoothAddress != 0)
                bleDev = await BluetoothLEDevice.FromBluetoothAddressAsync(dev.RawBluetoothAddress).AsTask(ct).ConfigureAwait(false);

            if (bleDev is null || bleDev.ConnectionStatus != BluetoothConnectionStatus.Connected)
                return null;

            int? batPct = dev.BatteryPercent;
            bool isCharging = dev.IsCharging;
            string manufacturer = dev.Manufacturer;
            string model = dev.ModelName;
            string firmware = dev.FirmwareVersion;
            string hardware = dev.HardwareVersion;
            var cells = new List<BluetoothBatteryCell>(dev.BatteryCells);
            bool changed = false;

            // 1. Read GATT Battery Service (0x180F)
            var batSvcRes = await bleDev.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Cached)
                .AsTask(ct).ConfigureAwait(false);
            if (batSvcRes.Status == GattCommunicationStatus.Success && batSvcRes.Services.Count > 0)
            {
                var foundCells = new List<BluetoothBatteryCell>();
                int svcIndex = 0;
                foreach (var svc in batSvcRes.Services)
                {
                    using (svc)
                    {
                        svcIndex++;
                        int? svcPct = null;
                        bool? svcChg = null;

                        var charsRes = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(ct).ConfigureAwait(false);
                        if (charsRes.Status != GattCommunicationStatus.Success) continue;

                        foreach (var ch in charsRes.Characteristics)
                        {
                            if (ct.IsCancellationRequested) break;
                            if (ch.Uuid == CharBatteryLevelUuid)
                            {
                                var read = await ch.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
                                if (read.Status == GattCommunicationStatus.Success && read.Value is not null && read.Value.Length >= 1)
                                {
                                    byte v = read.Value.ToArray()[0];
                                    if (v <= 100) svcPct = v;
                                }
                            }
                            else if (ch.Uuid == CharBatteryPowerStateUuid)
                            {
                                var read = await ch.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
                                if (read.Status == GattCommunicationStatus.Success && read.Value is not null)
                                {
                                    var parsedChg = BluetoothDeviceClassifier.ParseGattBatteryPowerStateCharging(read.Value.ToArray());
                                    if (parsedChg.HasValue) svcChg = parsedChg.Value;
                                }
                            }
                            else if (ch.Uuid == CharBatteryLevelStatusUuid)
                            {
                                var read = await ch.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
                                if (read.Status == GattCommunicationStatus.Success && read.Value is not null)
                                {
                                    var (statusPct, statusChg) = BluetoothDeviceClassifier.ParseGattBatteryLevelStatus(read.Value.ToArray());
                                    if (statusPct.HasValue) svcPct ??= statusPct.Value;
                                    if (statusChg.HasValue) svcChg = statusChg.Value;
                                }
                            }
                        }

                        if (svcPct.HasValue)
                        {
                            string lbl = string.IsNullOrWhiteSpace(charsRes.Characteristics.FirstOrDefault()?.UserDescription)
                                ? $"电芯 {svcIndex}"
                                : charsRes.Characteristics.First().UserDescription.Trim();
                            foundCells.Add(new BluetoothBatteryCell(lbl, svcPct.Value, svcChg == true));
                        }
                    }
                }

                if (foundCells.Count > 0)
                {
                    batPct = foundCells[0].Percent;
                    if (foundCells.Any(c => c.IsCharging))
                        isCharging = true;
                    if (foundCells.Count >= 2)
                        cells = foundCells;
                    changed = true;
                }
            }

            // 2. Read GATT Device Information Service (0x180A) for Manufacturer / Model / Firmware / Hardware
            if (string.IsNullOrWhiteSpace(firmware) || string.IsNullOrWhiteSpace(manufacturer))
            {
                var disRes = await bleDev.GetGattServicesForUuidAsync(DisServiceUuid, BluetoothCacheMode.Cached)
                    .AsTask(ct).ConfigureAwait(false);
                if (disRes.Status == GattCommunicationStatus.Success && disRes.Services.Count > 0)
                {
                    using var disSvc = disRes.Services[0];
                    var charsRes = await disSvc.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(ct).ConfigureAwait(false);
                    if (charsRes.Status == GattCommunicationStatus.Success)
                    {
                        foreach (var ch in charsRes.Characteristics)
                        {
                            if (ct.IsCancellationRequested) break;
                            if (ch.Uuid != CharManufacturerUuid && ch.Uuid != CharModelNumberUuid &&
                                ch.Uuid != CharFirmwareRevUuid && ch.Uuid != CharHardwareRevUuid)
                                continue;

                            var read = await ch.ReadValueAsync(BluetoothCacheMode.Cached).AsTask(ct).ConfigureAwait(false);
                            if (read.Status != GattCommunicationStatus.Success || read.Value is null || read.Value.Length == 0)
                                continue;

                            string text = Encoding.UTF8.GetString(read.Value.ToArray()).Trim('\0', ' ', '\r', '\n');
                            if (string.IsNullOrWhiteSpace(text)) continue;

                            if (ch.Uuid == CharManufacturerUuid && string.IsNullOrWhiteSpace(manufacturer))
                            {
                                manufacturer = text;
                                changed = true;
                            }
                            else if (ch.Uuid == CharModelNumberUuid && (string.IsNullOrWhiteSpace(model) || model == dev.Name))
                            {
                                model = text;
                                changed = true;
                            }
                            else if (ch.Uuid == CharFirmwareRevUuid && string.IsNullOrWhiteSpace(firmware))
                            {
                                firmware = text;
                                changed = true;
                            }
                            else if (ch.Uuid == CharHardwareRevUuid && string.IsNullOrWhiteSpace(hardware))
                            {
                                hardware = text;
                                changed = true;
                            }
                        }
                    }
                }
            }

            if (!changed) return null;

            var caps = dev.FriendlyCapabilities.ToList();
            if (batPct.HasValue && !caps.Contains("电量显示"))
                caps.Add("电量显示");

            return dev with
            {
                BatteryPercent = batPct,
                IsCharging = isCharging,
                Manufacturer = manufacturer,
                ModelName = model,
                FirmwareVersion = firmware,
                HardwareVersion = hardware,
                FriendlyCapabilities = caps,
                BatteryCells = cells
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            try { bleDev?.Dispose(); } catch { }
        }
    }

    private static string? DetectBatterySubLabel(string? nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName)) return null;
        if (nodeName.Contains("Left", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("左耳")) return "左耳";
        if (nodeName.Contains("Right", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("右耳")) return "右耳";
        if (nodeName.Contains("Case", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("充电盒")) return "充电盒";
        return null;
    }

    private static string? ExtractMacFromInstanceId(string instId)
    {
        var m = Regex.Match(instId, @"DEV_([0-9A-Fa-f]{12})", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;
        m = Regex.Match(instId, @"_([0-9A-Fa-f]{12})(?:\\|$)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool? ParseChargingFromPnpProps(IReadOnlyDictionary<string, object> props)
    {
        if (props.TryGetValue("System.Devices.BatteryPlusChargingText", out var txtObj) && txtObj is string txt && !string.IsNullOrWhiteSpace(txt))
        {
            if (txt.Contains("Charging", StringComparison.OrdinalIgnoreCase) || txt.Contains("充电", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (props.TryGetValue("System.Devices.BatteryPlusCharging", out var chgObj))
        {
            if (chgObj is bool b) return b;
            if (chgObj is byte u8 && u8 > 100) return true; // Windows BatteryPlusCharging encodes charging flag on high bit in some stacks
        }
        return null;
    }

    private static string? GetStringProp(IReadOnlyDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var v) ? v?.ToString()?.Trim() : null;

    private static string? GetGuidStringProp(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        return v is Guid g ? g.ToString("B") : v.ToString()?.Trim();
    }

    private static bool? GetBoolProp(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        if (v is bool b) return b;
        return bool.TryParse(v.ToString(), out bool parsed) ? parsed : null;
    }

    private static int? GetInt32Prop(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        try { return Convert.ToInt32(v); } catch { return null; }
    }

    private static uint? GetUInt32Prop(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        try { return Convert.ToUInt32(v); } catch { return null; }
    }

    private static ushort? GetUInt16Prop(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        try { return Convert.ToUInt16(v); } catch { return null; }
    }

    private static int? GetBatteryByteProp(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        try
        {
            int val = Convert.ToInt32(v);
            return val is >= 0 and <= 100 ? val : null;
        }
        catch { return null; }
    }

    private static DateTime? GetDateTimeProp(IReadOnlyDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var v) || v is null) return null;
        if (v is DateTimeOffset dto && dto.Year > 1990) return dto.LocalDateTime;
        if (v is DateTime dt && dt.Year > 1990) return dt.ToLocalTime();
        return null;
    }

    private static List<string> GetStringListProp(IReadOnlyDictionary<string, object> props, string key)
    {
        var list = new List<string>();
        if (!props.TryGetValue(key, out var v) || v is null) return list;
        if (v is IEnumerable<string> seq)
        {
            foreach (var item in seq)
                if (!string.IsNullOrWhiteSpace(item)) list.Add(item.Trim());
        }
        else if (v is string s && !string.IsNullOrWhiteSpace(s))
        {
            list.Add(s.Trim());
        }
        return list;
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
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
    IReadOnlyList<string> ServiceHints,
    string? SourceChannel = null,
    string? AepDeviceId = null,
    bool IsAuxiliaryChild = false);

/// <summary>
/// Pure, deterministic 4-tier Bluetooth device classifier, order-independent multi-channel
/// container/MAC deduplicator, and BLE GATT battery/power-state parser (ADR-0007 / ADR-0010).
/// </summary>
public static partial class BluetoothDeviceClassifier
{
    public const string ZeroContainerId = "{00000000-0000-0000-0000-000000000000}";
    public const string LocalMachineContainerId = "{00000000-0000-0000-ffff-ffffffffffff}";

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
        _ => "其他无线外设"
    };

    public static string GetTransportLabel(BluetoothTransportKind kind) => kind switch
    {
        BluetoothTransportKind.Classic => "经典蓝牙",
        BluetoothTransportKind.Ble => "低功耗蓝牙",
        BluetoothTransportKind.DualMode => "双模蓝牙",
        BluetoothTransportKind.UsbWireless24G => "2.4G 无线接收器",
        BluetoothTransportKind.UsbWireless58G => "5.8G 无线接收器",
        BluetoothTransportKind.UsbWirelessNearLink => "星闪无线接收器",
        BluetoothTransportKind.UsbWirelessBolt => "Logi Bolt 无线接收器",
        BluetoothTransportKind.UsbWirelessReceiver => "USB 无线接收器",
        _ => "无线连接"
    };

    public static string GetShortProtocolBadge(BluetoothTransportKind kind) => kind switch
    {
        BluetoothTransportKind.DualMode => "双模蓝牙",
        BluetoothTransportKind.Ble => "低功耗",
        BluetoothTransportKind.Classic => "经典蓝牙",
        BluetoothTransportKind.UsbWireless24G => "2.4G",
        BluetoothTransportKind.UsbWireless58G => "5.8G",
        BluetoothTransportKind.UsbWirelessNearLink => "星闪",
        BluetoothTransportKind.UsbWirelessBolt => "Bolt",
        BluetoothTransportKind.UsbWirelessReceiver => "USB 无线",
        _ => ""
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
        if (hex == "000000000000") return "";
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    public static string? NormalizePeripheralContainerId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().ToLowerInvariant();
        if (!s.StartsWith('{') && Guid.TryParse(s, out var g))
            s = g.ToString("B").ToLowerInvariant();
        if (s.Equals(ZeroContainerId, StringComparison.OrdinalIgnoreCase) ||
            s.Equals(LocalMachineContainerId, StringComparison.OrdinalIgnoreCase))
            return null;
        return s;
    }

    public static bool IsSystemBluetoothInfrastructureNode(string? name, string? nodeId)
    {
        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            string id = nodeId.Trim();
            if (id.StartsWith(@"BTH\MS_", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            string n = name.Trim();
            if (n.Contains("Bluetooth Enumerator", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("蓝牙枚举器", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Bluetooth LE Enumerator", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("蓝牙 LE 枚举器", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("RFCOMM Protocol TDI", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Personal Area Network", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Generic Bluetooth Adapter", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string? ExtractMacFromInstanceId(string? instId)
    {
        if (string.IsNullOrWhiteSpace(instId)) return null;
        var m = DevMacRegex().Match(instId);
        if (m.Success) return m.Groups[1].Value;
        m = AmpUnderscoreMacRegex().Match(instId);
        if (m.Success) return m.Groups[1].Value;
        m = TrailingUnderscoreMacRegex().Match(instId);
        return m.Success ? m.Groups[1].Value : null;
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
            if (cat == 0x0F) return BluetoothDeviceCategory.Keyboard; // Generic HID fallback refined below if needed
            if (cat == 0x25) // Audio Sink
                return app == 0x0941 ? BluetoothDeviceCategory.Speaker : BluetoothDeviceCategory.Headphones;
        }

        // L4: Friendly name & HID/service hints
        if (ContainsAny(lowerName, "xbox", "dualsense", "dualshock", "gamepad", "controller", "pro controller", "joy-con", "8bitdo", "flydigi", "手柄"))
            return BluetoothDeviceCategory.Gamepad;
        if (ContainsAny(lowerName, "mouse", "mx master", "mx anywhere", "g pro", "superlight", "deathadder", "viper", "basilisk", "magic mouse", "pebble", "鼠标"))
            return BluetoothDeviceCategory.Mouse;
        if (ContainsAny(lowerName, "keyboard", "keychron", "hhkb", "mx keys", "nuphy", "magic keyboard", "k380", "k580", "tkl", "azoth", "falchion", "blackwidow", "deathstalker", "apex pro", "键盘"))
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
            if (ContainsAny(joined, "hid-compliant game", "game controller", "游戏控制器"))
                return BluetoothDeviceCategory.Gamepad;
            if (ContainsAny(joined, "hid-compliant mouse", "符合 hid 标准的鼠标", "pointing"))
                return BluetoothDeviceCategory.Mouse;
            if (ContainsAny(joined, "hid keyboard", "hid 键盘", "符合 hid 标准的键盘"))
                return BluetoothDeviceCategory.Keyboard;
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
    /// Order-independent multi-channel deduplicator: merges WinRT AEP, CfgMgr32 PnP (BTHENUM/BTHLE/BTHLEDevice/HID),
    /// and Win32 BluetoothAPIs nodes sharing a normalized MAC or non-local ContainerId into physical peripherals.
    /// Live BatteryPercent / IsCharging / BatteryCells are strictly exposed only when IsConnected is true (ADR-0010).
    /// </summary>
    public static List<BluetoothDeviceSnapshot> MergeRawNodes(IEnumerable<RawBluetoothNode> nodes)
    {
        var buckets = new List<List<RawBluetoothNode>>();
        var macToBucket = new Dictionary<string, List<RawBluetoothNode>>(StringComparer.OrdinalIgnoreCase);
        var cidToBucket = new Dictionary<string, List<RawBluetoothNode>>(StringComparer.OrdinalIgnoreCase);

        foreach (var n in nodes)
        {
            if (IsSystemBluetoothInfrastructureNode(n.Name, n.NodeId))
                continue;

            string normMac = NormalizeMacAddress(n.MacAddress);
            string? normCid = NormalizePeripheralContainerId(n.ContainerId);

            if (string.IsNullOrWhiteSpace(n.Name) && string.IsNullOrEmpty(normMac) && string.IsNullOrEmpty(normCid))
                continue;

            // Auxiliary HID/service nodes without a valid non-local ContainerId or MAC cannot be attributed safely
            if (n.IsAuxiliaryChild && string.IsNullOrEmpty(normMac) && string.IsNullOrEmpty(normCid))
                continue;

            List<RawBluetoothNode>? byMac = !string.IsNullOrEmpty(normMac) && macToBucket.TryGetValue(normMac, out var mb) ? mb : null;
            List<RawBluetoothNode>? byCid = !string.IsNullOrEmpty(normCid) && cidToBucket.TryGetValue(normCid, out var cb) ? cb : null;

            List<RawBluetoothNode> target;
            if (byMac is not null && byCid is not null)
            {
                target = byMac;
                if (!ReferenceEquals(byMac, byCid))
                {
                    target.AddRange(byCid);
                    buckets.Remove(byCid);
                    foreach (var kv in macToBucket.Where(kv => ReferenceEquals(kv.Value, byCid)).Select(kv => kv.Key).ToList())
                        macToBucket[kv] = target;
                    foreach (var kv in cidToBucket.Where(kv => ReferenceEquals(kv.Value, byCid)).Select(kv => kv.Key).ToList())
                        cidToBucket[kv] = target;
                }
            }
            else if (byMac is not null)
            {
                target = byMac;
            }
            else if (byCid is not null)
            {
                target = byCid;
            }
            else
            {
                target = new List<RawBluetoothNode>();
                buckets.Add(target);
            }

            target.Add(n);
            if (!string.IsNullOrEmpty(normMac)) macToBucket[normMac] = target;
            if (!string.IsNullOrEmpty(normCid)) cidToBucket[normCid] = target;
        }

        var results = new List<BluetoothDeviceSnapshot>(buckets.Count);
        foreach (var list in buckets)
        {
            string bestName = PickCleanDeviceName(list);
            if (string.IsNullOrWhiteSpace(bestName)) continue;

            string mac = list.Select(x => NormalizeMacAddress(x.MacAddress)).FirstOrDefault(m => !string.IsNullOrEmpty(m)) ?? "";
            string? firstCid = list.Select(x => NormalizePeripheralContainerId(x.ContainerId)).FirstOrDefault(c => !string.IsNullOrEmpty(c));
            string stableId = !string.IsNullOrEmpty(mac)
                ? $"mac:{mac}"
                : (!string.IsNullOrEmpty(firstCid) ? $"cid:{firstCid}" : $"id:{list[0].NodeId}");

            bool hasBle = list.Any(x => x.IsBle);
            bool hasClassic = list.Any(x => x.IsClassic);
            var transport = (hasBle, hasClassic) switch
            {
                (true, true) => BluetoothTransportKind.DualMode,
                (true, false) => BluetoothTransportKind.Ble,
                (false, true) => BluetoothTransportKind.Classic,
                _ => BluetoothTransportKind.Unknown
            };

            string manufacturer = list.Select(x => CleanOptionalValue(x.Manufacturer)).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            string model = list.Select(x => CleanOptionalValue(x.ModelName)).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            var authoritativeNodes = list.Where(IsAuthoritativeLinkNode).ToList();
            bool connected = authoritativeNodes.Count > 0
                ? authoritativeNodes.Any(x => x.IsConnected)
                : list.Any(x => x.IsConnected);
            bool paired = list.Any(x => x.IsPaired) || connected;
            uint? cod = list.Select(x => x.ClassOfDevice).FirstOrDefault(c => c.HasValue && c.Value != 0);
            ushort? appearance = list.Select(x => x.BleAppearance).FirstOrDefault(a => a.HasValue && a.Value != 0);
            int? signal = list.Select(x => x.SignalDbm).FirstOrDefault(s => s.HasValue && s.Value != 0);
            DateTime? lastConn = list.Where(x => x.LastConnectedLocal.HasValue).Select(x => x.LastConnectedLocal!.Value).DefaultIfEmpty().Max();
            if (lastConn == default(DateTime)) lastConn = null;

            var allCats = list.SelectMany(x => x.ContainerCategories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var allHints = list.SelectMany(x => x.ServiceHints).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var sources = list
                .Select(x => x.SourceChannel)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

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

            int? rawBattery = batteryNodes.Count > 0 ? batteryNodes[0].BatteryPercent : null;
            int? liveBattery = connected ? rawBattery : null;
            bool isCharging = connected && list.Any(x => x.IsCharging == true);
            var liveCells = connected ? cells : new List<BluetoothBatteryCell>();
            string batSource = liveBattery.HasValue ? "PnP" : "";

            var friendlyCaps = BuildFriendlyCapabilities(category, allHints, rawBattery.HasValue);

            string? bleId = list
                .SelectMany(x => new[] { x.AepDeviceId, x.NodeId })
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id) && id!.StartsWith("BluetoothLE#", StringComparison.OrdinalIgnoreCase));
            string? classicId = list
                .SelectMany(x => new[] { x.AepDeviceId, x.NodeId })
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id) && id!.StartsWith("Bluetooth#", StringComparison.OrdinalIgnoreCase));

            results.Add(new BluetoothDeviceSnapshot
            {
                Id = stableId,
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
                ConnectionState = connected ? WirelessConnectionState.Connected : WirelessConnectionState.Offline,
                IsPaired = paired,
                BatteryPercent = liveBattery,
                LastKnownBatteryPercent = rawBattery,
                IsCharging = isCharging,
                BatterySource = batSource,
                DiscoverySources = sources,
                SignalStrengthDbm = connected ? signal : null,
                SignalLabel = connected ? FormatSignalLabel(signal) : "",
                LastConnectedLocal = lastConn,
                FriendlyCapabilities = friendlyCaps,
                BatteryCells = liveCells
            });
        }

        return results
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.BatteryPercent.HasValue)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsAuthoritativeLinkNode(RawBluetoothNode node) =>
        !node.IsAuxiliaryChild ||
        string.Equals(node.SourceChannel, "WinRT-BLE-AEP", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(node.SourceChannel, "WinRT-Classic-AEP", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(node.SourceChannel, "Win32-BluetoothAPIs", StringComparison.OrdinalIgnoreCase);

    private static string PickCleanDeviceName(List<RawBluetoothNode> list)
    {
        static bool IsProfileOrGenericNoise(string s) =>
            s.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Avrcp", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Bluetooth LE Device", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Bluetooth LE Generic", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Generic Attribute", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Generic Access", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Device Information Service", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Battery Service", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("HID-compliant", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("符合 HID 标准", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("HID Keyboard Device", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("HID 键盘设备", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Bluetooth Low Energy GATT", StringComparison.OrdinalIgnoreCase) ||
            (s.Contains("Service", StringComparison.OrdinalIgnoreCase) && s.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

        // 1. Strongly prefer clean names from primary (non-auxiliary) nodes
        string? primaryClean = list
            .Where(x => !x.IsAuxiliaryChild)
            .Select(x => x.Name?.Trim() ?? "")
            .Where(s => !string.IsNullOrWhiteSpace(s) && !IsProfileOrGenericNoise(s))
            .OrderBy(s => s.StartsWith("LE-", StringComparison.OrdinalIgnoreCase) || s.StartsWith("LE_", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(s => s.Length)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(primaryClean))
            return primaryClean;

        // 2. Clean name from any node
        string? anyClean = list
            .Select(x => x.Name?.Trim() ?? "")
            .Where(s => !string.IsNullOrWhiteSpace(s) && !IsProfileOrGenericNoise(s))
            .OrderBy(s => s.Length)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(anyClean))
            return anyClean;

        // 3. Fallback: strip profile suffixes from primary node first, then any node
        string fallback = list
            .OrderBy(x => x.IsAuxiliaryChild ? 1 : 0)
            .Select(x => x.Name?.Trim() ?? "")
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
        return ProfileSuffixRegex().Replace(fallback, "").Trim();
    }

    private static string CleanOptionalValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)) return "Microsoft";
        if (s.Equals("Generic", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("(Standard system devices)", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("(标准系统设备)", StringComparison.OrdinalIgnoreCase))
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
        else if (category is BluetoothDeviceCategory.Mouse or BluetoothDeviceCategory.Keyboard || all.Contains("hid") || all.Contains("hogp") || all.Contains("00001812") || all.Contains("00001124"))
            Add("键鼠输入");
        if (hasBattery || all.Contains("battery") || all.Contains("180f"))
            Add("电量显示");

        if (tags.Count == 0)
            Add("无线连接");
        return tags;
    }

    [GeneratedRegex(@"[^0-9A-Fa-f]")]
    private static partial Regex NonHexRegex();

    [GeneratedRegex(@"DEV_([0-9A-Fa-f]{12})", RegexOptions.IgnoreCase)]
    private static partial Regex DevMacRegex();

    [GeneratedRegex(@"&([0-9A-Fa-f]{12})_", RegexOptions.IgnoreCase)]
    private static partial Regex AmpUnderscoreMacRegex();

    [GeneratedRegex(@"_([0-9A-Fa-f]{12})(?:\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingUnderscoreMacRegex();

    [GeneratedRegex(@"\s*(Hands-Free.*|Stereo|Avrcp.*|AG Audio)$", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileSuffixRegex();
}

/// <summary>
/// Session-1 Non-Blocking Multi-Channel Bluetooth Device Observer (ADR-0007 / ADR-0010):
/// - Stage 1: Independent-timeout parallel collection across:
///     1. Win32 Native CfgMgr32 PnP (BTHENUM / BTHLE / BTHLEDevice / Bluetooth HID children)
///     2. Win32 BluetoothAPIs.dll (Classic paired/connected records + active radio handles)
///     3. WinRT AEP (Classic &amp; BLE Association Endpoints)
///   plus 4-tier adapter power-state resolution and privacy-sanitized diagnostics.
/// - Stage 2: Concurrency-capped (max 2) async BLE GATT enrichment ONLY for connected BLE devices
///   (hard timeout 1.8s per device, Cached -> Uncached fallback, preserving PnP battery on HID AccessDenied).
/// </summary>
public sealed class BluetoothDeviceService
{
    private const string PropBatteryLevel = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const string PropBtAddress = "{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 1";
    private const string PropBtLastConnected = "{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 5";
    private const string PropBtCod = "{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 10";

    private const string BleHidServiceGuid = "{00001812-0000-1000-8000-00805f9b34fb}";
    private const string ClassicHidServiceGuid = "{00001124-0000-1000-8000-00805f9b34fb}";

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
        "System.DeviceInterface.Bluetooth.DeviceAddress",
        PropBatteryLevel,
        PropBtAddress,
        PropBtLastConnected,
        PropBtCod
    };

    private static long _lastErrorLogTick;
    private readonly UsbWirelessReceiverService _usbService = new();

    public Task<BluetoothSnapshot> CaptureFastSnapshotAsync(CancellationToken ct = default) =>
        CaptureFastSnapshotAsync(usbOverrides: null, ct);

    public async Task<BluetoothSnapshot> CaptureFastSnapshotAsync(
        WirelessUsbOverrideSettings? usbOverrides,
        CancellationToken ct = default)
    {
        // All channels run in parallel with independent bounded timeouts so one slow WinRT call never starves fast Win32 channels.
        var adapterTask = ProbeAdapterStateAsync(ct);
        var pnpTask = Task.Run(() => QueryCfgMgrPnpBluetoothNodes(ct), ct);
        var win32ClassicTask = Task.Run(() => QueryWin32ClassicBluetoothNodes(ct), ct);
        var usbL1Task = Task.Run(() => _usbService.CaptureFastL1Snapshot(usbOverrides, ct), ct);
        var aepClassicTask = QueryAepNodesWithIndependentTimeoutAsync(
            "WinRT-Classic-AEP",
            BluetoothDevice.GetDeviceSelectorFromPairingState(true),
            isBle: false,
            timeoutMs: 2500,
            ct);
        var aepBleTask = QueryAepNodesWithIndependentTimeoutAsync(
            "WinRT-BLE-AEP",
            BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
            isBle: true,
            timeoutMs: 2500,
            ct);

        try
        {
            await Task.WhenAll(adapterTask, pnpTask, win32ClassicTask, usbL1Task, aepClassicTask, aepBleTask).ConfigureAwait(false);
        }
        catch { }

        var (hasAdapter, btOn, adapterName, adapterSource) = adapterTask.Status == TaskStatus.RanToCompletion
            ? adapterTask.Result
            : (false, false, "", "ProbeTimeout");

        var rawNodes = new List<RawBluetoothNode>();
        var channelDiags = new List<BluetoothChannelDiagnostic>(5);

        void CollectChannel(Task<(List<RawBluetoothNode> Nodes, BluetoothChannelDiagnostic Diag)> task, string fallbackName)
        {
            if (task.Status == TaskStatus.RanToCompletion)
            {
                rawNodes.AddRange(task.Result.Nodes);
                channelDiags.Add(task.Result.Diag);
            }
            else
            {
                string err = task.Exception?.GetBaseException().Message ?? task.Status.ToString();
                channelDiags.Add(new BluetoothChannelDiagnostic(fallbackName, false, 0, 0, err));
            }
        }

        CollectChannel(pnpTask, "Win32-CfgMgr32-PnP");
        CollectChannel(win32ClassicTask, "Win32-BluetoothAPIs");
        CollectChannel(aepClassicTask, "WinRT-Classic-AEP");
        CollectChannel(aepBleTask, "WinRT-BLE-AEP");

        var mergedBt = BluetoothDeviceClassifier.MergeRawNodes(rawNodes);

        // Reconcile Bluetooth adapter state using Bluetooth peripherals ONLY (never USB wireless receivers!)
        if (mergedBt.Any(d => d.IsConnected))
        {
            hasAdapter = true;
            if (!btOn)
            {
                btOn = true;
                adapterSource = string.IsNullOrEmpty(adapterSource)
                    ? "ConnectedDeviceInference"
                    : $"{adapterSource}+ConnectedDeviceInference";
            }
        }
        else if (!hasAdapter && mergedBt.Count > 0)
        {
            hasAdapter = true;
            if (string.IsNullOrEmpty(adapterSource))
                adapterSource = "PairedRecordInference";
        }

        var usbDevices = new List<BluetoothDeviceSnapshot>();
        var usbCandidates = new List<ExternalUsbDeviceCandidate>();
        int usbReceiverCount = 0;
        bool hasPhysicalXboxAdapter = false;
        bool hasActiveXboxAdapterChildren = false;
        IReadOnlyList<UsbWirelessReceiverService.XboxBluetoothBatteryHint>? xboxBtBatteryHints = null;
        if (usbL1Task.Status == TaskStatus.RanToCompletion)
        {
            usbDevices = usbL1Task.Result.Devices;
            usbCandidates = usbL1Task.Result.ExternalCandidates;
            usbReceiverCount = usbL1Task.Result.PhysicalReceiverCount;
            hasPhysicalXboxAdapter = usbL1Task.Result.HasPhysicalXboxWirelessAdapter;
            hasActiveXboxAdapterChildren = usbL1Task.Result.HasActiveXboxAdapterChildren;
            xboxBtBatteryHints = usbL1Task.Result.XboxBluetoothBatteryHints;
            channelDiags.Add(usbL1Task.Result.Diagnostic);
        }
        else
        {
            string err = usbL1Task.Exception?.GetBaseException().Message ?? usbL1Task.Status.ToString();
            channelDiags.Add(new BluetoothChannelDiagnostic("Win32-USB-Wireless-L1", false, 0, 0, err));
        }

        // Prevent Bluetooth-connected Xbox controllers from being duplicated as fake 2.4G entries,
        // and borrow WGI/XInput battery telemetry when the Bluetooth stack did not report one.
        (mergedBt, usbDevices, usbReceiverCount) = ReconcileBluetoothAndXInputGamepads(
            mergedBt,
            usbDevices,
            usbReceiverCount,
            hasPhysicalXboxAdapter,
            hasActiveXboxAdapterChildren,
            xboxBtBatteryHints);

        // Cross-bus non-merging (ADR-0011 Q8): keep Bluetooth and USB wireless receiver entries distinct
        var combined = SortUnifiedDevices(mergedBt.Concat(usbDevices));

        string resolvedAdapterName = string.IsNullOrWhiteSpace(adapterName)
            ? (hasAdapter ? "本机蓝牙适配器" : "未检测到蓝牙模块")
            : adapterName;

        var diagSummary = BuildSanitizedDiagnostics(
            hasAdapter,
            btOn,
            resolvedAdapterName,
            adapterSource,
            usbReceiverCount,
            combined,
            channelDiags);

        return new BluetoothSnapshot
        {
            HasBluetoothAdapter = hasAdapter,
            IsBluetoothEnabled = btOn,
            AdapterName = resolvedAdapterName,
            UsbReceiverCount = usbReceiverCount,
            UpdatedAtLocal = DateTime.Now,
            Devices = combined,
            ExternalUsbCandidates = usbCandidates,
            Diagnostics = diagSummary
        };
    }

    public static List<BluetoothDeviceSnapshot> SortUnifiedDevices(IEnumerable<BluetoothDeviceSnapshot> devices) =>
        devices
            .OrderByDescending(d => d.EffectiveConnectionState == WirelessConnectionState.Connected)
            .ThenByDescending(d => d.EffectiveConnectionState == WirelessConnectionState.ReceiverPresent)
            .ThenByDescending(d => d.BatteryPercent.HasValue)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static bool IsLiveXboxWirelessId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        (id.StartsWith("xinput:", StringComparison.OrdinalIgnoreCase) ||
         id.StartsWith("xbox:24g:", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reconciles Bluetooth gamepads with WGI/XInput wireless Xbox snapshots:
    /// 1. Borrows WGI battery telemetry for connected Bluetooth Xbox controllers when PnP/BLE GATT lacked a reading.
    /// 2. When no active 2.4G Xbox Wireless Adapter controller child is present, suppresses duplicate fake 2.4G XInput
    ///    entries spawned by Windows for Bluetooth-connected controllers.
    /// </summary>
    public static (List<BluetoothDeviceSnapshot> BluetoothDevices, List<BluetoothDeviceSnapshot> UsbDevices, int ReceiverCount)
        ReconcileBluetoothAndXInputGamepads(
            List<BluetoothDeviceSnapshot> bluetoothDevices,
            List<BluetoothDeviceSnapshot> usbDevices,
            int receiverCount,
            bool hasPhysicalXboxAdapter,
            bool? hasActiveXboxAdapterChildren = null,
            IReadOnlyList<UsbWirelessReceiverService.XboxBluetoothBatteryHint>? xboxBtBatteryHints = null)
    {
        var updatedBt = bluetoothDevices.ToList();
        var connectedBtIndices = new List<int>();
        for (int i = 0; i < updatedBt.Count; i++)
        {
            var bt = updatedBt[i];
            if (bt.IsConnected && bt.Category == BluetoothDeviceCategory.Gamepad)
                connectedBtIndices.Add(i);
        }

        // Supplement connected Bluetooth Xbox gamepads with WGI Bluetooth battery telemetry when missing
        if (connectedBtIndices.Count > 0 && xboxBtBatteryHints is { Count: > 0 })
        {
            int hintCursor = 0;
            foreach (int btIdx in connectedBtIndices)
            {
                if (hintCursor >= xboxBtBatteryHints.Count)
                    break;
                var btDev = updatedBt[btIdx];
                if (btDev.BatteryPercent.HasValue)
                    continue;
                var hint = xboxBtBatteryHints[hintCursor++];
                if (!hint.BatteryPercent.HasValue)
                    continue;

                var caps = btDev.FriendlyCapabilities.ToList();
                if (!caps.Contains("电量显示"))
                    caps.Add("电量显示");

                updatedBt[btIdx] = btDev with
                {
                    BatteryPercent = hint.BatteryPercent,
                    LastKnownBatteryPercent = hint.BatteryPercent,
                    IsCharging = hint.IsCharging,
                    BatterySource = string.IsNullOrEmpty(btDev.BatterySource) ? hint.SourceTag : btDev.BatterySource,
                    FriendlyCapabilities = caps
                };
            }
        }

        bool allowAdapter24G = hasActiveXboxAdapterChildren ?? hasPhysicalXboxAdapter;
        if (allowAdapter24G)
            return (updatedBt, usbDevices, receiverCount);

        var xinputEntries = usbDevices
            .Where(d => IsLiveXboxWirelessId(d.Id))
            .ToList();
        if (xinputEntries.Count == 0 || connectedBtIndices.Count == 0)
            return (updatedBt, usbDevices, receiverCount);

        var updatedUsb = usbDevices.ToList();
        int removeQuota = Math.Min(connectedBtIndices.Count, xinputEntries.Count);

        for (int k = 0; k < removeQuota; k++)
        {
            var xEntry = xinputEntries[k];
            int btIdx = connectedBtIndices[k];
            var btDev = updatedBt[btIdx];

            if (!btDev.BatteryPercent.HasValue && xEntry.BatteryPercent.HasValue)
            {
                var caps = btDev.FriendlyCapabilities.ToList();
                if (!caps.Contains("电量显示"))
                    caps.Add("电量显示");

                updatedBt[btIdx] = btDev with
                {
                    BatteryPercent = xEntry.BatteryPercent,
                    LastKnownBatteryPercent = xEntry.BatteryPercent,
                    IsCharging = xEntry.IsCharging,
                    BatterySource = string.IsNullOrEmpty(btDev.BatterySource)
                        ? (string.IsNullOrEmpty(xEntry.BatterySource) ? "Xbox XInput" : xEntry.BatterySource)
                        : btDev.BatterySource,
                    FriendlyCapabilities = caps
                };
            }

            if (updatedUsb.Remove(xEntry))
                receiverCount = Math.Max(0, receiverCount - 1);
        }

        return (updatedBt, updatedUsb, receiverCount);
    }

    /// <summary>
    /// Preserves prior Stage 2 enrichment (USB L2 multi-slot/live states AND connected BLE GATT battery/metadata)
    /// during Stage 1 lightweight refreshes without resurrecting unplugged receivers or disconnected Bluetooth devices.
    /// Fresh Stage 1 XInput and L1 standard HID PowerPage readings are always accepted directly.
    /// </summary>
    public static List<BluetoothDeviceSnapshot> MergeWithPriorUsbEnrichment(
        IReadOnlyList<BluetoothDeviceSnapshot> freshDevices,
        IReadOnlyList<BluetoothDeviceSnapshot> previousDevices)
    {
        if (previousDevices.Count == 0)
            return SortUnifiedDevices(freshDevices);

        var prevUsb = previousDevices.Where(d => d.IsUsbWireless).ToList();
        var prevBtById = previousDevices
            .Where(d => !d.IsUsbWireless && d.IsConnected)
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var merged = new List<BluetoothDeviceSnapshot>(freshDevices.Count);
        foreach (var fresh in freshDevices)
        {
            if (!fresh.IsUsbWireless)
            {
                if (fresh.IsConnected &&
                    prevBtById.TryGetValue(fresh.Id, out var priorBt))
                {
                    var carried = fresh;
                    if (!carried.BatteryPercent.HasValue && priorBt.BatteryPercent.HasValue)
                    {
                        carried = carried with
                        {
                            BatteryPercent = priorBt.BatteryPercent,
                            LastKnownBatteryPercent = priorBt.LastKnownBatteryPercent ?? priorBt.BatteryPercent,
                            IsCharging = priorBt.IsCharging,
                            BatterySource = string.IsNullOrEmpty(carried.BatterySource) ? priorBt.BatterySource : carried.BatterySource
                        };
                    }
                    if (carried.BatteryCells.Count == 0 && priorBt.BatteryCells.Count > 0)
                        carried = carried with { BatteryCells = priorBt.BatteryCells };
                    if (string.IsNullOrEmpty(carried.FirmwareVersion) && !string.IsNullOrEmpty(priorBt.FirmwareVersion))
                        carried = carried with { FirmwareVersion = priorBt.FirmwareVersion };
                    if (string.IsNullOrEmpty(carried.HardwareVersion) && !string.IsNullOrEmpty(priorBt.HardwareVersion))
                        carried = carried with { HardwareVersion = priorBt.HardwareVersion };
                    merged.Add(carried);
                    continue;
                }

                merged.Add(fresh);
                continue;
            }

            // Stage 1 WGI/XInput always yields live state; never freeze it behind stale prior snapshots
            if (IsLiveXboxWirelessId(fresh.Id))
            {
                if (!fresh.BatteryPercent.HasValue)
                {
                    var priorXbox = prevUsb.FirstOrDefault(p => p.Id.Equals(fresh.Id, StringComparison.OrdinalIgnoreCase));
                    if (priorXbox is { BatteryPercent: not null })
                    {
                        merged.Add(fresh with
                        {
                            BatteryPercent = priorXbox.BatteryPercent,
                            LastKnownBatteryPercent = priorXbox.BatteryPercent,
                            IsCharging = priorXbox.IsCharging,
                            BatterySource = string.IsNullOrEmpty(fresh.BatterySource) ? priorXbox.BatterySource : fresh.BatterySource
                        });
                        continue;
                    }
                }
                merged.Add(fresh);
                continue;
            }

            if (prevUsb.Count == 0)
            {
                merged.Add(fresh);
                continue;
            }

            string slotPrefix = fresh.Id + ":slot";
            var priorForReceiver = prevUsb.Where(p =>
                p.Id.Equals(fresh.Id, StringComparison.OrdinalIgnoreCase) ||
                p.Id.StartsWith(slotPrefix, StringComparison.OrdinalIgnoreCase)).ToList();

            bool hasStage2Enrichment = priorForReceiver.Any(p =>
                p.Id.StartsWith(slotPrefix, StringComparison.OrdinalIgnoreCase) ||
                p.EffectiveConnectionState != WirelessConnectionState.ReceiverPresent ||
                (!string.IsNullOrEmpty(p.BatterySource) &&
                 !p.BatterySource.Equals("USB-PnP", StringComparison.OrdinalIgnoreCase) &&
                 !p.BatterySource.Equals("HID-PowerPage", StringComparison.OrdinalIgnoreCase)));

            if (hasStage2Enrichment)
                merged.AddRange(priorForReceiver);
            else
                merged.Add(fresh);
        }

        return SortUnifiedDevices(merged);
    }

    /// <summary>
    /// Stage 2 (USB L2): Runs allowlisted vendor protocol probes on detected USB wireless receivers.
    /// Independent of Bluetooth radio power state; may expand 1 multi-slot receiver into N peripherals.
    /// When forceFullProbe is false (event-driven debounce / settle retries), recently healthy L2 receivers
    /// are carried forward from priorDevices without redundant HID writes.
    /// </summary>
    public async Task<List<BluetoothDeviceSnapshot>> EnrichUsbWirelessDevicesAsync(
        IReadOnlyList<BluetoothDeviceSnapshot> allDevices,
        CancellationToken ct = default,
        IReadOnlyList<BluetoothDeviceSnapshot>? priorDevices = null,
        bool forceFullProbe = true)
    {
        var usbOnly = allDevices.Where(d => d.IsUsbWireless).ToList();
        if (usbOnly.Count == 0)
            return allDevices.ToList();

        var enrichedUsb = await _usbService
            .EnrichUsbWirelessDevicesAsync(usbOnly, ct, priorDevices, forceFullProbe)
            .ConfigureAwait(false);
        var btOnly = allDevices.Where(d => !d.IsUsbWireless);
        return SortUnifiedDevices(btOnly.Concat(enrichedUsb));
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
            .Where(d => !d.IsUsbWireless && d.IsConnected && (!string.IsNullOrEmpty(d.BleDeviceId) || (d.RawBluetoothAddress != 0 && d.Transport != BluetoothTransportKind.Classic)))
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
            catch (Exception ex)
            {
                LogBluetoothWarning($"BLE-GATT enrich failed ({dev.Category}): {ex.GetType().Name}: {ex.Message}");
            }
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
            var access = await Radio.RequestAccessAsync().AsTask().ConfigureAwait(false);
            if (access != RadioAccessStatus.Allowed)
            {
                LogBluetoothWarning($"SetBluetoothRadioEnabledAsync({enable}) denied by OS RadioAccessStatus={access}");
                return false;
            }

            var radios = await Radio.GetRadiosAsync().AsTask().ConfigureAwait(false);
            var btRadios = radios.Where(r => r.Kind == RadioKind.Bluetooth).ToList();
            if (btRadios.Count == 0)
            {
                try
                {
                    var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask().ConfigureAwait(false);
                    var r = adapter is not null ? await adapter.GetRadioAsync().AsTask().ConfigureAwait(false) : null;
                    if (r is not null) btRadios.Add(r);
                }
                catch { }
            }
            if (btRadios.Count == 0) return false;

            bool anyOk = false;
            foreach (var bt in btRadios)
            {
                var res = await bt.SetStateAsync(enable ? RadioState.On : RadioState.Off).AsTask().ConfigureAwait(false);
                if (res == RadioAccessStatus.Allowed) anyOk = true;
            }
            return anyOk;
        }
        catch (Exception ex)
        {
            LogBluetoothWarning($"SetBluetoothRadioEnabledAsync({enable}) failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static async Task<(bool HasAdapter, bool IsOn, string AdapterName, string Source)> ProbeAdapterStateAsync(CancellationToken outerCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(2000);
        var ct = cts.Token;

        bool hasAdapter = false;
        bool isOn = false;
        string name = "";
        string source = "None";

        // 1. WinRT Radio API (prefer any Bluetooth radio currently On when multiple adapters exist)
        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask(ct).ConfigureAwait(false);
            var btRadios = radios.Where(r => r.Kind == RadioKind.Bluetooth).ToList();
            if (btRadios.Count > 0)
            {
                var best = btRadios.FirstOrDefault(r => r.State == RadioState.On) ?? btRadios[0];
                hasAdapter = true;
                isOn = best.State == RadioState.On;
                name = CleanAdapterName(best.Name);
                source = $"WinRT-Radio({best.State})";
            }
        }
        catch (Exception ex)
        {
            LogBluetoothWarning($"ProbeAdapter WinRT Radio failed: {ex.GetType().Name}: {ex.Message}");
        }

        // 2. WinRT BluetoothAdapter.GetDefaultAsync (covers cases where Radio.GetRadiosAsync returned empty or off)
        if (!isOn)
        {
            try
            {
                var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct).ConfigureAwait(false);
                if (adapter is not null)
                {
                    hasAdapter = true;
                    Radio? r = null;
                    try { r = await adapter.GetRadioAsync().AsTask(ct).ConfigureAwait(false); } catch { }
                    if (r is not null)
                    {
                        if (r.State == RadioState.On)
                        {
                            isOn = true;
                            source = "WinRT-BluetoothAdapter(On)";
                        }
                        else if (source == "None")
                        {
                            source = $"WinRT-BluetoothAdapter({r.State})";
                        }
                        if (string.IsNullOrWhiteSpace(name))
                            name = CleanAdapterName(r.Name);
                    }
                    else if (adapter.BluetoothAddress != 0)
                    {
                        isOn = true;
                        source = "WinRT-BluetoothAdapter(AddressActive)";
                    }
                }
            }
            catch (Exception ex)
            {
                LogBluetoothWarning($"ProbeAdapter BluetoothAdapter.GetDefaultAsync failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 3. Win32 BluetoothAPIs.dll BluetoothFindFirstRadio (bypasses WinRT privacy/elevation quirks; succeeds ONLY for active enabled radios!)
        if (!isOn || string.IsNullOrWhiteSpace(name))
        {
            try
            {
                var (win32Found, win32Name) = Win32BluetoothNative.ProbeActiveRadio();
                if (win32Found)
                {
                    hasAdapter = true;
                    isOn = true;
                    if (source == "None" || !source.Contains("On", StringComparison.OrdinalIgnoreCase))
                        source = "Win32-BluetoothFindFirstRadio";
                    if (string.IsNullOrWhiteSpace(name) || name.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
                        name = CleanAdapterName(win32Name);
                }
            }
            catch (Exception ex)
            {
                LogBluetoothWarning($"ProbeAdapter Win32 BluetoothFindFirstRadio failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 4. PnP Bluetooth class adapter discovery for friendly hardware name (e.g. Intel Wireless Bluetooth)
        if (!hasAdapter || string.IsNullOrWhiteSpace(name) || name.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                const string aqs = "System.Devices.ClassGuid:=\"{E0CBF06C-CD8B-4647-BB8A-263B43F0F974}\"";
                var infos = await DeviceInformation.FindAllAsync(aqs, new[] { "System.Devices.DeviceInstanceId", "System.Devices.Present" }, DeviceInformationKind.Device)
                    .AsTask(ct).ConfigureAwait(false);

                var candidates = infos.Where(i =>
                    !string.IsNullOrWhiteSpace(i.Name) &&
                    !i.Name.Contains("Enumerator", StringComparison.OrdinalIgnoreCase) &&
                    !i.Name.Contains("枚举器", StringComparison.OrdinalIgnoreCase) &&
                    !i.Name.Contains("RFCOMM", StringComparison.OrdinalIgnoreCase) &&
                    !i.Name.Contains("协议", StringComparison.OrdinalIgnoreCase) &&
                    (i.Name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) || i.Name.Contains("蓝牙", StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                var radioDev = candidates.FirstOrDefault(i => GetBoolProp(i.Properties, "System.Devices.Present") == true)
                    ?? candidates.FirstOrDefault();

                if (radioDev is not null)
                {
                    hasAdapter = true;
                    if (source == "None") source = "PnP-BluetoothClass";
                    if (string.IsNullOrWhiteSpace(name) || name.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
                        name = CleanAdapterName(radioDev.Name);
                }
            }
            catch { }
        }

        return (hasAdapter, isOn, name, source);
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

    private static async Task<(List<RawBluetoothNode> Nodes, BluetoothChannelDiagnostic Diag)> QueryAepNodesWithIndependentTimeoutAsync(
        string channelName,
        string selector,
        bool isBle,
        int timeoutMs,
        CancellationToken outerCt)
    {
        var sw = Stopwatch.StartNew();
        var nodes = new List<RawBluetoothNode>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        cts.CancelAfter(timeoutMs);
        var ct = cts.Token;

        try
        {
            var found = await DeviceInformation.FindAllAsync(selector, AepProps, DeviceInformationKind.AssociationEndpoint)
                .AsTask(ct).ConfigureAwait(false);
            foreach (var info in found)
            {
                if (ct.IsCancellationRequested) break;
                var props = info.Properties;
                string? addr = GetStringProp(props, "System.Devices.Aep.DeviceAddress")
                    ?? GetStringProp(props, "System.DeviceInterface.Bluetooth.DeviceAddress")
                    ?? GetStringProp(props, PropBtAddress);
                bool isConn = GetBoolProp(props, "System.Devices.Aep.IsConnected") ?? false;
                bool isPaired = GetBoolProp(props, "System.Devices.Aep.IsPaired") ?? true;
                string? containerId = GetGuidStringProp(props, "System.Devices.Aep.ContainerId")
                    ?? GetGuidStringProp(props, "System.Devices.ContainerId");
                string? mfg = GetStringProp(props, "System.Devices.Manufacturer");
                string? model = GetStringProp(props, "System.Devices.ModelName")
                    ?? GetStringProp(props, "System.Devices.ModelNumber");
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
                    ServiceHints: Array.Empty<string>(),
                    SourceChannel: channelName,
                    AepDeviceId: info.Id,
                    IsAuxiliaryChild: false));
            }

            return (nodes, new BluetoothChannelDiagnostic(channelName, true, sw.ElapsedMilliseconds, nodes.Count));
        }
        catch (OperationCanceledException)
        {
            string msg = outerCt.IsCancellationRequested ? "Cancelled" : $"Timeout({timeoutMs}ms)";
            LogBluetoothWarning($"{channelName} {msg}");
            return (nodes, new BluetoothChannelDiagnostic(channelName, false, sw.ElapsedMilliseconds, nodes.Count, msg));
        }
        catch (Exception ex)
        {
            string msg = $"{ex.GetType().Name}: {ex.Message}";
            LogBluetoothWarning($"{channelName} failed: {msg}");
            return (nodes, new BluetoothChannelDiagnostic(channelName, false, sw.ElapsedMilliseconds, nodes.Count, msg));
        }
    }

    /// <summary>
    /// Win32 CfgMgr32 native PnP Bluetooth enumerator (replaces broken WinRT AQS System.Devices.EnumeratorName).
    /// Reads BTHENUM, BTHLE, BTHLEDevice, and Bluetooth HID children ({00001812} / {00001124}) directly
    /// from the kernel PnP manager in &lt;10ms with full DEVPKEY battery, connection, and presence properties.
    /// </summary>
    private static (List<RawBluetoothNode> Nodes, BluetoothChannelDiagnostic Diag) QueryCfgMgrPnpBluetoothNodes(CancellationToken ct)
    {
        const string channel = "Win32-CfgMgr32-PnP";
        var sw = Stopwatch.StartNew();
        var nodes = new List<RawBluetoothNode>();

        try
        {
            foreach (string enumerator in new[] { "BTHENUM", "BTHLE", "BTHLEDevice", "HID" })
            {
                if (ct.IsCancellationRequested) break;
                var instanceIds = CfgMgr32Native.GetDeviceInstanceIds(enumerator);
                foreach (string instId in instanceIds)
                {
                    if (ct.IsCancellationRequested) break;

                    bool isHidEnum = enumerator.Equals("HID", StringComparison.OrdinalIgnoreCase);
                    bool isBleHid = isHidEnum && instId.Contains(BleHidServiceGuid, StringComparison.OrdinalIgnoreCase);
                    bool isClassicHid = isHidEnum && instId.Contains(ClassicHidServiceGuid, StringComparison.OrdinalIgnoreCase);
                    if (isHidEnum && !isBleHid && !isClassicHid)
                        continue;

                    if (!CfgMgr32Native.TryLocateDevNode(instId, out uint devInst))
                        continue;

                    string? containerId = CfgMgr32Native.ReadGuidProperty(devInst, CfgMgr32Native.DevPKeyContainerId);
                    string? normCid = BluetoothDeviceClassifier.NormalizePeripheralContainerId(containerId);

                    string? addr = CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyBtAddress)
                        ?? BluetoothDeviceClassifier.ExtractMacFromInstanceId(instId);

                    if (string.IsNullOrWhiteSpace(addr) && string.IsNullOrWhiteSpace(normCid))
                        continue;

                    string friendlyName = CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyFriendlyName)
                        ?? CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyName)
                        ?? CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyDeviceDesc)
                        ?? "";
                    string deviceDesc = CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyDeviceDesc) ?? "";

                    if (BluetoothDeviceClassifier.IsSystemBluetoothInfrastructureNode(friendlyName, instId))
                        continue;

                    bool isBle = enumerator.Equals("BTHLE", StringComparison.OrdinalIgnoreCase)
                        || enumerator.Equals("BTHLEDevice", StringComparison.OrdinalIgnoreCase)
                        || isBleHid;
                    bool isClassic = enumerator.Equals("BTHENUM", StringComparison.OrdinalIgnoreCase)
                        || isClassicHid;

                    bool isPrimaryDevNode =
                        (enumerator.Equals("BTHLE", StringComparison.OrdinalIgnoreCase) && instId.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase)) ||
                        (enumerator.Equals("BTHENUM", StringComparison.OrdinalIgnoreCase) && instId.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase));
                    bool isAuxiliary = !isPrimaryDevNode;

                    bool? propConnected = CfgMgr32Native.ReadBoolProperty(devInst, CfgMgr32Native.DevPKeyIsConnected);

                    // Authoritative link truth across Bluetooth PnP (ADR-0014 revising ADR-0010):
                    // Only honor DEVPKEY_Device_IsConnected == true. Disconnected BLE HID/GATT child nodes
                    // (HID\{00001812}, BTHLEDevice\{00001812}) frequently remain Present + DN_STARTED on Win11
                    // with stale cached battery and must never fabricate an online link.
                    bool isConnected = propConnected == true;

                    int? bat = CfgMgr32Native.ReadBatteryPercentProperty(devInst, CfgMgr32Native.DevPKeyBatteryLevel);
                    bool? charging = CfgMgr32Native.ReadBoolProperty(devInst, CfgMgr32Native.DevPKeyBatteryPlusCharging);
                    string? mfg = CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyManufacturer);
                    uint? cod = CfgMgr32Native.ReadUInt32Property(devInst, CfgMgr32Native.DevPKeyBtClassOfDevice);
                    DateTime? lastConn = CfgMgr32Native.ReadFileTimeProperty(devInst, CfgMgr32Native.DevPKeyBtLastConnected);
                    var cats = CfgMgr32Native.ReadStringListProperty(devInst, CfgMgr32Native.DevPKeyContainerCategory);
                    string? aepId = CfgMgr32Native.ReadStringProperty(devInst, CfgMgr32Native.DevPKeyAepId);

                    var hints = new List<string>();
                    if (!string.IsNullOrWhiteSpace(friendlyName)) hints.Add(friendlyName);
                    if (!string.IsNullOrWhiteSpace(deviceDesc) && !deviceDesc.Equals(friendlyName, StringComparison.OrdinalIgnoreCase))
                        hints.Add(deviceDesc);
                    hints.Add(instId);

                    nodes.Add(new RawBluetoothNode(
                        NodeId: instId,
                        Name: friendlyName,
                        ContainerId: normCid,
                        MacAddress: addr,
                        IsBle: isBle,
                        IsClassic: isClassic,
                        IsConnected: isConnected,
                        IsPaired: true,
                        Manufacturer: mfg,
                        ModelName: null,
                        ClassOfDevice: cod,
                        BleAppearance: null,
                        ContainerCategories: cats,
                        BatteryPercent: bat,
                        IsCharging: charging,
                        SignalDbm: null,
                        LastConnectedLocal: lastConn,
                        BatterySubLabel: DetectBatterySubLabel(friendlyName),
                        ServiceHints: hints,
                        SourceChannel: channel,
                        AepDeviceId: aepId,
                        IsAuxiliaryChild: isAuxiliary));
                }
            }

            return (nodes, new BluetoothChannelDiagnostic(channel, true, sw.ElapsedMilliseconds, nodes.Count));
        }
        catch (Exception ex)
        {
            string msg = $"{ex.GetType().Name}: {ex.Message}";
            LogBluetoothWarning($"{channel} failed: {msg}");
            return (nodes, new BluetoothChannelDiagnostic(channel, false, sw.ElapsedMilliseconds, nodes.Count, msg));
        }
    }

    private static (List<RawBluetoothNode> Nodes, BluetoothChannelDiagnostic Diag) QueryWin32ClassicBluetoothNodes(CancellationToken ct)
    {
        const string channel = "Win32-BluetoothAPIs";
        var sw = Stopwatch.StartNew();
        var nodes = new List<RawBluetoothNode>();

        try
        {
            foreach (var dev in Win32BluetoothNative.EnumerateClassicDevices(ct))
            {
                nodes.Add(new RawBluetoothNode(
                    NodeId: $"Win32BT#{dev.MacHex}",
                    Name: dev.Name,
                    ContainerId: null,
                    MacAddress: dev.MacHex,
                    IsBle: false,
                    IsClassic: true,
                    IsConnected: dev.IsConnected,
                    IsPaired: dev.IsPaired,
                    Manufacturer: null,
                    ModelName: null,
                    ClassOfDevice: dev.ClassOfDevice,
                    BleAppearance: null,
                    ContainerCategories: Array.Empty<string>(),
                    BatteryPercent: null,
                    IsCharging: null,
                    SignalDbm: null,
                    LastConnectedLocal: dev.LastUsedLocal,
                    BatterySubLabel: null,
                    ServiceHints: Array.Empty<string>(),
                    SourceChannel: channel,
                    AepDeviceId: null,
                    IsAuxiliaryChild: false));
            }
            return (nodes, new BluetoothChannelDiagnostic(channel, true, sw.ElapsedMilliseconds, nodes.Count));
        }
        catch (Exception ex)
        {
            string msg = $"{ex.GetType().Name}: {ex.Message}";
            LogBluetoothWarning($"{channel} failed: {msg}");
            return (nodes, new BluetoothChannelDiagnostic(channel, false, sw.ElapsedMilliseconds, nodes.Count, msg));
        }
    }

    private static BluetoothDiagnosticSummary BuildSanitizedDiagnostics(
        bool hasAdapter,
        bool btOn,
        string adapterName,
        string adapterSource,
        int usbReceiverCount,
        IReadOnlyList<BluetoothDeviceSnapshot> devices,
        List<BluetoothChannelDiagnostic> channels)
    {
        var lines = new List<string>(devices.Count);
        foreach (var d in devices)
        {
            string srcs = d.DiscoverySources.Count > 0 ? string.Join("+", d.DiscoverySources) : "None";
            string batInfo = d.BatteryPercent.HasValue
                ? $"{(string.IsNullOrEmpty(d.BatterySource) ? "PnP" : d.BatterySource)}({d.BatteryPercent.Value}%{(d.IsCharging ? ",Charging" : "")})"
                : (d.LastKnownBatteryPercent.HasValue ? $"CachedOnly({d.LastKnownBatteryPercent.Value}%)" : "None");
            string stateStr = d.EffectiveConnectionState.ToString();
            string protoStr = string.IsNullOrEmpty(d.ProtocolFamily) ? "" : $" | Proto={d.ProtocolFamily}";
            lines.Add($"{d.Category} | {d.Transport} | {stateStr} | Sources={srcs}{protoStr} | Battery={batInfo}");
        }

        return new BluetoothDiagnosticSummary
        {
            HasBluetoothAdapter = hasAdapter,
            IsBluetoothEnabled = btOn,
            AdapterName = adapterName,
            AdapterStateSource = adapterSource,
            TotalDevices = devices.Count,
            ConnectedDevices = devices.Count(d => d.EffectiveConnectionState == WirelessConnectionState.Connected),
            ReceiverPresentDevices = devices.Count(d => d.EffectiveConnectionState == WirelessConnectionState.ReceiverPresent),
            UsbReceiverCount = usbReceiverCount,
            ConnectedWithBattery = devices.Count(d => d.IsOnlineOrReceiverPresent && d.BatteryPercent.HasValue),
            Channels = channels,
            SanitizedDeviceLines = lines
        };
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
            string batSource = dev.BatterySource;
            string manufacturer = dev.Manufacturer;
            string model = dev.ModelName;
            string firmware = dev.FirmwareVersion;
            string hardware = dev.HardwareVersion;
            var cells = new List<BluetoothBatteryCell>(dev.BatteryCells);
            bool changed = false;

            // 1. Read GATT Battery Service (0x180F): Cached first, fallback once to Uncached (preserves PnP battery on HID AccessDenied)
            var batSvcRes = await bleDev.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Cached)
                .AsTask(ct).ConfigureAwait(false);
            if ((batSvcRes.Status != GattCommunicationStatus.Success || batSvcRes.Services.Count == 0) &&
                batSvcRes.Status != GattCommunicationStatus.AccessDenied && !ct.IsCancellationRequested)
            {
                batSvcRes = await bleDev.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Uncached)
                    .AsTask(ct).ConfigureAwait(false);
            }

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
                        if (charsRes.Status != GattCommunicationStatus.Success || charsRes.Characteristics.Count == 0)
                            charsRes = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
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
                    batSource = "BLE-GATT";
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
                LastKnownBatteryPercent = batPct ?? dev.LastKnownBatteryPercent,
                IsCharging = isCharging,
                BatterySource = batSource,
                Manufacturer = manufacturer,
                ModelName = model,
                FirmwareVersion = firmware,
                HardwareVersion = hardware,
                FriendlyCapabilities = caps,
                BatteryCells = cells
            };
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogBluetoothWarning($"BLE-GATT read failed ({dev.Category}): {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            try { bleDev?.Dispose(); } catch { }
        }
    }

    private static void LogBluetoothWarning(string message)
    {
        try
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastErrorLogTick);
            if (now - prev < 5000) return;
            if (Interlocked.CompareExchange(ref _lastErrorLogTick, now, prev) != prev) return;

            Directory.CreateDirectory(ConsolePaths.LogsDirectory);
            File.AppendAllText(ConsolePaths.UiErrorLogPath, $"[{DateTime.Now:O}] [Bluetooth] {message}\n");
        }
        catch { }
    }

    private static string? DetectBatterySubLabel(string? nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName)) return null;
        if (nodeName.Contains("Left", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("左耳")) return "左耳";
        if (nodeName.Contains("Right", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("右耳")) return "右耳";
        if (nodeName.Contains("Case", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("充电盒")) return "充电盒";
        return null;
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
            if (chgObj is byte u8 && u8 > 100) return true;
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

    private static class CfgMgr32Native
    {
        private const uint CR_SUCCESS = 0x00000000;
        private const uint CR_BUFFER_SMALL = 0x0000001A;
        private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
        private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
        private const uint DN_STARTED = 0x00000008;

        private const uint DEVPROP_TYPE_BYTE = 0x00000003;
        private const uint DEVPROP_TYPE_UINT32 = 0x00000007;
        private const uint DEVPROP_TYPE_GUID = 0x0000000D;
        private const uint DEVPROP_TYPE_FILETIME = 0x00000010;
        private const uint DEVPROP_TYPE_BOOLEAN = 0x00000011;
        private const uint DEVPROP_TYPE_STRING = 0x00000012;
        private const uint DEVPROP_TYPE_STRING_LIST = 0x00002012;

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct DEVPROPKEY
        {
            public readonly Guid FmtId;
            public readonly uint Pid;

            public DEVPROPKEY(string guid, uint pid)
            {
                FmtId = new Guid(guid);
                Pid = pid;
            }
        }

        public static readonly DEVPROPKEY DevPKeyDeviceDesc = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 2);
        public static readonly DEVPROPKEY DevPKeyManufacturer = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 13);
        public static readonly DEVPROPKEY DevPKeyFriendlyName = new("{A45C254E-DF1C-4EFD-8020-67D146A850E0}", 14);
        public static readonly DEVPROPKEY DevPKeyName = new("{B725F130-47EF-101A-A5F1-02608C9EEBAC}", 10);
        public static readonly DEVPROPKEY DevPKeyContainerId = new("{8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C}", 2);
        public static readonly DEVPROPKEY DevPKeyIsPresent = new("{540B947E-8B40-45BC-A8A2-6A0B894CBDA2}", 5);
        public static readonly DEVPROPKEY DevPKeyIsConnected = new("{83DA6326-97A6-4088-9453-A1923F573B29}", 15);
        public static readonly DEVPROPKEY DevPKeyBatteryLevel = new("{104EA319-6EE2-4701-BD47-8DDBF425BBE5}", 2);
        public static readonly DEVPROPKEY DevPKeyBatteryPlusCharging = new("{104EA319-6EE2-4701-BD47-8DDBF425BBE5}", 3);
        public static readonly DEVPROPKEY DevPKeyBtAddress = new("{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A}", 1);
        public static readonly DEVPROPKEY DevPKeyBtLastConnected = new("{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A}", 5);
        public static readonly DEVPROPKEY DevPKeyBtClassOfDevice = new("{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A}", 10);
        public static readonly DEVPROPKEY DevPKeyContainerCategory = new("{78C34FC8-104A-4ACA-9EA4-524D52996E57}", 90);
        public static readonly DEVPROPKEY DevPKeyAepId = new("{3B2CE006-5E61-4FDE-BAB8-9B8AAC9B26DF}", 8);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_DevNode_PropertyW(
            uint dnDevInst,
            in DEVPROPKEY propertyKey,
            out uint propertyType,
            [Out] byte[]? propertyBuffer,
            ref uint propertyBufferSize,
            uint ulFlags);

        public static List<string> GetDeviceInstanceIds(string enumerator)
        {
            var list = new List<string>();
            if (CM_Get_Device_ID_List_SizeW(out uint len, enumerator, CM_GETIDLIST_FILTER_ENUMERATOR) != CR_SUCCESS || len <= 1)
                return list;

            var buf = new char[len];
            if (CM_Get_Device_ID_ListW(enumerator, buf, len, CM_GETIDLIST_FILTER_ENUMERATOR) != CR_SUCCESS)
                return list;

            int start = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i] == '\0')
                {
                    if (i > start)
                        list.Add(new string(buf, start, i - start));
                    else
                        break;
                    start = i + 1;
                }
            }
            return list;
        }

        public static bool TryLocateDevNode(string instanceId, out uint devInst) =>
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) == CR_SUCCESS;

        public static bool IsDevNodeStartedAndHealthy(uint devInst) =>
            CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) == CR_SUCCESS &&
            (status & DN_STARTED) != 0 &&
            problem == 0;

        private static bool TryReadRawProperty(uint devInst, in DEVPROPKEY key, out uint propType, out byte[] data)
        {
            propType = 0;
            data = Array.Empty<byte>();
            uint size = 0;
            uint cr = CM_Get_DevNode_PropertyW(devInst, in key, out propType, null, ref size, 0);
            if ((cr != CR_BUFFER_SMALL && cr != CR_SUCCESS) || size == 0 || size > 65536)
                return false;

            var buf = new byte[size];
            cr = CM_Get_DevNode_PropertyW(devInst, in key, out propType, buf, ref size, 0);
            if (cr != CR_SUCCESS || size == 0)
                return false;

            data = size == buf.Length ? buf : buf[..(int)size];
            return true;
        }

        public static string? ReadStringProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_STRING)
                return null;
            string s = Encoding.Unicode.GetString(data).TrimEnd('\0').Trim();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        public static List<string> ReadStringListProperty(uint devInst, in DEVPROPKEY key)
        {
            var result = new List<string>();
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data))
                return result;

            if (type == DEVPROP_TYPE_STRING)
            {
                string s = Encoding.Unicode.GetString(data).TrimEnd('\0').Trim();
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s);
            }
            else if (type == DEVPROP_TYPE_STRING_LIST)
            {
                string all = Encoding.Unicode.GetString(data);
                foreach (var part in all.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = part.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                        result.Add(trimmed);
                }
            }
            return result;
        }

        public static string? ReadGuidProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_GUID || data.Length < 16)
                return null;
            return new Guid(data.AsSpan(0, 16)).ToString("B");
        }

        public static bool? ReadBoolProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_BOOLEAN || data.Length < 1)
                return null;
            return data[0] != 0;
        }

        public static int? ReadBatteryPercentProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data))
                return null;
            int val = type switch
            {
                DEVPROP_TYPE_BYTE when data.Length >= 1 => data[0],
                DEVPROP_TYPE_UINT32 when data.Length >= 4 => unchecked((int)BitConverter.ToUInt32(data, 0)),
                _ => -1
            };
            return val is >= 0 and <= 100 ? val : null;
        }

        public static uint? ReadUInt32Property(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_UINT32 || data.Length < 4)
                return null;
            return BitConverter.ToUInt32(data, 0);
        }

        public static DateTime? ReadFileTimeProperty(uint devInst, in DEVPROPKEY key)
        {
            if (!TryReadRawProperty(devInst, in key, out uint type, out byte[] data) || type != DEVPROP_TYPE_FILETIME || data.Length < 8)
                return null;
            long ft = BitConverter.ToInt64(data, 0);
            if (ft <= 0) return null;
            try
            {
                var dt = DateTime.FromFileTime(ft);
                return dt.Year > 1990 ? dt : null;
            }
            catch { return null; }
        }
    }

    private static class Win32BluetoothNative
    {
        public sealed record Win32ClassicDevice(
            string Name,
            string MacHex,
            uint ClassOfDevice,
            bool IsConnected,
            bool IsPaired,
            DateTime? LastUsedLocal);

        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_FIND_RADIO_PARAMS
        {
            public uint dwSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_RADIO_INFO
        {
            public uint dwSize;
            public ulong address;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
            public uint ulClassofDevice;
            public ushort lmpSubversion;
            public ushort manufacturer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public uint dwSize;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_DEVICE_INFO
        {
            public uint dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
            public SYSTEMTIME stLastSeen;
            public SYSTEMTIME stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
        }

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern bool BluetoothFindRadioClose(IntPtr hFind);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern uint BluetoothGetRadioInfo(IntPtr hRadio, ref BLUETOOTH_RADIO_INFO pRadioInfo);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static (bool FoundActiveRadio, string RadioName) ProbeActiveRadio()
        {
            var p = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
            IntPtr hFind = BluetoothFindFirstRadio(ref p, out IntPtr hRadio);
            if (hFind == IntPtr.Zero)
                return (false, "");

            string bestName = "";
            try
            {
                do
                {
                    if (hRadio != IntPtr.Zero)
                    {
                        var info = new BLUETOOTH_RADIO_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_RADIO_INFO>() };
                        if (BluetoothGetRadioInfo(hRadio, ref info) == 0 && string.IsNullOrWhiteSpace(bestName))
                            bestName = info.szName?.Trim() ?? "";
                        CloseHandle(hRadio);
                    }
                } while (BluetoothFindNextRadio(hFind, out hRadio));
            }
            finally
            {
                BluetoothFindRadioClose(hFind);
            }
            return (true, bestName);
        }

        public static List<Win32ClassicDevice> EnumerateClassicDevices(CancellationToken ct)
        {
            var results = new List<Win32ClassicDevice>();
            var sp = new BLUETOOTH_DEVICE_SEARCH_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                fReturnAuthenticated = true,
                fReturnRemembered = true,
                fReturnUnknown = false,
                fReturnConnected = true,
                fIssueInquiry = false,
                cTimeoutMultiplier = 0,
                hRadio = IntPtr.Zero
            };
            var di = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>() };
            IntPtr hFind = BluetoothFindFirstDevice(ref sp, ref di);
            if (hFind == IntPtr.Zero)
                return results;

            try
            {
                do
                {
                    if (ct.IsCancellationRequested) break;
                    string macHex = di.Address != 0 ? di.Address.ToString("X12", CultureInfo.InvariantCulture) : "";
                    results.Add(new Win32ClassicDevice(
                        Name: di.szName?.Trim() ?? "",
                        MacHex: macHex,
                        ClassOfDevice: di.ulClassofDevice,
                        IsConnected: di.fConnected,
                        IsPaired: di.fAuthenticated || di.fRemembered,
                        LastUsedLocal: TryParseSystemTime(di.stLastUsed)));
                    di = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>() };
                } while (BluetoothFindNextDevice(hFind, ref di));
            }
            finally
            {
                BluetoothFindDeviceClose(hFind);
            }
            return results;
        }

        private static DateTime? TryParseSystemTime(SYSTEMTIME st)
        {
            if (st.wYear <= 1990 || st.wMonth is < 1 or > 12 || st.wDay is < 1 or > 31)
                return null;
            try
            {
                return new DateTime(st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, DateTimeKind.Utc).ToLocalTime();
            }
            catch { return null; }
        }
    }
}

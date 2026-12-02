using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

public class WirelessUsbProtocolTests
{
    [Fact]
    public void LogitechHidpp20_CatalogAndDecoders_CoverUnifiedLegacyAndVoltage()
    {
        // PRO X SUPERLIGHT 2 LIGHTSPEED Receiver (VID_046D&PID_C54D)
        Assert.True(WirelessProtocolDecoders.TryGetExactProfile(0x046D, 0xC54D, out var superlight));
        Assert.Equal(UsbWirelessProtocolKind.LogitechHidpp20, superlight.Protocol);
        Assert.Equal(BluetoothTransportKind.UsbWireless24G, superlight.TransportKind);
        Assert.True(superlight.SupportsMultiSlot);

        // Logi Bolt multi-slot receiver
        Assert.True(WirelessProtocolDecoders.TryGetExactProfile(0x046D, 0xC548, out var bolt));
        Assert.Equal(BluetoothTransportKind.UsbWirelessBolt, bolt.TransportKind);
        Assert.True(bolt.SupportsMultiSlot);

        // Wired Logitech PRO X TKL RAPID (0xC35B) must NOT be auto-detected as a wireless receiver
        Assert.False(WirelessProtocolDecoders.IsAutoDetectedWirelessReceiver(
            0x046D, 0xC35B, "PRO X TKL RAPID", "PRO X TKL RAPID", hasStandardHidBattery: false, has17ByteCompxEndpoint: false));

        // Real captured Logitech C54D HID++ 1.0 pairing name register (0x83 0xB5 0x40 -> "PRO X 2 DEX")
        byte[] pairingNameResp = { 0x11, 0xFF, 0x83, 0xB5, 0x40, 0x0B, 0x50, 0x52, 0x4F, 0x20, 0x58, 0x20, 0x32, 0x20, 0x44, 0x45, 0x58, 0x00, 0x00, 0x00 };
        Assert.Equal("PRO X 2 DEX", WirelessProtocolDecoders.ParseLogitechPairingName0xB5(pairingNameResp));
        Assert.Equal(BluetoothDeviceCategory.Mouse, WirelessProtocolDecoders.MapLogitechPairingDeviceType(0x02));
        Assert.Equal(BluetoothDeviceCategory.Keyboard, WirelessProtocolDecoders.MapLogitechPairingDeviceType(0x01));

        // Feature 0x1004 UnifiedBattery (exact percentage + recharging)
        var unified = new byte[20];
        unified[0] = 0x11; unified[1] = 0x01; unified[2] = 0x06; unified[3] = 0x1A;
        unified[4] = 84; unified[5] = 0x08; unified[6] = 0x01; // 84%, recharging
        var resUnified = WirelessProtocolDecoders.ParseLogitechUnifiedBattery0x1004(unified);
        Assert.NotNull(resUnified);
        Assert.Equal(84, resUnified!.BatteryPercent);
        Assert.True(resUnified.IsCharging);
        Assert.True(resUnified.IsOnline);

        // Feature 0x1000 BatteryStatus (discharging)
        var legacy = new byte[] { 0x10, 0x01, 0x05, 0x0A, 62, 50, 0x00 };
        var resLegacy = WirelessProtocolDecoders.ParseLogitechBatteryStatus0x1000(legacy);
        Assert.NotNull(resLegacy);
        Assert.Equal(62, resLegacy!.BatteryPercent);
        Assert.False(resLegacy.IsCharging);

        // Feature 0x1001 BatteryVoltage (4000 mV -> ~76%)
        var volt = new byte[] { 0x10, 0x01, 0x05, 0x0A, 0x0F, 0xA0, 0x00 };
        var resVolt = WirelessProtocolDecoders.ParseLogitechBatteryVoltage0x1001(volt);
        Assert.NotNull(resVolt);
        Assert.Equal(4000, resVolt!.VoltageMv);
        Assert.InRange(resVolt.BatteryPercent!.Value, 72, 80);
        Assert.False(resVolt.IsCharging);
    }

    [Fact]
    public void RazerPower90_ChecksumBatteryChargingAndSleep_WorkDeterministically()
    {
        var req = WirelessProtocolDecoders.BuildRazerPowerFeatureReport(0x1F, 0x80, includeReportIdZero: false);
        Assert.Equal(90, req.Length);
        Assert.Equal(0x07, req[6]);
        Assert.Equal(0x80, req[7]);
        Assert.Equal(WirelessProtocolDecoders.ComputeRazerChecksum(req), req[88]);

        // Valid response: 204 / 255 = 80%
        var resp = new byte[90];
        resp[0] = 0x02; resp[1] = 0x1F; resp[5] = 0x02; resp[6] = 0x07; resp[7] = 0x80; resp[9] = 204;
        resp[88] = WirelessProtocolDecoders.ComputeRazerChecksum(resp);
        var (pct, online) = WirelessProtocolDecoders.ParseRazerBatteryResponse(resp);
        Assert.Equal(80, pct);
        Assert.True(online);

        // Corrupted checksum MUST be rejected
        resp[88] ^= 0xFF;
        Assert.Equal((null, null), WirelessProtocolDecoders.ParseRazerBatteryResponse(resp));

        // Sleep/Timeout response (0x04) -> IsOnline = false
        var sleep = new byte[90];
        sleep[0] = 0x04; sleep[1] = 0x1F; sleep[6] = 0x07; sleep[7] = 0x80;
        sleep[88] = WirelessProtocolDecoders.ComputeRazerChecksum(sleep);
        var (sleepPct, sleepOnline) = WirelessProtocolDecoders.ParseRazerBatteryResponse(sleep);
        Assert.Null(sleepPct);
        Assert.False(sleepOnline);

        // Charging response (0x84)
        var chg = new byte[90];
        chg[0] = 0x02; chg[1] = 0x1F; chg[6] = 0x07; chg[7] = 0x84; chg[11] = 0x01;
        chg[88] = WirelessProtocolDecoders.ComputeRazerChecksum(chg);
        Assert.True(WirelessProtocolDecoders.ParseRazerChargingResponse(chg));
    }

    [Fact]
    public void Compx17Byte_QueryChecksumAndResponseParsing_Validate0x55Magic()
    {
        var req = WirelessProtocolDecoders.BuildCompxBatteryQuery();
        Assert.Equal(17, req.Length);
        Assert.Equal(0x08, req[0]);
        Assert.Equal(0x04, req[1]);
        Assert.Equal(0x49, req[16]); // (0x55 - 0x0C) = 0x49
        Assert.True(WirelessProtocolDecoders.VerifyCompxChecksum(req));

        // Real-world Compx response: 08 04 00 00 00 02 23 00 0E 94 ... 82 -> 35%, wireless, 3732mV
        byte[] resp = { 0x08, 0x04, 0x00, 0x00, 0x00, 0x02, 0x23, 0x00, 0x0E, 0x94, 0, 0, 0, 0, 0, 0, 0x82 };
        Assert.True(WirelessProtocolDecoders.VerifyCompxChecksum(resp));
        var parsed = WirelessProtocolDecoders.ParseCompxBatteryResponse(resp);
        Assert.NotNull(parsed);
        Assert.Equal(35, parsed!.BatteryPercent);
        Assert.False(parsed.IsCharging);
        Assert.Equal(3732, parsed.VoltageMv);
        Assert.True(parsed.IsOnline);

        // Bad checksum rejected
        resp[16] ^= 0x01;
        Assert.Null(WirelessProtocolDecoders.ParseCompxBatteryResponse(resp));

        // Allowlist safety: Compx VID requires 17-byte endpoint!
        Assert.Equal(
            UsbWirelessProtocolKind.Compx17Byte,
            WirelessProtocolDecoders.ResolveProtocol(WirelessProtocolDecoders.VidAtkVgn, 0x1234, "ATK F1 Receiver", BluetoothDeviceCategory.Mouse, has17ByteCompxEndpoint: true, has64ByteVendorEndpoint: false, out _));
        Assert.Equal(
            UsbWirelessProtocolKind.NoneL1Only,
            WirelessProtocolDecoders.ResolveProtocol(WirelessProtocolDecoders.VidAtkVgn, 0x1234, "ATK F1 Receiver", BluetoothDeviceCategory.Mouse, has17ByteCompxEndpoint: false, has64ByteVendorEndpoint: false, out _));
    }

    [Fact]
    public void AsusRogCorsairSteelSeriesHyperX_DecodersParseExactFrames()
    {
        // ASUS ROG: [1]=0x12, [2]=0x07, [5]=73%, [10]=1 (charging)
        var rog = new byte[65];
        rog[1] = 0x12; rog[2] = 0x07; rog[5] = 73; rog[10] = 1;
        var resRog = WirelessProtocolDecoders.ParseAsusRogBatteryResponse(rog);
        Assert.NotNull(resRog);
        Assert.Equal(73, resRog!.BatteryPercent);
        Assert.True(resRog.IsCharging);

        // Corsair Bragi: 875 tenths -> 88%, charging status 2 -> true
        var bragi = new byte[65];
        bragi[0] = 0x00; bragi[1] = 0x08; bragi[2] = 0x02; bragi[3] = 0x00;
        bragi[4] = (byte)(875 & 0xFF); bragi[5] = (byte)(875 >> 8);
        var resBragi = WirelessProtocolDecoders.ParseCorsairBragiBatteryResponse(bragi);
        Assert.NotNull(resBragi);
        Assert.Equal(88, resBragi!.BatteryPercent);
        var bragiChg = new byte[] { 0x00, 0x08, 0x02, 0x00, 0x02 };
        Assert.True(WirelessProtocolDecoders.ParseCorsairBragiChargingResponse(bragiChg));

        // Corsair VOID: [0]=0x64, [2]=0x80|90 (charging 90%), [4]=0x04
        var voidResp = new byte[] { 0x64, 0x00, 0x80 | 90, 0x00, 0x04 };
        var resVoid = WirelessProtocolDecoders.ParseCorsairVoidBatteryResponse(voidResp);
        Assert.NotNull(resVoid);
        Assert.Equal(90, resVoid!.BatteryPercent);
        Assert.True(resVoid.IsCharging);

        // SteelSeries mouse/kb: 0xD2, (0x80 | 17) -> charging, (17-1)*5 = 80%
        var ss = WirelessProtocolDecoders.ParseSteelSeriesMouseKbBattery(new byte[] { 0xD2, 0x80 | 17 }, 0xD2);
        Assert.NotNull(ss);
        Assert.Equal(80, ss!.BatteryPercent);
        Assert.True(ss.IsCharging);

        // SteelSeries Arctis headset: 0x06 0x18 65 0
        var ssHs = WirelessProtocolDecoders.ParseSteelSeriesHeadsetBattery(new byte[] { 0x06, 0x18, 65, 0 }, 0x18);
        Assert.NotNull(ssHs);
        Assert.Equal(65, ssHs!.BatteryPercent);
        Assert.False(ssHs.IsCharging);

        // HyperX Pulsefire Haste 2: 0x51 0x02 45 1 ... [8]=1 (online)
        var hxMouse = new byte[64];
        hxMouse[0] = 0x51; hxMouse[1] = 0x02; hxMouse[2] = 45; hxMouse[3] = 1; hxMouse[8] = 1;
        var resHxMouse = WirelessProtocolDecoders.ParseHyperXHaste2Battery(hxMouse);
        Assert.NotNull(resHxMouse);
        Assert.Equal(45, resHxMouse!.BatteryPercent);
        Assert.True(resHxMouse.IsCharging);

        // HyperX Cloud Alpha: 0x21 0xBB 0x0B 92
        var hxAlpha = WirelessProtocolDecoders.ParseHyperXAlphaBattery(new byte[] { 0x21, 0xBB, 0x0B, 92 });
        Assert.NotNull(hxAlpha);
        Assert.Equal(92, hxAlpha!.BatteryPercent);

        // HyperX Cloud III: 0x0C 0x02 0x03 0x01 0x00 0x06 77 0x0F 0x3C (3900mV)
        var hx3 = WirelessProtocolDecoders.ParseHyperXCloud3Battery(new byte[] { 0x0C, 0x02, 0x03, 0x01, 0x00, 0x06, 77, 0x0F, 0x3C });
        Assert.NotNull(hx3);
        Assert.Equal(77, hx3!.BatteryPercent);
        Assert.Equal(3900, hx3.VoltageMv);
    }

    [Fact]
    public void RapooGloriousZowieEggKeyboardAndGamepads_DecodeCleanly()
    {
        // Rapoo passive 19-byte heartbeat: DPI=1600 (0x0640), discharging (1), 68%, linked + RSSI 52 -> -52 dBm
        var rapoo = new byte[19];
        rapoo[0] = 0x07; rapoo[3] = 0x40; rapoo[4] = 0x06; rapoo[5] = 0x40; rapoo[6] = 0x06;
        rapoo[7] = 1; rapoo[8] = 68; rapoo[18] = 0x80 | 52;
        var resRapoo = WirelessProtocolDecoders.ParseRapooPassiveHeartbeat0x07(rapoo);
        Assert.NotNull(resRapoo);
        Assert.Equal(68, resRapoo!.BatteryPercent);
        Assert.False(resRapoo.IsCharging);
        Assert.Equal(-52, resRapoo.SignalDbm);
        Assert.True(resRapoo.IsOnline);

        // Glorious passive 0x06 0xFB
        var glor = WirelessProtocolDecoders.ParseGloriousPassiveReport0x06(new byte[] { 0x06, 0xFB, 54, 0x00, 0, 0, 0, 0 });
        Assert.NotNull(glor);
        Assert.Equal(54, glor!.BatteryPercent);

        // Zowie DW/CW & Endgame Gear
        var zowie = WirelessProtocolDecoders.ParseZowieBatteryResponse(new byte[] { 0x08, 0xB4, 0x15, 0x00, 71, 0x00, 0, 0 });
        Assert.NotNull(zowie);
        Assert.Equal(71, zowie!.BatteryPercent);
        var egg = WirelessProtocolDecoders.ParseEndgameGearBatteryResponse(new byte[] { 0xA1, 0x00, 88, 0x01, 0, 0 });
        Assert.NotNull(egg);
        Assert.Equal(88, egg!.BatteryPercent);
        Assert.True(egg.IsCharging);

        // MCHOSE / Keychron QMK keyboard 64B feature response
        var kbBad = WirelessProtocolDecoders.ParseKeyboardFeatureBatteryResponse(new byte[] { 0x00, 0x83, 0x00, 150, 0x01, 0x00 }, 0x83, "MCHOSE Keyboard HID");
        Assert.Null(kbBad); // out-of-range battery > 100 rejected strictly
        var kbOk = WirelessProtocolDecoders.ParseKeyboardFeatureBatteryResponse(new byte[] { 0x00, 0x83, 0x00, 64, 0x01, 0x00 }, 0x83, "MCHOSE Keyboard HID");
        Assert.NotNull(kbOk);
        Assert.Equal(64, kbOk!.BatteryPercent);
        Assert.True(kbOk.IsCharging);

        // Xbox XInput (Alkaline, Medium -> 65%)
        var xbox = WirelessProtocolDecoders.MapXInputBatteryInfo(0x02, 2);
        Assert.NotNull(xbox);
        Assert.Equal(65, xbox!.BatteryPercent);
        Assert.True(xbox.IsOnline);

        // DualShock 4 USB Input Report 0x01 (byte 31 = 0x10 cable | 7 level -> 70% charging)
        var ds4 = new byte[64];
        ds4[0] = 0x01; ds4[31] = 0x17;
        var resDs4 = WirelessProtocolDecoders.ParseDualShock4UsbInputReport(ds4);
        Assert.NotNull(resDs4);
        Assert.Equal(70, resDs4!.BatteryPercent);
        Assert.True(resDs4.IsCharging);

        // DualSense USB Input Report 0x01 (byte 54 = 0x06 discharging level 6 -> 65%)
        var ds5 = new byte[64];
        ds5[0] = 0x01; ds5[54] = 0x06;
        var resDs5 = WirelessProtocolDecoders.ParseDualSenseUsbInputReport(ds5);
        Assert.NotNull(resDs5);
        Assert.Equal(65, resDs5!.BatteryPercent);
        Assert.False(resDs5.IsCharging);
    }

    [Fact]
    public void HonestBandLabeling_Distinguishes24G58GNearLinkBoltAndGenericWithoutGuessing()
    {
        Assert.Equal(BluetoothTransportKind.UsbWireless24G, WirelessProtocolDecoders.ClassifyUsbWirelessBand(0x046D, 0xC54D, "LIGHTSPEED Receiver"));
        Assert.Equal(BluetoothTransportKind.UsbWireless58G, WirelessProtocolDecoders.ClassifyUsbWirelessBand(0x24AE, 0x2010, "Rapoo 5G Wireless Receiver"));
        Assert.Equal(BluetoothTransportKind.UsbWirelessNearLink, WirelessProtocolDecoders.ClassifyUsbWirelessBand(0x12D1, 0x9999, "NearLink 星闪鼠标接收器"));
        Assert.Equal(BluetoothTransportKind.UsbWirelessBolt, WirelessProtocolDecoders.ClassifyUsbWirelessBand(0x046D, 0xC548, "Logi Bolt"));
        // Generic unknown receiver MUST NOT blindly be labeled 2.4G!
        Assert.Equal(BluetoothTransportKind.UsbWirelessReceiver, WirelessProtocolDecoders.ClassifyUsbWirelessBand(0x9999, 0x0001, "Wireless USB Dongle"));

        // Built-in / virtual devices excluded
        Assert.True(WirelessProtocolDecoders.IsExcludedBuiltInOrVirtualDevice(@"HID\VID_048D&PID_C100\6&1234", "ITE Device", "(Standard)"));
        Assert.True(WirelessProtocolDecoders.IsExcludedBuiltInOrVirtualDevice(@"LGHUBDEVICE\VID_046D&PID_C232\1&238", "Logitech G HUB Virtual Keyboard", "Logitech"));
        Assert.False(WirelessProtocolDecoders.IsExcludedBuiltInOrVirtualDevice(@"USB\VID_046D&PID_C54D\397536823234", "LIGHTSPEED Receiver", "Logitech"));
    }

    [Fact]
    public void TaskbarProjection_DecouplesUsbWirelessFromBluetoothRadioAndRespectsThreeStateHonesty()
    {
        var snapBtOffWithUsb = new BluetoothSnapshot
        {
            HasBluetoothAdapter = true,
            IsBluetoothEnabled = false, // System Bluetooth is OFF!
            UsbReceiverCount = 2,
            Devices = new List<BluetoothDeviceSnapshot>
            {
                new()
                {
                    Id = "bt:1", Name = "WH-1000XM5", Transport = BluetoothTransportKind.Classic,
                    IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 90
                },
                new()
                {
                    Id = "usb:gpw2", Name = "PRO X SUPERLIGHT 2", Transport = BluetoothTransportKind.UsbWireless24G,
                    IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 82
                },
                new()
                {
                    Id = "usb:generic", Name = "5.8G 通用接收器", Transport = BluetoothTransportKind.UsbWireless58G,
                    IsConnected = false, ConnectionState = WirelessConnectionState.ReceiverPresent, BatteryPercent = null
                }
            }
        };

        // Default (ShowDevicesWithoutBattery = false): Bluetooth excluded because BT is OFF,
        // L1 ReceiverPresent without battery does NOT clutter taskbar, GPW2 2.4G mouse DOES show!
        var projDefault = TaskbarBluetoothGeometry.ProjectDevices(snapBtOffWithUsb, new TaskbarBluetoothSettings { Enabled = true });
        Assert.True(projDefault.ShouldShow);
        Assert.Single(projDefault.VisibleDevices);
        Assert.Equal("PRO X SUPERLIGHT 2", projDefault.VisibleDevices[0].Name);
        Assert.Single(projDefault.AllConnectedDevices);

        // When ShowDevicesWithoutBattery = true, L1 ReceiverPresent receiver also shows cleanly
        var projShowNoBat = TaskbarBluetoothGeometry.ProjectDevices(
            snapBtOffWithUsb,
            new TaskbarBluetoothSettings { Enabled = true, ShowDevicesWithoutBattery = true });
        Assert.Equal(2, projShowNoBat.VisibleDevices.Count);
        Assert.Equal("PRO X SUPERLIGHT 2", projShowNoBat.VisibleDevices[0].Name);
        Assert.Equal("5.8G 通用接收器", projShowNoBat.VisibleDevices[1].Name);
    }

    [Fact]
    public void CircuitBreakerAndPreferencesBackwardCompat_WorkCleanly()
    {
        var cb = new WirelessProtocolDecoders.ProtocolCircuitBreaker(failureThreshold: 3, cooldown: TimeSpan.FromMinutes(5));
        var t0 = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(cb.RecordFailure("VID_046D&PID_C54D", t0));
        Assert.False(cb.RecordFailure("VID_046D&PID_C54D", t0));
        Assert.True(cb.RecordFailure("VID_046D&PID_C54D", t0));
        Assert.True(cb.IsTripped("VID_046D&PID_C54D", t0.AddMinutes(2)));
        Assert.False(cb.IsTripped("VID_046D&PID_C54D", t0.AddMinutes(6)));

        // Legacy console-state preferences JSON without WirelessUsbOverrides deserializes with empty overrides
        const string legacyJson = """{"Theme":2,"TaskbarBluetooth":{"Enabled":true,"Style":1}}""";
        var prefs = JsonSerializer.Deserialize<AppPreferences>(legacyJson);
        Assert.NotNull(prefs);
        Assert.NotNull(prefs!.WirelessUsbOverrides);
        Assert.Empty(prefs.WirelessUsbOverrides.IncludedHardwareKeys);
        Assert.Empty(prefs.WirelessUsbOverrides.IgnoredHardwareKeys);

        // Normalization deduplicates and lets Included take priority over Ignored
        var ov = new WirelessUsbOverrideSettings
        {
            IncludedHardwareKeys = new List<string> { "vid_1234&pid_5678", "VID_1234&PID_5678" },
            IgnoredHardwareKeys = new List<string> { "VID_1234&PID_5678", "vid_aaaa&pid_bbbb" }
        }.Normalized();
        Assert.Single(ov.IncludedHardwareKeys);
        Assert.Single(ov.IgnoredHardwareKeys);
        Assert.Equal("VID_AAAA&PID_BBBB", ov.IgnoredHardwareKeys[0]);
    }

    [Fact]
    public void Stage1MergeWithPriorUsbEnrichment_PreventsFlickerAndDropsUnpluggedReceivers()
    {
        var priorDevices = new List<BluetoothDeviceSnapshot>
        {
            // Expanded Logitech multi-slot Stage 2 records from receiver 1 (still plugged in)
            new()
            {
                Id = "usb:VID_046D&PID_C54D:{rx1}:slot1",
                Name = "PRO X 2 DEX",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 82,
                BatterySource = "Logitech HID++ 0x1004",
                ReceiverSlotIndex = 1
            },
            new()
            {
                Id = "usb:VID_046D&PID_C54D:{rx1}:slot2",
                Name = "G915 X LIGHTSPEED",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = false,
                ConnectionState = WirelessConnectionState.Offline,
                BatteryPercent = null,
                ReceiverSlotIndex = 2
            },
            // Unplugged Razer receiver (must be dropped immediately!)
            new()
            {
                Id = "usb:VID_1532&PID_00B7:{rx2}",
                Name = "Razer Viper V3 Pro",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 74,
                BatterySource = "Razer Power HID"
            },
            // L1-only HID PowerPage receiver (must accept fresh L1 battery updates!)
            new()
            {
                Id = "usb:VID_9999&PID_0001:{rx3}",
                Name = "Standard HID Mouse",
                Transport = BluetoothTransportKind.UsbWirelessReceiver,
                IsConnected = false,
                ConnectionState = WirelessConnectionState.ReceiverPresent,
                BatteryPercent = 78,
                BatterySource = "HID-PowerPage"
            }
        };

        var freshStage1 = new List<BluetoothDeviceSnapshot>
        {
            // Receiver 1 is still plugged in (raw L1 before Stage 2 runs)
            new()
            {
                Id = "usb:VID_046D&PID_C54D:{rx1}",
                Name = "LIGHTSPEED Receiver",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = false,
                ConnectionState = WirelessConnectionState.ReceiverPresent,
                BatteryPercent = null
            },
            // Receiver 3 reports updated L1 standard battery (78% -> 75%)
            new()
            {
                Id = "usb:VID_9999&PID_0001:{rx3}",
                Name = "Standard HID Mouse",
                Transport = BluetoothTransportKind.UsbWirelessReceiver,
                IsConnected = false,
                ConnectionState = WirelessConnectionState.ReceiverPresent,
                BatteryPercent = 75,
                BatterySource = "HID-PowerPage"
            },
            // Fresh Bluetooth device passes through untouched
            new()
            {
                Id = "mac:AA:BB:CC:DD:EE:FF",
                Name = "WH-1000XM5",
                Transport = BluetoothTransportKind.Classic,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 91
            }
        };

        var merged = BluetoothDeviceService.MergeWithPriorUsbEnrichment(freshStage1, priorDevices);

        Assert.Equal(4, merged.Count);
        Assert.DoesNotContain(merged, d => d.Name == "LIGHTSPEED Receiver"); // Never reverted to raw L1
        Assert.DoesNotContain(merged, d => d.Name == "Razer Viper V3 Pro");  // Unplugged receiver dropped immediately
        Assert.Contains(merged, d => d.Id == "usb:VID_046D&PID_C54D:{rx1}:slot1" && d.BatteryPercent == 82 && d.IsConnected);
        Assert.Contains(merged, d => d.Id == "usb:VID_046D&PID_C54D:{rx1}:slot2" && d.EffectiveConnectionState == WirelessConnectionState.Offline);
        Assert.Contains(merged, d => d.Id == "usb:VID_9999&PID_0001:{rx3}" && d.BatteryPercent == 75);
        Assert.Contains(merged, d => d.Id == "mac:AA:BB:CC:DD:EE:FF" && d.BatteryPercent == 91);
    }

    [Fact]
    public void UnifiedSortingAndCrossBusNonMerging_MaintainStrictThreeStateOrderAndDistinctEntries()
    {
        var devices = new List<BluetoothDeviceSnapshot>
        {
            new() { Id = "off:1", Name = "AAA Offline", Transport = BluetoothTransportKind.Ble, IsConnected = false, ConnectionState = WirelessConnectionState.Offline },
            new() { Id = "rx:nobat", Name = "BBB Generic 5.8G", Transport = BluetoothTransportKind.UsbWireless58G, IsConnected = false, ConnectionState = WirelessConnectionState.ReceiverPresent, BatteryPercent = null },
            new() { Id = "rx:bat", Name = "ZZZ HID PowerPage", Transport = BluetoothTransportKind.UsbWirelessReceiver, IsConnected = false, ConnectionState = WirelessConnectionState.ReceiverPresent, BatteryPercent = 66 },
            new() { Id = "conn:nobat", Name = "CCC Connected NoBat", Transport = BluetoothTransportKind.Classic, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = null },
            new() { Id = "mac:11:22:33:44:55:66", Name = "MX Master 3S", Transport = BluetoothTransportKind.Ble, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 80 },
            new() { Id = "usb:VID_046D&PID_C548:{bolt}:slot1", Name = "MX Master 3S", Transport = BluetoothTransportKind.UsbWirelessBolt, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 80 }
        };

        var sorted = BluetoothDeviceService.SortUnifiedDevices(devices);
        Assert.Equal(6, sorted.Count);

        // First two: Connected with battery (both MX Master 3S kept distinct across BT and Bolt!)
        Assert.Equal(WirelessConnectionState.Connected, sorted[0].EffectiveConnectionState);
        Assert.Equal(WirelessConnectionState.Connected, sorted[1].EffectiveConnectionState);
        Assert.Equal(2, sorted.Count(d => d.Name == "MX Master 3S"));
        Assert.Equal("低功耗", BluetoothDeviceClassifier.GetShortProtocolBadge(BluetoothTransportKind.Ble));
        Assert.Equal("Bolt", BluetoothDeviceClassifier.GetShortProtocolBadge(BluetoothTransportKind.UsbWirelessBolt));

        // Third: Connected without battery
        Assert.Equal("conn:nobat", sorted[2].Id);
        // Fourth: ReceiverPresent with L1 battery
        Assert.Equal("rx:bat", sorted[3].Id);
        // Fifth: ReceiverPresent without battery
        Assert.Equal("rx:nobat", sorted[4].Id);
        // Sixth: Offline
        Assert.Equal("off:1", sorted[5].Id);
    }

    [Fact]
    public void ConsoleStateStore_RoundTripsWirelessUsbOverridesAlongsideAppBindingsAndLegacyJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mc-usb-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string statePath = Path.Combine(tempDir, "console-state.json");

        try
        {
            // 1. Write legacy console-state.json WITHOUT WirelessUsbOverrides field + with existing AppBinding rule
            const string legacyStateJson = """
            {
              "Preferences": {
                "Theme": 1,
                "TaskbarBluetooth": { "Enabled": true, "Style": 2, "MaxVisibleDevices": 4 }
              },
              "AppBinding": {
                "GlobalEnabled": true,
                "Rules": [
                  { "Id": "rule-1", "AppName": "CS2", "ProcessName": "cs2.exe", "TargetMode": 2, "Enabled": true }
                ]
              }
            }
            """;
            File.WriteAllText(statePath, legacyStateJson);

            var loadedLegacy = ConsoleStateStore.Load(statePath);
            Assert.Equal(ConsoleStateLoadOutcome.LoadedPrimary, loadedLegacy.Outcome);
            Assert.NotNull(loadedLegacy.State);
            Assert.Single(loadedLegacy.State!.AppBinding.Rules);
            Assert.NotNull(loadedLegacy.State.Preferences.WirelessUsbOverrides);
            Assert.Empty(loadedLegacy.State.Preferences.WirelessUsbOverrides.IncludedHardwareKeys);

            // 2. Persist WirelessUsbOverrides through HardwareOrchestrator.UpdatePreferences and verify round-trip
            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using (var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false))
            {
                var curPrefs = orch.GetFullState().Preferences;
                var nextOverrides = new WirelessUsbOverrideSettings
                {
                    IncludedHardwareKeys = new List<string> { "vid_046d&pid_c35b" },
                    IgnoredHardwareKeys = new List<string> { "vid_046d&pid_c54d" }
                }.Normalized();

                var updated = orch.UpdatePreferences(curPrefs with { WirelessUsbOverrides = nextOverrides });
                Assert.Single(updated.Preferences.WirelessUsbOverrides.IncludedHardwareKeys);
                Assert.Equal("VID_046D&PID_C35B", updated.Preferences.WirelessUsbOverrides.IncludedHardwareKeys[0]);
                Assert.Equal("VID_046D&PID_C54D", updated.Preferences.WirelessUsbOverrides.IgnoredHardwareKeys[0]);
            }

            // 3. Reload fresh from disk and assert AppBinding rules + TaskbarBluetooth + WirelessUsbOverrides all intact
            var reloaded = ConsoleStateStore.Load(statePath);
            Assert.Equal(ConsoleStateLoadOutcome.LoadedPrimary, reloaded.Outcome);
            Assert.Single(reloaded.State!.AppBinding.Rules);
            Assert.Equal("cs2.exe", reloaded.State.AppBinding.Rules[0].ProcessName);
            Assert.Equal(TaskbarBluetoothBatteryStyle.HollowBatteryInside, reloaded.State.Preferences.TaskbarBluetooth.Style);
            Assert.Contains("VID_046D&PID_C35B", reloaded.State.Preferences.WirelessUsbOverrides.IncludedHardwareKeys);
            Assert.Contains("VID_046D&PID_C54D", reloaded.State.Preferences.WirelessUsbOverrides.IgnoredHardwareKeys);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TaskbarProjection_EdgeCases_NoBluetoothAdapterStandardL1BatteryOverflowAndDisabled()
    {
        var snap = new BluetoothSnapshot
        {
            HasBluetoothAdapter = false,
            IsBluetoothEnabled = false,
            UsbReceiverCount = 3,
            Devices = new List<BluetoothDeviceSnapshot>
            {
                new() { Id = "usb:1", Name = "PRO X SUPERLIGHT 2", Transport = BluetoothTransportKind.UsbWireless24G, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 85 },
                new() { Id = "usb:2", Name = "HID PowerPage Keyboard", Transport = BluetoothTransportKind.UsbWirelessReceiver, IsConnected = false, ConnectionState = WirelessConnectionState.ReceiverPresent, BatteryPercent = 72 },
                new() { Id = "usb:3", Name = "ATK F1 Extreme", Transport = BluetoothTransportKind.UsbWireless24G, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 40, IsCharging = true },
                new() { Id = "usb:4", Name = "Offline Dongle", Transport = BluetoothTransportKind.UsbWireless24G, IsConnected = false, ConnectionState = WirelessConnectionState.Offline, BatteryPercent = null }
            }
        };

        // Even with NO Bluetooth adapter on the PC, active USB wireless peripherals with battery render cleanly
        var proj = TaskbarBluetoothGeometry.ProjectDevices(snap, new TaskbarBluetoothSettings { Enabled = true, MaxVisibleDevices = 2, ShowDevicesWithoutBattery = false });
        Assert.True(proj.ShouldShow);
        Assert.Equal(2, proj.VisibleDevices.Count);
        Assert.Equal(1, proj.OverflowCount);
        Assert.Equal(3, proj.AllConnectedDevices.Count); // Offline excluded, ReceiverPresent with L1 battery included
        // Connected charging/battery devices rank ahead of L1 ReceiverPresent
        Assert.Equal("usb:3", proj.VisibleDevices[0].Id);
        Assert.Equal("usb:1", proj.VisibleDevices[1].Id);

        // Disabled setting hides everything immediately
        var projDisabled = TaskbarBluetoothGeometry.ProjectDevices(snap, new TaskbarBluetoothSettings { Enabled = false });
        Assert.False(projDisabled.ShouldShow);
        Assert.Empty(projDisabled.VisibleDevices);
    }

    [Fact]
    public void AllTwelveProtocolDecoders_RejectMalformedTruncatedAndOutOfRangeBuffersWithoutThrowing()
    {
        byte[][] malformedInputs =
        {
            Array.Empty<byte>(),
            new byte[] { 0x00 },
            new byte[] { 0xFF, 0xFF, 0xFF },
            new byte[8],
            Enumerable.Repeat((byte)0xFF, 90).ToArray(),
            new byte[91]
        };

        foreach (var buf in malformedInputs)
        {
            Assert.Null(WirelessProtocolDecoders.ParseLogitechUnifiedBattery0x1004(buf));
            Assert.Null(WirelessProtocolDecoders.ParseLogitechBatteryStatus0x1000(buf));
            Assert.Null(WirelessProtocolDecoders.ParseLogitechBatteryVoltage0x1001(buf));
            Assert.Null(WirelessProtocolDecoders.ParseLogitechPairingName0xB5(buf));
            Assert.Equal((null, null), WirelessProtocolDecoders.ParseRazerBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseRazerChargingResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseCompxBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseAsusRogBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseCorsairBragiBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseCorsairBragiChargingResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseCorsairVoidBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseSteelSeriesMouseKbBattery(buf, 0xD2));
            Assert.Null(WirelessProtocolDecoders.ParseSteelSeriesHeadsetBattery(buf, 0x18));
            Assert.Null(WirelessProtocolDecoders.ParseHyperXHaste2Battery(buf));
            Assert.Null(WirelessProtocolDecoders.ParseHyperXAlphaBattery(buf));
            Assert.Null(WirelessProtocolDecoders.ParseHyperXCloud3Battery(buf));
            Assert.Null(WirelessProtocolDecoders.ParseRapooPassiveHeartbeat0x07(buf));
            Assert.Null(WirelessProtocolDecoders.ParseGloriousPassiveReport0x06(buf));
            Assert.Null(WirelessProtocolDecoders.ParseZowieBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseEndgameGearBatteryResponse(buf));
            Assert.Null(WirelessProtocolDecoders.ParseKeyboardFeatureBatteryResponse(buf, 0x83, "Test"));
            Assert.Null(WirelessProtocolDecoders.ParseDualShock4UsbInputReport(buf));
            Assert.Null(WirelessProtocolDecoders.ParseDualSenseUsbInputReport(buf));
        }

        // XInput disconnected (0x00) reports explicit offline; invalid level returns null
        var xDisconnected = WirelessProtocolDecoders.MapXInputBatteryInfo(0x00, 0x03);
        Assert.NotNull(xDisconnected);
        Assert.False(xDisconnected!.IsOnline);
        Assert.Null(xDisconnected.BatteryPercent);
        Assert.Null(WirelessProtocolDecoders.MapXInputBatteryInfo(0x02, 0xFF));
    }

    [Fact]
    public void DiagnosticReport_IncludesUsbReceiverMetricsAndSanitizedWirelessChannel()
    {
        var state = new ConsoleFullState
        {
            Capabilities = new HardwareCapabilities { ShortModelName = "旷世 16 Pro", DeviceModel = "机械革命 旷世 16 Pro (GM6PQ7X)" }
        };
        var deep = new HardwareDiagnosticSnapshot
        {
            OsVersion = "Microsoft Windows NT 10.0.26100.0",
            Bluetooth = new BluetoothDiagnosticSummary
            {
                HasBluetoothAdapter = true,
                IsBluetoothEnabled = false,
                AdapterName = "Intel Wireless Bluetooth",
                AdapterStateSource = "WinRT-Radio(Off)",
                TotalDevices = 2,
                ConnectedDevices = 1,
                ReceiverPresentDevices = 1,
                UsbReceiverCount = 2,
                ConnectedWithBattery = 1,
                Channels = new List<BluetoothChannelDiagnostic>
                {
                    new("Win32-USB-Wireless-L1", true, 9, 2)
                },
                SanitizedDeviceLines = new List<string>
                {
                    "Mouse | UsbWireless24G | Connected | Sources=Win32-USB-Wireless-L1+Logitech-HID++2.0 | Proto=Logitech HID++ 2.0 | Battery=Logitech HID++ 0x1004(82%)",
                    "Keyboard | UsbWireless58G | ReceiverPresent | Sources=Win32-USB-Wireless-L1 | Proto=L1 通用 USB 枚举 | Battery=None"
                }
            }
        };

        string report = OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(state, "v1.3.0", Array.Empty<OemStartupDiagnosticEntry>(), deep);
        Assert.Contains("无线外设与蓝牙观测通道诊断", report);
        Assert.Contains("UsbReceivers=2", report);
        Assert.Contains("ReceiverPresent=1", report);
        Assert.Contains("Win32-USB-Wireless-L1", report);
        Assert.Contains("UsbWireless24G", report);
        Assert.Contains("UsbWireless58G", report);
    }

    [Fact]
    public void WirelessL2GraceTracker_PreservesBriefSleepAndDropsConfirmedOfflineOrUnplugged()
    {
        var tracker = new WirelessL2GraceTracker(
            maxConsecutiveMisses: 2,
            minConfirmWindow: TimeSpan.FromSeconds(25),
            maxGraceDuration: TimeSpan.FromSeconds(90));
        var t0 = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var present = new[] { "usb:VID_046D&PID_C54D:{rx1}" };

        var online = new BluetoothDeviceSnapshot
        {
            Id = "usb:VID_046D&PID_C54D:{rx1}:slot1",
            Name = "PRO X 2 DEX",
            Transport = BluetoothTransportKind.UsbWireless24G,
            IsConnected = true,
            ConnectionState = WirelessConnectionState.Connected,
            BatteryPercent = 82,
            BatterySource = "Logitech HID++ 0x1004"
        };
        var offline = online with { IsConnected = false, ConnectionState = WirelessConnectionState.Offline, BatteryPercent = null };

        // Baseline online sample recorded
        var r0 = tracker.Apply(new[] { online }, present, t0);
        Assert.Single(r0);
        Assert.Equal(82, r0[0].BatteryPercent);

        // Single miss or rapid burst retry (<25s) preserves last good connected battery (prevents taskbar flicker)
        var r1 = tracker.Apply(new[] { offline }, present, t0.AddSeconds(15));
        Assert.Equal(WirelessConnectionState.Connected, r1[0].EffectiveConnectionState);
        Assert.Equal(82, r1[0].BatteryPercent);

        var rBurst = tracker.Apply(new[] { offline }, present, t0.AddSeconds(18));
        Assert.Equal(WirelessConnectionState.Connected, rBurst[0].EffectiveConnectionState);
        Assert.Equal(82, rBurst[0].BatteryPercent);

        // Second+ miss past minConfirmWindow (>=25s since first miss) honestly transitions to Offline
        var rConfirmed = tracker.Apply(new[] { offline }, present, t0.AddSeconds(45));
        Assert.Equal(WirelessConnectionState.Offline, rConfirmed[0].EffectiveConnectionState);
        Assert.Null(rConfirmed[0].BatteryPercent);

        // Reconnect resets grace state, and physical receiver unplug drops immediately with zero grace
        tracker.Apply(new[] { online }, present, t0.AddSeconds(60));
        var rUnplugged = tracker.Apply(new[] { offline }, Array.Empty<string>(), t0.AddSeconds(61));
        Assert.Equal(WirelessConnectionState.Offline, rUnplugged[0].EffectiveConnectionState);
        Assert.Null(rUnplugged[0].BatteryPercent);
    }

    [Fact]
    public void Stage1Merge_PreservesConnectedBleGattBatteryAndAcceptsFreshXInput()
    {
        var prior = new List<BluetoothDeviceSnapshot>
        {
            new()
            {
                Id = "mac:3C:FA:06:0D:40:C0",
                Name = "Xbox Wireless Controller",
                Transport = BluetoothTransportKind.Ble,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 74,
                BatterySource = "BLE-GATT"
            },
            new()
            {
                Id = "xinput:wireless:0",
                Name = "Xbox 无线手柄",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 65,
                BatterySource = "Xbox XInput"
            }
        };

        var fresh = new List<BluetoothDeviceSnapshot>
        {
            // Non-deep Stage 1 tick where PnP lacks BLE GATT battery
            new()
            {
                Id = "mac:3C:FA:06:0D:40:C0",
                Name = "Xbox Wireless Controller",
                Transport = BluetoothTransportKind.Ble,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = null
            },
            // Fresh XInput Stage 1 tick with updated battery (65% -> 25%)
            new()
            {
                Id = "xinput:wireless:0",
                Name = "Xbox 无线手柄",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 25,
                BatterySource = "Xbox XInput"
            }
        };

        var merged = BluetoothDeviceService.MergeWithPriorUsbEnrichment(fresh, prior);
        var ble = Assert.Single(merged, d => d.Id == "mac:3C:FA:06:0D:40:C0");
        Assert.Equal(74, ble.BatteryPercent);

        var xinput = Assert.Single(merged, d => d.Id == "xinput:wireless:0");
        Assert.Equal(25, xinput.BatteryPercent);
    }

    [Fact]
    public void ReconcileBluetoothAndXInputGamepads_DeduplicatesBluetoothGamepadWhenNoXboxAdapterPresent()
    {
        var btList = new List<BluetoothDeviceSnapshot>
        {
            new()
            {
                Id = "mac:3C:FA:06:0D:40:C0",
                Name = "Xbox Wireless Controller",
                Category = BluetoothDeviceCategory.Gamepad,
                Transport = BluetoothTransportKind.Ble,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = null
            }
        };
        var usbList = new List<BluetoothDeviceSnapshot>
        {
            new()
            {
                Id = "xinput:wireless:0",
                Name = "Xbox 无线手柄",
                Category = BluetoothDeviceCategory.Gamepad,
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 65,
                BatterySource = "Xbox XInput"
            }
        };

        // Without physical Xbox Wireless Adapter: suppress duplicate fake 2.4G entry and borrow XInput battery
        var (dedupBt, dedupUsb, dedupCount) = BluetoothDeviceService.ReconcileBluetoothAndXInputGamepads(
            btList, usbList, receiverCount: 1, hasPhysicalXboxAdapter: false);
        Assert.Empty(dedupUsb);
        Assert.Equal(0, dedupCount);
        Assert.Single(dedupBt);
        Assert.Equal(65, dedupBt[0].BatteryPercent);

        // With physical Xbox Wireless Adapter: keep genuine 2.4G controller intact
        var (_, keptUsb, keptCount) = BluetoothDeviceService.ReconcileBluetoothAndXInputGamepads(
            btList, usbList, receiverCount: 1, hasPhysicalXboxAdapter: true);
        Assert.Single(keptUsb);
        Assert.Equal(1, keptCount);

        // Idle physical Xbox adapter plugged in (no active adapter child) + Bluetooth Xbox controller:
        // suppress spurious 2.4G fallback and apply WGI Bluetooth battery hint cleanly
        var hints = new List<UsbWirelessReceiverService.XboxBluetoothBatteryHint>
        {
            new(0x0B22, 70, false, "Xbox WGI")
        };
        var (hintedBt, suppressedUsb, suppressedCount) = BluetoothDeviceService.ReconcileBluetoothAndXInputGamepads(
            btList, usbList, receiverCount: 1, hasPhysicalXboxAdapter: true, hasActiveXboxAdapterChildren: false, xboxBtBatteryHints: hints);
        Assert.Empty(suppressedUsb);
        Assert.Equal(0, suppressedCount);
        Assert.Equal(70, hintedBt[0].BatteryPercent);
        Assert.Equal("Xbox WGI", hintedBt[0].BatterySource);
    }

    [Fact]
    public void XboxWgiTelemetry_ModelMappingBatteryReportAndLiveLifecycle_WorkDeterministically()
    {
        // Exact PID classification & model names (Elite Series 2 2.4G vs BLE, Series X|S, generic fallback)
        Assert.True(WirelessProtocolDecoders.IsXboxWirelessAdapterPid(0x02FE));
        Assert.True(WirelessProtocolDecoders.IsXboxBluetoothOnlyPid(0x0B22));
        Assert.False(WirelessProtocolDecoders.IsXboxBluetoothOnlyPid(0x0B00));
        Assert.Equal("Xbox Elite Wireless Controller Series 2", WirelessProtocolDecoders.ResolveXboxControllerModelName(0x0B00, "Xbox One Game Controller"));
        Assert.Equal("Xbox Wireless Controller (Series X|S)", WirelessProtocolDecoders.ResolveXboxControllerModelName(0x0B12));
        Assert.Equal("Xbox 无线手柄", WirelessProtocolDecoders.ResolveXboxControllerModelName(0x9999, "Controller (Xbox One For Windows)"));

        // WGI BatteryReport percentage & charging decoding
        var discharging = WirelessProtocolDecoders.MapWgiBatteryReport(Windows.System.Power.BatteryStatus.Discharging, 700, 1000);
        Assert.NotNull(discharging);
        Assert.Equal(70, discharging!.BatteryPercent);
        Assert.False(discharging.IsCharging);
        Assert.Equal("Xbox WGI", discharging.SourceTag);

        var charging = WirelessProtocolDecoders.MapWgiBatteryReport(Windows.System.Power.BatteryStatus.Charging, 450, 1000);
        Assert.NotNull(charging);
        Assert.Equal(45, charging!.BatteryPercent);
        Assert.True(charging.IsCharging);

        Assert.Null(WirelessProtocolDecoders.MapWgiBatteryReport(Windows.System.Power.BatteryStatus.NotPresent, null, null));

        // Live xbox:24g:* IDs update immediately in Stage 1 merge and bypass L2 grace tracker
        var prior = new List<BluetoothDeviceSnapshot>
        {
            new()
            {
                Id = "xbox:24g:0B00:0",
                Name = "Xbox Elite Wireless Controller Series 2",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 70,
                BatterySource = "Xbox WGI"
            }
        };
        var freshUpdated = new List<BluetoothDeviceSnapshot>
        {
            prior[0] with { BatteryPercent = 68 }
        };
        var merged = BluetoothDeviceService.MergeWithPriorUsbEnrichment(freshUpdated, prior);
        Assert.Equal(68, Assert.Single(merged).BatteryPercent);

        var tracker = new WirelessL2GraceTracker();
        var t0 = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var offlineXbox = prior[0] with { IsConnected = false, ConnectionState = WirelessConnectionState.Offline, BatteryPercent = null };
        tracker.Apply(prior, new[] { prior[0].Id }, t0);
        var afterOff = tracker.Apply(new[] { offlineXbox }, new[] { prior[0].Id }, t0.AddSeconds(5));
        Assert.Equal(WirelessConnectionState.Offline, Assert.Single(afterOff).EffectiveConnectionState);
    }

    [Fact]
    public void LogitechHidppHardening_RejectsCrossTalkedFirmwareFrameAndIsolatesProcessSwId()
    {
        // Real captured PRO X 2 DEX 0x0003 (DeviceFwVersion) Entity 0 Bootloader response ("BL28"):
        // resp[4]=0x01 (entityType=Bootloader), resp[5]=0x42 ('B'), resp[6]=0x4C ('L')
        // Must NEVER be parsed as 1% battery by 0x1004 / 0x1000 / 0x1001!
        byte[] bootloaderFwFrame =
        {
            0x11, 0x01, 0x02, 0x1A, 0x01, 0x42, 0x4C, 0x32, 0x38, 0x01,
            0x00, 0x05, 0x00, 0xAB, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        };
        Assert.Null(WirelessProtocolDecoders.ParseLogitechUnifiedBattery0x1004(bootloaderFwFrame));
        Assert.Null(WirelessProtocolDecoders.ParseLogitechBatteryStatus0x1000(bootloaderFwFrame));
        Assert.Null(WirelessProtocolDecoders.ParseLogitechBatteryVoltage0x1001(bootloaderFwFrame));

        // All-zero uninitialized UnifiedBattery frame also rejected
        byte[] zeroUnified = new byte[20];
        zeroUnified[0] = 0x11; zeroUnified[1] = 0x01; zeroUnified[2] = 0x06; zeroUnified[3] = 0x1A;
        Assert.Null(WirelessProtocolDecoders.ParseLogitechUnifiedBattery0x1004(zeroUnified));

        // Real captured PRO X 2 DEX 0x1004 UnifiedBattery response: 0x50=80%, coarse=0x08, status=0x00
        byte[] realBatFrame =
        {
            0x11, 0x01, 0x06, 0x1E, 0x50, 0x08, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        };
        var parsedBat = WirelessProtocolDecoders.ParseLogitechUnifiedBattery0x1004(realBatFrame);
        Assert.NotNull(parsedBat);
        Assert.Equal(80, parsedBat!.BatteryPercent);
        Assert.False(parsedBat.IsCharging);

        // Process-isolated software IDs guarantee Mechrevo.Console and Mechrevo.TrayOsd never share the same swId
        for (int pid = 100; pid < 120; pid++)
        {
            byte consoleSw = WirelessProtocolDecoders.SelectLogitechSoftwareId(pid, "Mechrevo.Console");
            byte traySw = WirelessProtocolDecoders.SelectLogitechSoftwareId(pid, "Mechrevo.TrayOsd");
            Assert.InRange(consoleSw, 0x08, 0x0E);
            Assert.InRange(traySw, 0x08, 0x0E);
            Assert.NotEqual(consoleSw, traySw);
            Assert.NotEqual(
                WirelessProtocolDecoders.SelectLogitechSoftwareId(pid, "Mechrevo.Console"),
                WirelessProtocolDecoders.SelectLogitechSoftwareId(pid + 1, "Mechrevo.TrayOsd"));
        }
    }

    [Fact]
    public void IncrementalUsbProbePartitionAndThirdPartyX360BrandAttribution_WorkDeterministically()
    {
        var now = new DateTime(2026, 12, 2, 0, 18, 0, DateTimeKind.Local);
        var priorDevices = new List<BluetoothDeviceSnapshot>
        {
            new()
            {
                Id = "usb:VID_046D&PID_C54D:{logi}:slot1",
                Name = "PRO X 2 DEX",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = true,
                ConnectionState = WirelessConnectionState.Connected,
                BatteryPercent = 80,
                BatterySource = "HID++ 2.0 UnifiedBattery",
                LastConnectedLocal = now.AddSeconds(-8)
            },
            new()
            {
                Id = "usb:VID_1532&PID_00B7:{razer}",
                Name = "Razer DeathAdder V3 Pro",
                Transport = BluetoothTransportKind.UsbWireless24G,
                IsConnected = false,
                ConnectionState = WirelessConnectionState.Offline,
                BatteryPercent = null,
                LastConnectedLocal = now.AddMinutes(-5)
            }
        };

        var freshL1 = new List<BluetoothDeviceSnapshot>
        {
            // Existing healthy Logitech receiver (must be carried forward during unrelated USB arrival)
            new()
            {
                Id = "usb:VID_046D&PID_C54D:{logi}",
                Name = "LIGHTSPEED Receiver",
                Transport = BluetoothTransportKind.UsbWireless24G,
                ConnectionState = WirelessConnectionState.ReceiverPresent
            },
            // Offline Razer receiver (must still be probed in case it woke up)
            new()
            {
                Id = "usb:VID_1532&PID_00B7:{razer}",
                Name = "Razer Receiver",
                Transport = BluetoothTransportKind.UsbWireless24G,
                ConnectionState = WirelessConnectionState.ReceiverPresent
            },
            // Newly plugged Flydigi dongle (not in prior -> must be probed immediately)
            new()
            {
                Id = "usb:VID_045E&PID_028E:{flydigi}",
                Name = "Controller (Flydigi 2.4G Android)",
                Transport = BluetoothTransportKind.UsbWireless24G,
                ConnectionState = WirelessConnectionState.ReceiverPresent
            }
        };

        var (toProbeInc, carriedInc) = UsbWirelessReceiverService.PartitionUsbReceiversForIncrementalProbe(
            freshL1,
            priorDevices,
            forceFullProbe: false,
            nowLocal: now);

        Assert.Single(carriedInc);
        Assert.Equal("PRO X 2 DEX", carriedInc[0].Name);
        Assert.Equal(80, carriedInc[0].BatteryPercent);
        Assert.Equal(2, toProbeInc.Count);
        Assert.DoesNotContain(toProbeInc, d => d.Id == "usb:VID_046D&PID_C54D:{logi}");
        Assert.Contains(toProbeInc, d => d.Id == "usb:VID_1532&PID_00B7:{razer}");
        Assert.Contains(toProbeInc, d => d.Id == "usb:VID_045E&PID_028E:{flydigi}");

        // Full periodic/manual probe always probes every receiver
        var (toProbeFull, carriedFull) = UsbWirelessReceiverService.PartitionUsbReceiversForIncrementalProbe(
            freshL1,
            priorDevices,
            forceFullProbe: true,
            nowLocal: now);
        Assert.Empty(carriedFull);
        Assert.Equal(3, toProbeFull.Count);

        // Unplugged Logitech receiver is never resurrected into carriedForward
        var freshWithoutLogi = freshL1.Where(d => !d.Id.Contains("046D")).ToList();
        var (toProbeDrop, carriedDrop) = UsbWirelessReceiverService.PartitionUsbReceiversForIncrementalProbe(
            freshWithoutLogi,
            priorDevices,
            forceFullProbe: false,
            nowLocal: now);
        Assert.Empty(carriedDrop);
        Assert.Equal(2, toProbeDrop.Count);

        // Third-party brand inference overrides Microsoft VID_045E spoofing cleanly without touching genuine Xbox devices
        Assert.Equal(
            "Flydigi",
            WirelessProtocolDecoders.InferThirdPartyBrandFromMetadata(@"Controller (Flydigi 2.4G Android) USB\VID_045E&PID_028E\FLYDIGI_2.4G_X360"));
        Assert.Equal(
            "8BitDo",
            WirelessProtocolDecoders.InferThirdPartyBrandFromMetadata("8BitDo Ultimate 2.4G Wireless Controller"));
        Assert.Null(
            WirelessProtocolDecoders.InferThirdPartyBrandFromMetadata(@"Xbox 360 Controller for Windows USB\VID_045E&PID_028E\123456"));
    }
}

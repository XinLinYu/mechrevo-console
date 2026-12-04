using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

public class CompatibilityBluetoothAndBindingTests
{
    [Fact]
    public void AppBindingEvaluator_RestoresBaselineOnExitEvenAfterManualOverrideAndRetriggersNextLaunch()
    {
        var eval = new AppBindingEvaluator();
        var cfg = new AppBindingConfig
        {
            GlobalEnabled = true,
            NotifyOnSwitch = true,
            Rules = new List<AppProfileBindingRule>
            {
                new() { Id = "g1", AppName = "Elden Ring", ProcessName = "eldenring.exe", TargetMode = OperatingMode.Turbo, EnableFanBoost = false, Enabled = true }
            }
        };

        // 1. Pre-game Balanced -> game starts -> switches to Turbo
        var a1 = eval.Evaluate(cfg, new[] { "eldenring" }, OperatingMode.Balanced, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a1.ShouldApply);
        Assert.Equal(OperatingMode.Turbo, a1.TargetMode);

        // 2. User manually switches to Office while game is running -> evaluator MUST NOT override user back to Turbo
        eval.NotifyManualOverride();
        var a2 = eval.Evaluate(cfg, new[] { "eldenring" }, OperatingMode.Office, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.False(a2.ShouldApply);

        // 3. Game exits -> MUST restore back to pre-game Balanced baseline despite manual override during play
        var a3 = eval.Evaluate(cfg, Array.Empty<string>(), OperatingMode.Office, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a3.ShouldApply);
        Assert.True(a3.IsRestore);
        Assert.Equal(OperatingMode.Balanced, a3.TargetMode);
        Assert.False(a3.TargetFanBoost);

        // 4. User launches game a SECOND time -> MUST automatically switch to Turbo again
        var a4 = eval.Evaluate(cfg, new[] { "eldenring" }, OperatingMode.Balanced, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a4.ShouldApply);
        Assert.False(a4.IsRestore);
        Assert.Equal(OperatingMode.Turbo, a4.TargetMode);
    }

    [Fact]
    public void AppBindingEvaluator_SkipsRedundantWriteIfManualModeAlreadyEqualsBaselineButStillResetsForNextLaunch()
    {
        var eval = new AppBindingEvaluator();
        var cfg = new AppBindingConfig
        {
            GlobalEnabled = true,
            Rules = new List<AppProfileBindingRule>
            {
                new() { Id = "g1", AppName = "CS2", ProcessName = "cs2.exe", TargetMode = OperatingMode.Turbo, Enabled = true }
            }
        };

        var start = eval.Evaluate(cfg, new[] { "cs2" }, OperatingMode.Balanced, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(start.ShouldApply);
        Assert.Equal(OperatingMode.Turbo, start.TargetMode);

        // User manually switched back to Balanced while playing
        eval.NotifyManualOverride();
        var exit = eval.Evaluate(cfg, Array.Empty<string>(), OperatingMode.Balanced, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.False(exit.ShouldApply); // Already at baseline Balanced -> no redundant EC write

        // Next launch must still auto-switch to Turbo
        var relaunch = eval.Evaluate(cfg, new[] { "cs2" }, OperatingMode.Balanced, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(relaunch.ShouldApply);
        Assert.Equal(OperatingMode.Turbo, relaunch.TargetMode);
    }

    [Fact]
    public void HardwareCompatibilityEvaluator_FiltersPlaceholdersAndBlocksUnadaptedDesktop()
    {
        var asusDesktop = new SmbiosIdentity(
            SystemManufacturer: "ASUS",
            SystemModel: "System Product Name",
            ProductName: "System Product Name",
            BaseBoardManufacturer: "ASUSTeK COMPUTER INC.",
            BaseBoardProduct: "TX GAMING B850M WIFI W",
            BiosVersion: "1204");

        var res = HardwareCompatibilityEvaluator.Evaluate(asusDesktop, ecChannelReady: false, ecProjectId: null);
        Assert.False(res.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.Blocked, res.Tier);
        Assert.False(res.CanUnlockExperimental);
        Assert.Equal("ASUS TX GAMING B850M WIFI W", res.ShortModelName);
        Assert.Equal("ASUS TX GAMING B850M WIFI W", res.FullModelName);
        Assert.NotEmpty(res.UserNotice);

        // Even with a matching fingerprint, a non-Mechrevo desktop MUST remain strictly blocked!
        var stillBlocked = HardwareCompatibilityEvaluator.Evaluate(
            asusDesktop,
            ecChannelReady: false,
            ecProjectId: null,
            acceptedExperimentalFingerprint: res.HardwareFingerprint);
        Assert.False(stillBlocked.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.Blocked, stillBlocked.Tier);

        var forced = HardwareCompatibilityEvaluator.Evaluate(asusDesktop, ecChannelReady: false, ecProjectId: null, forceCompatible: true);
        Assert.True(forced.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.Verified, forced.Tier);
    }

    [Fact]
    public void HardwareCompatibilityEvaluator_AllowsVerifiedGm6pq7xAndPreservesRealModelNameForOtherMechrevoModels()
    {
        var realGm6pq7x = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "GM6PQ7X",
            ProductName: "GM6PQ7X",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6PQ7X",
            BiosVersion: "N.1.06MRO16");

        // Real GM6PQ7X before service takeover (EC temporarily inaccessible) MUST pass gate as Verified!
        var resNoEc = HardwareCompatibilityEvaluator.Evaluate(realGm6pq7x, ecChannelReady: false, ecProjectId: null);
        Assert.True(resNoEc.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.Verified, resNoEc.Tier);
        Assert.Equal("旷世 16 Pro", resNoEc.ShortModelName);
        Assert.Equal("GM6PQ7X", resNoEc.MatchedProfileId);

        // Placeholder SMBIOS + Mechrevo vendor + verified EC ProjectId 16 still passes as Verified
        var placeholderMechrevoPid16 = new SmbiosIdentity(
            "MECHREVO", "To be filled by O.E.M.", "System Product Name", "Uniwill", "Default string", "1.0");
        var resPlaceholder = HardwareCompatibilityEvaluator.Evaluate(placeholderMechrevoPid16, ecChannelReady: true, ecProjectId: 16);
        Assert.True(resPlaceholder.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.Verified, resPlaceholder.Tier);
        Assert.Equal("旷世 16 Pro", resPlaceholder.ShortModelName);

        // Distinct Mechrevo model (e.g. Aurora X 4070 / GM6IR0X) sharing EC ProjectId 16:
        // MUST keep its real SMBIOS model name (NEVER overwritten to Kuangshi 16 Pro!) and enter ExperimentalCandidate!
        var auroraX = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "GM6IR0X",
            ProductName: "GM6IR0X",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6IR0X",
            BiosVersion: "N.1.12MRO05");
        var resAurora = HardwareCompatibilityEvaluator.Evaluate(auroraX, ecChannelReady: true, ecProjectId: 16);
        Assert.False(resAurora.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, resAurora.Tier);
        Assert.True(resAurora.CanUnlockExperimental);
        Assert.DoesNotContain("旷世", resAurora.ShortModelName);
        Assert.DoesNotContain("旷世", resAurora.FullModelName);
        Assert.Contains("GM6IR0X", resAurora.FullModelName);

        // Unlocking with a wrong/other-PC fingerprint MUST stay locked
        var resWrongFp = HardwareCompatibilityEvaluator.Evaluate(
            auroraX, ecChannelReady: true, ecProjectId: 16, acceptedExperimentalFingerprint: "DEADBEEF00000000");
        Assert.False(resWrongFp.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, resWrongFp.Tier);

        // Unlocking with matching SMBIOS fingerprint unlocks ExperimentalUnlocked while keeping honest model name
        var resUnlocked = HardwareCompatibilityEvaluator.Evaluate(
            auroraX, ecChannelReady: true, ecProjectId: 16, acceptedExperimentalFingerprint: resAurora.HardwareFingerprint);
        Assert.True(resUnlocked.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, resUnlocked.Tier);
        Assert.DoesNotContain("旷世", resUnlocked.FullModelName);
        Assert.Contains("GM6IR0X", resUnlocked.FullModelName);

        // Unverified Mechrevo model with different EC ProjectId OR broken EC but OEM environment installed -> ExperimentalCandidate
        var unverifiedMechrevo = new SmbiosIdentity("MECHREVO", "JiaoLong 16 Pro", "JL16P", "MECHREVO", "JL16P", "1.0");
        var resUnverified = HardwareCompatibilityEvaluator.Evaluate(unverifiedMechrevo, ecChannelReady: true, ecProjectId: 99);
        Assert.False(resUnverified.IsCompatible);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, resUnverified.Tier);
        Assert.Contains("JiaoLong 16 Pro", resUnverified.FullModelName);
        Assert.Contains("JL16P", resUnverified.FullModelName);

        var resOemOnly = HardwareCompatibilityEvaluator.Evaluate(unverifiedMechrevo, ecChannelReady: false, ecProjectId: null, oemEnvironmentDetected: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, resOemOnly.Tier);
    }

    [Fact]
    public void OemDiscovery_ProtectsKernelDriversFiltersNonOemAndBuildsPrivacySafeDiagnostics()
    {
        // Kernel drivers must NEVER be treated as OEM user-mode control center targets
        Assert.True(OemEnvironmentDiscovery.IsKernelDriverName("UWACPIDriver"));
        Assert.True(OemEnvironmentDiscovery.IsKernelDriverName("ACPIDriver"));
        Assert.False(OemEnvironmentDiscovery.MatchesOemControlCenterToken("UWACPIDriver"));
        Assert.False(OemEnvironmentDiscovery.MatchesOemControlCenterToken("ACPIDriver"));

        // Non-OEM / our own processes must be excluded
        Assert.False(OemEnvironmentDiscovery.MatchesOemControlCenterToken("Microsoft.GamingServices_8wekyb3d8bbwe"));
        Assert.False(OemEnvironmentDiscovery.MatchesOemControlCenterToken("Microsoft.GamingApp_8wekyb3d8bbwe"));
        Assert.False(OemEnvironmentDiscovery.MatchesOemControlCenterToken("Mechrevo.Console"));
        Assert.False(OemEnvironmentDiscovery.MatchesOemControlCenterToken("MechrevoTrayOsd"));

        // Genuine OEM control center variants across generations must match
        Assert.True(OemEnvironmentDiscovery.MatchesOemControlCenterToken("ControlCenter3_h329z55cwnj8g"));
        Assert.True(OemEnvironmentDiscovery.MatchesOemControlCenterToken("ControlCenter5_abcdef123456"));
        Assert.True(OemEnvironmentDiscovery.MatchesOemControlCenterToken("GamingCenter"));
        Assert.True(OemEnvironmentDiscovery.MatchesOemControlCenterToken("GCUService"));
        Assert.True(OemEnvironmentDiscovery.MatchesOemControlCenterToken("机械革命电竞控制台"));

        // Monitor hardware ID parser extracts diverse panel models cleanly
        Assert.Equal("BOE0A3B", HardwareCompatibilityEvaluator.ParseMonitorHardwareId(@"DISPLAY\BOE0A3B\4&1a2b3c4d&0&UID265988_0"));
        Assert.Equal("CSO1620", HardwareCompatibilityEvaluator.ParseMonitorHardwareId(@"MONITOR\CSO1620\{4d36e96e-e325-11ce-bfc1-08002be10318}\0001"));
        Assert.Equal("", HardwareCompatibilityEvaluator.ParseMonitorHardwareId("Generic PnP Monitor"));

        // Path sanitization scrubs Windows usernames
        Assert.Equal(@"C:\Users\<USER>\AppData\Roaming\App.exe", OemEnvironmentDiscovery.SanitizeUserPaths(@"C:\Users\AliceSmith\AppData\Roaming\App.exe"));

        // Diagnostic report contains expected technical fields without leaking computer name or username
        var fakeState = new ConsoleFullState
        {
            Capabilities = new HardwareCapabilities
            {
                DeviceModel = "机械革命 GM6IR0X",
                ShortModelName = "机械革命 GM6IR0X",
                SystemManufacturer = "MECHREVO",
                SystemModel = "GM6IR0X",
                ProductName = "GM6IR0X",
                BaseBoardManufacturer = "MECHREVO",
                BaseBoardProduct = "GM6IR0X",
                BiosVersion = "N.1.12MRO05",
                EcVersion = "1.08",
                ProjectId = 16,
                PanelModel = "2560 × 1600 · 165Hz (CSO1620)",
                PanelHardwareId = "CSO1620",
                CompatibilityTier = HardwareCompatibilityTier.ExperimentalCandidate,
                CompatibilityFingerprint = "0123456789ABCDEF",
                AcpiDriverReady = true,
                OemEnvironmentDetected = true
            }
        };
        var oemEntries = new List<OemStartupDiagnosticEntry>
        {
            new("Service", "GCUBridge", "Disabled / Stopped"),
            new("UWP StartupTask", "ControlCenter5_test\\ControlCenterTray", "Enabled(2)")
        };

        string report = OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(fakeState, "v1.2.0", oemEntries);
        Assert.Contains("GM6IR0X", report);
        Assert.Contains("CSO1620", report);
        Assert.Contains("EcProjectId", report);
        Assert.Contains("ControlCenter5_test\\ControlCenterTray", report);
        Assert.Contains("自动去敏", report);
    }

    [Fact]
    public void BluetoothClassifier_ClassifiesAllCategoriesAndDeduplicatesContainerNodes()
    {
        Assert.Equal(BluetoothDeviceCategory.Gamepad, BluetoothDeviceClassifier.Classify("Xbox Wireless Controller", new[] { "Input.Gaming.Gamepad" }, null, null));
        Assert.Equal(BluetoothDeviceCategory.Earbuds, BluetoothDeviceClassifier.Classify("AirPods Pro", new[] { "Audio.Headset" }, null, null));
        Assert.Equal(BluetoothDeviceCategory.Headphones, BluetoothDeviceClassifier.Classify("WH-1000XM5", new[] { "Audio.Headphone" }, null, null));
        Assert.Equal(BluetoothDeviceCategory.Speaker, BluetoothDeviceClassifier.Classify("Portable", null, 0x240414, null)); // Major 0x04 Audio, Minor 0x05 Loudspeaker
        Assert.Equal(BluetoothDeviceCategory.Mouse, BluetoothDeviceClassifier.Classify("Pointer", null, null, 0x03C2));
        Assert.Equal(BluetoothDeviceCategory.Keyboard, BluetoothDeviceClassifier.Classify("Deck", null, null, 0x03C1));
        Assert.Equal(BluetoothDeviceCategory.Wearable, BluetoothDeviceClassifier.Classify("Garmin Watch", null, null, null));
        Assert.Equal(BluetoothDeviceCategory.Phone, BluetoothDeviceClassifier.Classify("iPhone 16 Pro", null, null, null));
        Assert.Equal(BluetoothDeviceCategory.TabletLaptop, BluetoothDeviceClassifier.Classify("iPad Pro", null, null, null));
        Assert.Equal(BluetoothDeviceCategory.Generic, BluetoothDeviceClassifier.Classify("Custom Sensor", null, null, null));

        // Multi-node ContainerId deduplication: Classic AEP + Hands-Free HFP Battery PnP + BLE AEP -> 1 DualMode device
        string cid = "{11111111-2222-3333-4444-555555555555}";
        var rawNodes = new[]
        {
            new RawBluetoothNode("Bluetooth#Bluetooth00:11-88:c9:e8:42:1a:09", "WH-1000XM5", cid, "88c9e8421a09",
                IsBle: false, IsClassic: true, IsConnected: true, IsPaired: true, Manufacturer: "Sony", ModelName: "WH-1000XM5",
                ClassOfDevice: 0x240418, BleAppearance: null, ContainerCategories: new[] { "Audio.Headphone" },
                BatteryPercent: null, IsCharging: null, SignalDbm: -48, LastConnectedLocal: null, BatterySubLabel: null,
                ServiceHints: new[] { "A2DP" }),
            new RawBluetoothNode("BTHENUM\\{0000111e-0000-1000-8000-00805f9b34fb}\\88c9e8421a09", "WH-1000XM5 Hands-Free AG Audio", cid, "88c9e8421a09",
                IsBle: false, IsClassic: true, IsConnected: true, IsPaired: true, Manufacturer: "Sony", ModelName: null,
                ClassOfDevice: null, BleAppearance: null, ContainerCategories: Array.Empty<string>(),
                BatteryPercent: 76, IsCharging: null, SignalDbm: null, LastConnectedLocal: null, BatterySubLabel: null,
                ServiceHints: new[] { "Hands-Free" }),
            new RawBluetoothNode("BluetoothLE#BluetoothLE00:11-88:c9:e8:42:1a:09", "LE-WH-1000XM5", cid, "88:C9:E8:42:1A:09",
                IsBle: true, IsClassic: false, IsConnected: true, IsPaired: true, Manufacturer: null, ModelName: null,
                ClassOfDevice: null, BleAppearance: null, ContainerCategories: Array.Empty<string>(),
                BatteryPercent: null, IsCharging: true, SignalDbm: null, LastConnectedLocal: null, BatterySubLabel: null,
                ServiceHints: Array.Empty<string>())
        };

        var merged = BluetoothDeviceClassifier.MergeRawNodes(rawNodes);
        Assert.Single(merged);
        var dev = merged[0];
        Assert.Equal("WH-1000XM5", dev.Name);
        Assert.Equal(BluetoothTransportKind.DualMode, dev.Transport);
        Assert.Equal(BluetoothDeviceCategory.Headphones, dev.Category);
        Assert.Equal("88:C9:E8:42:1A:09", dev.MacAddress);
        Assert.Equal(76, dev.BatteryPercent);
        Assert.True(dev.IsCharging);
        Assert.Equal("信号极佳", dev.SignalLabel);
    }

    [Fact]
    public void BluetoothGattParsers_DecodeBatteryPowerStateAndLevelStatusAccurately()
    {
        // UUID 0x2A1A: bits 4-5 == 2 -> Charging (0b00_10_00_00 = 0x20)
        Assert.Equal(true, BluetoothDeviceClassifier.ParseGattBatteryPowerStateCharging(new byte[] { 0x2A }));
        // bits 4-5 == 1 -> Not Charging (0b00_01_00_00 = 0x10)
        Assert.Equal(false, BluetoothDeviceClassifier.ParseGattBatteryPowerStateCharging(new byte[] { 0x1A }));
        // bits 4-5 == 0 -> Unknown
        Assert.Null(BluetoothDeviceClassifier.ParseGattBatteryPowerStateCharging(new byte[] { 0x0A }));

        // UUID 0x2BED: flags=0x02 (Battery Level present, no identifier), powerState bits 5-6 = 1 (Charging -> 0x0020), level = 84%
        var (pct, chg) = BluetoothDeviceClassifier.ParseGattBatteryLevelStatus(new byte[] { 0x02, 0x20, 0x00, 84 });
        Assert.Equal(84, pct);
        Assert.Equal(true, chg);
    }

    private sealed class ReadOnlySpyEcTransport : IEcTransport
    {
        private readonly Dictionary<ushort, byte> _regs;
        public int WriteAttempts { get; private set; }
        public bool IsAvailable => true;
        public bool NativeIoctlAvailable => true;
        public bool BiosWmiAvailable => false;

        public ReadOnlySpyEcTransport(Dictionary<ushort, byte> regs) => _regs = regs;

        public bool TryReadByte(ushort address, out byte value) => _regs.TryGetValue(address, out value);

        public bool TryWriteByte(ushort address, byte value)
        {
            WriteAttempts++;
            throw new InvalidOperationException($"Diagnostic probe MUST be strictly read-only, attempted write to EC[{address}]=0x{value:X2}");
        }
    }

    [Fact]
    public void DeepDiagnostics_ParsesUefiStructExactOffsetsAndHandlesTruncatedBuffers()
    {
        var src = new UniwillNvramStruct
        {
            OemBoardSsid = 0x1D051558,
            SupportByte = 0x03A5,
            ProjectID = 16,
            KeyboardType = 2,
            CustomerList = 17,
            RGBLightbarMode = 0,
            ColorCalibrationSupport = 1,
            RGBKeyboard1A = new byte[8],
            RGBKeyboard08 = new byte[8],
            SmartLightbar1A = new byte[8],
            SmartLightbar08 = new byte[8],
            PowerMode = 2,
            BatteryLimitation = 1,
            ChargeMaximumLimit = 80,
            ChargeMinimumLimit = 70,
            ICpuCoreVoltageOffsetMaximum = 150,
            ICpuCoreVoltageOffsetMinimum = 0,
            ACpuOverClockSupport = 0,
            APVersionCheck = 25,
            ACRecoverySupport = 1,
            ACRecoveryStatus = 1,
            MemoryOverClockSupport = 1,
            OemDisplayMode = 4,
            FnKeyStatus = 1,
            PowerPhase = 8,
            ICpuCoreVoltageOffsetSupport = 1,
            ICpuCoreVoltageOffsetRangeType = 2,
            CPUPerformanceAndOverClockMenuSupport = 255,
            CPUPerformanceAndOverClockMenuSwitch = 1,
            Reserved = new byte[76]
        };

        int size = System.Runtime.InteropServices.Marshal.SizeOf<UniwillNvramStruct>();
        Assert.Equal(188, size);
        byte[] raw = new byte[size];
        IntPtr ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(src, ptr, false);
            System.Runtime.InteropServices.Marshal.Copy(ptr, raw, 0, size);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }

        var parsed = HardwareDiagnosticCollector.ParseUefiCapabilities(raw, size, NativeUefiTransport.OemMagicVarName);
        Assert.Equal(NativeUefiTransport.OemMagicVarName, parsed.VariableName);
        Assert.Equal(size, parsed.RawSize);
        Assert.Equal(0x1D051558u, parsed.OemBoardSsid);
        Assert.Equal((ushort)0x03A5, parsed.SupportByte);
        Assert.Equal((byte)16, parsed.ProjectId);
        Assert.Equal((byte)25, parsed.ApVersionCheck);
        Assert.Equal((byte)2, parsed.KeyboardType);
        Assert.Equal((byte)17, parsed.CustomerList);
        Assert.Equal((byte)1, parsed.ColorCalibrationSupport);
        Assert.Equal((byte)4, parsed.OemDisplayMode);
        Assert.Equal((byte)80, parsed.ChargeMaximumLimit);
        Assert.Equal((byte)70, parsed.ChargeMinimumLimit);
        Assert.Equal((byte)1, parsed.ICpuCoreVoltageOffsetSupport);
        Assert.Equal((ushort)150, parsed.ICpuCoreVoltageOffsetMax);
        Assert.Equal((byte)8, parsed.PowerPhase);
        Assert.Equal((byte)255, parsed.CpuPerfOcMenuSupport);
        Assert.Equal((byte)1, parsed.CpuPerfOcMenuSwitch);

        // Truncated 16-byte buffer safely parses header, marks OemDisplayModePresent=false, and NEVER reports "无硬件 MUX (0xFF)"
        var partial = HardwareDiagnosticCollector.ParseUefiCapabilities(raw[..16], 16, NativeUefiTransport.OemMagicVarName);
        Assert.Equal(16, partial.RawSize);
        Assert.Equal(0x1D051558u, partial.OemBoardSsid);
        Assert.Equal((byte)16, partial.ProjectId);
        Assert.Equal((byte)0xFF, partial.OemDisplayMode);
        Assert.Equal(false, partial.OemDisplayModePresent);

        var shortReport = OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(
            new ConsoleFullState(),
            "v1.3.4",
            Array.Empty<OemStartupDiagnosticEntry>(),
            new HardwareDiagnosticSnapshot
            {
                UefiStructAvailable = false,
                UefiVariableName = NativeUefiTransport.OemMagicVarName,
                UefiRawSize = 16,
                UefiExpectedSize = size,
                UefiCapabilities = partial
            });
        Assert.Contains("未包含模式字节", shortReport);
        Assert.DoesNotContain("无硬件 MUX (0xFF)", shortReport);

        // Full-size 188B table with actual 0xFF at offset 98 MUST still report "无硬件 MUX (0xFF)"
        byte[] noMuxRaw = (byte[])raw.Clone();
        noMuxRaw[NativeUefiTransport.OemDisplayModeOffset] = 0xFF;
        var noMuxParsed = HardwareDiagnosticCollector.ParseUefiCapabilities(noMuxRaw, size, NativeUefiTransport.OemMagicVarName);
        Assert.Equal(true, noMuxParsed.OemDisplayModePresent);
        var noMuxReport = OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(
            new ConsoleFullState(),
            "v1.3.4",
            Array.Empty<OemStartupDiagnosticEntry>(),
            new HardwareDiagnosticSnapshot
            {
                UefiStructAvailable = true,
                UefiVariableName = NativeUefiTransport.OemMagicVarName,
                UefiRawSize = size,
                UefiExpectedSize = size,
                UefiCapabilities = noMuxParsed
            });
        Assert.Contains("无硬件 MUX (0xFF)", noMuxReport);
    }

    [Fact]
    public void DeepDiagnostics_EcProbeIsStrictlyReadOnlyAndRendersCompleteSanitizedReport()
    {
        var regs = new Dictionary<ushort, byte>
        {
            [EcRegisterMap.SystemId] = 0x00,
            [EcRegisterMap.AdapterWattInfo] = 0x0A, // 230W + TurboBit(1)
            [EcRegisterMap.ProjectId] = 16,
            [EcRegisterMap.BiosProjectId] = 12,
            [EcRegisterMap.SupportByte2] = 0x04,    // SingleZone RGB
            [EcRegisterMap.SupportByte6] = 0x40,    // RamFan 1.5
            [EcRegisterMap.ApBiosControl] = 64,
            [EcRegisterMap.AcRecoveryEc] = 0x80,
            [EcRegisterMap.ApOemByte10CustomLight] = 0x04,
            [EcRegisterMap.ApOemByteB] = 0x01,
            [EcRegisterMap.FanModeControl] = 0x10,  // Turbo
            [EcRegisterMap.CpuVrmCurrentLimit] = 65,
            [EcRegisterMap.CpuVrmMaxCurrentLimit] = 120,
            [EcRegisterMap.EcDefaultMode] = 0x01,
            [EcRegisterMap.PowerLightLedPwm] = 0x64,
            [EcRegisterMap.OfficePl1Default] = 45,
            [EcRegisterMap.OfficePl2Default] = 55,
            [EcRegisterMap.OfficePl4Default] = 180,
            [EcRegisterMap.GamingPl1Default] = 75,
            [EcRegisterMap.GamingPl2Default] = 95,
            [EcRegisterMap.GamingPl4Default] = 200,
            [EcRegisterMap.TurboPl1Default] = 125,
            [EcRegisterMap.TurboPl2Default] = 150,
            [EcRegisterMap.TurboPl4Default] = 230,
            [EcRegisterMap.Pl1Setting] = 125,
            [EcRegisterMap.Pl2Setting] = 150,
            [EcRegisterMap.Pl4Setting] = 230,
            [EcRegisterMap.CpuFanRpmHigh] = 0x0B,
            [EcRegisterMap.CpuFanRpmLow] = 0xB8,    // 3000 RPM
            [EcRegisterMap.CpuFanDutyX2] = 110,     // 55%
            [EcRegisterMap.GpuFanRpmHigh] = 0x0A,
            [EcRegisterMap.GpuFanRpmLow] = 0xF0,    // 2800 RPM
            [EcRegisterMap.GpuFanDutyX2] = 100,     // 50%
            [EcRegisterMap.BatteryChargeLimitUp] = 80,
            [EcRegisterMap.BatteryChargeLimitDn] = 70,
            [EcRegisterMap.KbPowerAndBright] = 0x80,
            [EcRegisterMap.RgbLevelR] = 50,
            [EcRegisterMap.RgbLevelG] = 40,
            [EcRegisterMap.RgbLevelB] = 40
        };
        // Seed RAM Fan 1.5 sample registers for indices 0, 3, 6, 8, 10
        for (int i = 0; i < 16; i++)
        {
            regs[(ushort)(EcRegisterMap.RamFanCpuUpTBase + i)] = (byte)(45 + i * 5);
            regs[(ushort)(EcRegisterMap.RamFanCpuDownTBase + i)] = (byte)(41 + i * 5);
            regs[(ushort)(EcRegisterMap.RamFanCpuDutyBase + i)] = (byte)(40 + i * 10);
            regs[(ushort)(EcRegisterMap.RamFanGpuUpTBase + i)] = (byte)(45 + i * 5);
            regs[(ushort)(EcRegisterMap.RamFanGpuDownTBase + i)] = (byte)(41 + i * 5);
            regs[(ushort)(EcRegisterMap.RamFanGpuDutyBase + i)] = (byte)(40 + i * 10);
        }

        var spyEc = new ReadOnlySpyEcTransport(regs);
        var ecDiag = HardwareDiagnosticCollector.ProbeEcRegisters(spyEc);
        Assert.Equal(0, spyEc.WriteAttempts);
        Assert.Equal((byte)16, ecDiag.ProjectId);
        Assert.Equal((byte)125, ecDiag.TurboPl1);
        Assert.Equal(3000, ecDiag.CpuFanRpm);
        Assert.Equal(55, ecDiag.CpuFanDutyPercent);
        Assert.False(ecDiag.RamFan3TableActive);
        Assert.Contains("[8]:", ecDiag.RamFanCpuSample);

        // HID sanitization strips serial / instance suffixes
        string hid1 = HardwareDiagnosticCollector.SanitizeHidPnpDevice(
            @"HID\VID_048D&PID_CE00&MI_01\7&12345678&0&0000", "ITE Device(8291)");
        Assert.Equal("VID_048D&PID_CE00&MI_01 (ITE Device(8291))", hid1);
        Assert.DoesNotContain("12345678", hid1);

        string hid2 = HardwareDiagnosticCollector.SanitizeHidPnpDevice(
            @"USB\VID_048D&PID_600B\SN9988776655", "ITE RGB Keyboard");
        Assert.Equal("VID_048D&PID_600B (ITE RGB Keyboard)", hid2);
        Assert.DoesNotContain("SN9988776655", hid2);

        // nvidia-smi parser extracts TGP bounds cleanly
        var gpu = HardwareDiagnosticCollector.ParseNvidiaSmiCsvLine(
            "NVIDIA GeForce RTX 4070 Laptop GPU, 566.36, 0x282010DE, 0x1D051558, 115.00, 35.00, 140.00, 115.00");
        Assert.NotNull(gpu);
        Assert.Equal(115.0, gpu!.DefaultPowerLimitWatts);
        Assert.Equal(140.0, gpu.MaxPowerLimitWatts);
        Assert.Equal("0x1D051558", gpu.PciSubDeviceId);

        // Full Markdown report integrates all deep sections + checklist
        var state = new ConsoleFullState
        {
            Capabilities = new HardwareCapabilities
            {
                DeviceModel = "机械革命 极光X",
                ShortModelName = "机械革命 极光X",
                SystemManufacturer = "MECHREVO",
                SystemModel = "Jiguang X",
                BaseBoardProduct = "GM6IX7X",
                ProjectId = 16,
                CompatibilityTier = HardwareCompatibilityTier.ExperimentalCandidate,
                CompatibilityFingerprint = "ABCDEF0123456789",
                AcpiDriverReady = true,
                UefiReady = true,
                OemEnvironmentDetected = true
            }
        };
        var deep = new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = true,
            CollectorIsAdmin = true,
            OsVersion = "Microsoft Windows NT 10.0.26100.0",
            PlatformVendor = "Intel",
            NativeAcpiIoctlReady = true,
            BiosWmiEcReady = true,
            UefiStructAvailable = true,
            UefiVariableName = NativeUefiTransport.OemMagicVarName,
            UefiRawSize = 188,
            UefiExpectedSize = 188,
            SmartApcTableSummary = "PL1=145W, PL2=145W, PL4=174W, DefaultTGP=50W",
            OemGpuDllFound = true,
            NvControlDllReady = true,
            OemRegistryPresent = true,
            OemMetaValues = new Dictionary<string, string> { ["AppVersion"] = "5.56.60.20", ["CustomizeTarget"] = "56" },
            OemItemSupport = new Dictionary<string, string> { ["RamFan1p5Support"] = "1", ["DGpuDirectConnectionSupport"] = "1" },
            UefiCapabilities = new UefiCapabilityDiagnostic { VariableName = NativeUefiTransport.OemMagicVarName, RawSize = 188, ExpectedSize = 188, SupportByte = 0x03A5, KeyboardType = 1, ApVersionCheck = 25, OemDisplayMode = 4 },
            EcRegisters = ecDiag,
            GpuBounds = gpu,
            HidLightingDevices = new List<string> { hid1 },
            DiscoveredIccFiles = new List<string> { "CSO1620_sRGB.icm" }
        };

        string md = OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(state, "v1.3.4", Array.Empty<OemStartupDiagnosticEntry>(), deep);
        Assert.Contains("AcpiDriverIoctl", md);
        Assert.Contains("OemMagicVariable", md);
        Assert.Contains("APVersionCheck", md);
        Assert.Contains("SMAPCTable", md);
        Assert.Contains("CustomLight[1831]=0x04", md);
        Assert.Contains("VrmLimit[1875..1876]=65/120A", md);
        Assert.Contains("RamFan1p5Support", md);
        Assert.Contains("115W", md);
        Assert.Contains("140W", md);
        Assert.Contains("Turbo=`125/150/230W`", md);
        Assert.Contains("VID_048D&PID_CE00&MI_01", md);
        Assert.Contains("CSO1620_sRGB.icm", md);
        Assert.Contains("- [ ] 性能模式切换", md);
    }

    [Fact]
    public void ExperimentalConsent_UpdatePreferencesNeverRevokesAndStoreProtectsNonEmptyFingerprint()
    {
        var auroraGm6ar57c = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JiguangX Series GM6AR57C",
            ProductName: "JiguangX Series GM6AR57C",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6AR57C",
            BiosVersion: "N.1.04MRO04");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 25;
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-consent-{Guid.NewGuid():N}");
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            using var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, orch.GetFullState().Capabilities.CompatibilityTier);

            var (ok, _, unlocked) = orch.SetExperimentalCompatibility(true);
            Assert.True(ok);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, unlocked.Capabilities.CompatibilityTier);
            string fp = unlocked.Preferences.ExperimentalCompatibilityFingerprint;
            Assert.NotEmpty(fp);

            // Ordinary UpdatePreferences passing an empty fingerprint MUST NOT revoke experimental consent
            var afterPref = orch.UpdatePreferences(new AppPreferences
            {
                Theme = ThemePreference.Dark,
                ExperimentalCompatibilityFingerprint = ""
            });
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, afterPref.Capabilities.CompatibilityTier);
            Assert.Equal(fp, afterPref.Preferences.ExperimentalCompatibilityFingerprint);

            // ConsoleStateStore.SaveAtomic protects non-empty consent unless allowClearExperimentalConsent is true
            bool savedProtected = ConsoleStateStore.SaveAtomic(
                statePath,
                new ConsoleFullState { Preferences = new AppPreferences { ExperimentalCompatibilityFingerprint = "" } });
            Assert.True(savedProtected);
            var diskAfterProtected = ConsoleStateStore.TryReadSnapshot(statePath);
            Assert.NotNull(diskAfterProtected);
            Assert.Equal(fp, diskAfterProtected!.Preferences.ExperimentalCompatibilityFingerprint);

            bool savedCleared = ConsoleStateStore.SaveAtomic(
                statePath,
                new ConsoleFullState { Preferences = new AppPreferences { ExperimentalCompatibilityFingerprint = "" } },
                allowClearExperimentalConsent: true);
            Assert.True(savedCleared);
            var diskAfterClear = ConsoleStateStore.TryReadSnapshot(statePath);
            Assert.NotNull(diskAfterClear);
            Assert.Equal("", diskAfterClear!.Preferences.ExperimentalCompatibilityFingerprint);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ExperimentalConsent_ReconcilesAcrossOrchestratorInstancesSharingStateFile()
    {
        var auroraGm6ar57c = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JiguangX Series GM6AR57C",
            ProductName: "JiguangX Series GM6AR57C",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6AR57C",
            BiosVersion: "N.1.04MRO04");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 25;
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-sync-{Guid.NewGuid():N}");
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            // Simulate Service (orchService) and Console local fallback (orchConsole) both starting locked
            using var orchService = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            using var orchConsole = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);

            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, orchService.GetFullState().Capabilities.CompatibilityTier);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, orchConsole.GetFullState().Capabilities.CompatibilityTier);

            // Console fallback unlocks and persists to shared console-state.json
            var (unlockOk, _, _) = orchConsole.SetExperimentalCompatibility(true);
            Assert.True(unlockOk);

            // Service must reconcile external disk unlock automatically on GetFullState()
            var reconciled = orchService.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, reconciled.Capabilities.CompatibilityTier);
            Assert.True(reconciled.Capabilities.IsHardwareCompatible);

            // Explicit revocation by Console must also propagate back to Service
            var (revokeOk, _, _) = orchConsole.SetExperimentalCompatibility(false);
            Assert.True(revokeOk);
            var afterRevoke = orchService.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, afterRevoke.Capabilities.CompatibilityTier);
            Assert.False(afterRevoke.Capabilities.IsHardwareCompatible);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ExperimentalConsent_RollsBackAndReturnsErrorWhenPersistenceFails()
    {
        var auroraGm6ar57c = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JiguangX Series GM6AR57C",
            ProductName: "JiguangX Series GM6AR57C",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6AR57C",
            BiosVersion: "N.1.04MRO04");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 25;
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };

        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        // Create a regular file at the parent path so Directory.CreateDirectory deterministically fails regardless of elevation
        string blockerFile = Path.Combine(tmpDir, "blocked-parent");
        File.WriteAllText(blockerFile, "blocker");
        string unwritablePath = Path.Combine(blockerFile, "console-state.json");

        try
        {
            using var orch = new HardwareOrchestrator(ec, uefi, unwritablePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            var (ok, msg, returnedState) = orch.SetExperimentalCompatibility(true);

            Assert.False(ok);
            Assert.NotEmpty(msg);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, returnedState.Capabilities.CompatibilityTier);
            Assert.False(returnedState.Capabilities.IsHardwareCompatible);
            Assert.Equal("", returnedState.Preferences.ExperimentalCompatibilityFingerprint);

            // In-memory state must remain cleanly rolled back
            var current = orch.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, current.Capabilities.CompatibilityTier);
            Assert.False(current.Capabilities.IsHardwareCompatible);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ExperimentalConsent_FirstUnlockRefreshesBackupAndStaleDiskNeverRevokesInMemoryUnlock()
    {
        var jiaolong = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JIAOLONG Series",
            ProductName: "JIAOLONG Series",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "JIAOLONG Series-X6xR55xK-B2",
            BiosVersion: "N.1.40MRO56");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 26;
        var uefi = new FakeUefiTransport();
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-antirevoke-{Guid.NewGuid():N}");
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            // Seed pre-unlock empty-fingerprint file (simulating clean install before first unlock)
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, new ConsoleFullState(), allowEmptyAppBindingsOverwrite: true));

            using var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: jiaolong);
            var (ok, _, unlocked) = orch.SetExperimentalCompatibility(true);
            Assert.True(ok);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, unlocked.Capabilities.CompatibilityTier);
            Assert.Equal(1, unlocked.Preferences.ExperimentalConsentRevision);

            // 1. After first unlock, .bak MUST ALSO contain the unlocked fingerprint (never stale empty pre-unlock file)
            string bakPath = ConsoleStateStore.GetBackupPath(statePath);
            Assert.True(File.Exists(bakPath));
            var bakState = System.Text.Json.JsonSerializer.Deserialize<ConsoleFullState>(File.ReadAllText(bakPath));
            Assert.NotNull(bakState);
            Assert.Equal(unlocked.Preferences.ExperimentalCompatibilityFingerprint, bakState!.Preferences.ExperimentalCompatibilityFingerprint);

            // 2. Even if an older/stale writer writes an empty fingerprint with revision <= current (e.g. rev 0),
            // ReconcileExternalDiskConsentLocked MUST NOT revoke in-memory unlock!
            Assert.True(ConsoleStateStore.SaveAtomic(
                statePath,
                new ConsoleFullState
                {
                    Preferences = new AppPreferences
                    {
                        ExperimentalCompatibilityFingerprint = "",
                        ExperimentalConsentRevision = 0
                    }
                },
                allowEmptyAppBindingsOverwrite: true,
                allowClearExperimentalConsent: true));
            File.SetLastWriteTimeUtc(statePath, DateTime.UtcNow.AddSeconds(2));

            var stillUnlocked = orch.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, stillUnlocked.Capabilities.CompatibilityTier);
            Assert.True(stillUnlocked.Capabilities.IsHardwareCompatible);

            // 3. Explicit revocation with strictly newer revision (rev 2) MUST propagate cleanly
            Assert.True(ConsoleStateStore.SaveAtomic(
                statePath,
                new ConsoleFullState
                {
                    Preferences = new AppPreferences
                    {
                        ExperimentalCompatibilityFingerprint = "",
                        ExperimentalConsentRevision = 2
                    }
                },
                allowEmptyAppBindingsOverwrite: true,
                allowClearExperimentalConsent: true));
            File.SetLastWriteTimeUtc(statePath, DateTime.UtcNow.AddSeconds(4));

            var revoked = orch.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, revoked.Capabilities.CompatibilityTier);
            Assert.False(revoked.Capabilities.IsHardwareCompatible);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}

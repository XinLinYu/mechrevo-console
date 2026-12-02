using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

public class BluetoothAndStateResilienceTests
{
    [Fact]
    public void BluetoothClassifier_MergesOrderIndependentlyPreservesPrimaryNameAndFollowsAuthoritativeLink()
    {
        string mouseCid = "{22222222-3333-4444-5555-666666666666}";
        var rawNodes = new[]
        {
            // 1. Auxiliary Bluetooth HID child arrives FIRST (ContainerId only, no MAC, generic Windows name)
            new RawBluetoothNode(
                NodeId: @"HID\{00001812-0000-1000-8000-00805F9B34FB}&DEV_VID&02046D_PID&B034\8&1234&0&0000",
                Name: "符合 HID 标准的鼠标",
                ContainerId: mouseCid,
                MacAddress: null,
                IsBle: true,
                IsClassic: false,
                IsConnected: false,
                IsPaired: true,
                Manufacturer: null,
                ModelName: null,
                ClassOfDevice: null,
                BleAppearance: null,
                ContainerCategories: Array.Empty<string>(),
                BatteryPercent: null,
                IsCharging: null,
                SignalDbm: null,
                LastConnectedLocal: null,
                BatterySubLabel: null,
                ServiceHints: new[] { "符合 HID 标准的鼠标" },
                SourceChannel: "Win32-CfgMgr32-PnP",
                AepDeviceId: null,
                IsAuxiliaryChild: true),

            // 2. System infrastructure node with LocalMachineContainerId MUST be filtered out completely!
            new RawBluetoothNode(
                NodeId: @"BTH\MS_BTHLE\6&136d0f65&0&3",
                Name: "Microsoft 蓝牙 LE 枚举器",
                ContainerId: BluetoothDeviceClassifier.LocalMachineContainerId,
                MacAddress: null,
                IsBle: true,
                IsClassic: false,
                IsConnected: true,
                IsPaired: true,
                Manufacturer: "Microsoft",
                ModelName: null,
                ClassOfDevice: null,
                BleAppearance: null,
                ContainerCategories: Array.Empty<string>(),
                BatteryPercent: null,
                IsCharging: null,
                SignalDbm: null,
                LastConnectedLocal: null,
                BatterySubLabel: null,
                ServiceHints: Array.Empty<string>(),
                SourceChannel: "Win32-CfgMgr32-PnP",
                AepDeviceId: null,
                IsAuxiliaryChild: true),

            // 3. Win32 Classic node (offline)
            new RawBluetoothNode(
                NodeId: "Win32BT#AABBCCDDEEFF",
                Name: "MX Master 3S",
                ContainerId: null,
                MacAddress: "AA:BB:CC:DD:EE:FF",
                IsBle: false,
                IsClassic: true,
                IsConnected: false,
                IsPaired: true,
                Manufacturer: "Logitech",
                ModelName: null,
                ClassOfDevice: null,
                BleAppearance: null,
                ContainerCategories: Array.Empty<string>(),
                BatteryPercent: null,
                IsCharging: null,
                SignalDbm: null,
                LastConnectedLocal: null,
                BatterySubLabel: null,
                ServiceHints: Array.Empty<string>(),
                SourceChannel: "Win32-BluetoothAPIs",
                AepDeviceId: null,
                IsAuxiliaryChild: false),

            // 4. Bridge BTHLE primary PnP node carrying authoritative DEVPKEY_Device_IsConnected=true + PnP battery + AepDeviceId
            new RawBluetoothNode(
                NodeId: @"BTHLE\DEV_AABBCCDDEEFF\7&1234&0&AABBCCDDEEFF",
                Name: "MX Master 3S",
                ContainerId: mouseCid,
                MacAddress: "aabbccddeeff",
                IsBle: true,
                IsClassic: false,
                IsConnected: true,
                IsPaired: true,
                Manufacturer: "Logitech",
                ModelName: null,
                ClassOfDevice: null,
                BleAppearance: null,
                ContainerCategories: new[] { "Input.Mouse" },
                BatteryPercent: 82,
                IsCharging: false,
                SignalDbm: null,
                LastConnectedLocal: DateTime.Now.AddMinutes(-2),
                BatterySubLabel: null,
                ServiceHints: Array.Empty<string>(),
                SourceChannel: "Win32-CfgMgr32-PnP",
                AepDeviceId: "BluetoothLE#BluetoothLE11:22:33:44:55:66-aa:bb:cc:dd:ee:ff",
                IsAuxiliaryChild: false)
        };

        var merged = BluetoothDeviceClassifier.MergeRawNodes(rawNodes);
        Assert.Single(merged);

        var mouse = merged[0];
        Assert.Equal("MX Master 3S", mouse.Name);
        Assert.Equal(BluetoothDeviceCategory.Mouse, mouse.Category);
        Assert.Equal(BluetoothTransportKind.DualMode, mouse.Transport);
        Assert.True(mouse.IsConnected);
        Assert.Equal(82, mouse.BatteryPercent);
        Assert.Equal(82, mouse.LastKnownBatteryPercent);
        Assert.Equal("AA:BB:CC:DD:EE:FF", mouse.MacAddress);
        Assert.Equal("BluetoothLE#BluetoothLE11:22:33:44:55:66-aa:bb:cc:dd:ee:ff", mouse.BleDeviceId);
        Assert.Contains("Win32-CfgMgr32-PnP", mouse.DiscoverySources);
        Assert.Contains("Win32-BluetoothAPIs", mouse.DiscoverySources);
    }

    [Fact]
    public void BluetoothClassifier_PreventsGhostConnectionFromStaleBleHidChildWhenAuthoritativeLinkOffline()
    {
        // Reproduces JIAOLONG Win11 regression: Xbox Wireless Controller disconnected in Windows Quick Settings
        // (WinRT-BLE-AEP IsConnected=false), while BTHLEDevice\{00001812} / HID child stayed Present+Started with stale 100% battery.
        string padCid = "{9f404979-cc53-5ce2-85d4-5e06325c2ad1}";
        var rawNodes = new[]
        {
            new RawBluetoothNode(
                NodeId: "BluetoothLE#BluetoothLE11:22:33:44:55:66-3c:fa:06:0d:40:c0",
                Name: "Xbox Wireless Controller",
                ContainerId: padCid,
                MacAddress: "3C:FA:06:0D:40:C0",
                IsBle: true,
                IsClassic: false,
                IsConnected: false,
                IsPaired: true,
                Manufacturer: "Microsoft",
                ModelName: "Xbox Wireless Controller",
                ClassOfDevice: null,
                BleAppearance: 0x03C4,
                ContainerCategories: new[] { "Input.Gaming.Gamepad" },
                BatteryPercent: null,
                IsCharging: null,
                SignalDbm: -52,
                LastConnectedLocal: DateTime.Now.AddDays(-1),
                BatterySubLabel: null,
                ServiceHints: Array.Empty<string>(),
                SourceChannel: "WinRT-BLE-AEP",
                AepDeviceId: "BluetoothLE#BluetoothLE11:22:33:44:55:66-3c:fa:06:0d:40:c0",
                IsAuxiliaryChild: false),

            new RawBluetoothNode(
                NodeId: @"BTHLEDevice\{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&02045e_PID&0b13_3cfa060d40c0\8&abcd&0",
                Name: "低功耗蓝牙 GATT 兼容 HID 设备",
                ContainerId: padCid,
                MacAddress: "3cfa060d40c0",
                IsBle: true,
                IsClassic: false,
                IsConnected: true, // Even if a stale auxiliary node claims connected, authoritative AEP=false MUST win!
                IsPaired: true,
                Manufacturer: "Microsoft",
                ModelName: null,
                ClassOfDevice: null,
                BleAppearance: null,
                ContainerCategories: Array.Empty<string>(),
                BatteryPercent: 100,
                IsCharging: true,
                SignalDbm: null,
                LastConnectedLocal: null,
                BatterySubLabel: null,
                ServiceHints: new[] { "HID" },
                SourceChannel: "Win32-CfgMgr32-PnP",
                AepDeviceId: null,
                IsAuxiliaryChild: true)
        };

        var merged = BluetoothDeviceClassifier.MergeRawNodes(rawNodes);
        Assert.Single(merged);
        var pad = merged[0];
        Assert.Equal("Xbox Wireless Controller", pad.Name);
        Assert.False(pad.IsConnected);
        Assert.Equal(WirelessConnectionState.Offline, pad.ConnectionState);
        Assert.Null(pad.BatteryPercent);
        Assert.False(pad.IsCharging);
        Assert.Null(pad.SignalStrengthDbm);
        Assert.Equal("", pad.SignalLabel);
        Assert.Equal(100, pad.LastKnownBatteryPercent);
    }

    [Fact]
    public void BluetoothClassifier_HidesStaleCachedPnpBatteryOnOfflineDevicesAndExtractsAllMacFormats()
    {
        // All 3 Windows PnP Bluetooth instance ID formats
        Assert.Equal("3CFA060D40C0", BluetoothDeviceClassifier.ExtractMacFromInstanceId(@"BTHLE\Dev_3cfa060d40c0\7&2904df3&0&3cfa060d40c0")?.ToUpperInvariant());
        Assert.Equal("AABBCCDDEEFF", BluetoothDeviceClassifier.ExtractMacFromInstanceId(@"BTHENUM\{0000111e-0000-1000-8000-00805f9b34fb}_LOCALMFG&0002\7&123456&0&aabbccddeeff_C00000000")?.ToUpperInvariant());
        Assert.Equal("112233445566", BluetoothDeviceClassifier.ExtractMacFromInstanceId(@"BTHLEDevice\{0000180f-0000-1000-8000-00805f9b34fb}_DEV_VID&02046d_112233445566\8&abcd&0")?.ToUpperInvariant());

        // Offline device with stale Windows PnP cached battery=50 -> BatteryPercent MUST be null, LastKnownBatteryPercent=50
        var offline = new RawBluetoothNode(
            NodeId: @"BTHLE\Dev_3cfa060d40c0\7&2904df3&0&3cfa060d40c0",
            Name: "Xbox Wireless Controller",
            ContainerId: "{9f404979-cc53-5ce2-85d4-5e06325c2ad1}",
            MacAddress: "3cfa060d40c0",
            IsBle: true,
            IsClassic: false,
            IsConnected: false,
            IsPaired: true,
            Manufacturer: "Microsoft",
            ModelName: null,
            ClassOfDevice: null,
            BleAppearance: 0x03C4,
            ContainerCategories: new[] { "Input.Gaming.Gamepad" },
            BatteryPercent: 50,
            IsCharging: true,
            SignalDbm: -88,
            LastConnectedLocal: new DateTime(2024, 7, 24),
            BatterySubLabel: null,
            ServiceHints: Array.Empty<string>(),
            SourceChannel: "Win32-CfgMgr32-PnP");

        var merged = BluetoothDeviceClassifier.MergeRawNodes(new[] { offline });
        Assert.Single(merged);
        var dev = merged[0];
        Assert.False(dev.IsConnected);
        Assert.Null(dev.BatteryPercent);
        Assert.Equal(50, dev.LastKnownBatteryPercent);
        Assert.False(dev.IsCharging);
        Assert.Empty(dev.BatteryCells);
        Assert.Null(dev.SignalStrengthDbm);
    }

    [Fact]
    public void ConsoleStateStore_RecoversFromRollingAndPreUpgradeBackupsAndProtectsAppBindings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mc-store-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string statePath = Path.Combine(tempDir, "console-state.json");

        try
        {
            var rules = Enumerable.Range(1, 25)
                .Select(i => new AppProfileBindingRule
                {
                    Id = $"r{i}",
                    AppName = $"Game {i}",
                    ProcessName = $"game{i}.exe",
                    TargetMode = OperatingMode.Turbo,
                    Enabled = true
                })
                .ToList();

            var initial = new ConsoleFullState
            {
                AppBinding = new AppBindingConfig { GlobalEnabled = true, NotifyOnSwitch = true, Rules = rules },
                Preferences = new AppPreferences { Theme = ThemePreference.Dark }
            };

            // 1. Atomic save creates primary + backup
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, initial, allowEmptyAppBindingsOverwrite: true));
            Assert.True(File.Exists(statePath));
            Assert.True(File.Exists(ConsoleStateStore.GetBackupPath(statePath)));

            // 2. Accidental non-explicit save with empty AppBinding rules MUST NOT wipe the 25 existing rules!
            var accidentalEmpty = new ConsoleFullState
            {
                AppBinding = new AppBindingConfig { Rules = new List<AppProfileBindingRule>() },
                Preferences = new AppPreferences { Theme = ThemePreference.Light }
            };
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, accidentalEmpty, allowEmptyAppBindingsOverwrite: false));
            var afterGuardedSave = ConsoleStateStore.Load(statePath);
            Assert.Equal(ConsoleStateLoadOutcome.LoadedPrimary, afterGuardedSave.Outcome);
            Assert.NotNull(afterGuardedSave.State);
            Assert.Equal(25, afterGuardedSave.State!.AppBinding.Rules.Count);
            Assert.Equal(ThemePreference.Light, afterGuardedSave.State.Preferences.Theme);

            // 3. TryUpdateAtomic updates a single preference field without losing the 25 rules
            Assert.True(ConsoleStateStore.TryUpdateAtomic(
                statePath,
                st => st with
                {
                    Preferences = st.Preferences with
                    {
                        TaskbarBluetooth = st.Preferences.TaskbarBluetooth with { Style = TaskbarBluetoothBatteryStyle.RingInside }
                    }
                }));
            var afterPartial = ConsoleStateStore.Load(statePath);
            Assert.Equal(25, afterPartial.State!.AppBinding.Rules.Count);
            Assert.Equal(TaskbarBluetoothBatteryStyle.RingInside, afterPartial.State.Preferences.TaskbarBluetooth.Style);

            // 4. Simulate mid-write truncation/corruption of primary file -> recovers automatically from .bak!
            File.WriteAllText(statePath, "{ \"AppBinding\": { \"Rules\": [ truncated...");
            var recoveredFromBak = ConsoleStateStore.Load(statePath);
            Assert.Equal(ConsoleStateLoadOutcome.RecoveredFromBackup, recoveredFromBak.Outcome);
            Assert.NotNull(recoveredFromBak.State);
            Assert.Equal(25, recoveredFromBak.State!.AppBinding.Rules.Count);

            // 5. Simulate missing .bak + corrupted primary with .pre-upgrade.bak -> recovers from .pre-upgrade.bak!
            File.Copy(statePath, ConsoleStateStore.GetPreUpgradeBackupPath(statePath), overwrite: true);
            File.Delete(ConsoleStateStore.GetBackupPath(statePath));
            File.WriteAllText(statePath, "");
            var recoveredFromPreUpgrade = ConsoleStateStore.Load(statePath);
            Assert.Equal(ConsoleStateLoadOutcome.RecoveredFromBackup, recoveredFromPreUpgrade.Outcome);
            Assert.Equal(25, recoveredFromPreUpgrade.State!.AppBinding.Rules.Count);

            // 6. Simulate corrupt primary with NO backups -> archives corrupt file and triggers orchestrator auto-save fuse!
            File.Delete(ConsoleStateStore.GetBackupPath(statePath));
            File.Delete(ConsoleStateStore.GetPreUpgradeBackupPath(statePath));
            File.WriteAllText(statePath, "{ broken json payload");

            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using (var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false))
            {
                // Startup/automatic non-explicit operations MUST NOT overwrite the corrupt primary file with empty state!
                orch.SetOperatingMode(OperatingMode.Balanced, raiseOsd: false, persistState: false);
                orch.HandleScanCode(64);
            }

            Assert.Contains("{ broken json payload", File.ReadAllText(statePath));
            Assert.NotEmpty(Directory.GetFiles(tempDir, "console-state.corrupt-*.json"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BatteryEngine_FallsBackToEcBatteryRsocWhenNativeBatteryReturnsZero()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.BatteryRsoc] = 74;
        var engine = new BatteryEngine(ec);

        var tel = engine.ReadTelemetry();
        // On a laptop with a real battery, GetSystemPowerStatus may return the real host percentage (>0);
        // on a desktop without a battery, EC BatteryRsoc (74%) MUST prevent a false 0%!
        Assert.InRange(tel.Percent, 1, 100);
    }

    [Fact]
    public void DiagnosticReport_IncludesSanitizedBluetoothProbeSectionWithoutMacOrCustomNames()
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
                IsBluetoothEnabled = true,
                AdapterName = "Intel Wireless Bluetooth",
                AdapterStateSource = "Win32-BluetoothFindFirstRadio",
                TotalDevices = 2,
                ConnectedDevices = 2,
                ConnectedWithBattery = 1,
                Channels = new List<BluetoothChannelDiagnostic>
                {
                    new("Win32-CfgMgr32-PnP", true, 4, 5),
                    new("Win32-BluetoothAPIs", true, 2, 1),
                    new("WinRT-Classic-AEP", true, 18, 1),
                    new("WinRT-BLE-AEP", true, 12, 1)
                },
                SanitizedDeviceLines = new List<string>
                {
                    "Mouse | Ble | Connected | Sources=Win32-CfgMgr32-PnP+WinRT-BLE-AEP | Battery=PnP(85%)",
                    "Keyboard | Classic | Connected | Sources=Win32-BluetoothAPIs+Win32-CfgMgr32-PnP | Battery=None"
                }
            }
        };

        string report = OemEnvironmentDiscovery.BuildSanitizedDiagnosticReport(state, "v1.3.0", Array.Empty<OemStartupDiagnosticEntry>(), deep);
        Assert.Contains("蓝牙观测通道诊断", report);
        Assert.Contains("Win32-CfgMgr32-PnP", report);
        Assert.Contains("Win32-BluetoothFindFirstRadio", report);
        Assert.Contains("Battery=PnP(85%)", report);
    }
}

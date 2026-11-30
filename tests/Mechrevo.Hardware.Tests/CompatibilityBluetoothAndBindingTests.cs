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
        Assert.Equal("ASUS TX GAMING B850M WIFI W", res.ShortModelName);
        Assert.Equal("ASUS TX GAMING B850M WIFI W", res.FullModelName);
        Assert.NotEmpty(res.UserNotice);

        var forced = HardwareCompatibilityEvaluator.Evaluate(asusDesktop, ecChannelReady: false, ecProjectId: null, forceCompatible: true);
        Assert.True(forced.IsCompatible);
    }

    [Fact]
    public void HardwareCompatibilityEvaluator_AllowsVerifiedGm6pq7xEvenWithoutElevatedEcAndBlocksUnverifiedMechrevoModel()
    {
        var realGm6pq7x = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "GM6PQ7X",
            ProductName: "GM6PQ7X",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6PQ7X",
            BiosVersion: "N.1.06MRO16");

        // Real GM6PQ7X before service takeover (EC temporarily inaccessible) MUST pass gate!
        var resNoEc = HardwareCompatibilityEvaluator.Evaluate(realGm6pq7x, ecChannelReady: false, ecProjectId: null);
        Assert.True(resNoEc.IsCompatible);
        Assert.Equal("旷世 16 Pro", resNoEc.ShortModelName);
        Assert.Equal("GM6PQ7X", resNoEc.MatchedProfileId);

        // Vendor match + verified EC ProjectId 16 also passes
        var mechrevoWithPid16 = new SmbiosIdentity("MECHREVO", "Custom OEM", "Custom OEM", "Uniwill", "MB01", "1.0");
        var resPid = HardwareCompatibilityEvaluator.Evaluate(mechrevoWithPid16, ecChannelReady: true, ecProjectId: 16);
        Assert.True(resPid.IsCompatible);

        // Unverified Mechrevo model with different EC ProjectId MUST be blocked to protect EC registers
        var unverifiedMechrevo = new SmbiosIdentity("MECHREVO", "JiaoLong 16 Pro", "JL16P", "MECHREVO", "JL16P", "1.0");
        var resUnverified = HardwareCompatibilityEvaluator.Evaluate(unverifiedMechrevo, ecChannelReady: true, ecProjectId: 99);
        Assert.False(resUnverified.IsCompatible);
        Assert.Contains("JL16P", resUnverified.FullModelName);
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
}

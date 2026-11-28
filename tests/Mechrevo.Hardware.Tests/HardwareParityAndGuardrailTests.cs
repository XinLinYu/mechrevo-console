using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

internal sealed class FakeEcTransport : IEcTransport
{
    public Dictionary<ushort, byte> Memory { get; } = new();
    public bool IsAvailable => true;
    public bool TryReadByte(ushort address, out byte value)
    {
        value = Memory.TryGetValue(address, out byte b) ? b : (byte)0;
        return true;
    }
    public bool TryWriteByte(ushort address, byte value)
    {
        Memory[address] = value;
        return true;
    }
}

internal sealed class FakeUefiTransport : IUefiTransport
{
    public UniwillNvramStruct Data;
    public int RawSize = 256;
    public bool IsAvailable => true;
    public bool TryReadStruct(out UniwillNvramStruct data, out int rawSize)
    {
        data = Data;
        rawSize = RawSize;
        return true;
    }
    public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
    {
        if (expectedSize != RawSize) return false;
        Data = data;
        return true;
    }
}

public class HardwareParityAndGuardrailTests
{
    [Theory]
    [InlineData(OperatingMode.Balanced, false, 0x00)]
    [InlineData(OperatingMode.Balanced, true,  0x40)]
    [InlineData(OperatingMode.Office,   false, 0xA0)]
    [InlineData(OperatingMode.Office,   true,  0xE0)]
    [InlineData(OperatingMode.Turbo,    false, 0x10)]
    [InlineData(OperatingMode.Turbo,    true,  0x50)]
    public void FanModeByte_MatchesOemEc0751Specification(OperatingMode mode, bool boost, byte expected)
    {
        var perf = new PerformanceEngine(new FakeEcTransport(), new FakeUefiTransport());
        byte encoded = perf.EncodeFanModeByte(mode, boost);
        Assert.Equal(expected, encoded);
        var (decodedMode, decodedBoost) = perf.DecodeFanModeByte(encoded);
        Assert.Equal(mode, decodedMode);
        Assert.Equal(boost, decodedBoost);
    }

    [Fact]
    public void RamFan1p5_EncodesDutyTimesTwoAndReadsBackIdentically()
    {
        var ec = new FakeEcTransport();
        var perf = new PerformanceEngine(ec, new FakeUefiTransport());
        var curve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Turbo) with { IndependentControl = true };

        perf.WriteRamFan1p5Table(curve);

        Assert.Equal((byte)0x80, (byte)(ec.Memory[EcRegisterMap.ApOemByte5] & 0x80));
        Assert.Equal((byte)(curve.CpuPoints[0].DutyPercent * 2), ec.Memory[EcRegisterMap.RamFanCpuDutyBase]);
        Assert.Equal((byte)0xFF, ec.Memory[(ushort)(EcRegisterMap.RamFanCpuUpTBase + 15)]);

        var readBack = perf.ReadRamFan1p5Table();
        Assert.NotNull(readBack);
        Assert.True(readBack!.IndependentControl);
        Assert.Equal(16, readBack.CpuPoints.Count);
        Assert.Equal(curve.CpuPoints[7].DutyPercent, readBack.CpuPoints[7].DutyPercent);
    }

    [Fact]
    public void SafetyGuardrail_EnforcesMonotonicAnd85CThermalFloor()
    {
        var unsafeCurve = new List<FanCurvePoint>
        {
            new(0, 40, 36, 40),
            new(1, 55, 50, 20), // non-monotonic drop
            new(2, 85, 80, 10), // dangerously low at 85C
            new(3, 90, 86, 15), // dangerously low at 90C
            new(4, 95, 91, 20)  // dangerously low at 95C
        };

        var sanitized = SafetyGuardrails.SanitizeFanCurve(unsafeCurve, enforceSafetyFloor: true);

        Assert.Equal(40, sanitized[0].DutyPercent);
        Assert.Equal(40, sanitized[1].DutyPercent);
        Assert.True(sanitized[2].DutyPercent >= SafetyGuardrails.MinimumDutyAt85C);
        Assert.True(sanitized[3].DutyPercent >= SafetyGuardrails.MinimumDutyAt90C);
        Assert.True(sanitized[4].DutyPercent >= SafetyGuardrails.MinimumDutyAt95C);
    }

    [Fact]
    public void SafetyGuardrail_BlocksTurboAndCustomOnBattery()
    {
        var (allowedTurbo, effTurbo, notice) = SafetyGuardrails.EvaluateBatteryModeGuard(OperatingMode.Turbo, onBattery: true);
        Assert.False(allowedTurbo);
        Assert.Equal(OperatingMode.Balanced, effTurbo);
        Assert.NotEmpty(notice);

        var (allowedOffice, effOffice, _) = SafetyGuardrails.EvaluateBatteryModeGuard(OperatingMode.Office, onBattery: true);
        Assert.True(allowedOffice);
        Assert.Equal(OperatingMode.Office, effOffice);
    }

    [Fact]
    public void SafetyGuardrail_EnforcesPl1LeqPl2LeqPl4()
    {
        var (p1, p2, p4) = SafetyGuardrails.SanitizePowerLimits(120, 80, 90);
        Assert.True(p1 <= p2 && p2 <= p4);
        Assert.Equal((120, 120, 120), (p1, p2, p4));
    }

    [Fact]
    public void SingleZoneRgb_MatchesOemEcRegistersAndWhiteBalance()
    {
        var ec = new FakeEcTransport();
        using var rgb = new SingleZoneRgbEngine(ec);

        Assert.Equal((50, 40, 40), SingleZoneRgbEngine.ConvertRgbToEcLevels(255, 255, 255));

        rgb.Apply(new KeyboardLightingSettings
        {
            PowerOn = true,
            Effect = KeyboardEffectMode.Static,
            Red = 50, Green = 219, Blue = 190,
            AcBrightnessLevel = 4
        }, onBattery: false);

        // EC 1932: bit1=0 (power on), bit4=1 (latch), bit7=1 (level 4)
        Assert.Equal((byte)0x90, (byte)(ec.Memory[EcRegisterMap.KbPowerAndBright] & 0xF2));
        Assert.Equal((byte)10, ec.Memory[EcRegisterMap.RgbLevelR]);
        Assert.Equal((byte)43, ec.Memory[EcRegisterMap.RgbLevelG]);
        Assert.Equal((byte)38, ec.Memory[EcRegisterMap.RgbLevelB]);
        Assert.Equal((byte)0x20, (byte)(ec.Memory[EcRegisterMap.TriggerByte] & 0x20));
    }

    [Fact]
    public void BatteryProtection2_WritesExactEcBitsForHealthAndLimits()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.BatteryChargeLimitUp] = 0x80; // preserve high bit
        var bat = new BatteryEngine(ec);

        bat.Apply(new BatterySettings { HealthMode = BatteryHealthMode.Balanced80, ChargeUpLimitPercent = 80, ChargeDownLimitPercent = 70 });
        Assert.Equal((byte)0x10, (byte)(ec.Memory[EcRegisterMap.ApOemByte4] & 0x30));
        Assert.Equal((byte)(0x80 | 80), ec.Memory[EcRegisterMap.BatteryChargeLimitUp]);
        Assert.Equal((byte)70, ec.Memory[EcRegisterMap.BatteryChargeLimitDn]);

        bat.Apply(new BatterySettings { HealthMode = BatteryHealthMode.Healthy60, ChargeUpLimitPercent = 60, ChargeDownLimitPercent = 50 });
        Assert.Equal((byte)0x20, (byte)(ec.Memory[EcRegisterMap.ApOemByte4] & 0x30));
        Assert.Equal((byte)(0x80 | 60), ec.Memory[EcRegisterMap.BatteryChargeLimitUp]);
    }

    [Fact]
    public void MuxSwitch_ReadsAndWritesIntelOemDisplayModeWithByteGuard()
    {
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 4 } };
        var gen = new GeneralDevicesEngine(new FakeEcTransport(), uefi);

        Assert.Equal(MuxDisplayMode.HybridDynamic, gen.ReadMuxMode());
        var (ok, _) = gen.SetMuxMode(MuxDisplayMode.DiscreteOnly);
        Assert.True(ok);
        Assert.Equal((byte)2, uefi.Data.OemDisplayMode);
    }

    [Fact]
    public void FanBoost_SuppressesSelfTriggeredWmi167EchoAndPreventsInfiniteLoop()
    {
        var ec = new FakeEcTransport();
        var uefi = new FakeUefiTransport();
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-test-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(ec, uefi, tmpState);
            int osdCount = 0;
            orch.OsdEventRaised += _ => osdCount++;

            var (ok, _, st1) = orch.SetFanBoost(true, raiseOsd: false);
            Assert.True(ok);
            Assert.True(st1.Performance.FanBoostEnabled);
            Assert.Equal((byte)0x40, (byte)(ec.Memory[EcRegisterMap.FanModeControl] & 0x40));

            // Simulate EC firing WMI AcpiTest_EventULong(167) immediately after EC 1873 write
            orch.HandleScanCode(167);
            orch.HandleScanCode(167);

            // Must NOT flip FanBoost back to false and must NOT emit OSD loop!
            Assert.True(orch.GetFullState().Performance.FanBoostEnabled);
            Assert.Equal((byte)0x40, (byte)(ec.Memory[EcRegisterMap.FanModeControl] & 0x40));
            Assert.Equal(0, osdCount);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void AppBindingEvaluator_EnforcesProcessLifecyclePriorityManualOverrideAndBatteryGuard()
    {
        var eval = new AppBindingEvaluator();
        var cfg = new AppBindingConfig
        {
            GlobalEnabled = true,
            NotifyOnSwitch = true,
            Rules = new List<AppProfileBindingRule>
            {
                new() { Id = "r1", AppName = "Premiere Pro", ProcessName = "Adobe Premiere Pro.exe", TargetMode = OperatingMode.Custom, EnableFanBoost = false, Enabled = true },
                new() { Id = "r2", AppName = "Cyberpunk 2077", ProcessName = "Cyberpunk2077.exe", TargetMode = OperatingMode.Turbo, EnableFanBoost = true, Enabled = true }
            }
        };

        // 1. Premiere starts -> switches to Custom, baseline Balanced saved
        var a1 = eval.Evaluate(cfg, new[] { "adobe premiere pro" }, OperatingMode.Balanced, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a1.ShouldApply);
        Assert.Equal(OperatingMode.Custom, a1.TargetMode);
        Assert.False(a1.TargetFanBoost);

        // 2. Game also starts -> higher tier Turbo + FanBoost wins
        var a2 = eval.Evaluate(cfg, new[] { "adobe premiere pro", "cyberpunk2077" }, OperatingMode.Custom, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a2.ShouldApply);
        Assert.Equal(OperatingMode.Turbo, a2.TargetMode);
        Assert.True(a2.TargetFanBoost);

        // 3. Alt+Tab / repeated poll with same processes -> no redundant switch or toast
        var a3 = eval.Evaluate(cfg, new[] { "adobe premiere pro", "cyberpunk2077", "chrome" }, OperatingMode.Turbo, true, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.False(a3.ShouldApply);
        Assert.Equal("", a3.NotificationTitle);

        // 4. Game exits while Premiere still open -> steps down to Custom
        var a4 = eval.Evaluate(cfg, new[] { "adobe premiere pro" }, OperatingMode.Turbo, true, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a4.ShouldApply);
        Assert.Equal(OperatingMode.Custom, a4.TargetMode);
        Assert.False(a4.TargetFanBoost);

        // 5. Premiere exits -> restores original Balanced baseline with restore toast
        var a5 = eval.Evaluate(cfg, Array.Empty<string>(), OperatingMode.Custom, false, onBattery: false, batteryAutoSaveEnabled: true);
        Assert.True(a5.ShouldApply);
        Assert.True(a5.IsRestore);
        Assert.Equal(OperatingMode.Balanced, a5.TargetMode);
        Assert.Contains("Premiere Pro", a5.NotificationBody);

        // 6. On battery with BatteryAutoSaveEnabled=true -> Turbo game is guarded to Balanced with explanation toast
        var a6 = eval.Evaluate(cfg, new[] { "cyberpunk2077" }, OperatingMode.Balanced, false, onBattery: true, batteryAutoSaveEnabled: true);
        Assert.True(a6.BatteryGuardTriggered);
        Assert.Equal(OperatingMode.Balanced, a6.TargetMode);
        Assert.Contains("电池", a6.NotificationBody);
    }

    [Fact]
    public void ConsolePaths_UsesProgramDataByDefaultAndRespectsEnvOverride()
    {
        string? original = Environment.GetEnvironmentVariable(ConsolePaths.DataDirEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ConsolePaths.DataDirEnvVar, null);
            string expectedDefault = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "MechrevoConsole");
            Assert.Equal(expectedDefault, ConsolePaths.GetDataRoot());
            Assert.Equal(Path.Combine(expectedDefault, "config", "console-state.json"), ConsolePaths.StateFilePath);

            string customRoot = Path.Combine(Path.GetTempPath(), $"mc-paths-{Guid.NewGuid():N}");
            Environment.SetEnvironmentVariable(ConsolePaths.DataDirEnvVar, customRoot);
            Assert.Equal(Path.GetFullPath(customRoot), ConsolePaths.GetDataRoot());
            Assert.Equal(Path.Combine(Path.GetFullPath(customRoot), "logs", "takeover.log"), ConsolePaths.TakeoverLogPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConsolePaths.DataDirEnvVar, original);
        }
    }
}

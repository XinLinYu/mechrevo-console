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
    public bool Available = true;
    public uint FailureWin32Error;
    public UefiFailureKind FailureKind = UefiFailureKind.None;

    public bool IsAvailable => Available;

    public bool TryReadStruct(out UniwillNvramStruct data, out int rawSize)
    {
        if (!Available)
        {
            data = default;
            rawSize = 0;
            return false;
        }
        data = Data;
        rawSize = RawSize;
        return true;
    }

    public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
    {
        if (!Available || expectedSize != RawSize) return false;
        Data = data;
        return true;
    }

    public UefiReadResult TryReadRawBytesDetailed(out byte[] rawBytes)
    {
        rawBytes = Array.Empty<byte>();
        if (Available)
            return new UefiReadResult(true, RawSize, 0, UefiFailureKind.None, RawSize);
        return new UefiReadResult(false, 0, FailureWin32Error, FailureKind, 512);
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

    [Fact]
    public void VariableLengthUefi180B_DecodesAndPatchesPayloadWhilePreservingTrailingReservedBytes()
    {
        Assert.Equal(108, NativeUefiTransport.MinimumPayloadSize);
        Assert.Equal(184, NativeUefiTransport.FullStructSize);

        // Simulate Jiguang X GM6AR57C 180-byte UniWillVariable with distinct firmware tail bytes [108..179]
        byte[] raw180 = new byte[180];
        BitConverter.GetBytes(0x13991D05u).CopyTo(raw180, 0);
        int projectIdOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID));
        int muxOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.OemDisplayMode));
        raw180[projectIdOffset] = 25;
        raw180[muxOffset] = 0x01;
        for (int i = NativeUefiTransport.MinimumPayloadSize; i < raw180.Length; i++)
            raw180[i] = (byte)((i * 7 + 13) & 0xFF);

        Assert.True(NativeUefiTransport.TryDecodeStruct(raw180, out var parsed));
        Assert.Equal(0x13991D05u, parsed.OemBoardSsid);
        Assert.Equal((byte)25, parsed.ProjectID);
        Assert.Equal((byte)0x01, parsed.OemDisplayMode);

        // Modify OemDisplayMode and patch back into a fresh 180B firmware buffer
        parsed.OemDisplayMode = 0x02;
        byte[] writeBuf = (byte[])raw180.Clone();
        Assert.True(NativeUefiTransport.TryPatchStructBuffer(parsed, writeBuf));
        Assert.Equal((byte)0x02, writeBuf[muxOffset]);
        Assert.Equal((byte)25, writeBuf[projectIdOffset]);

        // Trailing firmware Reserved bytes [108..179] MUST remain untouched byte-for-byte
        for (int i = NativeUefiTransport.MinimumPayloadSize; i < writeBuf.Length; i++)
            Assert.Equal(raw180[i], writeBuf[i]);

        // Undersized buffer (< 108B) must be rejected cleanly
        Assert.False(NativeUefiTransport.TryDecodeStruct(new byte[100], out _));
    }

    [Fact]
    public void MuxSwitch_PreservesObservedMsHybrid0x01AndBlocksBlindWriteOnUnverifiedDiscreteBoard()
    {
        // 1. Jiguang X starts in MSHybrid (0x01): read as HybridDynamic, switch to 0x02, then restore exact 0x01 (NOT 0x04)
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };
        var gen = new GeneralDevicesEngine(new FakeEcTransport(), uefi);

        Assert.Equal(MuxDisplayMode.HybridDynamic, gen.ReadMuxMode());
        Assert.True(gen.TryReadRawMuxMode(out byte observedHybrid));
        Assert.Equal((byte)0x01, observedHybrid);

        var (okDiscrete, _) = gen.SetMuxMode(MuxDisplayMode.DiscreteOnly, preferredHybridCode: observedHybrid, allowDefaultIntelDynamicFallback: false);
        Assert.True(okDiscrete);
        Assert.Equal((byte)0x02, uefi.Data.OemDisplayMode);

        var (okHybrid, _) = gen.SetMuxMode(MuxDisplayMode.HybridDynamic, preferredHybridCode: observedHybrid, allowDefaultIntelDynamicFallback: false);
        Assert.True(okHybrid);
        Assert.Equal((byte)0x01, uefi.Data.OemDisplayMode);

        // 2. Unverified board starting directly in DiscreteOnly (0x02) with no observed hybrid code MUST refuse blind write
        var unverifiedDiscreteUefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x02 }, RawSize = 180 };
        var unverifiedGen = new GeneralDevicesEngine(new FakeEcTransport(), unverifiedDiscreteUefi);
        var (okBlind, blindMsg) = unverifiedGen.SetMuxMode(MuxDisplayMode.HybridDynamic, preferredHybridCode: 0, allowDefaultIntelDynamicFallback: false);
        Assert.False(okBlind);
        Assert.Contains("拒绝写入", blindMsg);
        Assert.Equal((byte)0x02, unverifiedDiscreteUefi.Data.OemDisplayMode);

        // 3. Verified board starting in 0x02 with no observed code still allows 0x04 fallback
        var (okVerifiedFallback, _) = unverifiedGen.SetMuxMode(MuxDisplayMode.HybridDynamic, preferredHybridCode: 0, allowDefaultIntelDynamicFallback: true);
        Assert.True(okVerifiedFallback);
        Assert.Equal((byte)0x04, unverifiedDiscreteUefi.Data.OemDisplayMode);
    }

    [Fact]
    public void PerformanceEngine_ReadsFactoryEcPowerLimitsForTurboPreset()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.OfficePl1Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl2Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl4Default] = 200;
        ec.Memory[EcRegisterMap.GamingPl1Default] = 75;
        ec.Memory[EcRegisterMap.GamingPl2Default] = 75;
        ec.Memory[EcRegisterMap.GamingPl4Default] = 200;
        ec.Memory[EcRegisterMap.TurboPl1Default] = 130;
        ec.Memory[EcRegisterMap.TurboPl2Default] = 130;
        ec.Memory[EcRegisterMap.TurboPl4Default] = 200;

        var perf = new PerformanceEngine(ec, new FakeUefiTransport());
        var turbo = perf.CreatePresetForHardware(OperatingMode.Turbo);
        Assert.Equal(130, turbo.CpuPl1Watts);
        Assert.Equal(130, turbo.CpuPl2Watts);
        Assert.Equal(200, turbo.CpuPl4Watts);

        var office = perf.CreatePresetForHardware(OperatingMode.Office);
        Assert.Equal(45, office.CpuPl1Watts);
        Assert.Equal(45, office.CpuPl2Watts);
        Assert.Equal(200, office.CpuPl4Watts);

        // Unpopulated EC (zeros) falls back cleanly to static preset
        var fallbackPerf = new PerformanceEngine(new FakeEcTransport(), new FakeUefiTransport());
        var fallbackTurbo = fallbackPerf.CreatePresetForHardware(OperatingMode.Turbo);
        Assert.Equal(140, fallbackTurbo.CpuPl1Watts);
        Assert.Equal(165, fallbackTurbo.CpuPl2Watts);
        Assert.Equal(250, fallbackTurbo.CpuPl4Watts);
    }

    private sealed class RejectingApExistEcTransport : IEcTransport
    {
        public Dictionary<ushort, byte> Memory { get; } = new();
        public bool RejectApExist { get; set; }
        public bool IsAvailable => true;
        public bool TryReadByte(ushort address, out byte value)
        {
            value = Memory.TryGetValue(address, out byte b) ? b : (byte)0;
            return true;
        }
        public bool TryWriteByte(ushort address, byte value)
        {
            if (RejectApExist && address == EcRegisterMap.ApOemByte)
                return true; // silently ignore bit 0 write
            Memory[address] = value;
            return true;
        }
    }

    [Fact]
    public void RamFan1p5_AssertsApExistClearsOnShutdownAndVerifiesReadback()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x80; // Exact JIAOLONG baseline: bit 0 = 0
        var perf = new PerformanceEngine(ec, new FakeUefiTransport());
        var curve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Custom);

        var (ok, warning) = perf.WriteRamFan1p5TableVerified(curve);
        Assert.True(ok);
        Assert.Equal("", warning);
        Assert.Equal((byte)0x81, ec.Memory[EcRegisterMap.ApOemByte]); // bit 0 asserted while preserving bit 7

        Assert.True(perf.ClearApExistOnShutdown());
        Assert.Equal((byte)0x80, ec.Memory[EcRegisterMap.ApOemByte]); // cleanly returned to EC ROM

        var rejectingEc = new RejectingApExistEcTransport { RejectApExist = true };
        rejectingEc.Memory[EcRegisterMap.ApOemByte] = 0x80;
        var rejectingPerf = new PerformanceEngine(rejectingEc, new FakeUefiTransport());
        var (badOk, badWarn) = rejectingPerf.WriteRamFan1p5TableVerified(curve);
        Assert.False(badOk);
        Assert.Contains("ApExist", badWarn);
    }

    [Fact]
    public void MuxSwitch_SupportsAmdEncodingAndSeparatesViewOnlyFromNeedsPrivilege()
    {
        // 1. AMD platform encoding: 0x00 = HybridDynamic, 0x01 = DiscreteOnly
        var amdUefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x00 } };
        var amdGen = new GeneralDevicesEngine(new FakeEcTransport(), amdUefi);
        Assert.Equal(MuxDisplayMode.HybridDynamic, amdGen.ReadMuxMode(isAmdPlatform: true));

        var toDiscrete = amdGen.SetMuxModeDetailed(MuxDisplayMode.DiscreteOnly, isAmdPlatform: true, isElevatedContext: true);
        Assert.True(toDiscrete.Success);
        Assert.Equal((byte)0x01, amdUefi.Data.OemDisplayMode);
        Assert.Equal(MuxDisplayMode.DiscreteOnly, amdGen.ReadMuxMode(isAmdPlatform: true));

        var backHybrid = amdGen.SetMuxModeDetailed(MuxDisplayMode.HybridDynamic, isAmdPlatform: true, isElevatedContext: true);
        Assert.True(backHybrid.Success);
        Assert.Equal((byte)0x00, amdUefi.Data.OemDisplayMode);

        // 2. JIAOLONG SYSTEM service: UEFI NotFound (203) + OS topology DiscreteOnly => ViewOnly (NEVER fake HybridDynamic or NeedsPrivilege)
        var missingUefi = new FakeUefiTransport
        {
            Available = false,
            FailureWin32Error = 203,
            FailureKind = UefiFailureKind.NotFound
        };
        var jiaolongGen = new GeneralDevicesEngine(new FakeEcTransport(), missingUefi);
        var dgpuOnlyTopology = new DisplayGpuTopologyInfo(
            MuxDisplayMode.DiscreteOnly,
            "独立显卡直连输出",
            "",
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            new List<string>());

        var readRes = jiaolongGen.ReadMuxState(isAmdPlatform: true, isElevatedContext: true, topologyOverride: dgpuOnlyTopology);
        Assert.Equal(MuxDisplayMode.DiscreteOnly, readRes.Mode);
        Assert.Equal(HardwareItemStatus.ViewOnly, readRes.Status);
        Assert.Contains("BIOS", readRes.Reason);

        var setRes = jiaolongGen.SetMuxModeDetailed(MuxDisplayMode.HybridDynamic, isAmdPlatform: true, isElevatedContext: true);
        Assert.False(setRes.Success);
        Assert.Equal(MuxFailureKind.FirmwareUnsupported, setRes.FailureKind);

        // 3. Standard user with ERROR_PRIVILEGE_NOT_HELD (1314) => UnavailableRetryable + NeedsPrivilege
        var privDeniedUefi = new FakeUefiTransport
        {
            Available = false,
            FailureWin32Error = 1314,
            FailureKind = UefiFailureKind.PrivilegeDenied
        };
        var stdGen = new GeneralDevicesEngine(new FakeEcTransport(), privDeniedUefi);
        var stdRead = stdGen.ReadMuxState(isAmdPlatform: false, isElevatedContext: false, topologyOverride: dgpuOnlyTopology);
        Assert.Equal(HardwareItemStatus.UnavailableRetryable, stdRead.Status);

        var stdSet = stdGen.SetMuxModeDetailed(MuxDisplayMode.DiscreteOnly, isAmdPlatform: false, isElevatedContext: false);
        Assert.False(stdSet.Success);
        Assert.Equal(MuxFailureKind.NeedsPrivilege, stdSet.FailureKind);
    }

    [Fact]
    public void BatteryEngine_PreservesBalancedAndHealthyThresholdsWhenEcLimitRegistersAreZero()
    {
        var ec = new FakeEcTransport();
        var bat = new BatteryEngine(ec);

        ec.Memory[EcRegisterMap.ApOemByte4] = 0x10; // Balanced80
        ec.Memory[EcRegisterMap.BatteryChargeLimitUp] = 0x00;
        ec.Memory[EcRegisterMap.BatteryChargeLimitDn] = 0x00;
        Assert.True(bat.TryReadHardwareSettings(out var bal));
        Assert.Equal(BatteryHealthMode.Balanced80, bal.HealthMode);
        Assert.Equal(80, bal.ChargeUpLimitPercent);
        Assert.Equal(70, bal.ChargeDownLimitPercent);

        ec.Memory[EcRegisterMap.ApOemByte4] = 0x20; // Healthy60
        Assert.True(bat.TryReadHardwareSettings(out var healthy));
        Assert.Equal(BatteryHealthMode.Healthy60, healthy.HealthMode);
        Assert.Equal(60, healthy.ChargeUpLimitPercent);
        Assert.Equal(50, healthy.ChargeDownLimitPercent);
    }

    [Fact]
    public void HardwareTruthInit_JiaolongEcBaselineInitializesRealStateAndDefaultsBootKeepCurrent()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 26;
        ec.Memory[EcRegisterMap.ApBiosControl] = 64;
        ec.Memory[EcRegisterMap.FanModeControl] = 0x00; // Balanced
        ec.Memory[EcRegisterMap.ApOemByte] = 0x80;
        ec.Memory[EcRegisterMap.ApOemByte4] = 0x08;     // Performance100, TP enabled
        ec.Memory[EcRegisterMap.OfficePl1Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl2Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl4Default] = 45;
        ec.Memory[EcRegisterMap.GamingPl1Default] = 75;
        ec.Memory[EcRegisterMap.GamingPl2Default] = 85;
        ec.Memory[EcRegisterMap.GamingPl4Default] = 85;
        ec.Memory[EcRegisterMap.TurboPl1Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl2Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl4Default] = 174;
        ec.Memory[EcRegisterMap.Pl1Setting] = 0;        // Active=0 -> fallback to active mode (Balanced) factory EC defaults!
        ec.Memory[EcRegisterMap.Pl2Setting] = 0;
        ec.Memory[EcRegisterMap.Pl4Setting] = 0;
        ec.Memory[EcRegisterMap.CpuTccOffset] = 0x85;   // 5C offset
        ec.Memory[EcRegisterMap.GpuCtgpDbCtrl] = 0x05;  // cTGP on, DB switch off
        ec.Memory[EcRegisterMap.GpuCtgpDelta] = 0;
        ec.Memory[EcRegisterMap.GpuDbMaxBoost] = 0;
        ec.Memory[EcRegisterMap.KbPowerAndBright] = 0x20; // ON, level 1
        ec.Memory[EcRegisterMap.RgbLevelR] = 3;
        ec.Memory[EcRegisterMap.RgbLevelG] = 37;
        ec.Memory[EcRegisterMap.RgbLevelB] = 25;

        var uefi = new FakeUefiTransport { Available = false, FailureWin32Error = 203, FailureKind = UefiFailureKind.NotFound };
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-jiaolong-init-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(ec, uefi, tmpState, enforceCompatibilityGate: false);
            var st = orch.GetFullState();

            Assert.False(st.Takeover.ApplyStartupModeOnBoot); // Default: keep live machine state
            Assert.Equal(OperatingMode.Balanced, st.Performance.Mode);
            Assert.Equal(75, st.Performance.CpuPl1Watts);
            Assert.Equal(85, st.Performance.CpuPl2Watts);
            Assert.Equal(85, st.Performance.CpuPl4Watts);
            Assert.Equal(45, st.Performance.OfficeDefaultPl1Watts);
            Assert.Equal(75, st.Performance.BalancedDefaultPl1Watts);
            Assert.Equal(145, st.Performance.TurboDefaultPl1Watts);
            Assert.Equal(145, st.Performance.CpuPl1MaxWatts); // Never truncated to 140W!
            Assert.Equal(5, st.Performance.CpuTccOffsetC);
            Assert.Equal(0, st.Performance.GpuDynamicBoostWatts);
            Assert.Equal(BatteryHealthMode.Performance100, st.Battery.HealthMode);
            Assert.True(st.Lighting.PowerOn);
            Assert.Equal((byte)15, st.Lighting.Red);
            Assert.Equal((byte)189, st.Lighting.Green);
            Assert.Equal((byte)128, st.Lighting.Blue);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void DiagnosticCollector_ReadsPeExportNamesWithoutLoadingLibrary()
    {
        string nativeDll = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mechrevo.Hardware.Native", "bin", "x64", "Release", "Mechrevo.Hardware.Native.dll"));
        if (!File.Exists(nativeDll)) return;

        var exports = HardwareDiagnosticCollector.ReadPeExportNames(nativeDll);
        Assert.Contains("McUefiReadUniwillVarEx", exports);
        Assert.Contains("McUefiReadVariableByGuid", exports);
    }
}

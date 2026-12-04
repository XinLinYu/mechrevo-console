using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

internal sealed class FakeEcTransport : IEcTransport
{
    public Dictionary<ushort, byte> Memory { get; } = new();
    public SmartApcTableData? SmartApcTable { get; set; }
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
    public bool TryReadSmartApcTable(out SmartApcTableData table)
    {
        if (SmartApcTable is { IsValid: true } apc)
        {
            table = apc;
            return true;
        }
        table = default;
        return false;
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
        Assert.Equal(112, NativeUefiTransport.MinimumPayloadSize);
        Assert.Equal(188, NativeUefiTransport.FullStructSize);
        Assert.Equal(67, (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.APVersionCheck)));
        Assert.Equal(98, NativeUefiTransport.OemDisplayModeOffset);
        Assert.Equal(100, (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ICpuCoreVoltageOffsetNegativeValue)));
        Assert.Equal(103, (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.FnKeyStatus)));
        Assert.Equal(109, (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ICpuCoreVoltageOffsetSupport)));

        // Simulate Jiguang X GM6AR57C 180-byte UniWillVariable with distinct padding byte [99] and firmware tail bytes [112..179]
        byte[] raw180 = new byte[180];
        BitConverter.GetBytes(0x13991D05u).CopyTo(raw180, 0);
        int projectIdOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID));
        int apVerOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.APVersionCheck));
        int muxOffset = NativeUefiTransport.OemDisplayModeOffset;
        raw180[projectIdOffset] = 25;
        raw180[apVerOffset] = 25;
        raw180[muxOffset - 1] = 0x5A; // ApUseFlag @ 97
        raw180[muxOffset] = 0x01;     // OemDisplayMode @ 98
        raw180[muxOffset + 1] = 0xA5; // Natural alignment pad @ 99
        for (int i = NativeUefiTransport.MinimumPayloadSize; i < raw180.Length; i++)
            raw180[i] = (byte)((i * 7 + 13) & 0xFF);

        Assert.True(NativeUefiTransport.TryDecodeStruct(raw180, out var parsed));
        Assert.Equal(0x13991D05u, parsed.OemBoardSsid);
        Assert.Equal((byte)25, parsed.ProjectID);
        Assert.Equal((byte)25, parsed.APVersionCheck);
        Assert.Equal((byte)0x5A, parsed.ApUseFlag);
        Assert.Equal((byte)0x01, parsed.OemDisplayMode);

        // Modify OemDisplayMode and patch back into a fresh 180B firmware buffer
        parsed.OemDisplayMode = 0x02;
        byte[] writeBuf = (byte[])raw180.Clone();
        Assert.True(NativeUefiTransport.TryPatchStructBuffer(parsed, writeBuf));
        Assert.Equal((byte)0x5A, writeBuf[muxOffset - 1]);
        Assert.Equal((byte)0x02, writeBuf[muxOffset]);
        Assert.Equal((byte)0xA5, writeBuf[muxOffset + 1]); // Natural pad @ 99 MUST remain untouched!
        Assert.Equal((byte)25, writeBuf[projectIdOffset]);

        // Trailing firmware Reserved bytes [112..179] MUST remain untouched byte-for-byte
        for (int i = NativeUefiTransport.MinimumPayloadSize; i < writeBuf.Length; i++)
            Assert.Equal(raw180[i], writeBuf[i]);

        // Surgical 1-byte patch touches ONLY target offset
        byte[] surgicalBuf = (byte[])raw180.Clone();
        Assert.True(NativeUefiTransport.TryPatchByteAtOffset(surgicalBuf, muxOffset, 0x02));
        for (int i = 0; i < surgicalBuf.Length; i++)
            Assert.Equal(i == muxOffset ? (byte)0x02 : raw180[i], surgicalBuf[i]);

        // Undersized buffer (< 112B) must be rejected cleanly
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
        Assert.Contains("McUefiWriteVariableByGuid", exports);
        Assert.Contains("McNvGetThermalLimit", exports);
    }

    [Fact]
    public void OemServiceHandoff_FourStateMatrixAndSnapshotParsingMatchAdr0015()
    {
        // AutoStart=ON + RuntimeAcquire -> Our=Auto, OEM=Disabled, do not start OEM
        Assert.Equal((2u, 4u, false), OemServiceHandoff.ComputeServiceMatrix(OemHandoffTransition.RuntimeAcquire, autoStartEnabled: true, oemOriginalStartMode: 2, oemWasRunning: true));
        // AutoStart=OFF + RuntimeAcquire -> Our=Manual, OEM=Auto (preserved for reboot), do not start OEM while we run
        Assert.Equal((3u, 2u, false), OemServiceHandoff.ComputeServiceMatrix(OemHandoffTransition.RuntimeAcquire, autoStartEnabled: false, oemOriginalStartMode: 2, oemWasRunning: true));
        // AutoStart=ON + CompleteExit -> Our=Auto, OEM=Manual (no boot race!) + start OEM immediately
        Assert.Equal((2u, 3u, true), OemServiceHandoff.ComputeServiceMatrix(OemHandoffTransition.CompleteExit, autoStartEnabled: true, oemOriginalStartMode: 2, oemWasRunning: true));
        // AutoStart=OFF + CompleteExit -> Our=Manual, OEM=Auto (works immediately AND after reboot!) + start OEM
        Assert.Equal((3u, 2u, true), OemServiceHandoff.ComputeServiceMatrix(OemHandoffTransition.CompleteExit, autoStartEnabled: false, oemOriginalStartMode: 2, oemWasRunning: true));
        // SyncAutoStart=OFF -> Our=Manual, OEM=Auto, keep OEM stopped while our console is open
        Assert.Equal((3u, 2u, false), OemServiceHandoff.ComputeServiceMatrix(OemHandoffTransition.SyncAutoStart, autoStartEnabled: false, oemOriginalStartMode: 2, oemWasRunning: true));
        // SyncAutoStart=ON -> Our=Auto, OEM=Disabled
        Assert.Equal((2u, 4u, false), OemServiceHandoff.ComputeServiceMatrix(OemHandoffTransition.SyncAutoStart, autoStartEnabled: true, oemOriginalStartMode: 2, oemWasRunning: true));

        // Snapshot parsing supports both JSON array and single-object PS 5.1 serialization while excluding kernel drivers
        string arrayJson = """{"Services":[{"Name":"GCUBridge","OriginalStartMode":2,"WasRunning":true},{"Name":"UWACPIDriver","OriginalStartMode":3,"WasRunning":true}]}""";
        var parsedArray = OemServiceHandoff.ParseSnapshotServicesJson(arrayJson);
        Assert.Single(parsedArray);
        Assert.Equal("GCUBridge", parsedArray[0].Name);
        Assert.Equal(2, parsedArray[0].OriginalStartMode);
        Assert.True(parsedArray[0].WasRunning);

        string singleObjJson = """{"Services":{"Name":"GCUBridge","OriginalStartMode":2,"WasRunning":false}}""";
        var parsedSingle = OemServiceHandoff.ParseSnapshotServicesJson(singleObjJson);
        Assert.Single(parsedSingle);
        Assert.Equal("GCUBridge", parsedSingle[0].Name);
        Assert.False(parsedSingle[0].WasRunning);
    }

    [Fact]
    public void MuxTopology_Session0EmptyPrimaryWithDualGpuReturnsUnknownNotHybrid()
    {
        var session0Dual = GeneralDevicesEngine.InferMuxFromTopology(
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            "AMD Radeon(TM) Graphics",
            primaryAdapterString: "");
        Assert.Equal(MuxDisplayMode.Unknown, session0Dual.Mode);

        var session1DiscretePrimary = GeneralDevicesEngine.InferMuxFromTopology(
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            "AMD Radeon(TM) Graphics",
            primaryAdapterString: "NVIDIA GeForce RTX 5060 Laptop GPU");
        Assert.Equal(MuxDisplayMode.DiscreteOnly, session1DiscretePrimary.Mode);

        var session1HybridPrimary = GeneralDevicesEngine.InferMuxFromTopology(
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            "AMD Radeon(TM) Graphics",
            primaryAdapterString: "AMD Radeon(TM) Graphics");
        Assert.Equal(MuxDisplayMode.HybridDynamic, session1HybridPrimary.Mode);

        var discreteOnlyNoIgpu = GeneralDevicesEngine.InferMuxFromTopology(
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            "",
            primaryAdapterString: "");
        Assert.Equal(MuxDisplayMode.DiscreteOnly, discreteOnlyNoIgpu.Mode);
    }

    [Fact]
    public void CustomMode_SetsEc1830Bit7PreservesAcRecoveryAndAvoidsTurboBitOnDc()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x80;
        ec.Memory[EcRegisterMap.AcRecoveryEc] = 0x08; // bit 3 = AC Recovery ON
        var perf = new PerformanceEngine(ec, new FakeUefiTransport());

        var dcCustom = PerformanceEngine.CreatePreset(OperatingMode.Balanced) with
        {
            Mode = OperatingMode.Custom,
            FanCurve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Custom)
        };

        var (verified, warning) = perf.ApplyModeAndSettings(dcCustom, onBattery: false, writeCpuVoltageOffset: false, physicallyOnBattery: true);
        Assert.True(verified);
        Assert.Equal("", warning);
        Assert.Equal((byte)0x88, ec.Memory[EcRegisterMap.AcRecoveryEc]); // bit 7 Custom ON + bit 3 preserved
        Assert.Equal((byte)0x00, ec.Memory[EcRegisterMap.FanModeControl]); // Balanced base 0x00, NOT Turbo 0x10!
        Assert.Equal((byte)0x81, ec.Memory[EcRegisterMap.ApOemByte]); // ApExist bit 0 ON

        // TryReadCurrentModeAndBoost recognizes EC[1830] bit 7 even if EC[1798] is 64
        ec.Memory[EcRegisterMap.ApBiosControl] = 64;
        Assert.True(perf.TryReadCurrentModeAndBoost(out var readMode, out bool readBoost));
        Assert.Equal(OperatingMode.Custom, readMode);
        Assert.False(readBoost);

        // Switching back to Balanced clears EC[1830] bit 7 while preserving AC Recovery bit 3
        perf.ApplyModeAndSettings(PerformanceEngine.CreatePreset(OperatingMode.Balanced), onBattery: false, writeCpuVoltageOffset: false, physicallyOnBattery: false);
        Assert.Equal((byte)0x08, ec.Memory[EcRegisterMap.AcRecoveryEc]);

        // On AC with active GPU OC, Custom mode sets EC[1873]=0x10 + EC[1830] bit 7
        var acOcCustom = dcCustom with { GpuCoreClockOffsetMhz = 80 };
        perf.ApplyModeAndSettings(acOcCustom, onBattery: false, writeCpuVoltageOffset: false, physicallyOnBattery: false);
        Assert.Equal((byte)0x10, ec.Memory[EcRegisterMap.FanModeControl]);
        Assert.Equal((byte)0x88, ec.Memory[EcRegisterMap.AcRecoveryEc]);
    }

    [Fact]
    public void BatteryPerformanceUpdateGuard_BlocksFanCurveAndCustomBypassWhenEnabledAndAllowsWhenDisabled()
    {
        var prev = PerformanceEngine.CreatePreset(OperatingMode.Balanced);
        var curveEdit = prev with { Mode = OperatingMode.Custom, FanCurve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Turbo) };
        var tccEdit = prev with { CpuTccOffsetC = 15 };
        var whisperOnly = prev with { WhisperModeEnabled = true, WhisperTargetFps = 40 };

        // Battery + AutoSave ON -> block fan curve custom bypass and TCC tweak, allow WhisperMode
        var (okCurve, curveNotice) = SafetyGuardrails.EvaluateBatteryPerformanceUpdateGuard(prev, curveEdit, onBattery: true, batteryAutoSaveEnabled: true, fanCurveChanged: true);
        Assert.False(okCurve);
        Assert.NotEmpty(curveNotice);

        var (okTcc, _) = SafetyGuardrails.EvaluateBatteryPerformanceUpdateGuard(prev, tccEdit, onBattery: true, batteryAutoSaveEnabled: true, fanCurveChanged: false);
        Assert.False(okTcc);

        var (okWhisper, _) = SafetyGuardrails.EvaluateBatteryPerformanceUpdateGuard(prev, whisperOnly, onBattery: true, batteryAutoSaveEnabled: true, fanCurveChanged: false);
        Assert.True(okWhisper);

        // Battery + AutoSave OFF -> allow all custom & fan curve adjustments
        var (okUnprotected, _) = SafetyGuardrails.EvaluateBatteryPerformanceUpdateGuard(prev, curveEdit, onBattery: true, batteryAutoSaveEnabled: false, fanCurveChanged: true);
        Assert.True(okUnprotected);
    }

    [Fact]
    public void RuntimeDiagnosticLog_SanitizesPathsAndRotatesAtSizeLimit()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mc-log-test-{Guid.NewGuid():N}");
        string logPath = Path.Combine(dir, "runtime.log");
        string backupPath = logPath + ".1";
        try
        {
            for (int i = 0; i < 6; i++)
            {
                RuntimeDiagnosticLog.WriteToPath(
                    logPath,
                    "mux",
                    $"entry={i} path=C:\\Users\\SecretUser\\Documents\\test.txt\nmultiline",
                    source: "Test",
                    maxBytes: 220);
            }

            Assert.True(File.Exists(logPath));
            Assert.True(File.Exists(backupPath));
            string allText = File.ReadAllText(backupPath) + File.ReadAllText(logPath);
            Assert.DoesNotContain("SecretUser", allText);
            Assert.Contains("[MUX]", allText);
            Assert.Contains("entry=5", allText);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class FakeOemServiceControllerOps : IOemServiceControllerOps
    {
        public Dictionary<string, uint> StartTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, System.ServiceProcess.ServiceControllerStatus> Statuses { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailSetStartTypeServices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailStartServices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailStopServices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, int, bool>? ShouldFailReadStartType { get; set; }
        public Func<string, uint, int, bool>? ShouldFailSetStartType { get; set; }
        public Dictionary<string, int> ReadStartTypeCalls { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> SetStartTypeCalls { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ListenerOwnerMatched { get; set; }
        public bool OemProcessRunning { get; set; }
        public int TerminateProcessesCount { get; private set; }

        public bool TryGetStartType(string serviceName, out uint startType)
        {
            int callIndex = ReadStartTypeCalls.GetValueOrDefault(serviceName) + 1;
            ReadStartTypeCalls[serviceName] = callIndex;
            if (ShouldFailReadStartType?.Invoke(serviceName, callIndex) == true)
            {
                startType = 0;
                return false;
            }
            return StartTypes.TryGetValue(serviceName, out startType);
        }

        public (bool Success, int Win32Error) SetStartType(string serviceName, uint startType)
        {
            int callIndex = SetStartTypeCalls.GetValueOrDefault(serviceName) + 1;
            SetStartTypeCalls[serviceName] = callIndex;
            if (FailSetStartTypeServices.Contains(serviceName) ||
                ShouldFailSetStartType?.Invoke(serviceName, startType, callIndex) == true)
                return (false, 5);
            StartTypes[serviceName] = startType;
            return (true, 0);
        }

        public System.ServiceProcess.ServiceControllerStatus? GetStatus(string serviceName) =>
            Statuses.TryGetValue(serviceName, out var st) ? st : null;

        public (bool Started, System.ServiceProcess.ServiceControllerStatus FinalStatus, string Error) StartAndWaitRunning(string serviceName, TimeSpan timeout)
        {
            if (FailStartServices.Contains(serviceName))
            {
                Statuses[serviceName] = System.ServiceProcess.ServiceControllerStatus.StartPending;
                return (false, System.ServiceProcess.ServiceControllerStatus.StartPending, "timeout");
            }
            Statuses[serviceName] = System.ServiceProcess.ServiceControllerStatus.Running;
            return (true, System.ServiceProcess.ServiceControllerStatus.Running, "");
        }

        public (bool Stopped, System.ServiceProcess.ServiceControllerStatus FinalStatus, string Error) StopAndWaitStopped(string serviceName, TimeSpan timeout)
        {
            if (FailStopServices.Contains(serviceName))
            {
                return (false, Statuses.GetValueOrDefault(serviceName, System.ServiceProcess.ServiceControllerStatus.StartPending), "stop-failed");
            }
            Statuses[serviceName] = System.ServiceProcess.ServiceControllerStatus.Stopped;
            return (true, System.ServiceProcess.ServiceControllerStatus.Stopped, "");
        }

        public (bool ListenerOwnerMatched, bool OemProcessRunning, string Detail) ProbeOemBridgeReadOnly(string serviceName, int mqttPort) =>
            (ListenerOwnerMatched, OemProcessRunning, $"listener={ListenerOwnerMatched},proc={OemProcessRunning}");

        public List<string> TerminateOemUserProcesses()
        {
            TerminateProcessesCount++;
            return new List<string>();
        }
    }

    private sealed class UnilateralRejectEcTransport : IEcTransport
    {
        public Dictionary<ushort, byte> Memory { get; } = new();
        public bool RejectEc1830Bit7 { get; set; }
        public bool FreezeCurveAfterFirstWrite { get; set; }
        private bool _curveFrozen;
        public bool IsAvailable => true;

        public bool TryReadByte(ushort address, out byte value)
        {
            value = Memory.TryGetValue(address, out byte b) ? b : (byte)0;
            return true;
        }

        public bool TryWriteByte(ushort address, byte value)
        {
            if (RejectEc1830Bit7 && address == EcRegisterMap.AcRecoveryEc)
            {
                Memory[address] = (byte)(value & 0x7F); // unilaterally strip bit 7 while allowing lower bits
                return true;
            }

            if (FreezeCurveAfterFirstWrite && _curveFrozen &&
                address >= EcRegisterMap.RamFanCpuDutyBase && address < EcRegisterMap.RamFanCpuDutyBase + 16)
            {
                return true; // silently ignore rollback curve writes so EC remains half-written with rejected curve!
            }

            Memory[address] = value;
            if (FreezeCurveAfterFirstWrite && address == (ushort)(EcRegisterMap.RamFanCpuDutyBase + 15))
            {
                _curveFrozen = true;
            }
            return true;
        }
    }

    [Fact]
    public void CompleteExit_WriteLockBlocksAllLocalEcWritesAndOnlyRestoresApExistAfterCleanRollback()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81; // ApExist=1
        ec.Memory[EcRegisterMap.KbPowerAndBright] = 0x20; // backlight ON
        var uefi = new FakeUefiTransport();
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-lock-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(
                ec,
                uefi,
                tmpState,
                enforceCompatibilityGate: false,
                livePowerSourceProvider: () => LivePowerSourceState.AcOnline);

            // Lock writes BEFORE handing off to OEM
            orch.BeginOemExitHandoffLock();
            Assert.True(orch.IsHandoffWriteLocked);
            Assert.Equal((byte)0x80, ec.Memory[EcRegisterMap.ApOemByte]); // ApExist cleared once

            // Resume ApExist assertion, mode switch, perf update, and lid scan code MUST all be blocked
            orch.EnsureApExistIfActive();
            Assert.Equal((byte)0x80, ec.Memory[EcRegisterMap.ApOemByte]);

            var (modeOk, modeMsg, _) = orch.SetOperatingMode(OperatingMode.Turbo);
            Assert.False(modeOk);
            Assert.Contains("交接", modeMsg);
            Assert.Equal((byte)0x00, ec.Memory.GetValueOrDefault(EcRegisterMap.FanModeControl));

            var (perfOk, _, _) = orch.UpdatePerformanceDetailed(PerformanceEngine.CreatePreset(OperatingMode.Custom));
            Assert.False(perfOk);

            orch.HandleScanCode(195); // Lid closed must NOT mutate keyboard EC register while write-locked
            Assert.Equal((byte)0x20, ec.Memory[EcRegisterMap.KbPowerAndBright]);

            // Failed handoff with uncertain rollback MUST stay read-only and MUST NOT restore ApExist
            orch.CompleteOemExitHandoffRollback(rollbackVerifiedClean: false);
            Assert.True(orch.IsHandoffUncertainReadOnly);
            Assert.True(orch.IsHandoffWriteLocked);
            Assert.Equal((byte)0x80, ec.Memory[EcRegisterMap.ApOemByte]);
            var (stillBlocked, roMsg, _) = orch.SetOperatingMode(OperatingMode.Office);
            Assert.False(stillBlocked);
            Assert.Contains("只读保护", roMsg);

            // Only explicit verified takeover clears uncertain read-only lock and restores ApExist
            orch.ReleaseHandoffLockAfterVerifiedTakeover();
            Assert.False(orch.IsHandoffUncertainReadOnly);
            Assert.False(orch.IsHandoffWriteLocked);
            Assert.Equal((byte)0x81, ec.Memory[EcRegisterMap.ApOemByte]);

            // Clean rollback restores writes + ApExist immediately
            orch.BeginOemExitHandoffLock();
            Assert.Equal((byte)0x80, ec.Memory[EcRegisterMap.ApOemByte]);
            orch.CompleteOemExitHandoffRollback(rollbackVerifiedClean: true);
            Assert.False(orch.IsHandoffWriteLocked);
            Assert.Equal((byte)0x81, ec.Memory[EcRegisterMap.ApOemByte]);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void OemServiceHandoff_CompleteExitRollsBackPartialOemStartAndDistinguishesReadinessLevels()
    {
        var managed = new List<ManagedOemServiceEntry> { new("GCUBridge", 2, true) };

        // 1. OEM fails to reach Running -> rolls back start types & stops OEM cleanly (RollbackVerifiedClean=true)
        var failStartOps = new FakeOemServiceControllerOps();
        failStartOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        failStartOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        failStartOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;
        failStartOps.FailStartServices.Add("GCUBridge");

        var failOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: false,
            managed,
            failStartOps,
            totalBudgetMs: 4000);
        Assert.False(failOutcome.Success);
        Assert.Equal(OemHandoffReadiness.Failed, failOutcome.Readiness);
        Assert.True(failOutcome.RollbackVerifiedClean);
        Assert.Equal(OemServiceHandoff.ServiceStartAuto, failStartOps.StartTypes[OemTakeoverManager.HardwareServiceName]);
        Assert.Equal(OemServiceHandoff.ServiceStartDisabled, failStartOps.StartTypes["GCUBridge"]);
        Assert.Equal(System.ServiceProcess.ServiceControllerStatus.Stopped, failStartOps.Statuses["GCUBridge"]);
        Assert.True(failStartOps.TerminateProcessesCount >= 1);

        // 2. Rollback stop ALSO fails -> RollbackVerifiedClean=false (caller must stay read-only)
        failStartOps.FailStopServices.Add("GCUBridge");
        var dirtyOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: false,
            managed,
            failStartOps,
            totalBudgetMs: 4000);
        Assert.False(dirtyOutcome.Success);
        Assert.False(dirtyOutcome.RollbackVerifiedClean);
        Assert.Contains("只读保护", dirtyOutcome.Summary);

        // 3. OEM Running + listener owner matched -> ListenerDetectedUnverified (honest: app-layer unverified)
        var okListenerOps = new FakeOemServiceControllerOps { ListenerOwnerMatched = true, OemProcessRunning = true };
        okListenerOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        okListenerOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        okListenerOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;

        var listenerOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: false,
            managed,
            okListenerOps,
            totalBudgetMs: 4000);
        Assert.True(listenerOutcome.Success);
        Assert.Equal(OemHandoffReadiness.ListenerDetectedUnverified, listenerOutcome.Readiness);
        Assert.Contains("未确认", listenerOutcome.Summary);
        Assert.Equal(OemServiceHandoff.ServiceStartDemand, okListenerOps.StartTypes[OemTakeoverManager.HardwareServiceName]);
        Assert.Equal(OemServiceHandoff.ServiceStartAuto, okListenerOps.StartTypes["GCUBridge"]);

        // 4. OEM Running + no listener -> MUST fail handoff (ServiceRunningNoListener) and cleanly roll back OEM & start types!
        var noListenerOps = new FakeOemServiceControllerOps { ListenerOwnerMatched = false, OemProcessRunning = false };
        noListenerOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        noListenerOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        noListenerOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;

        var noListenerOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: true,
            managed,
            noListenerOps,
            totalBudgetMs: 1200);
        Assert.False(noListenerOutcome.Success);
        Assert.Equal(OemHandoffReadiness.ServiceRunningNoListener, noListenerOutcome.Readiness);
        Assert.True(noListenerOutcome.RollbackVerifiedClean);
        Assert.Equal(OemServiceHandoff.ServiceStartAuto, noListenerOps.StartTypes[OemTakeoverManager.HardwareServiceName]);
        Assert.Equal(OemServiceHandoff.ServiceStartDisabled, noListenerOps.StartTypes["GCUBridge"]);
        Assert.Equal(System.ServiceProcess.ServiceControllerStatus.Stopped, noListenerOps.Statuses["GCUBridge"]);
    }

    [Fact]
    public void CompleteExitTimeoutReconciliation_CorrelatesSameOperationTokenWithoutWakingService()
    {
        const string token = "tok-abc123";
        var completedTx = new HandoffTransactionRecord(
            token, DateTime.UtcNow.AddSeconds(-4), DateTime.UtcNow,
            "Completed", OemHandoffReadiness.ListenerDetectedUnverified,
            Success: true, ServiceStopping: true, RollbackVerifiedClean: true, ReadOnlyLocked: false,
            Message: "已检测到监听");

        var okRes = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => completedTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Stopped,
            needsOemExitHandoff: () => false);
        Assert.True(okRes.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.ListenerDetectedUnverified, okRes.Readiness);

        // Still in progress -> must NOT silently exit
        var inProgressTx = completedTx with { Phase = "InProgress", Success = false, ServiceStopping = false };
        var pendingRes = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => inProgressTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => true);
        Assert.False(pendingRes.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, pendingRes.Readiness);

        // Mismatched token from an earlier session -> must NOT reuse stale success
        var staleTx = completedTx with { OperationToken = "tok-old" };
        var staleRes = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => staleTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => true);
        Assert.False(staleRes.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, staleRes.Readiness);

        // Explicit force exit is still honored
        var forcedRes = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: true,
            readTransaction: () => inProgressTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => true);
        Assert.True(forcedRes.ShouldExitApp);
    }

    [Fact]
    public void OemServiceHandoff_SyncAutoStartRollsBackBothServicesOnPartialFailure()
    {
        var ops = new FakeOemServiceControllerOps();
        ops.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        ops.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        ops.FailSetStartTypeServices.Add("GCUBridge"); // second service write fails!

        var managed = new List<ManagedOemServiceEntry> { new("GCUBridge", 2, true) };
        var (ok, detail) = OemServiceHandoff.SyncAutoStartServicesCore(autoStartEnabled: false, managed, ops);

        Assert.False(ok);
        Assert.Contains("回滚", detail);
        // MechrevoConsoleService MUST be rolled back to Auto (2), NOT left as Manual (3)!
        Assert.Equal(OemServiceHandoff.ServiceStartAuto, ops.StartTypes[OemTakeoverManager.HardwareServiceName]);
        Assert.Equal(OemServiceHandoff.ServiceStartDisabled, ops.StartTypes["GCUBridge"]);
    }

    [Fact]
    public void MuxInternalDisplayPath_ClassifiesOnlyInternalPanelAndNeverGuessesFromVendorIdOrVirtualAdapter()
    {
        var dGpus = new[] { "NVIDIA GeForce RTX 5060 Laptop GPU" };
        var iGpus = new[] { "AMD Radeon(TM) 610M" };

        // 1. External RTX monitor is primary, but built-in eDP internal panel is driven by AMD iGPU -> HybridDynamic
        var extPrimaryPaths = new List<ActiveDisplayPathInfo>
        {
            new(IsInternalPanel: false, AdapterName: "NVIDIA GeForce RTX 5060 Laptop GPU", OutputTechnologyLabel: "HDMI"),
            new(IsInternalPanel: true, AdapterName: "AMD Radeon(TM) 610M", OutputTechnologyLabel: "eDP")
        };
        var r1 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(
            dGpus, iGpus, extPrimaryPaths, legacyPrimaryAdapterString: "NVIDIA GeForce RTX 5060 Laptop GPU");
        Assert.Equal(MuxDisplayMode.HybridDynamic, r1.Mode);

        // 2. External monitor connected, built-in eDP internal panel driven by RTX -> DiscreteOnly
        var dgpuInternalPaths = new List<ActiveDisplayPathInfo>
        {
            new(IsInternalPanel: false, AdapterName: "NVIDIA GeForce RTX 5060 Laptop GPU", OutputTechnologyLabel: "DP_EXTERNAL"),
            new(IsInternalPanel: true, AdapterName: "NVIDIA GeForce RTX 5060 Laptop GPU", OutputTechnologyLabel: "eDP")
        };
        var r2 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(dGpus, iGpus, dgpuInternalPaths);
        Assert.Equal(MuxDisplayMode.DiscreteOnly, r2.Mode);

        // 3. Internal panel driven by Microsoft Basic Display Adapter -> Unknown (NEVER Hybrid!)
        var basicPaths = new List<ActiveDisplayPathInfo>
        {
            new(IsInternalPanel: true, AdapterName: "Microsoft Basic Display Adapter", OutputTechnologyLabel: "eDP")
        };
        var r3 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(dGpus, iGpus, basicPaths);
        Assert.Equal(MuxDisplayMode.Unknown, r3.Mode);

        // 4. Raw vendor IDs VEN_1002 / VEN_8086 without resolved product name MUST return Unknown
        var vendorOnlyPaths = new List<ActiveDisplayPathInfo>
        {
            new(IsInternalPanel: true, AdapterName: @"PCI\VEN_1002&DEV_164E", OutputTechnologyLabel: "eDP")
        };
        var r4 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(dGpus, iGpus, vendorOnlyPaths);
        Assert.Equal(MuxDisplayMode.Unknown, r4.Mode);
        Assert.Equal(MuxDisplayMode.Unknown, GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(
            dGpus, iGpus, new[] { new ActiveDisplayPathInfo(true, "VEN_8086", "eDP") }).Mode);

        // 5. Lid closed (only external display path active) with dual GPU -> Unknown (do NOT judge internal panel from external screen)
        var lidClosedPaths = new List<ActiveDisplayPathInfo>
        {
            new(IsInternalPanel: false, AdapterName: "NVIDIA GeForce RTX 5060 Laptop GPU", OutputTechnologyLabel: "HDMI")
        };
        var r5 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(dGpus, iGpus, lidClosedPaths);
        Assert.Equal(MuxDisplayMode.Unknown, r5.Mode);

        // 6. Legacy fallback topology with dual GPU + Microsoft Basic Display Adapter -> Unknown (v1.3.2 regression counterexample)
        var r6 = GeneralDevicesEngine.InferMuxFromTopology(
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            "AMD Radeon(TM) 610M",
            "Microsoft Basic Display Adapter");
        Assert.Equal(MuxDisplayMode.Unknown, r6.Mode);

        // 7. Internal active path temporarily unavailable (activePaths empty) + external primary driven by iGPU ->
        //    MUST return Unknown, NEVER substitute external primary monitor to guess HybridDynamic!
        var r7 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(
            dGpus,
            iGpus,
            Array.Empty<ActiveDisplayPathInfo>(),
            legacyPrimaryAdapterString: "AMD Radeon(TM) 610M");
        Assert.Equal(MuxDisplayMode.Unknown, r7.Mode);

        // 8. Internal active path temporarily unavailable + external primary driven by dGPU -> MUST also return Unknown!
        var r8 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(
            dGpus,
            iGpus,
            Array.Empty<ActiveDisplayPathInfo>(),
            legacyPrimaryAdapterString: "NVIDIA GeForce RTX 5060 Laptop GPU");
        Assert.Equal(MuxDisplayMode.Unknown, r8.Mode);

        // 9. Internal active path unavailable, ONLY dGPU present (iGPU disabled in BIOS) -> DiscreteOnly
        var r9 = GeneralDevicesEngine.InferMuxFromInternalDisplayPaths(
            dGpus,
            Array.Empty<string>(),
            Array.Empty<ActiveDisplayPathInfo>(),
            legacyPrimaryAdapterString: "");
        Assert.Equal(MuxDisplayMode.DiscreteOnly, r9.Mode);
    }

    [Fact]
    public void LivePowerGuardrails_BlocksOnStaleTelemetryUnknownPowerAndGpuTempLimit()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81;
        var uefi = new FakeUefiTransport();
        var currentPower = LivePowerSourceState.OnBattery;
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-power-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(
                ec,
                uefi,
                tmpState,
                enforceCompatibilityGate: false,
                livePowerSourceProvider: () => currentPower);

            // Default BatteryAutoSaveEnabled=true; live power is OnBattery (even if cached telemetry thinks AC!)
            var (turboOk, turboMsg, _) = orch.SetOperatingMode(OperatingMode.Turbo);
            Assert.False(turboOk);
            Assert.Contains("离电", turboMsg);
            Assert.Equal((byte)0x00, ec.Memory.GetValueOrDefault(EcRegisterMap.FanModeControl));

            var cur = orch.GetFullState().Performance;
            var (tempOk, _, _) = orch.UpdatePerformanceDetailed(cur with { GpuTempLimitC = 80 });
            Assert.False(tempOk);

            // Live power Unknown with protection enabled -> fail-closed!
            currentPower = LivePowerSourceState.Unknown;
            var (unkModeOk, unkModeMsg, _) = orch.SetOperatingMode(OperatingMode.Custom);
            Assert.False(unkModeOk);
            Assert.Contains("无法确认电源", unkModeMsg);

            var customCurve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Turbo);
            var (unkCurveOk, unkCurveMsg, _) = orch.UpdatePerformanceDetailed(cur with { Mode = OperatingMode.Custom, FanCurve = customCurve });
            Assert.False(unkCurveOk);
            Assert.Contains("无法确认电源", unkCurveMsg);

            // Disable BatteryAutoSaveEnabled -> OnBattery custom fan curve is allowed and uses Balanced base 0x00 + EC[1830] bit 7
            currentPower = LivePowerSourceState.OnBattery;
            orch.UpdatePreferences(orch.GetFullState().Preferences with { BatteryAutoSaveEnabled = false });
            var (unprotOk, _, stAfter) = orch.UpdatePerformanceDetailed(cur with { Mode = OperatingMode.Custom, FanCurve = customCurve });
            Assert.True(unprotOk);
            Assert.Equal(OperatingMode.Custom, stAfter.Performance.Mode);
            Assert.Equal((byte)0x80, (byte)(ec.Memory[EcRegisterMap.AcRecoveryEc] & 0x80));
            Assert.Equal((byte)0x00, ec.Memory[EcRegisterMap.FanModeControl]);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void EcCustomModeUnilateralRejection_RollsBackHardwareAndMarksUnconfirmedWhenRollbackFails()
    {
        var ec = new UnilateralRejectEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81;
        ec.Memory[EcRegisterMap.AcRecoveryEc] = 0x08; // AC recovery ON, custom bit 7 OFF
        ec.Memory[EcRegisterMap.ApBiosControl] = 64;
        ec.Memory[EcRegisterMap.FanModeControl] = 0x00; // Balanced
        var uefi = new FakeUefiTransport();
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-ec-reject-{Guid.NewGuid():N}.json");

        try
        {
            // 0. Pure mode decode check: EC[1798]==65 with EC[1830] bit 7==0 MUST NOT decode as Custom!
            var rawPerf = new PerformanceEngine(ec, uefi);
            ec.Memory[EcRegisterMap.ApBiosControl] = 65;
            Assert.True(rawPerf.TryReadCurrentModeAndBoost(out var decodedMode, out _));
            Assert.Equal(OperatingMode.Balanced, decodedMode);
            ec.Memory[EcRegisterMap.ApBiosControl] = 64;

            using var orch = new HardwareOrchestrator(
                ec,
                uefi,
                tmpState,
                enforceCompatibilityGate: false,
                livePowerSourceProvider: () => LivePowerSourceState.AcOnline);

            // Seed verified Balanced state on EC & disk
            var (initOk, _, initState) = orch.SetOperatingMode(OperatingMode.Balanced);
            Assert.True(initOk);
            byte balancedDutyIdx6 = ec.Memory[(ushort)(EcRegisterMap.RamFanCpuDutyBase + 6)];

            // 1. Unilateral rejection of EC[1830] bit 7 while EC[1798]=65 & curve bytes accept writes:
            //    Must fail, NOT save rejected custom curve to disk, and roll EC back to Balanced!
            ec.RejectEc1830Bit7 = true;
            var aggressiveCurve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Turbo);
            var (ok1, msg1, st1) = orch.UpdatePerformanceDetailed(initState.Performance with
            {
                Mode = OperatingMode.Custom,
                FanCurve = aggressiveCurve
            });
            Assert.False(ok1);
            Assert.Contains("EC[1830] bit 7", msg1);
            Assert.Contains("恢复至上一核验状态", msg1);
            Assert.Equal(OperatingMode.Balanced, st1.Performance.Mode);
            Assert.Equal(HardwareItemStatus.Available, st1.Performance.ReadStatus);
            Assert.Equal((byte)64, ec.Memory[EcRegisterMap.ApBiosControl]); // rolled back from 65 -> 64!
            Assert.Equal(balancedDutyIdx6, ec.Memory[(ushort)(EcRegisterMap.RamFanCpuDutyBase + 6)]); // curve rolled back!

            // Persisted file MUST still be Balanced, never rejected Custom
            var persisted = ConsoleStateStore.Load(tmpState).State;
            Assert.NotNull(persisted);
            Assert.Equal(OperatingMode.Balanced, persisted!.Performance.Mode);

            // 2. When EC accepts the custom curve bytes, rejects EC[1830] bit 7, AND refuses rollback writes ->
            //    must mark Performance.ReadStatus = UnavailableRetryable ("硬件状态未确认")
            ec.FreezeCurveAfterFirstWrite = true;
            var (ok2, msg2, st2) = orch.UpdatePerformanceDetailed(st1.Performance with
            {
                Mode = OperatingMode.Custom,
                FanCurve = aggressiveCurve
            });
            Assert.False(ok2);
            Assert.Contains("硬件状态未确认", msg2);
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, st2.Performance.ReadStatus);

            // Passive GetFullState poll MUST preserve UnavailableRetryable so stale UI never pretends to be confirmed
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, orch.GetFullState().Performance.ReadStatus);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void CompleteExit_ReVerifyWithExistingTokenNeverSendsShutdownOrWakesService()
    {
        const string token = "tok-reverify-001";
        int wakeCalls = 0;
        int sendIpcCalls = 0;
        int waitStopCalls = 0;
        var currentTx = new HandoffTransactionRecord(
            token, DateTime.UtcNow.AddSeconds(-6), DateTime.UtcNow,
            Phase: "InProgress", OemHandoffReadiness.TimedOutUncertain,
            Success: false, ServiceStopping: false, RollbackVerifiedClean: false, ReadOnlyLocked: true,
            Message: "仍在交接中");
        var ourStatus = System.ServiceProcess.ServiceControllerStatus.Running;
        bool needsOem = true;

        // 1. Clicking "重新核验交接结果" while transaction is still InProgress MUST be strictly read-only:
        //    NEVER wakes service and NEVER sends another CmdShutdownService IPC request!
        var reverifyPending = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 1000,
            existingToken: token,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => currentTx,
            getOurServiceStatus: () => ourStatus,
            needsOemExitHandoff: () => needsOem,
            wakeService: _ => { wakeCalls++; return true; },
            sendShutdownIpc: _ => { sendIpcCalls++; return default; },
            waitServiceStopped: (_, _) => { waitStopCalls++; return true; });

        Assert.False(reverifyPending.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, reverifyPending.Readiness);
        Assert.Equal(token, reverifyPending.OperationToken);
        Assert.Equal(0, wakeCalls);
        Assert.Equal(0, sendIpcCalls);
        Assert.Equal(0, waitStopCalls);

        // 2. Even if our service is Stopped while transaction is still uncertain, re-verify MUST NOT wake it!
        ourStatus = System.ServiceProcess.ServiceControllerStatus.Stopped;
        var reverifyStopped = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 1000,
            existingToken: token,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => currentTx,
            getOurServiceStatus: () => ourStatus,
            needsOemExitHandoff: () => true,
            wakeService: _ => { wakeCalls++; return true; },
            sendShutdownIpc: _ => { sendIpcCalls++; return default; },
            waitServiceStopped: (_, _) => { waitStopCalls++; return true; });

        Assert.False(reverifyStopped.ShouldExitApp);
        Assert.Equal(0, wakeCalls);
        Assert.Equal(0, sendIpcCalls);

        // 3. Once the SAME transaction finishes cleanly, re-verify exits without sending a duplicate IPC request
        currentTx = currentTx with
        {
            Phase = "Completed",
            Readiness = OemHandoffReadiness.ListenerDetectedUnverified,
            Success = true,
            ServiceStopping = true,
            Message = "原厂服务已启动并检测到端口 13688 监听"
        };
        needsOem = false;
        var reverifyDone = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 1000,
            existingToken: token,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => currentTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Stopped,
            needsOemExitHandoff: () => needsOem,
            wakeService: _ => { wakeCalls++; return true; },
            sendShutdownIpc: _ => { sendIpcCalls++; return default; },
            waitServiceStopped: (_, backupStop) => { waitStopCalls++; Assert.False(backupStop); return true; });

        Assert.True(reverifyDone.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.ListenerDetectedUnverified, reverifyDone.Readiness);
        Assert.Equal(0, wakeCalls);
        Assert.Equal(0, sendIpcCalls);
        Assert.Equal(1, waitStopCalls);
    }

    [Fact]
    public void OemServiceHandoff_RollbackIsNotCleanWhileAnyOemServiceOrBridgeRemainsRunning()
    {
        // 1. Pre-existing running OEM service when a second service fails BEFORE StartAndWaitRunning (startedOemNames empty!):
        //    MUST report RollbackVerifiedClean=false so EC write lock stays permanently read-only!
        var twoSvcOps = new FakeOemServiceControllerOps();
        twoSvcOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        twoSvcOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartAuto;
        twoSvcOps.StartTypes["UniwillService"] = OemServiceHandoff.ServiceStartDisabled;
        twoSvcOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Running;
        twoSvcOps.Statuses["UniwillService"] = System.ServiceProcess.ServiceControllerStatus.Stopped;
        twoSvcOps.FailSetStartTypeServices.Add("UniwillService");

        var twoManaged = new List<ManagedOemServiceEntry>
        {
            new("GCUBridge", 2, true),
            new("UniwillService", 2, true)
        };
        var out1 = OemServiceHandoff.HandoffToOemOnCompleteExitCore(false, twoManaged, twoSvcOps, totalBudgetMs: 4000);
        Assert.False(out1.Success);
        Assert.False(out1.RollbackVerifiedClean);
        Assert.Contains("只读保护", out1.Summary);

        // 2. Single OEM service already Running while SetStartType fails (startedOemNames empty!) -> RollbackVerifiedClean=false
        var singleRunningOps = new FakeOemServiceControllerOps();
        singleRunningOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        singleRunningOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        singleRunningOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Running;
        singleRunningOps.FailSetStartTypeServices.Add("GCUBridge");

        var singleManaged = new List<ManagedOemServiceEntry> { new("GCUBridge", 2, true) };
        var out2 = OemServiceHandoff.HandoffToOemOnCompleteExitCore(false, singleManaged, singleRunningOps, totalBudgetMs: 4000);
        Assert.False(out2.Success);
        Assert.False(out2.RollbackVerifiedClean);

        // 3. Service stops, BUT GCUService/bridge listener is still active -> RollbackVerifiedClean=false
        var bridgeStillUpOps = new FakeOemServiceControllerOps { OemProcessRunning = true };
        bridgeStillUpOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        bridgeStillUpOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        bridgeStillUpOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;
        bridgeStillUpOps.FailStartServices.Add("GCUBridge");

        var out3 = OemServiceHandoff.HandoffToOemOnCompleteExitCore(false, singleManaged, bridgeStillUpOps, totalBudgetMs: 4000);
        Assert.False(out3.Success);
        Assert.False(out3.RollbackVerifiedClean);

        // 4. Service status query returns null (unknown) for an existing OEM service -> RollbackVerifiedClean=false
        var unknownStatusOps = new FakeOemServiceControllerOps();
        unknownStatusOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        unknownStatusOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        unknownStatusOps.FailSetStartTypeServices.Add("GCUBridge"); // Statuses omits GCUBridge -> GetStatus returns null

        var out4 = OemServiceHandoff.HandoffToOemOnCompleteExitCore(false, singleManaged, unknownStatusOps, totalBudgetMs: 4000);
        Assert.False(out4.Success);
        Assert.False(out4.RollbackVerifiedClean);
    }

    [Fact]
    public void InstallTakeoverScript_OverwriteUpgradeRollbackRestoresUsableOemServiceState()
    {
        // Locate repo-root tools/Install-Takeover.ps1 by walking up from test bin output
        string? dir = AppContext.BaseDirectory;
        string? scriptPath = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "tools", "Install-Takeover.ps1");
            if (File.Exists(candidate))
            {
                scriptPath = candidate;
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }
        Assert.NotNull(scriptPath);

        // Extract and execute the REAL Resolve-OemServiceRollbackTarget & Invoke-TakeoverRollback functions from Install-Takeover.ps1
        // inside a sandboxed PowerShell child process with mocked SCM cmdlets (zero changes to host OS services).
        string psHarness = $$"""
$ErrorActionPreference = 'Stop'
$scriptFile = '{{scriptPath!.Replace("'", "''")}}'
$toks = $null; $errs = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptFile, [ref]$toks, [ref]$errs)
if ($errs.Count -gt 0) { throw "Parse errors: $($errs.Count)" }
$fnDefs = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in @('Convert-StartModeToScArg', 'Resolve-OemServiceRollbackTarget', 'Invoke-TakeoverRollback') }, $true)
foreach ($fn in $fnDefs) { Invoke-Expression $fn.Extent.Text }

# 1. Exact overwrite-upgrade counterexample: live GCUBridge is Disabled(4)/Stopped(false), snapshot has Auto(2)/true
$r1 = Resolve-OemServiceRollbackTarget -SnapshotOriginalStartMode 2 -SnapshotWasRunning $true -HasSnapshotEntry $true -CurrentStartMode 4 -CurrentWasRunning $false -IsOverwriteUpgrade $true -IsKnownOemService $true
if ($r1.StartMode -ne 2 -or -not $r1.ShouldStart) { throw "Case1 failed: $($r1 | ConvertTo-Json -Compress)" }

# 2. Stale/poisoned snapshot(4/false) on overwrite upgrade -> heals known OEM service to Auto(2)/true
$r2 = Resolve-OemServiceRollbackTarget -SnapshotOriginalStartMode 4 -SnapshotWasRunning $false -HasSnapshotEntry $true -CurrentStartMode 4 -CurrentWasRunning $false -IsOverwriteUpgrade $true -IsKnownOemService $true
if ($r2.StartMode -ne 2 -or -not $r2.ShouldStart) { throw "Case2 failed: $($r2 | ConvertTo-Json -Compress)" }

# 3. Legacy overwrite upgrade with NO snapshot yet & live Disabled(4)/Stopped -> heals known OEM service to Auto(2)/true
$r3 = Resolve-OemServiceRollbackTarget -HasSnapshotEntry $false -CurrentStartMode 4 -CurrentWasRunning $false -IsOverwriteUpgrade $true -IsKnownOemService $true
if ($r3.StartMode -ne 2 -or -not $r3.ShouldStart) { throw "Case3 failed: $($r3 | ConvertTo-Json -Compress)" }

# 4. Fresh install where user genuinely disabled OEM beforehand -> preserves Disabled(4)/false
$r4 = Resolve-OemServiceRollbackTarget -HasSnapshotEntry $false -CurrentStartMode 4 -CurrentWasRunning $false -IsOverwriteUpgrade $false -IsKnownOemService $true
if ($r4.StartMode -ne 4 -or $r4.ShouldStart) { throw "Case4 failed: $($r4 | ConvertTo-Json -Compress)" }

# 5. End-to-end sandboxed Invoke-TakeoverRollback on overwrite-upgrade failure (v1.3.2 -> v1.3.3 with GCUBridge currently Disabled/Stopped)
$ServiceName = 'MechrevoConsoleService'
$PauseOriginalGcuBridge = 1
$script:KnownOemServices = @('GCUBridge')
$script:OurServiceExistedBefore = $true
$script:OurServiceModified = $true
$script:ModifiedUwpTasks = New-Object System.Collections.Generic.List[object]
$script:ModifiedRunApproved = New-Object System.Collections.Generic.List[object]
$script:MovedStartupLinks = New-Object System.Collections.Generic.List[object]
$script:DisabledScheduledTasks = New-Object System.Collections.Generic.List[object]
$script:CurrentSnapshot = [pscustomobject]@{
    Services       = @([pscustomobject]@{ Name = 'GCUBridge'; OriginalStartMode = 2; WasRunning = $true })
    UwpTasks       = @()
    RunApproved    = @()
    StartupLinks   = @()
    ScheduledTasks = @()
}
$script:ModifiedOemServices = New-Object System.Collections.Generic.List[object]
$script:ModifiedOemServices.Add([pscustomobject]@{
    Name               = 'GCUBridge'
    SnapshotOrigStart  = 2
    SnapshotWasRunning = $true
    HasSnapshotEntry   = $true
    PrevStartMode      = 4
    PrevWasRunning     = $false
    IsKnownOemService  = $true
})

$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Stopped'; GCUBridge = 'Stopped' }
$script:StartedCalls   = New-Object System.Collections.Generic.List[string]
$script:ScConfigCalls  = New-Object System.Collections.Generic.List[string]
$script:LogMessages    = New-Object System.Collections.Generic.List[string]
$script:FailScConfigServices  = @()
$script:StaleReadbackServices = @()
$script:FailScDeleteServices  = @()

function Write-TakeoverLog { param([string]$Message, [string]$Color = 'Gray') $script:LogMessages.Add($Message) }
function Get-ServiceStartModeDword { param([string]$Name) if ($script:FakeStartModes.ContainsKey($Name)) { return [int]$script:FakeStartModes[$Name] } return -1 }
function Get-Service { param([string]$Name, $ErrorAction) if ($script:FakeStatuses.ContainsKey($Name)) { return [pscustomobject]@{ Name = $Name; Status = $script:FakeStatuses[$Name] } } return $null }
function Stop-Service { param([string]$Name, [switch]$Force, $ErrorAction) $script:FakeStatuses[$Name] = 'Stopped' }
function Start-Service {
    param([string]$Name, $ErrorAction)
    if ($script:FakeStartModes[$Name] -eq 4) { throw "Service $Name is disabled" }
    $script:FakeStatuses[$Name] = 'Running'
    $script:StartedCalls.Add($Name)
}
function Get-Process { param([string]$Name, $ErrorAction) return $null }
function sc.exe {
    if ($args.Count -ge 4 -and $args[0] -eq 'config') {
        $svc = $args[1]
        $script:ScConfigCalls.Add($svc)
        if ($script:FailScConfigServices -contains $svc) {
            $global:LASTEXITCODE = 5
            Write-Output "[SC] ChangeServiceConfig FAILED 5: Access is denied."
            return
        }
        if ($script:StaleReadbackServices -contains $svc) {
            # Simulate sc.exe returning 0 while registry Start readback remains unchanged (still Auto=2)
            $global:LASTEXITCODE = 0
            return
        }
        $modeStr = ($args | Where-Object { $_ -in @('auto', 'demand', 'disabled') } | Select-Object -First 1)
        $script:FakeStartModes[$svc] = switch ($modeStr) { 'auto' { 2 } 'demand' { 3 } 'disabled' { 4 } default { -1 } }
        $global:LASTEXITCODE = 0
    } elseif ($args.Count -ge 2 -and $args[0] -eq 'delete') {
        $svc = $args[1]
        if ($script:FailScDeleteServices -contains $svc) {
            $global:LASTEXITCODE = 5
            Write-Output "[SC] DeleteService FAILED 5: Access is denied."
            return
        }
        $script:FakeStatuses.Remove($svc)
        $script:FakeStartModes.Remove($svc)
        $global:LASTEXITCODE = 0
    }
}

$ok5 = Invoke-TakeoverRollback -FailureReason 'SimulatedUpgradeFailure'

if (-not $ok5) { throw "Case5 rollback unexpectedly returned false" }
if ($script:FakeStartModes['MechrevoConsoleService'] -ne 3) { throw "Our service not demoted to demand(3): $($script:FakeStartModes['MechrevoConsoleService'])" }
if ($script:FakeStartModes['GCUBridge'] -ne 2) { throw "GCUBridge not restored to auto(2): $($script:FakeStartModes['GCUBridge'])" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Running') { throw "GCUBridge not restarted to Running: $($script:FakeStatuses['GCUBridge'])" }
if (-not ($script:StartedCalls -contains 'GCUBridge')) { throw "Start-Service never called for GCUBridge" }
if (-not (($script:LogMessages -join "`n").Contains('已按接管前可用状态回滚完毕'))) { throw "Case5 missing clean rollback completion log" }

# 6. Counterexample: restoring GCUBridge start type ALSO fails -> GCUBridge stays Disabled/Stopped,
#    rollback MUST return false, log ROLLBACK FAILED, and NEVER log '已按接管前可用状态回滚完毕'!
$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Stopped'; GCUBridge = 'Stopped' }
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()
$script:FailScConfigServices  = @('GCUBridge')
$script:StaleReadbackServices = @()
$script:FailScDeleteServices  = @()

$ok6 = Invoke-TakeoverRollback -FailureReason 'SimulatedUpgradeAndRestoreFailure'
$logText6 = $script:LogMessages -join "`n"
if ($ok6) { throw "Case6 rollback returned true despite GCUBridge staying Disabled/Stopped!" }
if ($script:FakeStartModes['GCUBridge'] -ne 4) { throw "Case6 expected GCUBridge to stay Disabled(4)" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Stopped') { throw "Case6 expected GCUBridge to stay Stopped" }
if ($logText6.Contains('已按接管前可用状态回滚完毕')) { throw "Case6 falsely logged clean rollback completion: $logText6" }
if (-not $logText6.Contains('ROLLBACK FAILED')) { throw "Case6 missing ROLLBACK FAILED log: $logText6" }

# 7. UPG-01: Our service fails to stop (stays Running) during upgrade rollback ->
#    MUST report rollback unverified ($false), preserve OEM start config (Disabled), and MUST NOT call Start-Service on OEM (0 calls)!
$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Running'; GCUBridge = 'Stopped' }
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()
$script:FailScConfigServices  = @()
$script:StaleReadbackServices = @()
$script:FailScDeleteServices  = @()
function Stop-Service { param([string]$Name, [switch]$Force, $ErrorAction) } # simulate refusal to stop

$ok7 = Invoke-TakeoverRollback -FailureReason 'SimulatedOurServiceStopFailure'
$logText7 = $script:LogMessages -join "`n"
if ($ok7) { throw "Case7 rollback returned true despite MechrevoConsoleService remaining Running!" }
if ($script:FakeStartModes['GCUBridge'] -ne 4) { throw "Case7 MUST preserve GCUBridge start mode(4), got $($script:FakeStartModes['GCUBridge'])" }
if ($script:ScConfigCalls -contains 'GCUBridge') { throw "Case7 MUST NOT alter GCUBridge start config while our service is Running" }
if ($script:StartedCalls.Count -ne 0) { throw "Case7 MUST NOT start OEM while our service is Running (Start-Service calls=$($script:StartedCalls.Count))" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Stopped') { throw "Case7 GCUBridge must stay Stopped to avoid dual-running EC conflict" }
if ($logText7.Contains('已按接管前可用状态回滚完毕')) { throw "Case7 falsely logged clean rollback completion: $logText7" }
if (-not $logText7.Contains('ROLLBACK FAILED')) { throw "Case7 missing ROLLBACK FAILED log: $logText7" }

# 8. UPG-01 (unknown status): Existing service status query returns null during overwrite-upgrade rollback ->
#    MUST treat unknown status as NOT stopped, preserve OEM start config, report unverified ($false), and Start-Service OEM count MUST be 0!
$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ GCUBridge = 'Stopped' } # MechrevoConsoleService missing -> Get-Service returns $null (unknown)
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()

$ok8 = Invoke-TakeoverRollback -FailureReason 'SimulatedOurServiceStatusUnknown'
$logText8 = $script:LogMessages -join "`n"
if ($ok8) { throw "Case8 rollback returned true despite MechrevoConsoleService status being unknown!" }
if ($script:FakeStartModes['GCUBridge'] -ne 4) { throw "Case8 MUST preserve GCUBridge start mode(4), got $($script:FakeStartModes['GCUBridge'])" }
if ($script:ScConfigCalls -contains 'GCUBridge') { throw "Case8 MUST NOT alter GCUBridge start config while our service status is unknown" }
if ($script:StartedCalls.Count -ne 0) { throw "Case8 MUST NOT start OEM while our service status is unknown (Start-Service calls=$($script:StartedCalls.Count))" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Stopped') { throw "Case8 GCUBridge must stay Stopped" }
if ($logText8.Contains('已按接管前可用状态回滚完毕')) { throw "Case8 falsely logged clean rollback completion: $logText8" }
if (-not $logText8.Contains('ROLLBACK FAILED')) { throw "Case8 missing ROLLBACK FAILED log: $logText8" }

# 9. UPG-01 supplement (demote rejected): Our service is Stopped, but sc config to Manual fails (exit=5, readback still Auto=2) ->
#    MUST NOT restore GCUBridge to Auto, Start-Service count MUST be 0, and rollback MUST return unverified ($false)!
function Stop-Service { param([string]$Name, [switch]$Force, $ErrorAction) $script:FakeStatuses[$Name] = 'Stopped' }
$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Stopped'; GCUBridge = 'Stopped' }
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()
$script:FailScConfigServices  = @('MechrevoConsoleService')
$script:StaleReadbackServices = @()
$script:FailScDeleteServices  = @()

$ok9 = Invoke-TakeoverRollback -FailureReason 'SimulatedOurServiceDemoteDenied'
$logText9 = $script:LogMessages -join "`n"
if ($ok9) { throw "Case9 rollback returned true despite MechrevoConsoleService staying Auto!" }
if ($script:FakeStartModes['MechrevoConsoleService'] -ne 2) { throw "Case9 expected MechrevoConsoleService to stay Auto(2)" }
if ($script:FakeStartModes['GCUBridge'] -ne 4) { throw "Case9 MUST NOT restore GCUBridge to Auto while our service stays Auto, got $($script:FakeStartModes['GCUBridge'])" }
if ($script:ScConfigCalls -contains 'GCUBridge') { throw "Case9 MUST NOT invoke sc config on GCUBridge while our service demote failed" }
if ($script:StartedCalls.Count -ne 0) { throw "Case9 Start-Service count MUST be 0, got $($script:StartedCalls.Count)" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Stopped') { throw "Case9 GCUBridge must stay Stopped" }
if ($logText9.Contains('已按接管前可用状态回滚完毕')) { throw "Case9 falsely logged clean rollback completion: $logText9" }
if (-not $logText9.Contains('ROLLBACK FAILED')) { throw "Case9 missing ROLLBACK FAILED log: $logText9" }

# 10. UPG-01 supplement (silent stale readback): Our service is Stopped, sc config returns 0 but readback is STILL Auto(2) ->
#     MUST NOT restore GCUBridge to Auto, Start-Service count MUST be 0, and rollback MUST return unverified ($false)!
$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Stopped'; GCUBridge = 'Stopped' }
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()
$script:FailScConfigServices  = @()
$script:StaleReadbackServices = @('MechrevoConsoleService')
$script:FailScDeleteServices  = @()

$ok10 = Invoke-TakeoverRollback -FailureReason 'SimulatedOurServiceReadbackStillAuto'
$logText10 = $script:LogMessages -join "`n"
if ($ok10) { throw "Case10 rollback returned true despite MechrevoConsoleService readback staying Auto!" }
if ($script:FakeStartModes['GCUBridge'] -ne 4) { throw "Case10 MUST NOT restore GCUBridge to Auto when our service readback is still Auto, got $($script:FakeStartModes['GCUBridge'])" }
if ($script:ScConfigCalls -contains 'GCUBridge') { throw "Case10 MUST NOT invoke sc config on GCUBridge when our service readback is still Auto" }
if ($script:StartedCalls.Count -ne 0) { throw "Case10 Start-Service count MUST be 0, got $($script:StartedCalls.Count)" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Stopped') { throw "Case10 GCUBridge must stay Stopped" }
if ($logText10.Contains('已按接管前可用状态回滚完毕')) { throw "Case10 falsely logged clean rollback completion: $logText10" }
if (-not $logText10.Contains('ROLLBACK FAILED')) { throw "Case10 missing ROLLBACK FAILED log: $logText10" }

# 11. Fresh install rollback: confirmed removal allows OEM restore to Auto/Running; failed removal blocks OEM restore!
$script:OurServiceExistedBefore = $false
$script:OurServiceModified = $true
$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Stopped'; GCUBridge = 'Stopped' }
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()
$script:FailScConfigServices  = @()
$script:StaleReadbackServices = @()
$script:FailScDeleteServices  = @()

$ok11a = Invoke-TakeoverRollback -FailureReason 'SimulatedFreshInstallCleanRemove'
if (-not $ok11a) { throw "Case11a rollback unexpectedly returned false after confirmed removal of newly created service" }
if ($script:FakeStartModes['GCUBridge'] -ne 2) { throw "Case11a GCUBridge not restored to Auto(2): $($script:FakeStartModes['GCUBridge'])" }
if ($script:FakeStatuses['GCUBridge'] -ne 'Running') { throw "Case11a GCUBridge not restarted to Running" }

$script:FakeStartModes = @{ MechrevoConsoleService = 2; GCUBridge = 4 }
$script:FakeStatuses   = @{ MechrevoConsoleService = 'Stopped'; GCUBridge = 'Stopped' }
$script:StartedCalls.Clear()
$script:ScConfigCalls.Clear()
$script:LogMessages.Clear()
$script:FailScDeleteServices  = @('MechrevoConsoleService')

$ok11b = Invoke-TakeoverRollback -FailureReason 'SimulatedFreshInstallRemoveFailed'
if ($ok11b) { throw "Case11b rollback returned true despite failing to remove newly created Auto service!" }
if ($script:FakeStartModes['GCUBridge'] -ne 4) { throw "Case11b MUST preserve GCUBridge Disabled(4) when removal fails, got $($script:FakeStartModes['GCUBridge'])" }
if ($script:ScConfigCalls -contains 'GCUBridge') { throw "Case11b MUST NOT alter GCUBridge start config when removal fails" }
if ($script:StartedCalls.Count -ne 0) { throw "Case11b Start-Service count MUST be 0" }
Write-Output 'ROLLBACK_OK'
""";

        string tempHarness = Path.Combine(Path.GetTempPath(), $"mc-rollback-test-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(tempHarness, psHarness, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{tempHarness}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(proc);
            string stdout = proc!.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(15000), "PowerShell rollback harness timed out");
            Assert.True(proc.ExitCode == 0, $"PowerShell harness failed (exit {proc.ExitCode}): {stderr} | {stdout}");
            Assert.Contains("ROLLBACK_OK", stdout);
        }
        finally
        {
            try { File.Delete(tempHarness); } catch { }
        }
    }

    [Fact]
    public void MuxDecision_SeparatesInternalPanelOutputPendingTargetAndVerifiedWriteCapability()
    {
        var dgpuInternalTopo = new DisplayGpuTopologyInfo(
            MuxDisplayMode.DiscreteOnly,
            "独立显卡直连内屏",
            "AMD Radeon(TM) 610M",
            "NVIDIA GeForce RTX 5060 Laptop GPU",
            new List<string>());
        var hybridInternalTopo = new DisplayGpuTopologyInfo(
            MuxDisplayMode.HybridDynamic,
            "核显驱动内屏 · 混合输出",
            "Intel(R) UHD Graphics",
            "NVIDIA GeForce RTX 4060 Laptop GPU",
            new List<string>());
        var unknownInternalTopo = new DisplayGpuTopologyInfo(
            MuxDisplayMode.Unknown,
            "",
            "Intel(R) UHD Graphics",
            "NVIDIA GeForce RTX 4060 Laptop GPU",
            new List<string>());

        // 1. Verified elevated Intel machine: internal panel is STILL HybridDynamic, while UEFI NVRAM already holds 0x02 (DiscreteOnly pending reboot)
        //    UEFI MUST NOT overwrite actual internal panel output!
        var verifiedUefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = GeneralDevicesEngine.MuxCodeDiscreteOnly } };
        var verifiedGen = new GeneralDevicesEngine(new FakeEcTransport(), verifiedUefi);
        var verifiedRead = verifiedGen.ReadMuxState(
            isAmdPlatform: false,
            isElevatedContext: true,
            topologyOverride: hybridInternalTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxDisplayMode.HybridDynamic, verifiedRead.Mode); // actual internal panel preserved!
        Assert.Equal(MuxDisplayMode.DiscreteOnly, verifiedRead.PendingRebootMode); // pending target separated!
        Assert.Equal(MuxSwitchCapability.Available, verifiedRead.SwitchCapability);
        Assert.Equal(HardwareItemStatus.Available, verifiedRead.Status);

        // 2. Unverified AMD (JiaoLong): UEFI IS readable with 0x00 (Hybrid), internal panel is DiscreteOnly ->
        //    UEFI MUST NOT overwrite internal panel output AND readable MUST NOT be judged switchable!
        var readableAmdUefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = GeneralDevicesEngine.MuxCodeAmdHybrid } };
        var unverifiedGen = new GeneralDevicesEngine(new FakeEcTransport(), readableAmdUefi);
        var unverifiedRead = unverifiedGen.ReadMuxState(
            isAmdPlatform: true,
            isElevatedContext: true,
            topologyOverride: dgpuInternalTopo,
            isMuxWriteChannelVerified: false);
        Assert.Equal(MuxDisplayMode.DiscreteOnly, unverifiedRead.Mode); // NOT overwritten by UEFI 0x00!
        Assert.Null(unverifiedRead.PendingRebootMode);
        Assert.Equal(MuxSwitchCapability.ChannelNotIntegrated, unverifiedRead.SwitchCapability); // readable != switchable!
        Assert.Equal(HardwareItemStatus.ViewOnly, unverifiedRead.Status);

        // Attempting software MUX write on unverified channel MUST fail without mutating UEFI
        var unverifiedWrite = unverifiedGen.SetMuxModeDetailed(
            MuxDisplayMode.DiscreteOnly,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: false);
        Assert.False(unverifiedWrite.Success);
        Assert.Equal(MuxFailureKind.FirmwareUnsupported, unverifiedWrite.FailureKind);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdHybrid, readableAmdUefi.Data.OemDisplayMode);

        // 3. Verified model WITHOUT elevation: UEFI readable MUST report NeedsPrivilege (NOT Available)
        var nonElevRead = verifiedGen.ReadMuxState(
            isAmdPlatform: false,
            isElevatedContext: false,
            topologyOverride: hybridInternalTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxDisplayMode.HybridDynamic, nonElevRead.Mode);
        Assert.Equal(MuxSwitchCapability.NeedsPrivilege, nonElevRead.SwitchCapability);
        Assert.Equal(HardwareItemStatus.UnavailableRetryable, nonElevRead.Status);

        // 4. Unknown internal panel output (e.g. lid closed / virtual adapter) + readable UEFI -> Mode MUST stay Unknown!
        var unknownOutRead = verifiedGen.ReadMuxState(
            isAmdPlatform: false,
            isElevatedContext: true,
            topologyOverride: unknownInternalTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxDisplayMode.Unknown, unknownOutRead.Mode);
        Assert.Equal(MuxDisplayMode.DiscreteOnly, unknownOutRead.PendingRebootMode);
        Assert.Equal(MuxSwitchCapability.Available, unknownOutRead.SwitchCapability);
    }

    private sealed class SelectiveRejectFanEcTransport : IEcTransport
    {
        public Dictionary<ushort, byte> Memory { get; } = new();
        public HashSet<ushort> RejectWriteReturnFalse { get; } = new();
        public HashSet<ushort> SilentDropWriteAddresses { get; } = new();
        public bool StripEc1989Bit7 { get; set; }
        public bool IsAvailable => true;

        public bool TryReadByte(ushort address, out byte value)
        {
            value = Memory.TryGetValue(address, out byte b) ? b : (byte)0;
            return true;
        }

        public bool TryWriteByte(ushort address, byte value)
        {
            if (RejectWriteReturnFalse.Contains(address))
                return false;
            if (SilentDropWriteAddresses.Contains(address))
                return true;
            if (StripEc1989Bit7 && address == EcRegisterMap.ApOemByte5)
            {
                Memory[address] = (byte)(value & 0x7F);
                return true;
            }
            Memory[address] = value;
            return true;
        }
    }

    [Fact]
    public void FanCurveVerification_ChecksEc1873OnSameModeEditAndRejectsEc1989OrAnyCurvePointFailure()
    {
        var ec = new SelectiveRejectFanEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81;
        ec.Memory[EcRegisterMap.AcRecoveryEc] = 0x08;
        ec.Memory[EcRegisterMap.ApBiosControl] = 64;
        ec.Memory[EcRegisterMap.FanModeControl] = 0x00;
        var uefi = new FakeUefiTransport();
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-fan-strict-{Guid.NewGuid():N}.json");

        try
        {
            using var orch = new HardwareOrchestrator(
                ec,
                uefi,
                tmpState,
                enforceCompatibilityGate: false,
                livePowerSourceProvider: () => LivePowerSourceState.AcOnline);

            // Seed a verified Custom mode baseline (Balanced base 0x00, EC[1830] bit 7 = 1, IndependentControl = false)
            var baseCustom = orch.GetFullState().Performance with
            {
                Mode = OperatingMode.Custom,
                CpuPl1Watts = 75,
                GpuCoreClockOffsetMhz = 0,
                GpuMemClockOffsetMhz = 0,
                FanCurve = PerformanceEngine.CreateDefaultCurve(OperatingMode.Custom)
            };
            var (seedOk, _, seededState) = orch.UpdatePerformanceDetailed(baseCustom);
            Assert.True(seedOk);
            byte prevCpuIdx3 = ec.Memory[(ushort)(EcRegisterMap.RamFanCpuDutyBase + 3)];
            byte prevGpuIdx8 = ec.Memory[(ushort)(EcRegisterMap.RamFanGpuDutyBase + 8)];

            // 1. Same-mode curve edit MUST verify EC[1873] base bits (catch drifted/locked Office 0xA0)!
            ec.Memory[EcRegisterMap.FanModeControl] = 0xA0;
            ec.SilentDropWriteAddresses.Add(EcRegisterMap.FanModeControl);
            var editedPts1 = seededState.Performance.FanCurve.CpuPoints.ToList();
            editedPts1[3] = editedPts1[3] with { DutyPercent = 60 };
            var (ok1873, msg1873, st1873) = orch.UpdatePerformanceDetailed(seededState.Performance with
            {
                FanCurve = seededState.Performance.FanCurve with { CpuPoints = editedPts1 }
            });
            Assert.False(ok1873);
            Assert.Contains("EC[1873]", msg1873);
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, st1873.Performance.ReadStatus); // rollback also sees locked EC[1873] -> unconfirmed!

            // Restore EC[1873] writable and re-establish confirmed baseline
            ec.SilentDropWriteAddresses.Remove(EcRegisterMap.FanModeControl);
            var (reseedOk, _, reseeded) = orch.UpdatePerformanceDetailed(baseCustom);
            Assert.True(reseedOk);

            // 2a. EC explicitly refuses EC[1989] (IndependentControl) via TryWriteByte == false -> must fail & roll back!
            ec.RejectWriteReturnFalse.Add(EcRegisterMap.ApOemByte5);
            var (okIndFalse, msgIndFalse, stIndFalse) = orch.UpdatePerformanceDetailed(reseeded.Performance with
            {
                FanCurve = reseeded.Performance.FanCurve with { IndependentControl = true }
            });
            Assert.False(okIndFalse);
            Assert.Contains("EC[1989]", msgIndFalse);
            Assert.False(stIndFalse.Performance.FanCurve.IndependentControl);
            ec.RejectWriteReturnFalse.Remove(EcRegisterMap.ApOemByte5);
            var (reseed2Ok, _, reseeded2) = orch.UpdatePerformanceDetailed(baseCustom);
            Assert.True(reseed2Ok);

            // 2b. EC silently strips EC[1989] bit 7 (TryWriteByte returns true, read-back bit 7 == 0) -> must fail & roll back cleanly!
            ec.StripEc1989Bit7 = true;
            var (okIndStrip, msgIndStrip, stIndStrip) = orch.UpdatePerformanceDetailed(reseeded2.Performance with
            {
                FanCurve = reseeded2.Performance.FanCurve with { IndependentControl = true }
            });
            Assert.False(okIndStrip);
            Assert.Contains("EC[1989]", msgIndStrip);
            Assert.False(stIndStrip.Performance.FanCurve.IndependentControl);
            Assert.Equal(HardwareItemStatus.Available, stIndStrip.Performance.ReadStatus); // rollback back to IndependentControl=false succeeded!
            ec.StripEc1989Bit7 = false;

            // 3a. EC explicitly rejects a NON-sample CPU curve point (index 3 Duty) via TryWriteByte == false -> must fail & roll back!
            ushort cpuDuty3 = (ushort)(EcRegisterMap.RamFanCpuDutyBase + 3);
            ec.RejectWriteReturnFalse.Add(cpuDuty3);
            var editedPts2 = stIndStrip.Performance.FanCurve.CpuPoints.ToList();
            editedPts2[3] = editedPts2[3] with { DutyPercent = 62 };
            var (okCpuPt, msgCpuPt, _) = orch.UpdatePerformanceDetailed(stIndStrip.Performance with
            {
                FanCurve = stIndStrip.Performance.FanCurve with { CpuPoints = editedPts2 }
            });
            Assert.False(okCpuPt);
            Assert.Contains("CPU", msgCpuPt);
            Assert.Equal(prevCpuIdx3, ec.Memory[cpuDuty3]);
            ec.RejectWriteReturnFalse.Remove(cpuDuty3);

            var (reseed3Ok, _, reseeded3) = orch.UpdatePerformanceDetailed(baseCustom);
            Assert.True(reseed3Ok);

            // 3b. EC silently drops a NON-sample GPU curve point (index 8 Duty) -> full 16-point readback MUST fail & roll back!
            ushort gpuDuty8 = (ushort)(EcRegisterMap.RamFanGpuDutyBase + 8);
            ec.SilentDropWriteAddresses.Add(gpuDuty8);
            var editedPts3 = reseeded3.Performance.FanCurve.CpuPoints.ToList();
            editedPts3[8] = editedPts3[8] with { DutyPercent = 90 };
            var (okGpuPt, msgGpuPt, stGpuPt) = orch.UpdatePerformanceDetailed(reseeded3.Performance with
            {
                FanCurve = reseeded3.Performance.FanCurve with { CpuPoints = editedPts3, GpuPoints = editedPts3 }
            });
            Assert.False(okGpuPt);
            Assert.Contains("GPU", msgGpuPt);
            Assert.Equal(prevGpuIdx8, ec.Memory[gpuDuty8]);
            Assert.Equal(HardwareItemStatus.Available, stGpuPt.Performance.ReadStatus); // rollback to prevGpuIdx8 passed full verification!
            ec.SilentDropWriteAddresses.Remove(gpuDuty8);

            // 3c. EC silently drops an UpTemp register (index 4) -> full 16-point readback MUST fail!
            ushort cpuUp4 = (ushort)(EcRegisterMap.RamFanCpuUpTBase + 4);
            ec.Memory[cpuUp4] = 99; // corrupt value that won't be overwritten
            ec.SilentDropWriteAddresses.Add(cpuUp4);
            var editedPts4 = stGpuPt.Performance.FanCurve.CpuPoints.ToList();
            editedPts4[4] = editedPts4[4] with { DutyPercent = 58 };
            var (okUpT, msgUpT, _) = orch.UpdatePerformanceDetailed(stGpuPt.Performance with
            {
                FanCurve = stGpuPt.Performance.FanCurve with { CpuPoints = editedPts4 }
            });
            Assert.False(okUpT);
            Assert.Contains("UpT", msgUpT);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void OemServiceHandoff_RollsBackOurServiceStartTypeWhenReadbackFailsAfterWrite()
    {
        var managed = new List<ManagedOemServiceEntry> { new("GCUBridge", 2, true) };

        // 1. Auto -> Manual write SUCCEEDS, first read-back FAILS transiently, rollback write+read-back SUCCEEDS ->
        //    MechrevoConsoleService MUST be restored to Auto (not left at Manual!), RollbackVerifiedClean=true.
        var transientReadFailOps = new FakeOemServiceControllerOps
        {
            ShouldFailReadStartType = (svc, callIdx) =>
                string.Equals(svc, OemTakeoverManager.HardwareServiceName, StringComparison.OrdinalIgnoreCase) && callIdx == 2
        };
        transientReadFailOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        transientReadFailOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        transientReadFailOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;

        var transientOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: false,
            managed,
            transientReadFailOps,
            totalBudgetMs: 4000);
        Assert.False(transientOutcome.Success);
        Assert.True(transientOutcome.RollbackVerifiedClean);
        Assert.Equal(OemServiceHandoff.ServiceStartAuto, transientReadFailOps.StartTypes[OemTakeoverManager.HardwareServiceName]);

        // 2. Auto -> Manual write SUCCEEDS, read-back FAILS permanently ->
        //    MUST NEVER return RollbackVerifiedClean=true when restoration cannot be read back!
        var persistentReadFailOps = new FakeOemServiceControllerOps
        {
            ShouldFailReadStartType = (svc, callIdx) =>
                string.Equals(svc, OemTakeoverManager.HardwareServiceName, StringComparison.OrdinalIgnoreCase) && callIdx >= 2
        };
        persistentReadFailOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        persistentReadFailOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        persistentReadFailOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;

        var persistentOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: false,
            managed,
            persistentReadFailOps,
            totalBudgetMs: 4000);
        Assert.False(persistentOutcome.Success);
        Assert.False(persistentOutcome.RollbackVerifiedClean);

        // 3. Auto -> Manual write SUCCEEDS, read-back FAILS, and rollback SetStartType ALSO fails so config remains Manual ->
        //    MUST return RollbackVerifiedClean=false!
        var rollbackWriteFailOps = new FakeOemServiceControllerOps
        {
            ShouldFailReadStartType = (svc, callIdx) =>
                string.Equals(svc, OemTakeoverManager.HardwareServiceName, StringComparison.OrdinalIgnoreCase) && callIdx == 2,
            ShouldFailSetStartType = (svc, _, callIdx) =>
                string.Equals(svc, OemTakeoverManager.HardwareServiceName, StringComparison.OrdinalIgnoreCase) && callIdx >= 2
        };
        rollbackWriteFailOps.StartTypes[OemTakeoverManager.HardwareServiceName] = OemServiceHandoff.ServiceStartAuto;
        rollbackWriteFailOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartDisabled;
        rollbackWriteFailOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Stopped;

        var stuckManualOutcome = OemServiceHandoff.HandoffToOemOnCompleteExitCore(
            autoStartEnabled: false,
            managed,
            rollbackWriteFailOps,
            totalBudgetMs: 4000);
        Assert.False(stuckManualOutcome.Success);
        Assert.False(stuckManualOutcome.RollbackVerifiedClean);
        Assert.Equal(OemServiceHandoff.ServiceStartDemand, rollbackWriteFailOps.StartTypes[OemTakeoverManager.HardwareServiceName]);
    }

    [Fact]
    public void CompleteExit_BlocksExitWhenServiceFailsToStopOrOemHasNoListener()
    {
        const string token = "tok-strict-exit-001";

        // 1. Direct IPC response claims Success=true & ListenerDetectedUnverified, BUT waiting for our service to stop returns false ->
        //    MUST NOT exit silently!
        var okRespPayload = System.Text.Json.JsonSerializer.Serialize(new CompleteExitHandoffResponse(
            Success: true,
            Readiness: OemHandoffReadiness.ListenerDetectedUnverified,
            ServiceStopping: true,
            RollbackVerifiedClean: true,
            ReadOnlyLocked: true,
            Message: "已检测到监听",
            OperationToken: token));
        var hangStopRes = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => true,
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(true, new IpcResponse { Success = true, PayloadJson = okRespPayload }),
            waitServiceStopped: (_, _) => false);
        Assert.False(hangStopRes.ShouldExitApp);
        Assert.False(hangStopRes.ServiceStopped);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, hangStopRes.Readiness);

        // 2. Direct IPC response claims Success=true, BUT Readiness is ServiceRunningNoListener (no bridge listener detected) ->
        //    MUST NOT allow silent exit!
        var noListenerPayload = System.Text.Json.JsonSerializer.Serialize(new CompleteExitHandoffResponse(
            Success: true,
            Readiness: OemHandoffReadiness.ServiceRunningNoListener,
            ServiceStopping: true,
            RollbackVerifiedClean: true,
            ReadOnlyLocked: true,
            Message: "仅 Running 无监听",
            OperationToken: token));
        var noListenerRes = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => true,
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(true, new IpcResponse { Success = true, PayloadJson = noListenerPayload }),
            waitServiceStopped: (_, _) => true);
        Assert.False(noListenerRes.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.ServiceRunningNoListener, noListenerRes.Readiness);

        // 3. Re-verify with existingToken when tx completed cleanly, BUT our service STILL fails to stop ->
        //    MUST NOT exit silently and MUST NOT wake/resend IPC!
        int wakes = 0, sends = 0;
        var completedTx = new HandoffTransactionRecord(
            token, DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow,
            Phase: "Completed", OemHandoffReadiness.ListenerDetectedUnverified,
            Success: true, ServiceStopping: true, RollbackVerifiedClean: true, ReadOnlyLocked: true,
            Message: "已检测到监听");
        var reverifyStillRunning = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: token,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => completedTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.StopPending,
            needsOemExitHandoff: () => false,
            wakeService: _ => { wakes++; return true; },
            sendShutdownIpc: _ => { sends++; return default; },
            waitServiceStopped: (_, _) => false);
        Assert.False(reverifyStillRunning.ShouldExitApp);
        Assert.False(reverifyStillRunning.ServiceStopped);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, reverifyStillRunning.Readiness);
        Assert.Equal(0, wakes);
        Assert.Equal(0, sends);

        // 4. ReconcileTimedOutCompleteExit: tx is InProgress (or missing), our service Stopped, OEM Running (needsOemExitHandoff=false) WITHOUT confirmed listener ->
        //    MUST NOT allow silent exit with ServiceRunningNoListener!
        var noTxRunningOem = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Stopped,
            needsOemExitHandoff: () => false);
        Assert.False(noTxRunningOem.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, noTxRunningOem.Readiness);

        // 5. ReconcileTimedOutCompleteExit: tx Completed with ServiceRunningNoListener -> MUST NOT exit!
        var txNoListener = completedTx with { Readiness = OemHandoffReadiness.ServiceRunningNoListener };
        var reconcileNoListener = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => txNoListener,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Stopped,
            needsOemExitHandoff: () => false);
        Assert.False(reconcileNoListener.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.ServiceRunningNoListener, reconcileNoListener.Readiness);

        // 6. ReconcileTimedOutCompleteExit: tx Completed with ListenerDetectedUnverified, BUT our service is still Running -> MUST NOT exit!
        var reconcileOurRunning = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => completedTx,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => false);
        Assert.False(reconcileOurRunning.ShouldExitApp);
        Assert.False(reconcileOurRunning.ServiceStopped);

        // 6b. EXIT-02: ReconcileTimedOutCompleteExit when matching token completed cleanly, BUT SCM status query returns null ->
        //     query failure is NOT Stopped! Both ServiceStopped and ShouldExitApp MUST be false while keeping the same token!
        var reconcileOurNull = OemTakeoverManager.ReconcileTimedOutCompleteExit(
            token,
            forceExit: false,
            readTransaction: () => completedTx,
            getOurServiceStatus: () => null,
            needsOemExitHandoff: () => false);
        Assert.False(reconcileOurNull.ShouldExitApp);
        Assert.False(reconcileOurNull.ServiceStopped);
        Assert.Equal(OemHandoffReadiness.TimedOutUncertain, reconcileOurNull.Readiness);
        Assert.Equal(token, reconcileOurNull.OperationToken);

        // 6c. EXIT-02 via ExecuteCompleteExitCore read-only re-verify with same token while SCM status is null & stop wait fails ->
        //     0 wakes, 0 IPC resends, both ShouldExitApp and ServiceStopped remain false!
        int exit02Wakes = 0, exit02Sends = 0;
        var reverifyOurNull = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: token,
            autoStartEnabled: true,
            isServiceInstalled: () => true,
            readTransaction: () => completedTx,
            getOurServiceStatus: () => null,
            needsOemExitHandoff: () => false,
            wakeService: _ => { exit02Wakes++; return true; },
            sendShutdownIpc: _ => { exit02Sends++; return default; },
            waitServiceStopped: (_, _) => false);
        Assert.False(reverifyOurNull.ShouldExitApp);
        Assert.False(reverifyOurNull.ServiceStopped);
        Assert.Equal(token, reverifyOurNull.OperationToken);
        Assert.Equal(0, exit02Wakes);
        Assert.Equal(0, exit02Sends);

        // 7. Case 3 (Pipe unreachable, !needsOemExitHandoff), BUT waitServiceStopped fails -> MUST NOT exit!
        var pipeDownHangStop = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: false,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => false,
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(false, null),
            waitServiceStopped: (_, _) => false);
        Assert.False(pipeDownHangStop.ShouldExitApp);
        Assert.False(pipeDownHangStop.ServiceStopped);
        Assert.Equal(OemHandoffReadiness.Failed, pipeDownHangStop.Readiness);

        // 8. EXIT-01: Pipe unreachable, GCUBridge is Running WITHOUT bridge listener (port 13688), our service CAN stop ->
        //    MUST probe listener read-only and NEVER return NotRequired or allow normal exit!
        var managedGcu = new List<ManagedOemServiceEntry> { new("GCUBridge", 2, true) };
        var runningNoListenerOps = new FakeOemServiceControllerOps { ListenerOwnerMatched = false, OemProcessRunning = false };
        runningNoListenerOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartAuto;
        runningNoListenerOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Running;

        Assert.True(OemServiceHandoff.NeedsOemExitHandoffCore(managedGcu, runningNoListenerOps));
        Assert.Equal(OemHandoffReadiness.ServiceRunningNoListener, OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(managedGcu, runningNoListenerOps));

        int stopCalledOnNoListener = 0;
        var pipeDownNoListener = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: false,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => OemServiceHandoff.NeedsOemExitHandoffCore(managedGcu, runningNoListenerOps),
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(false, null),
            waitServiceStopped: (_, _) => { stopCalledOnNoListener++; return true; },
            probeOemReadOnlyReadiness: () => OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(managedGcu, runningNoListenerOps));
        Assert.False(pipeDownNoListener.ShouldExitApp);
        Assert.NotEqual(OemHandoffReadiness.NotRequired, pipeDownNoListener.Readiness);
        Assert.Equal(OemHandoffReadiness.ServiceRunningNoListener, pipeDownNoListener.Readiness);
        Assert.Equal(0, stopCalledOnNoListener);

        // 8b. EXIT-01 (unconfirmed OEM status): Pipe unreachable, GCUBridge status query returns null ->
        //     MUST NOT return NotRequired or allow normal exit!
        var unknownOemOps = new FakeOemServiceControllerOps();
        unknownOemOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartAuto; // Statuses omits GCUBridge -> GetStatus returns null
        Assert.True(OemServiceHandoff.NeedsOemExitHandoffCore(managedGcu, unknownOemOps));
        Assert.Equal(OemHandoffReadiness.Failed, OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(managedGcu, unknownOemOps));

        var pipeDownUnknownOem = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: false,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => OemServiceHandoff.NeedsOemExitHandoffCore(managedGcu, unknownOemOps),
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(false, null),
            waitServiceStopped: (_, _) => true,
            probeOemReadOnlyReadiness: () => OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(managedGcu, unknownOemOps));
        Assert.False(pipeDownUnknownOem.ShouldExitApp);
        Assert.NotEqual(OemHandoffReadiness.NotRequired, pipeDownUnknownOem.Readiness);
        Assert.Equal(OemHandoffReadiness.Failed, pipeDownUnknownOem.Readiness);

        // 8c. EXIT-01 (no OEM handoff required): Device with no managed OEM services still exits normally when pipe is unreachable!
        var emptyOem = new List<ManagedOemServiceEntry>();
        Assert.False(OemServiceHandoff.NeedsOemExitHandoffCore(emptyOem, runningNoListenerOps));
        Assert.Equal(OemHandoffReadiness.NotRequired, OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(emptyOem, runningNoListenerOps));

        var pipeDownNoOemDevice = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: false,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => OemServiceHandoff.NeedsOemExitHandoffCore(emptyOem, runningNoListenerOps),
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(false, null),
            waitServiceStopped: (_, _) => true,
            probeOemReadOnlyReadiness: () => OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(emptyOem, runningNoListenerOps));
        Assert.True(pipeDownNoOemDevice.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.NotRequired, pipeDownNoOemDevice.Readiness);
        Assert.True(pipeDownNoOemDevice.ServiceStopped);

        // 8d. EXIT-01 (listener verified read-only): Pipe unreachable, GCUBridge Running + port 13688 listener verified ->
        //     exits cleanly with ListenerDetectedUnverified (not NotRequired)!
        var runningWithListenerOps = new FakeOemServiceControllerOps { ListenerOwnerMatched = true, OemProcessRunning = true };
        runningWithListenerOps.StartTypes["GCUBridge"] = OemServiceHandoff.ServiceStartAuto;
        runningWithListenerOps.Statuses["GCUBridge"] = System.ServiceProcess.ServiceControllerStatus.Running;
        Assert.False(OemServiceHandoff.NeedsOemExitHandoffCore(managedGcu, runningWithListenerOps));
        Assert.Equal(OemHandoffReadiness.ListenerDetectedUnverified, OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(managedGcu, runningWithListenerOps));

        var pipeDownListenerOk = OemTakeoverManager.ExecuteCompleteExitCore(
            forceExit: false,
            waitMs: 500,
            existingToken: null,
            autoStartEnabled: false,
            isServiceInstalled: () => true,
            readTransaction: () => null,
            getOurServiceStatus: () => System.ServiceProcess.ServiceControllerStatus.Running,
            needsOemExitHandoff: () => OemServiceHandoff.NeedsOemExitHandoffCore(managedGcu, runningWithListenerOps),
            wakeService: _ => true,
            sendShutdownIpc: _ => new IpcCallResult(false, null),
            waitServiceStopped: (_, _) => true,
            probeOemReadOnlyReadiness: () => OemServiceHandoff.ProbeReadOnlyOemExitReadinessCore(managedGcu, runningWithListenerOps));
        Assert.True(pipeDownListenerOk.ShouldExitApp);
        Assert.Equal(OemHandoffReadiness.ListenerDetectedUnverified, pipeDownListenerOk.Readiness);
        Assert.True(pipeDownListenerOk.ServiceStopped);
    }

    [Fact]
    public void InstallerScript_BlocksTrayAndConsoleAutoLaunchWhenTakeoverFails()
    {
        string? dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "installer", "MechrevoConsole.iss")) &&
                File.Exists(Path.Combine(dir, "tools", "Install-Takeover.ps1")))
            {
                repoRoot = dir;
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }
        Assert.NotNull(repoRoot);

        string iss = File.ReadAllText(Path.Combine(repoRoot!, "installer", "MechrevoConsole.iss"));
        string ps1 = File.ReadAllText(Path.Combine(repoRoot!, "tools", "Install-Takeover.ps1"));

        // Preserve launch guards: Tray, interactive Console finish checkbox, and silent auto-update Console launch all blocked on failure
        Assert.Contains("Check: ShouldLaunchTrayAfterInstall", iss);
        Assert.Contains("Check: ShouldOfferLaunchConsoleAfterInstall", iss);
        Assert.Contains("Check: ShouldAutoLaunchConsoleAfterInstall", iss);
        Assert.Contains("Result := (not GTakeoverFailed) and (GWasTrayRunning or ShouldRunTakeoverScript());", iss);
        Assert.Contains("Result := not GTakeoverFailed;", iss);
        Assert.Contains("Result := (not GTakeoverFailed) and IsAutoUpdateMode();", iss);

        // UPG-02: generic PowerShell exit code 1 MUST NEVER be treated as verified rollback!
        Assert.DoesNotContain("Rc = 1", iss);
        Assert.Contains("DeleteFile(RollbackReceipt);", iss);
        Assert.Contains("RollbackVerified := ExecOk and (Rc = 42) and IsTakeoverRollbackVerifiedReceipt(RollbackReceipt);", iss);
        Assert.Contains("Result := Trim(String(RawText)) = 'ROLLBACK_VERIFIED';", iss);
        Assert.Contains("原厂服务恢复未确认", iss);

        // Verify matching protocol in Install-Takeover.ps1 (dedicated exit codes 42/43 + receipt file cleared before run)
        Assert.Contains("$script:ExitCodeRollbackVerified   = 42", ps1);
        Assert.Contains("$script:ExitCodeRollbackUnverified = 43", ps1);
        Assert.Contains("takeover-rollback-status.txt", ps1);
        Assert.Contains("ROLLBACK_VERIFIED", ps1);
        Assert.Contains("ROLLBACK_UNVERIFIED", ps1);
    }

    private sealed class RawBufferUefiTransport : IUefiTransport
    {
        public byte[] Buffer { get; set; }
        public string ActiveVariableName { get; set; } = NativeUefiTransport.OemMagicVarName;
        public bool CorruptReadback { get; set; }
        public bool IsAvailable => Buffer.Length >= NativeUefiTransport.MinimumPayloadSize;

        public RawBufferUefiTransport(byte[] initialBuffer) => Buffer = (byte[])initialBuffer.Clone();

        public bool TryReadRawBytes(out byte[] rawBytes, out int rawSize)
        {
            rawBytes = (byte[])Buffer.Clone();
            rawSize = Buffer.Length;
            return rawSize > 0;
        }

        public UefiReadResult TryReadRawBytesDetailed(out byte[] rawBytes)
        {
            rawBytes = (byte[])Buffer.Clone();
            return new UefiReadResult(true, Buffer.Length, 0, UefiFailureKind.None, Buffer.Length, ActiveVariableName);
        }

        public bool TryReadStruct(out UniwillNvramStruct data, out int rawSize)
        {
            rawSize = Buffer.Length;
            return NativeUefiTransport.TryDecodeStruct(Buffer, out data);
        }

        public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
        {
            if (expectedSize != Buffer.Length) return false;
            var copy = (byte[])Buffer.Clone();
            if (!NativeUefiTransport.TryPatchStructBuffer(data, copy)) return false;
            Buffer = copy;
            return true;
        }

        public bool TryWriteByteField(int offset, byte value, int expectedSize, out byte readBackValue)
        {
            readBackValue = 0xFF;
            if (expectedSize != Buffer.Length || offset < 0 || offset >= Buffer.Length) return false;
            if (!CorruptReadback) Buffer[offset] = value;
            readBackValue = Buffer[offset];
            return readBackValue == value;
        }
    }

    [Fact]
    public void JiaolongAmdMux_VerifiesOemMagicVariableOffset98SurgicalWriteAndReadback()
    {
        // Build exact 188B Jiaolong OEM 5.56 OemMagicVariable snapshot (ProjectID=26, APVersionCheck=25, OemDisplayMode@98=0x01)
        byte[] initial = new byte[NativeUefiTransport.FullStructSize];
        for (int i = 0; i < initial.Length; i++) initial[i] = (byte)((i * 11 + 3) & 0xFF);
        int projectOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID));
        int apVerOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.APVersionCheck));
        int muxOffset = NativeUefiTransport.OemDisplayModeOffset;
        initial[projectOffset] = 26;
        initial[apVerOffset] = 25;
        initial[muxOffset - 1] = 0x01; // ApUseFlag @ 97
        initial[muxOffset] = GeneralDevicesEngine.MuxCodeAmdDiscrete; // 0x01 @ 98
        initial[muxOffset + 1] = 0xCC; // Pad @ 99

        Assert.True(NativeUefiTransport.TryDecodeStruct(initial, out var decoded));
        Assert.True(GeneralDevicesEngine.IsVerifiedMuxPayload(decoded, initial.Length, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(decoded, initial.Length, isAmdPlatform: true, ecProjectId: 99, NativeUefiTransport.OemMagicVarName));

        var uefi = new RawBufferUefiTransport(initial);
        var gen = new GeneralDevicesEngine(new FakeEcTransport(), uefi);

        // Switch Discrete (0x01) -> Hybrid (0x00): ONLY byte [98] may change; [97], [99], and [112..187] MUST stay identical
        var toHybrid = gen.SetMuxModeDetailed(
            MuxDisplayMode.HybridDynamic,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.True(toHybrid.Success);
        Assert.Contains(NativeUefiTransport.OemMagicVarName, toHybrid.Message);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdHybrid, uefi.Buffer[muxOffset]);
        for (int i = 0; i < initial.Length; i++)
        {
            Assert.Equal(i == muxOffset ? GeneralDevicesEngine.MuxCodeAmdHybrid : initial[i], uefi.Buffer[i]);
        }

        // Switch back Hybrid (0x00) -> Discrete (0x01)
        var backDiscrete = gen.SetMuxModeDetailed(
            MuxDisplayMode.DiscreteOnly,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.True(backDiscrete.Success);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdDiscrete, uefi.Buffer[muxOffset]);

        // Read-back mismatch MUST fail cleanly
        uefi.CorruptReadback = true;
        var failedReadback = gen.SetMuxModeDetailed(
            MuxDisplayMode.HybridDynamic,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.False(failedReadback.Success);
        Assert.Equal(MuxFailureKind.WriteRejected, failedReadback.FailureKind);
    }

    [Fact]
    public void AmdPerformanceEngine_EncodesTargetTempTccWritesVrmLimitsAndHonorsRtx5060Bounds()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x80;
        ec.Memory[EcRegisterMap.ApOemByte5] = 0x05; // RGB breathing bits 0..2 = 5 (must be preserved)
        ec.Memory[EcRegisterMap.OfficePl1Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl2Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl4Default] = 45;
        ec.Memory[EcRegisterMap.GamingPl1Default] = 75;
        ec.Memory[EcRegisterMap.GamingPl2Default] = 85;
        ec.Memory[EcRegisterMap.GamingPl4Default] = 85;
        ec.Memory[EcRegisterMap.TurboPl1Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl2Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl4Default] = 174;

        var perf = new PerformanceEngine(ec, new FakeUefiTransport(), whisperModeDriverOverride: (_, _, _) => true);
        var rtx5060Bounds = (DefaultTgpWatts: 50, MaxTgpWatts: 115);
        var smartApc = new SmartApcTableData(
            Pl1: 145, Pl2: 145, Pl4: 174, TccOffset: 95,
            ConfigurableTgpRange: 40, DynamicBoost: 25,
            TargetTemperature: 87, DefaultTgp: 50, DynamicBoostCpuTdp: 35);
        ec.SmartApcTable = smartApc;

        // 1. AMD TCC encoding vs Intel TCC encoding
        Assert.Equal((byte)0xDF, PerformanceEngine.EncodeCpuTccByte(5, isAmdPlatform: true));   // 95C target | 0x80
        Assert.Equal((byte)0xD0, PerformanceEngine.EncodeCpuTccByte(20, isAmdPlatform: true));  // 80C target | 0x80
        Assert.Equal((byte)0x85, PerformanceEngine.EncodeCpuTccByte(5, isAmdPlatform: false));  // 5C offset | 0x80

        // 2. RTX 5060 preset computation (50W base, 115W max) + Custom PL4 clamped to Jiaolong 174W
        var office = perf.CreatePresetForHardware(OperatingMode.Office, rtx5060Bounds, smartApc);
        Assert.Equal(50, office.GpuBaseTgpWatts);
        Assert.Equal(115, office.GpuMaxTgpWatts);
        Assert.Equal(50, office.GpuConfigurableTgpWatts);
        Assert.Equal(0, office.GpuDynamicBoostWatts);

        var balanced = perf.CreatePresetForHardware(OperatingMode.Balanced, rtx5060Bounds, smartApc);
        Assert.Equal(90, balanced.GpuConfigurableTgpWatts);
        Assert.Equal(15, balanced.GpuDynamicBoostWatts);

        var turbo = perf.CreatePresetForHardware(OperatingMode.Turbo, rtx5060Bounds, smartApc);
        Assert.Equal(90, turbo.GpuConfigurableTgpWatts);
        Assert.Equal(25, turbo.GpuDynamicBoostWatts);

        var custom = perf.CreatePresetForHardware(OperatingMode.Custom, rtx5060Bounds, smartApc);
        Assert.Equal(174, custom.CpuPl4Watts); // Clamped to hardware Turbo PL4 (never hardcoded 240W)

        // 3. Apply Turbo on AMD AC: writes 0xDF TCC, AMD VRM 65/120, cTGP delta 40W + DB 25W = 115W
        var (ok, warn) = perf.ApplyModeAndSettings(turbo, onBattery: false, writeCpuVoltageOffset: false, physicallyOnBattery: false, isAmdPlatform: true);
        Assert.True(ok, warn);
        Assert.Equal((byte)0xDF, ec.Memory[EcRegisterMap.CpuTccOffset]);
        Assert.Equal((byte)65, ec.Memory[EcRegisterMap.CpuVrmCurrentLimit]);
        Assert.Equal((byte)120, ec.Memory[EcRegisterMap.CpuVrmMaxCurrentLimit]);
        Assert.Equal((byte)40, ec.Memory[EcRegisterMap.GpuCtgpDelta]);
        Assert.Equal((byte)25, ec.Memory[EcRegisterMap.GpuDbMaxBoost]);
        Assert.True(perf.TryReadCpuTccOffset(out int rbTcc, isAmdPlatform: true));
        Assert.Equal(5, rbTcc);

        // Stale pre-v1.3.4 byte 0x85 still decodes gracefully to 5 on AMD
        ec.Memory[EcRegisterMap.CpuTccOffset] = 0x85;
        Assert.True(perf.TryReadCpuTccOffset(out int staleTcc, isAmdPlatform: true));
        Assert.Equal(5, staleTcc);

        // 4. WhisperMode EC flag sync preserves EC[1989] bit 7 (independent fan) & bits 0..2 (RGB breathing)
        ec.Memory[EcRegisterMap.ApOemByte5] = 0x85; // bit7=1, bits0..2=5
        var (wmOnOk, wmOnEff, wmOnWarn) = perf.ApplyWhisperModeOnly(office with { WhisperModeEnabled = true, WhisperTargetFps = 40 });
        Assert.True(wmOnOk, wmOnWarn);
        Assert.True(wmOnEff);
        Assert.Equal((byte)0xE5, ec.Memory[EcRegisterMap.ApOemByte5]); // bit7=1, bits5..6=0x60, bits0..2=5
        Assert.Equal((byte)0x02, (byte)(ec.Memory[EcRegisterMap.ApOemByte6] & 0x03)); // Quiet (40 FPS)

        var (wmOffOk, wmOffEff, wmOffWarn) = perf.ApplyWhisperModeOnly(office with { WhisperModeEnabled = false, WhisperTargetFps = 60 });
        Assert.True(wmOffOk, wmOffWarn);
        Assert.False(wmOffEff);
        Assert.Equal((byte)0xC5, ec.Memory[EcRegisterMap.ApOemByte5]); // bit7=1, bits5..6=0x40, bits0..2=5
        Assert.Equal((byte)0x00, (byte)(ec.Memory[EcRegisterMap.ApOemByte6] & 0x03));
    }

    [Fact]
    public void UefiWriteGate_RejectsEmpty112BTableAndMixedOldDllVariableOverwrite()
    {
        // 1. 112B empty (all-zero) table MUST NOT pass IsVerifiedMuxPayload even on AMD where 0x00 == MuxCodeAmdHybrid
        byte[] empty112 = new byte[NativeUefiTransport.MinimumPayloadSize];
        Assert.True(NativeUefiTransport.TryDecodeStruct(empty112, out var emptyNvram));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(emptyNvram, empty112.Length, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(emptyNvram, empty112.Length, isAmdPlatform: true, ecProjectId: 0, NativeUefiTransport.OemMagicVarName));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(emptyNvram, empty112.Length, isAmdPlatform: true, ecProjectId: 26, ""));

        // 188B all-zero table, single-field table without board header, and erased 0xFF flash MUST also fail
        byte[] empty188 = new byte[NativeUefiTransport.FullStructSize];
        Assert.True(NativeUefiTransport.TryDecodeStruct(empty188, out var emptyFullNvram));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(emptyFullNvram, empty188.Length, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));
        var onlyProject = new UniwillNvramStruct { ProjectID = 26, OemDisplayMode = GeneralDevicesEngine.MuxCodeAmdDiscrete };
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(onlyProject, 188, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));
        var erased = new UniwillNvramStruct { OemBoardSsid = 0xFFFFFFFFu, SupportByte = 0xFFFF, ProjectID = 0xFF, APVersionCheck = 0xFF, OemDisplayMode = 0x01 };
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(erased, 188, isAmdPlatform: true, ecProjectId: 0, NativeUefiTransport.OemMagicVarName));

        // Populated 180B JiaoLong payload passes, while empty variableName fails
        var validAmd180 = new UniwillNvramStruct
        {
            OemBoardSsid = 0x1D051399u,
            SupportByte = 0x03A5,
            ProjectID = 26,
            APVersionCheck = 25,
            OemDisplayMode = GeneralDevicesEngine.MuxCodeAmdDiscrete
        };
        Assert.True(GeneralDevicesEngine.IsVerifiedMuxPayload(validAmd180, 180, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(validAmd180, 180, isAmdPlatform: true, ecProjectId: 26, ""));

        // 2. Mixed old native DLL (missing McUefiWriteVariableByGuid): targeting OemMagicVariable MUST refuse fallback to McUefiWriteUniwillVar!
        int legacyWriteCalls = 0;
        byte[] payload = new byte[180];
        bool magicFallbackWrite = NativeUefiTransport.TryWriteRawBytesToVariableCore(
            NativeUefiTransport.OemMagicVarName,
            payload,
            writeByGuid: (_, _, _, _) => throw new EntryPointNotFoundException("McUefiWriteVariableByGuid"),
            writeLegacyUniwill: (_, _) => { legacyWriteCalls++; return 1; });
        Assert.False(magicFallbackWrite);
        Assert.Equal(0, legacyWriteCalls);

        // Empty variable name MUST never write
        Assert.False(NativeUefiTransport.TryWriteRawBytesToVariableCore(
            "",
            payload,
            writeByGuid: (_, _, _, _) => 1,
            writeLegacyUniwill: (_, _) => { legacyWriteCalls++; return 1; }));
        Assert.Equal(0, legacyWriteCalls);

        // Targeting UniWillVariable on an older DLL may safely fall back to McUefiWriteUniwillVar
        bool uniwillFallbackWrite = NativeUefiTransport.TryWriteRawBytesToVariableCore(
            NativeUefiTransport.UniwillVarName,
            payload,
            writeByGuid: (_, _, _, _) => throw new EntryPointNotFoundException("McUefiWriteVariableByGuid"),
            writeLegacyUniwill: (_, _) => { legacyWriteCalls++; return 1; });
        Assert.True(uniwillFallbackWrite);
        Assert.Equal(1, legacyWriteCalls);
    }

    [Fact]
    public void AmdVrmPhysicalAcGate_Pl4FactoryCap_Gpu0xFFGuard_AndWhisperModeRejection()
    {
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81;
        ec.Memory[EcRegisterMap.ApOemByte5] = 0x85; // bit7=1 (independent fan), bits0..2=5 (RGB breathing)
        ec.Memory[EcRegisterMap.ApOemByte6] = 0x00;
        ec.Memory[EcRegisterMap.OfficePl1Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl2Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl4Default] = 45;
        ec.Memory[EcRegisterMap.GamingPl1Default] = 75;
        ec.Memory[EcRegisterMap.GamingPl2Default] = 85;
        ec.Memory[EcRegisterMap.GamingPl4Default] = 85;
        ec.Memory[EcRegisterMap.TurboPl1Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl2Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl4Default] = 174;

        // 1. GPU SMAPC 0xFF sentinels without driver MaxTgp MUST NOT fabricate 250W or 140W
        var apcAllFF = new SmartApcTableData(
            Pl1: 145, Pl2: 145, Pl4: 174, TccOffset: 95,
            ConfigurableTgpRange: 0xFF, DynamicBoost: 0xFF,
            TargetTemperature: 87, DefaultTgp: 50, DynamicBoostCpuTdp: 0xFF);
        var turboFF = PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (0, 0), apcAllFF);
        Assert.Equal((50, 50, 50, 0), turboFF);

        var apcCtgpFFDb15 = apcAllFF with { DynamicBoost = 15 };
        var turboDbOnly = PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (0, 0), apcCtgpFFDb15);
        Assert.Equal((50, 65, 50, 15), turboDbOnly);

        // 2. BatteryAutoSave OFF on battery (or Unknown power): AMD VRM 65/120A MUST NOT be written; PL4 MUST clamp to factory 174W!
        var uefi = new FakeUefiTransport();
        var livePower = LivePowerSourceState.OnBattery;
        bool whisperDriverAccepts = false;
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-v134-fixes-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(
                ec,
                uefi,
                tmpState,
                enforceCompatibilityGate: false,
                smbiosOverride: new SmbiosIdentity("MECHREVO", "JIAOLONG Series", "JIAOLONG Series", "MECHREVO", "JIAOLONG Series-X6xR55xK-B2", "N.1.00"),
                livePowerSourceProvider: () => livePower,
                whisperModeDriverOverride: (_, _, _) => whisperDriverAccepts);

            // Disable BatteryAutoSave while physically on battery
            orch.UpdatePreferences(orch.GetFullState().Preferences with { BatteryAutoSaveEnabled = false });

            // Direct PerformanceEngine test on AMD + onBattery=false + physicallyOnBattery=true -> NO VRM write, PL4 clamped to 174W!
            var directPerf = new PerformanceEngine(ec, uefi, whisperModeDriverOverride: (_, _, _) => false);
            var manual240 = PerformanceEngine.CreatePreset(OperatingMode.Custom) with
            {
                CpuPl1Watts = 110,
                CpuPl2Watts = 145,
                CpuPl4Watts = 240
            };
            var (okDc, _) = directPerf.ApplyModeAndSettings(manual240, onBattery: false, writeCpuVoltageOffset: false, physicallyOnBattery: true, isAmdPlatform: true);
            Assert.True(okDc);
            Assert.Equal((byte)174, ec.Memory[EcRegisterMap.Pl4Setting]);
            Assert.False(ec.Memory.ContainsKey(EcRegisterMap.CpuVrmCurrentLimit));
            Assert.False(ec.Memory.ContainsKey(EcRegisterMap.CpuVrmMaxCurrentLimit));

            // Same-mode tuning on AMD with physicallyOnBattery=true -> still NO VRM write, PL4 still clamped to 174W!
            directPerf.ApplyPowerAndGpuTuningOnly(manual240, onBattery: false, voltageChanged: false, writeCpuVoltageOffset: false, isAmdPlatform: true, physicallyOnBattery: true);
            Assert.Equal((byte)174, ec.Memory[EcRegisterMap.Pl4Setting]);
            Assert.False(ec.Memory.ContainsKey(EcRegisterMap.CpuVrmCurrentLimit));

            // Via HardwareOrchestrator: manual custom 240W on battery (BatteryAutoSave=false) clamps state & EC to 174W and skips VRM!
            var curState = orch.GetFullState().Performance;
            var (custOk, _, custState) = orch.UpdatePerformanceDetailed(curState with
            {
                Mode = OperatingMode.Custom,
                CpuPl1Watts = 110,
                CpuPl2Watts = 145,
                CpuPl4Watts = 240
            });
            Assert.True(custOk);
            Assert.Equal(174, custState.Performance.CpuPl4Watts);
            Assert.Equal((byte)174, ec.Memory[EcRegisterMap.Pl4Setting]);
            Assert.False(ec.Memory.ContainsKey(EcRegisterMap.CpuVrmCurrentLimit));

            // Unknown power source also refuses AMD VRM relaxation
            livePower = LivePowerSourceState.Unknown;
            var (unkOk, _, _) = orch.SetOperatingMode(OperatingMode.Turbo);
            Assert.True(unkOk);
            Assert.False(ec.Memory.ContainsKey(EcRegisterMap.CpuVrmCurrentLimit));

            // Confirmed physical AC allows AMD VRM relaxation (65 / 120 A)
            livePower = LivePowerSourceState.AcOnline;
            var (acOk, _) = directPerf.ApplyModeAndSettings(manual240, onBattery: false, writeCpuVoltageOffset: false, physicallyOnBattery: false, isAmdPlatform: true);
            Assert.True(acOk);
            Assert.Equal((byte)65, ec.Memory[EcRegisterMap.CpuVrmCurrentLimit]);
            Assert.Equal((byte)120, ec.Memory[EcRegisterMap.CpuVrmMaxCurrentLimit]);

            // 3. WhisperMode driver rejection MUST NOT mutate EC flags or mark UI/state active!
            ec.Memory[EcRegisterMap.ApOemByte5] = 0x85;
            ec.Memory[EcRegisterMap.ApOemByte6] = 0x00;
            whisperDriverAccepts = false;
            var beforeWm = orch.GetFullState().Performance;
            Assert.False(beforeWm.WhisperModeEnabled);

            var (wmReqOk, wmReqMsg, wmState) = orch.UpdatePerformanceDetailed(beforeWm with
            {
                WhisperModeEnabled = true,
                WhisperTargetFps = 40
            });
            Assert.False(wmReqOk);
            Assert.Contains("WhisperMode", wmReqMsg);
            Assert.False(wmState.Performance.WhisperModeEnabled);
            Assert.Equal((byte)0x85, ec.Memory[EcRegisterMap.ApOemByte5]); // untouched!
            Assert.Equal((byte)0x00, ec.Memory[EcRegisterMap.ApOemByte6]); // untouched!

            // Switching to Office preset while driver rejects WhisperMode succeeds for Office mode but reports WhisperModeEnabled=false!
            var (offOk, _, offState) = orch.SetOperatingMode(OperatingMode.Office);
            Assert.True(offOk);
            Assert.Equal(OperatingMode.Office, offState.Performance.Mode);
            Assert.False(offState.Performance.WhisperModeEnabled);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }

    [Fact]
    public void MuxInteraction_AllowsCancelPendingBeforeRebootAndSupportsAmdPureIgpu0x02()
    {
        // 1. Cancelling pending MUX switch before reboot
        Assert.Equal(
            MuxSelectionAction.CancelPendingSwitch,
            GeneralDevicesEngine.ResolveMuxSelectionAction(MuxDisplayMode.DiscreteOnly, MuxDisplayMode.HybridDynamic, MuxDisplayMode.DiscreteOnly));
        Assert.Equal(
            MuxSelectionAction.AlreadyPending,
            GeneralDevicesEngine.ResolveMuxSelectionAction(MuxDisplayMode.DiscreteOnly, MuxDisplayMode.HybridDynamic, MuxDisplayMode.HybridDynamic));
        Assert.Equal(
            MuxSelectionAction.AlreadyActive,
            GeneralDevicesEngine.ResolveMuxSelectionAction(MuxDisplayMode.DiscreteOnly, null, MuxDisplayMode.DiscreteOnly));
        Assert.Equal(
            MuxSelectionAction.SwitchToTarget,
            GeneralDevicesEngine.ResolveMuxSelectionAction(MuxDisplayMode.Unknown, null, MuxDisplayMode.DiscreteOnly));

        // 2. AMD pure iGPU (0x02) passes IsVerifiedMuxPayload AND ReadMuxState reports Available (NOT Unsupported/ChannelNotIntegrated)
        var amdIgpuNvram = new UniwillNvramStruct
        {
            OemBoardSsid = 0x1D051399u,
            SupportByte = 0x03A5,
            ProjectID = 26,
            APVersionCheck = 25,
            OemDisplayMode = GeneralDevicesEngine.MuxCodeAmdIgpuOnly
        };
        Assert.True(GeneralDevicesEngine.IsVerifiedMuxPayload(amdIgpuNvram, 180, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));

        var amdIgpuUefi = new FakeUefiTransport { Data = amdIgpuNvram, RawSize = 180 };
        var amdGen = new GeneralDevicesEngine(new FakeEcTransport(), amdIgpuUefi);
        var igpuOnlyTopo = new DisplayGpuTopologyInfo(MuxDisplayMode.Unknown, "仅集成显卡", "AMD Radeon(TM) 610M", "", new List<string>());

        var readIgpu = amdGen.ReadMuxState(
            isAmdPlatform: true,
            isElevatedContext: true,
            topologyOverride: igpuOnlyTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxSwitchCapability.Available, readIgpu.SwitchCapability);
        Assert.Equal(HardwareItemStatus.Available, readIgpu.Status);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdIgpuOnly, readIgpu.RawCode);

        // Switching out of AMD pure iGPU (0x02) to DiscreteOnly (0x01) succeeds
        var switchFromIgpu = amdGen.SetMuxModeDetailed(
            MuxDisplayMode.DiscreteOnly,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.True(switchFromIgpu.Success);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdDiscrete, amdIgpuUefi.Data.OemDisplayMode);

        // Before reboot (topology still "仅集成显卡"), ReadMuxState keeps Current=IntegratedOnly & Pending=DiscreteOnly
        var readPendingFromIgpu = amdGen.ReadMuxState(
            isAmdPlatform: true,
            isElevatedContext: true,
            topologyOverride: igpuOnlyTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxDisplayMode.IntegratedOnly, readPendingFromIgpu.Mode);
        Assert.Equal(MuxDisplayMode.DiscreteOnly, readPendingFromIgpu.PendingRebootMode);
        Assert.Equal(
            MuxSelectionAction.CancelPendingSwitch,
            GeneralDevicesEngine.ResolveMuxSelectionAction(readPendingFromIgpu.Mode, readPendingFromIgpu.PendingRebootMode, MuxDisplayMode.IntegratedOnly));

        // Cancelling pending switch from pure iGPU writes 0x02 back to UEFI and clears PendingRebootMode
        var cancelBackToIgpu = amdGen.SetMuxModeDetailed(
            MuxDisplayMode.IntegratedOnly,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.True(cancelBackToIgpu.Success);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdIgpuOnly, amdIgpuUefi.Data.OemDisplayMode);
        var readAfterCancel = amdGen.ReadMuxState(
            isAmdPlatform: true,
            isElevatedContext: true,
            topologyOverride: igpuOnlyTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxDisplayMode.IntegratedOnly, readAfterCancel.Mode);
        Assert.Null(readAfterCancel.PendingRebootMode);

        // Intel platform MUST reject IntegratedOnly target
        var intelRejectIgpu = amdGen.SetMuxModeDetailed(
            MuxDisplayMode.IntegratedOnly,
            isAmdPlatform: false,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.False(intelRejectIgpu.Success);
        Assert.Equal(MuxFailureKind.WriteRejected, intelRejectIgpu.FailureKind);
    }

    private sealed class SwitchingRawUefiTransport : IUefiTransport
    {
        public byte[] FirstReadBytes { get; }
        public byte[] SecondReadBytes { get; }
        public string FirstVarName { get; }
        public string SecondVarName { get; }
        public int ReadCount { get; private set; }
        public int WriteCalls { get; private set; }

        public SwitchingRawUefiTransport(byte[] firstRead, string firstVar, byte[] secondRead, string secondVar)
        {
            FirstReadBytes = (byte[])firstRead.Clone();
            FirstVarName = firstVar;
            SecondReadBytes = (byte[])secondRead.Clone();
            SecondVarName = secondVar;
        }

        public bool IsAvailable => true;
        public string ActiveVariableName => ReadCount <= 1 ? FirstVarName : SecondVarName;

        public UefiReadResult TryReadRawBytesDetailed(out byte[] rawBytes)
        {
            ReadCount++;
            if (ReadCount == 1)
            {
                rawBytes = (byte[])FirstReadBytes.Clone();
                return new UefiReadResult(true, rawBytes.Length, 0, UefiFailureKind.None, rawBytes.Length, FirstVarName);
            }
            rawBytes = (byte[])SecondReadBytes.Clone();
            return new UefiReadResult(true, rawBytes.Length, 0, UefiFailureKind.None, rawBytes.Length, SecondVarName);
        }

        public bool TryReadStruct(out UniwillNvramStruct data, out int rawSize)
        {
            var res = TryReadRawBytesDetailed(out byte[] bytes);
            rawSize = res.RawSize;
            return NativeUefiTransport.TryDecodeStruct(bytes, out data);
        }

        public bool TryWriteStruct(in UniwillNvramStruct data, int expectedSize)
        {
            WriteCalls++;
            return true;
        }

        public bool TryWriteByteField(int offset, byte value, int expectedSize, out byte readBackValue)
        {
            WriteCalls++;
            readBackValue = value;
            return true;
        }
    }

    [Fact]
    public void UefiWriteGate_RejectsMissingProjectIdShortTableAndAbortsWhenLivePayloadDivergesBeforeWrite()
    {
        // 1. 112B short table (and 180B table) with board header signals BUT missing ProjectID (0) MUST be rejected
        var missingPid = new UniwillNvramStruct
        {
            OemBoardSsid = 0x1D051399u,
            SupportByte = 0x03A5,
            ProjectID = 0,
            APVersionCheck = 25,
            OemDisplayMode = GeneralDevicesEngine.MuxCodeAmdHybrid
        };
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(missingPid, NativeUefiTransport.MinimumPayloadSize, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(missingPid, NativeUefiTransport.MinimumPayloadSize, isAmdPlatform: true, ecProjectId: 0, NativeUefiTransport.OemMagicVarName));
        Assert.False(GeneralDevicesEngine.IsVerifiedMuxPayload(missingPid, 180, isAmdPlatform: true, ecProjectId: 26, NativeUefiTransport.OemMagicVarName));

        // 2. NativeUefiTransport.TryWriteVerifiedRawBytesCore aborts with 0 writes when live buffer mutates between validation and write
        byte[] valid188 = new byte[NativeUefiTransport.FullStructSize];
        BitConverter.GetBytes(0x1D051399u).CopyTo(valid188, 0);
        BitConverter.GetBytes((ushort)0x03A5).CopyTo(valid188, 4);
        int projectOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID));
        int apVerOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.APVersionCheck));
        int muxOffset = NativeUefiTransport.OemDisplayModeOffset;
        valid188[projectOffset] = 26;
        valid188[apVerOffset] = 25;
        valid188[muxOffset] = GeneralDevicesEngine.MuxCodeAmdDiscrete;

        byte[] mutatedLive = (byte[])valid188.Clone();
        mutatedLive[projectOffset] = 99;
        byte[] patched = (byte[])valid188.Clone();
        patched[muxOffset] = GeneralDevicesEngine.MuxCodeAmdHybrid;

        int nativeWriteCalls = 0;
        bool abortedOnMutation = NativeUefiTransport.TryWriteVerifiedRawBytesCore(
            NativeUefiTransport.OemMagicVarName,
            valid188,
            patched,
            muxOffset,
            GeneralDevicesEngine.MuxCodeAmdHybrid,
            readNamedVariable: _ => (true, mutatedLive),
            writeNamedVariable: (_, _) => { nativeWriteCalls++; return true; },
            out _);
        Assert.False(abortedOnMutation);
        Assert.Equal(0, nativeWriteCalls);

        // Unrelated byte modification inside patched buffer MUST also be rejected before any write
        byte[] dirtyPatch = (byte[])patched.Clone();
        dirtyPatch[10] ^= 0xFF;
        bool abortedOnDirtyPatch = NativeUefiTransport.TryWriteVerifiedRawBytesCore(
            NativeUefiTransport.OemMagicVarName,
            valid188,
            dirtyPatch,
            muxOffset,
            GeneralDevicesEngine.MuxCodeAmdHybrid,
            readNamedVariable: _ => (true, valid188),
            writeNamedVariable: (_, _) => { nativeWriteCalls++; return true; },
            out _);
        Assert.False(abortedOnDirtyPatch);
        Assert.Equal(0, nativeWriteCalls);

        // Exact snapshot match succeeds and writes ONLY to the validated variable name
        string writtenVar = "";
        byte[] liveStore = (byte[])valid188.Clone();
        bool cleanWrite = NativeUefiTransport.TryWriteVerifiedRawBytesCore(
            NativeUefiTransport.OemMagicVarName,
            valid188,
            patched,
            muxOffset,
            GeneralDevicesEngine.MuxCodeAmdHybrid,
            readNamedVariable: name => (name == NativeUefiTransport.OemMagicVarName, (byte[])liveStore.Clone()),
            writeNamedVariable: (name, buf) => { writtenVar = name; liveStore = (byte[])buf.Clone(); return true; },
            out byte readBack);
        Assert.True(cleanWrite);
        Assert.Equal(NativeUefiTransport.OemMagicVarName, writtenVar);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdHybrid, readBack);

        // 3. End-to-end SetMuxModeDetailed aborts with 0 writes if variable name or bytes change between validation and write
        var switchingUefi = new SwitchingRawUefiTransport(
            valid188,
            NativeUefiTransport.OemMagicVarName,
            valid188,
            NativeUefiTransport.UniwillVarName);
        var switchingGen = new GeneralDevicesEngine(new FakeEcTransport(), switchingUefi);
        var switchRes = switchingGen.SetMuxModeDetailed(
            MuxDisplayMode.HybridDynamic,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true,
            enforcePayloadVerification: true,
            ecProjectId: 26);
        Assert.False(switchRes.Success);
        Assert.Equal(MuxFailureKind.WriteRejected, switchRes.FailureKind);
        Assert.Equal(0, switchingUefi.WriteCalls);
    }

    [Fact]
    public void GpuBounds_Pl4TurboCeiling_WhisperOffRejection_AndDiagnosticDegradedOutcome()
    {
        // 1. GPU bounds: DB=0xFF MUST yield 0W (never 25W) even when cTGP or SMI headroom exists; unprobed MUST yield (0,0,0,0) (never 140W)
        var apcDbFF = new SmartApcTableData(
            Pl1: 145, Pl2: 145, Pl4: 174, TccOffset: 95,
            ConfigurableTgpRange: 40, DynamicBoost: 0xFF,
            TargetTemperature: 87, DefaultTgp: 50, DynamicBoostCpuTdp: 35);
        Assert.Equal((50, 90, 90, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (50, 115), apcDbFF));
        Assert.Equal((50, 90, 90, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (0, 0), apcDbFF));

        var apcBothFF = apcDbFF with { ConfigurableTgpRange = 0xFF };
        Assert.Equal((50, 50, 50, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (50, 115), apcBothFF));

        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (0, 0), null));
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (0, 140), null));

        // 2. Unprobed GPU MUST NOT write EC 1859..1862; Balanced PL4 > Turbo PL4 MUST NOT raise Custom PL4 ceiling above Turbo factory value
        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81;
        ec.Memory[EcRegisterMap.ApOemByte5] = 0x85;
        ec.Memory[EcRegisterMap.ApOemByte6] = 0x00;
        ec.Memory[EcRegisterMap.OfficePl1Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl2Default] = 45;
        ec.Memory[EcRegisterMap.OfficePl4Default] = 190;
        ec.Memory[EcRegisterMap.GamingPl1Default] = 75;
        ec.Memory[EcRegisterMap.GamingPl2Default] = 85;
        ec.Memory[EcRegisterMap.GamingPl4Default] = 210; // Higher than Turbo PL4 (174W)!
        ec.Memory[EcRegisterMap.TurboPl1Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl2Default] = 145;
        ec.Memory[EcRegisterMap.TurboPl4Default] = 174;

        bool wmAccepts = true;
        var perf = new PerformanceEngine(ec, new FakeUefiTransport(), whisperModeDriverOverride: (_, _, _) => wmAccepts);
        Assert.Equal(174, perf.ReadFactoryPowerMetadata().TurboPl4);

        var unprobedTurbo = perf.CreatePresetForHardware(OperatingMode.Turbo, (0, 0), null);
        Assert.Equal(0, unprobedTurbo.GpuBaseTgpWatts);
        Assert.Equal(0, unprobedTurbo.GpuMaxTgpWatts);
        Assert.Equal(0, unprobedTurbo.GpuDynamicBoostWatts);

        var (okUnprobed, _) = perf.ApplyModeAndSettings(unprobedTurbo, onBattery: false, writeCpuVoltageOffset: false);
        Assert.True(okUnprobed);
        Assert.False(ec.Memory.ContainsKey(EcRegisterMap.GpuCtgpDelta));
        Assert.False(ec.Memory.ContainsKey(EcRegisterMap.GpuDbMaxBoost));
        Assert.False(ec.Memory.ContainsKey(EcRegisterMap.GpuDbTotalPower));

        // 3. Orchestrator: Custom PL4 clamped strictly to Turbo 174W (never 210W), and mode-switch WhisperMode OFF failure preserves Enabled=true!
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-v134-retest-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(
                ec,
                new FakeUefiTransport(),
                tmpState,
                enforceCompatibilityGate: false,
                livePowerSourceProvider: () => LivePowerSourceState.AcOnline,
                whisperModeDriverOverride: (_, _, _) => wmAccepts);

            // Switch to Office with WhisperMode accepted -> WhisperModeEnabled=true, EC flags ON
            wmAccepts = true;
            var (offOk, _, offState) = orch.SetOperatingMode(OperatingMode.Office);
            Assert.True(offOk);
            Assert.True(offState.Performance.WhisperModeEnabled);
            Assert.Equal((byte)0x60, (byte)(ec.Memory[EcRegisterMap.ApOemByte5] & 0x60));

            // Now driver rejects turning OFF WhisperMode when switching Office -> Turbo!
            wmAccepts = false;
            var (turboOk, turboMsg, turboState) = orch.SetOperatingMode(OperatingMode.Turbo);
            Assert.True(turboOk);
            Assert.Equal(OperatingMode.Turbo, turboState.Performance.Mode);
            Assert.True(turboState.Performance.WhisperModeEnabled); // MUST remain true when driver rejected OFF!
            Assert.Equal(40, turboState.Performance.WhisperTargetFps);
            Assert.Contains("WhisperMode", turboMsg);
            Assert.Equal((byte)0x60, (byte)(ec.Memory[EcRegisterMap.ApOemByte5] & 0x60)); // EC flags NOT falsely cleared!

            // Custom PL4 request of 240W MUST clamp strictly to Turbo factory 174W despite Balanced PL4=210W
            var (custOk, _, custState) = orch.UpdatePerformanceDetailed(turboState.Performance with
            {
                Mode = OperatingMode.Custom,
                CpuPl1Watts = 110,
                CpuPl2Watts = 145,
                CpuPl4Watts = 240
            });
            Assert.True(custOk);
            Assert.Equal(174, custState.Performance.CpuPl4Watts);
            Assert.Equal((byte)174, ec.Memory[EcRegisterMap.Pl4Setting]);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }

        // 4. Diagnostic copy toast outcome MUST require BOTH privilege AND readable EC + UEFI data before claiming "完整"
        var validEcDiag = new EcRegisterDiagnostic { ProjectId = 26, FanModeControl = 0x00, ApOemByte = 0x81 };
        var validUefiDiag = new UefiCapabilityDiagnostic { VariableName = NativeUefiTransport.OemMagicVarName, RawSize = 188, ExpectedSize = 188, ProjectId = 26 };
        var elevatedSnap = new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = true,
            CollectorIsAdmin = false,
            NativeAcpiIoctlReady = true,
            EcRegisters = validEcDiag,
            UefiStructAvailable = true,
            UefiCapabilities = validUefiDiag
        };
        var adminSnap = new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = false,
            CollectorIsAdmin = true,
            BiosWmiEcReady = true,
            EcRegisters = validEcDiag,
            UefiStructAvailable = true,
            UefiCapabilities = validUefiDiag
        };
        var degradedSnap = new HardwareDiagnosticSnapshot { CollectedByElevatedService = false, CollectorIsAdmin = false };

        var okElevated = HardwareDiagnosticCollector.EvaluateCopyOutcome(elevatedSnap, expectedElevatedService: true);
        Assert.True(okElevated.IsComplete);
        Assert.False(okElevated.DegradedFromElevatedService);
        Assert.Contains("完整", okElevated.ToastTitle);

        var okAdmin = HardwareDiagnosticCollector.EvaluateCopyOutcome(adminSnap, expectedElevatedService: false);
        Assert.True(okAdmin.IsComplete);
        Assert.Contains("完整", okAdmin.ToastTitle);

        // Elevated service / Admin WITHOUT readable EC or UEFI MUST NOT claim "完整"!
        var elevatedNoHw = new HardwareDiagnosticSnapshot { CollectedByElevatedService = true, CollectorIsAdmin = false };
        var noHwOut = HardwareDiagnosticCollector.EvaluateCopyOutcome(elevatedNoHw, expectedElevatedService: true);
        Assert.False(noHwOut.IsComplete);
        Assert.DoesNotContain("完整", noHwOut.ToastTitle);

        var elevatedMissingUefi = elevatedSnap with { UefiStructAvailable = false, UefiCapabilities = null };
        var noUefiOut = HardwareDiagnosticCollector.EvaluateCopyOutcome(elevatedMissingUefi, expectedElevatedService: true);
        Assert.False(noUefiOut.IsComplete);
        Assert.DoesNotContain("完整", noUefiOut.ToastTitle);
        Assert.Contains("UEFI", noUefiOut.ToastTitle);

        var elevatedMissingEc = elevatedSnap with { NativeAcpiIoctlReady = false, BiosWmiEcReady = false, EcRegisters = null };
        var noEcOut = HardwareDiagnosticCollector.EvaluateCopyOutcome(elevatedMissingEc, expectedElevatedService: true);
        Assert.False(noEcOut.IsComplete);
        Assert.DoesNotContain("完整", noEcOut.ToastTitle);
        Assert.Contains("EC", noEcOut.ToastTitle);

        var elevatedEmptyEc = elevatedSnap with { EcRegisters = new EcRegisterDiagnostic() };
        var emptyEcOut = HardwareDiagnosticCollector.EvaluateCopyOutcome(elevatedEmptyEc, expectedElevatedService: true);
        Assert.False(emptyEcOut.IsComplete);
        Assert.DoesNotContain("完整", emptyEcOut.ToastTitle);

        var degraded = HardwareDiagnosticCollector.EvaluateCopyOutcome(degradedSnap, expectedElevatedService: true);
        Assert.False(degraded.IsComplete);
        Assert.True(degraded.DegradedFromElevatedService);
        Assert.DoesNotContain("完整", degraded.ToastTitle);
        Assert.Contains("降级", degraded.ToastTitle);

        var nullDegraded = HardwareDiagnosticCollector.EvaluateCopyOutcome(null, expectedElevatedService: true);
        Assert.False(nullDegraded.IsComplete);
        Assert.True(nullDegraded.DegradedFromElevatedService);
        Assert.DoesNotContain("完整", nullDegraded.ToastTitle);

        var standardDirect = HardwareDiagnosticCollector.EvaluateCopyOutcome(degradedSnap, expectedElevatedService: false);
        Assert.False(standardDirect.IsComplete);
        Assert.False(standardDirect.DegradedFromElevatedService);
        Assert.DoesNotContain("完整", standardDirect.ToastTitle);
    }

    [Fact]
    public void V134Retest_BlocksFakeAmdIgpuCancel_DriverOnlyGpuDb_PreferredUefiSwitch_InvalidPl2Pl4Drop_AndPartialWhisper()
    {
        // 1. MUX 撤销: AMD Hybrid (UEFI 0x00) where OS only enumerates iGPU MUST NOT fabricate IntegratedOnly or write 0x02!
        var amdHybridNvram = new UniwillNvramStruct
        {
            OemBoardSsid = 0x1D051399u,
            SupportByte = 0x03A5,
            ProjectID = 26,
            APVersionCheck = 25,
            OemDisplayMode = GeneralDevicesEngine.MuxCodeAmdHybrid // 0x00 Hybrid
        };
        var amdHybridUefi = new FakeUefiTransport { Data = amdHybridNvram, RawSize = 180 };
        var amdHybridGen = new GeneralDevicesEngine(new FakeEcTransport(), amdHybridUefi);
        var igpuOnlyTopo = new DisplayGpuTopologyInfo(MuxDisplayMode.Unknown, "仅集成显卡", "AMD Radeon(TM) 610M", "", new List<string>());

        var readHybridIgpuOnly = amdHybridGen.ReadMuxState(
            isAmdPlatform: true,
            isElevatedContext: true,
            topologyOverride: igpuOnlyTopo,
            isMuxWriteChannelVerified: true);
        Assert.Equal(MuxDisplayMode.Unknown, readHybridIgpuOnly.Mode);
        Assert.Equal(
            MuxDisplayMode.Unknown,
            GeneralDevicesEngine.ResolveSessionDisplayMuxMode(
                isAmdPlatform: true,
                readHybridIgpuOnly.Mode,
                readHybridIgpuOnly.PendingRebootMode,
                readHybridIgpuOnly.SwitchCapability,
                igpuOnlyTopo));

        // Even a direct IntegratedOnly write request on a Hybrid-booted AMD machine MUST be rejected without writing 0x02!
        var fakeCancelWrite = amdHybridGen.SetMuxModeDetailed(
            MuxDisplayMode.IntegratedOnly,
            isAmdPlatform: true,
            isElevatedContext: true,
            isMuxWriteChannelVerified: true);
        Assert.False(fakeCancelWrite.Success);
        Assert.Equal(MuxFailureKind.WriteRejected, fakeCancelWrite.FailureKind);
        Assert.Equal(GeneralDevicesEngine.MuxCodeAmdHybrid, amdHybridUefi.Data.OemDisplayMode);

        // 2. GPU 功耗边界: driver-only (50 / 115 W) WITHOUT valid SmartAPC MUST return (0, 0, 0, 0) and NEVER write 25 W DB!
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Office, (50, 115), null));
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Balanced, (50, 115), null));
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (50, 115), null));
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Custom, (50, 115), null));

        var ecNoSmartApc = new FakeEcTransport();
        ecNoSmartApc.Memory[EcRegisterMap.ApOemByte] = 0x81;
        var perfNoSmartApc = new PerformanceEngine(ecNoSmartApc, new FakeUefiTransport(), whisperModeDriverOverride: (_, _, _) => true);
        var turboDriverOnly = perfNoSmartApc.CreatePresetForHardware(OperatingMode.Turbo, (50, 115), smartApc: null);
        Assert.Equal(0, turboDriverOnly.GpuBaseTgpWatts);
        Assert.Equal(0, turboDriverOnly.GpuMaxTgpWatts);
        Assert.Equal(0, turboDriverOnly.GpuConfigurableTgpWatts);
        Assert.Equal(0, turboDriverOnly.GpuDynamicBoostWatts);
        var (okDriverOnly, _) = perfNoSmartApc.ApplyModeAndSettings(turboDriverOnly, onBattery: false, writeCpuVoltageOffset: false);
        Assert.True(okDriverOnly);
        Assert.False(ecNoSmartApc.Memory.ContainsKey(EcRegisterMap.GpuCtgpDelta));
        Assert.False(ecNoSmartApc.Memory.ContainsKey(EcRegisterMap.GpuDbMaxBoost));

        // 3. UEFI 写入快照: when preferred variable switches mid-flight (UniWillVariable -> OemMagicVariable appears),
        //    TryWriteVerifiedRawBytesCore MUST abort with 0 writes and MUST NOT write to the stale UniWillVariable!
        byte[] uniwillOriginal = new byte[NativeUefiTransport.FullStructSize];
        BitConverter.GetBytes(0x1D051399u).CopyTo(uniwillOriginal, 0);
        BitConverter.GetBytes((ushort)0x03A5).CopyTo(uniwillOriginal, 4);
        int projectOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID));
        int apVerOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.APVersionCheck));
        int muxOffset = NativeUefiTransport.OemDisplayModeOffset;
        uniwillOriginal[projectOffset] = 26;
        uniwillOriginal[apVerOffset] = 25;
        uniwillOriginal[muxOffset] = GeneralDevicesEngine.MuxCodeAmdDiscrete;
        byte[] uniwillPatched = (byte[])uniwillOriginal.Clone();
        uniwillPatched[muxOffset] = GeneralDevicesEngine.MuxCodeAmdHybrid;

        byte[] magicAppeared = (byte[])uniwillOriginal.Clone();
        int uefiWrites = 0;
        bool staleWriteAllowed = NativeUefiTransport.TryWriteVerifiedRawBytesCore(
            NativeUefiTransport.UniwillVarName,
            uniwillOriginal,
            uniwillPatched,
            muxOffset,
            GeneralDevicesEngine.MuxCodeAmdHybrid,
            readNamedVariable: name => name.Equals(NativeUefiTransport.OemMagicVarName, StringComparison.OrdinalIgnoreCase)
                ? (true, magicAppeared)
                : (true, uniwillOriginal),
            writeNamedVariable: (_, _) => { uefiWrites++; return true; },
            out _);
        Assert.False(staleWriteAllowed);
        Assert.Equal(0, uefiWrites);

        // Preferred variable switching AFTER write (before read-back verification) MUST also report failure!
        int readStep = 0;
        byte[] uniwillStore = (byte[])uniwillOriginal.Clone();
        bool postSwitchAllowed = NativeUefiTransport.TryWriteVerifiedRawBytesCore(
            NativeUefiTransport.UniwillVarName,
            uniwillOriginal,
            uniwillPatched,
            muxOffset,
            GeneralDevicesEngine.MuxCodeAmdHybrid,
            readPreferredVariable: () =>
            {
                readStep++;
                return readStep == 1
                    ? (true, NativeUefiTransport.UniwillVarName, (byte[])uniwillStore.Clone())
                    : (true, NativeUefiTransport.OemMagicVarName, (byte[])magicAppeared.Clone());
            },
            writeNamedVariable: (_, buf) => { uniwillStore = (byte[])buf.Clone(); return true; },
            out _);
        Assert.False(postSwitchAllowed);

        // 4. 自定义 PL4: invalid Turbo PL2 (0 or 0xFF) MUST NOT discard a readable Turbo PL4 (174 W) or allow 240 W!
        var ecInvalidPl2 = new FakeEcTransport();
        ecInvalidPl2.Memory[EcRegisterMap.ApOemByte] = 0x81;
        ecInvalidPl2.Memory[EcRegisterMap.TurboPl1Default] = 145;
        ecInvalidPl2.Memory[EcRegisterMap.TurboPl2Default] = 0;   // invalid Turbo PL2!
        ecInvalidPl2.Memory[EcRegisterMap.TurboPl4Default] = 174; // valid readable PL4!
        var perfInvalidPl2 = new PerformanceEngine(ecInvalidPl2, new FakeUefiTransport(), whisperModeDriverOverride: (_, _, _) => true);
        Assert.Equal(174, perfInvalidPl2.ReadFactoryPowerMetadata().TurboPl4);
        Assert.Equal(174, perfInvalidPl2.CreatePresetForHardware(OperatingMode.Custom).CpuPl4Watts);

        ecInvalidPl2.Memory[EcRegisterMap.TurboPl2Default] = 0xFF; // 0xFF sentinel Turbo PL2!
        Assert.Equal(174, perfInvalidPl2.ReadFactoryPowerMetadata().TurboPl4);
        Assert.Equal(174, perfInvalidPl2.CreatePresetForHardware(OperatingMode.Custom).CpuPl4Watts);

        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-v134-pl4-wm-{Guid.NewGuid():N}.json");
        try
        {
            var wmResult = WhisperModeDriverResult.Applied;
            using var orch = new HardwareOrchestrator(
                ecInvalidPl2,
                new FakeUefiTransport(),
                tmpState,
                enforceCompatibilityGate: false,
                livePowerSourceProvider: () => LivePowerSourceState.AcOnline,
                whisperModeResultOverride: (_, _, _) => wmResult);

            var curPerf = orch.GetFullState().Performance;
            var (custOk, _, custState) = orch.UpdatePerformanceDetailed(curPerf with
            {
                Mode = OperatingMode.Custom,
                CpuPl1Watts = 110,
                CpuPl2Watts = 145,
                CpuPl4Watts = 240
            });
            Assert.True(custOk);
            Assert.Equal(174, custState.Performance.CpuPl4Watts);
            Assert.Equal((byte)174, ecInvalidPl2.Memory[EcRegisterMap.Pl4Setting]);
            Assert.False(custState.Performance.WhisperModeEnabled);

            // 5. WhisperMode: if driver enabled WhisperMode, target FPS failed, and rollback failed (-1),
            //    operation reports failure AND honestly reflects EffectiveEnabled=true instead of pretending OFF!
            wmResult = WhisperModeDriverResult.DriverEnabledButFpsFailed;
            var (wmFailOk, wmFailMsg, wmFailState) = orch.UpdatePerformanceDetailed(custState.Performance with
            {
                WhisperModeEnabled = true,
                WhisperTargetFps = 40
            });
            Assert.False(wmFailOk);
            Assert.Contains("仍处于开启状态", wmFailMsg);
            Assert.True(wmFailState.Performance.WhisperModeEnabled);

            // Clean rollback (0) keeps state OFF
            wmResult = WhisperModeDriverResult.Applied;
            var (wmOffOk, _, wmOffState) = orch.UpdatePerformanceDetailed(wmFailState.Performance with { WhisperModeEnabled = false });
            Assert.True(wmOffOk);
            Assert.False(wmOffState.Performance.WhisperModeEnabled);

            wmResult = WhisperModeDriverResult.RejectedClean;
            var (wmCleanFailOk, _, wmCleanFailState) = orch.UpdatePerformanceDetailed(wmOffState.Performance with { WhisperModeEnabled = true, WhisperTargetFps = 40 });
            Assert.False(wmCleanFailOk);
            Assert.False(wmCleanFailState.Performance.WhisperModeEnabled);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }
}

using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public enum WhisperModeDriverResult
{
    RejectedClean = 0,
    Applied = 1,
    DriverEnabledButFpsFailed = -1
}

public sealed class PerformanceEngine
{
    private readonly IEcTransport _ec;
    private readonly IUefiTransport _uefi;
    private readonly Func<bool, int, int, WhisperModeDriverResult>? _whisperModeDriverOverride;
    private readonly Func<(int DefaultTgpWatts, int MaxTgpWatts)>? _gpuPowerBoundsProvider;

    public static readonly byte[] DefaultTempSteps = { 0, 50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 97, 99, 101, 103, 105 };
    public bool NvControlReady { get; }

    public PerformanceEngine(
        IEcTransport ec,
        IUefiTransport uefi,
        Func<bool, int, int, bool>? whisperModeDriverOverride = null,
        Func<(int DefaultTgpWatts, int MaxTgpWatts)>? gpuPowerBoundsProvider = null)
        : this(
            ec,
            uefi,
            whisperModeDriverOverride is null
                ? null
                : (enabled, setting, fps) => whisperModeDriverOverride(enabled, setting, fps)
                    ? WhisperModeDriverResult.Applied
                    : WhisperModeDriverResult.RejectedClean,
            gpuPowerBoundsProvider)
    {
    }

    public PerformanceEngine(
        IEcTransport ec,
        IUefiTransport uefi,
        Func<bool, int, int, WhisperModeDriverResult>? whisperModeResultOverride,
        Func<(int DefaultTgpWatts, int MaxTgpWatts)>? gpuPowerBoundsProvider = null)
    {
        _ec = ec;
        _uefi = uefi;
        _whisperModeDriverOverride = whisperModeResultOverride;
        _gpuPowerBoundsProvider = gpuPowerBoundsProvider;
        if (whisperModeResultOverride is not null)
        {
            NvControlReady = true;
            return;
        }
        try
        {
            string? gpuDll = OemEnvironmentDiscovery.FindOemGpuInfoDllPath();
            if (!string.IsNullOrEmpty(gpuDll) && File.Exists(gpuDll))
                NvControlReady = NativeBridge.McNvInit(gpuDll) == 1;
        }
        catch { NvControlReady = false; }
    }

    public static FanCurveTable CreateDefaultCurve(OperatingMode mode)
    {
        byte[] duties = mode switch
        {
            OperatingMode.Office   => new byte[] { 0, 20, 25, 30, 35, 42, 48, 56, 65, 80, 92, 95, 98, 100, 100, 100 },
            OperatingMode.Turbo    => new byte[] { 25, 38, 45, 54, 64, 74, 82, 88, 92, 96, 100, 100, 100, 100, 100, 100 },
            OperatingMode.Custom   => new byte[] { 15, 30, 36, 44, 52, 62, 70, 78, 86, 92, 96, 100, 100, 100, 100, 100 },
            _                      => new byte[] { 0, 30, 32, 38, 45, 55, 60, 70, 80, 88, 95, 98, 100, 100, 100, 100 }
        };
        var cpu = new List<FanCurvePoint>(16);
        var gpu = new List<FanCurvePoint>(16);
        for (int i = 0; i < 16; i++)
        {
            byte up = DefaultTempSteps[i];
            byte dn = (byte)Math.Max(0, i == 0 ? 45 : up - 4);
            cpu.Add(new FanCurvePoint(i, up, dn, duties[i]));
            gpu.Add(new FanCurvePoint(i, up, dn, duties[i]));
        }
        return new FanCurveTable { IndependentControl = false, SmoothSwitchMs = 300, SafetyFloorEnabled = true, CpuPoints = cpu, GpuPoints = gpu };
    }

    public static PerformanceSettings CreatePreset(OperatingMode mode) => mode switch
    {
        OperatingMode.Office => new PerformanceSettings
        {
            Mode = OperatingMode.Office, CpuPl1Watts = 45, CpuPl2Watts = 45, CpuPl4Watts = 200,
            CpuTccOffsetC = 20, CpuVoltageOffsetMv = 0, GpuCoreClockOffsetMhz = 0, GpuMemClockOffsetMhz = 0,
            GpuBaseTgpWatts = 0, GpuMaxTgpWatts = 0, GpuConfigurableTgpWatts = 0, GpuDynamicBoostWatts = 0, GpuTempLimitC = 80,
            WhisperModeEnabled = true, WhisperTargetFps = 40, FanCurve = CreateDefaultCurve(OperatingMode.Office)
        },
        OperatingMode.Turbo => new PerformanceSettings
        {
            Mode = OperatingMode.Turbo, CpuPl1Watts = 140, CpuPl2Watts = 165, CpuPl4Watts = 250,
            CpuTccOffsetC = 5, CpuVoltageOffsetMv = 0, GpuCoreClockOffsetMhz = 100, GpuMemClockOffsetMhz = 500,
            GpuBaseTgpWatts = 0, GpuMaxTgpWatts = 0, GpuConfigurableTgpWatts = 0, GpuDynamicBoostWatts = 0, GpuTempLimitC = 87,
            WhisperModeEnabled = false, WhisperTargetFps = 60, FanCurve = CreateDefaultCurve(OperatingMode.Turbo)
        },
        OperatingMode.Custom => new PerformanceSettings
        {
            Mode = OperatingMode.Custom, CpuPl1Watts = 110, CpuPl2Watts = 145, CpuPl4Watts = 240,
            CpuTccOffsetC = 8, CpuVoltageOffsetMv = -40, GpuCoreClockOffsetMhz = 80, GpuMemClockOffsetMhz = 400,
            GpuBaseTgpWatts = 0, GpuMaxTgpWatts = 0, GpuConfigurableTgpWatts = 0, GpuDynamicBoostWatts = 0, GpuTempLimitC = 85,
            WhisperModeEnabled = false, WhisperTargetFps = 60, FanCurve = CreateDefaultCurve(OperatingMode.Custom)
        },
        _ => new PerformanceSettings
        {
            Mode = OperatingMode.Balanced, CpuPl1Watts = 75, CpuPl2Watts = 75, CpuPl4Watts = 200,
            CpuTccOffsetC = 5, CpuVoltageOffsetMv = 0, GpuCoreClockOffsetMhz = 0, GpuMemClockOffsetMhz = 0,
            GpuBaseTgpWatts = 0, GpuMaxTgpWatts = 0, GpuConfigurableTgpWatts = 0, GpuDynamicBoostWatts = 0, GpuTempLimitC = 85,
            WhisperModeEnabled = false, WhisperTargetFps = 60, FanCurve = CreateDefaultCurve(OperatingMode.Balanced)
        }
    };

    public bool TryReadFactoryPowerLimits(OperatingMode mode, out int pl1, out int pl2, out int pl4)
    {
        pl1 = 0;
        pl2 = 0;
        pl4 = 0;
        if (!_ec.IsAvailable) return false;

        (ushort regPl1, ushort regPl2, ushort regPl4) = mode switch
        {
            OperatingMode.Office => (EcRegisterMap.OfficePl1Default, EcRegisterMap.OfficePl2Default, EcRegisterMap.OfficePl4Default),
            OperatingMode.Balanced => (EcRegisterMap.GamingPl1Default, EcRegisterMap.GamingPl2Default, EcRegisterMap.GamingPl4Default),
            OperatingMode.Turbo => (EcRegisterMap.TurboPl1Default, EcRegisterMap.TurboPl2Default, EcRegisterMap.TurboPl4Default),
            _ => ((ushort)0, (ushort)0, (ushort)0)
        };
        if (regPl1 == 0) return false;

        if (!_ec.TryReadByte(regPl1, out byte rawPl1) ||
            !_ec.TryReadByte(regPl2, out byte rawPl2) ||
            !_ec.TryReadByte(regPl4, out byte rawPl4))
        {
            return false;
        }

        if (rawPl1 is < 15 or > 200 || rawPl2 is < 15 or > 220 || rawPl4 is < 30 or 0xFF)
            return false;

        (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(rawPl1, rawPl2, rawPl4);
        return true;
    }

    public bool TryReadActivePowerLimits(out int pl1, out int pl2, out int pl4)
    {
        pl1 = 0;
        pl2 = 0;
        pl4 = 0;
        if (!_ec.IsAvailable) return false;

        if (!_ec.TryReadByte(EcRegisterMap.Pl1Setting, out byte rawPl1) ||
            !_ec.TryReadByte(EcRegisterMap.Pl2Setting, out byte rawPl2) ||
            !_ec.TryReadByte(EcRegisterMap.Pl4Setting, out byte rawPl4))
        {
            return false;
        }

        if (rawPl1 is < 15 or > 200 || rawPl2 is < 15 or > 220 || rawPl4 is < 30 or 0xFF)
            return false;

        (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(rawPl1, rawPl2, rawPl4);
        return true;
    }

    public bool TryReadCpuTccOffset(out int tccOffsetC, bool isAmdPlatform = false)
    {
        tccOffsetC = 5;
        if (!_ec.IsAvailable || !_ec.TryReadByte(EcRegisterMap.CpuTccOffset, out byte raw)) return false;
        if (raw == 0 || raw == 0xFF) return false;
        int payload = raw & 0x7F;
        if (isAmdPlatform)
        {
            if (payload is >= 70 and <= 100)
            {
                tccOffsetC = Math.Clamp(100 - payload, 0, 30);
                return true;
            }
            // Graceful backward-compatibility when reading a stale pre-v1.3.4 Intel-encoded byte (e.g. 0x85)
            if (payload <= 30)
            {
                tccOffsetC = payload;
                return true;
            }
            return false;
        }
        tccOffsetC = Math.Clamp(payload, 0, 30);
        return true;
    }

    public static byte EncodeCpuTccByte(int tccOffsetC, bool isAmdPlatform)
    {
        int clampedOffset = Math.Clamp(tccOffsetC, 0, 30);
        int payload = isAmdPlatform
            ? Math.Clamp(100 - clampedOffset, 70, 100)
            : clampedOffset;
        return (byte)(payload | 0x80);
    }

    public bool TryReadSmoothSwitchMs(out int smoothSwitchMs)
    {
        smoothSwitchMs = 300;
        if (!_ec.IsAvailable || !_ec.TryReadByte(EcRegisterMap.FanSwitchSpeed100ms, out byte raw)) return false;
        int steps = raw & 0x7F;
        if (steps is < 1 or > 127) return false;
        smoothSwitchMs = steps * 100;
        return true;
    }

    public bool TryReadGpuEcPowerSettings(
        int baseTgpWatts,
        int maxTgpWatts,
        out int configurableTgpWatts,
        out int dynamicBoostWatts)
    {
        configurableTgpWatts = 0;
        dynamicBoostWatts = 0;
        if (baseTgpWatts is < 35 or > 200 || maxTgpWatts is < 35 or > 250 || maxTgpWatts < baseTgpWatts)
            return false;

        configurableTgpWatts = baseTgpWatts;
        if (!_ec.IsAvailable || !_ec.TryReadByte(EcRegisterMap.GpuCtgpDbCtrl, out byte ctrl)) return false;

        _ec.TryReadByte(EcRegisterMap.GpuCtgpDelta, out byte delta);
        _ec.TryReadByte(EcRegisterMap.GpuDbMaxBoost, out byte dbMax);

        bool ctgpEnabled = (ctrl & 0x04) != 0;
        if (ctgpEnabled && delta <= 120)
        {
            configurableTgpWatts = Math.Clamp(baseTgpWatts + delta, baseTgpWatts, maxTgpWatts);
        }

        bool dbEnabled = (ctrl & 0x02) != 0;
        int maxAllowedDb = Math.Min(25, Math.Max(0, maxTgpWatts - configurableTgpWatts));
        dynamicBoostWatts = dbEnabled ? Math.Clamp((int)dbMax, 0, maxAllowedDb) : 0;
        return true;
    }

    public (int OfficePl1, int BalancedPl1, int TurboPl1, int MaxPl1, int MaxPl2, int TurboPl4) ReadFactoryPowerMetadata()
    {
        int officePl1 = 45;
        int balPl1 = 75;
        int balPl2 = 0;
        int turboPl1 = 140;
        int turboPl2 = 0;
        int turboPl4 = 250;

        if (_ec.IsAvailable)
        {
            // Read each factory register independently so an invalid/unpopulated sibling register
            // (e.g. Turbo PL2 == 0 or 0xFF) NEVER discards a valid Turbo PL4 ceiling.
            if (_ec.TryReadByte(EcRegisterMap.OfficePl1Default, out byte rawO1) && rawO1 is >= 15 and <= 200)
                officePl1 = rawO1;
            if (_ec.TryReadByte(EcRegisterMap.GamingPl1Default, out byte rawB1) && rawB1 is >= 15 and <= 200)
                balPl1 = rawB1;
            if (_ec.TryReadByte(EcRegisterMap.GamingPl2Default, out byte rawB2) && rawB2 is >= 15 and <= 220)
                balPl2 = rawB2;
            if (_ec.TryReadByte(EcRegisterMap.TurboPl1Default, out byte rawT1) && rawT1 is >= 15 and <= 200)
                turboPl1 = rawT1;
            if (_ec.TryReadByte(EcRegisterMap.TurboPl2Default, out byte rawT2) && rawT2 is >= 15 and <= 220)
                turboPl2 = rawT2;

            bool hasTurboPl4 = _ec.TryReadByte(EcRegisterMap.TurboPl4Default, out byte rawT4) && rawT4 is >= 30 and < 0xFF;
            if (hasTurboPl4)
            {
                turboPl4 = Math.Clamp((int)rawT4, 45, 250);
            }
            if (!hasTurboPl4 && _ec.NativeIoctlAvailable && _ec.TryReadSmartApcTable(out var apc) && apc.Pl4 is >= 30 and < 0xFF)
            {
                turboPl4 = Math.Clamp((int)apc.Pl4, 45, 250);
            }
        }

        int effectiveTurboPl2 = turboPl2 > 0 ? turboPl2 : Math.Max(165, balPl2);
        int maxPl1 = Math.Clamp(Math.Max(140, Math.Max(turboPl1, balPl1)), 140, 200);
        int maxPl2 = Math.Clamp(Math.Max(165, Math.Max(maxPl1, effectiveTurboPl2)), maxPl1, 220);
        return (officePl1, balPl1, turboPl1, maxPl1, maxPl2, turboPl4);
    }

    public enum GpuPowerProfileStatus
    {
        Available = 0,
        MissingSmartApc = 1,
        ConflictingBounds = 2
    }

    public readonly record struct GpuPowerProfileEvaluation(
        GpuPowerProfileStatus Status,
        int BaseTgp,
        int MaxTgp,
        int ConfigurableTgp,
        int DynamicBoost)
    {
        public bool IsAvailable => Status == GpuPowerProfileStatus.Available;
    }

    public static GpuPowerProfileEvaluation EvaluateGpuPowerProfile(
        OperatingMode mode,
        (int DefaultTgpWatts, int MaxTgpWatts) gpuBounds,
        SmartApcTableData? smartApc = null)
    {
        bool hasSmartApc = smartApc is { IsValid: true };
        int smiMaxTgp = gpuBounds.MaxTgpWatts is >= 15 and <= 250 ? gpuBounds.MaxTgpWatts : 0;

        // Without a valid OEM SmartAPC table, NVML/nvidia-smi default/max limits alone (e.g. 50 / 115 W)
        // do NOT disclose the board's EC cTGP vs Dynamic Boost split; NEVER fabricate cTGP or 25 W DB headroom.
        if (!hasSmartApc)
        {
            return new GpuPowerProfileEvaluation(GpuPowerProfileStatus.MissingSmartApc, 0, 0, 0, 0);
        }

        int baseTgp = smartApc!.Value.DefaultTgp;
        // D03 guardrail: if a trustworthy driver ceiling exists and is strictly lower than the OEM base TGP,
        // the constraints are mutually contradictory — NEVER lift the driver limit to match OEM base!
        if (smiMaxTgp > 0 && smiMaxTgp < baseTgp)
        {
            return new GpuPowerProfileEvaluation(GpuPowerProfileStatus.ConflictingBounds, 0, 0, 0, 0);
        }

        // Unknown/unpopulated 0xFF sentinels in SMAPC are NEVER treated as writable cTGP or Dynamic Boost headroom.
        int smartCtgpRange = smartApc.Value.ConfigurableTgpRange <= 120
            ? smartApc.Value.ConfigurableTgpRange
            : 0;
        int smartMaxDb = smartApc.Value.DynamicBoost <= 35
            ? smartApc.Value.DynamicBoost
            : 0;
        int smartWritableMax = Math.Min(250, baseTgp + smartCtgpRange + smartMaxDb);
        int maxTgp = smiMaxTgp > 0
            ? Math.Min(smiMaxTgp, smartWritableMax)
            : smartWritableMax;

        int availableHeadroom = Math.Max(0, maxTgp - baseTgp);
        int maxDb = Math.Min(smartMaxDb, availableHeadroom);
        int activeCtgpTarget = Math.Clamp(Math.Min(baseTgp + smartCtgpRange, maxTgp - maxDb), baseTgp, maxTgp);
        int balancedDb = maxDb >= 20 ? 15 : maxDb / 2;

        var (ctgp, db) = mode switch
        {
            OperatingMode.Office => (baseTgp, 0),
            OperatingMode.Turbo => (activeCtgpTarget, maxDb),
            OperatingMode.Custom => (activeCtgpTarget, maxDb),
            _ => (activeCtgpTarget, balancedDb)
        };
        return new GpuPowerProfileEvaluation(GpuPowerProfileStatus.Available, baseTgp, maxTgp, ctgp, db);
    }

    public static (int BaseTgp, int MaxTgp, int ConfigurableTgp, int DynamicBoost) ComputeGpuPowerProfile(
        OperatingMode mode,
        (int DefaultTgpWatts, int MaxTgpWatts) gpuBounds,
        SmartApcTableData? smartApc = null)
    {
        var eval = EvaluateGpuPowerProfile(mode, gpuBounds, smartApc);
        return (eval.BaseTgp, eval.MaxTgp, eval.ConfigurableTgp, eval.DynamicBoost);
    }

    public PerformanceSettings CreatePresetForHardware(
        OperatingMode mode,
        (int DefaultTgpWatts, int MaxTgpWatts) gpuBounds = default,
        SmartApcTableData? smartApc = null)
    {
        var preset = CreatePreset(mode);
        var meta = ReadFactoryPowerMetadata();
        var (gpuBase, gpuMax, gpuCtgp, gpuDb) = ComputeGpuPowerProfile(mode, gpuBounds, smartApc);

        preset = preset with
        {
            OfficeDefaultPl1Watts = meta.OfficePl1,
            BalancedDefaultPl1Watts = meta.BalancedPl1,
            TurboDefaultPl1Watts = meta.TurboPl1,
            CpuPl1MaxWatts = meta.MaxPl1,
            CpuPl2MaxWatts = meta.MaxPl2,
            GpuBaseTgpWatts = gpuBase,
            GpuMaxTgpWatts = gpuMax,
            GpuConfigurableTgpWatts = gpuCtgp,
            GpuDynamicBoostWatts = gpuDb
        };

        if (TryReadFactoryPowerLimits(mode, out int pl1, out int pl2, out int pl4))
        {
            return preset with
            {
                CpuPl1Watts = pl1,
                CpuPl2Watts = pl2,
                CpuPl4Watts = pl4
            };
        }

        if (mode is OperatingMode.Custom or OperatingMode.Turbo)
        {
            var (c1, c2, c4) = SafetyGuardrails.SanitizePowerLimits(
                preset.CpuPl1Watts,
                preset.CpuPl2Watts,
                Math.Min(preset.CpuPl4Watts, meta.TurboPl4),
                meta.MaxPl1,
                meta.MaxPl2,
                meta.TurboPl4);
            return preset with
            {
                CpuPl1Watts = c1,
                CpuPl2Watts = c2,
                CpuPl4Watts = c4
            };
        }

        return preset;
    }

    public bool EnsureApExistEnabled()
    {
        if (!_ec.IsAvailable) return false;
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte, out byte b1857)) return false;
        if ((b1857 & 0x01) != 0) return true;
        return _ec.TryWriteByte(EcRegisterMap.ApOemByte, (byte)(b1857 | 0x01));
    }

    public bool ClearApExistOnShutdown()
    {
        if (!_ec.IsAvailable) return false;
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte, out byte b1857)) return false;
        if ((b1857 & 0x01) == 0) return true;
        return _ec.TryWriteByte(EcRegisterMap.ApOemByte, (byte)(b1857 & 0xFE));
    }

    /// <summary>
    /// Exact 1:1 implementation of MyFanManager_RamFan1p5.SetFanMode (EC 1873 / 0x0751).
    /// Balanced = 0x00, Office = 0xA0, Turbo = 0x10; Custom uses 0x00 (Balanced base) unless AC OC is active (0x10);
    /// FanBoost adds bit 6 (0x40).
    /// </summary>
    public byte EncodeFanModeByte(OperatingMode mode, bool fanBoost, bool useTurboBaseForCustom = false)
    {
        byte val = mode switch
        {
            OperatingMode.Office => 0xA0,
            OperatingMode.Turbo => 0x10,
            OperatingMode.Custom => useTurboBaseForCustom ? (byte)0x10 : (byte)0x00,
            _ => 0x00
        };
        if (fanBoost) val |= 0x40;
        return val;
    }

    public byte ComputeExpectedFanModeByte(PerformanceSettings settings, bool isDcPower)
    {
        bool isCustom = settings.Mode == OperatingMode.Custom;
        bool useTurboBaseForCustom =
            isCustom &&
            !isDcPower &&
            (settings.GpuCoreClockOffsetMhz > 0 ||
             settings.GpuMemClockOffsetMhz > 0 ||
             settings.CpuPl1Watts > Math.Max(75, settings.BalancedDefaultPl1Watts));
        return EncodeFanModeByte(settings.Mode, settings.FanBoostEnabled, useTurboBaseForCustom);
    }

    public (OperatingMode Mode, bool FanBoost) DecodeFanModeByte(byte raw)
    {
        bool boost = (raw & 0x40) != 0;
        int bit4 = (raw >> 4) & 1;
        int bit7 = (raw >> 7) & 1;
        OperatingMode mode = (bit4, bit7) switch
        {
            (0, 1) => OperatingMode.Office,
            (1, 0) => OperatingMode.Turbo,
            _ => OperatingMode.Balanced
        };
        return (mode, boost);
    }

    public (bool FanCurveVerified, string FanCurveWarning) ApplyModeAndSettings(
        PerformanceSettings settings,
        bool onBattery,
        bool writeCpuVoltageOffset = true,
        bool physicallyOnBattery = false,
        bool isAmdPlatform = false)
    {
        var detailed = ApplyModeAndSettingsDetailed(settings, onBattery, writeCpuVoltageOffset, physicallyOnBattery, isAmdPlatform);
        return (detailed.FanCurveVerified, detailed.FanCurveWarning);
    }

    public (bool FanCurveVerified, string FanCurveWarning, bool EffectiveWhisperEnabled, bool WhisperDriverAccepted) ApplyModeAndSettingsDetailed(
        PerformanceSettings settings,
        bool onBattery,
        bool writeCpuVoltageOffset = true,
        bool physicallyOnBattery = false,
        bool isAmdPlatform = false,
        bool previousWhisperEnabled = false)
    {
        if (!_ec.IsAvailable)
        {
            return (false, "EC 硬件通道未就绪，性能与风扇配置未写入。", previousWhisperEnabled, false);
        }

        bool isDcPower = onBattery || physicallyOnBattery;

        // 0. Assert OEM ApExist flag (EC 1857 bit 0) so EC honors host RAM Fan 1.5 table & AP tuning
        if (!EnsureApExistEnabled())
        {
            return (false, "EC 拒绝写入软件风扇接管标志（ApExist / EC[1857] bit 0），性能与风扇配置未生效。", previousWhisperEnabled, false);
        }

        // 1. Custom mode flags: EC 1798 (65=Custom, 64=Normal) + OEM MyFanManager_RamFan1p5 EC 1830 bit 7 (0x80)
        bool isCustom = settings.Mode == OperatingMode.Custom;
        if (!_ec.TryWriteByte(EcRegisterMap.ApBiosControl, isCustom ? (byte)65 : (byte)64))
        {
            return (false, "EC 拒绝写入性能控制寄存器（EC[1798]），模式切换未生效。", previousWhisperEnabled, false);
        }

        // 2. EC 1873 mode & fan boost (Custom uses Balanced base 0x00 on battery or without active AC OC)
        byte fanModeByte = ComputeExpectedFanModeByte(settings, isDcPower);
        if (!_ec.TryWriteByte(EcRegisterMap.FanModeControl, fanModeByte))
        {
            return (false, "EC 拒绝写入运行模式寄存器（EC[1873]），模式切换未生效。", previousWhisperEnabled, false);
        }

        // 2b. OEM MyFanManager_RamFan1p5.SetFanMode: EC[1830] bit 7 indicates Custom fan table active (preserve bit 3 AC Recovery)
        if (!_ec.TryReadByte(EcRegisterMap.AcRecoveryEc, out byte b1830))
        {
            return (false, "无法读取自定义模式标志寄存器（EC[1830]），模式切换未确认生效。", previousWhisperEnabled, false);
        }
        byte next1830 = isCustom ? (byte)(b1830 | 0x80) : (byte)(b1830 & 0x7F);
        if (!_ec.TryWriteByte(EcRegisterMap.AcRecoveryEc, next1830))
        {
            return (false, "EC 拒绝写入自定义模式标志寄存器（EC[1830]），模式切换未生效。", previousWhisperEnabled, false);
        }

        // 3. EC 1957 power LED & quiet/overboost bits
        if (_ec.TryReadByte(EcRegisterMap.ApOemByte3, out byte b1957))
        {
            byte led = settings.Mode switch
            {
                OperatingMode.Office => 0,
                OperatingMode.Balanced => 1,
                OperatingMode.Turbo => 2,
                _ => 1
            };
            b1957 = (byte)((b1957 & 0xFC) | led);
            b1957 = settings.Mode == OperatingMode.Office ? (byte)(b1957 | 0x04) : (byte)(b1957 & ~0x04);
            b1957 = settings.Mode == OperatingMode.Turbo  ? (byte)(b1957 | 0x90) : (byte)(b1957 & ~0x90);
            _ec.TryWriteByte(EcRegisterMap.ApOemByte3, b1957);
        }

        // 4..7. CPU power limits, AMD VRM (requires confirmed physical AC), TCC, GPU cTGP/DB, NVAPI & WhisperMode EC flags
        var appliedPower = ApplyPowerAndGpuRegisters(settings, onBattery, physicallyOnBattery, isAmdPlatform, previousWhisperEnabled);

        // 5. Fan switch smooth speed (EC 1927) & 8. Complete RAM Fan 1.5 16-point curves with strict full read-back check
        var verify = ApplyFanCurveOnly(
            settings.FanCurve,
            ensureCustomMode: false,
            verifyCustomModeActive: isCustom,
            expectedFanModeBaseByte: fanModeByte,
            verifyNonCustomCleared: !isCustom);

        // 9. Persist PowerMode & CPU Voltage Offset in UEFI NVRAM ONLY after EC read-back confirms success
        if (verify.Verified)
        {
            WriteUefiPowerAndVoltage(settings, onBattery, writePowerMode: true, writeCpuVoltageOffset: writeCpuVoltageOffset);
        }

        RuntimeDiagnosticLog.Write(
            "PERF",
            $"ApplyModeAndSettings mode={settings.Mode} amd={isAmdPlatform} boost={settings.FanBoostEnabled} clampDc={onBattery} physDc={isDcPower} ec1873=0x{fanModeByte:X2} ec1830=0x{next1830:X2} pl={appliedPower.Pl1}/{appliedPower.Pl2}/{appliedPower.Pl4}W tcc={settings.CpuTccOffsetC}(0x{appliedPower.TccRaw:X2}) gpu={appliedPower.BaseTgp}+{appliedPower.CtgpDelta}+{appliedPower.DbMax}W wmEff={appliedPower.EffectiveWhisperEnabled} fanVerified={verify.Verified} warn={verify.Warning}");
        return (verify.Verified, verify.Warning, appliedPower.EffectiveWhisperEnabled, appliedPower.WhisperAccepted);
    }

    private static int MapWhisperFpsToSetting(int targetFps) =>
        targetFps <= 30 ? 0 : targetFps <= 40 ? 1 : 2;

    private WhisperModeDriverResult TryInvokeWhisperModeDriver(
        bool enabled,
        int wmSetting,
        int targetFps,
        bool previousEnabled,
        int previousTargetFps)
    {
        if (_whisperModeDriverOverride is not null)
        {
            return _whisperModeDriverOverride(enabled, wmSetting, targetFps);
        }
        if (!NvControlReady) return WhisperModeDriverResult.RejectedClean;
        try
        {
            int rc;
            try
            {
                rc = NativeBridge.McNvSetWhisperModeEx(
                    enabled ? 1 : 0,
                    wmSetting,
                    targetFps,
                    previousEnabled ? 1 : 0,
                    MapWhisperFpsToSetting(previousTargetFps),
                    previousTargetFps);
            }
            catch (EntryPointNotFoundException)
            {
                rc = NativeBridge.McNvSetWhisperMode(enabled ? 1 : 0, wmSetting, targetFps);
            }
            return rc switch
            {
                1 => WhisperModeDriverResult.Applied,
                -1 => WhisperModeDriverResult.DriverEnabledButFpsFailed,
                _ => WhisperModeDriverResult.RejectedClean
            };
        }
        catch
        {
            return WhisperModeDriverResult.RejectedClean;
        }
    }

    /// <summary>
    /// Isolated same-mode update: WhisperMode 2.0 NVAPI + OEM EC flags (EC[1989] bits 5..6 &amp; EC[1990] bits 0..1).
    /// Queries NVIDIA driver FIRST, rolls back partial driver enablement when target FPS fails,
    /// and reports true driver state if rollback itself is rejected.
    /// </summary>
    public (bool Applied, bool EffectiveEnabled, string Warning) ApplyWhisperModeOnly(
        PerformanceSettings settings,
        bool? previousWhisperEnabled = null,
        int? previousWhisperTargetFps = null)
    {
        bool prevEnabled = previousWhisperEnabled ?? !settings.WhisperModeEnabled;
        int prevFps = previousWhisperTargetFps ?? settings.WhisperTargetFps;
        int wmSetting = MapWhisperFpsToSetting(settings.WhisperTargetFps);
        var nvRes = TryInvokeWhisperModeDriver(
            settings.WhisperModeEnabled,
            wmSetting,
            settings.WhisperTargetFps,
            prevEnabled,
            prevFps);
        if (NvControlReady)
        {
            RuntimeDiagnosticLog.Write(
                "PERF",
                $"ApplyWhisperModeOnly enabled={settings.WhisperModeEnabled} setting={wmSetting} fps={settings.WhisperTargetFps} nvRes={nvRes}");
        }

        if (nvRes == WhisperModeDriverResult.DriverEnabledButFpsFailed)
        {
            string partialWarn = prevEnabled
                ? "NVIDIA 驱动拒绝修改静音帧率（WhisperMode）目标帧率，当前仍保持开启。"
                : "NVIDIA 驱动已开启静音帧率（WhisperMode），但目标帧率设置失败且未能自动关闭，驱动当前仍处于开启状态。";
            return (false, true, partialWarn);
        }

        if (nvRes != WhisperModeDriverResult.Applied)
        {
            string warn = NvControlReady
                ? (settings.WhisperModeEnabled
                    ? "NVIDIA 驱动拒绝启用静音帧率（WhisperMode），未生效。"
                    : "NVIDIA 驱动拒绝关闭静音帧率（WhisperMode），仍保持开启。")
                : "未检测到可用的 NVIDIA 静音帧率控制通道（GPUInfoDLL.dll 未就绪），未生效。";
            return (false, prevEnabled, warn);
        }

        SyncWhisperModeEcFlags(settings.WhisperModeEnabled, wmSetting);
        return (true, settings.WhisperModeEnabled, string.Empty);
    }

    private void SyncWhisperModeEcFlags(bool enabled, int wmSetting)
    {
        if (!_ec.IsAvailable) return;
        if (enabled)
        {
            byte ecStatusCode = wmSetting switch
            {
                0 => 3, // Quieter (30 FPS)
                1 => 2, // Quiet (40 FPS)
                _ => 1  // Balanced (60 FPS)
            };
            if (_ec.TryReadByte(EcRegisterMap.ApOemByte6, out byte b1990On))
            {
                _ec.TryWriteByte(EcRegisterMap.ApOemByte6, (byte)((b1990On & 0xFC) | ecStatusCode));
            }
            if (_ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989On))
            {
                _ec.TryWriteByte(EcRegisterMap.ApOemByte5, (byte)((b1989On & 0x9F) | 0x60));
            }
            return;
        }

        if (_ec.TryReadByte(EcRegisterMap.ApOemByte6, out byte b1990Off))
        {
            _ec.TryWriteByte(EcRegisterMap.ApOemByte6, (byte)(b1990Off & 0xFC));
        }
        if (_ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989Off))
        {
            _ec.TryWriteByte(EcRegisterMap.ApOemByte5, (byte)((b1989Off & 0x9F) | 0x40));
        }
    }

    /// <summary>
    /// Isolated same-mode update: asserts ApExist, optionally re-asserts custom mode flags and EC[1873] base byte,
    /// writes smooth-switch rate + complete 2-channel RAM Fan 1.5 table, and verifies full read-back on ALL written EC registers.
    /// </summary>
    public (bool Verified, string Warning) ApplyFanCurveOnly(
        FanCurveTable fanCurve,
        bool ensureCustomMode = false,
        bool verifyCustomModeActive = false,
        byte? expectedFanModeBaseByte = null,
        bool verifyNonCustomCleared = false)
    {
        if (!_ec.IsAvailable)
            return (false, "EC 硬件通道未就绪，风扇曲线未写入。");
        if (!EnsureApExistEnabled())
            return (false, "EC 拒绝写入软件风扇接管标志（ApExist / EC[1857] bit 0），风扇曲线未生效。");

        if (ensureCustomMode)
        {
            if (!_ec.TryWriteByte(EcRegisterMap.ApBiosControl, 65))
                return (false, "EC 拒绝写入自定义控制寄存器（EC[1798]），自定义风扇曲线未生效。");
            if (expectedFanModeBaseByte.HasValue)
            {
                bool matchesBase = _ec.TryReadByte(EcRegisterMap.FanModeControl, out byte cur1873) &&
                                   (cur1873 & 0xB0) == (expectedFanModeBaseByte.Value & 0xB0);
                if (!matchesBase && !_ec.TryWriteByte(EcRegisterMap.FanModeControl, expectedFanModeBaseByte.Value))
                    return (false, "EC 拒绝写入风扇基准模式位（EC[1873]），自定义风扇曲线未生效。");
            }
            if (!_ec.TryReadByte(EcRegisterMap.AcRecoveryEc, out byte b1830) ||
                !_ec.TryWriteByte(EcRegisterMap.AcRecoveryEc, (byte)(b1830 | 0x80)))
            {
                return (false, "EC 拒绝写入自定义模式标志位（EC[1830] bit 7），自定义风扇曲线未生效。");
            }
        }

        int steps100ms = Math.Clamp(fanCurve.SmoothSwitchMs / 100, 1, 127);
        if (!_ec.TryWriteByte(EcRegisterMap.FanSwitchSpeed100ms, (byte)(steps100ms | 0x80)))
            return (false, "EC 拒绝写入风扇调速平滑步进（EC[1927]），风扇曲线未生效。");

        return WriteRamFan1p5TableVerified(
            fanCurve,
            verifyCustomModeActive: verifyCustomModeActive || ensureCustomMode,
            expectedFanModeBaseByte: expectedFanModeBaseByte,
            verifyNonCustomCleared: verifyNonCustomCleared);
    }

    /// <summary>
    /// Isolated same-mode update: CPU PL/VRM/TCC, GPU cTGP/DB, NVAPI OC/Thermal/Whisper &amp; UEFI voltage
    /// without rewriting an unchanged RAM Fan 1.5 curve table.
    /// </summary>
    public (bool WhisperAccepted, bool EffectiveWhisperEnabled) ApplyPowerAndGpuTuningOnly(
        PerformanceSettings settings,
        bool onBattery,
        bool voltageChanged,
        bool writeCpuVoltageOffset = true,
        bool isAmdPlatform = false,
        bool physicallyOnBattery = false,
        bool previousWhisperEnabled = false)
    {
        EnsureApExistEnabled();
        var applied = ApplyPowerAndGpuRegisters(settings, onBattery, physicallyOnBattery, isAmdPlatform, previousWhisperEnabled);
        if (voltageChanged && writeCpuVoltageOffset)
            WriteUefiPowerAndVoltage(settings, onBattery, writePowerMode: false, writeCpuVoltageOffset: true);
        return (applied.WhisperAccepted, applied.EffectiveWhisperEnabled);
    }

    private (int Pl1, int Pl2, int Pl4, byte TccRaw, int BaseTgp, byte CtgpDelta, byte DbMax, bool WhisperAccepted, bool EffectiveWhisperEnabled) ApplyPowerAndGpuRegisters(
        PerformanceSettings settings,
        bool onBattery,
        bool physicallyOnBattery,
        bool isAmdPlatform,
        bool previousWhisperEnabled)
    {
        bool isDcPower = onBattery || physicallyOnBattery;
        var factoryMeta = ReadFactoryPowerMetadata();

        // CPU PL1 / PL2 / PL4, AMD VRM current limit & TCC encoding (always bounded by factory Turbo PL4 ceiling)
        var (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(
            settings.CpuPl1Watts,
            settings.CpuPl2Watts,
            settings.CpuPl4Watts,
            Math.Max(140, settings.CpuPl1MaxWatts),
            Math.Max(165, settings.CpuPl2MaxWatts),
            factoryMeta.TurboPl4);
        if (onBattery)
        {
            pl1 = Math.Min(pl1, 45);
            pl2 = Math.Min(pl2, 55);
        }
        _ec.TryWriteByte(EcRegisterMap.Pl1Setting, (byte)pl1);
        _ec.TryWriteByte(EcRegisterMap.Pl2Setting, (byte)pl2);
        _ec.TryWriteByte(EcRegisterMap.Pl4Setting, (byte)pl4);

        // Exact OEM MyFanManager_RamFan1p5 AMD VRM current limit release ONLY when physical AC power is confirmed.
        if (isAmdPlatform && !isDcPower && (pl1 >= 75 || pl2 >= 75))
        {
            _ec.TryWriteByte(EcRegisterMap.CpuVrmCurrentLimit, 65);
            _ec.TryWriteByte(EcRegisterMap.CpuVrmMaxCurrentLimit, 120);
        }

        byte tccRaw = EncodeCpuTccByte(settings.CpuTccOffsetC, isAmdPlatform);
        _ec.TryWriteByte(EcRegisterMap.CpuTccOffset, tccRaw);

        // GPU cTGP & Dynamic Boost (EC 1859..1862): write ONLY when a live, valid, non-conflicting
        // SmartAPC table is read right before writing (D03). Never treat cached/parameter bounds as verified.
        bool hasValidGpuBounds = settings.GpuBaseTgpWatts is >= 35 and <= 200 &&
                                 settings.GpuMaxTgpWatts is >= 35 and <= 250 &&
                                 settings.GpuMaxTgpWatts >= settings.GpuBaseTgpWatts &&
                                 settings.GpuConfigurableTgpWatts >= settings.GpuBaseTgpWatts &&
                                 settings.GpuConfigurableTgpWatts <= settings.GpuMaxTgpWatts &&
                                 settings.GpuDynamicBoostWatts >= 0 &&
                                 settings.GpuConfigurableTgpWatts + settings.GpuDynamicBoostWatts <= settings.GpuMaxTgpWatts;
        if (hasValidGpuBounds)
        {
            hasValidGpuBounds = false;
            if (_ec.TryReadSmartApcTable(out var liveApc) && liveApc.IsValid)
            {
                var liveBounds = _gpuPowerBoundsProvider?.Invoke() ?? default;
                var liveEval = EvaluateGpuPowerProfile(OperatingMode.Turbo, liveBounds, liveApc);
                int liveSmartCtgpRange = liveApc.ConfigurableTgpRange <= 120 ? liveApc.ConfigurableTgpRange : 0;
                int liveSmartMaxDb = liveApc.DynamicBoost <= 35 ? liveApc.DynamicBoost : 0;
                hasValidGpuBounds = liveEval.IsAvailable &&
                                    settings.GpuBaseTgpWatts == liveEval.BaseTgp &&
                                    settings.GpuMaxTgpWatts <= liveEval.MaxTgp &&
                                    settings.GpuConfigurableTgpWatts <= liveEval.BaseTgp + liveSmartCtgpRange &&
                                    settings.GpuDynamicBoostWatts <= liveSmartMaxDb &&
                                    settings.GpuConfigurableTgpWatts + settings.GpuDynamicBoostWatts <= liveEval.MaxTgp;
            }
        }
        int baseTgp = 0;
        byte ctgpDelta = 0;
        byte dbMax = 0;
        if (hasValidGpuBounds)
        {
            baseTgp = settings.GpuBaseTgpWatts;
            int maxTgp = settings.GpuMaxTgpWatts;
            int clampedCtgp = Math.Clamp(settings.GpuConfigurableTgpWatts, baseTgp, maxTgp);
            ctgpDelta = (byte)(onBattery ? 0 : Math.Clamp(clampedCtgp - baseTgp, 0, 120));
            int maxAllowedDb = Math.Min(25, Math.Max(0, maxTgp - clampedCtgp));
            dbMax = (byte)(onBattery ? 0 : Math.Clamp(settings.GpuDynamicBoostWatts, 0, maxAllowedDb));

            if (_ec.TryReadByte(EcRegisterMap.GpuCtgpDbCtrl, out byte b1859))
            {
                bool allowDb = !onBattery && dbMax > 0;
                bool allowCtgp = !onBattery;
                b1859 = (byte)((b1859 & 0xF8) | (allowCtgp ? 0x04 : 0x00) | (allowDb ? 0x03 : 0x01));
                _ec.TryWriteByte(EcRegisterMap.GpuCtgpDbCtrl, b1859);
            }
            _ec.TryWriteByte(EcRegisterMap.GpuCtgpDelta, ctgpDelta);
            _ec.TryWriteByte(EcRegisterMap.GpuDbTotalPower, (byte)(onBattery ? 0 : 255));
            _ec.TryWriteByte(EcRegisterMap.GpuDbMaxBoost, dbMax);
        }

        // NVAPI Core/Mem OC, Thermal Limit & WhisperMode 2.0 (verify driver acceptance BEFORE syncing EC WhisperMode flags)
        bool desiredWhisper = !onBattery && settings.WhisperModeEnabled;
        int wmSetting = MapWhisperFpsToSetting(settings.WhisperTargetFps);
        var whisperRes = WhisperModeDriverResult.RejectedClean;
        if (NvControlReady)
        {
            try
            {
                int coreOc = onBattery ? 0 : Math.Clamp(settings.GpuCoreClockOffsetMhz, 0, 250);
                int memOc = onBattery ? 0 : Math.Clamp(settings.GpuMemClockOffsetMhz, -2000, 2000);
                int thermTarget = Math.Clamp(settings.GpuTempLimitC, 75, 87);
                int coreOk = _whisperModeDriverOverride is null ? NativeBridge.McNvSetCoreClockOffset(coreOc) : 1;
                int memOk = _whisperModeDriverOverride is null ? NativeBridge.McNvSetMemClockOffset(memOc) : 1;
                int thermOk = _whisperModeDriverOverride is null ? NativeBridge.McNvSetThermalLimit(thermTarget) : 1;
                int thermRb = 0;
                int thermRbOk = 0;
                if (_whisperModeDriverOverride is null)
                {
                    try { thermRbOk = NativeBridge.McNvGetThermalLimit(out thermRb); }
                    catch (EntryPointNotFoundException) { }
                }
                whisperRes = TryInvokeWhisperModeDriver(
                    desiredWhisper,
                    wmSetting,
                    settings.WhisperTargetFps,
                    previousWhisperEnabled,
                    settings.WhisperTargetFps);

                RuntimeDiagnosticLog.Write(
                    "PERF",
                    $"NvApiApply core=+{coreOc}MHz(ok={coreOk}) mem=+{memOc}MHz(ok={memOk}) therm={thermTarget}C(ok={thermOk},rb={(thermRbOk == 1 ? thermRb.ToString() : "n/a")}) wm={(desiredWhisper ? 1 : 0)}(res={whisperRes})");
            }
            catch { }
        }

        bool whisperOk = whisperRes == WhisperModeDriverResult.Applied;
        bool effectiveWhisper = whisperRes switch
        {
            WhisperModeDriverResult.Applied => desiredWhisper,
            WhisperModeDriverResult.DriverEnabledButFpsFailed => true,
            _ => previousWhisperEnabled
        };
        if (whisperOk)
        {
            SyncWhisperModeEcFlags(effectiveWhisper, wmSetting);
        }

        return (pl1, pl2, pl4, tccRaw, baseTgp, ctgpDelta, dbMax, whisperOk, effectiveWhisper);
    }

    private void WriteUefiPowerAndVoltage(PerformanceSettings settings, bool onBattery, bool writePowerMode, bool writeCpuVoltageOffset)
    {
        if (!_uefi.TryReadStruct(out var nvram, out int rawSize)) return;

        if (writePowerMode)
        {
            nvram.PowerMode = (byte)settings.Mode;
            nvram.ApExistFlag = 1;
        }
        if (writeCpuVoltageOffset)
        {
            if (!onBattery && settings.CpuVoltageOffsetMv < 0)
            {
                nvram.ICpuCoreVoltageOffsetValue = 0;
                nvram.ICpuCoreVoltageOffsetNegativeValue = (ushort)Math.Clamp(Math.Abs(settings.CpuVoltageOffsetMv), 0, 150);
            }
            if (!onBattery && settings.CpuVoltageOffsetMv > 0)
            {
                nvram.ICpuCoreVoltageOffsetValue = (ushort)Math.Clamp(settings.CpuVoltageOffsetMv, 0, 100);
                nvram.ICpuCoreVoltageOffsetNegativeValue = 0;
            }
            if (onBattery || settings.CpuVoltageOffsetMv == 0)
            {
                nvram.ICpuCoreVoltageOffsetValue = 0;
                nvram.ICpuCoreVoltageOffsetNegativeValue = 0;
            }
        }
        _uefi.TryWriteStruct(nvram, rawSize);
    }

    public bool SetFanBoostOnly(OperatingMode currentMode, bool enabled)
    {
        if (!_ec.IsAvailable) return false;
        byte targetByte = _ec.TryReadByte(EcRegisterMap.FanModeControl, out byte currentByte)
            ? (enabled ? (byte)(currentByte | 0x40) : (byte)(currentByte & 0xBF))
            : EncodeFanModeByte(currentMode, enabled);
        bool ok = _ec.TryWriteByte(EcRegisterMap.FanModeControl, targetByte);
        RuntimeDiagnosticLog.Write("FAN", $"SetFanBoostOnly mode={currentMode} enabled={enabled} ec1873=0x{targetByte:X2} ok={ok}");
        return ok;
    }

    public bool TryReadCurrentModeAndBoost(out OperatingMode mode, out bool fanBoost)
    {
        mode = OperatingMode.Balanced;
        fanBoost = false;
        if (!_ec.TryReadByte(EcRegisterMap.FanModeControl, out byte raw)) return false;
        var decoded = DecodeFanModeByte(raw);
        mode = decoded.Mode;
        fanBoost = decoded.FanBoost;
        // Authoritative RAM Fan 1.5 custom mode flag is EC[1830] bit 7 (0x80) per OEM MyFanManager_RamFan1p5.
        // Never treat EC[1798]==65 alone as Custom when EC[1830] bit 7 is cleared!
        if (_ec.TryReadByte(EcRegisterMap.AcRecoveryEc, out byte b1830) && (b1830 & 0x80) != 0)
            mode = OperatingMode.Custom;
        return true;
    }

    /// <summary>
    /// Exact 1:1 implementation of FanTable_Manager1p5.SetEcFanTable (EC 3840..3935, Duty * 2).
    /// Asserts EC[1857] bit 0 (ApExist) first so the EC activates the RAM Fan 1.5 table.
    /// </summary>
    public void WriteRamFan1p5Table(FanCurveTable table) => _ = WriteRamFan1p5TableVerified(table);

    public (bool Verified, string Warning) WriteRamFan1p5TableVerified(
        FanCurveTable table,
        bool verifyCustomModeActive = false,
        byte? expectedFanModeBaseByte = null,
        bool verifyNonCustomCleared = false)
    {
        if (!_ec.IsAvailable)
        {
            return (false, "EC 硬件通道未就绪，风扇曲线未写入。");
        }

        if (!EnsureApExistEnabled())
        {
            return (false, "EC 拒绝写入软件风扇接管标志（ApExist / EC[1857] bit 0），风扇曲线未生效。");
        }

        var cpu = SafetyGuardrails.SanitizeFanCurve(table.CpuPoints, table.SafetyFloorEnabled);
        var gpu = table.IndependentControl
            ? SafetyGuardrails.SanitizeFanCurve(table.GpuPoints, table.SafetyFloorEnabled)
            : cpu;

        if (cpu.Count != 16 || gpu.Count != 16)
        {
            return (false, $"风扇曲线点位数量无效（CPU={cpu.Count}, GPU={gpu.Count}，需 16 点），已中止写入。");
        }

        // EC 1989 bit 7 = FanControlRespective (independent CPU/GPU control): must check write + read-back!
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989))
        {
            return (false, "无法读取 EC 独立温控标志位（EC[1989]），风扇曲线未确认生效。");
        }
        byte target1989 = (byte)((b1989 & 0x7F) | (table.IndependentControl ? 0x80 : 0x00));
        if (!_ec.TryWriteByte(EcRegisterMap.ApOemByte5, target1989))
        {
            RuntimeDiagnosticLog.Write("FAN", $"WriteRamFan1p5Table FAILED: EC[1989] write rejected target=0x{target1989:X2}");
            return (false, "EC 拒绝写入 CPU/GPU 独立温控标志（EC[1989] bit 7），风扇曲线未生效。");
        }

        if (!TryWriteSingleChannelCurve(cpu, EcRegisterMap.RamFanCpuUpTBase, EcRegisterMap.RamFanCpuDownTBase, EcRegisterMap.RamFanCpuDutyBase, "CPU", out string cpuWriteErr))
        {
            RuntimeDiagnosticLog.Write("FAN", $"WriteRamFan1p5Table FAILED write: {cpuWriteErr}");
            return (false, $"EC 拒绝写入 CPU 风扇曲线寄存器（{cpuWriteErr}），风扇曲线未生效。");
        }
        if (!TryWriteSingleChannelCurve(gpu, EcRegisterMap.RamFanGpuUpTBase, EcRegisterMap.RamFanGpuDownTBase, EcRegisterMap.RamFanGpuDutyBase, "GPU", out string gpuWriteErr))
        {
            RuntimeDiagnosticLog.Write("FAN", $"WriteRamFan1p5Table FAILED write: {gpuWriteErr}");
            return (false, $"EC 拒绝写入 GPU 风扇曲线寄存器（{gpuWriteErr}），风扇曲线未生效。");
        }

        // Full read-back verification: ApExist + EC[1989] bit 7 + ALL 16 points (UpT/DownT/Duty) for BOTH channels + EC[1830] + EC[1873]
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte, out byte verifyApOem) || (verifyApOem & 0x01) == 0)
        {
            RuntimeDiagnosticLog.Write("FAN", $"WriteRamFan1p5Table FAILED: ApExist readback=0x{verifyApOem:X2} (bit0=0)");
            return (false, "EC 未接受软件风扇接管标志（ApExist=0），风扇曲线可能未生效。");
        }

        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte rb1989) ||
            ((rb1989 & 0x80) != 0) != table.IndependentControl)
        {
            RuntimeDiagnosticLog.Write(
                "FAN",
                $"WriteRamFan1p5Table FAILED independent-bit readback: expected={table.IndependentControl} target1989=0x{target1989:X2} actual1989=0x{rb1989:X2}");
            return (false, "EC 独立温控标志（EC[1989] bit 7）写后回读不匹配，风扇策略未能确认生效。");
        }

        if (!TryVerifySingleChannelCurve(cpu, EcRegisterMap.RamFanCpuUpTBase, EcRegisterMap.RamFanCpuDownTBase, EcRegisterMap.RamFanCpuDutyBase, "CPU", out string cpuVerifyErr))
        {
            RuntimeDiagnosticLog.Write("FAN", $"WriteRamFan1p5Table FAILED full readback: {cpuVerifyErr}");
            return (false, $"CPU 风扇曲线写后 EC 全点位回读不一致（{cpuVerifyErr}），当前固件可能拒写部分风扇曲线点。");
        }
        if (!TryVerifySingleChannelCurve(gpu, EcRegisterMap.RamFanGpuUpTBase, EcRegisterMap.RamFanGpuDownTBase, EcRegisterMap.RamFanGpuDutyBase, "GPU", out string gpuVerifyErr))
        {
            RuntimeDiagnosticLog.Write("FAN", $"WriteRamFan1p5Table FAILED full readback: {gpuVerifyErr}");
            return (false, $"GPU 风扇曲线写后 EC 全点位回读不一致（{gpuVerifyErr}），当前固件可能拒写部分风扇曲线点。");
        }

        bool has1830 = _ec.TryReadByte(EcRegisterMap.AcRecoveryEc, out byte rb1830);
        _ec.TryReadByte(EcRegisterMap.ApBiosControl, out byte rb1798);
        bool has1873 = _ec.TryReadByte(EcRegisterMap.FanModeControl, out byte rb1873);

        if (verifyCustomModeActive && (!has1830 || (rb1830 & 0x80) == 0))
        {
            RuntimeDiagnosticLog.Write(
                "FAN",
                $"WriteRamFan1p5Table FAILED custom-mode readback: ec1830=0x{rb1830:X2} (bit7=0) ec1798={rb1798} ec1873=0x{rb1873:X2}");
            return (false, "风扇曲线字节已写入，但 EC 拒绝激活自定义模式标志（EC[1830] bit 7 为 0），自定义风扇曲线未生效。");
        }

        if (verifyNonCustomCleared && (!has1830 || (rb1830 & 0x80) != 0))
        {
            RuntimeDiagnosticLog.Write(
                "FAN",
                $"WriteRamFan1p5Table FAILED preset-mode readback: ec1830=0x{rb1830:X2} (bit7=1) ec1798={rb1798} ec1873=0x{rb1873:X2}");
            return (false, "目标预设模式已写入，但 EC 未清除自定义模式标志（EC[1830] bit 7 仍为 1），模式切换未确认生效。");
        }

        if (expectedFanModeBaseByte.HasValue &&
            (!has1873 || (rb1873 & 0xB0) != (expectedFanModeBaseByte.Value & 0xB0)))
        {
            RuntimeDiagnosticLog.Write(
                "FAN",
                $"WriteRamFan1p5Table FAILED mode-byte readback: exp1873=0x{expectedFanModeBaseByte.Value:X2} act1873=0x{rb1873:X2} ec1830=0x{rb1830:X2}");
            return (false, "风扇曲线写入后 EC 运行模式位（EC[1873]）回读不匹配，风扇策略未能确认生效。");
        }

        RuntimeDiagnosticLog.Write(
            "FAN",
            $"WriteRamFan1p5Table OK (16pt full-verified) independent={table.IndependentControl} ec1989=0x{rb1989:X2} ec1857=0x{verifyApOem:X2} ec1830=0x{rb1830:X2} ec1798={rb1798} ec1873=0x{rb1873:X2}");
        return (true, string.Empty);
    }

    private bool TryWriteSingleChannelCurve(List<FanCurvePoint> pts, ushort upBase, ushort dnBase, ushort dutyBase, string channel, out string error)
    {
        error = string.Empty;
        if (pts.Count < 16)
        {
            error = $"{channel} count={pts.Count}";
            return false;
        }
        for (int i = 0; i < 16; i++)
        {
            byte upVal = i < 15 ? pts[i + 1].UpTempC : (byte)0xFF;
            if (!_ec.TryWriteByte((ushort)(upBase + i), upVal))
            {
                error = $"{channel} UpT[{i}]@0x{upBase + i:X4}";
                return false;
            }
            if (i < 15 && !_ec.TryWriteByte((ushort)(dnBase + i + 1), pts[i].DownTempC))
            {
                error = $"{channel} DnT[{i}]@0x{dnBase + i + 1:X4}";
                return false;
            }
            byte dutyVal = (byte)Math.Clamp(pts[i].DutyPercent * 2, 0, 200);
            if (!_ec.TryWriteByte((ushort)(dutyBase + i), dutyVal))
            {
                error = $"{channel} Duty[{i}]@0x{dutyBase + i:X4}";
                return false;
            }
        }
        return true;
    }

    private bool TryVerifySingleChannelCurve(List<FanCurvePoint> pts, ushort upBase, ushort dnBase, ushort dutyBase, string channel, out string error)
    {
        error = string.Empty;
        for (int i = 0; i < 16; i++)
        {
            byte expectedUp = i < 15 ? pts[i + 1].UpTempC : (byte)0xFF;
            if (!_ec.TryReadByte((ushort)(upBase + i), out byte actualUp) || actualUp != expectedUp)
            {
                error = $"{channel} UpT[{i}] exp={expectedUp} act={actualUp}";
                return false;
            }
            if (i < 15)
            {
                byte expectedDn = pts[i].DownTempC;
                if (!_ec.TryReadByte((ushort)(dnBase + i + 1), out byte actualDn) || actualDn != expectedDn)
                {
                    error = $"{channel} DnT[{i}] exp={expectedDn} act={actualDn}";
                    return false;
                }
            }
            byte expectedDuty = (byte)Math.Clamp(pts[i].DutyPercent * 2, 0, 200);
            if (!_ec.TryReadByte((ushort)(dutyBase + i), out byte actualDuty) || actualDuty != expectedDuty)
            {
                error = $"{channel} Duty[{i}] exp={expectedDuty} act={actualDuty}";
                return false;
            }
        }
        return true;
    }

    public bool TryReadValidRamFan1p5Table(out FanCurveTable table, bool safetyFloorEnabled = true)
    {
        table = new FanCurveTable();
        if (!_ec.IsAvailable) return false;
        var raw = ReadRamFan1p5Table();
        if (raw is null || raw.CpuPoints.Count < 16 || raw.GpuPoints.Count < 16) return false;
        bool hasMeaningfulData = raw.CpuPoints.Any(p => p.UpTempC > 0 || p.DutyPercent > 0);
        if (!hasMeaningfulData) return false;
        int smoothMs = TryReadSmoothSwitchMs(out int ms) ? ms : 300;
        table = raw with { SmoothSwitchMs = smoothMs, SafetyFloorEnabled = safetyFloorEnabled };
        return true;
    }

    public FanCurveTable? ReadRamFan1p5Table()
    {
        var cpu = new List<FanCurvePoint>(16);
        var gpu = new List<FanCurvePoint>(16);
        for (int i = 0; i < 16; i++)
        {
            byte up = 0;
            if (i > 0 && !_ec.TryReadByte((ushort)(EcRegisterMap.RamFanCpuUpTBase + i - 1), out up)) return null;
            if (!_ec.TryReadByte((ushort)(EcRegisterMap.RamFanCpuDownTBase + (i < 15 ? i + 1 : i)), out byte dn)) return null;
            if (!_ec.TryReadByte((ushort)(EcRegisterMap.RamFanCpuDutyBase + i), out byte duty2)) return null;
            cpu.Add(new FanCurvePoint(i, up, dn, (byte)(duty2 / 2)));
        }
        for (int i = 0; i < 16; i++)
        {
            byte up = 0;
            if (i > 0 && !_ec.TryReadByte((ushort)(EcRegisterMap.RamFanGpuUpTBase + i - 1), out up)) return null;
            if (!_ec.TryReadByte((ushort)(EcRegisterMap.RamFanGpuDownTBase + (i < 15 ? i + 1 : i)), out byte dn)) return null;
            if (!_ec.TryReadByte((ushort)(EcRegisterMap.RamFanGpuDutyBase + i), out byte duty2)) return null;
            gpu.Add(new FanCurvePoint(i, up, dn, (byte)(duty2 / 2)));
        }
        bool independent = _ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989) && (b1989 & 0x80) != 0;
        return new FanCurveTable { IndependentControl = independent, CpuPoints = cpu, GpuPoints = gpu };
    }
}

public sealed class SingleZoneRgbEngine : IDisposable
{
    private readonly IEcTransport _ec;
    private readonly Func<Action, bool>? _backgroundWriteGate;
    private System.Timers.Timer? _manualTimer;
    private int _manualStep;
    private KeyboardLightingSettings _current = new();

    public SingleZoneRgbEngine(IEcTransport ec, Func<Action, bool>? backgroundWriteGate = null)
    {
        _ec = ec;
        _backgroundWriteGate = backgroundWriteGate;
    }

    public void StopManualCycle() => StopManualTimer();

    /// <summary>
    /// Exact 1:1 OEM SingleZone RGB level scaling (0..255 -> 0..50 with OEM white-balance curve).
    /// </summary>
    public static (byte R, byte G, byte B) ConvertRgbToEcLevels(byte r, byte g, byte b)
    {
        if (r == 255 && g == 255 && b == 255) return (50, 40, 40);
        if (r == 255 && g == 0 && b == 80) return (50, 0, 6);
        if (r == 255 && g == 50 && b == 0) return (50, 5, 0);
        if (r == 255 && g == 80 && b == 0) return (50, 10, 0);
        byte lr = (byte)Math.Clamp(r / 5, 0, 50);
        byte lg = (byte)Math.Clamp(g / 5, 0, 50);
        byte lb = (byte)Math.Clamp(b / 5, 0, 50);
        return (lr, lg, lb);
    }

    /// <summary>
    /// Exact 1:1 encoding of EC 1932 (0x078C) power disable (bit 1) and brightness level 0..4 (bits 4..7).
    /// </summary>
    public static byte EncodePowerAndBrightness(byte existing, bool powerOn, int level0to4)
    {
        byte val = (byte)(existing & 0x0D); // preserve bits 0, 2, 3
        if (!powerOn) val |= 0x02;          // bit 1 = disable
        val |= 0x10;                        // bit 4 = brightness latch
        val |= Math.Clamp(level0to4, 0, 4) switch
        {
            1 => 0x20, // bit 5
            2 => 0x40, // bit 6
            3 => 0x60, // bits 5 & 6
            4 => 0x80, // bit 7
            _ => 0x00
        };
        return val;
    }

    public void Apply(KeyboardLightingSettings settings, bool onBattery)
    {
        _current = settings;
        StopManualTimer();

        int activeLevel = onBattery ? settings.DcBrightnessLevel : settings.AcBrightnessLevel;
        _ec.TryReadByte(EcRegisterMap.KbPowerAndBright, out byte reg1932);
        _ec.TryWriteByte(EcRegisterMap.KbPowerAndBright, EncodePowerAndBrightness(reg1932, settings.PowerOn, activeLevel));

        if (!settings.PowerOn)
        {
            SetRainbowBit(false);
            SetBreathingIndex(0);
            return;
        }

        switch (settings.Effect)
        {
            case KeyboardEffectMode.Rainbow:
                SetBreathingIndex(0);
                _ec.TryWriteByte(EcRegisterMap.RgbLevelR, 0);
                _ec.TryWriteByte(EcRegisterMap.RgbLevelG, 0);
                _ec.TryWriteByte(EcRegisterMap.RgbLevelB, 0);
                SetRainbowBit(true);
                break;

            case KeyboardEffectMode.Breathing:
                SetRainbowBit(false);
                SetBreathingIndex(Math.Clamp(settings.BreathingColorIndex, 1, 4));
                break;

            case KeyboardEffectMode.ManualCycle:
                SetRainbowBit(false);
                SetBreathingIndex(0);
                StartManualTimer(settings);
                break;

            default: // Static
                SetRainbowBit(false);
                SetBreathingIndex(0);
                WriteStaticRgb(settings.Red, settings.Green, settings.Blue);
                break;
        }
    }

    public static (byte R, byte G, byte B) ConvertEcLevelsToRgb(byte lr, byte lg, byte lb)
    {
        if (lr == 50 && lg == 40 && lb == 40) return (255, 255, 255);
        if (lr == 50 && lg == 0 && lb == 6) return (255, 0, 80);
        if (lr == 50 && lg == 5 && lb == 0) return (255, 50, 0);
        if (lr == 50 && lg == 10 && lb == 0) return (255, 80, 0);
        static byte Scale(byte level) => (byte)Math.Clamp((int)Math.Round(Math.Clamp((int)level, 0, 50) * 255.0 / 50.0), 0, 255);
        return (Scale(lr), Scale(lg), Scale(lb));
    }

    public bool TryReadFullHardwareState(KeyboardLightingSettings fallback, bool onBattery, out KeyboardLightingSettings settings)
    {
        settings = fallback;
        if (!TryReadHardwareState(out bool powerOn, out int brightnessLevel)) return false;

        bool rainbow = _ec.TryReadByte(EcRegisterMap.TriggerByte, out byte trig) && (trig & 0x80) != 0;
        int breathIdx = _ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989) ? (b1989 & 0x07) : 0;

        byte red = fallback.Red;
        byte green = fallback.Green;
        byte blue = fallback.Blue;
        if (_ec.TryReadByte(EcRegisterMap.RgbLevelR, out byte lr) &&
            _ec.TryReadByte(EcRegisterMap.RgbLevelG, out byte lg) &&
            _ec.TryReadByte(EcRegisterMap.RgbLevelB, out byte lb) &&
            lr <= 50 && lg <= 50 && lb <= 50 &&
            (lr > 0 || lg > 0 || lb > 0))
        {
            (red, green, blue) = ConvertEcLevelsToRgb(lr, lg, lb);
        }

        KeyboardEffectMode effect = rainbow
            ? KeyboardEffectMode.Rainbow
            : breathIdx is >= 1 and <= 4
                ? KeyboardEffectMode.Breathing
                : (fallback.Effect == KeyboardEffectMode.ManualCycle && _manualTimer is not null)
                    ? KeyboardEffectMode.ManualCycle
                    : KeyboardEffectMode.Static;

        settings = fallback with
        {
            ReadStatus = HardwareItemStatus.Available,
            PowerOn = powerOn,
            Effect = effect,
            Red = red,
            Green = green,
            Blue = blue,
            AcBrightnessLevel = onBattery ? fallback.AcBrightnessLevel : brightnessLevel,
            DcBrightnessLevel = onBattery ? brightnessLevel : fallback.DcBrightnessLevel,
            BreathingColorIndex = breathIdx is >= 1 and <= 4 ? breathIdx : fallback.BreathingColorIndex
        };
        return true;
    }

    public bool TryReadHardwareState(out bool powerOn, out int brightnessLevel)
    {
        powerOn = _current.PowerOn;
        brightnessLevel = _current.AcBrightnessLevel;
        if (!_ec.TryReadByte(EcRegisterMap.KbPowerAndBright, out byte reg)) return false;
        powerOn = (reg & 0x02) == 0;
        byte bBits = (byte)(reg & 0xE0);
        brightnessLevel = bBits switch
        {
            0x20 => 1,
            0x40 => 2,
            0x60 => 3,
            0x80 => 4,
            _ => 0
        };
        return true;
    }

    public void SetTemporarySleepOff(bool sleepOff)
    {
        if (!_current.PowerOn) return;
        _ec.TryReadByte(EcRegisterMap.KbPowerAndBright, out byte reg);
        reg = sleepOff ? (byte)(reg | 0x02) : (byte)(reg & ~0x02);
        _ec.TryWriteByte(EcRegisterMap.KbPowerAndBright, reg);
    }

    private void WriteStaticRgb(byte r, byte g, byte b)
    {
        var (lr, lg, lb) = ConvertRgbToEcLevels(r, g, b);
        _ec.TryWriteByte(EcRegisterMap.RgbLevelR, lr);
        _ec.TryWriteByte(EcRegisterMap.RgbLevelG, lg);
        _ec.TryWriteByte(EcRegisterMap.RgbLevelB, lb);
        if (_ec.TryReadByte(EcRegisterMap.TriggerByte, out byte trig))
        {
            _ec.TryWriteByte(EcRegisterMap.TriggerByte, (byte)(trig | 0x20)); // bit 5 = latch RGB
        }
    }

    private void SetRainbowBit(bool enable)
    {
        if (_ec.TryReadByte(EcRegisterMap.TriggerByte, out byte trig))
        {
            trig = enable ? (byte)(trig | 0x80) : (byte)(trig & 0x7F);
            _ec.TryWriteByte(EcRegisterMap.TriggerByte, trig);
        }
    }

    private void SetBreathingIndex(int idx)
    {
        if (_ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989))
        {
            b1989 = (byte)((b1989 & 0xF8) | (idx & 0x07));
            _ec.TryWriteByte(EcRegisterMap.ApOemByte5, b1989);
        }
    }

    private void StartManualTimer(KeyboardLightingSettings settings)
    {
        var colors = settings.ManualHexColors.Count > 0 ? settings.ManualHexColors : new List<string> { "#32DBBE", "#38BDF8", "#A78BFA" };
        int intervalMs = Math.Clamp(settings.ManualIntervalSeconds, 2, 30) * 1000;
        _manualStep = 0;
        ApplyHex(colors[0]);
        _manualTimer = new System.Timers.Timer(intervalMs) { AutoReset = true };
        _manualTimer.Elapsed += (_, _) =>
        {
            _manualStep = (_manualStep + 1) % colors.Count;
            string nextHex = colors[_manualStep];
            if (_backgroundWriteGate is not null)
            {
                if (!_backgroundWriteGate(() => ApplyHex(nextHex)))
                    StopManualTimer();
                return;
            }
            ApplyHex(nextHex);
        };
        _manualTimer.Start();
    }

    private void ApplyHex(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            WriteStaticRgb(r, g, b);
        }
    }

    private void StopManualTimer()
    {
        if (_manualTimer is null) return;
        _manualTimer.Stop();
        _manualTimer.Dispose();
        _manualTimer = null;
    }

    public void Dispose() => StopManualTimer();
}

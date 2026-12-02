using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public sealed class PerformanceEngine
{
    private readonly IEcTransport _ec;
    private readonly IUefiTransport _uefi;
    private const int DefaultGpuBaseTgp = 115;

    public static readonly byte[] DefaultTempSteps = { 0, 50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 97, 99, 101, 103, 105 };
    public bool NvControlReady { get; }

    public PerformanceEngine(IEcTransport ec, IUefiTransport uefi)
    {
        _ec = ec;
        _uefi = uefi;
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
            GpuConfigurableTgpWatts = 65, GpuDynamicBoostWatts = 0, GpuTempLimitC = 80,
            WhisperModeEnabled = true, WhisperTargetFps = 40, FanCurve = CreateDefaultCurve(OperatingMode.Office)
        },
        OperatingMode.Turbo => new PerformanceSettings
        {
            Mode = OperatingMode.Turbo, CpuPl1Watts = 140, CpuPl2Watts = 165, CpuPl4Watts = 250,
            CpuTccOffsetC = 5, CpuVoltageOffsetMv = 0, GpuCoreClockOffsetMhz = 100, GpuMemClockOffsetMhz = 500,
            GpuConfigurableTgpWatts = 115, GpuDynamicBoostWatts = 25, GpuTempLimitC = 87,
            WhisperModeEnabled = false, WhisperTargetFps = 60, FanCurve = CreateDefaultCurve(OperatingMode.Turbo)
        },
        OperatingMode.Custom => new PerformanceSettings
        {
            Mode = OperatingMode.Custom, CpuPl1Watts = 110, CpuPl2Watts = 145, CpuPl4Watts = 240,
            CpuTccOffsetC = 8, CpuVoltageOffsetMv = -40, GpuCoreClockOffsetMhz = 80, GpuMemClockOffsetMhz = 400,
            GpuConfigurableTgpWatts = 115, GpuDynamicBoostWatts = 25, GpuTempLimitC = 85,
            WhisperModeEnabled = false, WhisperTargetFps = 60, FanCurve = CreateDefaultCurve(OperatingMode.Custom)
        },
        _ => new PerformanceSettings
        {
            Mode = OperatingMode.Balanced, CpuPl1Watts = 75, CpuPl2Watts = 75, CpuPl4Watts = 200,
            CpuTccOffsetC = 5, CpuVoltageOffsetMv = 0, GpuCoreClockOffsetMhz = 0, GpuMemClockOffsetMhz = 0,
            GpuConfigurableTgpWatts = 115, GpuDynamicBoostWatts = 15, GpuTempLimitC = 85,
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

    public bool TryReadCpuTccOffset(out int tccOffsetC)
    {
        tccOffsetC = 5;
        if (!_ec.IsAvailable || !_ec.TryReadByte(EcRegisterMap.CpuTccOffset, out byte raw)) return false;
        if (raw == 0 || raw == 0xFF) return false;
        tccOffsetC = Math.Clamp(raw & 0x7F, 0, 30);
        return true;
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
        int effectiveBase = baseTgpWatts is >= 35 and <= 200 ? baseTgpWatts : DefaultGpuBaseTgp;
        int effectiveMax = Math.Max(effectiveBase, maxTgpWatts is >= 35 and <= 250 ? maxTgpWatts : Math.Max(effectiveBase, 140));
        configurableTgpWatts = effectiveBase;
        dynamicBoostWatts = 0;
        if (!_ec.IsAvailable || !_ec.TryReadByte(EcRegisterMap.GpuCtgpDbCtrl, out byte ctrl)) return false;

        _ec.TryReadByte(EcRegisterMap.GpuCtgpDelta, out byte delta);
        _ec.TryReadByte(EcRegisterMap.GpuDbMaxBoost, out byte dbMax);

        bool ctgpEnabled = (ctrl & 0x04) != 0;
        if (ctgpEnabled && delta <= 120)
        {
            configurableTgpWatts = Math.Clamp(effectiveBase + delta, Math.Min(35, effectiveBase), effectiveMax);
        }

        bool dbEnabled = (ctrl & 0x02) != 0;
        dynamicBoostWatts = dbEnabled ? Math.Clamp((int)dbMax, 0, 25) : 0;
        return true;
    }

    public (int OfficePl1, int BalancedPl1, int TurboPl1, int MaxPl1, int MaxPl2) ReadFactoryPowerMetadata()
    {
        int officePl1 = TryReadFactoryPowerLimits(OperatingMode.Office, out int o1, out _, out _) ? o1 : 45;
        int balPl1 = TryReadFactoryPowerLimits(OperatingMode.Balanced, out int b1, out int b2, out _) ? b1 : 75;
        int turboPl1 = TryReadFactoryPowerLimits(OperatingMode.Turbo, out int t1, out int t2, out _) ? t1 : 140;
        int turboPl2 = t2 > 0 ? t2 : Math.Max(165, b2);

        int maxPl1 = Math.Clamp(Math.Max(140, Math.Max(turboPl1, balPl1)), 140, 200);
        int maxPl2 = Math.Clamp(Math.Max(165, Math.Max(maxPl1, turboPl2)), maxPl1, 220);
        return (officePl1, balPl1, turboPl1, maxPl1, maxPl2);
    }

    public PerformanceSettings CreatePresetForHardware(OperatingMode mode)
    {
        var preset = CreatePreset(mode);
        var meta = ReadFactoryPowerMetadata();
        preset = preset with
        {
            OfficeDefaultPl1Watts = meta.OfficePl1,
            BalancedDefaultPl1Watts = meta.BalancedPl1,
            TurboDefaultPl1Watts = meta.TurboPl1,
            CpuPl1MaxWatts = meta.MaxPl1,
            CpuPl2MaxWatts = meta.MaxPl2
        };

        if (!TryReadFactoryPowerLimits(mode, out int pl1, out int pl2, out int pl4))
            return preset;

        return preset with
        {
            CpuPl1Watts = pl1,
            CpuPl2Watts = pl2,
            CpuPl4Watts = pl4
        };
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
    /// Balanced = 0x00, Office = 0xA0, Turbo/Custom = 0x10; FanBoost adds bit 6 (0x40).
    /// </summary>
    public byte EncodeFanModeByte(OperatingMode mode, bool fanBoost)
    {
        byte val = mode switch
        {
            OperatingMode.Office => 0xA0,
            OperatingMode.Turbo or OperatingMode.Custom => 0x10,
            _ => 0x00
        };
        if (fanBoost) val |= 0x40;
        return val;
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
        bool writeCpuVoltageOffset = true)
    {
        // 0. Assert OEM ApExist flag (EC 1857 bit 0) so EC honors host RAM Fan 1.5 table & AP tuning
        EnsureApExistEnabled();

        // 1. Custom mode flag EC 1798 (65=Custom, 64=Normal)
        _ec.TryWriteByte(EcRegisterMap.ApBiosControl, settings.Mode == OperatingMode.Custom ? (byte)65 : (byte)64);

        // 2. EC 1873 mode & fan boost
        _ec.TryWriteByte(EcRegisterMap.FanModeControl, EncodeFanModeByte(settings.Mode, settings.FanBoostEnabled));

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

        // 4..7. CPU power limits, GPU cTGP/DB & NVAPI
        ApplyPowerAndGpuRegisters(settings, onBattery);

        // 5. Fan switch smooth speed (EC 1927) & 8. Complete RAM Fan 1.5 16-point curves with read-back check
        var verify = ApplyFanCurveOnly(settings.FanCurve);

        // 9. Persist PowerMode & CPU Voltage Offset in UEFI NVRAM if available
        WriteUefiPowerAndVoltage(settings, onBattery, writePowerMode: true, writeCpuVoltageOffset: writeCpuVoltageOffset);
        return verify;
    }

    /// <summary>
    /// Isolated same-mode update: WhisperMode 2.0 only (zero EC / UEFI overhead).
    /// </summary>
    public void ApplyWhisperModeOnly(PerformanceSettings settings)
    {
        try
        {
            int wmSetting = settings.WhisperTargetFps <= 30 ? 0 : settings.WhisperTargetFps <= 40 ? 1 : 2;
            NativeBridge.McNvSetWhisperMode(settings.WhisperModeEnabled ? 1 : 0, wmSetting, settings.WhisperTargetFps);
        }
        catch { }
    }

    /// <summary>
    /// Isolated same-mode update: asserts ApExist, writes smooth-switch rate + complete 2-channel RAM Fan 1.5 table,
    /// and verifies read-back on key EC registers.
    /// </summary>
    public (bool Verified, string Warning) ApplyFanCurveOnly(FanCurveTable fanCurve)
    {
        EnsureApExistEnabled();
        int steps100ms = Math.Clamp(fanCurve.SmoothSwitchMs / 100, 1, 127);
        _ec.TryWriteByte(EcRegisterMap.FanSwitchSpeed100ms, (byte)(steps100ms | 0x80));
        return WriteRamFan1p5TableVerified(fanCurve);
    }

    /// <summary>
    /// Isolated same-mode update: CPU PL/TCC, GPU cTGP/DB, NVAPI OC/Thermal/Whisper &amp; UEFI voltage
    /// without rewriting an unchanged RAM Fan 1.5 curve table.
    /// </summary>
    public void ApplyPowerAndGpuTuningOnly(PerformanceSettings settings, bool onBattery, bool voltageChanged, bool writeCpuVoltageOffset = true)
    {
        EnsureApExistEnabled();
        ApplyPowerAndGpuRegisters(settings, onBattery);
        if (voltageChanged && writeCpuVoltageOffset)
            WriteUefiPowerAndVoltage(settings, onBattery, writePowerMode: false, writeCpuVoltageOffset: true);
    }

    private void ApplyPowerAndGpuRegisters(PerformanceSettings settings, bool onBattery)
    {
        // CPU PL1 / PL2 / PL4 & TCC offset
        var (pl1, pl2, pl4) = SafetyGuardrails.SanitizePowerLimits(
            settings.CpuPl1Watts,
            settings.CpuPl2Watts,
            settings.CpuPl4Watts,
            Math.Max(140, settings.CpuPl1MaxWatts),
            Math.Max(165, settings.CpuPl2MaxWatts));
        if (onBattery)
        {
            pl1 = Math.Min(pl1, 45);
            pl2 = Math.Min(pl2, 55);
        }
        _ec.TryWriteByte(EcRegisterMap.Pl1Setting, (byte)pl1);
        _ec.TryWriteByte(EcRegisterMap.Pl2Setting, (byte)pl2);
        _ec.TryWriteByte(EcRegisterMap.Pl4Setting, (byte)pl4);
        _ec.TryWriteByte(EcRegisterMap.CpuTccOffset, (byte)(Math.Clamp(settings.CpuTccOffsetC, 0, 30) | 0x80));

        // GPU cTGP & Dynamic Boost (EC 1859..1862)
        if (_ec.TryReadByte(EcRegisterMap.GpuCtgpDbCtrl, out byte b1859))
        {
            bool allowDb = !onBattery && settings.GpuDynamicBoostWatts > 0;
            b1859 = (byte)((b1859 & 0xF8) | 0x04 | (allowDb ? 0x03 : 0x01));
            _ec.TryWriteByte(EcRegisterMap.GpuCtgpDbCtrl, b1859);
        }
        int baseTgp = settings.GpuBaseTgpWatts is >= 35 and <= 200 ? settings.GpuBaseTgpWatts : DefaultGpuBaseTgp;
        byte ctgpDelta = (byte)Math.Clamp(settings.GpuConfigurableTgpWatts - baseTgp, 0, 80);
        _ec.TryWriteByte(EcRegisterMap.GpuCtgpDelta, ctgpDelta);
        _ec.TryWriteByte(EcRegisterMap.GpuDbTotalPower, 255);
        _ec.TryWriteByte(EcRegisterMap.GpuDbMaxBoost, (byte)(onBattery ? 0 : Math.Clamp(settings.GpuDynamicBoostWatts, 0, 25)));

        // NVAPI Core/Mem OC, Thermal Limit & WhisperMode 2.0
        try
        {
            int coreOc = onBattery ? 0 : Math.Clamp(settings.GpuCoreClockOffsetMhz, 0, 250);
            int memOc  = onBattery ? 0 : Math.Clamp(settings.GpuMemClockOffsetMhz, -2000, 2000);
            NativeBridge.McNvSetCoreClockOffset(coreOc);
            NativeBridge.McNvSetMemClockOffset(memOc);
            NativeBridge.McNvSetThermalLimit(Math.Clamp(settings.GpuTempLimitC, 75, 87));
            int wmSetting = settings.WhisperTargetFps <= 30 ? 0 : settings.WhisperTargetFps <= 40 ? 1 : 2;
            NativeBridge.McNvSetWhisperMode(settings.WhisperModeEnabled ? 1 : 0, wmSetting, settings.WhisperTargetFps);
        }
        catch { }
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
        return _ec.TryWriteByte(EcRegisterMap.FanModeControl, EncodeFanModeByte(currentMode, enabled));
    }

    public bool TryReadCurrentModeAndBoost(out OperatingMode mode, out bool fanBoost)
    {
        mode = OperatingMode.Balanced;
        fanBoost = false;
        if (!_ec.TryReadByte(EcRegisterMap.FanModeControl, out byte raw)) return false;
        var decoded = DecodeFanModeByte(raw);
        mode = decoded.Mode;
        fanBoost = decoded.FanBoost;
        if (_ec.TryReadByte(EcRegisterMap.ApBiosControl, out byte customByte) && customByte == 65)
            mode = OperatingMode.Custom;
        return true;
    }

    /// <summary>
    /// Exact 1:1 implementation of FanTable_Manager1p5.SetEcFanTable (EC 3840..3935, Duty * 2).
    /// Asserts EC[1857] bit 0 (ApExist) first so the EC activates the RAM Fan 1.5 table.
    /// </summary>
    public void WriteRamFan1p5Table(FanCurveTable table) => _ = WriteRamFan1p5TableVerified(table);

    public (bool Verified, string Warning) WriteRamFan1p5TableVerified(FanCurveTable table)
    {
        if (!_ec.IsAvailable)
        {
            return (false, "EC 硬件通道未就绪，风扇曲线未写入。");
        }

        EnsureApExistEnabled();

        var cpu = SafetyGuardrails.SanitizeFanCurve(table.CpuPoints, table.SafetyFloorEnabled);
        var gpu = table.IndependentControl
            ? SafetyGuardrails.SanitizeFanCurve(table.GpuPoints, table.SafetyFloorEnabled)
            : cpu;

        // EC 1989 bit 7 = FanControlRespective (independent CPU/GPU control)
        if (_ec.TryReadByte(EcRegisterMap.ApOemByte5, out byte b1989))
        {
            b1989 = (byte)((b1989 & 0x7F) | (table.IndependentControl ? 0x80 : 0x00));
            _ec.TryWriteByte(EcRegisterMap.ApOemByte5, b1989);
        }

        WriteSingleChannelCurve(cpu, EcRegisterMap.RamFanCpuUpTBase, EcRegisterMap.RamFanCpuDownTBase, EcRegisterMap.RamFanCpuDutyBase);
        WriteSingleChannelCurve(gpu, EcRegisterMap.RamFanGpuUpTBase, EcRegisterMap.RamFanGpuDownTBase, EcRegisterMap.RamFanGpuDutyBase);

        // Lightweight read-back verification: ApExist bit + sample points [0], [6], [10]
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte, out byte verifyApOem) || (verifyApOem & 0x01) == 0)
        {
            return (false, "EC 未接受软件风扇接管标志（ApExist=0），风扇曲线可能未生效。");
        }

        if (cpu.Count >= 11 && gpu.Count >= 11)
        {
            int[] sampleIndices = { 0, 6, 10 };
            foreach (int idx in sampleIndices)
            {
                byte expectedCpu = (byte)Math.Clamp(cpu[idx].DutyPercent * 2, 0, 200);
                byte expectedGpu = (byte)Math.Clamp(gpu[idx].DutyPercent * 2, 0, 200);
                if (!_ec.TryReadByte((ushort)(EcRegisterMap.RamFanCpuDutyBase + idx), out byte actualCpu) ||
                    Math.Abs(actualCpu - expectedCpu) > 2 ||
                    !_ec.TryReadByte((ushort)(EcRegisterMap.RamFanGpuDutyBase + idx), out byte actualGpu) ||
                    Math.Abs(actualGpu - expectedGpu) > 2)
                {
                    return (false, "风扇曲线写入后 EC 回读不一致，当前固件可能暂未放行自定义风扇表。");
                }
            }
        }

        return (true, string.Empty);
    }

    private void WriteSingleChannelCurve(List<FanCurvePoint> pts, ushort upBase, ushort dnBase, ushort dutyBase)
    {
        if (pts.Count < 16) return;
        for (int i = 0; i < 16; i++)
        {
            _ec.TryWriteByte((ushort)(upBase + i), i < 15 ? pts[i + 1].UpTempC : (byte)0xFF);
            if (i < 15) _ec.TryWriteByte((ushort)(dnBase + i + 1), pts[i].DownTempC);
            _ec.TryWriteByte((ushort)(dutyBase + i), (byte)Math.Clamp(pts[i].DutyPercent * 2, 0, 200));
        }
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
    private System.Timers.Timer? _manualTimer;
    private int _manualStep;
    private KeyboardLightingSettings _current = new();

    public SingleZoneRgbEngine(IEcTransport ec) => _ec = ec;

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
            ApplyHex(colors[_manualStep]);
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

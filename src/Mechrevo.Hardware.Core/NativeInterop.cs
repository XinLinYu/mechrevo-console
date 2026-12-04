using System.Runtime.InteropServices;

namespace Mechrevo.Hardware.Core;

public static class EcRegisterMap
{
    // Identification & Capability
    public const ushort SystemId             = 1110;
    public const ushort AdapterWattInfo      = 1183; // & 0x78 -> watt code; bit 1 = Turbo support
    public const ushort ProjectId            = 1856;
    public const ushort ApOemByte            = 1857; // bit 0 = ApExist; Fan alert
    public const ushort SupportByte5         = 1858; // bit 5 = Type-C priority support
    public const ushort BiosProjectId        = 1868;
    public const ushort BiosOemByte          = 1870; // bit 4 = FnKey lock
    public const ushort SupportByte1         = 1893;
    public const ushort SupportByte2         = 1894; // bit 2 = SingleZone EC RGB; bit 4 = ChinaMode
    public const ushort TriggerByte          = 1895; // bit 0 = WinKey trigger; bit 4 = USB Charger; bit 5 = RGB apply; bit 7 = Rainbow
    public const ushort StatusByte           = 1896; // bit 0 = WinKey lock status
    public const ushort BiosOemByte2         = 1922; // bit 1 = Qkey; bit 4 = default mode
    public const ushort SupportByte6         = 1934; // bit 4 = RGBLB; bit 5 = SingleZone power; bit 6 = RamFan 1.5
    public const ushort BiosOemByte8         = 1994; // bit 0 = 6-bit ID; bit 3 = AntiOC

    // Performance, Fan Mode & Power Limits
    public const ushort ApBiosControl        = 1798; // 65 = HWOC/Custom mode ON; 64 = OFF
    public const ushort AcRecoveryEc         = 1830; // bit 3 = AC Recovery (EC fallback); bit 7 (0x80) = RAM Fan 1.5 Custom mode active
    public const ushort ApOemByte10CustomLight = 1831; // 0x0727: OEM 5.56 Custom Light / E-Shutter / PL4 double flag (shared register)
    public const ushort ApOemByteB           = 1832; // 0x0728: OEM 5.56 AP OEM Byte B
    public const ushort GamingPl1Default     = 1840;
    public const ushort GamingPl2Default     = 1841;
    public const ushort GamingPl4Default     = 1842;
    public const ushort OfficePl1Default     = 1844;
    public const ushort OfficePl2Default     = 1845;
    public const ushort OfficePl4Default     = 1846;
    public const ushort TurboPl1Default      = 1959;
    public const ushort TurboPl2Default      = 1960;
    public const ushort TurboPl4Default      = 1961;

    public const ushort GpuCtgpDbCtrl        = 1859; // bit 0 = DB func enable, bit 1 = DB switch, bit 2 = cTGP enable
    public const ushort GpuCtgpDelta         = 1860; // cTGP - DefaultTGP
    public const ushort GpuDbTotalPower      = 1861;
    public const ushort GpuDbMaxBoost        = 1862; // 0..25W

    public const ushort FanModeControl       = 1873; // 0x0751: 0x00=Balanced, 0xA0=Office, 0x10=Turbo; bit 6 (0x40)=FanBoost
    public const ushort CpuVrmCurrentLimit   = 1875; // 0x0753: AMD VRM current limit (65A when AC & SPL/SPPT >= 75W)
    public const ushort CpuVrmMaxCurrentLimit = 1876; // 0x0754: AMD VRM max current limit (120A)
    public const ushort CpuFanDutyX2         = 1883; // value / 2 = duty %
    public const ushort GpuFanDutyX2         = 1884; // value / 2 = duty %
    public const ushort CpuFanRpmHigh        = 1124;
    public const ushort CpuFanRpmLow         = 1125;
    public const ushort GpuFanRpmLow         = 1131;
    public const ushort GpuFanRpmHigh        = 1132;

    public const ushort Pl1Setting           = 1923;
    public const ushort Pl2Setting           = 1924;
    public const ushort Pl4Setting           = 1925;
    public const ushort CpuTccOffset         = 1926; // Intel: offset | 0x80; AMD: targetTempC | 0x80
    public const ushort FanSwitchSpeed100ms  = 1927; // (ms/100) | 0x80
    public const ushort GpuDStateSetting     = 1931;

    public const ushort ApOemByte3           = 1957; // bits 0..1 LED, bit 2 quiet, bit 3 safety, bit 4 overboost, bit 7 high power
    public const ushort ApOemByte4           = 1958; // bit 3 TP LED, bits 4..5 BatteryHealth, bit 6 TP disable
    public const ushort ApOemByte5           = 1989; // bits 0..2 RGB breathing, bit 4 skip safety, bits 5..6 Whisper, bit 7 FanRespective
    public const ushort ApOemByte6           = 1990; // bits 0..1 Whisper state
    public const ushort EcDefaultMode        = 2024; // 0x07E8: OEM 5.56 EC default mode
    public const ushort PowerLightLedPwm     = 2040; // 0x07F8: OEM 5.56 Power/Mode LED PWM

    // SingleZone RGB Keyboard
    public const ushort RgbLevelR            = 1897; // 0..50
    public const ushort RgbLevelG            = 1898; // 0..50
    public const ushort RgbLevelB            = 1899; // 0..50
    public const ushort RgbDefaultR          = 1900;
    public const ushort RgbDefaultG          = 1901;
    public const ushort RgbDefaultB          = 1902;
    public const ushort KbPowerAndBright     = 1932; // bit 1 = disable, bit 4 = latch, bits 5..7 = brightness 0..4

    // Battery Protection 2 & Telemetry
    public const ushort BatteryAlert         = 1172;
    public const ushort BatteryTemp          = 1186;
    public const ushort BatteryCycleLow      = 1190;
    public const ushort BatteryCycleHigh     = 1191;
    public const ushort BatteryRsoc          = 1195;
    public const ushort BatteryChargeLimitUp = 1977; // bits 0..6 (0 == 100%)
    public const ushort BatteryChargeLimitDn = 2000; // bits 0..6 (1..95, 0 == 95%)

    // RAM Fan 1.5 Table (16 entries each; Duty stored as Duty * 2)
    public const ushort RamFanCpuUpTBase     = 3840;
    public const ushort RamFanCpuDownTBase   = 3856;
    public const ushort RamFanCpuDutyBase    = 3872;
    public const ushort RamFanGpuUpTBase     = 3888;
    public const ushort RamFanGpuDownTBase   = 3904;
    public const ushort RamFanGpuDutyBase    = 3920;
    public const ushort RamFanStatus1        = 3933;
    public const ushort RamFanStatus2        = 3934;
    public const ushort RamFanCtrl           = 3935;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct NativeBatteryInfo
{
    public int Valid;
    public int DesignCapacityMwh;
    public int FullChargedCapacityMwh;
    public int RemainingCapacityMwh;
    public int VoltageMv;
    public int RateMw;
    public int CycleCount;
    public int PowerState;
}

[StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Ansi)]
public struct NativeNvGpuTelemetry
{
    public int Valid;
    public int GpuCount;
    public int TemperatureC;
    public int UtilizationPercent;
    public int CoreClockMhz;
    public int MemClockMhz;
    public int PState;
    public int PhysicalVramMb;
    public int PowerWattsTenths;
    public int ThermalLimitDefaultC;
    public int ThermalLimitMinC;
    public int ThermalLimitMaxC;
    public int WhisperModeSupported;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string GpuName;
}

internal static class NativeBridge
{
    private const string DllName = "Mechrevo.Hardware.Native.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McAcpiIsAvailable();

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McAcpiReadEc(ushort addr, out byte value);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McAcpiWriteEc(ushort addr, byte value);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McAcpiReadSmartApc(byte offset, [Out] byte[] outBuf);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McUefiEnablePrivilege();

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McUefiReadUniwillVar([Out] byte[] buffer, int bufferSize, out int bytesRead);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McUefiReadUniwillVarEx([Out] byte[] buffer, int bufferSize, out int bytesRead, out uint lastError);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int McUefiReadVariableByGuid(string name, string guid, [Out] byte[] buffer, int bufferSize, out int bytesRead, out uint lastError);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McUefiWriteUniwillVar([In] byte[] buffer, int bufferSize);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int McUefiWriteVariableByGuid(string name, string guid, [In] byte[] buffer, int bufferSize);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McBatteryQuery(out NativeBatteryInfo info);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int McNvInit(string oemGpuDllPath);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvQueryTelemetry(out NativeNvGpuTelemetry telemetry);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvSetCoreClockOffset(int offsetMhz);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvSetMemClockOffset(int offsetMhz);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvSetThermalLimit(int tempC);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvGetThermalLimit(out int currentTempC);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvSetWhisperMode(int enabled, int setting, int minFps);

    [DllImport(DllName, CallingConvention = CallingConvention.StdCall)]
    public static extern int McNvSetWhisperModeEx(int enabled, int setting, int minFps, int prevEnabled, int prevSetting, int prevMinFps);
}

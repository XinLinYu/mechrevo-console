using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Mechrevo.Contracts;
using Microsoft.Win32;
using Windows.Devices.Radios;

namespace Mechrevo.Hardware.Core;

public enum LivePowerSourceState
{
    AcOnline = 0,
    OnBattery = 1,
    Unknown = 2
}

public sealed class BatteryEngine
{
    private readonly IEcTransport _ec;

    public BatteryEngine(IEcTransport ec) => _ec = ec;

    /// <summary>
    /// Exact 1:1 implementation of BatteryProtection2.cs:
    /// EC 1958 bits 4..5: 00 = High(100%), 10(bit4=1) = Middle(80%), 01(bit5=1) = Low(60%).
    /// EC 1977 bits 0..6: Charge Up Limit (0 == 100%).
    /// EC 2000 bits 0..6: Charge Down Limit (1..95, 0 == 95%).
    /// </summary>
    public static byte EncodeHealthByte(byte existing, BatteryHealthMode mode)
    {
        byte cleared = (byte)(existing & ~0x30);
        return mode switch
        {
            BatteryHealthMode.Balanced80 => (byte)(cleared | 0x10),
            BatteryHealthMode.Healthy60  => (byte)(cleared | 0x20),
            _                            => cleared
        };
    }

    public static byte EncodeChargeUpLimit(byte existing, int limitPercent)
    {
        int clamped = Math.Clamp(limitPercent, 50, 100);
        byte hiBit = (byte)(existing & 0x80);
        return clamped == 100 ? hiBit : (byte)(hiBit | clamped);
    }

    public static byte EncodeChargeDownLimit(byte existing, int limitPercent)
    {
        int clamped = Math.Clamp(limitPercent, 40, 95);
        byte hiBit = (byte)(existing & 0x80);
        return (byte)(hiBit | clamped);
    }

    public bool Apply(BatterySettings settings)
    {
        if (!_ec.IsAvailable) return false;
        bool ok = true;
        _ec.TryReadByte(EcRegisterMap.ApOemByte4, out byte b1958);
        ok &= _ec.TryWriteByte(EcRegisterMap.ApOemByte4, EncodeHealthByte(b1958, settings.HealthMode));

        int up = settings.HealthMode switch
        {
            BatteryHealthMode.Performance100 => 100,
            BatteryHealthMode.Balanced80     => 80,
            BatteryHealthMode.Healthy60      => 60,
            _                                => Math.Clamp(settings.ChargeUpLimitPercent, 50, 100)
        };
        int down = Math.Clamp(Math.Min(settings.ChargeDownLimitPercent, up - 5), 40, 95);

        _ec.TryReadByte(EcRegisterMap.BatteryChargeLimitUp, out byte b1977);
        ok &= _ec.TryWriteByte(EcRegisterMap.BatteryChargeLimitUp, EncodeChargeUpLimit(b1977, up));

        _ec.TryReadByte(EcRegisterMap.BatteryChargeLimitDn, out byte b2000);
        ok &= _ec.TryWriteByte(EcRegisterMap.BatteryChargeLimitDn, EncodeChargeDownLimit(b2000, down));
        return ok;
    }

    public bool TryReadHardwareSettings(out BatterySettings settings)
    {
        settings = new BatterySettings { ReadStatus = HardwareItemStatus.UnavailableRetryable };
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte4, out byte b1958)) return false;
        int modeBits = b1958 & 0x30;
        var mode = modeBits switch
        {
            0x10 => BatteryHealthMode.Balanced80,
            0x20 => BatteryHealthMode.Healthy60,
            _ => BatteryHealthMode.Performance100
        };
        int up = mode switch
        {
            BatteryHealthMode.Balanced80 => 80,
            BatteryHealthMode.Healthy60 => 60,
            _ => 100
        };
        int dn = mode switch
        {
            BatteryHealthMode.Balanced80 => 70,
            BatteryHealthMode.Healthy60 => 50,
            _ => 95
        };
        if (_ec.TryReadByte(EcRegisterMap.BatteryChargeLimitUp, out byte b1977))
        {
            int rawUp = b1977 & 0x7F;
            if (rawUp > 0)
            {
                up = Math.Clamp(rawUp, 50, 100);
                if (up != 100 && up != 80 && up != 60) mode = BatteryHealthMode.Custom;
            }
        }
        if (_ec.TryReadByte(EcRegisterMap.BatteryChargeLimitDn, out byte b2000))
        {
            int rawDn = b2000 & 0x7F;
            if (rawDn > 0)
            {
                dn = Math.Clamp(rawDn, 40, 95);
            }
        }
        settings = new BatterySettings
        {
            ReadStatus = HardwareItemStatus.Available,
            HealthMode = mode,
            ChargeUpLimitPercent = up,
            ChargeDownLimitPercent = Math.Min(dn, Math.Max(40, up - 5))
        };
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    /// <summary>
    /// Fast, zero-privilege, non-cached OS power source query via Win32 GetSystemPowerStatus.
    /// Returns Unknown (never silently AcOnline) when the API fails or reports ACLineStatus == 255.
    /// </summary>
    public static LivePowerSourceState ReadLivePowerSource()
    {
        try
        {
            if (GetSystemPowerStatus(out var sps))
            {
                if (sps.ACLineStatus == 1) return LivePowerSourceState.AcOnline;
                if (sps.ACLineStatus == 0) return LivePowerSourceState.OnBattery;
            }
        }
        catch { }
        return LivePowerSourceState.Unknown;
    }

    public (int Percent, bool AcOnline, double Watts, double VoltageV, double TempC, double DesignWh, double FullWh, double HealthPct, int Cycles, bool Abnormal) ReadTelemetry()
    {
        bool acOnline = true;
        int pct = 0;
        bool hasNativePct = false;
        double watts = 0, voltageV = 0, tempC = 0, designWh = 0, fullWh = 0, health = 0;
        int cycles = 0;
        bool abnormal = false;

        try
        {
            if (NativeBridge.McBatteryQuery(out var info) == 1 && info.Valid == 1)
            {
                acOnline = (info.PowerState & 1) != 0;
                if (info.DesignCapacityMwh > 0) designWh = Math.Round(info.DesignCapacityMwh / 1000.0, 2);
                if (info.FullChargedCapacityMwh > 0) fullWh = Math.Round(info.FullChargedCapacityMwh / 1000.0, 2);
                if (designWh > 0 && fullWh > 0) health = Math.Round(Math.Clamp(fullWh / designWh * 100.0, 1, 100), 1);
                if (info.FullChargedCapacityMwh > 0 && info.RemainingCapacityMwh >= 0)
                {
                    pct = (int)Math.Clamp(Math.Round((double)info.RemainingCapacityMwh / info.FullChargedCapacityMwh * 100.0), 0, 100);
                    hasNativePct = true;
                }
                if (info.VoltageMv > 0) voltageV = Math.Round(info.VoltageMv / 1000.0, 2);
                watts = Math.Round(info.RateMw / 1000.0, 1);
                cycles = info.CycleCount;
            }
        }
        catch { }

        // Tier-2 fallback: Win32 GetSystemPowerStatus (zero-privilege, never fails on non-elevated UI or multi-battery devices)
        if (!hasNativePct || pct == 0)
        {
            try
            {
                if (GetSystemPowerStatus(out var sps))
                {
                    if (sps.ACLineStatus == 0 || sps.ACLineStatus == 1)
                        acOnline = sps.ACLineStatus == 1;
                    bool hasSystemBattery = (sps.BatteryFlag & 128) == 0 && sps.BatteryFlag != 255;
                    if (hasSystemBattery && sps.BatteryLifePercent <= 100)
                    {
                        pct = sps.BatteryLifePercent;
                        hasNativePct = true;
                    }
                }
            }
            catch { }
        }

        // Tier-3 fallback: EC BatteryRsoc register (1195)
        if ((!hasNativePct || pct == 0) && _ec.TryReadByte(EcRegisterMap.BatteryRsoc, out byte rsoc) && rsoc > 0 && rsoc <= 100)
        {
            pct = rsoc;
        }

        if (_ec.TryReadByte(EcRegisterMap.BatteryCycleLow, out byte cycLo) && _ec.TryReadByte(EcRegisterMap.BatteryCycleHigh, out byte cycHi))
        {
            int ecCycles = (cycHi << 8) | cycLo;
            if (ecCycles > 0 && ecCycles < 5000) cycles = ecCycles;
        }
        if (_ec.TryReadByte(EcRegisterMap.BatteryTemp, out byte ecTemp) && ecTemp > 10 && ecTemp < 90)
        {
            tempC = ecTemp;
        }
        if (_ec.TryReadByte(EcRegisterMap.BatteryAlert, out byte alert) && alert != 0)
        {
            abnormal = true;
        }

        return (pct, acOnline, watts, voltageV, tempC, designWh, fullWh, health, cycles, abnormal);
    }
}

public sealed record PrimaryDisplayModeInfo(
    int Width,
    int Height,
    int CurrentRefreshHz,
    IReadOnlyList<int> SupportedRefreshRatesHz);

public sealed class DisplayColorEngine
{
    private const string WindowsColorFolder = @"C:\Windows\System32\spool\drivers\color";
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_TEST = 0x00000002;
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAMP
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ushort[] Red;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ushort[] Green;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ushort[] Blue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MAGCOLOREFFECT
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 25)] public float[] transform;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern bool GetDeviceGammaRamp(IntPtr hDC, ref RAMP lpRamp);
    [DllImport("gdi32.dll")] private static extern bool SetDeviceGammaRamp(IntPtr hDC, ref RAMP lpRamp);
    [DllImport("Magnification.dll")] private static extern bool MagInitialize();
    [DllImport("Magnification.dll")] private static extern bool MagSetFullscreenColorEffect(ref MAGCOLOREFFECT pEffect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint EnumDisplayDevices(string? s, uint iDevNum, ref DISPLAY_DEVICE displayDevice, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsExW(string? lpszDeviceName, ref DEVMODEW lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);
    [DllImport("Mscms.dll", CharSet = CharSet.Unicode)] private static extern bool InstallColorProfile(IntPtr hdc, string path);
    [DllImport("Mscms.dll", CharSet = CharSet.Unicode)] private static extern bool WcsSetUsePerUserProfiles(string deviceName, uint deviceClass, uint usePerUser);
    [DllImport("Mscms.dll", CharSet = CharSet.Unicode)] private static extern bool WcsSetDefaultColorProfile(uint scope, string deviceName, uint type, uint subType, uint profileId, string profileName);
    [DllImport("Mscms.dll", CharSet = CharSet.Unicode)] private static extern bool WcsGetDefaultColorProfileSize(uint scope, string deviceName, uint type, uint subType, uint profileId, out uint cbProfileName);
    [DllImport("Mscms.dll", CharSet = CharSet.Unicode)] private static extern bool WcsGetDefaultColorProfile(uint scope, string deviceName, uint type, uint subType, uint profileId, uint cbProfileName, StringBuilder pProfileName);
    [DllImport("Mscms.dll")] private static extern bool WcsGetCalibrationManagementState(out bool pbIsEnabled);
    [DllImport("Mscms.dll")] private static extern bool WcsSetCalibrationManagementState(in bool pbIsEnabled);

    private bool _magInitialized;

    public List<string> DiscoverIccProfiles(string? panelHardwareId = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();
        string panelId = string.IsNullOrWhiteSpace(panelHardwareId)
            ? HardwareCompatibilityEvaluator.ProbePrimaryPanelHardwareId()
            : panelHardwareId.Trim();
        string panelVendorPrefix = panelId.Length >= 3 ? panelId[..3] : "";

        try
        {
            foreach (var oemDir in OemEnvironmentDiscovery.FindOemIccProfileDirectories())
            {
                if (!Directory.Exists(oemDir)) continue;
                var oemFiles = Directory.EnumerateFiles(oemDir, "*.ic*")
                    .Where(p => p.EndsWith(".icm", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".icc", StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFileName)
                    .Where(f => !string.IsNullOrEmpty(f))
                    .OrderByDescending(f => !string.IsNullOrEmpty(panelId) && f!.Contains(panelId, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

                foreach (var f in oemFiles)
                    if (f is not null && seen.Add(f)) results.Add(f);
            }

            if (Directory.Exists(WindowsColorFolder))
            {
                var winFiles = Directory.EnumerateFiles(WindowsColorFolder, "*.ic*")
                    .Where(p => p.EndsWith(".icm", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".icc", StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFileName)
                    .Where(f => !string.IsNullOrEmpty(f) &&
                                ((!string.IsNullOrEmpty(panelId) && f!.Contains(panelId, StringComparison.OrdinalIgnoreCase)) ||
                                 (!string.IsNullOrEmpty(panelVendorPrefix) && f!.StartsWith(panelVendorPrefix, StringComparison.OrdinalIgnoreCase)) ||
                                 f!.StartsWith("sRGB", StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(f => !string.IsNullOrEmpty(panelId) && f!.Contains(panelId, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => !string.IsNullOrEmpty(panelVendorPrefix) && f!.StartsWith(panelVendorPrefix, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

                foreach (var f in winFiles)
                    if (f is not null && seen.Add(f)) results.Add(f);
            }
        }
        catch { }
        return results;
    }

    public static DisplaySettings CreatePreset(DisplayPresetMode preset, DisplaySettings current) => preset switch
    {
        DisplayPresetMode.Vibrant  => current with { Preset = preset, ColorTempKelvin = 6500, RedGain = 128, GreenGain = 128, BlueGain = 128, Brightness = 50, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.5 },
        DisplayPresetMode.Internet => current with { Preset = preset, ColorTempKelvin = 6500, RedGain = 98,  GreenGain = 88,  BlueGain = 114, Brightness = 55, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.0 },
        DisplayPresetMode.Video    => current with { Preset = preset, ColorTempKelvin = 6500, RedGain = 110, GreenGain = 119, BlueGain = 114, Brightness = 55, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.0 },
        DisplayPresetMode.LowBlue  => current with { Preset = preset, ColorTempKelvin = 5000, RedGain = 128, GreenGain = 128, BlueGain = 128, Brightness = 50, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.0 },
        DisplayPresetMode.Cinema   => current with { Preset = preset, ColorTempKelvin = 6000, RedGain = 107, GreenGain = 119, BlueGain = 116, Brightness = 55, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.0 },
        DisplayPresetMode.Photo    => current with { Preset = preset, ColorTempKelvin = 6500, RedGain = 98,  GreenGain = 129, BlueGain = 114, Brightness = 55, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.0 },
        _                          => current with { Preset = DisplayPresetMode.Standard, ColorTempKelvin = 6500, RedGain = 128, GreenGain = 128, BlueGain = 128, Brightness = 50, Contrast = 1.0, Gamma = 1.0, Vibrance = 1.0 }
    };

    public static (double R, double G, double B) KelvinToRgb(int kelvin)
    {
        double temp = Math.Clamp(kelvin, 2000, 12000) / 100.0;
        double r, g, b;
        if (temp <= 66)
        {
            r = 255;
            g = 99.4708025861 * Math.Log(temp) - 161.1195681661;
            b = temp <= 19 ? 0 : 138.5177312231 * Math.Log(temp - 10) - 305.0447927307;
        }
        else
        {
            r = 329.698727446 * Math.Pow(temp - 60, -0.1332047592);
            g = 288.1221695283 * Math.Pow(temp - 60, -0.0755148492);
            b = 255;
        }
        return (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
    }

    public bool ApplyColorSettings(DisplaySettings settings)
    {
        if (!settings.ColorFeatureEnabled || settings.Preset == DisplayPresetMode.Standard)
        {
            return ResetToNeutral();
        }
        try
        {
            var (kr, kg, kb) = KelvinToRgb(settings.ColorTempKelvin);
            double gamma = Math.Clamp(settings.Gamma, 0.5, 2.2);
            double brightScale = 0.7 + Math.Clamp(settings.Brightness, 0, 100) / 100.0 * 0.6;
            double[] channelScale =
            {
                (kr / 255.0) * (settings.RedGain / 128.0) * brightScale,
                (kg / 255.0) * (settings.GreenGain / 128.0) * brightScale,
                (kb / 255.0) * (settings.BlueGain / 128.0) * brightScale
            };

            var ramp = new RAMP { Red = new ushort[256], Green = new ushort[256], Blue = new ushort[256] };
            for (int i = 0; i < 256; i++)
            {
                double baseV = Math.Pow(i / 255.0, 1.0 / gamma) * 65535.0;
                ramp.Red[i]   = (ushort)Math.Clamp(baseV * channelScale[0], 0, 65535);
                ramp.Green[i] = (ushort)Math.Clamp(baseV * channelScale[1], 0, 65535);
                ramp.Blue[i]  = (ushort)Math.Clamp(baseV * channelScale[2], 0, 65535);
            }
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try { SetDeviceGammaRamp(hdc, ref ramp); }
                finally { ReleaseDC(IntPtr.Zero, hdc); }
            }

            ApplyMagnificationEffect((float)settings.Vibrance, (float)settings.Contrast);
            return true;
        }
        catch { return false; }
    }

    public bool ResetToNeutral()
    {
        try
        {
            var ramp = new RAMP { Red = new ushort[256], Green = new ushort[256], Blue = new ushort[256] };
            for (int i = 0; i < 256; i++)
            {
                ushort v = (ushort)(i * 257);
                ramp.Red[i] = v; ramp.Green[i] = v; ramp.Blue[i] = v;
            }
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try { SetDeviceGammaRamp(hdc, ref ramp); }
                finally { ReleaseDC(IntPtr.Zero, hdc); }
            }
            ApplyMagnificationEffect(1.0f, 1.0f);
            return true;
        }
        catch { return false; }
    }

    private void ApplyMagnificationEffect(float saturation, float contrast)
    {
        try
        {
            if (!_magInitialized) _magInitialized = MagInitialize();
            if (!_magInitialized) return;
            float s = Math.Clamp(saturation, 0.2f, 2.0f);
            float c = Math.Clamp(contrast, 0.5f, 1.6f);
            float t = (1f - c) / 2f;
            float sr = (1f - s) * 0.3086f;
            float sg = (1f - s) * 0.6094f;
            float sb = (1f - s) * 0.0820f;
            var eff = new MAGCOLOREFFECT
            {
                transform = new float[25]
                {
                    (sr + s) * c, sr * c,       sr * c,       0, 0,
                    sg * c,       (sg + s) * c, sg * c,       0, 0,
                    sb * c,       sb * c,       (sb + s) * c, 0, 0,
                    0,            0,            0,            1, 0,
                    t,            t,            t,            0, 1
                }
            };
            MagSetFullscreenColorEffect(ref eff);
        }
        catch { }
    }

    public bool ApplyFactoryIccProfile(string fileName)
    {
        try
        {
            string? fullPath = Path.IsPathRooted(fileName) ? fileName : null;
            if (fullPath is null || !File.Exists(fullPath))
            {
                foreach (var oemDir in OemEnvironmentDiscovery.FindOemIccProfileDirectories())
                {
                    string candidate = Path.Combine(oemDir, Path.GetFileName(fileName));
                    if (File.Exists(candidate))
                    {
                        fullPath = candidate;
                        break;
                    }
                }
            }
            if (fullPath is null || !File.Exists(fullPath))
                fullPath = Path.Combine(WindowsColorFolder, Path.GetFileName(fileName));
            if (!File.Exists(fullPath)) return false;

            ResetToNeutral();
            bool enableCal = true;
            WcsSetCalibrationManagementState(in enableCal);
            InstallColorProfile(IntPtr.Zero, fullPath);

            var dev = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            string? adapter = null, monitorKey = null;
            for (uint i = 0; EnumDisplayDevices(null, i, ref dev, 1) != 0; i++)
            {
                if ((dev.StateFlags & 0x05) == 0x05) { adapter = dev.DeviceName; break; }
            }
            if (adapter is null) return false;
            for (uint i = 0; EnumDisplayDevices(adapter, i, ref dev, 1) != 0; i++)
            {
                if ((dev.StateFlags & 0x03) == 0x03) { monitorKey = dev.DeviceKey; break; }
            }
            if (monitorKey is null) return false;

            WcsSetUsePerUserProfiles(monitorKey, 1835955314u, 0u); // CLASS_MONITOR
            return WcsSetDefaultColorProfile(0u, monitorKey, 0u, 5u, 0u, Path.GetFileName(fullPath));
        }
        catch { return false; }
    }

    public (string ActiveIccProfile, bool FactoryCalibrationActive, bool? IsLinearNeutralGamma) QueryLiveColorState(
        IReadOnlyList<string> discoveredIccProfiles)
    {
        string activeProfile = "";
        bool calEnabled = false;
        bool? isLinearNeutral = null;

        try
        {
            WcsGetCalibrationManagementState(out calEnabled);
            string? monitorKey = GetPrimaryMonitorDeviceKey();
            if (!string.IsNullOrEmpty(monitorKey))
            {
                activeProfile = TryQueryWcsDefaultProfile(1u, monitorKey)
                    ?? TryQueryWcsDefaultProfile(0u, monitorKey)
                    ?? "";
            }
        }
        catch { }

        try
        {
            var ramp = new RAMP { Red = new ushort[256], Green = new ushort[256], Blue = new ushort[256] };
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try
                {
                    if (GetDeviceGammaRamp(hdc, ref ramp))
                    {
                        bool linear = true;
                        for (int i = 0; i < 256; i++)
                        {
                            int expected = i * 257;
                            if (Math.Abs(ramp.Red[i] - expected) > 512 ||
                                Math.Abs(ramp.Green[i] - expected) > 512 ||
                                Math.Abs(ramp.Blue[i] - expected) > 512)
                            {
                                linear = false;
                                break;
                            }
                        }
                        isLinearNeutral = linear;
                    }
                }
                finally { ReleaseDC(IntPtr.Zero, hdc); }
            }
        }
        catch { }

        bool isFactoryProfile =
            !string.IsNullOrWhiteSpace(activeProfile) &&
            !activeProfile.StartsWith("sRGB", StringComparison.OrdinalIgnoreCase) &&
            (discoveredIccProfiles.Count == 0 ||
             discoveredIccProfiles.Any(p => string.Equals(p, activeProfile, StringComparison.OrdinalIgnoreCase)));

        return (activeProfile, isFactoryProfile && calEnabled, isLinearNeutral);
    }

    private static string? GetPrimaryMonitorDeviceKey()
    {
        var dev = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        string? adapter = null;
        for (uint i = 0; EnumDisplayDevices(null, i, ref dev, 1) != 0; i++)
        {
            if ((dev.StateFlags & 0x05) == 0x05) { adapter = dev.DeviceName; break; }
        }
        if (adapter is null) return null;
        for (uint i = 0; EnumDisplayDevices(adapter, i, ref dev, 1) != 0; i++)
        {
            if ((dev.StateFlags & 0x03) == 0x03) return dev.DeviceKey;
        }
        return null;
    }

    private static string? TryQueryWcsDefaultProfile(uint scope, string monitorKey)
    {
        if (!WcsGetDefaultColorProfileSize(scope, monitorKey, 0u, 5u, 0u, out uint cb) || cb < 2 || cb > 2048)
            return null;
        var sb = new StringBuilder((int)(cb / 2) + 2);
        if (!WcsGetDefaultColorProfile(scope, monitorKey, 0u, 5u, 0u, cb, sb))
            return null;
        string name = sb.ToString().Trim();
        return string.IsNullOrEmpty(name) ? null : Path.GetFileName(name);
    }

    public static PrimaryDisplayModeInfo QueryPrimaryDisplayMode()
    {
        try
        {
            var cur = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref cur) || cur.dmPelsWidth == 0 || cur.dmPelsHeight == 0)
                return new PrimaryDisplayModeInfo(0, 0, 0, Array.Empty<int>());

            var rates = new HashSet<int>();
            if (cur.dmDisplayFrequency >= 30)
                rates.Add((int)cur.dmDisplayFrequency);

            var probe = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            for (int i = 0; EnumDisplaySettingsW(null, i, ref probe); i++)
            {
                if (probe.dmPelsWidth == cur.dmPelsWidth &&
                    probe.dmPelsHeight == cur.dmPelsHeight &&
                    probe.dmBitsPerPel == cur.dmBitsPerPel &&
                    probe.dmDisplayOrientation == cur.dmDisplayOrientation &&
                    probe.dmDisplayFrequency >= 30)
                {
                    rates.Add((int)probe.dmDisplayFrequency);
                }
            }

            var ordered = rates.OrderByDescending(r => r).ToList();
            return new PrimaryDisplayModeInfo(
                (int)cur.dmPelsWidth,
                (int)cur.dmPelsHeight,
                (int)cur.dmDisplayFrequency,
                ordered);
        }
        catch
        {
            return new PrimaryDisplayModeInfo(0, 0, 0, Array.Empty<int>());
        }
    }

    public static bool TrySetPrimaryRefreshRate(int targetHz, out string errorMessage)
    {
        errorMessage = "";
        if (targetHz < 30 || targetHz > 1000)
        {
            errorMessage = "无效的刷新率档位";
            return false;
        }

        try
        {
            var cur = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref cur) || cur.dmPelsWidth == 0)
            {
                errorMessage = "无法读取主显示器当前模式";
                return false;
            }

            if (cur.dmDisplayFrequency == (uint)targetHz)
                return true;

            DEVMODEW? matched = null;
            var probe = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            for (int i = 0; EnumDisplaySettingsW(null, i, ref probe); i++)
            {
                if (probe.dmPelsWidth == cur.dmPelsWidth &&
                    probe.dmPelsHeight == cur.dmPelsHeight &&
                    probe.dmBitsPerPel == cur.dmBitsPerPel &&
                    probe.dmDisplayOrientation == cur.dmDisplayOrientation &&
                    probe.dmDisplayFrequency == (uint)targetHz)
                {
                    matched = probe;
                    break;
                }
            }

            if (!matched.HasValue)
            {
                errorMessage = $"当前分辨率不支持 {targetHz}Hz";
                return false;
            }

            var targetDm = matched.Value;
            targetDm.dmFields |= DM_DISPLAYFREQUENCY;

            int testRes = ChangeDisplaySettingsExW(null, ref targetDm, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
            if (testRes != DISP_CHANGE_SUCCESSFUL)
            {
                errorMessage = $"驱动预校验未通过（错误码 {testRes}）";
                return false;
            }

            int applyRes = ChangeDisplaySettingsExW(null, ref targetDm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (applyRes != DISP_CHANGE_SUCCESSFUL)
            {
                errorMessage = $"系统拒绝切换至 {targetHz}Hz（错误码 {applyRes}）";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }
}

public sealed record ActiveDisplayPathInfo(
    bool IsInternalPanel,
    string AdapterName,
    string OutputTechnologyLabel);

public sealed record DisplayGpuTopologyInfo(
    MuxDisplayMode InferredMuxMode,
    string Summary,
    string IGpuName,
    string DGpuName,
    List<string> DiagnosticLines);

public sealed record MuxStateReadResult(
    MuxDisplayMode Mode,
    HardwareItemStatus Status,
    MuxSwitchCapability SwitchCapability,
    string Reason,
    byte? RawCode,
    UefiReadResult UefiResult,
    MuxDisplayMode? PendingRebootMode = null);

public enum MuxSelectionAction
{
    SwitchToTarget = 0,
    CancelPendingSwitch = 1,
    AlreadyActive = 2,
    AlreadyPending = 3
}

public sealed record MuxOperationResult(
    bool Success,
    MuxFailureKind FailureKind,
    string Message);

public enum HardwareSwitchWriteOutcome
{
    AlreadyMatched = 0,
    AppliedAndVerified = 1,
    ReadFailed = 2,
    WriteFailed = 3,
    ReadbackMismatch = 4
}

public readonly record struct HardwareSwitchWriteResult(
    HardwareSwitchWriteOutcome Outcome,
    bool? ObservedValue = null)
{
    public bool Succeeded => Outcome is HardwareSwitchWriteOutcome.AlreadyMatched or HardwareSwitchWriteOutcome.AppliedAndVerified;
}

public sealed record EcFlagsReadResult(
    bool? WinKeyLocked,
    bool? UsbSleepChargeEnabled,
    bool? FnKeyLocked,
    bool? AcRecoveryEnabled,
    bool? TouchpadEnabled)
{
    public bool AllCoreFlagsRead =>
        WinKeyLocked.HasValue &&
        UsbSleepChargeEnabled.HasValue &&
        FnKeyLocked.HasValue &&
        AcRecoveryEnabled.HasValue;
}

public sealed class GeneralDevicesEngine
{
    private readonly IEcTransport _ec;
    private readonly IUefiTransport _uefi;

    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME = 4;
    private const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS = 6;
    private const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED = 11;
    private const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED = 13;
    private const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL = 0x80000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE_INFO
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        public ulong payload0;
        public ulong payload1;
        public ulong payload2;
        public ulong payload3;
        public ulong payload4;
        public ulong payload5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_ADAPTER_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string adapterDevicePath;
    }

    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE_INFO lpDisplayDevice, uint dwFlags);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_ADAPTER_NAME requestPacket);

    private bool _amdPureIgpuObservedOnCurrentBoot;

    public GeneralDevicesEngine(IEcTransport ec, IUefiTransport uefi)
    {
        _ec = ec;
        _uefi = uefi;
    }

    public bool SetWinKeyLock(bool locked)
    {
        if (!_ec.TryReadByte(EcRegisterMap.StatusByte, out byte status)) return false;
        bool currentlyLocked = (status & 0x01) != 0;
        if (currentlyLocked == locked) return true;
        if (_ec.TryReadByte(EcRegisterMap.TriggerByte, out byte trig))
        {
            return _ec.TryWriteByte(EcRegisterMap.TriggerByte, (byte)((trig & 0xFE) | 0x01));
        }
        return false;
    }

    public bool SetUsbSleepCharge(bool enabled) => SetUsbSleepChargeVerified(enabled).Succeeded;

    public HardwareSwitchWriteResult SetUsbSleepChargeVerified(bool enabled)
    {
        if (!_ec.IsAvailable || !_ec.TryReadByte(EcRegisterMap.TriggerByte, out byte trig))
            return new HardwareSwitchWriteResult(HardwareSwitchWriteOutcome.ReadFailed);

        bool current = (trig & 0x10) != 0;
        if (current == enabled)
            return new HardwareSwitchWriteResult(HardwareSwitchWriteOutcome.AlreadyMatched, current);

        byte target = enabled ? (byte)(trig | 0x10) : (byte)(trig & 0xEF);
        if (!_ec.TryWriteByte(EcRegisterMap.TriggerByte, target))
            return new HardwareSwitchWriteResult(HardwareSwitchWriteOutcome.WriteFailed, current);

        if (!_ec.TryReadByte(EcRegisterMap.TriggerByte, out byte readBack))
            return new HardwareSwitchWriteResult(HardwareSwitchWriteOutcome.ReadbackMismatch);

        bool actual = (readBack & 0x10) != 0;
        return actual == enabled
            ? new HardwareSwitchWriteResult(HardwareSwitchWriteOutcome.AppliedAndVerified, actual)
            : new HardwareSwitchWriteResult(HardwareSwitchWriteOutcome.ReadbackMismatch, actual);
    }

    public bool SetTouchpadEcFlag(bool enabled)
    {
        if (_ec.TryReadByte(EcRegisterMap.ApOemByte4, out byte b1958))
        {
            // bit 6 = 0 enabled, 1 disabled; bit 3 = LED
            b1958 = enabled ? (byte)((b1958 & 0xBF) | 0x08) : (byte)((b1958 | 0x40) & 0xF7);
            return _ec.TryWriteByte(EcRegisterMap.ApOemByte4, b1958);
        }
        return false;
    }

    public void SetTouchpadEnabled(bool enabled) => SetTouchpadEcFlag(enabled);

    public bool TryReadTouchpadEcEnabled(out bool enabled)
    {
        enabled = true;
        if (!_ec.TryReadByte(EcRegisterMap.ApOemByte4, out byte b1958)) return false;
        enabled = (b1958 & 0x40) == 0;
        return true;
    }

    public bool SetFnKeyLock(bool locked)
    {
        bool ok = false;
        if (_ec.TryReadByte(EcRegisterMap.BiosOemByte, out byte b1870))
        {
            b1870 = locked ? (byte)(b1870 | 0x10) : (byte)(b1870 & 0xEF);
            ok = _ec.TryWriteByte(EcRegisterMap.BiosOemByte, b1870);
        }
        if (_uefi.TryReadStruct(out var nvram, out int sz) && nvram.FnKeyStatus != 0xFF)
        {
            nvram.FnKeyStatus = (byte)(locked ? 1 : 0);
            ok |= _uefi.TryWriteStruct(nvram, sz);
        }
        return ok;
    }

    public bool SetAcRecovery(bool enabled) => SetAcRecoveryDetailed(enabled, isElevatedContext: true).Success;

    public (bool Success, bool NeedsPrivilege, string Message) SetAcRecoveryDetailed(bool enabled, bool isElevatedContext)
    {
        if (_uefi.TryReadStruct(out var nvram, out int sz) && nvram.ACRecoverySupport == 1)
        {
            nvram.ACRecoveryStatus = (byte)(enabled ? 1 : 0);
            if (_uefi.TryWriteStruct(nvram, sz))
            {
                return (true, false, "");
            }
            return (false, !isElevatedContext, isElevatedContext
                ? "接通电源自动开机写入被固件拒绝。"
                : "接通电源自动开机需要管理员权限或后台独立硬件服务。");
        }
        if (_ec.TryReadByte(EcRegisterMap.AcRecoveryEc, out byte b1830))
        {
            b1830 = enabled ? (byte)(b1830 | 0x08) : (byte)(b1830 & 0xF7);
            if (_ec.TryWriteByte(EcRegisterMap.AcRecoveryEc, b1830))
            {
                return (true, false, "");
            }
        }
        if (!isElevatedContext)
        {
            return (false, true, "接通电源自动开机需要管理员权限或后台独立硬件服务。");
        }
        return (false, false, "当前机型固件未开放接通电源自动开机通道。");
    }

    public EcFlagsReadResult ReadEcFlagsDetailed()
    {
        bool? winKeyLocked = null;
        bool? usbSleepCharge = null;
        bool? fnKeyLocked = null;
        bool? acRecovery = null;
        bool? touchpadEnabled = null;

        if (_ec.IsAvailable)
        {
            if (_ec.TryReadByte(EcRegisterMap.StatusByte, out byte st))
                winKeyLocked = (st & 0x01) != 0;
            if (_ec.TryReadByte(EcRegisterMap.TriggerByte, out byte tr))
                usbSleepCharge = (tr & 0x10) != 0;
            if (_ec.TryReadByte(EcRegisterMap.BiosOemByte, out byte b1870))
                fnKeyLocked = (b1870 & 0x10) != 0;
            if (TryReadTouchpadEcEnabled(out bool tp))
                touchpadEnabled = tp;
        }

        if (_uefi.TryReadStruct(out var nvram, out _) && nvram.ACRecoverySupport == 1)
        {
            acRecovery = nvram.ACRecoveryStatus == 1;
        }
        if (!acRecovery.HasValue && _ec.IsAvailable && _ec.TryReadByte(EcRegisterMap.AcRecoveryEc, out byte b1830))
        {
            acRecovery = (b1830 & 0x08) != 0;
        }

        return new EcFlagsReadResult(winKeyLocked, usbSleepCharge, fnKeyLocked, acRecovery, touchpadEnabled);
    }

    public bool TryReadEcFlags(out bool winKeyLocked, out bool usbSleepCharge, out bool fnKeyLocked, out bool acRecovery)
    {
        var res = ReadEcFlagsDetailed();
        winKeyLocked = res.WinKeyLocked ?? false;
        usbSleepCharge = res.UsbSleepChargeEnabled ?? false;
        fnKeyLocked = res.FnKeyLocked ?? false;
        acRecovery = res.AcRecoveryEnabled ?? false;
        return res.AllCoreFlagsRead;
    }

    public const byte MuxCodeAmdHybrid = 0x00;
    public const byte MuxCodeAmdDiscrete = 0x01;
    public const byte MuxCodeAmdIgpuOnly = 0x02;
    public const byte MuxCodeMsHybrid = 0x01;
    public const byte MuxCodeDiscreteOnly = 0x02;
    public const byte MuxCodeIntelDynamic = 0x04;

    public static bool IsKnownHybridMuxCode(byte rawMode) =>
        rawMode is MuxCodeMsHybrid or MuxCodeIntelDynamic;

    public static bool IsKnownMuxCode(byte rawMode, bool isAmdPlatform)
    {
        if (rawMode == 0xFF) return false;
        if (isAmdPlatform)
        {
            return rawMode is MuxCodeAmdHybrid or MuxCodeAmdDiscrete or MuxCodeAmdIgpuOnly;
        }
        return rawMode is MuxCodeMsHybrid or MuxCodeDiscreteOnly or MuxCodeIntelDynamic;
    }

    public static MuxSelectionAction ResolveMuxSelectionAction(
        MuxDisplayMode currentMode,
        MuxDisplayMode? pendingMode,
        MuxDisplayMode targetMode)
    {
        if (targetMode == MuxDisplayMode.Unknown)
            return MuxSelectionAction.AlreadyActive;

        bool hasPendingSwitch =
            pendingMode is MuxDisplayMode.DiscreteOnly or MuxDisplayMode.HybridDynamic or MuxDisplayMode.IntegratedOnly &&
            pendingMode.Value != currentMode;

        if (hasPendingSwitch && pendingMode!.Value == targetMode)
            return MuxSelectionAction.AlreadyPending;

        if (currentMode == targetMode)
            return hasPendingSwitch
                ? MuxSelectionAction.CancelPendingSwitch
                : MuxSelectionAction.AlreadyActive;

        return MuxSelectionAction.SwitchToTarget;
    }

    public static MuxDisplayMode ResolveSessionDisplayMuxMode(
        bool isAmdPlatform,
        MuxDisplayMode backendMode,
        MuxDisplayMode? backendPendingMode,
        MuxSwitchCapability capability,
        DisplayGpuTopologyInfo sessionTopology)
    {
        if (sessionTopology.InferredMuxMode != MuxDisplayMode.Unknown)
            return sessionTopology.InferredMuxMode;

        bool backendConfirmedAmdIgpuOnly =
            backendMode == MuxDisplayMode.IntegratedOnly ||
            backendPendingMode == MuxDisplayMode.IntegratedOnly;
        bool sessionConfirmsAmdIgpuOnly =
            isAmdPlatform &&
            backendConfirmedAmdIgpuOnly &&
            sessionTopology.Summary.Contains("仅集成显卡", StringComparison.Ordinal) &&
            capability is MuxSwitchCapability.Available or MuxSwitchCapability.NeedsPrivilege;
        return sessionConfirmsAmdIgpuOnly
            ? MuxDisplayMode.IntegratedOnly
            : MuxDisplayMode.Unknown;
    }

    public static bool IsVerifiedMuxPayload(in UniwillNvramStruct nvram, int rawSize, bool isAmdPlatform, int ecProjectId, string variableName = "")
    {
        if (rawSize < NativeUefiTransport.MinimumPayloadSize || rawSize > 4096) return false;
        bool knownVarName =
            variableName.Equals(NativeUefiTransport.OemMagicVarName, StringComparison.OrdinalIgnoreCase) ||
            variableName.Equals(NativeUefiTransport.UniwillVarName, StringComparison.OrdinalIgnoreCase);
        if (!knownVarName) return false;

        if (nvram.OemBoardSsid == 0xFFFFFFFFu ||
            nvram.SupportByte == 0xFFFF ||
            nvram.ProjectID == 0 ||
            nvram.ProjectID == 0xFF ||
            nvram.APVersionCheck == 0xFF)
        {
            return false;
        }

        if (ecProjectId > 0 && nvram.ProjectID != ecProjectId)
        {
            return false;
        }

        // Reject empty / zeroed / unpopulated NVRAM tables (e.g. 112B tables missing ProjectID or board headers).
        int headerSignals =
            (nvram.OemBoardSsid != 0 ? 1 : 0) +
            (nvram.SupportByte != 0 ? 1 : 0) +
            (nvram.APVersionCheck != 0 ? 1 : 0);
        int requiredHeaderSignals = ecProjectId > 0 ? 1 : 2;
        if (headerSignals < requiredHeaderSignals)
        {
            return false;
        }

        return IsKnownMuxCode(nvram.OemDisplayMode, isAmdPlatform);
    }

    public static bool IsVirtualDisplayAdapter(string name) =>
        name.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Indirect Display", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Oray", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("ToDesk", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Sunlogin", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Citrix", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("RDPDD", StringComparison.OrdinalIgnoreCase);

    public static bool IsDiscreteGpuName(string name) =>
        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Quadro", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Arc A", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Arc B", StringComparison.OrdinalIgnoreCase);

    public static bool IsIntegratedGpuName(string name)
    {
        if (IsDiscreteGpuName(name) || IsVirtualDisplayAdapter(name)) return false;
        return name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("AMD", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInternalOutputTechnology(uint outputTechnology) =>
        outputTechnology is DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL
            or DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED
            or DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS
            or DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED;

    public static string ExtractPnpInstanceIdFromAdapterDevicePath(string adapterDevicePath)
    {
        if (string.IsNullOrWhiteSpace(adapterDevicePath)) return "";
        string s = adapterDevicePath.Trim();
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
            s = s[4..];
        int guidIdx = s.IndexOf("#{", StringComparison.Ordinal);
        if (guidIdx > 0)
            s = s[..guidIdx];
        return s.Replace('#', '\\').Trim();
    }

    private static string ResolveAdapterProductName(
        string adapterDevicePath,
        IReadOnlyDictionary<string, string> wmiPnpToName)
    {
        string pnpId = ExtractPnpInstanceIdFromAdapterDevicePath(adapterDevicePath);
        if (string.IsNullOrEmpty(pnpId)) return "";

        if (wmiPnpToName.TryGetValue(pnpId, out string? exactName) && !string.IsNullOrWhiteSpace(exactName))
            return exactName;

        // Match exact PCI device+subsys prefix (never vendor-only VEN_1002 / VEN_8086!)
        int secondSlash = pnpId.IndexOf('\\', pnpId.IndexOf('\\') + 1);
        string hwPrefix = secondSlash > 0 ? pnpId[..secondSlash] : pnpId;
        if (hwPrefix.Contains("DEV_", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var kv in wmiPnpToName)
            {
                if (kv.Key.StartsWith(hwPrefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return kv.Value;
            }
        }

        // Fallback: query Windows PnP Enum registry FriendlyName / DeviceDesc for this exact instance
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{pnpId}", writable: false);
            string raw = key?.GetValue("FriendlyName")?.ToString()
                         ?? key?.GetValue("DeviceDesc")?.ToString()
                         ?? "";
            int semi = raw.LastIndexOf(';');
            string clean = (semi >= 0 && semi + 1 < raw.Length ? raw[(semi + 1)..] : raw).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }
        catch { }

        return "";
    }

    private static string FormatOutputTechnology(uint tech) => tech switch
    {
        DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL => "INTERNAL",
        DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED => "eDP",
        DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS => "LVDS",
        DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED => "UDI_EMBEDDED",
        5 => "HDMI",
        10 => "DP_EXTERNAL",
        4 => "DVI",
        15 => "MIRACAST",
        16 => "INDIRECT_WIRED",
        17 => "INDIRECT_VIRTUAL",
        _ => $"TECH_0x{tech:X}"
    };

    private static List<ActiveDisplayPathInfo> QueryActiveDisplayPaths(
        IReadOnlyDictionary<string, string> wmiPnpToName,
        List<string> diagnosticLines)
    {
        var results = new List<ActiveDisplayPathInfo>();
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                return results;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return results;

            for (int i = 0; i < pathCount; i++)
            {
                var p = paths[i];
                if ((p.flags & DISPLAYCONFIG_PATH_ACTIVE) == 0) continue;

                bool isInternal = IsInternalOutputTechnology(p.targetInfo.outputTechnology);
                string techLabel = FormatOutputTechnology(p.targetInfo.outputTechnology);
                string devicePath = "";
                var adapterReq = new DISPLAYCONFIG_ADAPTER_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_ADAPTER_NAME>(),
                        adapterId = p.sourceInfo.adapterId,
                        id = 0
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref adapterReq) == 0)
                {
                    devicePath = adapterReq.adapterDevicePath?.Trim() ?? "";
                }

                string adapterName = ResolveAdapterProductName(devicePath, wmiPnpToName);
                results.Add(new ActiveDisplayPathInfo(isInternal, adapterName, techLabel));
                diagnosticLines.Add($"Path[{i}]=Internal:{isInternal} | Tech={techLabel} | Adapter={(string.IsNullOrEmpty(adapterName) ? "(unresolved)" : adapterName)}");
            }
        }
        catch { }
        return results;
    }

    public static DisplayGpuTopologyInfo ProbeOsDisplayGpuTopology()
    {
        var lines = new List<string>();
        var activeDiscrete = new List<string>();
        var activeIntegrated = new List<string>();
        var wmiPnpToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var gpu = new ManagementObjectSearcher("SELECT Name, PNPDeviceID, ConfigManagerErrorCode, Status FROM Win32_VideoController");
            foreach (ManagementObject o in gpu.Get())
            {
                string name = o["Name"]?.ToString()?.Trim() ?? "";
                string pnpId = o["PNPDeviceID"]?.ToString()?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(pnpId) && !string.IsNullOrWhiteSpace(name))
                    wmiPnpToName[pnpId] = name;

                if (string.IsNullOrWhiteSpace(name) || IsVirtualDisplayAdapter(name)) continue;
                int errCode = o["ConfigManagerErrorCode"] is null ? 0 : Convert.ToInt32(o["ConfigManagerErrorCode"]);
                string status = o["Status"]?.ToString()?.Trim() ?? "";
                bool healthy = errCode == 0;
                string role = IsDiscreteGpuName(name) ? "dGPU" : (IsIntegratedGpuName(name) ? "iGPU" : "GPU");
                lines.Add($"Adapter={name} | Role={role} | Status={(string.IsNullOrEmpty(status) ? "OK" : status)} | ErrCode={errCode}");
                if (!healthy) continue;
                if (role == "dGPU") activeDiscrete.Add(name);
                if (role == "iGPU") activeIntegrated.Add(name);
            }
        }
        catch { }

        // Primary authoritative path: QueryDisplayConfig active paths (locks onto built-in internal panel!)
        var activePaths = QueryActiveDisplayPaths(wmiPnpToName, lines);

        string primaryAdapterString = "";
        try
        {
            var dev = new DISPLAY_DEVICE_INFO { cb = Marshal.SizeOf<DISPLAY_DEVICE_INFO>() };
            for (uint i = 0; EnumDisplayDevicesW(null, i, ref dev, 0); i++)
            {
                bool attached = (dev.StateFlags & 0x01) != 0;
                bool isPrimary = (dev.StateFlags & 0x04) != 0;
                if (!attached) continue;
                string adapterStr = dev.DeviceString?.Trim() ?? "";
                if (isPrimary && string.IsNullOrEmpty(primaryAdapterString))
                {
                    primaryAdapterString = adapterStr;
                }
                lines.Add($"Display={dev.DeviceName} | Primary={isPrimary} | DrivenBy={adapterStr}");
            }
        }
        catch { }

        string dGpu = activeDiscrete.FirstOrDefault() ?? "";
        string iGpu = activeIntegrated.FirstOrDefault() ?? "";
        var (inferred, summary) = InferMuxFromInternalDisplayPaths(activeDiscrete, activeIntegrated, activePaths, primaryAdapterString);
        return new DisplayGpuTopologyInfo(inferred, summary, iGpu, dGpu, lines);
    }

    /// <summary>
    /// Authoritative internal-panel active-path MUX inference:
    /// 1. When active internal panel path(s) exist (eDP/LVDS/INTERNAL), classifies ONLY from the resolved
    ///    full adapter product name (never vendor ID VEN_1002/VEN_8086 alone, never external primary monitor).
    /// 2. When no active internal panel path is available (QueryDisplayConfig failed/empty, lid closed,
    ///    external-only display, or Session 0) and both GPUs exist, ALWAYS returns Unknown — NEVER substitutes
    ///    the primary monitor (legacyPrimaryAdapterString) for the built-in panel.
    /// 3. Single-dGPU hardware with iGPU physically absent (hasDiscrete && !hasIntegrated) returns DiscreteOnly.
    /// 4. Virtual or unrecognized adapters (e.g. Microsoft Basic Display Adapter) ALWAYS return Unknown.
    /// </summary>
    public static (MuxDisplayMode Mode, string Summary) InferMuxFromInternalDisplayPaths(
        IReadOnlyList<string> activeDiscreteGpus,
        IReadOnlyList<string> activeIntegratedGpus,
        IReadOnlyList<ActiveDisplayPathInfo> activePaths,
        string legacyPrimaryAdapterString = "")
    {
        bool hasDiscrete = activeDiscreteGpus.Count > 0;
        bool hasIntegrated = activeIntegratedGpus.Count > 0;

        if (activePaths.Count > 0)
        {
            var internalPaths = activePaths.Where(p => p.IsInternalPanel).ToList();
            if (internalPaths.Count > 0)
            {
                foreach (var path in internalPaths)
                {
                    if (string.IsNullOrWhiteSpace(path.AdapterName) || IsVirtualDisplayAdapter(path.AdapterName))
                        continue;
                    if (IsDiscreteGpuName(path.AdapterName))
                        return (MuxDisplayMode.DiscreteOnly, "独立显卡直连内屏");
                    if (IsIntegratedGpuName(path.AdapterName))
                        return hasDiscrete
                            ? (MuxDisplayMode.HybridDynamic, "核显驱动内屏 · 混合输出")
                            : (MuxDisplayMode.Unknown, "仅集成显卡");
                }
                // Internal panel active, but adapter is virtual/basic or unresolved model name -> NEVER guess Hybrid!
                return (MuxDisplayMode.Unknown, "");
            }
        }

        // No active internal panel path available (QueryDisplayConfig failed/empty, lid closed, or external-only):
        // never use legacyPrimaryAdapterString (which may be an external primary monitor) to infer internal MUX.
        if (hasDiscrete && !hasIntegrated)
            return (MuxDisplayMode.DiscreteOnly, "仅独立显卡在位 · 独显直连");

        if (!hasDiscrete && hasIntegrated)
            return (MuxDisplayMode.Unknown, "仅集成显卡");

        return (MuxDisplayMode.Unknown, "");
    }

    /// <summary>
    /// Fallback topology inference when QueryDisplayConfig has no paths (e.g. headless Session 0).
    /// Returns HybridDynamic ONLY when primaryAdapterString explicitly matches IsIntegratedGpuName;
    /// empty, virtual (Microsoft Basic Display Adapter), or unrecognized strings return Unknown.
    /// </summary>
    public static (MuxDisplayMode Mode, string Summary) InferMuxFromTopology(
        string dGpuName,
        string iGpuName,
        string primaryAdapterString)
    {
        if (!string.IsNullOrEmpty(dGpuName) && string.IsNullOrEmpty(iGpuName))
            return (MuxDisplayMode.DiscreteOnly, "独立显卡直连输出");

        if (!string.IsNullOrEmpty(dGpuName) && !string.IsNullOrEmpty(iGpuName))
        {
            if (string.IsNullOrWhiteSpace(primaryAdapterString) || IsVirtualDisplayAdapter(primaryAdapterString))
                return (MuxDisplayMode.Unknown, "");

            if (IsDiscreteGpuName(primaryAdapterString))
                return (MuxDisplayMode.DiscreteOnly, "独立显卡直连主屏");

            if (IsIntegratedGpuName(primaryAdapterString))
                return (MuxDisplayMode.HybridDynamic, "核显与独显混合输出");

            return (MuxDisplayMode.Unknown, "");
        }

        return (MuxDisplayMode.Unknown, string.IsNullOrEmpty(iGpuName) ? "" : "仅集成显卡");
    }

    public static MuxDisplayMode DecodeMuxCode(byte rawMode, bool isAmdPlatform)
    {
        if (rawMode == 0xFF) return MuxDisplayMode.Unknown;
        if (isAmdPlatform)
        {
            return rawMode switch
            {
                MuxCodeAmdHybrid => MuxDisplayMode.HybridDynamic,
                MuxCodeAmdDiscrete => MuxDisplayMode.DiscreteOnly,
                MuxCodeAmdIgpuOnly => MuxDisplayMode.IntegratedOnly,
                _ => MuxDisplayMode.Unknown
            };
        }
        return rawMode switch
        {
            MuxCodeDiscreteOnly => MuxDisplayMode.DiscreteOnly,
            MuxCodeMsHybrid or MuxCodeIntelDynamic => MuxDisplayMode.HybridDynamic,
            _ => MuxDisplayMode.Unknown
        };
    }

    public bool TryReadRawMuxMode(out byte rawMode)
    {
        rawMode = 0xFF;
        if (!_uefi.TryReadStruct(out var nvram, out _)) return false;
        rawMode = nvram.OemDisplayMode;
        return rawMode != 0xFF;
    }

    public MuxDisplayMode ReadMuxMode(bool isAmdPlatform = false)
    {
        if (!_uefi.TryReadStruct(out var nvram, out _))
            return MuxDisplayMode.Unknown;
        return DecodeMuxCode(nvram.OemDisplayMode, isAmdPlatform);
    }

    public MuxStateReadResult ReadMuxState(
        bool isAmdPlatform,
        bool isElevatedContext,
        DisplayGpuTopologyInfo? topologyOverride = null,
        bool isMuxWriteChannelVerified = false,
        bool verifyPayload = false,
        int ecProjectId = 0)
    {
        // Dimension 1 (Current Active Output): ALWAYS authoritative from built-in internal panel active path!
        // UEFI NVRAM OemDisplayMode is a boot-time configuration value and MUST NEVER overwrite actual internal output.
        var topology = topologyOverride ?? ProbeOsDisplayGpuTopology();
        var currentOutput = topology.InferredMuxMode;

        var rawRes = _uefi.TryReadRawBytesDetailed(out byte[] rawBytes);
        bool hasRawPayload = rawRes.Success &&
                             rawBytes.Length >= NativeUefiTransport.MinimumPayloadSize &&
                             rawBytes.Length == rawRes.RawSize;
        UniwillNvramStruct nvram = default;
        int rawSize = 0;
        bool uefiStructOk = false;
        string activeVarName = string.IsNullOrWhiteSpace(rawRes.VariableName)
            ? _uefi.ActiveVariableName
            : rawRes.VariableName;
        if (hasRawPayload)
        {
            rawSize = rawBytes.Length;
            uefiStructOk = NativeUefiTransport.TryDecodeStruct(rawBytes, out nvram);
        }
        if (!hasRawPayload && !verifyPayload)
        {
            uefiStructOk = _uefi.TryReadStruct(out nvram, out rawSize);
            activeVarName = string.IsNullOrWhiteSpace(activeVarName) ? _uefi.ActiveVariableName : activeVarName;
        }
        UefiReadResult uefiRes = uefiStructOk
            ? new UefiReadResult(true, rawSize, 0, UefiFailureKind.None, rawSize, activeVarName)
            : (rawRes.Success && rawRes.RawSize < NativeUefiTransport.MinimumPayloadSize
                ? rawRes with { Success = false, FailureKind = UefiFailureKind.TooSmallPayload }
                : rawRes);

        bool effectiveWriteVerified = isMuxWriteChannelVerified &&
                                      (!verifyPayload ||
                                       (uefiStructOk &&
                                        IsVerifiedMuxPayload(nvram, rawSize, isAmdPlatform, ecProjectId, activeVarName)));

        byte? rawCode = uefiStructOk && nvram.OemDisplayMode != 0xFF ? nvram.OemDisplayMode : null;
        bool hasKnownRawCode = rawCode.HasValue && IsKnownMuxCode(rawCode.Value, isAmdPlatform);
        MuxDisplayMode uefiDecoded = rawCode.HasValue
            ? DecodeMuxCode(rawCode.Value, isAmdPlatform)
            : MuxDisplayMode.Unknown;

        if (currentOutput is MuxDisplayMode.HybridDynamic or MuxDisplayMode.DiscreteOnly)
        {
            _amdPureIgpuObservedOnCurrentBoot = false;
        }

        bool uefiConfirmsAmdIgpuOnly = isAmdPlatform && uefiStructOk && rawCode == MuxCodeAmdIgpuOnly;
        if (uefiConfirmsAmdIgpuOnly &&
            effectiveWriteVerified &&
            currentOutput == MuxDisplayMode.Unknown &&
            topology.Summary.Contains("仅集成显卡", StringComparison.Ordinal))
        {
            _amdPureIgpuObservedOnCurrentBoot = true;
        }

        // AMD Pure iGPU active state: require UEFI 0x02 (either currently or previously observed in this boot session)
        // in addition to iGPU-only OS enumeration. Never infer Pure iGPU in Hybrid mode when dGPU simply failed to enumerate.
        bool isAmdPureIgpuActive =
            isAmdPlatform &&
            effectiveWriteVerified &&
            currentOutput == MuxDisplayMode.Unknown &&
            topology.Summary.Contains("仅集成显卡", StringComparison.Ordinal) &&
            uefiStructOk &&
            hasKnownRawCode &&
            (uefiConfirmsAmdIgpuOnly || _amdPureIgpuObservedOnCurrentBoot);
        if (isAmdPureIgpuActive)
        {
            currentOutput = MuxDisplayMode.IntegratedOnly;
        }

        // Dimension 2 (Pending Reboot Target): Only trusted when this platform's UEFI MUX write channel is verified.
        MuxDisplayMode? pendingRebootMode = effectiveWriteVerified &&
                                            uefiDecoded != MuxDisplayMode.Unknown &&
                                            uefiDecoded != currentOutput
            ? uefiDecoded
            : null;

        // Dimension 3 (Software Switch Capability): "UEFI readable" alone NEVER implies "switchable"!
        // Requires BOTH verified hardware write channel AND elevated write privilege.
        if (uefiStructOk && hasKnownRawCode)
        {
            byte knownCode = rawCode!.Value;
            bool isAmdIgpuOnly = isAmdPlatform && knownCode == MuxCodeAmdIgpuOnly;
            if (effectiveWriteVerified && isElevatedContext)
            {
                string igpuNote = isAmdIgpuOnly
                    ? "当前主板启动配置为纯核显（0x02），可切换为混合输出或独显直连（重启生效）"
                    : "";
                RuntimeDiagnosticLog.Write(
                    "MUX",
                    $"ReadMuxState actualOutput={currentOutput} pendingUefi={uefiDecoded} isAmd={isAmdPlatform} elevated=True writeVerified=True var={activeVarName} rawSize={rawSize} rawCode=0x{knownCode:X2} pid={nvram.ProjectID} ssid=0x{nvram.OemBoardSsid:X8} sup=0x{nvram.SupportByte:X4} apv={nvram.APVersionCheck} -> capability=Available");
                return new MuxStateReadResult(
                    currentOutput,
                    HardwareItemStatus.Available,
                    MuxSwitchCapability.Available,
                    igpuNote,
                    rawCode,
                    uefiRes,
                    pendingRebootMode);
            }

            if (effectiveWriteVerified && !isElevatedContext)
            {
                const string privReason = "已读取主板显卡配置，但写入切换需要后台独立硬件服务或管理员权限。";
                RuntimeDiagnosticLog.Write(
                    "MUX",
                    $"ReadMuxState actualOutput={currentOutput} pendingUefi={uefiDecoded} elevated=False writeVerified=True rawCode=0x{knownCode:X2} -> capability=NeedsPrivilege");
                return new MuxStateReadResult(
                    currentOutput,
                    HardwareItemStatus.UnavailableRetryable,
                    MuxSwitchCapability.NeedsPrivilege,
                    privReason,
                    rawCode,
                    uefiRes,
                    pendingRebootMode);
            }

            const string unverifiedWriteReason = "本机型软件显卡切换写入通道尚未验证接入（当前仅可读内屏状态，可前往原厂控制台或 BIOS 调整）";
            RuntimeDiagnosticLog.Write(
                "MUX",
                $"ReadMuxState actualOutput={currentOutput} uefiReadableRaw=0x{knownCode:X2} isAmd={isAmdPlatform} elevated={isElevatedContext} writeVerified=False -> capability=ChannelNotIntegrated");
            return new MuxStateReadResult(
                currentOutput,
                currentOutput != MuxDisplayMode.Unknown ? HardwareItemStatus.ViewOnly : HardwareItemStatus.Unsupported,
                MuxSwitchCapability.ChannelNotIntegrated,
                unverifiedWriteReason,
                rawCode,
                uefiRes,
                PendingRebootMode: null);
        }

        if (uefiStructOk)
        {
            RuntimeDiagnosticLog.Write(
                "MUX",
                $"ReadMuxState uefiStructRead=True rawSize={rawSize} rawCode=0x{nvram.OemDisplayMode:X2} decoded={uefiDecoded} isAmd={isAmdPlatform} actualOutput={currentOutput}");
        }

        bool isPrivilegeBlocked =
            uefiRes.FailureKind == UefiFailureKind.PrivilegeDenied ||
            (!isElevatedContext &&
             uefiRes.FailureKind != UefiFailureKind.NotFound &&
             uefiRes.FailureKind != UefiFailureKind.UnsupportedFirmware);

        if (isPrivilegeBlocked)
        {
            string privReason = currentOutput != MuxDisplayMode.Unknown
                ? "已识别内屏当前输出，但探测/写入软件切换通道需要后台独立硬件服务或管理员权限。"
                : "需要后台独立硬件服务或管理员权限以读取当前显卡切换通道。";
            RuntimeDiagnosticLog.Write(
                "MUX",
                $"ReadMuxState source=PrivilegeBlocked isAmd={isAmdPlatform} elevated={isElevatedContext} uefiErr={uefiRes.Win32Error} failKind={uefiRes.FailureKind} rawSize={uefiRes.RawSize} actualOutput={currentOutput} -> capability=NeedsPrivilege");
            return new MuxStateReadResult(
                currentOutput,
                HardwareItemStatus.UnavailableRetryable,
                MuxSwitchCapability.NeedsPrivilege,
                privReason,
                null,
                uefiRes,
                PendingRebootMode: null);
        }

        if (currentOutput != MuxDisplayMode.Unknown)
        {
            const string channelNotIntegratedReason = "本软件暂未接入此机型切换通道（可前往原厂控制台或 BIOS 调整）";
            RuntimeDiagnosticLog.Write(
                "MUX",
                $"ReadMuxState source=InternalPathOnly isAmd={isAmdPlatform} elevated={isElevatedContext} uefiErr={uefiRes.Win32Error} failKind={uefiRes.FailureKind} rawSize={uefiRes.RawSize} actualOutput={currentOutput} topoSummary=\"{topology.Summary}\" -> capability=ChannelNotIntegrated");
            return new MuxStateReadResult(
                currentOutput,
                HardwareItemStatus.ViewOnly,
                MuxSwitchCapability.ChannelNotIntegrated,
                channelNotIntegratedReason,
                null,
                uefiRes,
                PendingRebootMode: null);
        }

        RuntimeDiagnosticLog.Write(
            "MUX",
            $"ReadMuxState source=Unavailable isAmd={isAmdPlatform} elevated={isElevatedContext} uefiErr={uefiRes.Win32Error} failKind={uefiRes.FailureKind} rawSize={uefiRes.RawSize} dGpu=\"{topology.DGpuName}\" iGpu=\"{topology.IGpuName}\" -> capability=Unsupported");
        return new MuxStateReadResult(
            MuxDisplayMode.Unknown,
            HardwareItemStatus.Unsupported,
            MuxSwitchCapability.Unsupported,
            "当前未能识别内屏输出或本机暂不支持软件显卡切换。",
            null,
            uefiRes,
            PendingRebootMode: null);
    }

    public (bool Success, string Message) SetMuxMode(
        MuxDisplayMode target,
        byte preferredHybridCode = 0,
        bool allowDefaultIntelDynamicFallback = false,
        bool isAmdPlatform = false,
        bool isElevatedContext = true,
        bool isMuxWriteChannelVerified = true)
    {
        var res = SetMuxModeDetailed(target, isAmdPlatform, isElevatedContext, preferredHybridCode, allowDefaultIntelDynamicFallback, isMuxWriteChannelVerified);
        return (res.Success, res.Message);
    }

    public MuxOperationResult SetMuxModeDetailed(
        MuxDisplayMode target,
        bool isAmdPlatform,
        bool isElevatedContext,
        byte preferredHybridCode = 0,
        bool allowDefaultIntelDynamicFallback = false,
        bool isMuxWriteChannelVerified = true,
        bool enforcePayloadVerification = false,
        int ecProjectId = 0)
    {
        bool validTarget = target is MuxDisplayMode.HybridDynamic or MuxDisplayMode.DiscreteOnly ||
                           (isAmdPlatform && target == MuxDisplayMode.IntegratedOnly);
        if (!validTarget)
            return new MuxOperationResult(false, MuxFailureKind.WriteRejected, "无效的显卡输出形态参数。");

        if (!isMuxWriteChannelVerified)
        {
            RuntimeDiagnosticLog.Write("MUX", $"SetMuxMode target={target} isAmd={isAmdPlatform} elevated={isElevatedContext} -> WriteChannelUnverified");
            return new MuxOperationResult(
                false,
                MuxFailureKind.FirmwareUnsupported,
                "本机型软件显卡切换写入通道尚未验证接入，已拒绝写入以避免误改固件配置；请前往原厂控制台或 BIOS 调整。");
        }

        // Single authoritative read: validate and patch the EXACT UEFI buffer and variable name we will write.
        var uefiRes = _uefi.TryReadRawBytesDetailed(out byte[] rawBytes);
        bool hasRawPayload = uefiRes.Success &&
                             rawBytes.Length >= NativeUefiTransport.MinimumPayloadSize &&
                             rawBytes.Length == uefiRes.RawSize;
        UniwillNvramStruct nvram = default;
        int rawSize = 0;
        bool uefiStructOk = false;
        string varName = string.IsNullOrWhiteSpace(uefiRes.VariableName)
            ? _uefi.ActiveVariableName
            : uefiRes.VariableName;
        if (hasRawPayload)
        {
            rawSize = rawBytes.Length;
            uefiStructOk = NativeUefiTransport.TryDecodeStruct(rawBytes, out nvram);
        }
        if (!hasRawPayload && !enforcePayloadVerification)
        {
            uefiStructOk = _uefi.TryReadStruct(out nvram, out rawSize);
            varName = string.IsNullOrWhiteSpace(varName) ? _uefi.ActiveVariableName : varName;
        }

        if (!uefiStructOk)
        {
            bool isPriv =
                uefiRes.FailureKind == UefiFailureKind.PrivilegeDenied ||
                (!isElevatedContext &&
                 uefiRes.FailureKind != UefiFailureKind.NotFound &&
                 uefiRes.FailureKind != UefiFailureKind.UnsupportedFirmware);

            if (isPriv)
            {
                RuntimeDiagnosticLog.Write("MUX", $"SetMuxMode target={target} isAmd={isAmdPlatform} elevated={isElevatedContext} uefiErr={uefiRes.Win32Error} failKind={uefiRes.FailureKind} -> NeedsPrivilege");
                return new MuxOperationResult(
                    false,
                    MuxFailureKind.NeedsPrivilege,
                    "切换独显直连需要管理员权限或后台独立硬件服务。");
            }

            string errHint = uefiRes.Win32Error != 0 ? $"（错误码 {uefiRes.Win32Error}）" : "";
            RuntimeDiagnosticLog.Write("MUX", $"SetMuxMode target={target} isAmd={isAmdPlatform} elevated={isElevatedContext} uefiErr={uefiRes.Win32Error} failKind={uefiRes.FailureKind} rawSize={uefiRes.RawSize} -> FirmwareUnsupported");
            return new MuxOperationResult(
                false,
                MuxFailureKind.FirmwareUnsupported,
                $"本软件暂未接入此机型显卡切换通道{errHint}，可前往原厂控制台或 BIOS 调整。");
        }

        if (enforcePayloadVerification &&
            !IsVerifiedMuxPayload(nvram, rawSize, isAmdPlatform, ecProjectId, varName))
        {
            RuntimeDiagnosticLog.Write(
                "MUX",
                $"SetMuxMode target={target} isAmd={isAmdPlatform} var={varName} rawSize={rawSize} pid={nvram.ProjectID} ecPid={ecProjectId} rawCode=0x{nvram.OemDisplayMode:X2} -> PayloadVerificationFailed");
            return new MuxOperationResult(
                false,
                MuxFailureKind.FirmwareUnsupported,
                "本机型软件显卡切换写入通道尚未通过完整固件头校验，已拒绝写入以避免误改固件配置；请前往原厂控制台或 BIOS 调整。");
        }

        if (!IsKnownMuxCode(nvram.OemDisplayMode, isAmdPlatform))
        {
            RuntimeDiagnosticLog.Write("MUX", $"SetMuxMode target={target} rawCode=0x{nvram.OemDisplayMode:X2} isAmd={isAmdPlatform} -> FirmwareUnsupported");
            return new MuxOperationResult(false, MuxFailureKind.FirmwareUnsupported, "当前 BIOS 未开放独显直连硬件通道或模式编码未知，可前往 BIOS 调整。");
        }

        byte beforeCode = nvram.OemDisplayMode;
        if (isAmdPlatform &&
            target == MuxDisplayMode.IntegratedOnly &&
            beforeCode != MuxCodeAmdIgpuOnly &&
            !_amdPureIgpuObservedOnCurrentBoot)
        {
            RuntimeDiagnosticLog.Write("MUX", $"SetMuxMode target=IntegratedOnly before=0x{beforeCode:X2} observedPureIgpu=False -> WriteRejected");
            return new MuxOperationResult(
                false,
                MuxFailureKind.WriteRejected,
                "当前未确认本机处于 AMD 纯核显启动状态，已拒绝写入纯核显模式（0x02）。");
        }

        byte targetCode = isAmdPlatform
            ? target switch
            {
                MuxDisplayMode.DiscreteOnly => MuxCodeAmdDiscrete,
                MuxDisplayMode.IntegratedOnly => MuxCodeAmdIgpuOnly,
                _ => MuxCodeAmdHybrid
            }
            : MuxCodeDiscreteOnly;

        if (!isAmdPlatform && target == MuxDisplayMode.HybridDynamic)
        {
            targetCode = IsKnownHybridMuxCode(nvram.OemDisplayMode)
                ? nvram.OemDisplayMode
                : IsKnownHybridMuxCode(preferredHybridCode)
                    ? preferredHybridCode
                    : allowDefaultIntelDynamicFallback ? MuxCodeIntelDynamic : (byte)0;

            if (targetCode == 0)
            {
                RuntimeDiagnosticLog.Write("MUX", $"SetMuxMode target={target} currentRaw=0x{beforeCode:X2} preferredHybrid=0x{preferredHybridCode:X2} -> ObservedHybridRequired");
                return new MuxOperationResult(
                    false,
                    MuxFailureKind.ObservedHybridRequired,
                    "当前主板处于独显直连（0x02），且尚未观测到本机 BIOS 的混合输出编码（0x01/0x04）。为防止写入不匹配的固件值导致异常，已拒绝写入；请先在 BIOS 中切回混合输出一次后再由控制台切换。");
            }
        }

        int muxOffset = NativeUefiTransport.OemDisplayModeOffset;
        byte readBackCode = 0xFF;
        bool ok = false;
        if (hasRawPayload)
        {
            byte[] patched = (byte[])rawBytes.Clone();
            patched[muxOffset] = targetCode;
            ok = _uefi.TryWriteVerifiedRawBytes(varName, rawBytes, patched, muxOffset, targetCode, out readBackCode);
        }
        if (!hasRawPayload && !enforcePayloadVerification)
        {
            ok = _uefi.TryWriteByteField(muxOffset, targetCode, rawSize, out readBackCode);
        }

        string varLabel = string.IsNullOrWhiteSpace(varName)
            ? NativeUefiTransport.UniwillVarName
            : varName;
        RuntimeDiagnosticLog.Write(
            "MUX",
            $"SetMuxMode target={target} isAmd={isAmdPlatform} var={varLabel} rawSize={rawSize} offset={muxOffset} before=0x{beforeCode:X2} write=0x{targetCode:X2} readback=0x{readBackCode:X2} ok={ok}");
        if (ok)
        {
            if (isAmdPlatform && beforeCode == MuxCodeAmdIgpuOnly && targetCode != MuxCodeAmdIgpuOnly)
            {
                _amdPureIgpuObservedOnCurrentBoot = true;
            }
            string targetLabel = target switch
            {
                MuxDisplayMode.DiscreteOnly => "独显直连",
                MuxDisplayMode.IntegratedOnly => "纯核显",
                _ => "混合输出"
            };
            return new MuxOperationResult(
                true,
                MuxFailureKind.None,
                $"UEFI NVRAM ({varLabel}, {rawSize}B, OemDisplayMode=0x{targetCode:X2}) 写入并回读校验通过，重启后切换至 {targetLabel}。");
        }

        return isElevatedContext
            ? new MuxOperationResult(false, MuxFailureKind.WriteRejected, "UEFI NVRAM 写入或写后回读校验未通过，可前往 BIOS 调整。")
            : new MuxOperationResult(false, MuxFailureKind.NeedsPrivilege, "写入独显直连配置需要管理员权限或后台独立硬件服务。");
    }

    public bool TryGetScreenBrightness(out int percent, out HardwareItemStatus status)
    {
        percent = 80;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject obj in searcher.Get())
            {
                percent = Math.Clamp(Convert.ToInt32(obj["CurrentBrightness"]), 0, 100);
                status = HardwareItemStatus.Available;
                return true;
            }
            status = HardwareItemStatus.Unsupported;
            return false;
        }
        catch (ManagementException ex) when (ex.ErrorCode is ManagementStatus.NotSupported or ManagementStatus.InvalidClass)
        {
            status = HardwareItemStatus.Unsupported;
            return false;
        }
        catch
        {
            status = HardwareItemStatus.UnavailableRetryable;
            return false;
        }
    }

    public int GetScreenBrightness() => TryGetScreenBrightness(out int percent, out _) ? percent : 80;

    public bool SetScreenBrightness(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject obj in searcher.Get())
            {
                obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)clamped });
                return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<bool> SetRadioAsync(RadioKind kind, bool enable)
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed) return false;
            var radios = await Radio.GetRadiosAsync();
            bool any = false;
            foreach (var r in radios.Where(x => x.Kind == kind))
            {
                var res = await r.SetStateAsync(enable ? RadioState.On : RadioState.Off);
                if (res == RadioAccessStatus.Allowed) any = true;
            }
            return any;
        }
        catch { return false; }
    }

    public async Task<(bool? WifiOn, bool? BluetoothOn)> ReadRadioStatesAsync()
    {
        bool? wifi = null, bt = null;
        try
        {
            var radios = await Radio.GetRadiosAsync();
            foreach (var r in radios)
            {
                if (r.Kind == RadioKind.WiFi) wifi = r.State == RadioState.On;
                else if (r.Kind == RadioKind.Bluetooth) bt = r.State == RadioState.On;
            }
        }
        catch { }
        return (wifi, bt);
    }

    public (List<(string InstanceId, bool IsEnabled)> Devices, bool QuerySucceeded) EnumerateCameraDevicesDetailed()
    {
        var list = new List<(string, bool)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, ConfigManagerErrorCode, Name, PNPClass FROM Win32_PnPEntity WHERE PNPClass = 'Camera' OR PNPClass = 'Image'");
            foreach (ManagementObject obj in searcher.Get())
            {
                string id = obj["DeviceID"]?.ToString() ?? "";
                string name = obj["Name"]?.ToString() ?? "";
                string cls = obj["PNPClass"]?.ToString() ?? "";
                if (string.IsNullOrEmpty(id)) continue;
                if (!cls.Equals("Camera", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Camera", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Webcam", StringComparison.OrdinalIgnoreCase))
                    continue;
                int errCode = obj["ConfigManagerErrorCode"] is null ? 0 : Convert.ToInt32(obj["ConfigManagerErrorCode"]);
                list.Add((id, errCode == 0));
            }
            return (list, true);
        }
        catch
        {
            return (list, false);
        }
    }

    public List<(string InstanceId, bool IsEnabled)> EnumerateCameraDevices() => EnumerateCameraDevicesDetailed().Devices;

    public (bool? Enabled, HardwareItemStatus Status) ReadWebcamState()
    {
        var (cams, queryOk) = EnumerateCameraDevicesDetailed();
        if (!queryOk) return (null, HardwareItemStatus.UnavailableRetryable);
        if (cams.Count == 0) return (null, HardwareItemStatus.Unsupported);
        return (cams.Any(c => c.IsEnabled), HardwareItemStatus.Available);
    }

    public bool? ReadWebcamEnabled() => ReadWebcamState().Enabled;

    public (bool Success, string Message) SetWebcamEnabled(bool enable)
    {
        var res = SetWebcamEnabledDetailed(enable, isElevatedContext: true);
        return (res.Success, res.Message);
    }

    public (bool Success, bool NeedsPrivilege, string Message) SetWebcamEnabledDetailed(bool enable, bool isElevatedContext)
    {
        var (cams, queryOk) = EnumerateCameraDevicesDetailed();
        if (!queryOk) return (false, false, "无法枚举摄像头设备，请稍后重试。");
        if (cams.Count == 0) return (false, false, "当前机型未检测到内置摄像头设备。");

        bool anyOk = false;
        foreach (var (id, _) in cams)
        {
            try
            {
                string verb = enable ? "/enable-device" : "/disable-device";
                using var proc = Process.Start(new ProcessStartInfo("pnputil.exe", $"{verb} \"{id}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (proc is null) continue;
                _ = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
                proc.WaitForExit(4000);
                if (proc.ExitCode == 0) anyOk = true;
            }
            catch { }
        }
        if (anyOk) return (true, false, enable ? "摄像头已开启" : "摄像头已停用");
        if (!isElevatedContext) return (false, true, "摄像头启停需要管理员权限或后台独立硬件服务。");
        return (false, false, "系统拒绝修改摄像头设备状态。");
    }

    public void TurnOffDisplayNow()
    {
        SendMessageW(new IntPtr(0xFFFF), 0x0112, new IntPtr(0xF170), new IntPtr(2));
    }
}

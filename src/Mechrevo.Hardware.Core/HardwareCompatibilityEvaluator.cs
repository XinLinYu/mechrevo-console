using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Mechrevo.Hardware.Core;

public sealed record SmbiosIdentity(
    string SystemManufacturer,
    string SystemModel,
    string ProductName,
    string BaseBoardManufacturer,
    string BaseBoardProduct,
    string BiosVersion);

public sealed record HardwareCompatibilityResult(
    bool IsCompatible,
    string MatchedProfileId,
    string ShortModelName,
    string FullModelName,
    string UserNotice);

/// <summary>
/// Pure, deterministic SMBIOS model resolver &amp; Hardware Compatibility Gate (ADR-0007).
/// Filters generic OEM placeholder strings (e.g. "System Product Name", "To be filled by O.E.M."),
/// falls back cleanly to motherboard model, and strictly permits only verified hardware profiles.
/// </summary>
public static partial class HardwareCompatibilityEvaluator
{
    private sealed record VerifiedHardwareProfile(
        string ProfileId,
        string ShortDisplayName,
        string FullDisplayName,
        int ExpectedEcProjectId,
        string[] SmbiosTokens);

    private static readonly VerifiedHardwareProfile[] VerifiedProfiles =
    {
        new(
            ProfileId: "GM6PQ7X",
            ShortDisplayName: "旷世 16 Pro",
            FullDisplayName: "机械革命 旷世 16 Pro (GM6PQ7X)",
            ExpectedEcProjectId: 16,
            SmbiosTokens: new[] { "GM6PQ7X", "旷世 16 Pro", "旷世16 Pro", "旷世16Pro", "KUANGSHI 16 PRO" })
    };

    private static readonly string[] MechrevoVendorTokens =
    {
        "MECHREVO", "机械革命", "UNIWILL", "TONGFANG", "清华同方"
    };

    private static readonly HashSet<string> PlaceholderExactValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "system product name",
        "system manufacturer",
        "system version",
        "system serial number",
        "default string",
        "to be filled by o.e.m.",
        "to be filled by oem",
        "o.e.m.",
        "oem",
        "none",
        "n/a",
        "na",
        "not specified",
        "not applicable",
        "unknown",
        "sku",
        "base board product name",
        "base board manufacturer",
        "type1productconfigid",
        "invalid",
        "0000",
        "0"
    };

    public static bool IsPlaceholderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        string trimmed = value.Trim();
        if (trimmed.Length <= 1) return true;
        if (PlaceholderExactValues.Contains(trimmed)) return true;
        if (trimmed.Contains("to be filled", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Contains("default string", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Equals("standard pc", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static string NormalizeVendorName(string? rawVendor)
    {
        if (IsPlaceholderValue(rawVendor)) return "";
        string v = rawVendor!.Trim();
        if (v.Contains("ASUSTeK", StringComparison.OrdinalIgnoreCase) || v.Equals("ASUS", StringComparison.OrdinalIgnoreCase))
            return "ASUS";
        if (v.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase) || v.Equals("MSI", StringComparison.OrdinalIgnoreCase))
            return "MSI";
        if (v.Contains("Gigabyte", StringComparison.OrdinalIgnoreCase))
            return "GIGABYTE";
        if (v.Contains("ASRock", StringComparison.OrdinalIgnoreCase))
            return "ASRock";
        if (v.Contains("MECHREVO", StringComparison.OrdinalIgnoreCase) || v.Contains("机械革命", StringComparison.OrdinalIgnoreCase))
            return "机械革命";
        if (v.Contains("LENOVO", StringComparison.OrdinalIgnoreCase))
            return "Lenovo";
        if (v.Contains("Dell", StringComparison.OrdinalIgnoreCase))
            return "Dell";
        if (v.Contains("Hewlett-Packard", StringComparison.OrdinalIgnoreCase) || v.Equals("HP", StringComparison.OrdinalIgnoreCase))
            return "HP";
        if (v.Contains("Acer", StringComparison.OrdinalIgnoreCase))
            return "Acer";
        if (v.Contains("HUAWEI", StringComparison.OrdinalIgnoreCase))
            return "HUAWEI";
        if (v.Contains("Xiaomi", StringComparison.OrdinalIgnoreCase) || v.Contains("TIMI", StringComparison.OrdinalIgnoreCase))
            return "Xiaomi";
        return v;
    }

    public static HardwareCompatibilityResult Evaluate(
        SmbiosIdentity smbios,
        bool ecChannelReady,
        int? ecProjectId,
        bool forceCompatible = false)
    {
        var matchedProfile = MatchVerifiedProfileBySmbios(smbios);
        bool isMechrevoVendor = IsMechrevoPlatformVendor(smbios);

        // Rule 2: Vendor is Mechrevo/Uniwill/TongFang AND EC returns a verified ProjectId
        if (matchedProfile is null && isMechrevoVendor && ecChannelReady && ecProjectId.HasValue)
        {
            matchedProfile = VerifiedProfiles.FirstOrDefault(p => p.ExpectedEcProjectId == ecProjectId.Value);
        }

        string shortName;
        string fullName;
        if (matchedProfile is not null)
        {
            shortName = matchedProfile.ShortDisplayName;
            fullName = matchedProfile.FullDisplayName;
        }
        else
        {
            (shortName, fullName) = ResolveGenericModelDisplay(smbios);
        }

        bool isCompatible = forceCompatible || matchedProfile is not null;
        string profileId = matchedProfile?.ProfileId ?? (forceCompatible ? "DEV_OVERRIDE" : "");
        string notice = isCompatible ? "" : "暂不支持此机型";

        return new HardwareCompatibilityResult(
            IsCompatible: isCompatible,
            MatchedProfileId: profileId,
            ShortModelName: shortName,
            FullModelName: fullName,
            UserNotice: notice);
    }

    private static VerifiedHardwareProfile? MatchVerifiedProfileBySmbios(SmbiosIdentity smbios)
    {
        string[] fields =
        {
            smbios.SystemModel,
            smbios.ProductName,
            smbios.BaseBoardProduct,
            smbios.BiosVersion
        };

        foreach (var profile in VerifiedProfiles)
        {
            foreach (var field in fields)
            {
                if (string.IsNullOrWhiteSpace(field)) continue;
                foreach (var token in profile.SmbiosTokens)
                {
                    if (field.Contains(token, StringComparison.OrdinalIgnoreCase))
                        return profile;
                }
            }
        }
        return null;
    }

    private static bool IsMechrevoPlatformVendor(SmbiosIdentity smbios)
    {
        string[] fields =
        {
            smbios.SystemManufacturer,
            smbios.BaseBoardManufacturer,
            smbios.SystemModel,
            smbios.ProductName
        };
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field)) continue;
            foreach (var token in MechrevoVendorTokens)
            {
                if (field.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static (string ShortName, string FullName) ResolveGenericModelDisplay(SmbiosIdentity smbios)
    {
        string vendor = NormalizeVendorName(smbios.SystemManufacturer);
        if (string.IsNullOrEmpty(vendor))
            vendor = NormalizeVendorName(smbios.BaseBoardManufacturer);

        string candidate = !IsPlaceholderValue(smbios.ProductName)
            ? smbios.ProductName.Trim()
            : (!IsPlaceholderValue(smbios.SystemModel)
                ? smbios.SystemModel.Trim()
                : (!IsPlaceholderValue(smbios.BaseBoardProduct)
                    ? smbios.BaseBoardProduct.Trim()
                    : ""));

        if (string.IsNullOrWhiteSpace(candidate))
        {
            string fallback = string.IsNullOrWhiteSpace(Environment.MachineName) ? "当前电脑" : Environment.MachineName;
            return (fallback, fallback);
        }

        string combined = !string.IsNullOrEmpty(vendor) && !candidate.Contains(vendor, StringComparison.OrdinalIgnoreCase)
            ? $"{vendor} {candidate}"
            : candidate;

        string shortName = combined.Length > 34 ? combined[..34].TrimEnd() + "…" : combined;
        return (shortName, combined);
    }

    public static string FormatShortCpuName(string? cpuName)
    {
        if (string.IsNullOrWhiteSpace(cpuName)) return "处理器";
        string clean = cpuName
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("CPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Processor", "", StringComparison.OrdinalIgnoreCase);

        var mIntel = IntelCoreRegex().Match(clean);
        if (mIntel.Success) return mIntel.Value.Trim();

        var mUltra = IntelUltraRegex().Match(clean);
        if (mUltra.Success) return mUltra.Value.Trim();

        var mRyzen = AmdRyzenRegex().Match(clean);
        if (mRyzen.Success) return mRyzen.Value.Trim();

        clean = WhitespaceRegex().Replace(clean, " ").Trim();
        return clean.Length > 22 ? clean[..22].TrimEnd() : clean;
    }

    public static string FormatShortGpuName(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return "显卡";
        string clean = gpuName
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon(TM) ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Graphics", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        return clean.Length > 22 ? clean[..22].TrimEnd() : clean;
    }

    public static SmbiosIdentity ProbeCurrentSmbiosIdentity()
    {
        string sysMfg = "", sysModel = "", prodName = "", boardMfg = "", boardProd = "", biosVer = "";

        try
        {
            using var cs = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            foreach (ManagementObject o in cs.Get())
            {
                sysMfg = o["Manufacturer"]?.ToString()?.Trim() ?? "";
                sysModel = o["Model"]?.ToString()?.Trim() ?? "";
                break;
            }
        }
        catch { }

        try
        {
            using var csp = new ManagementObjectSearcher("SELECT Name FROM Win32_ComputerSystemProduct");
            foreach (ManagementObject o in csp.Get())
            {
                prodName = o["Name"]?.ToString()?.Trim() ?? "";
                break;
            }
        }
        catch { }

        try
        {
            using var bb = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (ManagementObject o in bb.Get())
            {
                boardMfg = o["Manufacturer"]?.ToString()?.Trim() ?? "";
                boardProd = o["Product"]?.ToString()?.Trim() ?? "";
                break;
            }
        }
        catch { }

        try
        {
            using var bios = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            foreach (ManagementObject o in bios.Get())
            {
                biosVer = o["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? "";
                break;
            }
        }
        catch { }

        return new SmbiosIdentity(sysMfg, sysModel, prodName, boardMfg, boardProd, biosVer);
    }

    public static (string ResolutionAndHz, string PanelDescription) ProbePrimaryDisplayInfo()
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
            {
                string hz = dm.dmDisplayFrequency > 0 ? $" · {dm.dmDisplayFrequency}Hz" : "";
                string summary = $"{dm.dmPelsWidth}×{dm.dmPelsHeight}{hz}";
                return (summary, $"{dm.dmPelsWidth} × {dm.dmPelsHeight}{hz}");
            }
        }
        catch { }
        return ("—", "主显示器");
    }

    private const int ENUM_CURRENT_SETTINGS = -1;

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [GeneratedRegex(@"i[3579]-\d{4,5}[A-Z]{0,3}", RegexOptions.IgnoreCase)]
    private static partial Regex IntelCoreRegex();

    [GeneratedRegex(@"Ultra\s+[3579]\s+\d{3}[A-Z]{0,2}", RegexOptions.IgnoreCase)]
    private static partial Regex IntelUltraRegex();

    [GeneratedRegex(@"Ryzen\s+(?:AI\s+)?[3579]\s+\d{4}[A-Z0-9]{0,4}", RegexOptions.IgnoreCase)]
    private static partial Regex AmdRyzenRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

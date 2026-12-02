using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mechrevo.Contracts;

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
    string UserNotice,
    HardwareCompatibilityTier Tier = HardwareCompatibilityTier.Blocked,
    string HardwareFingerprint = "")
{
    public bool CanUnlockExperimental => Tier == HardwareCompatibilityTier.ExperimentalCandidate;
    public bool IsExperimentalUnlocked => Tier == HardwareCompatibilityTier.ExperimentalUnlocked;
}

/// <summary>
/// Pure, deterministic SMBIOS model resolver &amp; Three-Tier Hardware Compatibility Gate (ADR-0007 / ADR-0009).
/// 1. Verified: Explicitly verified hardware profiles (or placeholder SMBIOS with verified Mechrevo EC ProjectId).
/// 2. ExperimentalCandidate / ExperimentalUnlocked: Unverified Mechrevo / Uniwill / TongFang laptops with
///    an active EC channel or OEM environment — locked by default, opt-in unlockable with SMBIOS-bound consent.
/// 3. Blocked: Unrelated PCs (e.g. third-party desktops/laptops) — strictly locked without unlock option.
/// Always preserves real SMBIOS model names so sharing an EC ProjectId never mislabels another model as Kuangshi 16 Pro.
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

    /// <summary>
    /// Computes an anonymous deterministic hardware fingerprint from SMBIOS platform fields
    /// (never uses serial numbers, UUIDs, usernames, or computer names).
    /// </summary>
    public static string ComputeHardwareFingerprint(SmbiosIdentity smbios)
    {
        static string Norm(string? s) => string.IsNullOrWhiteSpace(s) ? "" : WhitespaceRegex().Replace(s.Trim(), " ").ToUpperInvariant();
        string payload = string.Join("|",
            Norm(smbios.SystemManufacturer),
            Norm(smbios.SystemModel),
            Norm(smbios.ProductName),
            Norm(smbios.BaseBoardManufacturer),
            Norm(smbios.BaseBoardProduct));

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..16];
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
        bool forceCompatible = false,
        bool oemEnvironmentDetected = false,
        string? acceptedExperimentalFingerprint = null)
    {
        string fingerprint = ComputeHardwareFingerprint(smbios);
        var matchedBySmbios = MatchVerifiedProfileBySmbios(smbios);
        bool isMechrevoVendor = IsMechrevoPlatformVendor(smbios);
        bool hasDistinctModel = HasDistinctRealModelName(smbios);

        // Fallback to EC ProjectId ONLY when SMBIOS lacks a real model string (all placeholders)
        // so another Mechrevo laptop sharing ProjectId 16 (e.g. Aurora X) is NEVER mislabeled as Kuangshi 16 Pro.
        VerifiedHardwareProfile? matchedProfile = matchedBySmbios;
        if (matchedProfile is null && !hasDistinctModel && isMechrevoVendor && ecChannelReady && ecProjectId.HasValue)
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

        if (forceCompatible || matchedProfile is not null)
        {
            return new HardwareCompatibilityResult(
                IsCompatible: true,
                MatchedProfileId: matchedProfile?.ProfileId ?? "DEV_OVERRIDE",
                ShortModelName: shortName,
                FullModelName: fullName,
                UserNotice: "",
                Tier: HardwareCompatibilityTier.Verified,
                HardwareFingerprint: fingerprint);
        }

        // Tier 2: Unverified Mechrevo / Uniwill / TongFang platform with EC channel or OEM environment
        bool isExperimentalEligible =
            (isMechrevoVendor && (ecChannelReady || oemEnvironmentDetected)) ||
            (ecChannelReady && ecProjectId.HasValue && ecProjectId.Value > 0);

        if (isExperimentalEligible)
        {
            bool unlocked = !string.IsNullOrWhiteSpace(acceptedExperimentalFingerprint) &&
                            string.Equals(acceptedExperimentalFingerprint.Trim(), fingerprint, StringComparison.OrdinalIgnoreCase);

            return new HardwareCompatibilityResult(
                IsCompatible: unlocked,
                MatchedProfileId: unlocked ? "EXPERIMENTAL" : "",
                ShortModelName: shortName,
                FullModelName: fullName,
                UserNotice: unlocked ? "试验性兼容模式已启用" : "同平台待验证机型 · 可解锁试验性兼容模式",
                Tier: unlocked ? HardwareCompatibilityTier.ExperimentalUnlocked : HardwareCompatibilityTier.ExperimentalCandidate,
                HardwareFingerprint: fingerprint);
        }

        // Tier 3: Unrelated PC — strictly blocked
        return new HardwareCompatibilityResult(
            IsCompatible: false,
            MatchedProfileId: "",
            ShortModelName: shortName,
            FullModelName: fullName,
            UserNotice: "暂不支持此机型",
            Tier: HardwareCompatibilityTier.Blocked,
            HardwareFingerprint: fingerprint);
    }

    private static bool HasDistinctRealModelName(SmbiosIdentity smbios)
    {
        return !IsPlaceholderValue(smbios.SystemModel) ||
               !IsPlaceholderValue(smbios.ProductName) ||
               !IsPlaceholderValue(smbios.BaseBoardProduct);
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

        string sysModel = !IsPlaceholderValue(smbios.SystemModel) ? smbios.SystemModel.Trim() : "";
        string prodName = !IsPlaceholderValue(smbios.ProductName) ? smbios.ProductName.Trim() : "";
        string boardProd = !IsPlaceholderValue(smbios.BaseBoardProduct) ? smbios.BaseBoardProduct.Trim() : "";

        // Prefer SystemModel / ProductName (matching OEM Win32_ComputerSystem.Model), fall back to BaseBoardProduct
        string primary = !string.IsNullOrEmpty(sysModel)
            ? sysModel
            : (!string.IsNullOrEmpty(prodName) ? prodName : boardProd);

        if (string.IsNullOrWhiteSpace(primary))
        {
            string fallback = string.IsNullOrEmpty(vendor) ? "当前电脑" : $"{vendor} 笔记本";
            return (fallback, fallback);
        }

        // If ProductName carries an extra distinct code (e.g. SystemModel="JiaoLong 16 Pro", ProductName="JL16P"), include it in FullName
        string fullCore = primary;
        if (!string.IsNullOrEmpty(sysModel) &&
            !string.IsNullOrEmpty(prodName) &&
            !sysModel.Contains(prodName, StringComparison.OrdinalIgnoreCase) &&
            !prodName.Contains(sysModel, StringComparison.OrdinalIgnoreCase))
        {
            fullCore = $"{sysModel} ({prodName})";
        }

        string combinedShort = !string.IsNullOrEmpty(vendor) && !primary.Contains(vendor, StringComparison.OrdinalIgnoreCase)
            ? $"{vendor} {primary}"
            : primary;
        string combinedFull = !string.IsNullOrEmpty(vendor) && !fullCore.Contains(vendor, StringComparison.OrdinalIgnoreCase)
            ? $"{vendor} {fullCore}"
            : fullCore;

        string shortName = combinedShort.Length > 34 ? combinedShort[..34].TrimEnd() + "…" : combinedShort;
        return (shortName, combinedFull);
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

    public static SmbiosIdentity ProbeCurrentSmbiosIdentity() => ProbeCurrentSmbiosIdentityDetailed().Identity;

    public static (SmbiosIdentity Identity, bool AllQueriesSucceeded) ProbeCurrentSmbiosIdentityDetailed()
    {
        string sysMfg = "", sysModel = "", prodName = "", boardMfg = "", boardProd = "", biosVer = "";
        bool csOk = false, cspOk = false, bbOk = false, biosOk = false;

        try
        {
            using var cs = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            foreach (ManagementObject o in cs.Get())
            {
                sysMfg = o["Manufacturer"]?.ToString()?.Trim() ?? "";
                sysModel = o["Model"]?.ToString()?.Trim() ?? "";
                break;
            }
            csOk = true;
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
            cspOk = true;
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
            bbOk = true;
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
            biosOk = true;
        }
        catch { }

        return (new SmbiosIdentity(sysMfg, sysModel, prodName, boardMfg, boardProd, biosVer), csOk && cspOk && bbOk && biosOk);
    }

    public static string ProbeEcFirmwareVersion()
    {
        try
        {
            using var bios = new ManagementObjectSearcher("SELECT EmbeddedControllerMajorVersion, EmbeddedControllerMinorVersion FROM Win32_BIOS");
            foreach (ManagementObject o in bios.Get())
            {
                if (o["EmbeddedControllerMajorVersion"] is not null && o["EmbeddedControllerMinorVersion"] is not null)
                {
                    int maj = Convert.ToInt32(o["EmbeddedControllerMajorVersion"]);
                    int min = Convert.ToInt32(o["EmbeddedControllerMinorVersion"]);
                    if (maj >= 0 && maj < 255 && min >= 0 && min < 255 && (maj > 0 || min > 0))
                        return $"{maj}.{min:D2}";
                }
                break;
            }
        }
        catch { }
        return "";
    }

    /// <summary>
    /// Extracts the 7-character PnP/EDID panel hardware ID (e.g. BOE0A3B, CSO1620, LGD0706, AUO9799)
    /// from WMI WmiMonitorID (preferring built-in / active panels).
    /// </summary>
    public static string ProbePrimaryPanelHardwareId()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, Active FROM WmiMonitorID");
            string fallback = "";
            foreach (ManagementObject o in searcher.Get())
            {
                string inst = o["InstanceName"]?.ToString() ?? "";
                string id = ParseMonitorHardwareId(inst);
                if (string.IsNullOrEmpty(id)) continue;

                bool active = o["Active"] is bool b && b;
                if (active) return id;
                if (string.IsNullOrEmpty(fallback)) fallback = id;
            }
            if (!string.IsNullOrEmpty(fallback)) return fallback;
        }
        catch { }
        return "";
    }

    public static string ParseMonitorHardwareId(string? instanceOrDeviceId)
    {
        if (string.IsNullOrWhiteSpace(instanceOrDeviceId)) return "";
        var m = MonitorHardwareIdRegex().Match(instanceOrDeviceId);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : "";
    }

    public static (string ResolutionAndHz, string PanelDescription, string PanelHardwareId) ProbePrimaryDisplayInfo()
    {
        string panelId = ProbePrimaryPanelHardwareId();
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
            {
                string hz = dm.dmDisplayFrequency > 0 ? $" · {dm.dmDisplayFrequency}Hz" : "";
                string summary = $"{dm.dmPelsWidth}×{dm.dmPelsHeight}{hz}";
                string desc = string.IsNullOrEmpty(panelId)
                    ? $"{dm.dmPelsWidth} × {dm.dmPelsHeight}{hz}"
                    : $"{dm.dmPelsWidth} × {dm.dmPelsHeight}{hz} ({panelId})";
                return (summary, desc, panelId);
            }
        }
        catch { }
        return ("—", string.IsNullOrEmpty(panelId) ? "主显示器" : $"主显示器 ({panelId})", panelId);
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

    [GeneratedRegex(@"(?:DISPLAY|MONITOR)\\([A-Z]{3}[0-9A-F]{4})(?:\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MonitorHardwareIdRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

using System.Diagnostics;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Mechrevo.Contracts;
using Microsoft.Win32;

namespace Mechrevo.Hardware.Core;

public sealed record OemStartupDiagnosticEntry(string Kind, string Name, string State);

/// <summary>
/// Dynamically locates Mechrevo / Uniwill / TongFang OEM Control Center installations,
/// GPUInfoDLL.dll, factory ICCProfile directories, and read-only OEM autostart inventory
/// without hardcoding a single model directory name (ADR-0009).
/// </summary>
public static partial class OemEnvironmentDiscovery
{
    public static readonly string[] KnownOemServiceNames =
    {
        "GCUBridge",
        "MyUNIWillService",
        "UniwillService",
        "ControlCenterService",
        "GamingCenterService",
        "MechrevoControlService"
    };

    private static readonly string[] KernelDriverExclusions =
    {
        "UWACPIDriver",
        "ACPIDriver",
        "ACPI",
        "SparkIO"
    };

    private static readonly string[] OemIdentityTokens =
    {
        "ControlCenter",
        "GamingCenter",
        "GCUBridge",
        "GCUService",
        "Uniwill",
        "MyControlCenter",
        "SystrayComponent",
        "OSDTpDetect",
        "机械革命电竞控制台",
        "机械革命控制中心"
    };

    private static readonly string[] ExcludedNonOemTokens =
    {
        "Mechrevo.Console",
        "Mechrevo.TrayOsd",
        "Mechrevo.Service",
        "MechrevoConsole",
        "MechrevoTrayOsd",
        "Microsoft.GamingApp",
        "Microsoft.GamingServices",
        "Microsoft.Xbox",
        "GamingServices",
        "Hecate",
        "Asus",
        "Razer",
        "Logitech"
    };

    public static bool IsExcludedNonOemString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var ex in ExcludedNonOemTokens)
        {
            if (text.Contains(ex, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsKernelDriverName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        foreach (var k in KernelDriverExclusions)
        {
            if (trimmed.Equals(k, StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("ACPIDriver", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool MatchesOemControlCenterToken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsExcludedNonOemString(text) || IsKernelDriverName(text))
            return false;

        foreach (var tok in OemIdentityTokens)
        {
            if (text.Contains(tok, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true if an OEM Mechrevo / Uniwill / TongFang control center, registry marker,
    /// or ACPI driver installation is detected on this machine.
    /// </summary>
    public static bool DetectOemEnvironmentInstalled()
    {
        try
        {
            using var gcKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OEM\GamingCenter2", writable: false);
            if (gcKey is not null) return true;
        }
        catch { }

        foreach (var svc in KnownOemServiceNames)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svc}", writable: false);
                if (k is not null) return true;
            }
            catch { }
        }

        try
        {
            using var acpiKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\UWACPIDriver", writable: false)
                             ?? Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ACPIDriver", writable: false);
            if (acpiKey is not null) return true;
        }
        catch { }

        return FindOemInstallDirectories().Count > 0;
    }

    /// <summary>
    /// Discovers OEM Control Center installation directories from installed OEM services and Program Files\OEM.
    /// </summary>
    public static List<string> FindOemInstallDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(path.Trim().Trim('"'));
                if (Directory.Exists(full) && seen.Add(full))
                    dirs.Add(full);
            }
            catch { }
        }

        // 1. Resolve from OEM Windows service ImagePath (e.g. GCUBridge / UniwillService)
        foreach (var svcName in KnownOemServiceNames)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svcName}", writable: false);
                if (key?.GetValue("ImagePath") is string raw && !string.IsNullOrWhiteSpace(raw))
                {
                    string exePath = ExtractExecutablePath(raw);
                    string? dir = Path.GetDirectoryName(exePath);
                    TryAddDir(dir);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        TryAddDir(Path.Combine(dir, "MyControlCenter"));
                        TryAddDir(Directory.GetParent(dir)?.FullName);
                    }
                }
            }
            catch { }
        }

        // 2. Scan standard Program Files\OEM and Program Files (x86)\OEM roots
        string[] oemRoots =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OEM"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OEM")
        };

        foreach (var root in oemRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var child in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(child);
                    if (MatchesOemControlCenterToken(name) ||
                        Directory.Exists(Path.Combine(child, "UniwillService")) ||
                        Directory.Exists(Path.Combine(child, "MyControlCenter")) ||
                        File.Exists(Path.Combine(child, "GPUInfoDLL.dll")))
                    {
                        TryAddDir(child);
                        TryAddDir(Path.Combine(child, "UniwillService"));
                        TryAddDir(Path.Combine(child, "UniwillService", "MyControlCenter"));
                        TryAddDir(Path.Combine(child, "MyControlCenter"));
                    }
                }
            }
            catch { }
        }

        return dirs;
    }

    public static string? FindOemGpuInfoDllPath()
    {
        foreach (var dir in FindOemInstallDirectories())
        {
            string candidate = Path.Combine(dir, "GPUInfoDLL.dll");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public static List<string> FindOemIccProfileDirectories()
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in FindOemInstallDirectories())
        {
            string candidate = Path.Combine(dir, "ICCProfile");
            if (Directory.Exists(candidate) && seen.Add(candidate))
                results.Add(candidate);
        }
        return results;
    }

    /// <summary>
    /// Probes detected OEM services, UWP StartupTasks, Run keys, and scheduled tasks (read-only)
    /// for diagnostic reporting and troubleshooting.
    /// </summary>
    public static List<OemStartupDiagnosticEntry> ProbeOemStartupInventory()
    {
        var list = new List<OemStartupDiagnosticEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(string kind, string name, string state)
        {
            if (seen.Add($"{kind}|{name}"))
                list.Add(new OemStartupDiagnosticEntry(kind, name, state));
        }

        // 1. OEM user-mode Windows Services
        try
        {
            using var servicesRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services", writable: false);
            if (servicesRoot is not null)
            {
                foreach (var svcName in servicesRoot.GetSubKeyNames())
                {
                    if (IsExcludedNonOemString(svcName) || IsKernelDriverName(svcName)) continue;
                    bool nameHit = KnownOemServiceNames.Contains(svcName, StringComparer.OrdinalIgnoreCase);
                    string? imgPath = null;
                    int startVal = -1;
                    int typeVal = 0;

                    try
                    {
                        using var sk = servicesRoot.OpenSubKey(svcName, writable: false);
                        if (sk is null) continue;
                        typeVal = sk.GetValue("Type") is int t ? t : 0;
                        // Skip kernel drivers (1=KernelDriver, 2=FileSystemDriver)
                        if ((typeVal & 0x03) != 0 && (typeVal & 0x30) == 0) continue;
                        imgPath = sk.GetValue("ImagePath")?.ToString();
                        startVal = sk.GetValue("Start") is int st ? st : -1;
                    }
                    catch { continue; }

                    bool pathHit = !string.IsNullOrWhiteSpace(imgPath) &&
                                   imgPath.Contains(@"\OEM\", StringComparison.OrdinalIgnoreCase) &&
                                   MatchesOemControlCenterToken(imgPath);
                    if (!nameHit && !pathHit) continue;

                    string startLabel = startVal switch
                    {
                        2 => "Auto",
                        3 => "Manual",
                        4 => "Disabled",
                        _ => startVal.ToString()
                    };
                    string runState = "Unknown";
                    try
                    {
                        using var sc = new ServiceController(svcName);
                        runState = sc.Status.ToString();
                    }
                    catch { }

                    AddUnique("Service", svcName, $"{startLabel} / {runState}");
                }
            }
        }
        catch { }

        // 2. UWP StartupTasks in HKCU
        try
        {
            const string uwpRootPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
            using var uwpRoot = Registry.CurrentUser.OpenSubKey(uwpRootPath, writable: false);
            if (uwpRoot is not null)
            {
                foreach (var pkgName in uwpRoot.GetSubKeyNames())
                {
                    if (!MatchesOemControlCenterToken(pkgName)) continue;
                    using var pkgKey = uwpRoot.OpenSubKey(pkgName, writable: false);
                    if (pkgKey is null) continue;
                    foreach (var taskName in pkgKey.GetSubKeyNames())
                    {
                        using var tk = pkgKey.OpenSubKey(taskName, writable: false);
                        if (tk?.GetValue("State") is int stateVal)
                        {
                            string stLabel = stateVal switch
                            {
                                0 => "Disabled(0)",
                                1 => "DisabledByUser(1)",
                                2 => "Enabled(2)",
                                3 => "DisabledByPolicy(3)",
                                _ => $"State({stateVal})"
                            };
                            AddUnique("UWP StartupTask", $"{pkgName}\\{taskName}", stLabel);
                        }
                    }
                }
            }
        }
        catch { }

        // 3. Win32 Run keys (HKLM / HKLM WOW6432 / HKCU)
        (RegistryKey Hive, string HiveLabel, string RunPath, string ApprovedPath)[] runSpecs =
        {
            (Registry.LocalMachine, "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            (Registry.LocalMachine, "HKLM32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"),
            (Registry.CurrentUser, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run")
        };

        foreach (var spec in runSpecs)
        {
            try
            {
                using var rk = spec.Hive.OpenSubKey(spec.RunPath, writable: false);
                if (rk is null) continue;
                using var ak = spec.Hive.OpenSubKey(spec.ApprovedPath, writable: false);
                foreach (var valName in rk.GetValueNames())
                {
                    string valData = rk.GetValue(valName)?.ToString() ?? "";
                    if (IsExcludedNonOemString(valName) || IsExcludedNonOemString(valData)) continue;
                    bool isOem = MatchesOemControlCenterToken(valName) ||
                                 MatchesOemControlCenterToken(valData) ||
                                 valData.Contains(@"\OEM\", StringComparison.OrdinalIgnoreCase);
                    if (!isOem) continue;

                    string approved = "Enabled";
                    if (ak?.GetValue(valName) is byte[] bytes && bytes.Length >= 1 && (bytes[0] & 0x01) != 0)
                        approved = "Disabled(StartupApproved)";

                    AddUnique($"Run ({spec.HiveLabel})", valName, approved);
                }
            }
            catch { }
        }

        // 4. Startup folder shortcuts (.lnk filenames only — privacy safe)
        string[] startupFolders =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            Environment.GetFolderPath(Environment.SpecialFolder.Startup)
        };
        foreach (var folder in startupFolders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.GetFiles(folder, "*.lnk"))
                {
                    string name = Path.GetFileName(file);
                    if (MatchesOemControlCenterToken(name))
                        AddUnique("StartupFolder", name, "Present");
                }
            }
            catch { }
        }

        return list;
    }

    /// <summary>
    /// Builds a privacy-sanitized Markdown compatibility diagnostic report suitable for GitHub Issues.
    /// Explicitly omits serial numbers, UUIDs, Windows usernames, computer names, and MAC addresses.
    /// </summary>
    public static string BuildSanitizedDiagnosticReport(
        ConsoleFullState state,
        string appVersion,
        IReadOnlyList<OemStartupDiagnosticEntry>? oemEntries = null,
        HardwareDiagnosticSnapshot? deep = null)
    {
        var c = state.Capabilities;
        var t = state.Telemetry;
        IReadOnlyList<OemStartupDiagnosticEntry> entries = oemEntries
            ?? (deep is not null && deep.OemStartupEntries.Count > 0
                ? deep.OemStartupEntries.Select(e => new OemStartupDiagnosticEntry(e.Kind, e.Name, e.State)).ToList()
                : ProbeOemStartupInventory());

        string tierLabel = c.CompatibilityTier switch
        {
            HardwareCompatibilityTier.Verified => "Verified (已验证机型)",
            HardwareCompatibilityTier.ExperimentalUnlocked => "ExperimentalUnlocked (试验性兼容 · 已解锁)",
            HardwareCompatibilityTier.ExperimentalCandidate => "ExperimentalCandidate (同平台待验证 · 未解锁)",
            _ => "Blocked (未适配已锁定)"
        };

        string SafeField(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "(empty)";
            return SanitizeUserPaths(value.Trim());
        }

        var sb = new StringBuilder();
        sb.AppendLine("### 机械革命控制台 · 机型适配深度诊断报告（已自动去敏）");
        sb.AppendLine();
        sb.AppendLine($"- **软件版本**：`{SafeField(appVersion)}`");
        sb.AppendLine($"- **适配状态**：`{tierLabel}`");
        sb.AppendLine($"- **识别机型名称**：`{SafeField(c.ShortModelName)}` / `{SafeField(c.DeviceModel)}`");
        sb.AppendLine($"- **硬件指纹（匿名哈希）**：`{SafeField(c.CompatibilityFingerprint)}`");
        if (deep is not null)
            HardwareDiagnosticCollector.AppendDeepOverviewLines(sb, deep);
        sb.AppendLine();
        sb.AppendLine("#### SMBIOS 与主板信息");
        sb.AppendLine($"- `SystemManufacturer`：`{SafeField(c.SystemManufacturer)}`");
        sb.AppendLine($"- `SystemModel`：`{SafeField(c.SystemModel)}`");
        sb.AppendLine($"- `ProductName`：`{SafeField(c.ProductName)}`");
        sb.AppendLine($"- `BaseBoardManufacturer`：`{SafeField(c.BaseBoardManufacturer)}`");
        sb.AppendLine($"- `BaseBoardProduct`：`{SafeField(c.BaseBoardProduct)}`");
        sb.AppendLine($"- `BiosVersion`：`{SafeField(c.BiosVersion)}`");
        sb.AppendLine($"- `EcVersion`：`{(string.IsNullOrWhiteSpace(c.EcVersion) ? "(unavailable)" : SafeField(c.EcVersion))}`");
        sb.AppendLine($"- `EcProjectId`：`{(c.ProjectId > 0 ? c.ProjectId.ToString() : "(unavailable)")}`");
        sb.AppendLine();
        sb.AppendLine("#### 核心硬件与面板");
        sb.AppendLine($"- **处理器**：`{SafeField(c.CpuName)}`");
        sb.AppendLine($"- **独立显卡**：`{SafeField(c.DGpuName)}`");
        sb.AppendLine($"- **核显**：`{SafeField(c.IGpuName)}`");
        sb.AppendLine($"- **内置屏幕**：`{SafeField(c.PanelModel)}` (HardwareId: `{(string.IsNullOrWhiteSpace(c.PanelHardwareId) ? "(unavailable)" : SafeField(c.PanelHardwareId))}`)");
        sb.AppendLine($"- **内存 / 电源**：`{(t.RamTotalGb > 0 ? $"{t.RamTotalGb:0} GB" : "—")}` / `{(c.AdapterWatts > 0 ? $"{c.AdapterWatts}W" : "—")}`");
        sb.AppendLine();
        sb.AppendLine("#### 底层通道状态");
        sb.AppendLine($"- `AcpiDriverReady`：`{c.AcpiDriverReady}`");
        sb.AppendLine($"- `UefiReady`：`{c.UefiReady}`");
        sb.AppendLine($"- `NvApiReady`：`{c.NvApiReady}`");
        sb.AppendLine($"- `ElevatedServiceRunning`：`{state.Takeover.NewServiceRunning}`");
        sb.AppendLine($"- `OemEnvironmentDetected`：`{c.OemEnvironmentDetected}`");
        sb.AppendLine($"- `MuxState`：`Current={state.General.CurrentMuxMode}` | `Pending={state.General.PendingMuxMode?.ToString() ?? "None"}` | `Capability={state.General.MuxSwitchCapability}`");
        sb.AppendLine();

        if (deep is not null)
        {
            HardwareDiagnosticCollector.AppendDeepDiagnosticsMarkdown(sb, deep, c);
        }

        sb.AppendLine("#### 原厂控制台与自启入口检测");
        if (entries.Count == 0)
        {
            sb.AppendLine("- 未检测到已注册的原厂控制中心服务或自启项");
        }
        else
        {
            foreach (var item in entries)
            {
                sb.AppendLine($"- `{SafeField(item.Kind)}` · `{SafeField(item.Name)}` → `{SafeField(item.State)}`");
            }
        }
        sb.AppendLine();

        HardwareDiagnosticCollector.AppendCommunityChecklistMarkdown(sb);
        sb.AppendLine("> 注：本报告全部为只读探测，不包含设备序列号、UUID、USB 实例序列号、Windows 用户名、计算机名及任何网络/蓝牙 MAC 地址，可直接粘贴至 GitHub Issue。");

        return sb.ToString();
    }

    public static string SanitizeUserPaths(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return UserProfilePathRegex().Replace(input, @"$1<USER>");
    }

    internal static string ExtractExecutablePath(string rawCommandLine)
    {
        string s = rawCommandLine.Trim();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            if (end > 1) return s[1..end];
        }
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) return s[..(exeIdx + 4)].Trim('"');
        int space = s.IndexOf(' ');
        return space > 0 ? s[..space] : s;
    }

    [GeneratedRegex(@"([A-Za-z]:\\Users\\)[^\\/\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfilePathRegex();
}

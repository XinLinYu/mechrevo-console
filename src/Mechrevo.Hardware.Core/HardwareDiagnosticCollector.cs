using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Mechrevo.Contracts;
using Microsoft.Win32;

namespace Mechrevo.Hardware.Core;

public readonly record struct DiagnosticCopyOutcome(
    bool IsComplete,
    bool DegradedFromElevatedService,
    string ToastTitle,
    string ToastSubtitle);

/// <summary>
/// Strictly read-only, privacy-sanitized deep hardware diagnostic collector for blind remote
/// model adaptation (e.g. Mechrevo Aurora X / JiaoLong / YaoShi without physical hardware).
/// NEVER performs any EC, UEFI NVRAM, NVAPI, or registry writes.
/// </summary>
public static partial class HardwareDiagnosticCollector
{
    private static readonly string[] SafeOemRootKeys =
    {
        "AppType",
        "APPTarget",
        "CustomizeTarget",
        "TitleName",
        "AppVersion",
        "ProjectID",
        "ColorCalibration",
        "DebugMode"
    };

    private static readonly string[] KnownHidLightingVendors =
    {
        "VID_048D", // ITE Tech (TongFang / Uniwill 4-zone & per-key RGB keyboards + lightbars)
        "VID_0C45", // Sonix / Microdia keyboard controllers
        "VID_258A", // Sino Wealth RGB controllers
        "VID_320F", // Evision / RGB keyboard controllers
        "VID_1A2C", // China Resource Semico keyboard controllers
        "VID_1044", // Chu Yuen / OEM HID
        "VID_04F3"  // Elan (touchpad/HID controller)
    };

    private static bool HasReadableEcData(EcRegisterDiagnostic? ec) =>
        ec is not null &&
        (ec.SystemId.HasValue ||
         ec.ProjectId.HasValue ||
         ec.BiosProjectId.HasValue ||
         ec.SupportByte1.HasValue ||
         ec.SupportByte2.HasValue ||
         ec.SupportByte5.HasValue ||
         ec.SupportByte6.HasValue ||
         ec.ApOemByte.HasValue ||
         ec.FanModeControl.HasValue ||
         ec.StatusByte.HasValue ||
         ec.TriggerByte.HasValue ||
         ec.CpuFanRpm >= 0 ||
         ec.GpuFanRpm >= 0);

    public static bool IsUsableUefiCapabilities(UefiCapabilityDiagnostic? uefi, out string invalidityReason)
    {
        invalidityReason = "";
        if (uefi is null)
        {
            invalidityReason = "未读取到 UEFI 能力结构";
            return false;
        }
        if (uefi.RawSize < NativeUefiTransport.MinimumPayloadSize || uefi.RawSize > 4096)
        {
            invalidityReason = $"载荷长度不足或异常（{uefi.RawSize}B < {NativeUefiTransport.MinimumPayloadSize}B）";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(uefi.VariableName) &&
            !uefi.VariableName.Equals(NativeUefiTransport.OemMagicVarName, StringComparison.OrdinalIgnoreCase) &&
            !uefi.VariableName.Equals(NativeUefiTransport.UniwillVarName, StringComparison.OrdinalIgnoreCase))
        {
            invalidityReason = $"未知 UEFI 变量名（{uefi.VariableName}）";
            return false;
        }
        if (uefi.HasValidStructure == false)
        {
            invalidityReason = string.IsNullOrWhiteSpace(uefi.ValidationNote)
                ? "UEFI 载荷结构校验未通过"
                : uefi.ValidationNote;
            return false;
        }
        if (uefi.OemBoardSsid == 0xFFFFFFFFu ||
            uefi.SupportByte == 0xFFFF ||
            uefi.ProjectId == 0xFF ||
            uefi.ApVersionCheck == 0xFF)
        {
            invalidityReason = "UEFI 身份头包含无效保留值（0xFF/0xFFFF/0xFFFFFFFF）";
            return false;
        }

        bool hasValidIdentity =
            uefi.ProjectId is > 0 and < 0xFF ||
            uefi.OemBoardSsid is > 0 and < 0xFFFFFFFFu;
        if (!hasValidIdentity)
        {
            invalidityReason = "UEFI 身份头缺失有效板卡标识（OemBoardSsid 与 ProjectID 均为 0）";
            return false;
        }

        return true;
    }

    public static DiagnosticCopyOutcome EvaluateCopyOutcome(
        HardwareDiagnosticSnapshot? deep,
        bool expectedElevatedService)
    {
        bool hasPrivilege = deep is not null && (deep.CollectedByElevatedService || deep.CollectorIsAdmin);
        bool hasEc = deep is not null &&
                     (deep.NativeAcpiIoctlReady || deep.BiosWmiEcReady) &&
                     HasReadableEcData(deep.EcRegisters);
        string uefiInvalidReason = "";
        bool uefiPayloadValid = deep is not null &&
                                IsUsableUefiCapabilities(deep.UefiCapabilities, out uefiInvalidReason);
        bool hasUefi = deep is not null &&
                       deep.UefiStructAvailable &&
                       uefiPayloadValid;

        if (hasPrivilege && hasEc && hasUefi)
        {
            return new DiagnosticCopyOutcome(
                IsComplete: true,
                DegradedFromElevatedService: false,
                ToastTitle: "完整适配诊断信息已复制",
                ToastSubtitle: "已采集完整硬件规格（含 EC 与 UEFI）并隐去隐私信息，可直接粘贴到反馈页面");
        }

        if (hasPrivilege)
        {
            if (!hasEc && !hasUefi)
            {
                return new DiagnosticCopyOutcome(
                    IsComplete: false,
                    DegradedFromElevatedService: false,
                    ToastTitle: "适配诊断信息已复制（部分采集）",
                    ToastSubtitle: "后台虽具备采集权限，但未能读取有效的 EC 与 UEFI 底层数据，已复制当前可读取的诊断信息（已去敏）");
            }
            if (!hasEc)
            {
                return new DiagnosticCopyOutcome(
                    IsComplete: false,
                    DegradedFromElevatedService: false,
                    ToastTitle: "适配诊断信息已复制（缺少 EC 数据）",
                    ToastSubtitle: "已读取有效 UEFI 配置但未能读取 EC 寄存器，已复制当前诊断信息（已去敏）");
            }
            if (deep!.UefiCapabilities is not null && !uefiPayloadValid)
            {
                return new DiagnosticCopyOutcome(
                    IsComplete: false,
                    DegradedFromElevatedService: false,
                    ToastTitle: "适配诊断信息已复制（UEFI 数据无效）",
                    ToastSubtitle: $"已读取 EC 寄存器，但 UEFI 数据头无效或数据不足（{uefiInvalidReason}），已复制当前可读取的诊断信息（已去敏）");
            }
            return new DiagnosticCopyOutcome(
                IsComplete: false,
                DegradedFromElevatedService: false,
                ToastTitle: "适配诊断信息已复制（缺少 UEFI 数据）",
                ToastSubtitle: "已读取 EC 寄存器但未能读取 UEFI 配置，已复制当前诊断信息（已去敏）");
        }

        if (expectedElevatedService)
        {
            return new DiagnosticCopyOutcome(
                IsComplete: false,
                DegradedFromElevatedService: true,
                ToastTitle: "适配诊断信息已复制（降级采集）",
                ToastSubtitle: "后台硬件服务采集超时或失败，已降级复制当前可读取的基础诊断信息（已去敏）");
        }

        return new DiagnosticCopyOutcome(
            IsComplete: false,
            DegradedFromElevatedService: false,
            ToastTitle: "适配诊断信息已复制",
            ToastSubtitle: "已复制当前可读取的基础诊断信息（已去敏），可直接粘贴反馈");
    }

    public static HardwareDiagnosticSnapshot Collect(
        IEcTransport? ec,
        IUefiTransport? uefi,
        string cpuName,
        bool collectedByElevatedService,
        bool nvControlDllReady)
    {
        bool isAdmin = false;
        try
        {
            isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        var (oemRegPresent, oemMeta, oemItems) = ProbeOemRegistryCapabilities();

        int expectedUefiSize = Marshal.SizeOf<UniwillNvramStruct>();
        int rawUefiSize = 0;
        int rawUefiBytesLen = 0;
        uint uefiWin32Err = 0;
        string uefiVarName = "";
        string uefiProbeDetail = "";
        string uefiDgpuPresentSummary = "";
        UefiCapabilityDiagnostic? uefiDiag = null;
        if (uefi is not null)
        {
            try
            {
                var uefiRes = uefi.TryReadRawBytesDetailed(out var rawBytes);
                rawUefiSize = uefiRes.RawSize;
                rawUefiBytesLen = rawBytes.Length;
                uefiWin32Err = uefiRes.Win32Error;
                uefiVarName = string.IsNullOrWhiteSpace(uefiRes.VariableName) ? uefi.ActiveVariableName : uefiRes.VariableName;
                if (uefiRes.Success && rawBytes.Length > 0 && rawUefiSize > 0)
                {
                    uefiDiag = ParseUefiCapabilities(rawBytes, rawUefiSize, uefiVarName);
                    string resolvedVar = string.IsNullOrWhiteSpace(uefiVarName) ? "UniWillVariable" : uefiVarName;
                    uefiProbeDetail = IsUsableUefiCapabilities(uefiDiag, out string invalidReason)
                        ? $"OK | Var={resolvedVar} | Buf={uefiRes.BufferSizeUsed}B"
                        : $"InvalidPayload({invalidReason}) | Var={resolvedVar} | Raw={rawUefiSize}B | Buf={uefiRes.BufferSizeUsed}B";
                }
                if (!uefiRes.Success || rawBytes.Length == 0 || rawUefiSize <= 0)
                {
                    uefiProbeDetail = ProbeFallbackUefiVariables(uefi, uefiRes);
                }

                var dgpuProbe = uefi.TryReadVariableByGuid(NativeUefiTransport.OemDgpuPresentVarName, NativeUefiTransport.UniwillVarGuid, out var dgpuBytes);
                if (dgpuProbe.Success && dgpuBytes.Length > 0)
                {
                    string hexPreview = BitConverter.ToString(dgpuBytes, 0, Math.Min(dgpuBytes.Length, 16));
                    uefiDgpuPresentSummary = $"Found({dgpuProbe.RawSize}B): {hexPreview}";
                }
                if (!dgpuProbe.Success && dgpuProbe.Win32Error != 0)
                {
                    uefiDgpuPresentSummary = $"{dgpuProbe.FailureKind}(Win32={dgpuProbe.Win32Error})";
                }
            }
            catch (Exception ex)
            {
                uefiProbeDetail = $"Exception={ex.GetType().Name}";
            }
        }

        bool nativeIoctl = ec?.NativeIoctlAvailable ?? false;
        bool biosWmi = ec?.BiosWmiAvailable ?? false;
        EcRegisterDiagnostic? ecDiag = null;
        string smartApcSummary = "";
        if (ec is { IsAvailable: true })
        {
            try { ecDiag = ProbeEcRegisters(ec); }
            catch { }
            try
            {
                if (ec.NativeIoctlAvailable && ec.TryReadSmartApcTable(out var apc))
                {
                    string ctgpText = apc.ConfigurableTgpRange == 0xFF ? "n/a(0xFF)" : $"{apc.ConfigurableTgpRange}W";
                    string dbText = apc.DynamicBoost == 0xFF ? "n/a(0xFF)" : $"{apc.DynamicBoost}W";
                    smartApcSummary = $"PL1={apc.Pl1}W, PL2={apc.Pl2}W, PL4={apc.Pl4}W, Tcc={apc.TccOffset}, cTGP(range)={ctgpText}, DB={dbText}, TargetT={apc.TargetTemperature}°C, DefaultTGP={apc.DefaultTgp}W, DbCpuTdp={apc.DynamicBoostCpuTdp}W";
                }
            }
            catch { }
        }

        string platformVendor = DetectPlatformVendor(cpuName, oemItems);
        var gpuBounds = ProbeGpuPowerBounds(nvControlDllReady);
        var oemNativeModules = ProbeOemNativeModuleExports();
        var acpiWmiClasses = ProbeRootWmiOemClasses();
        var displayTopologyLines = GeneralDevicesEngine.ProbeOsDisplayGpuTopology().DiagnosticLines;
        var hidDevices = ProbeHidLightingDevices();
        var iccFiles = ProbeDiscoveredIccFileNames();
        var startupEntries = OemEnvironmentDiscovery.ProbeOemStartupInventory()
            .Select(e => new OemStartupDiagnosticRecord(e.Kind, e.Name, e.State))
            .ToList();
        BluetoothDiagnosticSummary? btDiag = collectedByElevatedService ? null : ProbeSession1BluetoothDiagnostics();

        return new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = collectedByElevatedService,
            CollectorIsAdmin = isAdmin,
            OsVersion = Environment.OSVersion.VersionString,
            PlatformVendor = platformVendor,
            NativeAcpiIoctlReady = nativeIoctl,
            BiosWmiEcReady = biosWmi,
            UefiStructAvailable = uefiDiag is not null &&
                                  rawUefiSize >= NativeUefiTransport.MinimumPayloadSize &&
                                  rawUefiBytesLen >= NativeUefiTransport.MinimumPayloadSize &&
                                  IsUsableUefiCapabilities(uefiDiag, out _),
            UefiVariableName = uefiVarName,
            UefiRawSize = rawUefiSize,
            UefiExpectedSize = expectedUefiSize,
            UefiWin32Error = uefiWin32Err,
            UefiProbeDetail = uefiProbeDetail,
            UefiDgpuPresentSummary = uefiDgpuPresentSummary,
            SmartApcTableSummary = smartApcSummary,
            OemGpuDllFound = !string.IsNullOrEmpty(OemEnvironmentDiscovery.FindOemGpuInfoDllPath()),
            NvControlDllReady = nvControlDllReady,
            OemRegistryPresent = oemRegPresent,
            OemMetaValues = oemMeta,
            OemItemSupport = oemItems,
            UefiCapabilities = uefiDiag,
            EcRegisters = ecDiag,
            GpuBounds = gpuBounds,
            OemNativeModules = oemNativeModules,
            AcpiWmiClasses = acpiWmiClasses,
            DisplayTopologyLines = displayTopologyLines,
            HidLightingDevices = hidDevices,
            DiscoveredIccFiles = iccFiles,
            OemStartupEntries = startupEntries,
            Bluetooth = btDiag
        };
    }

    /// <summary>
    /// Merges Session-1 HKCU startup entries (UWP StartupTasks, HKCU Run, user Startup folder),
    /// discovered ICC profile filenames, and Session-1 privacy-sanitized Bluetooth probe diagnostics
    /// into a snapshot collected by the Session-0 elevated service.
    /// </summary>
    public static HardwareDiagnosticSnapshot MergeSession1Data(HardwareDiagnosticSnapshot backend)
    {
        var mergedEntries = new List<OemStartupDiagnosticRecord>(backend.OemStartupEntries);
        var seen = new HashSet<string>(
            mergedEntries.Select(e => $"{e.Kind}|{e.Name}"),
            StringComparer.OrdinalIgnoreCase);

        foreach (var local in OemEnvironmentDiscovery.ProbeOemStartupInventory())
        {
            if (seen.Add($"{local.Kind}|{local.Name}"))
                mergedEntries.Add(new OemStartupDiagnosticRecord(local.Kind, local.Name, local.State));
        }

        var mergedIcc = new HashSet<string>(backend.DiscoveredIccFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var file in ProbeDiscoveredIccFileNames())
            mergedIcc.Add(file);

        var btDiag = backend.Bluetooth ?? ProbeSession1BluetoothDiagnostics();
        var mergedTopology = new List<string>(backend.DisplayTopologyLines);
        var topoSeen = new HashSet<string>(mergedTopology, StringComparer.OrdinalIgnoreCase);
        foreach (var line in GeneralDevicesEngine.ProbeOsDisplayGpuTopology().DiagnosticLines)
        {
            if (topoSeen.Add(line)) mergedTopology.Add(line);
        }

        return backend with
        {
            OemStartupEntries = mergedEntries,
            DiscoveredIccFiles = mergedIcc.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            DisplayTopologyLines = mergedTopology,
            Bluetooth = btDiag
        };
    }

    private static BluetoothDiagnosticSummary? ProbeSession1BluetoothDiagnostics()
    {
        try
        {
            using var cts = new CancellationTokenSource(3200);
            var svc = new BluetoothDeviceService();
            var overrides = ConsoleStateStore.TryReadSnapshot(ConsolePaths.StateFilePath)?.Preferences?.WirelessUsbOverrides;
            var snap = svc.CaptureFastSnapshotAsync(overrides, cts.Token).GetAwaiter().GetResult();
            return snap.Diagnostics;
        }
        catch
        {
            return null;
        }
    }

    private static string ProbeFallbackUefiVariables(IUefiTransport uefi, UefiReadResult primary)
    {
        var notes = new List<string> { $"Primary={primary.FailureKind}(Win32={primary.Win32Error},Buf={primary.BufferSizeUsed}B)" };
        (string Name, string Guid)[] candidates =
        {
            (NativeUefiTransport.OemMagicVarName, NativeUefiTransport.UniwillVarGuid),
            (NativeUefiTransport.UniwillVarName, NativeUefiTransport.UniwillVarGuid),
            (NativeUefiTransport.OemMagicDoorVarName, NativeUefiTransport.UniwillVarGuid),
            (NativeUefiTransport.OemDgpuPresentVarName, NativeUefiTransport.UniwillVarGuid),
            ("OemVariable", NativeUefiTransport.UniwillVarGuid),
            ("UniwillSetup", NativeUefiTransport.UniwillVarGuid),
            ("Setup", "{ec87d643-eba4-4bb5-a1e5-3f3e36b20da9}")
        };

        foreach (var (name, guid) in candidates)
        {
            var probe = uefi.TryReadVariableByGuid(name, guid, out _);
            if (probe.Success)
            {
                notes.Add($"{name}=Found({probe.RawSize}B)");
            }
            if (!probe.Success && probe.Win32Error != 203 && probe.Win32Error != 0)
            {
                notes.Add($"{name}=Err({probe.Win32Error})");
            }
        }
        return string.Join(" | ", notes);
    }

    /// <summary>
    /// Pure read-only managed PE Export Directory reader for discovered OEM hardware bridge DLLs.
    /// NEVER calls LoadLibrary or executes any native code from third-party/OEM binaries.
    /// </summary>
    public static List<string> ProbeOemNativeModuleExports()
    {
        var results = new List<string>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool IsInterestingDll(string fileName)
        {
            if (fileName.StartsWith("api-ms-", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("msvcp", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("ucrt", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Newtonsoft.", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string[] tokens = { "UEFI", "WMI", "ACPI", "GPU", "EC", "BIOS", "NVRAM", "MUX", "Uniwill", "Fan", "RGB", "KB", "Light", "Control", "Driver", "Bridge", "System" };
            return tokens.Any(t => fileName.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var dir in OemEnvironmentDiscovery.FindOemInstallDirectories())
        {
            try
            {
                var dllPaths = new List<string>(Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly));
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    try { dllPaths.AddRange(Directory.EnumerateFiles(sub, "*.dll", SearchOption.TopDirectoryOnly)); }
                    catch { }
                }

                foreach (var dllPath in dllPaths.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    if (results.Count >= 20) break;
                    string name = Path.GetFileName(dllPath);
                    if (!IsInterestingDll(name) || !seenFiles.Add(name)) continue;

                    var exports = ReadPeExportNames(dllPath);
                    if (exports.Count == 0) continue;

                    string preview = string.Join(", ", exports.Take(24));
                    string suffix = exports.Count > 24 ? $" ... (+{exports.Count - 24})" : "";
                    results.Add($"{name} ({exports.Count} exports): {preview}{suffix}");
                }
            }
            catch { }
        }

        return results;
    }

    public static List<string> ReadPeExportNames(string filePath)
    {
        var names = new List<string>();
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
            if (fs.Length < 0x100 || br.ReadUInt16() != 0x5A4D) return names; // MZ

            fs.Position = 0x3C;
            int peOffset = br.ReadInt32();
            if (peOffset <= 0 || peOffset + 0x88 > fs.Length) return names;

            fs.Position = peOffset;
            if (br.ReadUInt32() != 0x00004550) return names; // PE\0\0

            _ = br.ReadUInt16(); // Machine
            ushort numSections = br.ReadUInt16();
            fs.Position += 12;   // TimeDateStamp + PointerToSymbolTable + NumberOfSymbols
            ushort sizeOfOptionalHeader = br.ReadUInt16();
            _ = br.ReadUInt16(); // Characteristics

            long optStart = fs.Position;
            ushort magic = br.ReadUInt16();
            int exportDirRelOffset = magic == 0x20B ? 112 : (magic == 0x10B ? 96 : -1);
            if (exportDirRelOffset < 0 || optStart + exportDirRelOffset + 8 > fs.Length) return names;

            fs.Position = optStart + exportDirRelOffset;
            uint exportRva = br.ReadUInt32();
            uint exportSize = br.ReadUInt32();
            if (exportRva == 0 || exportSize == 0) return names;

            var sections = new List<(uint VirtualAddress, uint VirtualSize, uint RawSize, uint RawPtr)>(numSections);
            fs.Position = optStart + sizeOfOptionalHeader;
            for (int i = 0; i < numSections && fs.Position + 40 <= fs.Length; i++)
            {
                fs.Position += 8; // Name
                uint vSize = br.ReadUInt32();
                uint vAddr = br.ReadUInt32();
                uint rSize = br.ReadUInt32();
                uint rPtr = br.ReadUInt32();
                fs.Position += 16; // Relocs/Linenumbers/Characteristics
                sections.Add((vAddr, vSize, rSize, rPtr));
            }

            long RvaToOffset(uint rva)
            {
                foreach (var s in sections)
                {
                    uint span = Math.Max(s.VirtualSize, s.RawSize);
                    if (rva >= s.VirtualAddress && rva < s.VirtualAddress + span)
                    {
                        return s.RawPtr + (rva - s.VirtualAddress);
                    }
                }
                return -1;
            }

            long expOff = RvaToOffset(exportRva);
            if (expOff < 0 || expOff + 40 > fs.Length) return names;

            fs.Position = expOff + 24;
            uint numberOfNames = Math.Min(br.ReadUInt32(), 512u);
            _ = br.ReadUInt32(); // AddressOfFunctions
            uint addressOfNamesRva = br.ReadUInt32();
            long namesTableOff = RvaToOffset(addressOfNamesRva);
            if (namesTableOff < 0 || namesTableOff + numberOfNames * 4 > fs.Length) return names;

            var nameRvas = new uint[numberOfNames];
            fs.Position = namesTableOff;
            for (int i = 0; i < numberOfNames; i++) nameRvas[i] = br.ReadUInt32();

            var sb = new StringBuilder(64);
            foreach (uint nRva in nameRvas)
            {
                long strOff = RvaToOffset(nRva);
                if (strOff < 0 || strOff >= fs.Length) continue;
                fs.Position = strOff;
                sb.Clear();
                while (fs.Position < fs.Length && sb.Length < 128)
                {
                    int b = fs.ReadByte();
                    if (b <= 0) break;
                    if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
                }
                if (sb.Length > 0) names.Add(sb.ToString());
            }
        }
        catch { }
        return names;
    }

    public static List<string> ProbeRootWmiOemClasses()
    {
        var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var opts = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromMilliseconds(2000), ReturnImmediately = true };
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\WMI"), new ObjectQuery("SELECT * FROM meta_class"), opts);
            foreach (ManagementBaseObject cls in searcher.Get())
            {
                string name = cls.ClassPath?.ClassName ?? "";
                if (string.IsNullOrWhiteSpace(name) ||
                    name.StartsWith("__", StringComparison.Ordinal) ||
                    name.StartsWith("CIM_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("MS", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Win32_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("WmiMonitor", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("EventTrace", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.Contains("Acpi", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Uniwill", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("TongFang", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Oem", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Gaming", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Bios", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Mux", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Nvram", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("WmiMethod", StringComparison.OrdinalIgnoreCase))
                {
                    classes.Add(name);
                    if (classes.Count >= 32) break;
                }
            }
        }
        catch { }
        return classes.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string DetectPlatformVendor(string? cpuName, IReadOnlyDictionary<string, string>? oemItemSupport)
    {
        if (oemItemSupport is not null &&
            oemItemSupport.TryGetValue("IsAMDPlatform", out var amdVal) &&
            (amdVal == "1" || amdVal.Equals("true", StringComparison.OrdinalIgnoreCase)))
        {
            return "AMD";
        }
        if (!string.IsNullOrWhiteSpace(cpuName))
        {
            if (cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
                return "AMD";
            if (cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                cpuName.Contains("Core", StringComparison.OrdinalIgnoreCase))
                return "Intel";
        }
        return "Unknown";
    }

    public static (bool Present, Dictionary<string, string> Meta, Dictionary<string, string> ItemSupport) ProbeOemRegistryCapabilities()
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool present = false;

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OEM\GamingCenter2", writable: false);
            if (root is not null)
            {
                present = true;
                foreach (var keyName in SafeOemRootKeys)
                {
                    object? val = root.GetValue(keyName);
                    if (val is not null)
                        meta[keyName] = OemEnvironmentDiscovery.SanitizeUserPaths(val.ToString() ?? "").Trim();
                }

                using var supportKey = root.OpenSubKey("ItemSupport", writable: false);
                if (supportKey is not null)
                {
                    foreach (var valName in supportKey.GetValueNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                    {
                        object? val = supportKey.GetValue(valName);
                        if (val is not null)
                            items[valName] = OemEnvironmentDiscovery.SanitizeUserPaths(val.ToString() ?? "").Trim();
                    }
                }
            }
        }
        catch { }

        return (present, meta, items);
    }

    /// <summary>
    /// Safely parses OemMagicVariable / UniWillVariable raw bytes using exact Marshal.OffsetOf positions
    /// so partial or extended motherboard layouts never crash or misread fields.
    /// </summary>
    public static UefiCapabilityDiagnostic ParseUefiCapabilities(byte[] rawBytes, int rawSize, string variableName = "")
    {
        int expectedSize = Marshal.SizeOf<UniwillNvramStruct>();
        int validLen = Math.Min(rawBytes.Length, Math.Max(0, rawSize));

        byte ReadByte(string field, byte fallback = 0)
        {
            int off = (int)Marshal.OffsetOf<UniwillNvramStruct>(field);
            return off >= 0 && off < validLen ? rawBytes[off] : fallback;
        }

        ushort ReadUInt16(string field, ushort fallback = 0)
        {
            int off = (int)Marshal.OffsetOf<UniwillNvramStruct>(field);
            return off >= 0 && off + 2 <= validLen ? BitConverter.ToUInt16(rawBytes, off) : fallback;
        }

        uint ReadUInt32(string field, uint fallback = 0)
        {
            int off = (int)Marshal.OffsetOf<UniwillNvramStruct>(field);
            return off >= 0 && off + 4 <= validLen ? BitConverter.ToUInt32(rawBytes, off) : fallback;
        }

        bool allZero = validLen > 0;
        bool allFF = validLen > 0;
        for (int i = 0; i < validLen; i++)
        {
            if (rawBytes[i] != 0x00) allZero = false;
            if (rawBytes[i] != 0xFF) allFF = false;
            if (!allZero && !allFF) break;
        }

        uint boardSsid = ReadUInt32(nameof(UniwillNvramStruct.OemBoardSsid));
        ushort supportByte = ReadUInt16(nameof(UniwillNvramStruct.SupportByte));
        byte projectId = ReadByte(nameof(UniwillNvramStruct.ProjectID));
        byte apVersionCheck = ReadByte(nameof(UniwillNvramStruct.APVersionCheck));

        bool hasValidStructure = true;
        string validationNote = "";
        if (validLen < NativeUefiTransport.MinimumPayloadSize || rawSize < NativeUefiTransport.MinimumPayloadSize || rawSize > 4096)
        {
            hasValidStructure = false;
            validationNote = $"载荷长度不足（{Math.Min(validLen, rawSize)}B < {NativeUefiTransport.MinimumPayloadSize}B）";
        }
        if (hasValidStructure && allZero)
        {
            hasValidStructure = false;
            validationNote = "UEFI 载荷全零（无效占位数据）";
        }
        if (hasValidStructure && allFF)
        {
            hasValidStructure = false;
            validationNote = "UEFI 载荷全 0xFF（未初始化数据）";
        }
        if (hasValidStructure && (boardSsid == 0xFFFFFFFFu || supportByte == 0xFFFF || projectId == 0xFF || apVersionCheck == 0xFF))
        {
            hasValidStructure = false;
            validationNote = "UEFI 身份头包含无效保留值（0xFF/0xFFFF/0xFFFFFFFF）";
        }
        if (hasValidStructure && projectId == 0 && boardSsid == 0)
        {
            hasValidStructure = false;
            validationNote = "UEFI 身份头缺失有效板卡标识（OemBoardSsid 与 ProjectID 均为 0）";
        }

        return new UefiCapabilityDiagnostic
        {
            VariableName = variableName,
            RawSize = rawSize,
            ExpectedSize = expectedSize,
            OemBoardSsid = boardSsid,
            SupportByte = supportByte,
            ProjectId = projectId,
            KeyboardType = ReadByte(nameof(UniwillNvramStruct.KeyboardType)),
            CustomerList = ReadByte(nameof(UniwillNvramStruct.CustomerList)),
            RgbLightbarMode = ReadByte(nameof(UniwillNvramStruct.RGBLightbarMode)),
            ColorCalibrationSupport = ReadByte(nameof(UniwillNvramStruct.ColorCalibrationSupport)),
            PowerMode = ReadByte(nameof(UniwillNvramStruct.PowerMode)),
            BatteryLimitation = ReadByte(nameof(UniwillNvramStruct.BatteryLimitation)),
            ChargeMaximumLimit = ReadByte(nameof(UniwillNvramStruct.ChargeMaximumLimit)),
            ChargeMinimumLimit = ReadByte(nameof(UniwillNvramStruct.ChargeMinimumLimit)),
            AcRecoverySupport = ReadByte(nameof(UniwillNvramStruct.ACRecoverySupport)),
            AcRecoveryStatus = ReadByte(nameof(UniwillNvramStruct.ACRecoveryStatus)),
            OemDisplayMode = ReadByte(nameof(UniwillNvramStruct.OemDisplayMode), 0xFF),
            OemDisplayModePresent = validLen > NativeUefiTransport.OemDisplayModeOffset,
            FnKeyStatus = ReadByte(nameof(UniwillNvramStruct.FnKeyStatus)),
            PowerPhase = ReadByte(nameof(UniwillNvramStruct.PowerPhase)),
            ICpuCoreVoltageOffsetSupport = ReadByte(nameof(UniwillNvramStruct.ICpuCoreVoltageOffsetSupport)),
            ICpuCoreVoltageOffsetRangeType = ReadByte(nameof(UniwillNvramStruct.ICpuCoreVoltageOffsetRangeType)),
            ICpuCoreVoltageOffsetMax = ReadUInt16(nameof(UniwillNvramStruct.ICpuCoreVoltageOffsetMaximum)),
            ICpuCoreVoltageOffsetMin = ReadUInt16(nameof(UniwillNvramStruct.ICpuCoreVoltageOffsetMinimum)),
            ACpuOverClockSupport = ReadByte(nameof(UniwillNvramStruct.ACpuOverClockSupport)),
            ApVersionCheck = apVersionCheck,
            MemoryOverClockSupport = ReadByte(nameof(UniwillNvramStruct.MemoryOverClockSupport)),
            CpuPerfOcMenuSupport = ReadByte(nameof(UniwillNvramStruct.CPUPerformanceAndOverClockMenuSupport)),
            CpuPerfOcMenuSwitch = ReadByte(nameof(UniwillNvramStruct.CPUPerformanceAndOverClockMenuSwitch)),
            HasValidStructure = hasValidStructure,
            ValidationNote = validationNote
        };
    }

    /// <summary>
    /// Strictly read-only EC register snapshot (ZERO TryWriteByte calls).
    /// </summary>
    public static EcRegisterDiagnostic ProbeEcRegisters(IEcTransport ec)
    {
        byte? Read(ushort addr) => ec.TryReadByte(addr, out byte v) ? v : null;

        int cpuRpm = -1, gpuRpm = -1, cpuDuty = -1, gpuDuty = -1;
        if (ec.TryReadByte(EcRegisterMap.CpuFanRpmHigh, out byte ch) && ec.TryReadByte(EcRegisterMap.CpuFanRpmLow, out byte cl))
            cpuRpm = (ch << 8) | cl;
        if (ec.TryReadByte(EcRegisterMap.GpuFanRpmHigh, out byte gh) && ec.TryReadByte(EcRegisterMap.GpuFanRpmLow, out byte gl))
            gpuRpm = (gh << 8) | gl;
        if (ec.TryReadByte(EcRegisterMap.CpuFanDutyX2, out byte cd))
            cpuDuty = Math.Clamp(cd / 2, 0, 100);
        if (ec.TryReadByte(EcRegisterMap.GpuFanDutyX2, out byte gd))
            gpuDuty = Math.Clamp(gd / 2, 0, 100);

        string cpuCurveSample = ReadRamFanSample(ec, EcRegisterMap.RamFanCpuUpTBase, EcRegisterMap.RamFanCpuDownTBase, EcRegisterMap.RamFanCpuDutyBase);
        string gpuCurveSample = ReadRamFanSample(ec, EcRegisterMap.RamFanGpuUpTBase, EcRegisterMap.RamFanGpuDownTBase, EcRegisterMap.RamFanGpuDutyBase);

        // Read-only probe of RamFan 2.0 3rd-fan table addresses (EC 4000..4004 UpT, 4032..4036 Duty)
        bool fan3Active = false;
        int plausibleFan3Temps = 0;
        for (ushort i = 0; i < 5; i++)
        {
            if (ec.TryReadByte((ushort)(4000 + i), out byte t) && t >= 35 && t <= 105)
                plausibleFan3Temps++;
        }
        if (plausibleFan3Temps >= 3)
            fan3Active = true;

        return new EcRegisterDiagnostic
        {
            SystemId = Read(EcRegisterMap.SystemId),
            AdapterWattInfo = Read(EcRegisterMap.AdapterWattInfo),
            ProjectId = Read(EcRegisterMap.ProjectId),
            BiosProjectId = Read(EcRegisterMap.BiosProjectId),
            SupportByte1 = Read(EcRegisterMap.SupportByte1),
            SupportByte2 = Read(EcRegisterMap.SupportByte2),
            SupportByte5 = Read(EcRegisterMap.SupportByte5),
            SupportByte6 = Read(EcRegisterMap.SupportByte6),
            BiosOemByte = Read(EcRegisterMap.BiosOemByte),
            BiosOemByte2 = Read(EcRegisterMap.BiosOemByte2),
            BiosOemByte8 = Read(EcRegisterMap.BiosOemByte8),
            ApBiosControl = Read(EcRegisterMap.ApBiosControl),
            AcRecoveryEc = Read(EcRegisterMap.AcRecoveryEc),
            ApOemByte10CustomLight = Read(EcRegisterMap.ApOemByte10CustomLight),
            ApOemByteB = Read(EcRegisterMap.ApOemByteB),
            FanModeControl = Read(EcRegisterMap.FanModeControl),
            CpuVrmCurrentLimit = Read(EcRegisterMap.CpuVrmCurrentLimit),
            CpuVrmMaxCurrentLimit = Read(EcRegisterMap.CpuVrmMaxCurrentLimit),
            ApOemByte = Read(EcRegisterMap.ApOemByte),
            ApOemByte3 = Read(EcRegisterMap.ApOemByte3),
            ApOemByte4 = Read(EcRegisterMap.ApOemByte4),
            ApOemByte5 = Read(EcRegisterMap.ApOemByte5),
            ApOemByte6 = Read(EcRegisterMap.ApOemByte6),
            EcDefaultMode = Read(EcRegisterMap.EcDefaultMode),
            PowerLightLedPwm = Read(EcRegisterMap.PowerLightLedPwm),
            TriggerByte = Read(EcRegisterMap.TriggerByte),
            StatusByte = Read(EcRegisterMap.StatusByte),
            OfficePl1 = Read(EcRegisterMap.OfficePl1Default),
            OfficePl2 = Read(EcRegisterMap.OfficePl2Default),
            OfficePl4 = Read(EcRegisterMap.OfficePl4Default),
            GamingPl1 = Read(EcRegisterMap.GamingPl1Default),
            GamingPl2 = Read(EcRegisterMap.GamingPl2Default),
            GamingPl4 = Read(EcRegisterMap.GamingPl4Default),
            TurboPl1 = Read(EcRegisterMap.TurboPl1Default),
            TurboPl2 = Read(EcRegisterMap.TurboPl2Default),
            TurboPl4 = Read(EcRegisterMap.TurboPl4Default),
            ActivePl1 = Read(EcRegisterMap.Pl1Setting),
            ActivePl2 = Read(EcRegisterMap.Pl2Setting),
            ActivePl4 = Read(EcRegisterMap.Pl4Setting),
            CpuTccOffsetRaw = Read(EcRegisterMap.CpuTccOffset),
            GpuCtgpDbCtrl = Read(EcRegisterMap.GpuCtgpDbCtrl),
            GpuCtgpDelta = Read(EcRegisterMap.GpuCtgpDelta),
            GpuDbTotalPower = Read(EcRegisterMap.GpuDbTotalPower),
            GpuDbMaxBoost = Read(EcRegisterMap.GpuDbMaxBoost),
            CpuFanRpm = cpuRpm,
            CpuFanDutyPercent = cpuDuty,
            GpuFanRpm = gpuRpm,
            GpuFanDutyPercent = gpuDuty,
            FanSwitchSpeedRaw = Read(EcRegisterMap.FanSwitchSpeed100ms),
            RamFanStatus1 = Read(EcRegisterMap.RamFanStatus1),
            RamFanStatus2 = Read(EcRegisterMap.RamFanStatus2),
            RamFanCtrl = Read(EcRegisterMap.RamFanCtrl),
            RamFanCpuSample = cpuCurveSample,
            RamFanGpuSample = gpuCurveSample,
            RamFan3TableActive = fan3Active,
            BatteryChargeLimitUp = Read(EcRegisterMap.BatteryChargeLimitUp),
            BatteryChargeLimitDn = Read(EcRegisterMap.BatteryChargeLimitDn),
            KbPowerAndBright = Read(EcRegisterMap.KbPowerAndBright),
            RgbLevelR = Read(EcRegisterMap.RgbLevelR),
            RgbLevelG = Read(EcRegisterMap.RgbLevelG),
            RgbLevelB = Read(EcRegisterMap.RgbLevelB)
        };
    }

    private static string ReadRamFanSample(IEcTransport ec, ushort upBase, ushort dnBase, ushort dutyBase)
    {
        int[] indices = { 0, 3, 6, 8, 10 };
        var parts = new List<string>(indices.Length);
        foreach (int i in indices)
        {
            byte up = 0;
            if (i > 0 && !ec.TryReadByte((ushort)(upBase + i - 1), out up)) return "";
            if (!ec.TryReadByte((ushort)(dnBase + (i < 15 ? i + 1 : i)), out byte dn)) return "";
            if (!ec.TryReadByte((ushort)(dutyBase + i), out byte duty2)) return "";
            parts.Add($"[{i}]:{up}/{dn}°C={duty2 / 2}%");
        }
        return string.Join(", ", parts);
    }

    public static GpuPowerDiagnostic? ProbeGpuPowerBounds(bool nvControlDllReady)
    {
        GpuPowerDiagnostic? smi = TryQueryNvidiaSmiPowerBounds();
        NativeNvGpuTelemetry nv = default;
        bool hasNvNative = false;
        if (nvControlDllReady)
        {
            try
            {
                hasNvNative = NativeBridge.McNvQueryTelemetry(out nv) == 1 && nv.Valid == 1;
            }
            catch { }
        }

        if (smi is null && !hasNvNative)
            return null;

        if (smi is not null && hasNvNative)
        {
            return smi with
            {
                Source = "nvidia-smi + GPUInfoDLL",
                ThermalLimitDefaultC = nv.ThermalLimitDefaultC,
                ThermalLimitMinC = nv.ThermalLimitMinC,
                ThermalLimitMaxC = nv.ThermalLimitMaxC,
                WhisperModeSupported = nv.WhisperModeSupported == 1
            };
        }

        if (smi is not null)
            return smi;

        return new GpuPowerDiagnostic
        {
            Source = "GPUInfoDLL",
            GpuName = nv.GpuName ?? "",
            ThermalLimitDefaultC = nv.ThermalLimitDefaultC,
            ThermalLimitMinC = nv.ThermalLimitMinC,
            ThermalLimitMaxC = nv.ThermalLimitMaxC,
            WhisperModeSupported = nv.WhisperModeSupported == 1
        };
    }

    private static GpuPowerDiagnostic? TryQueryNvidiaSmiPowerBounds()
    {
        try
        {
            string sysSmi = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            string fileName = File.Exists(sysSmi) ? sysSmi : "nvidia-smi.exe";

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = "--query-gpu=name,driver_version,pci.device_id,pci.sub_device_id,power.default_limit,power.min_limit,power.max_limit,enforced.power.limit --format=csv,noheader,nounits",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var readTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            string output = readTask.Wait(300) ? readTask.Result : "";
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return null;

            string firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return ParseNvidiaSmiCsvLine(firstLine);
        }
        catch
        {
            return null;
        }
    }

    public static GpuPowerDiagnostic? ParseNvidiaSmiCsvLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var cols = line.Split(',').Select(s => s.Trim()).ToArray();
        if (cols.Length < 8) return null;

        static double ParseW(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 0;

        return new GpuPowerDiagnostic
        {
            Source = "nvidia-smi",
            GpuName = cols[0],
            DriverVersion = cols[1],
            PciDeviceId = cols[2],
            PciSubDeviceId = cols[3],
            DefaultPowerLimitWatts = ParseW(cols[4]),
            MinPowerLimitWatts = ParseW(cols[5]),
            MaxPowerLimitWatts = ParseW(cols[6]),
            EnforcedPowerLimitWatts = ParseW(cols[7])
        };
    }

    public static List<string> ProbeHidLightingDevices()
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Name FROM Win32_PnPEntity WHERE DeviceID LIKE 'HID%VID_%' OR DeviceID LIKE 'USB%VID_%'");
            foreach (ManagementObject obj in searcher.Get())
            {
                string deviceId = obj["DeviceID"]?.ToString() ?? "";
                string name = obj["Name"]?.ToString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(deviceId)) continue;

                bool vendorMatch = KnownHidLightingVendors.Any(v => deviceId.Contains(v, StringComparison.OrdinalIgnoreCase));
                bool nameMatch = IteWordRegex().IsMatch(name) ||
                                 name.Contains("RGB", StringComparison.OrdinalIgnoreCase) ||
                                 name.Contains("Lightbar", StringComparison.OrdinalIgnoreCase) ||
                                 name.Contains("Lighting", StringComparison.OrdinalIgnoreCase) ||
                                 name.Contains("Uniwill", StringComparison.OrdinalIgnoreCase);
                if (!vendorMatch && !nameMatch) continue;

                string sanitized = SanitizeHidPnpDevice(deviceId, name);
                if (!string.IsNullOrEmpty(sanitized) && seen.Add(sanitized))
                    results.Add(sanitized);
            }
        }
        catch { }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    /// <summary>
    /// Extracts ONLY VID_XXXX&amp;PID_XXXX (and optional MI_XX) plus friendly name,
    /// stripping all trailing USB/HID instance IDs and hardware serial strings.
    /// </summary>
    public static string SanitizeHidPnpDevice(string deviceId, string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return "";
        var match = HidVidPidRegex().Match(deviceId);
        if (!match.Success) return "";

        string vidPid = match.Value.ToUpperInvariant();
        string cleanName = string.IsNullOrWhiteSpace(friendlyName)
            ? ""
            : OemEnvironmentDiscovery.SanitizeUserPaths(friendlyName.Trim());

        return string.IsNullOrEmpty(cleanName) ? vidPid : $"{vidPid} ({cleanName})";
    }

    public static List<string> ProbeDiscoveredIccFileNames()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in OemEnvironmentDiscovery.FindOemIccProfileDirectories())
        {
            try
            {
                foreach (var pattern in new[] { "*.icm", "*.icc" })
                {
                    foreach (var f in Directory.GetFiles(dir, pattern))
                    {
                        string name = Path.GetFileName(f);
                        if (!string.IsNullOrWhiteSpace(name))
                            files.Add(name);
                    }
                }
            }
            catch { }
        }
        return files.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static void AppendDeepOverviewLines(StringBuilder sb, HardwareDiagnosticSnapshot deep)
    {
        string collectorLabel = deep.CollectedByElevatedService
            ? "ElevatedService (Session 0 SYSTEM)"
            : (deep.CollectorIsAdmin ? "ConsoleUI (Admin)" : "ConsoleUI (Standard User)");
        sb.AppendLine($"- **系统 / 采集上下文**：`{OemEnvironmentDiscovery.SanitizeUserPaths(deep.OsVersion)}` / `{collectorLabel}`");
        if (!string.IsNullOrWhiteSpace(deep.PlatformVendor))
            sb.AppendLine($"- **CPU 平台架构**：`{deep.PlatformVendor}`");
    }

    internal static void AppendDeepDiagnosticsMarkdown(StringBuilder sb, HardwareDiagnosticSnapshot deep, HardwareCapabilities caps)
    {
        // Transport breakdown
        sb.AppendLine("#### 底层通道细分");
        sb.AppendLine($"- `AcpiDriverIoctl` (`\\\\.\\ACPIDriver`)：`{deep.NativeAcpiIoctlReady}`");
        sb.AppendLine($"- `BiosWmiEc` (`AcpiTest_MULong`)：`{deep.BiosWmiEcReady}`");
        string uefiErrPart = deep.UefiWin32Error != 0 ? $", LastError=`{deep.UefiWin32Error}`" : "";
        string uefiDetailPart = string.IsNullOrWhiteSpace(deep.UefiProbeDetail) ? "" : $", Probe=`{deep.UefiProbeDetail}`";
        string uefiVarLabel = string.IsNullOrWhiteSpace(deep.UefiVariableName) ? "UefiUniWillVariable" : $"UefiVariable ({deep.UefiVariableName})";
        sb.AppendLine($"- `{uefiVarLabel}`：`{deep.UefiStructAvailable}` (RawSize=`{deep.UefiRawSize}`, Expected=`{deep.UefiExpectedSize}`{uefiErrPart}{uefiDetailPart})");
        if (!string.IsNullOrWhiteSpace(deep.UefiDgpuPresentSummary))
            sb.AppendLine($"- `OemDgpuPresent`：`{deep.UefiDgpuPresentSummary}`");
        if (!string.IsNullOrWhiteSpace(deep.SmartApcTableSummary))
            sb.AppendLine($"- `SMAPCTable`：`{deep.SmartApcTableSummary}`");
        sb.AppendLine($"- `OemGpuInfoDllFound` / `NvControlDllReady`：`{deep.OemGpuDllFound}` / `{deep.NvControlDllReady}`");
        if (!deep.CollectedByElevatedService && !deep.CollectorIsAdmin && (!deep.UefiStructAvailable || !deep.NativeAcpiIoctlReady))
        {
            sb.AppendLine("- > 提示：当前为普通用户权限采集，若 `UefiUniWillVariable` 或 `EC` 显示不可用，建议以管理员运行或启用独立接管后再次复制以获取完整寄存器快照。");
        }
        sb.AppendLine();

        // Active GPU & Display Topology
        if (deep.DisplayTopologyLines.Count > 0)
        {
            sb.AppendLine("#### 活跃显卡与显示拓扑（只读）");
            foreach (var line in deep.DisplayTopologyLines)
                sb.AppendLine($"- `{OemEnvironmentDiscovery.SanitizeUserPaths(line)}`");
            sb.AppendLine();
        }

        // GPU Power & Thermal Bounds
        if (deep.GpuBounds is { } g)
        {
            sb.AppendLine("#### 显卡功耗与温度墙范围（只读）");
            sb.AppendLine($"- **来源**：`{g.Source}` | **驱动**：`{(string.IsNullOrWhiteSpace(g.DriverVersion) ? "—" : g.DriverVersion)}`");
            if (!string.IsNullOrWhiteSpace(g.PciDeviceId) || !string.IsNullOrWhiteSpace(g.PciSubDeviceId))
                sb.AppendLine($"- **PCI ID / SSID**：`{g.PciDeviceId}` / `{g.PciSubDeviceId}`");
            if (g.DefaultPowerLimitWatts > 0 || g.MaxPowerLimitWatts > 0)
                sb.AppendLine($"- **TGP 范围**：Default=`{g.DefaultPowerLimitWatts:0.#}W`, Min=`{g.MinPowerLimitWatts:0.#}W`, Max=`{g.MaxPowerLimitWatts:0.#}W`, Enforced=`{g.EnforcedPowerLimitWatts:0.#}W`");
            if (g.ThermalLimitDefaultC > 0 || g.ThermalLimitMaxC > 0)
                sb.AppendLine($"- **温度墙 / WhisperMode**：Default=`{g.ThermalLimitDefaultC}°C` (`{g.ThermalLimitMinC}~{g.ThermalLimitMaxC}°C`) | WhisperMode=`{(g.WhisperModeSupported.HasValue ? g.WhisperModeSupported.Value.ToString() : "—")}`");
            sb.AppendLine();
        }

        // Discovered Factory ICC files
        if (deep.DiscoveredIccFiles.Count > 0)
        {
            sb.AppendLine("#### 发现的出厂校色文件（仅文件名）");
            sb.AppendLine($"- `{string.Join("`, `", deep.DiscoveredIccFiles)}`");
            sb.AppendLine();
        }

        // OEM Registry Capability Matrix
        sb.AppendLine("#### 原厂注册表能力矩阵（GamingCenter2 / ItemSupport）");
        if (!deep.OemRegistryPresent)
        {
            sb.AppendLine("- 未检测到 `HKLM\\SOFTWARE\\OEM\\GamingCenter2`（未安装过原厂控制台或非同方系机型）");
        }
        else
        {
            if (deep.OemMetaValues.Count > 0)
            {
                string metaLine = string.Join(", ", deep.OemMetaValues.Select(kv => $"{kv.Key}={kv.Value}"));
                sb.AppendLine($"- **元数据**：`{metaLine}`");
            }
            if (deep.OemItemSupport.Count == 0)
            {
                sb.AppendLine("- `ItemSupport` 子项为空");
            }
            else
            {
                foreach (var kv in deep.OemItemSupport)
                    sb.AppendLine($"- `{kv.Key}` = `{kv.Value}`");
            }
        }
        sb.AppendLine();

        // UEFI NVRAM Capabilities (OemMagicVariable / UniWillVariable)
        sb.AppendLine("#### UEFI NVRAM 能力头（只读）");
        if (deep.UefiCapabilities is not { } u)
        {
            sb.AppendLine("- `(unavailable)`");
        }
        else
        {
            bool isAmd = caps.IsAmdPlatform || deep.PlatformVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
            bool hasMuxByte = u.OemDisplayModePresent ?? (u.RawSize > NativeUefiTransport.OemDisplayModeOffset);
            string muxHint = !hasMuxByte
                ? $"未包含模式字节（短表 {u.RawSize}B < {NativeUefiTransport.OemDisplayModeOffset + 1}B）"
                : u.OemDisplayMode == 0xFF
                    ? "无硬件 MUX (0xFF)"
                    : isAmd
                        ? u.OemDisplayMode switch
                        {
                            0x00 => "支持 MUX · AMD 混合输出 (0x00)",
                            0x01 => "支持 MUX · AMD 独显直连 (0x01)",
                            0x02 => "支持 MUX · AMD 纯核显 (0x02)",
                            _ => $"支持 MUX · AMD 未知值=0x{u.OemDisplayMode:X2}"
                        }
                        : u.OemDisplayMode switch
                        {
                            0x01 => "支持 MUX · Intel MSHybrid (0x01)",
                            0x02 => "支持 MUX · Intel 独显直连 (0x02)",
                            0x04 => "支持 MUX · Intel Dynamic (0x04)",
                            _ => $"支持 MUX · 当前=0x{u.OemDisplayMode:X2}"
                        };
            string varNameTag = string.IsNullOrWhiteSpace(u.VariableName) ? "" : $" | `Var`：`{u.VariableName}`";
            string validityTag = IsUsableUefiCapabilities(u, out string invalidReason) ? "" : $" | `结构校验`：`无效（{invalidReason}）`";
            sb.AppendLine($"- `Size`：`{u.RawSize} / {u.ExpectedSize}` bytes{varNameTag}{validityTag} | `OemBoardSsid`：`0x{u.OemBoardSsid:X8}` | `SupportByte`：`0x{u.SupportByte:X4}`");
            sb.AppendLine($"- `ProjectID`：`{u.ProjectId}` (`0x{u.ProjectId:X2}`) | `APVersionCheck`：`{u.ApVersionCheck}` | `CustomerList`：`{u.CustomerList}` | `PowerPhase`：`{u.PowerPhase}`");
            sb.AppendLine($"- `KeyboardType`：`0x{u.KeyboardType:X2}` | `RGBLightbarMode`：`0x{u.RgbLightbarMode:X2}` | `ColorCalibrationSupport`：`0x{u.ColorCalibrationSupport:X2}`");
            sb.AppendLine($"- `OemDisplayMode`：`{muxHint}` | `PowerMode`：`0x{u.PowerMode:X2}` | `FnKeyStatus`：`0x{u.FnKeyStatus:X2}`");
            sb.AppendLine($"- `BatteryLimitation`：`0x{u.BatteryLimitation:X2}` (Max=`{u.ChargeMaximumLimit}`, Min=`{u.ChargeMinimumLimit}`) | `ACRecoverySupport/Status`：`{u.AcRecoverySupport}/{u.AcRecoveryStatus}`");
            sb.AppendLine($"- `IntelVoltageOffsetSupport`：`{u.ICpuCoreVoltageOffsetSupport}` (RangeType=`{u.ICpuCoreVoltageOffsetRangeType}`, Min=`{u.ICpuCoreVoltageOffsetMin}`, Max=`{u.ICpuCoreVoltageOffsetMax}`) | `AmdOcSupport`：`{u.ACpuOverClockSupport}` | `MemOcSupport`：`{u.MemoryOverClockSupport}` | `CpuPerfOcMenu`：`{u.CpuPerfOcMenuSupport}/{u.CpuPerfOcMenuSwitch}`");
        }
        sb.AppendLine();

        // Read-Only EC Register Baseline
        sb.AppendLine("#### EC 寄存器只读基线（零写入）");
        if (deep.EcRegisters is not { } r)
        {
            sb.AppendLine("- `(EC 通道不可用)`");
        }
        else
        {
            static string Hex(byte? b) => b.HasValue ? $"0x{b.Value:X2}" : "—";
            static string Dec(byte? b) => b.HasValue ? $"{b.Value}" : "—";

            string ramFan1p5Hint = r.SupportByte6.HasValue ? (((r.SupportByte6.Value & 0x40) != 0) ? "True" : "False") : "—";
            string singleZoneHint = r.SupportByte2.HasValue ? (((r.SupportByte2.Value & 0x04) != 0) ? "True" : "False") : "—";
            string turboBitHint = r.AdapterWattInfo.HasValue ? (((r.AdapterWattInfo.Value & 0x02) != 0) ? "True" : "False") : "—";

            sb.AppendLine($"- **标识与支持位**：`ProjectId[1856]={Dec(r.ProjectId)}`, `BiosProjectId[1868]={Dec(r.BiosProjectId)}`, `SystemId[1110]={Hex(r.SystemId)}`, `AdapterWatt[1183]={Hex(r.AdapterWattInfo)} (TurboBit={turboBitHint})`");
            sb.AppendLine($"- **SupportBytes**：`S1[1893]={Hex(r.SupportByte1)}`, `S2[1894]={Hex(r.SupportByte2)} (SingleZoneRGB={singleZoneHint})`, `S5[1858]={Hex(r.SupportByte5)}`, `S6[1934]={Hex(r.SupportByte6)} (RamFan1.5={ramFan1p5Hint})`");
            sb.AppendLine($"- **OEM Flags**：`BiosOem[1870]={Hex(r.BiosOemByte)}`, `BiosOem2[1922]={Hex(r.BiosOemByte2)}`, `BiosOem8[1994]={Hex(r.BiosOemByte8)}`, `ApOem[1857]={Hex(r.ApOemByte)}`, `ApOem3[1957]={Hex(r.ApOemByte3)}`, `ApOem4[1958]={Hex(r.ApOemByte4)}`, `ApOem5[1989]={Hex(r.ApOemByte5)}`, `ApOem6[1990]={Hex(r.ApOemByte6)}`");
            sb.AppendLine($"- **当前模式控制与指示灯**：`ApBiosCtrl[1798]={Dec(r.ApBiosControl)}`, `CustomFlag[1830]={Hex(r.AcRecoveryEc)}`, `CustomLight[1831]={Hex(r.ApOemByte10CustomLight)}`, `ApOemB[1832]={Hex(r.ApOemByteB)}`, `FanModeCtrl[1873]={Hex(r.FanModeControl)}`, `EcDefMode[2024]={Hex(r.EcDefaultMode)}`, `LedPwm[2040]={Hex(r.PowerLightLedPwm)}`, `Trigger[1895]={Hex(r.TriggerByte)}`, `Status[1896]={Hex(r.StatusByte)}`");
            sb.AppendLine($"- **出厂默认 CPU 功耗墙 (PL1/PL2/PL4)**：Office=`{Dec(r.OfficePl1)}/{Dec(r.OfficePl2)}/{Dec(r.OfficePl4)}W` | Balanced/Gaming=`{Dec(r.GamingPl1)}/{Dec(r.GamingPl2)}/{Dec(r.GamingPl4)}W` | Turbo=`{Dec(r.TurboPl1)}/{Dec(r.TurboPl2)}/{Dec(r.TurboPl4)}W`");
            sb.AppendLine($"- **当前激活 CPU 功耗墙 / VRM / TCC**：Active=`{Dec(r.ActivePl1)}/{Dec(r.ActivePl2)}/{Dec(r.ActivePl4)}W` | `VrmLimit[1875..1876]={Dec(r.CpuVrmCurrentLimit)}/{Dec(r.CpuVrmMaxCurrentLimit)}A` | `TccOffset[1926]={Hex(r.CpuTccOffsetRaw)}`");
            sb.AppendLine($"- **GPU EC 功耗寄存器**：`CtgpDbCtrl[1859]={Hex(r.GpuCtgpDbCtrl)}`, `CtgpDelta[1860]={Dec(r.GpuCtgpDelta)}`, `DbTotal[1861]={Dec(r.GpuDbTotalPower)}`, `DbMaxBoost[1862]={Dec(r.GpuDbMaxBoost)}`");
            sb.AppendLine($"- **风扇与 RAM Fan 表**：`CPU={r.CpuFanRpm}RPM ({r.CpuFanDutyPercent}%)`, `GPU={r.GpuFanRpm}RPM ({r.GpuFanDutyPercent}%)`, `SwitchSpeed[1927]={Hex(r.FanSwitchSpeedRaw)}`, `RamFanSt1/St2/Ctrl[3933..3935]={Hex(r.RamFanStatus1)}/{Hex(r.RamFanStatus2)}/{Hex(r.RamFanCtrl)}`, `RamFan3Active(4000+)={r.RamFan3TableActive}`");
            if (!string.IsNullOrWhiteSpace(r.RamFanCpuSample))
                sb.AppendLine($"- **CPU 曲线抽样 (3840+)**：`{r.RamFanCpuSample}`");
            if (!string.IsNullOrWhiteSpace(r.RamFanGpuSample))
                sb.AppendLine($"- **GPU 曲线抽样 (3888+)**：`{r.RamFanGpuSample}`");
            sb.AppendLine($"- **电池与单区背光**：`BatUp[1977]={Hex(r.BatteryChargeLimitUp)}`, `BatDn[2000]={Hex(r.BatteryChargeLimitDn)}`, `KbBright[1932]={Hex(r.KbPowerAndBright)}`, `Rgb[1897..1899]={Dec(r.RgbLevelR)}/{Dec(r.RgbLevelG)}/{Dec(r.RgbLevelB)}`");
        }
        sb.AppendLine();

        // OEM Native Bridge DLL Exports (pure read-only PE header inspection, zero LoadLibrary)
        if (deep.OemNativeModules.Count > 0)
        {
            sb.AppendLine("#### 原厂硬件桥接 DLL 导出符号（纯只读 PE 解析）");
            foreach (var mod in deep.OemNativeModules)
                sb.AppendLine($"- `{OemEnvironmentDiscovery.SanitizeUserPaths(mod)}`");
            sb.AppendLine();
        }

        // root\WMI OEM ACPI Classes
        if (deep.AcpiWmiClasses.Count > 0)
        {
            sb.AppendLine("#### root\\WMI 原厂 ACPI / OEM 类清单（只读）");
            sb.AppendLine($"- `{string.Join("`, `", deep.AcpiWmiClasses)}`");
            sb.AppendLine();
        }

        // USB HID Lighting / Keyboard Controllers
        sb.AppendLine("#### USB HID 键盘 / 灯光控制器（仅 VID/PID）");
        if (deep.HidLightingDevices.Count == 0)
        {
            sb.AppendLine("- 未检测到已知同方/ITE RGB HID 控制器（若为单区 EC 背光或无背光机型属正常现象）");
        }
        else
        {
            foreach (var hid in deep.HidLightingDevices)
                sb.AppendLine($"- `{hid}`");
        }
        sb.AppendLine();

        // Privacy-sanitized Unified Wireless Peripheral & Bluetooth Multi-Channel Probe Diagnostics (ADR-0010 / ADR-0011)
        if (deep.Bluetooth is { } bt)
        {
            sb.AppendLine("#### 无线外设与蓝牙观测通道诊断（已去敏，不含设备名称与 MAC）");
            sb.AppendLine($"- **适配器状态**：`HasAdapter={bt.HasBluetoothAdapter}` | `Enabled={bt.IsBluetoothEnabled}` | `Adapter={OemEnvironmentDiscovery.SanitizeUserPaths(bt.AdapterName)}` | `Source={bt.AdapterStateSource}` | `UsbReceivers={bt.UsbReceiverCount}`");
            sb.AppendLine($"- **设备统计**：`Total={bt.TotalDevices}` | `Connected={bt.ConnectedDevices}` | `ReceiverPresent={bt.ReceiverPresentDevices}` | `ConnectedWithBattery={bt.ConnectedWithBattery}`");
            foreach (var ch in bt.Channels)
            {
                string errPart = string.IsNullOrWhiteSpace(ch.ErrorSummary) ? "" : $" | Err=`{OemEnvironmentDiscovery.SanitizeUserPaths(ch.ErrorSummary)}`";
                sb.AppendLine($"- **通道 `{ch.Channel}`**：`Ok={ch.Succeeded}` | `Nodes={ch.NodeCount}` | `Elapsed={ch.ElapsedMs}ms`{errPart}");
            }
            if (bt.SanitizedDeviceLines.Count > 0)
            {
                foreach (var line in bt.SanitizedDeviceLines.Take(12))
                    sb.AppendLine($"- **外设摘要**：`{line}`");
            }
            sb.AppendLine();
        }
    }

    internal static void AppendCommunityChecklistMarkdown(StringBuilder sb)
    {
        sb.AppendLine("#### 新机型实测反馈清单（如已开启「试验性兼容模式」，提交反馈时请顺手勾选）");
        sb.AppendLine("- [ ] 性能模式切换（办公 / 均衡 / 狂暴）生效且功耗/温度符合预期");
        sb.AppendLine("- [ ] 一键强冷可正常拉满双风扇并能关闭恢复");
        sb.AppendLine("- [ ] 自定义风扇曲线调整后转速有明显变化");
        sb.AppendLine("- [ ] 键盘背光开关、亮度或颜色调节正常（请注明实际键盘类型：单色 / 单区RGB / 四区RGB / 单键RGB）");
        sb.AppendLine("- [ ] 电池 60% / 80% / 100% 充电上限实际生效");
        sb.AppendLine("- [ ] 独显直连 / 混合输出切换（仅限确认支持独显直连的机型）");
        sb.AppendLine("- [ ] 机身 Fn 快捷键（强冷 / 切模式 / 开关触控板等）触发 OSD 正常");
        sb.AppendLine("- [ ] 启用独立接管并重启电脑后，原厂控制台不再自动弹出");
        sb.AppendLine();
    }

    [GeneratedRegex(@"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}(?:&MI_[0-9A-F]{2})?", RegexOptions.IgnoreCase)]
    private static partial Regex HidVidPidRegex();

    [GeneratedRegex(@"\bITE\b", RegexOptions.IgnoreCase)]
    private static partial Regex IteWordRegex();
}

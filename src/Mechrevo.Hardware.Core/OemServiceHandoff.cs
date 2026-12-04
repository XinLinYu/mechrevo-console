using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.Json;
using Mechrevo.Contracts;
using Microsoft.Win32;

namespace Mechrevo.Hardware.Core;

public enum OemHandoffTransition
{
    RuntimeAcquire = 0,
    CompleteExit = 1,
    SyncAutoStart = 2
}

public sealed record ManagedOemServiceEntry(string Name, int OriginalStartMode, bool WasRunning);

public sealed record OemHandoffResult(
    bool Success,
    bool AnyOemTouched,
    List<string> Items,
    List<string> Warnings);

public sealed record OemExitHandoffOutcome(
    bool Success,
    OemHandoffReadiness Readiness,
    bool AnyOemTouched,
    bool RollbackVerifiedClean,
    List<string> Items,
    List<string> Warnings,
    string Summary);

public sealed record HandoffTransactionRecord(
    string OperationToken,
    DateTime StartedUtc,
    DateTime UpdatedUtc,
    string Phase,
    OemHandoffReadiness Readiness,
    bool Success,
    bool ServiceStopping,
    bool RollbackVerifiedClean,
    bool ReadOnlyLocked,
    string Message);

public interface IOemServiceControllerOps
{
    bool TryGetStartType(string serviceName, out uint startType);
    (bool Success, int Win32Error) SetStartType(string serviceName, uint startType);
    ServiceControllerStatus? GetStatus(string serviceName);
    (bool Started, ServiceControllerStatus FinalStatus, string Error) StartAndWaitRunning(string serviceName, TimeSpan timeout);
    (bool Stopped, ServiceControllerStatus FinalStatus, string Error) StopAndWaitStopped(string serviceName, TimeSpan timeout);
    (bool ListenerOwnerMatched, bool OemProcessRunning, string Detail) ProbeOemBridgeReadOnly(string serviceName, int mqttPort);
    List<string> TerminateOemUserProcesses();
}

/// <summary>
/// Zero-UAC bidirectional runtime handoff between MechrevoConsoleService (Session 0 LocalSystem)
/// and OEM Control Center background services such as GCUBridge (ADR-0015).
/// </summary>
public static class OemServiceHandoff
{
    public const uint ServiceStartAuto = 2;
    public const uint ServiceStartDemand = 3;
    public const uint ServiceStartDisabled = 4;
    public const int OemMqttBridgePort = 13688;
    public const int DefaultExitHandoffBudgetMs = 8000;

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;

    private static readonly string[] RuntimeOemProcessNames =
    {
        "GCUService", "OSDTpDetect", "SystrayComponent",
        "ControlCenter", "ControlCenter3", "ControlCenterU", "ControlCenterTray",
        "GamingCenter", "GamingCenterTray", "UniwillService", "MechrevoControlCenter",
        "GCUBridge"
    };

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] remoteAddr;
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    public static uint NormalizeOriginalStartMode(int rawStartMode) => rawStartMode switch
    {
        3 => ServiceStartDemand,
        4 => ServiceStartDisabled,
        _ => ServiceStartAuto
    };

    /// <summary>
    /// Pure 4-state handoff matrix (ADR-0015):
    /// guarantees single-writer EC exclusivity while running, OEM restoration on Complete Exit,
    /// zero boot-time race when AutoStart=ON, and zero background residue after reboot when AutoStart=OFF.
    /// </summary>
    public static (uint OurServiceStartType, uint OemServiceStartType, bool ShouldStartOemService) ComputeServiceMatrix(
        OemHandoffTransition transition,
        bool autoStartEnabled,
        int oemOriginalStartMode,
        bool oemWasRunning)
    {
        uint ourStart = autoStartEnabled ? ServiceStartAuto : ServiceStartDemand;
        uint oemOriginal = NormalizeOriginalStartMode(oemOriginalStartMode);

        if (transition == OemHandoffTransition.CompleteExit)
        {
            uint exitOemStart = autoStartEnabled ? ServiceStartDemand : oemOriginal;
            bool shouldStart = oemWasRunning || oemOriginal == ServiceStartAuto;
            return (ourStart, exitOemStart, shouldStart);
        }

        uint activeOemStart = autoStartEnabled ? ServiceStartDisabled : oemOriginal;
        return (ourStart, activeOemStart, false);
    }

    public static bool IsHardwareServiceInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{OemTakeoverManager.HardwareServiceName}", writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetServiceStartType(string serviceName, out uint startType)
    {
        startType = 0;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
            if (key?.GetValue("Start") is int start && start is >= 0 and <= 4)
            {
                startType = (uint)start;
                return true;
            }
        }
        catch { }
        return false;
    }

    public static bool IsHardwareServiceAutoStart() =>
        TryGetServiceStartType(OemTakeoverManager.HardwareServiceName, out uint start) && start == ServiceStartAuto;

    /// <summary>
    /// Pure read-only verification of whether managed OEM services (and GCUBridge port 13688 listener)
    /// are already restored and ready for Complete Exit without IPC handoff.
    /// Fails closed (never returns NotRequired) when any expected OEM service is disabled, unreadable,
    /// not Running, or GCUBridge has no verified port 13688 listener.
    /// </summary>
    public static OemHandoffReadiness ProbeReadOnlyOemExitReadiness(
        string? snapshotPath = null,
        IOemServiceControllerOps? ops = null)
    {
        var controller = ops ?? WindowsOemServiceControllerOps.Instance;
        var services = LoadManagedOemServices(snapshotPath);
        return ProbeReadOnlyOemExitReadinessCore(services, controller);
    }

    public static OemHandoffReadiness ProbeReadOnlyOemExitReadinessCore(
        IReadOnlyList<ManagedOemServiceEntry> services,
        IOemServiceControllerOps controller)
    {
        if (services.Count == 0)
            return OemHandoffReadiness.NotRequired;

        bool anyExpectedRunning = false;
        bool sawRunningNoListener = false;

        foreach (var entry in services)
        {
            if (!controller.TryGetStartType(entry.Name, out uint start) || start == ServiceStartDisabled)
                return OemHandoffReadiness.Failed;

            uint oemOriginal = NormalizeOriginalStartMode(entry.OriginalStartMode);
            bool shouldBeRunning = entry.WasRunning || oemOriginal == ServiceStartAuto;
            if (!shouldBeRunning) continue;

            anyExpectedRunning = true;
            var status = controller.GetStatus(entry.Name);
            if (status != ServiceControllerStatus.Running)
                return OemHandoffReadiness.Failed;

            if (string.Equals(entry.Name, "GCUBridge", StringComparison.OrdinalIgnoreCase))
            {
                var (listenerMatched, _, _) = controller.ProbeOemBridgeReadOnly(entry.Name, OemMqttBridgePort);
                if (!listenerMatched)
                    sawRunningNoListener = true;
            }
        }

        if (!anyExpectedRunning)
            return OemHandoffReadiness.NotRequired;

        return sawRunningNoListener
            ? OemHandoffReadiness.ServiceRunningNoListener
            : OemHandoffReadiness.ListenerDetectedUnverified;
    }

    public static bool NeedsOemExitHandoff(string? snapshotPath = null, IOemServiceControllerOps? ops = null) =>
        ProbeReadOnlyOemExitReadiness(snapshotPath, ops) is not (OemHandoffReadiness.NotRequired or OemHandoffReadiness.ListenerDetectedUnverified);

    public static bool NeedsOemExitHandoffCore(
        IReadOnlyList<ManagedOemServiceEntry> services,
        IOemServiceControllerOps controller) =>
        ProbeReadOnlyOemExitReadinessCore(services, controller) is not (OemHandoffReadiness.NotRequired or OemHandoffReadiness.ListenerDetectedUnverified);

    public static void WriteHandoffTransaction(HandoffTransactionRecord record, string? statusPath = null)
    {
        string path = statusPath ?? ConsolePaths.HandoffStatusPath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(record));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public static HandoffTransactionRecord? ReadHandoffTransaction(string? statusPath = null)
    {
        string path = statusPath ?? ConsolePaths.HandoffStatusPath;
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<HandoffTransactionRecord>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static List<ManagedOemServiceEntry> ParseSnapshotServicesJson(string json)
    {
        var result = new List<ManagedOemServiceEntry>();
        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Services", out var servicesProp))
                return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddEntry(JsonElement el)
            {
                if (el.ValueKind != JsonValueKind.Object) return;
                if (!el.TryGetProperty("Name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) return;
                string name = nameProp.GetString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(name) ||
                    OemEnvironmentDiscovery.IsExcludedNonOemString(name) ||
                    OemEnvironmentDiscovery.IsKernelDriverName(name) ||
                    !seen.Add(name))
                {
                    return;
                }

                int origStart = (int)ServiceStartAuto;
                if (el.TryGetProperty("OriginalStartMode", out var startProp) && startProp.TryGetInt32(out int parsedStart))
                    origStart = parsedStart;

                bool wasRunning = true;
                if (el.TryGetProperty("WasRunning", out var runProp) && runProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    wasRunning = runProp.GetBoolean();

                result.Add(new ManagedOemServiceEntry(name, origStart, wasRunning));
            }

            if (servicesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in servicesProp.EnumerateArray())
                    AddEntry(item);
                return result;
            }

            if (servicesProp.ValueKind == JsonValueKind.Object)
                AddEntry(servicesProp);
        }
        catch { }

        return result;
    }

    public static List<ManagedOemServiceEntry> LoadManagedOemServices(string? snapshotPath = null)
    {
        string path = snapshotPath ?? ConsolePaths.OemTakeoverSnapshotPath;
        if (File.Exists(path))
        {
            try
            {
                var parsed = ParseSnapshotServicesJson(File.ReadAllText(path));
                if (parsed.Count > 0) return parsed;
            }
            catch { }
        }

        var fallback = new List<ManagedOemServiceEntry>();
        foreach (string svcName in OemEnvironmentDiscovery.KnownOemServiceNames)
        {
            if (OemEnvironmentDiscovery.IsKernelDriverName(svcName)) continue;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svcName}", writable: false);
                if (key is null) continue;
                int svcType = key.GetValue("Type") is int t ? t : 0x10;
                if ((svcType & 0x03) != 0 && (svcType & 0x30) == 0) continue;
                fallback.Add(new ManagedOemServiceEntry(svcName, (int)ServiceStartAuto, WasRunning: true));
            }
            catch { }
        }
        return fallback;
    }

    public static (bool Success, int Win32Error) SetServiceStartType(string serviceName, uint startType)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return (false, Marshal.GetLastWin32Error());

        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_CHANGE_CONFIG | SERVICE_QUERY_CONFIG);
            if (svc == IntPtr.Zero)
                return (false, Marshal.GetLastWin32Error());

            try
            {
                bool ok = ChangeServiceConfigW(
                    svc,
                    SERVICE_NO_CHANGE,
                    startType,
                    SERVICE_NO_CHANGE,
                    null,
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null,
                    null);
                return ok ? (true, 0) : (false, Marshal.GetLastWin32Error());
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Called by MechrevoConsoleService (LocalSystem) on startup or IPC CmdAcquireOemTakeover:
    /// configures OEM service start types according to AutoStart state, stops running OEM services,
    /// and terminates conflicting OEM user-mode processes with zero UAC.
    /// </summary>
    public static OemHandoffResult AcquireRuntimeTakeover(
        bool autoStartEnabled,
        string? snapshotPath = null,
        IOemServiceControllerOps? ops = null)
    {
        var controller = ops ?? WindowsOemServiceControllerOps.Instance;
        var stopped = new List<string>();
        var warnings = new List<string>();
        var services = LoadManagedOemServices(snapshotPath);

        foreach (var entry in services)
        {
            var (_, targetOemStart, _) = ComputeServiceMatrix(
                OemHandoffTransition.RuntimeAcquire,
                autoStartEnabled,
                entry.OriginalStartMode,
                entry.WasRunning);

            var (cfgOk, cfgErr) = controller.SetStartType(entry.Name, targetOemStart);
            if (!cfgOk || !controller.TryGetStartType(entry.Name, out uint rbStart) || rbStart != targetOemStart)
                warnings.Add($"SetStartType({entry.Name}->{StartTypeLabel(targetOemStart)}) err={cfgErr}");

            var curStatus = controller.GetStatus(entry.Name);
            if (curStatus is null || curStatus.Value == ServiceControllerStatus.Stopped) continue;

            var (stopOk, finalStatus, stopErr) = controller.StopAndWaitStopped(entry.Name, TimeSpan.FromMilliseconds(3500));
            stopped.Add(entry.Name);
            if (!stopOk || finalStatus != ServiceControllerStatus.Stopped)
                warnings.Add($"StopService({entry.Name}) status={finalStatus} {stopErr}".Trim());
        }

        var killedProcs = controller.TerminateOemUserProcesses();
        foreach (string p in killedProcs)
        {
            if (!stopped.Contains(p, StringComparer.OrdinalIgnoreCase))
                stopped.Add(p);
        }

        RuntimeDiagnosticLog.Write(
            "HANDOFF",
            $"AcquireRuntimeTakeover autoStart={autoStartEnabled} managedSvcs={services.Count} stopped=[{string.Join(",", stopped)}] warnings=[{string.Join("; ", warnings)}]");

        return new OemHandoffResult(warnings.Count == 0, stopped.Count > 0, stopped, warnings);
    }

    /// <summary>
    /// Called by MechrevoConsoleService (LocalSystem) during explicit Complete Exit (CmdShutdownService)
    /// AFTER EC writes have already been locked and ApExist cleared:
    /// transitions service start types with read-back verification, starts OEM services within a single
    /// wall-clock budget, checks read-only owning-PID TCP listener readiness for GCUBridge,
    /// and rolls back any partially started OEM components before returning failure.
    /// </summary>
    public static OemExitHandoffOutcome HandoffToOemOnCompleteExit(
        bool autoStartEnabled,
        string? snapshotPath = null,
        IOemServiceControllerOps? ops = null,
        int totalBudgetMs = DefaultExitHandoffBudgetMs)
    {
        var controller = ops ?? WindowsOemServiceControllerOps.Instance;
        var services = LoadManagedOemServices(snapshotPath);
        return HandoffToOemOnCompleteExitCore(autoStartEnabled, services, controller, totalBudgetMs);
    }

    public static OemExitHandoffOutcome HandoffToOemOnCompleteExitCore(
        bool autoStartEnabled,
        IReadOnlyList<ManagedOemServiceEntry> services,
        IOemServiceControllerOps controller,
        int totalBudgetMs = DefaultExitHandoffBudgetMs)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<string>();
        var warnings = new List<string>();
        var previousStartTypes = new List<(string Name, uint OldStart)>();
        var modifiedStartTypes = new List<(string Name, uint OldStart)>();
        var startedOemNames = new List<string>();
        bool anyOemTouched = false;

        uint ourStart = autoStartEnabled ? ServiceStartAuto : ServiceStartDemand;
        if (!controller.TryGetStartType(OemTakeoverManager.HardwareServiceName, out uint prevOurStart))
        {
            warnings.Add($"ReadStartType({OemTakeoverManager.HardwareServiceName}) failed");
            return FinalizeFailure("无法读取本软件后台服务启动配置");
        }
        previousStartTypes.Add((OemTakeoverManager.HardwareServiceName, prevOurStart));

        foreach (var entry in services)
        {
            if (!controller.TryGetStartType(entry.Name, out uint prevOemStart))
            {
                warnings.Add($"ReadStartType({entry.Name}) failed");
                return FinalizeFailure($"无法读取原厂服务 {entry.Name} 启动配置");
            }
            previousStartTypes.Add((entry.Name, prevOemStart));
        }

        // 1. Update MechrevoConsoleService start type & verify read-back
        var (ourOk, ourErr) = controller.SetStartType(OemTakeoverManager.HardwareServiceName, ourStart);
        modifiedStartTypes.Add((OemTakeoverManager.HardwareServiceName, prevOurStart));
        if (!ourOk || !controller.TryGetStartType(OemTakeoverManager.HardwareServiceName, out uint rbOurStart) || rbOurStart != ourStart)
        {
            warnings.Add($"SetSelfStartType({StartTypeLabel(ourStart)}) err={ourErr}");
            return FinalizeFailure($"同步本软件服务启动类型失败（目标 {StartTypeLabel(ourStart)}）");
        }

        bool anyOemExpectedRunning = false;
        bool gcuBridgeStarted = false;

        // 2. Configure & start managed OEM services within single wall-clock budget
        for (int i = 0; i < services.Count; i++)
        {
            var entry = services[i];
            uint prevOemStart = previousStartTypes[i + 1].OldStart;
            var (_, exitOemStart, shouldStart) = ComputeServiceMatrix(
                OemHandoffTransition.CompleteExit,
                autoStartEnabled,
                entry.OriginalStartMode,
                entry.WasRunning);

            var (cfgOk, cfgErr) = controller.SetStartType(entry.Name, exitOemStart);
            modifiedStartTypes.Add((entry.Name, prevOemStart));
            anyOemTouched = true;
            if (!cfgOk || !controller.TryGetStartType(entry.Name, out uint rbOemStart) || rbOemStart != exitOemStart)
            {
                warnings.Add($"SetStartType({entry.Name}->{StartTypeLabel(exitOemStart)}) err={cfgErr}");
                return FinalizeFailure($"恢复原厂服务 {entry.Name} 启动类型失败");
            }

            if (!shouldStart)
            {
                items.Add($"{entry.Name}({StartTypeLabel(exitOemStart)}/no-start)");
                continue;
            }

            anyOemExpectedRunning = true;
            long remainingMs = totalBudgetMs - sw.ElapsedMilliseconds;
            if (remainingMs <= 300)
            {
                warnings.Add($"StartService({entry.Name}) budget-exhausted");
                return FinalizeFailure($"等待恢复原厂服务 {entry.Name} 超出交接总时间预算");
            }

            var startTimeout = TimeSpan.FromMilliseconds(Math.Min(4500, remainingMs));
            var initialStatus = controller.GetStatus(entry.Name);
            if (initialStatus == ServiceControllerStatus.Running)
            {
                items.Add($"{entry.Name}(already-running)");
                if (string.Equals(entry.Name, "GCUBridge", StringComparison.OrdinalIgnoreCase))
                    gcuBridgeStarted = true;
                continue;
            }

            startedOemNames.Add(entry.Name);
            var (startOk, finalStatus, startErr) = controller.StartAndWaitRunning(entry.Name, startTimeout);
            if (!startOk || finalStatus != ServiceControllerStatus.Running)
            {
                warnings.Add($"StartService({entry.Name}) status={finalStatus} {startErr}".Trim());
                return FinalizeFailure($"原厂服务 {entry.Name} 未能进入运行态（当前：{finalStatus}）");
            }

            items.Add($"{entry.Name}({StartTypeLabel(exitOemStart)}/Running)");
            if (string.Equals(entry.Name, "GCUBridge", StringComparison.OrdinalIgnoreCase))
                gcuBridgeStarted = true;
        }

        // 3. Read-only bridge listener & process probe (honest readiness reporting; never claims app-layer verified)
        var readiness = anyOemExpectedRunning
            ? OemHandoffReadiness.ServiceRunningNoListener
            : OemHandoffReadiness.NotRequired;
        string summary = anyOemExpectedRunning
            ? "原厂服务已启动，但未确认桥接监听（原厂可用性未确认）"
            : "无需恢复原厂后台服务";

        if (gcuBridgeStarted)
        {
            bool listenerMatched = false;
            bool procRunning = false;
            string probeDetail = "";
            long probeDeadlineMs = Math.Min(totalBudgetMs, sw.ElapsedMilliseconds + 3000);

            while (true)
            {
                (listenerMatched, procRunning, probeDetail) = controller.ProbeOemBridgeReadOnly("GCUBridge", OemMqttBridgePort);
                if (listenerMatched) break;
                if (sw.ElapsedMilliseconds >= probeDeadlineMs) break;
                Thread.Sleep(200);
            }

            items.Add($"GCUBridgeProbe({probeDetail})");
            if (listenerMatched)
            {
                readiness = OemHandoffReadiness.ListenerDetectedUnverified;
                summary = procRunning
                    ? $"原厂服务已启动并检测到端口 {OemMqttBridgePort} 监听及 GCUService 进程（原厂可用性未确认，请以原厂界面实际加载为准）"
                    : $"原厂服务已启动并检测到端口 {OemMqttBridgePort} 监听（原厂可用性未确认，请以原厂界面实际加载为准）";
            }
            else
            {
                warnings.Add($"GCUBridgeNoListener({probeDetail})");
                return FinalizeFailure(
                    $"原厂服务 GCUBridge 已启动，但未检测到端口 {OemMqttBridgePort} 监听（原厂桥接未就绪）",
                    OemHandoffReadiness.ServiceRunningNoListener);
            }
        }
        else if (anyOemExpectedRunning)
        {
            readiness = OemHandoffReadiness.ListenerDetectedUnverified;
            summary = "原厂后台服务已启动（无应用层校验，请以原厂界面实际加载为准）";
        }

        RuntimeDiagnosticLog.Write(
            "HANDOFF",
            $"CompleteExitHandoff OK readiness={readiness} elapsed={sw.ElapsedMilliseconds}ms autoStart={autoStartEnabled} ourStart={StartTypeLabel(ourStart)} items=[{string.Join(",", items)}]");

        return new OemExitHandoffOutcome(true, readiness, anyOemTouched, true, items, warnings, summary);

        OemExitHandoffOutcome FinalizeFailure(string primaryReason, OemHandoffReadiness failureReadiness = OemHandoffReadiness.Failed)
        {
            bool allStoppedClean = true;
            foreach (string startedName in startedOemNames)
            {
                var (rbStopOk, rbStatus, rbErr) = controller.StopAndWaitStopped(startedName, TimeSpan.FromMilliseconds(3000));
                if (!rbStopOk || rbStatus != ServiceControllerStatus.Stopped)
                {
                    allStoppedClean = false;
                    warnings.Add($"RollbackStop({startedName}) status={rbStatus} {rbErr}".Trim());
                }
            }
            if (startedOemNames.Count > 0)
            {
                controller.TerminateOemUserProcesses();
            }

            // Unconditionally verify EVERY managed OEM service is confirmed Stopped (never unlock EC writes while ANY OEM service is running or unconfirmed!)
            bool hasGcuBridge = false;
            foreach (var entry in services)
            {
                if (string.Equals(entry.Name, "GCUBridge", StringComparison.OrdinalIgnoreCase))
                    hasGcuBridge = true;

                var st = controller.GetStatus(entry.Name);
                if (st != ServiceControllerStatus.Stopped)
                {
                    allStoppedClean = false;
                    warnings.Add($"RollbackVerifyStopped({entry.Name}) status={(st.HasValue ? st.Value.ToString() : "Unknown")}");
                }
            }

            if (hasGcuBridge)
            {
                var (listenerMatched, oemProcRunning, probeDetail) = controller.ProbeOemBridgeReadOnly("GCUBridge", OemMqttBridgePort);
                if (listenerMatched || oemProcRunning)
                {
                    allStoppedClean = false;
                    warnings.Add($"RollbackVerifyBridgeActive({probeDetail})");
                }
            }

            bool allStartRestored = true;
            for (int r = modifiedStartTypes.Count - 1; r >= 0; r--)
            {
                var (svcName, oldStart) = modifiedStartTypes[r];
                var (rbCfgOk, rbCfgErr) = controller.SetStartType(svcName, oldStart);
                if (!rbCfgOk || !controller.TryGetStartType(svcName, out uint verifiedStart) || verifiedStart != oldStart)
                {
                    allStartRestored = false;
                    warnings.Add($"RollbackStartType({svcName}->{StartTypeLabel(oldStart)}) err={rbCfgErr}");
                }
            }

            bool rollbackClean = allStoppedClean && allStartRestored;
            string failSummary = rollbackClean
                ? $"{primaryReason}（已安全停止并回滚原厂服务改动）"
                : $"{primaryReason}（检测到原厂组件仍在运行或回滚未完全确认，已保持只读保护防止双写 EC）";

            RuntimeDiagnosticLog.Write(
                "HANDOFF",
                $"CompleteExitHandoff FAILED readiness={failureReadiness} elapsed={sw.ElapsedMilliseconds}ms rollbackClean={rollbackClean} reason=\"{primaryReason}\" warnings=[{string.Join("; ", warnings)}]");

            return new OemExitHandoffOutcome(false, failureReadiness, anyOemTouched, rollbackClean, items, warnings, failSummary);
        }
    }

    /// <summary>
    /// Called by MechrevoConsoleService (LocalSystem) via CmdSetAutoStartMode:
    /// atomically toggles MechrevoConsoleService between Auto/Manual and synchronizes OEM background
    /// service start types with read-back confirmation and full transactional rollback on any failure.
    /// </summary>
    public static (bool Success, string Detail) SyncAutoStartServices(
        bool autoStartEnabled,
        string? snapshotPath = null,
        IOemServiceControllerOps? ops = null)
    {
        var controller = ops ?? WindowsOemServiceControllerOps.Instance;
        var services = LoadManagedOemServices(snapshotPath);
        return SyncAutoStartServicesCore(autoStartEnabled, services, controller);
    }

    public static (bool Success, string Detail) SyncAutoStartServicesCore(
        bool autoStartEnabled,
        IReadOnlyList<ManagedOemServiceEntry> services,
        IOemServiceControllerOps controller)
    {
        var plan = new List<(string Name, uint OldStart, uint TargetStart)>();

        uint ourTarget = autoStartEnabled ? ServiceStartAuto : ServiceStartDemand;
        if (!controller.TryGetStartType(OemTakeoverManager.HardwareServiceName, out uint ourOld))
            return (false, $"无法读取 {OemTakeoverManager.HardwareServiceName} 当前启动类型");
        plan.Add((OemTakeoverManager.HardwareServiceName, ourOld, ourTarget));

        foreach (var entry in services)
        {
            if (!controller.TryGetStartType(entry.Name, out uint oemOld))
                return (false, $"无法读取原厂服务 {entry.Name} 当前启动类型");

            var (_, oemTarget, _) = ComputeServiceMatrix(
                OemHandoffTransition.SyncAutoStart,
                autoStartEnabled,
                entry.OriginalStartMode,
                entry.WasRunning);
            plan.Add((entry.Name, oemOld, oemTarget));
        }

        var synced = new List<string>();
        var touched = new List<(string Name, uint OldStart)>();
        string failureReason = "";

        foreach (var step in plan)
        {
            var (cfgOk, cfgErr) = controller.SetStartType(step.Name, step.TargetStart);
            touched.Add((step.Name, step.OldStart));
            if (!cfgOk)
            {
                failureReason = $"{step.Name}->{StartTypeLabel(step.TargetStart)} 写入失败(err={cfgErr})";
                break;
            }
            if (!controller.TryGetStartType(step.Name, out uint actual) || actual != step.TargetStart)
            {
                failureReason = $"{step.Name} 写后读回不一致(期望={StartTypeLabel(step.TargetStart)}, 实际={StartTypeLabel(actual)})";
                break;
            }
            synced.Add($"{step.Name}={StartTypeLabel(step.TargetStart)}");
        }

        if (string.IsNullOrEmpty(failureReason))
        {
            RuntimeDiagnosticLog.Write(
                "HANDOFF",
                $"SyncAutoStartServices OK autoStart={autoStartEnabled} verified=[{string.Join(",", synced)}]");
            return (true, string.Join(", ", synced));
        }

        var rollbackErrors = new List<string>();
        for (int i = touched.Count - 1; i >= 0; i--)
        {
            var (name, oldStart) = touched[i];
            var (rbOk, rbErr) = controller.SetStartType(name, oldStart);
            if (!rbOk || !controller.TryGetStartType(name, out uint verifiedOld) || verifiedOld != oldStart)
            {
                rollbackErrors.Add($"{name}回滚->{StartTypeLabel(oldStart)}失败(err={rbErr})");
            }
        }

        string detail = rollbackErrors.Count == 0
            ? $"{failureReason}（已完整回滚旧启动类型并读回确认）"
            : $"{failureReason}；部分回滚未确认：{string.Join("；", rollbackErrors)}";

        RuntimeDiagnosticLog.Write(
            "HANDOFF",
            $"SyncAutoStartServices FAILED autoStart={autoStartEnabled} detail=\"{detail}\"");
        return (false, detail);
    }

    /// <summary>
    /// Pure read-only TCP IPv4 listener table query returning owning PIDs for the requested local port
    /// via GetExtendedTcpTable (TCP_TABLE_OWNER_PID_LISTENER). Never sends network packets or connects.
    /// </summary>
    public static List<int> GetTcpListenerOwningPids(int port)
    {
        var pids = new List<int>();
        CollectTcpListenerPids(AF_INET, port, pids);
        CollectTcpListenerPids(AF_INET6, port, pids);
        return pids;
    }

    private static void CollectTcpListenerPids(int addressFamily, int port, List<int> pids)
    {
        try
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, bOrder: false, addressFamily, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (size <= 0) return;

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, bOrder: false, addressFamily, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0)
                    return;

                int rowCount = Marshal.ReadInt32(buffer);
                IntPtr rowPtr = IntPtr.Add(buffer, sizeof(int));
                int rowSize = addressFamily == AF_INET6
                    ? Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>()
                    : Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

                for (int i = 0; i < rowCount; i++)
                {
                    uint rawPort;
                    uint rawPid;
                    if (addressFamily == AF_INET6)
                    {
                        var row6 = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPtr);
                        rawPort = row6.localPort;
                        rawPid = row6.owningPid;
                    }
                    else
                    {
                        var row4 = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                        rawPort = row4.localPort;
                        rawPid = row4.owningPid;
                    }

                    int localPort = ((int)(rawPort & 0xFF) << 8) | (int)((rawPort >> 8) & 0xFF);
                    if (localPort == port)
                    {
                        int pid = unchecked((int)rawPid);
                        if (!pids.Contains(pid)) pids.Add(pid);
                    }
                    rowPtr = IntPtr.Add(rowPtr, rowSize);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }
    }

    internal static List<string> TerminateOemUserProcessesCore()
    {
        var killed = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int pass = 0; pass < 2; pass++)
        {
            bool killedAnyThisPass = false;

            foreach (string procName in RuntimeOemProcessNames)
            {
                try
                {
                    var procs = Process.GetProcessesByName(procName);
                    foreach (var p in procs)
                    {
                        try
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(800);
                            killedAnyThisPass = true;
                            if (seen.Add(procName)) killed.Add(procName);
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }

            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    try
                    {
                        string pName = proc.ProcessName;
                        if (OemEnvironmentDiscovery.IsExcludedNonOemString(pName)) continue;
                        string? path = null;
                        try { path = proc.MainModule?.FileName; } catch { }
                        if (string.IsNullOrWhiteSpace(path)) continue;
                        if ((!path.Contains(@"\Program Files\OEM\", StringComparison.OrdinalIgnoreCase) &&
                             !path.Contains(@"\Program Files (x86)\OEM\", StringComparison.OrdinalIgnoreCase)) ||
                            OemEnvironmentDiscovery.IsExcludedNonOemString(path))
                        {
                            continue;
                        }

                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(800);
                        killedAnyThisPass = true;
                        if (seen.Add(pName)) killed.Add(pName);
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch { }

            if (!killedAnyThisPass) break;
            if (pass == 0) Thread.Sleep(120);
        }

        return killed;
    }

    private static string StartTypeLabel(uint startType) => startType switch
    {
        ServiceStartAuto => "Auto",
        ServiceStartDemand => "Manual",
        ServiceStartDisabled => "Disabled",
        _ => startType.ToString()
    };

    private sealed class WindowsOemServiceControllerOps : IOemServiceControllerOps
    {
        public static readonly WindowsOemServiceControllerOps Instance = new();

        public bool TryGetStartType(string serviceName, out uint startType) =>
            OemServiceHandoff.TryGetServiceStartType(serviceName, out startType);

        public (bool Success, int Win32Error) SetStartType(string serviceName, uint startType) =>
            OemServiceHandoff.SetServiceStartType(serviceName, startType);

        public ServiceControllerStatus? GetStatus(string serviceName)
        {
            try
            {
                using var sc = new ServiceController(serviceName);
                return sc.Status;
            }
            catch
            {
                return null;
            }
        }

        public (bool Started, ServiceControllerStatus FinalStatus, string Error) StartAndWaitRunning(string serviceName, TimeSpan timeout)
        {
            // Bound potentially blocking SCM Start() call inside a worker task so total wall-clock budget holds
            var startTask = Task.Run(() =>
            {
                try
                {
                    using var sc = new ServiceController(serviceName);
                    if (sc.Status == ServiceControllerStatus.Running)
                        return (true, ServiceControllerStatus.Running, "");

                    if (sc.Status == ServiceControllerStatus.StopPending)
                    {
                        var stopWait = TimeSpan.FromMilliseconds(Math.Min(1200, Math.Max(200, timeout.TotalMilliseconds / 3)));
                        try { sc.WaitForStatus(ServiceControllerStatus.Stopped, stopWait); } catch { }
                        sc.Refresh();
                    }

                    if (sc.Status == ServiceControllerStatus.Stopped)
                        sc.Start();

                    try { sc.WaitForStatus(ServiceControllerStatus.Running, timeout); } catch { }
                    sc.Refresh();
                    return (sc.Status == ServiceControllerStatus.Running, sc.Status, "");
                }
                catch (Exception ex)
                {
                    var st = GetStatus(serviceName) ?? ServiceControllerStatus.Stopped;
                    return (false, st, ex.Message);
                }
            });

            int waitBudgetMs = Math.Max(300, (int)timeout.TotalMilliseconds + 250);
            if (startTask.Wait(waitBudgetMs))
                return startTask.Result;

            var liveStatus = GetStatus(serviceName) ?? ServiceControllerStatus.StartPending;
            return (liveStatus == ServiceControllerStatus.Running, liveStatus, "StartService timed out within budget");
        }

        public (bool Stopped, ServiceControllerStatus FinalStatus, string Error) StopAndWaitStopped(string serviceName, TimeSpan timeout)
        {
            var stopTask = Task.Run(() =>
            {
                try
                {
                    using var sc = new ServiceController(serviceName);
                    if (sc.Status == ServiceControllerStatus.Stopped)
                        return (true, ServiceControllerStatus.Stopped, "");

                    if (sc.Status != ServiceControllerStatus.StopPending)
                        sc.Stop();

                    try { sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout); } catch { }
                    sc.Refresh();
                    return (sc.Status == ServiceControllerStatus.Stopped, sc.Status, "");
                }
                catch (Exception ex)
                {
                    var st = GetStatus(serviceName) ?? ServiceControllerStatus.Stopped;
                    return (st == ServiceControllerStatus.Stopped, st, ex.Message);
                }
            });

            int waitBudgetMs = Math.Max(300, (int)timeout.TotalMilliseconds + 250);
            if (stopTask.Wait(waitBudgetMs))
                return stopTask.Result;

            var liveStatus = GetStatus(serviceName) ?? ServiceControllerStatus.StopPending;
            return (liveStatus == ServiceControllerStatus.Stopped, liveStatus, "StopService timed out");
        }

        public (bool ListenerOwnerMatched, bool OemProcessRunning, string Detail) ProbeOemBridgeReadOnly(string serviceName, int mqttPort)
        {
            var listenerPids = GetTcpListenerOwningPids(mqttPort);
            bool ownerMatched = false;
            var matchedNames = new List<string>();
            foreach (int pid in listenerPids)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    string pName = proc.ProcessName;
                    bool isOemOwner =
                        pName.Equals(serviceName, StringComparison.OrdinalIgnoreCase) ||
                        pName.Equals("GCUBridge", StringComparison.OrdinalIgnoreCase) ||
                        pName.Equals("GCUService", StringComparison.OrdinalIgnoreCase) ||
                        pName.Contains("Uniwill", StringComparison.OrdinalIgnoreCase);
                    if (isOemOwner)
                    {
                        ownerMatched = true;
                        matchedNames.Add($"{pName}#{pid}");
                    }
                }
                catch { }
            }

            bool gcuRunning = false;
            try
            {
                var gcuProcs = Process.GetProcessesByName("GCUService");
                gcuRunning = gcuProcs.Length > 0;
                foreach (var p in gcuProcs) p.Dispose();
            }
            catch { }

            string detail = ownerMatched
                ? $"port={mqttPort},owner=[{string.Join("+", matchedNames)}],gcuSvc={gcuRunning}"
                : $"port={mqttPort},pids=[{string.Join(",", listenerPids)}],ownerMatched=False,gcuSvc={gcuRunning}";
            return (ownerMatched, gcuRunning, detail);
        }

        public List<string> TerminateOemUserProcesses() => TerminateOemUserProcessesCore();
    }
}

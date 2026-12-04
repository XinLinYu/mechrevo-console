using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.Json;
using Mechrevo.Contracts;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Mechrevo.Hardware.Core;

/// <summary>
/// Session-1 Precision TouchPad bridge for Windows 10/11 I2C HID touchpads.
/// Reads true OS state from PrecisionTouchPad\Status\Enabled and toggles via
/// Windows' native Win+LCtrl+F24 hotkey (matching OEM OSDTpDetect behavior),
/// verifying the state actually flipped instead of blindly assuming success.
/// </summary>
public static class PrecisionTouchpadBridge
{
    private const string StatusKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status";
    private const string StatusValueName = "Enabled";

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_F24 = 0x87;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    public static bool HasPrecisionTouchpadStatusKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StatusKeyPath, writable: false);
            return key?.GetValue(StatusValueName) is not null;
        }
        catch { return false; }
    }

    public static bool IsTouchpadEnabled(bool fallback = true)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StatusKeyPath, writable: false);
            if (key?.GetValue(StatusValueName) is int v)
                return v != 0;
        }
        catch { }
        return fallback;
    }

    /// <summary>
    /// Ensures Windows 11 Precision TouchPad state matches <paramref name="desiredEnabled"/>.
    /// Primary path: official Windows Settings helper SystemSettingsAdminFlows.exe EnableTouchPad 1/0
    /// (instantaneous, zero UAC, bypasses UIPI hotkey blocking on Windows 11 24H2/25H2+).
    /// Fallback path: OEM Win+LCtrl+F24 keybd_event sequence.
    /// Verifies PrecisionTouchPad\Status\Enabled actually flipped before returning true.
    /// </summary>
    public static bool SetTouchpadEnabled(bool desiredEnabled)
    {
        if (!HasPrecisionTouchpadStatusKey())
            return false;

        if (IsTouchpadEnabled() == desiredEnabled)
            return true;

        // 1. Official Windows 11 SystemSettingsAdminFlows.exe (signed Windows auto-elevate helper, zero UAC via ShellExecute!)
        string sysFlows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "SystemSettingsAdminFlows.exe");
        if (File.Exists(sysFlows))
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo(sysFlows, $"EnableTouchPad {(desiredEnabled ? "1" : "0")}")
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                proc?.WaitForExit(3000);
                for (int i = 0; i < 16; i++)
                {
                    if (IsTouchpadEnabled() == desiredEnabled)
                        return true;
                    Thread.Sleep(25);
                }
            }
            catch { }
        }

        // 2. Fallback: OEM Win+LCtrl+F24 hotkey toggle
        SendTouchpadToggleHotkey();
        for (int i = 0; i < 14; i++)
        {
            Thread.Sleep(25);
            if (IsTouchpadEnabled() == desiredEnabled)
                return true;
        }

        return IsTouchpadEnabled() == desiredEnabled;
    }

    private static void SendTouchpadToggleHotkey()
    {
        static INPUT MakeKey(ushort vk, bool keyUp, bool extended = false)
        {
            uint flags = (keyUp ? KEYEVENTF_KEYUP : 0u) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = (ushort)MapVirtualKeyW(vk, 0),
                        dwFlags = flags
                    }
                }
            };
        }

        var seq = new[]
        {
            MakeKey(VK_LCONTROL, keyUp: false),
            MakeKey(VK_LWIN, keyUp: false, extended: true),
            MakeKey(VK_F24, keyUp: false),
            MakeKey(VK_F24, keyUp: true),
            MakeKey(VK_LWIN, keyUp: true, extended: true),
            MakeKey(VK_LCONTROL, keyUp: true)
        };
        SendInput((uint)seq.Length, seq, Marshal.SizeOf<INPUT>());
    }
}

/// <summary>
/// Detects conflicting OEM Mechrevo ControlCenter3 services/processes,
/// manages lossless takeover &amp; restore, and manages autostart while blocking OEM autostart.
/// </summary>
public static class OemTakeoverManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunValueName = "MechrevoTrayOsd";
    private const string UwpSystemAppDataPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    private static readonly string[] OemProcessNames =
    {
        "GCUService", "OSDTpDetect", "SystrayComponent",
        "ControlCenter", "ControlCenter3", "ControlCenterU", "ControlCenterTray",
        "GamingCenter", "GamingCenterTray", "UniwillService", "MechrevoControlCenter"
    };

    public static (bool HasConflict, List<string> ActiveItems) DetectConflictingOem()
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddItem(string label)
        {
            if (seen.Add(label)) items.Add(label);
        }

        foreach (var svcName in OemEnvironmentDiscovery.KnownOemServiceNames)
        {
            try
            {
                using var sc = new ServiceController(svcName);
                if (sc.Status == ServiceControllerStatus.Running || sc.Status == ServiceControllerStatus.StartPending)
                    AddItem($"原厂后台硬件服务 ({svcName})");
            }
            catch { }
        }

        foreach (var name in OemProcessNames)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length > 0)
                {
                    AddItem(name switch
                    {
                        "GCUService" => "原厂控制中心后台 (GCUService)",
                        "OSDTpDetect" => "原厂快捷键提示服务 (OSDTpDetect)",
                        "SystrayComponent" => "原厂系统托盘组件 (SystrayComponent)",
                        _ => $"原厂控制台 ({name})"
                    });
                }
                foreach (var p in procs) p.Dispose();
            }
            catch { }
        }

        // Also detect any running executable launched from Program Files\OEM\ (catches model-specific OEM exe names)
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
                    if (!string.IsNullOrWhiteSpace(path) &&
                        (path.Contains(@"\Program Files\OEM\", StringComparison.OrdinalIgnoreCase) ||
                         path.Contains(@"\Program Files (x86)\OEM\", StringComparison.OrdinalIgnoreCase)) &&
                        !OemEnvironmentDiscovery.IsExcludedNonOemString(path))
                    {
                        AddItem($"原厂控制台 ({pName})");
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        return (items.Count > 0, items);
    }

    public static bool IsOemServiceAutoStart()
    {
        foreach (var svcName in OemEnvironmentDiscovery.KnownOemServiceNames)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svcName}", writable: false);
                if (key?.GetValue("Start") is int startType && startType == 2)
                    return true; // SERVICE_AUTO_START
            }
            catch { }
        }
        return false;
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    /// <summary>
    /// Detects whether the user disabled MechrevoTrayOsd via Windows Settings -> Startup Apps / Task Manager
    /// (which sets an odd leading byte in Explorer\StartupApproved\Run without modifying Windows Service start types).
    /// </summary>
    public static bool IsTrayStartupApprovedDisabled()
    {
        try
        {
            if (!IsAutoStartEnabled()) return false;
            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: false);
            if (approvedKey?.GetValue(RunValueName) is byte[] bytes && bytes.Length > 0)
                return (bytes[0] & 0x01) == 0x01;
        }
        catch { }
        return false;
    }

    public static bool TrySetAutoStartRunEntry(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (enable)
            {
                string trayPath = ResolveTrayOsdExePath();
                if (string.IsNullOrEmpty(trayPath))
                    return false;
                key.SetValue(RunValueName, $"\"{trayPath}\"");
                // Clear any disabled flag in StartupApproved\Run so re-enabling inside the app actually launches TrayOsd
                try
                {
                    using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
                    approved?.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                catch { }
                return IsAutoStartEnabled();
            }

            key.DeleteValue(RunValueName, throwOnMissingValue: false);
            return !IsAutoStartEnabled();
        }
        catch
        {
            return false;
        }
    }

    public static void SetOemUwpStartupBlocked(bool block)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(UwpSystemAppDataPath, writable: false);
            if (root is null) return;
            foreach (var pkgName in root.GetSubKeyNames())
            {
                if (!OemEnvironmentDiscovery.MatchesOemControlCenterToken(pkgName)) continue;
                using var pkgKey = root.OpenSubKey(pkgName, writable: false);
                if (pkgKey is null) continue;
                foreach (var taskName in pkgKey.GetSubKeyNames())
                {
                    try
                    {
                        using var taskKey = pkgKey.OpenSubKey(taskName, writable: true);
                        if (taskKey?.GetValue("State") is not null)
                            taskKey.SetValue("State", block ? 1 : 2, RegistryValueKind.DWord);
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Enables or disables TrayOsd login autostart. When enabling, also blocks OEM UWP startup
    /// immediately and signals if elevated takeover is needed to disable OEM GCUBridge service.
    /// </summary>
    public static (bool Success, bool NeedsElevatedOemBlock) SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (enable)
            {
                string trayPath = ResolveTrayOsdExePath();
                if (string.IsNullOrEmpty(trayPath))
                    return (false, false);
                key.SetValue(RunValueName, $"\"{trayPath}\"");
                SetOemUwpStartupBlocked(true);
                bool oemStillAuto = IsOemServiceAutoStart() || DetectConflictingOem().HasConflict;
                return (true, oemStillAuto);
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                return (true, false);
            }
        }
        catch
        {
            return (false, false);
        }
    }

    public static string ResolveTrayOsdExePath() =>
        ConsolePaths.ResolveSiblingExecutable("TrayOsd", "Mechrevo.TrayOsd.exe", "Mechrevo.TrayOsd");

    public static string ResolveConsoleExePath() =>
        ConsolePaths.ResolveSiblingExecutable("Console", "Mechrevo.Console.exe", "Mechrevo.Console");

    public static bool IsTrayOsdRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("Mechrevo.TrayOsd");
            bool running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch { return false; }
    }

    public static bool EnsureTrayOsdRunning()
    {
        if (IsTrayOsdRunning()) return true;
        try
        {
            string exe = ResolveTrayOsdExePath();
            if (string.IsNullOrEmpty(exe)) return false;
            Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
            return true;
        }
        catch { return false; }
    }

    public const string HardwareServiceName = "MechrevoConsoleService";

    public static bool TryEnsureServiceRunning(int waitMs = 2000)
    {
        try
        {
            using var sc = new ServiceController(HardwareServiceName);
            var status = sc.Status;
            if (status == ServiceControllerStatus.Running)
                return true;

            if (status == ServiceControllerStatus.StopPending)
            {
                try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMilliseconds(Math.Min(1000, waitMs))); }
                catch { }
                sc.Refresh();
                status = sc.Status;
            }

            if (status == ServiceControllerStatus.Stopped)
            {
                try { sc.Start(); }
                catch { return false; }
            }

            try
            {
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(Math.Max(300, waitMs)));
                return true;
            }
            catch
            {
                sc.Refresh();
                return sc.Status == ServiceControllerStatus.Running;
            }
        }
        catch
        {
            return false;
        }
    }

    public const int CompleteExitIpcTimeoutMs = 15000;

    public sealed record CompleteExitExecutionResult(
        bool ShouldExitApp,
        OemHandoffReadiness Readiness,
        bool ServiceStopped,
        bool ReadOnlyLocked,
        string Message,
        string OperationToken = "");

    private static bool IsReadyForCompleteExit(OemHandoffReadiness readiness) =>
        readiness is OemHandoffReadiness.NotRequired or OemHandoffReadiness.ListenerDetectedUnverified;

    /// <summary>
    /// Pure reconciliation logic when a Complete Exit IPC call times out after connecting to the pipe.
    /// Checks ONLY the outcome of the SAME operation token and live read-only service states —
    /// NEVER blindly retries or wakes MechrevoConsoleService (which would steal EC back from OEM).
    /// </summary>
    public static CompleteExitExecutionResult ReconcileTimedOutCompleteExit(
        string operationToken,
        bool forceExit,
        Func<HandoffTransactionRecord?> readTransaction,
        Func<ServiceControllerStatus?> getOurServiceStatus,
        Func<bool> needsOemExitHandoff)
    {
        var tx = readTransaction();
        if (tx is not null &&
            string.Equals(tx.OperationToken, operationToken, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(tx.Phase, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            var ourStatus = getOurServiceStatus();
            bool stopped = ourStatus == ServiceControllerStatus.Stopped;
            if (tx.Success && tx.ServiceStopping && IsReadyForCompleteExit(tx.Readiness))
            {
                if (stopped)
                {
                    return new CompleteExitExecutionResult(
                        ShouldExitApp: true,
                        Readiness: tx.Readiness,
                        ServiceStopped: true,
                        ReadOnlyLocked: tx.ReadOnlyLocked,
                        Message: tx.Message,
                        OperationToken: operationToken);
                }

                return new CompleteExitExecutionResult(
                    ShouldExitApp: forceExit,
                    Readiness: forceExit ? tx.Readiness : OemHandoffReadiness.TimedOutUncertain,
                    ServiceStopped: false,
                    ReadOnlyLocked: true,
                    Message: ourStatus is null
                        ? "原厂交接已完成，但无法读取本软件后台服务状态，未能确认已停机，已阻止静默退出。请稍候重新核验，或选择仅强制退出本软件。"
                        : "原厂交接已完成，但本软件后台服务尚未停止，已阻止静默退出。请稍候重新核验，或选择仅强制退出本软件。",
                    OperationToken: operationToken);
            }
            return new CompleteExitExecutionResult(
                ShouldExitApp: forceExit,
                Readiness: tx.Readiness,
                ServiceStopped: stopped,
                ReadOnlyLocked: tx.ReadOnlyLocked,
                Message: tx.Message,
                OperationToken: operationToken);
        }

        var liveOurStatus = getOurServiceStatus();
        return new CompleteExitExecutionResult(
            ShouldExitApp: forceExit,
            Readiness: OemHandoffReadiness.TimedOutUncertain,
            ServiceStopped: liveOurStatus == ServiceControllerStatus.Stopped,
            ReadOnlyLocked: true,
            Message: "等待退出交接响应超时，尚无法确认同一次原厂交接是否完成；为防止误抢占原厂，未自动唤醒本软件服务。请稍候重新核验，或选择仅强制退出本软件。",
            OperationToken: operationToken);
    }

    public static bool StopHardwareServiceGracefully(int waitMs = 6000) =>
        StopHardwareServiceGracefullyDetailed(forceExit: false, waitMs: waitMs).ShouldExitApp;

    /// <summary>
    /// Gracefully hands off hardware control back to OEM services and stops MechrevoConsoleService
    /// (exit code 0 so SCM failure recovery will NOT auto-restart it).
    /// Blocks silent exit if OEM handoff fails or pipe is unreachable while OEM still needs restoration.
    /// When <paramref name="existingToken"/> is supplied with <paramref name="forceExit"/>=false,
    /// performs STRICTLY read-only reconciliation of that original operation token (never wakes the service
    /// and never sends a duplicate shutdown/handoff request).
    /// </summary>
    public static CompleteExitExecutionResult StopHardwareServiceGracefullyDetailed(
        bool forceExit = false,
        int waitMs = 6000,
        string? existingToken = null)
    {
        return ExecuteCompleteExitCore(
            forceExit: forceExit,
            waitMs: waitMs,
            existingToken: existingToken,
            autoStartEnabled: IsAutoStartEnabled(),
            isServiceInstalled: OemServiceHandoff.IsHardwareServiceInstalled,
            readTransaction: () => OemServiceHandoff.ReadHandoffTransaction(),
            getOurServiceStatus: GetHardwareServiceStatus,
            needsOemExitHandoff: () => OemServiceHandoff.NeedsOemExitHandoff(),
            wakeService: ms => TryEnsureServiceRunning(waitMs: ms),
            sendShutdownIpc: req =>
            {
                try
                {
                    var ipc = new ConsoleIpcClient();
                    return ipc.SendDetailedAsync(
                        IpcConstants.CmdShutdownService,
                        req,
                        connectTimeoutMs: 1200,
                        totalTimeoutMs: CompleteExitIpcTimeoutMs).GetAwaiter().GetResult();
                }
                catch
                {
                    return default;
                }
            },
            waitServiceStopped: WaitHardwareServiceStopped,
            sleepMs: Thread.Sleep,
            probeOemReadOnlyReadiness: () => OemServiceHandoff.ProbeReadOnlyOemExitReadiness());
    }

    public static CompleteExitExecutionResult ExecuteCompleteExitCore(
        bool forceExit,
        int waitMs,
        string? existingToken,
        bool autoStartEnabled,
        Func<bool> isServiceInstalled,
        Func<HandoffTransactionRecord?> readTransaction,
        Func<ServiceControllerStatus?> getOurServiceStatus,
        Func<bool> needsOemExitHandoff,
        Func<int, bool> wakeService,
        Func<CompleteExitRequest, IpcCallResult> sendShutdownIpc,
        Func<int, bool, bool> waitServiceStopped,
        Action<int>? sleepMs = null,
        Func<OemHandoffReadiness>? probeOemReadOnlyReadiness = null)
    {
        string token = string.IsNullOrWhiteSpace(existingToken) ? Guid.NewGuid().ToString("N") : existingToken.Trim();
        var sleep = sleepMs ?? (_ => { });

        if (!isServiceInstalled())
        {
            return new CompleteExitExecutionResult(
                ShouldExitApp: true,
                Readiness: OemHandoffReadiness.NotRequired,
                ServiceStopped: true,
                ReadOnlyLocked: false,
                Message: "未安装后台硬件服务，可直接退出",
                OperationToken: token);
        }

        // Strict read-only re-verification of a previously timed-out transaction token:
        // NEVER wakes MechrevoConsoleService and NEVER sends another CmdShutdownService request!
        if (!string.IsNullOrWhiteSpace(existingToken))
        {
            var tx = readTransaction();
            bool txCompletedReady = tx is not null &&
                string.Equals(tx.OperationToken, token, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(tx.Phase, "Completed", StringComparison.OrdinalIgnoreCase) &&
                tx.Success &&
                tx.ServiceStopping &&
                IsReadyForCompleteExit(tx.Readiness);

            if (txCompletedReady)
            {
                bool stopped = waitServiceStopped(waitMs, forceExit);
                if (stopped || forceExit)
                {
                    return new CompleteExitExecutionResult(
                        ShouldExitApp: true,
                        Readiness: tx!.Readiness,
                        ServiceStopped: stopped,
                        ReadOnlyLocked: tx.ReadOnlyLocked,
                        Message: tx.Message,
                        OperationToken: token);
                }

                return new CompleteExitExecutionResult(
                    ShouldExitApp: false,
                    Readiness: OemHandoffReadiness.TimedOutUncertain,
                    ServiceStopped: false,
                    ReadOnlyLocked: true,
                    Message: "原厂交接已完成，但在等待时间内未确认本软件后台服务停止，已阻止静默退出。请稍候重新核验，或选择仅强制退出本软件。",
                    OperationToken: token);
            }

            var prevCheck = ReconcileTimedOutCompleteExit(
                token,
                forceExit: false,
                readTransaction,
                getOurServiceStatus,
                needsOemExitHandoff);

            if (!forceExit)
            {
                RuntimeDiagnosticLog.Write(
                    "HANDOFF",
                    $"ReVerifyCompleteExit read-only token={token} readiness={prevCheck.Readiness} serviceStopped={prevCheck.ServiceStopped}");
                return prevCheck;
            }

            // Explicit ForceExit after a timed-out transaction: stop our service directly without waking or re-running OEM handoff
            bool forceStopped = waitServiceStopped(waitMs, true);
            return new CompleteExitExecutionResult(
                ShouldExitApp: true,
                Readiness: prevCheck.Readiness,
                ServiceStopped: forceStopped,
                ReadOnlyLocked: true,
                Message: "已按强制退出请求停止本软件服务（未重复触发原厂交接）",
                OperationToken: token);
        }

        var preStatus = getOurServiceStatus();
        if (preStatus == ServiceControllerStatus.Stopped)
        {
            var preOemReadiness = probeOemReadOnlyReadiness is not null
                ? probeOemReadOnlyReadiness()
                : (needsOemExitHandoff() ? OemHandoffReadiness.Failed : OemHandoffReadiness.NotRequired);
            if (forceExit || IsReadyForCompleteExit(preOemReadiness))
            {
                return new CompleteExitExecutionResult(
                    ShouldExitApp: true,
                    Readiness: forceExit ? OemHandoffReadiness.NotRequired : preOemReadiness,
                    ServiceStopped: true,
                    ReadOnlyLocked: false,
                    Message: preOemReadiness == OemHandoffReadiness.ListenerDetectedUnverified
                        ? "后台服务已停止，且已只读确认原厂服务与桥接监听在位（原厂可用性未确认，请以原厂界面实际加载为准）"
                        : "后台服务已停止且无需恢复原厂服务",
                    OperationToken: token);
            }

            // Service was ALREADY Stopped before we called -> wake once (zero UAC) only so it can perform elevated OEM restoration
            RuntimeDiagnosticLog.Write("HANDOFF", $"CompleteExit waking stopped service to restore OEM token={token}");
            if (!wakeService(3500))
            {
                return new CompleteExitExecutionResult(
                    ShouldExitApp: false,
                    Readiness: OemHandoffReadiness.Failed,
                    ServiceStopped: true,
                    ReadOnlyLocked: false,
                    Message: "后台独立硬件服务当前未运行且免授权唤醒失败，原厂后台服务尚未恢复，已阻止静默退出。",
                    OperationToken: token);
            }
        }

        var req = new CompleteExitRequest(autoStartEnabled, forceExit, token);
        var call = sendShutdownIpc(req);
        RuntimeDiagnosticLog.Write(
            "HANDOFF",
            $"StopHardwareServiceGracefullyDetailed token={token} force={forceExit} pipeConnected={call.PipeConnected} hasResp={call.Response is not null} respOk={call.Response?.Success}");

        // Case 1: Service returned a structured response
        if (call.Response is not null)
        {
            CompleteExitHandoffResponse? parsed = null;
            if (!string.IsNullOrWhiteSpace(call.Response.PayloadJson))
            {
                try { parsed = JsonSerializer.Deserialize<CompleteExitHandoffResponse>(call.Response.PayloadJson); }
                catch { }
            }

            bool ok = parsed?.Success ?? call.Response.Success;
            var readiness = parsed?.Readiness ?? (ok ? OemHandoffReadiness.ServiceRunningNoListener : OemHandoffReadiness.Failed);
            bool readOnlyLocked = parsed?.ReadOnlyLocked ?? false;
            string msg = parsed?.Message ?? call.Response.Error ?? (ok ? "后台服务已交接并停机" : "原厂交接未能确认成功");
            bool readyToExit = ok && IsReadyForCompleteExit(readiness);

            if (!readyToExit && !forceExit)
            {
                return new CompleteExitExecutionResult(
                    ShouldExitApp: false,
                    Readiness: readiness,
                    ServiceStopped: false,
                    ReadOnlyLocked: readOnlyLocked,
                    Message: msg,
                    OperationToken: token);
            }

            bool stopped = waitServiceStopped(waitMs, forceExit);
            if (!forceExit && !stopped)
            {
                return new CompleteExitExecutionResult(
                    ShouldExitApp: false,
                    Readiness: OemHandoffReadiness.TimedOutUncertain,
                    ServiceStopped: false,
                    ReadOnlyLocked: true,
                    Message: "原厂交接已完成，但在等待时间内未确认本软件后台服务停止，已阻止静默退出。请稍候重新核验，或选择仅强制退出本软件。",
                    OperationToken: token);
            }

            return new CompleteExitExecutionResult(
                ShouldExitApp: true,
                Readiness: readiness,
                ServiceStopped: stopped,
                ReadOnlyLocked: readOnlyLocked,
                Message: msg,
                OperationToken: token);
        }

        // Case 2: Pipe connected, but response timed out -> reconcile SAME transaction only, NEVER blindly wake/re-takeover!
        if (call.PipeConnected)
        {
            for (int i = 0; i < 12; i++)
            {
                var tx = readTransaction();
                if (tx is not null &&
                    string.Equals(tx.OperationToken, token, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(tx.Phase, "Completed", StringComparison.OrdinalIgnoreCase))
                {
                    if (tx.Success && tx.ServiceStopping && IsReadyForCompleteExit(tx.Readiness))
                    {
                        bool stopped = waitServiceStopped(waitMs, forceExit);
                        if (stopped || forceExit)
                        {
                            return new CompleteExitExecutionResult(
                                ShouldExitApp: true,
                                Readiness: tx.Readiness,
                                ServiceStopped: stopped,
                                ReadOnlyLocked: tx.ReadOnlyLocked,
                                Message: tx.Message,
                                OperationToken: token);
                        }

                        return new CompleteExitExecutionResult(
                            ShouldExitApp: false,
                            Readiness: OemHandoffReadiness.TimedOutUncertain,
                            ServiceStopped: false,
                            ReadOnlyLocked: true,
                            Message: "原厂交接已完成，但在等待时间内未确认本软件后台服务停止，已阻止静默退出。请稍候重新核验，或选择仅强制退出本软件。",
                            OperationToken: token);
                    }

                    if (!forceExit)
                    {
                        var liveStatus = getOurServiceStatus();
                        return new CompleteExitExecutionResult(
                            ShouldExitApp: false,
                            Readiness: tx.Readiness,
                            ServiceStopped: liveStatus == ServiceControllerStatus.Stopped,
                            ReadOnlyLocked: tx.ReadOnlyLocked,
                            Message: tx.Message,
                            OperationToken: token);
                    }
                    break;
                }
                sleep(250);
            }

            if (forceExit)
            {
                bool stopped = waitServiceStopped(waitMs, true);
                return new CompleteExitExecutionResult(
                    ShouldExitApp: true,
                    Readiness: OemHandoffReadiness.TimedOutUncertain,
                    ServiceStopped: stopped,
                    ReadOnlyLocked: true,
                    Message: "已强制停止本软件服务（交接响应超时，原厂状态未确认）",
                    OperationToken: token);
            }

            return ReconcileTimedOutCompleteExit(
                token,
                forceExit: false,
                readTransaction,
                getOurServiceStatus,
                needsOemExitHandoff);
        }

        // Case 3: Pipe unreachable -> MUST still perform read-only verification of managed OEM bridge before allowing normal exit!
        var readOnlyOemReadiness = probeOemReadOnlyReadiness is not null
            ? probeOemReadOnlyReadiness()
            : (needsOemExitHandoff() ? OemHandoffReadiness.Failed : OemHandoffReadiness.NotRequired);
        if (forceExit || IsReadyForCompleteExit(readOnlyOemReadiness))
        {
            bool stopped = waitServiceStopped(waitMs, true);
            if (!forceExit && !stopped)
            {
                return new CompleteExitExecutionResult(
                    ShouldExitApp: false,
                    Readiness: OemHandoffReadiness.Failed,
                    ServiceStopped: false,
                    ReadOnlyLocked: false,
                    Message: "无法连接后台服务管道，且未能确认本软件后台服务已停止，已阻止静默退出。",
                    OperationToken: token);
            }
            return new CompleteExitExecutionResult(
                ShouldExitApp: true,
                Readiness: forceExit ? OemHandoffReadiness.Failed : readOnlyOemReadiness,
                ServiceStopped: stopped,
                ReadOnlyLocked: false,
                Message: forceExit
                    ? "已按强制退出请求停止本软件服务（未恢复原厂服务）"
                    : readOnlyOemReadiness == OemHandoffReadiness.ListenerDetectedUnverified
                        ? "已只读确认原厂服务及桥接监听在位，并已停止本软件后台服务（原厂可用性未确认，请以原厂界面实际加载为准）"
                        : "无需恢复原厂服务，已停止本软件后台服务",
                OperationToken: token);
        }

        return new CompleteExitExecutionResult(
            ShouldExitApp: false,
            Readiness: readOnlyOemReadiness,
            ServiceStopped: false,
            ReadOnlyLocked: false,
            Message: readOnlyOemReadiness == OemHandoffReadiness.ServiceRunningNoListener
                ? "无法连接后台独立硬件服务管道，原厂服务 GCUBridge 虽在运行但未检测到端口 13688 监听，已阻止静默退出。"
                : "无法连接后台独立硬件服务管道，原厂后台服务或桥接监听尚未确认恢复，已阻止静默退出。",
            OperationToken: token);
    }

    private static ServiceControllerStatus? GetHardwareServiceStatus()
    {
        try
        {
            using var sc = new ServiceController(HardwareServiceName);
            return sc.Status;
        }
        catch
        {
            return null;
        }
    }

    private static bool WaitHardwareServiceStopped(int waitMs, bool issueScmStopBackup)
    {
        try
        {
            using var sc = new ServiceController(HardwareServiceName);
            var st = sc.Status;
            if (st == ServiceControllerStatus.Stopped)
                return true;

            if (issueScmStopBackup && (st == ServiceControllerStatus.Running || st == ServiceControllerStatus.StartPending))
            {
                try { sc.Stop(); } catch { }
            }

            int deadline = Environment.TickCount + Math.Max(500, waitMs);
            while (Environment.TickCount < deadline)
            {
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped)
                    return true;
                Thread.Sleep(100);
            }

            sc.Refresh();
            return sc.Status == ServiceControllerStatus.Stopped;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Unified Complete Exit (彻底退出, ADR-0010 / ADR-0015): locks writes, verifies OEM handoff,
    /// cleanly stops MechrevoConsoleService, and only then terminates all Mechrevo.TrayOsd and
    /// Mechrevo.Console processes. When handoff fails (and forceExit=false), returns failure without
    /// terminating sibling processes so the caller can keep the UI open and prompt the user.
    /// </summary>
    public static CompleteExitExecutionResult TerminateAllAppProcessesDetailed(
        bool excludeCurrentProcess = true,
        bool forceExit = false,
        string? existingToken = null)
    {
        int currentPid = excludeCurrentProcess ? Environment.ProcessId : -1;

        var stopResult = StopHardwareServiceGracefullyDetailed(forceExit, waitMs: 6000, existingToken: existingToken);
        if (!stopResult.ShouldExitApp)
            return stopResult;

        foreach (string procName in new[] { "Mechrevo.TrayOsd", "Mechrevo.Console" })
        {
            KillProcessesByNameAndWait(procName, currentPid, waitMs: 1200);
        }
        return stopResult;
    }

    public static void TerminateAllAppProcesses(bool excludeCurrentProcess = true) =>
        _ = TerminateAllAppProcessesDetailed(excludeCurrentProcess, forceExit: false);

    private static void KillProcessesByNameAndWait(string processName, int excludePid, int waitMs)
    {
        try
        {
            var procs = Process.GetProcessesByName(processName);
            foreach (var p in procs)
            {
                try
                {
                    if (p.Id == excludePid) continue;
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(waitMs);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }

    public static void StopTrayOsd()
    {
        KillProcessesByNameAndWait("Mechrevo.TrayOsd", excludePid: -1, waitMs: 1000);
    }

    private static string TakeoverLogPath => ConsolePaths.TakeoverLogPath;

    public static async Task<(bool Success, string Message)> RunElevatedTakeoverAsync(bool registerAutoStart)
    {
        string script = ConsolePaths.ResolveToolScript("Install-Takeover.ps1");
        if (string.IsNullOrEmpty(script))
            return (false, "未找到无损接管脚本 Install-Takeover.ps1。");

        // Let Install-Takeover.ps1 snapshot original OEM UWP/Run states BEFORE disabling them!
        string args = $"-PauseOriginalGcuBridge 1 -DisableLegacyStartupTask 1 -RegisterTrayAutoStart {(registerAutoStart ? 1 : 0)} -LaunchTrayNow 0";
        var result = await RunElevatedPowerShellScriptAsync(script, args);
        if (result.Success)
        {
            // Sync Session-1 HKCU Run key & UWP state after snapshot has already been saved
            SetOemUwpStartupBlocked(true);
            if (registerAutoStart)
                SetAutoStart(true);
        }
        return result;
    }

    public static async Task<(bool Success, string Message)> RunElevatedRestoreOriginalAsync()
    {
        string script = ConsolePaths.ResolveToolScript("Restore-OriginalConsole.ps1");
        if (string.IsNullOrEmpty(script))
            return (false, "未找到原厂还原脚本 Restore-OriginalConsole.ps1。");

        SetAutoStart(false);
        return await RunElevatedPowerShellScriptAsync(script, "");
    }

    private static async Task<(bool Success, string Message)> RunElevatedPowerShellScriptAsync(string scriptPath, string extraArgs)
    {
        try
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TakeoverLogPath)!);
                if (File.Exists(TakeoverLogPath)) File.Delete(TakeoverLogPath);
            }
            catch { }

            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" {extraArgs}".Trim())
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, "无法启动管理员提权进程。");

            await proc.WaitForExitAsync();
            if (proc.ExitCode == 0)
                return (true, "切换成功");

            string detail = ReadLastTakeoverError();
            return (false, string.IsNullOrEmpty(detail)
                ? $"脚本执行未成功（退出码 {proc.ExitCode}）。"
                : $"{detail}（退出码 {proc.ExitCode}）");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权。");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string ReadLastTakeoverError()
    {
        try
        {
            if (!File.Exists(TakeoverLogPath)) return "";
            var lines = File.ReadAllLines(TakeoverLogPath);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                int idx = line.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                    return line[(idx + 6)..].Trim();
            }
        }
        catch { }
        return "";
    }
}

/// <summary>
/// Sends genuine Windows 10/11 bottom-right native Toast notifications (Action Center)
/// for Unpackaged desktop apps using an explicit HKCU AppUserModelID registration + unified app.png logo.
/// </summary>
public static class WindowsToastNotifier
{
    public const string AppUserModelId = "Mechrevo.Console.Flagship";
    private static bool _registered;
    private static readonly object RegLock = new();

    public static void EnsureRegistered()
    {
        lock (RegLock)
        {
            if (_registered) return;
            try
            {
                string? iconPath = ResolveAppPngPath();
                using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
                key.SetValue("DisplayName", "机械革命控制台");
                key.SetValue("IconBackgroundColor", "FF13161C");
                if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                    key.SetValue("IconUri", iconPath);
                _registered = true;
            }
            catch { }
        }
    }

    public static bool ShowNotification(string title, string body, string? tag = null)
    {
        try
        {
            EnsureRegistered();
            string? iconPath = ResolveAppPngPath();
            string escTitle = System.Security.SecurityElement.Escape(title) ?? title;
            string escBody = System.Security.SecurityElement.Escape(body) ?? body;
            string logoXml = !string.IsNullOrEmpty(iconPath) && File.Exists(iconPath)
                ? $"<image placement=\"appLogoOverride\" src=\"file:///{System.Security.SecurityElement.Escape(iconPath.Replace('\\', '/'))}\" />"
                : "";

            string xmlStr = $"""
                <toast duration="short">
                  <visual>
                    <binding template="ToastGeneric">
                      {logoXml}
                      <text>{escTitle}</text>
                      <text>{escBody}</text>
                    </binding>
                  </visual>
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlStr);
            var toast = new ToastNotification(xmlDoc);
            if (!string.IsNullOrEmpty(tag))
            {
                toast.Tag = tag.Length > 16 ? tag[..16] : tag;
                toast.Group = "app-binding";
            }

            ToastNotificationManager.CreateToastNotifier(AppUserModelId).Show(toast);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? ResolveAppPngPath() => ConsolePaths.ResolveAssetFile("app.png");
}

/// <summary>
/// Pure, deterministic process-lifecycle App Profile Binding state machine.
/// Enforces: highest performance tier wins, manual override respected during active session,
/// battery auto-save guardrail linkage, and baseline restore when all bound processes exit.
/// </summary>
public sealed record AppBindingAction
{
    public bool ShouldApply { get; init; }
    public OperatingMode TargetMode { get; init; }
    public bool TargetFanBoost { get; init; }
    public bool IsRestore { get; init; }
    public bool BatteryGuardTriggered { get; init; }
    public string TriggerAppName { get; init; } = "";
    public string NotificationTitle { get; init; } = "";
    public string NotificationBody { get; init; } = "";
}

public sealed class AppBindingEvaluator
{
    private bool _hasActiveBinding;
    private string _activeRuleSignature = "";
    private string _lastActiveAppName = "";
    private OperatingMode _baselineMode = OperatingMode.Balanced;
    private bool _baselineFanBoost;
    private bool _manualOverrideActive;

    public string? ActiveRuleId { get; private set; }
    public string? ActiveAppName => _hasActiveBinding ? _lastActiveAppName : null;
    public bool IsManualOverrideActive => _hasActiveBinding && _manualOverrideActive;

    public static string NormalizeProcessKey(string processOrPath)
    {
        if (string.IsNullOrWhiteSpace(processOrPath)) return "";
        string file = Path.GetFileName(processOrPath.Trim());
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            file = file[..^4];
        return file.Trim().ToLowerInvariant();
    }

    public static int GetModePriority(OperatingMode mode) => mode switch
    {
        OperatingMode.Turbo => 4,
        OperatingMode.Custom => 3,
        OperatingMode.Balanced => 2,
        OperatingMode.Office => 1,
        _ => 2
    };

    /// <summary>
    /// Call when user manually switches operating mode or fan boost so the evaluator
    /// respects manual choice until a new bound process enters or all bound apps exit.
    /// </summary>
    public void NotifyManualOverride()
    {
        if (_hasActiveBinding)
            _manualOverrideActive = true;
    }

    public void Reset()
    {
        _hasActiveBinding = false;
        _activeRuleSignature = "";
        _lastActiveAppName = "";
        _manualOverrideActive = false;
        ActiveRuleId = null;
    }

    public AppBindingAction Evaluate(
        AppBindingConfig config,
        IReadOnlyCollection<string> runningProcessNamesNormalized,
        OperatingMode currentMode,
        bool currentFanBoost,
        bool onBattery,
        bool batteryAutoSaveEnabled)
    {
        if (!config.GlobalEnabled || config.Rules.Count == 0)
        {
            if (_hasActiveBinding)
            {
                var restoreMode = _baselineMode;
                var restoreBoost = _baselineFanBoost;
                string prevApp = _lastActiveAppName;
                Reset();
                return new AppBindingAction
                {
                    ShouldApply = true,
                    TargetMode = restoreMode,
                    TargetFanBoost = restoreBoost,
                    IsRestore = true,
                    TriggerAppName = prevApp,
                    NotificationTitle = $"已恢复{ModeLabel(restoreMode)}",
                    NotificationBody = "应用自动切换已暂停，已还原先前性能模式"
                };
            }
            return new AppBindingAction { ShouldApply = false };
        }

        // Find all enabled matching rules
        var matched = new List<(AppProfileBindingRule Rule, int Order)>();
        for (int i = 0; i < config.Rules.Count; i++)
        {
            var r = config.Rules[i];
            if (!r.Enabled) continue;
            string key = NormalizeProcessKey(r.ProcessName);
            if (!string.IsNullOrEmpty(key) && runningProcessNamesNormalized.Contains(key))
                matched.Add((r, i));
        }

        if (matched.Count == 0)
        {
            if (!_hasActiveBinding)
                return new AppBindingAction { ShouldApply = false };

            // All bound apps have exited -> ALWAYS restore pre-game baseline (ADR-0007),
            // even if user manually switched modes during the session. Reset clears binding state
            // so the next launch of the game will automatically trigger the bound mode again.
            var restoreMode = _baselineMode;
            var restoreBoost = _baselineFanBoost;
            string exitedApp = _lastActiveAppName;
            Reset();

            if (currentMode == restoreMode && currentFanBoost == restoreBoost)
                return new AppBindingAction { ShouldApply = false };

            return new AppBindingAction
            {
                ShouldApply = true,
                TargetMode = restoreMode,
                TargetFanBoost = restoreBoost,
                IsRestore = true,
                TriggerAppName = exitedApp,
                NotificationTitle = $"已自动恢复{ModeLabel(restoreMode)}",
                NotificationBody = $"检测到 {exitedApp} 已退出，性能模式已还原"
            };
        }

        // Highest performance tier wins (Turbo > Custom > Balanced > Office); tie-break by list order
        var winner = matched
            .OrderByDescending(x => GetModePriority(x.Rule.TargetMode))
            .ThenByDescending(x => x.Rule.EnableFanBoost ? 1 : 0)
            .ThenBy(x => x.Order)
            .First().Rule;

        string sig = $"{winner.Id}:{winner.TargetMode}:{winner.EnableFanBoost}";

        if (!_hasActiveBinding)
        {
            // Entering bound state for the first time -> snapshot baseline!
            _baselineMode = currentMode;
            _baselineFanBoost = currentFanBoost;
            _hasActiveBinding = true;
            _manualOverrideActive = false;
        }
        else if (sig == _activeRuleSignature)
        {
            // Same winning rule still active -> do nothing (also respects _manualOverrideActive!)
            return new AppBindingAction { ShouldApply = false };
        }
        else
        {
            // Winning rule changed (either new higher-priority app launched, or high-priority app exited to lower rule)
            _manualOverrideActive = false;
        }

        _activeRuleSignature = sig;
        ActiveRuleId = winner.Id;
        _lastActiveAppName = string.IsNullOrWhiteSpace(winner.AppName) ? winner.ProcessName : winner.AppName;

        // Battery Auto-Save Guardrail linkage (Q12)
        if (onBattery && batteryAutoSaveEnabled && (winner.TargetMode == OperatingMode.Turbo || winner.TargetMode == OperatingMode.Custom))
        {
            return new AppBindingAction
            {
                ShouldApply = currentMode != OperatingMode.Balanced || currentFanBoost,
                TargetMode = OperatingMode.Balanced,
                TargetFanBoost = false,
                BatteryGuardTriggered = true,
                TriggerAppName = _lastActiveAppName,
                NotificationTitle = "电池保护 · 已保持智能均衡",
                NotificationBody = $"检测到 {_lastActiveAppName} 启动，当前使用电池供电，已受保护暂不切入{ModeLabel(winner.TargetMode)}"
            };
        }

        string boostNote = winner.EnableFanBoost ? "并开启一键强冷" : "";
        return new AppBindingAction
        {
            ShouldApply = true,
            TargetMode = winner.TargetMode,
            TargetFanBoost = winner.EnableFanBoost,
            TriggerAppName = _lastActiveAppName,
            NotificationTitle = $"已切换至{ModeLabel(winner.TargetMode)}",
            NotificationBody = $"检测到 {_lastActiveAppName} 启动，已自动应用专属性能策略{boostNote}"
        };
    }

    private static string ModeLabel(OperatingMode mode) => mode switch
    {
        OperatingMode.Office => "办公静音",
        OperatingMode.Turbo => "狂暴性能",
        OperatingMode.Custom => "自定义模式",
        _ => "智能均衡"
    };
}

/// <summary>
/// Resolves Windows .lnk desktop shortcuts to target .exe paths and enumerates live user apps.
/// </summary>
public static class ShellShortcutHelper
{
    public sealed record DiscoveredApp(string AppName, string ProcessName, string ExecutablePath);

    public static DiscoveredApp? ResolveExecutableOrShortcut(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        string targetPath = filePath;

        if (filePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string? resolved = TryResolveLnkTarget(filePath);
            if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
                return null;
            targetPath = resolved;
        }

        if (!targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        string processName = Path.GetFileName(targetPath);
        string appName = Path.GetFileNameWithoutExtension(targetPath);
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(targetPath);
            if (!string.IsNullOrWhiteSpace(fvi.FileDescription) && fvi.FileDescription.Length <= 42)
                appName = fvi.FileDescription.Trim();
            else if (!string.IsNullOrWhiteSpace(fvi.ProductName) && fvi.ProductName.Length <= 42)
                appName = fvi.ProductName.Trim();
        }
        catch { }

        // If user dragged a nicely named desktop shortcut, prefer the shortcut stem if exe description is generic
        if (filePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string lnkName = Path.GetFileNameWithoutExtension(filePath);
            if (!string.IsNullOrWhiteSpace(lnkName) && lnkName.Length <= 42)
                appName = lnkName.Trim();
        }

        return new DiscoveredApp(appName, processName, targetPath);
    }

    private static string? TryResolveLnkTarget(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            try
            {
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                string? target = shortcut.TargetPath as string;
                return string.IsNullOrWhiteSpace(target) ? null : target;
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch { return null; }
    }

    public static List<DiscoveredApp> GetRunningUserApps()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<DiscoveredApp>();
        string[] ignored = { "explorer", "applicationframehost", "shellexperiencehost", "searchhost", "textinputhost", "mechrevo.console", "mechrevo.trayosd", "systemsettings", "lockapp", "startmenuexperiencehost" };

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.MainWindowHandle == IntPtr.Zero) continue;
                string pName = proc.ProcessName;
                if (ignored.Contains(pName, StringComparer.OrdinalIgnoreCase)) continue;
                string exeName = pName + ".exe";
                if (!seen.Add(exeName)) continue;

                string exePath = "";
                try { exePath = proc.MainModule?.FileName ?? ""; } catch { }

                string friendly = !string.IsNullOrWhiteSpace(proc.MainWindowTitle)
                    ? proc.MainWindowTitle.Trim()
                    : pName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    var resolved = ResolveExecutableOrShortcut(exePath);
                    if (resolved is not null) friendly = resolved.AppName;
                }
                if (friendly.Length > 36) friendly = friendly[..36];

                list.Add(new DiscoveredApp(friendly, exeName, exePath));
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return list.OrderBy(a => a.AppName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static HashSet<string> SnapshotNormalizedRunningProcesses()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in Process.GetProcesses())
        {
            try { set.Add(proc.ProcessName.ToLowerInvariant()); }
            catch { }
            finally { proc.Dispose(); }
        }
        return set;
    }
}

/// <summary>
/// Monitors Win32 user input idle time via GetLastInputInfo for Keyboard Idle Auto-Off.
/// </summary>
public static class KeyboardIdleMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static TimeSpan GetIdleDuration()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        uint elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }
}

/// <summary>
/// Pure Win32 powrprof.dll suspend/resume watcher (works in WinUI 3 with zero WinForms/SystemEvents dependency).
/// </summary>
public sealed class SystemPowerSuspendWatcher : IDisposable
{
    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_APMSUSPEND = 0x0004;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;

    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public DeviceNotifyCallbackRoutine Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    private IntPtr _handle;
    private readonly DeviceNotifyCallbackRoutine _callbackDelegate;

    public event Action<bool>? SuspendStateChanged; // true = suspending, false = resumed

    public SystemPowerSuspendWatcher()
    {
        _callbackDelegate = OnPowerNotify;
        try
        {
            var param = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = _callbackDelegate, Context = IntPtr.Zero };
            PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref param, out _handle);
        }
        catch { _handle = IntPtr.Zero; }
    }

    private uint OnPowerNotify(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PBT_APMSUSPEND) SuspendStateChanged?.Invoke(true);
        else if (type == PBT_APMRESUMESUSPEND || type == PBT_APMRESUMEAUTOMATIC) SuspendStateChanged?.Invoke(false);
        return 0;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            try { PowerUnregisterSuspendResumeNotification(_handle); } catch { }
            _handle = IntPtr.Zero;
        }
    }
}

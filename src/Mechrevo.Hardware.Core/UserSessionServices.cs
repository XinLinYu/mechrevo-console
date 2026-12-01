using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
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

    /// <summary>
    /// Gracefully stops MechrevoConsoleService (exit code 0 so SCM failure recovery will NOT auto-restart it).
    /// Uses both controlled IPC shutdown (zero UAC) and ServiceController.Stop (zero UAC with service ACL).
    /// </summary>
    public static bool StopHardwareServiceGracefully(int waitMs = 3000)
    {
        bool ipcSent = false;
        try
        {
            var ipc = new ConsoleIpcClient();
            var resp = ipc.SendAsync(IpcConstants.CmdShutdownService, null, 700).GetAwaiter().GetResult();
            ipcSent = resp is { Success: true };
        }
        catch { }

        try
        {
            using var sc = new ServiceController(HardwareServiceName);
            var st = sc.Status;
            if (st == ServiceControllerStatus.Stopped)
                return true;

            if (!ipcSent && (st == ServiceControllerStatus.Running || st == ServiceControllerStatus.StartPending))
            {
                try { sc.Stop(); } catch { }
            }

            int deadline = Environment.TickCount + Math.Max(400, waitMs);
            while (Environment.TickCount < deadline)
            {
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped)
                    return true;
                Thread.Sleep(100);
            }

            // If IPC stop hasn't finalized SCM state yet, issue ServiceController.Stop as backup
            if (ipcSent && sc.Status == ServiceControllerStatus.Running)
            {
                try
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMilliseconds(1000));
                }
                catch { }
            }

            sc.Refresh();
            return sc.Status == ServiceControllerStatus.Stopped;
        }
        catch
        {
            // Service not installed or SCM inaccessible; still wait briefly for any standalone Mechrevo.Service process
            if (ipcSent)
            {
                for (int i = 0; i < 15; i++)
                {
                    var svcProcs = Process.GetProcessesByName("Mechrevo.Service");
                    bool any = svcProcs.Length > 0;
                    foreach (var p in svcProcs) p.Dispose();
                    if (!any) return true;
                    Thread.Sleep(100);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Unified Complete Exit (彻底退出, ADR-0010): cleanly stops MechrevoConsoleService (no SCM auto-restart),
    /// then terminates all Mechrevo.TrayOsd and Mechrevo.Console processes so zero residual processes remain.
    /// </summary>
    public static void TerminateAllAppProcesses(bool excludeCurrentProcess = true)
    {
        int currentPid = excludeCurrentProcess ? Environment.ProcessId : -1;

        // 1. Cleanly stop Session-0 MechrevoConsoleService first
        try { StopHardwareServiceGracefully(waitMs: 3000); } catch { }

        // 2. Kill all Mechrevo.TrayOsd & Mechrevo.Console instances (other than current caller)
        foreach (string procName in new[] { "Mechrevo.TrayOsd", "Mechrevo.Console" })
        {
            KillProcessesByNameAndWait(procName, currentPid, waitMs: 1200);
        }
    }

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

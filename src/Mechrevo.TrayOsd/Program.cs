using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Microsoft.Win32;

namespace Mechrevo.TrayOsd;

internal static class Program
{
    private const string SandboxWirelessMutexName = "Local\\Mechrevo.TrayOsd.SandboxWireless.v1";

    [STAThread]
    private static void Main(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith("--export-taskbar-preview=", StringComparison.OrdinalIgnoreCase))
            {
                string outDir = arg["--export-taskbar-preview=".Length..].Trim().Trim('"');
                ExportTaskbarPreviewSheets(outDir);
                return;
            }
        }

        bool sandboxWireless = ResolveSandboxWirelessMode(args, out string sandboxDataDir);
        if (sandboxWireless && !string.IsNullOrWhiteSpace(sandboxDataDir))
            Environment.SetEnvironmentVariable(ConsolePaths.DataDirEnvVar, sandboxDataDir);

        string mutexName = sandboxWireless ? SandboxWirelessMutexName : "Global\\Mechrevo.TrayOsd.SingleInstance";
        using var singleInstance = new Mutex(true, mutexName, out bool created);
        if (!created) return;

        if (sandboxWireless)
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayOsdApplicationContext(sandboxWirelessOnly: true));
            return;
        }

        // Hardware Compatibility Gate (ADR-0007 / ADR-0009): never run background tray daemon or taskbar widget on unadapted PCs
        // Honors persisted SMBIOS-bound experimental compatibility consent from console-state.json.
        string acceptedExpFp = ReadPersistedExperimentalFingerprint();
        bool oemEnv = OemEnvironmentDiscovery.DetectOemEnvironmentInstalled();
        var smbios = HardwareCompatibilityEvaluator.ProbeCurrentSmbiosIdentity();
        var compat = HardwareCompatibilityEvaluator.Evaluate(
            smbios,
            ecChannelReady: false,
            ecProjectId: null,
            oemEnvironmentDetected: oemEnv,
            acceptedExperimentalFingerprint: acceptedExpFp);
        if (!compat.IsCompatible)
        {
            try
            {
                var ec = new NativeAcpiEcTransport();
                int? pid = ec.IsAvailable && ec.TryReadByte(EcRegisterMap.ProjectId, out byte b) ? b : null;
                compat = HardwareCompatibilityEvaluator.Evaluate(
                    smbios,
                    ec.IsAvailable,
                    pid,
                    oemEnvironmentDetected: oemEnv,
                    acceptedExperimentalFingerprint: acceptedExpFp);
            }
            catch { }
            if (!compat.IsCompatible) return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayOsdApplicationContext(sandboxWirelessOnly: false));
    }

    private static bool ResolveSandboxWirelessMode(string[] args, out string dataDir)
    {
        dataDir = "";
        bool enabled = false;

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--sandbox-wireless", StringComparison.OrdinalIgnoreCase))
                enabled = true;
            if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
                dataDir = arg["--data-dir=".Length..].Trim().Trim('"');
        }

        if (!enabled)
        {
            string markerPath = Path.Combine(AppContext.BaseDirectory, "sandbox.mode");
            if (File.Exists(markerPath))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(markerPath).Trim(), "wireless-live", StringComparison.OrdinalIgnoreCase))
                        enabled = true;
                }
                catch { }
            }
        }

        if (!enabled) return false;

        if (string.IsNullOrWhiteSpace(dataDir))
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(baseDir);
            string root = string.Equals(leaf, "TrayOsd", StringComparison.OrdinalIgnoreCase)
                ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
                : baseDir;
            dataDir = Path.Combine(root, "sandbox-data");
        }
        return true;
    }

    private static string ReadPersistedExperimentalFingerprint() =>
        ConsoleStateStore.TryReadAuthoritativeExperimentalFingerprint(ConsolePaths.StateFilePath);

    private static void ExportTaskbarPreviewSheets(string outDir)
    {
        Directory.CreateDirectory(outDir);
        using (var dark = TaskbarBluetoothRenderer.RenderStylePreviewSheet(isLight: false, dpiScale: 1.5f))
            dark.Save(Path.Combine(outDir, "verify_taskbar_styles_dark.png"), System.Drawing.Imaging.ImageFormat.Png);
        using (var light = TaskbarBluetoothRenderer.RenderStylePreviewSheet(isLight: true, dpiScale: 1.5f))
            light.Save(Path.Combine(outDir, "verify_taskbar_styles_light.png"), System.Drawing.Imaging.ImageFormat.Png);

        var sampleDevices = new List<BluetoothDeviceSnapshot>
        {
            new() { Id = "1", Name = "PRO X SUPERLIGHT 2", Category = BluetoothDeviceCategory.Mouse, CategoryLabel = "无线鼠标", Transport = BluetoothTransportKind.UsbWireless24G, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 82, IsCharging = false },
            new() { Id = "2", Name = "WH-1000XM5", Category = BluetoothDeviceCategory.Headphones, CategoryLabel = "头戴式耳机", Transport = BluetoothTransportKind.Classic, IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 68, IsCharging = true },
            new() { Id = "3", Name = "5.8G 电竞键盘接收器", Category = BluetoothDeviceCategory.Keyboard, CategoryLabel = "无线键盘", Transport = BluetoothTransportKind.UsbWireless58G, IsConnected = false, ConnectionState = WirelessConnectionState.ReceiverPresent, BatteryPercent = null, IsCharging = false },
            new()
            {
                Id = "4", Name = "AirPods Pro 2", Category = BluetoothDeviceCategory.Earbuds, CategoryLabel = "真无线耳机",
                Transport = BluetoothTransportKind.DualMode,
                IsConnected = true, ConnectionState = WirelessConnectionState.Connected, BatteryPercent = 86, IsCharging = false,
                BatteryCells = new List<BluetoothBatteryCell>
                {
                    new("左耳", 90, false),
                    new("右耳", 86, false),
                    new("充电盒", 65, false)
                }
            }
        };

        ExportFlyoutPreview(outDir, "verify_taskbar_flyout_dark.png", sampleDevices, isLight: false);
        ExportFlyoutPreview(outDir, "verify_taskbar_flyout_light.png", sampleDevices, isLight: true);
    }

    private static void ExportFlyoutPreview(string outDir, string fileName, IReadOnlyList<BluetoothDeviceSnapshot> devices, bool isLight)
    {
        using var flyout = new TaskbarBluetoothFlyoutForm();
        var mon = new ScreenRect(0, 0, 1920, 1080);
        var tb = new ScreenRect(0, 1032, 1920, 1080);
        var clickedIcon = ScreenRect.FromBounds(1450, 1038, 70, 36);
        flyout.ShowCenteredAboveIcon(0, clickedIcon, tb, mon, devices, new TaskbarBluetoothSettings(), isLight, 1.25f);
        using var bmp = new Bitmap(flyout.Width, flyout.Height);
        flyout.DrawToBitmap(bmp, new Rectangle(0, 0, flyout.Width, flyout.Height));
        bmp.Save(Path.Combine(outDir, fileName), System.Drawing.Imaging.ImageFormat.Png);
        flyout.Hide();
    }
}

internal sealed class TrayOsdApplicationContext : ApplicationContext
{
    private const string SandboxWirelessExitEventName = "Local\\Mechrevo.TrayOsd.SandboxWireless.Exit.v1";
    private const string SandboxWirelessNavigateMsgName = "Mechrevo.Console.NavigatePage.SandboxWireless";

    private readonly bool _sandboxWirelessOnly;
    private readonly NotifyIcon _trayIcon;
    private readonly ConsoleIpcClient _ipc = new();
    private readonly BezierOsdOverlayForm _osdForm;
    private readonly TaskbarBluetoothController _taskbarBtController;
    private readonly CancellationTokenSource _cts = new();
    private readonly ToolStripMenuItem _statusItem;
    private readonly AppBindingEvaluator _bindingEvaluator = new();
    private readonly string _configPath = ConsolePaths.StateFilePath;
    private readonly EventWaitHandle? _sandboxExitEvent;

    private ConsoleFullState _cachedState = new();
    private bool _kbIdleAsleep;
    private bool _osdEnabled = true;

    public TrayOsdApplicationContext(bool sandboxWirelessOnly = false)
    {
        _sandboxWirelessOnly = sandboxWirelessOnly;
        if (!sandboxWirelessOnly)
            WindowsToastNotifier.EnsureRegistered();
        _osdForm = new BezierOsdOverlayForm();
        _ = _osdForm.Handle;
        _taskbarBtController = new TaskbarBluetoothController(_ipc, InvokeUi, LaunchMainConsole, sandboxWirelessOnly);

        var initPal = TaskbarBluetoothRenderer.GetPalette(TaskbarProbeHelper.IsWindowsTaskbarLightTheme());
        var menu = new ContextMenuStrip
        {
            BackColor = initPal.FlyoutChrome,
            ForeColor = initPal.TextPrimary,
            ShowImageMargin = false,
            Renderer = new FlatMenuRenderer(initPal)
        };
        menu.Opening += (_, _) =>
        {
            var pal = TaskbarBluetoothRenderer.GetPalette(TaskbarProbeHelper.IsWindowsTaskbarLightTheme());
            menu.BackColor = pal.FlyoutChrome;
            menu.ForeColor = pal.TextPrimary;
            menu.Renderer = new FlatMenuRenderer(pal);
        };

        if (sandboxWirelessOnly)
        {
            _statusItem = new ToolStripMenuItem("无线外设实机测试 · 任务栏守护中") { Enabled = false };
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开无线外设测试页", null, (_, _) => LaunchMainConsole("bluetooth"));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出无线外设测试", null, (_, _) => ExecuteCompleteExitFromTray());

            _trayIcon = new NotifyIcon
            {
                Icon = LoadUnifiedMechrevoIcon(),
                Text = "机械革命控制台 · 无线外设实机测试",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => LaunchMainConsole("bluetooth");

            _sandboxExitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, SandboxWirelessExitEventName);
            _ = Task.Run(() => WaitForSandboxExitSignal(_sandboxExitEvent, _cts.Token));
            return;
        }

        _statusItem = new ToolStripMenuItem("机械革命控制台 · 后台守护中") { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("打开机械革命控制台", null, (_, _) => LaunchMainConsole(null));
        menu.Items.Add("查看无线外设电量", null, (_, _) => LaunchMainConsole("bluetooth"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("办公静音", null, async (_, _) => await SendModeAsync(OperatingMode.Office));
        menu.Items.Add("智能均衡", null, async (_, _) => await SendModeAsync(OperatingMode.Balanced));
        menu.Items.Add("狂暴性能", null, async (_, _) => await SendModeAsync(OperatingMode.Turbo));
        menu.Items.Add("自定义模式", null, async (_, _) => await SendModeAsync(OperatingMode.Custom));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("切换一键强冷", null, async (_, _) => await ToggleFanBoostAsync());
        menu.Items.Add("立即熄屏", null, (_, _) => TriggerDisplayOffSession1());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("彻底退出应用", null, (_, _) => ExecuteCompleteExitFromTray());

        _trayIcon = new NotifyIcon
        {
            Icon = LoadUnifiedMechrevoIcon(),
            Text = "机械革命控制台",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => LaunchMainConsole(null);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _ = Task.Run(() => ListenOsdEventsAsync(_cts.Token));
        _ = Task.Run(() => GuardianLoopAsync(_cts.Token));
    }

    private void WaitForSandboxExitSignal(EventWaitHandle exitEvent, CancellationToken ct)
    {
        try
        {
            int idx = WaitHandle.WaitAny(new[] { exitEvent, ct.WaitHandle });
            if (idx == 0)
                InvokeUi(ExitThread);
        }
        catch { }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (!_cachedState.Preferences.SleepAutoOffBacklightEnabled) return;
        if (e.Mode == PowerModes.Suspend)
            _ = _ipc.SendAsync(IpcConstants.CmdSetKeyboardTempSleep, true, 500);
        else if (e.Mode == PowerModes.Resume)
            _ = _ipc.SendAsync(IpcConstants.CmdSetKeyboardTempSleep, false, 500);
    }

    private async Task GuardianLoopAsync(CancellationToken ct)
    {
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 1. Refresh full state from elevated Service (or config file fallback)
                var stResp = await _ipc.SendAsync(IpcConstants.CmdGetFullState, null, 700, ct);
                ConsoleFullState? st = null;
                if (stResp is { Success: true, PayloadJson: not null })
                    st = JsonSerializer.Deserialize<ConsoleFullState>(stResp.PayloadJson);
                if (st is null)
                {
                    st = ConsoleStateStore.TryReadSnapshot(_configPath);
                    if (st is not null &&
                        st.Capabilities.IsCompatibilityEvaluated &&
                        st.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked)
                    {
                        string authFp = ConsoleStateStore.TryReadAuthoritativeExperimentalFingerprint(_configPath);
                        if (string.IsNullOrWhiteSpace(authFp))
                        {
                            InvokeUi(ExitThread);
                            break;
                        }
                    }
                }

                if (st is not null)
                {
                    if (st.Capabilities.IsCompatibilityEvaluated && !st.Capabilities.IsHardwareCompatible)
                    {
                        InvokeUi(ExitThread);
                        break;
                    }

                    _cachedState = st;
                    _osdEnabled = st.General.OsdEnabled;
                    _taskbarBtController.SyncFullState(st);

                    // Update tray tooltip & status text every ~4s
                    if (tick % 2 == 0)
                    {
                        var t = st.Telemetry;
                        string tip = $"机械革命控制台 | CPU {t.CpuTempC:0}°C · GPU {t.GpuTempC:0}°C";
                        string rpmStr = t.CpuFanRpm >= 0 ? $" · {t.CpuFanRpm} RPM" : "";
                        InvokeUi(() =>
                        {
                            _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
                            _statusItem.Text = $"CPU {t.CpuTempC:0}°C · GPU {t.GpuTempC:0}°C{rpmStr}";
                        });
                    }

                    // 2. Process-Lifecycle App Profile Binding Watcher + Windows Native Toast!
                    if (st.AppBinding.Rules.Count > 0)
                    {
                        var running = ShellShortcutHelper.SnapshotNormalizedRunningProcesses();
                        var action = _bindingEvaluator.Evaluate(
                            st.AppBinding,
                            running,
                            st.Performance.Mode,
                            st.Performance.FanBoostEnabled,
                            !st.Telemetry.AcOnline,
                            st.Preferences.BatteryAutoSaveEnabled);

                        if (action.ShouldApply)
                        {
                            await _ipc.SendAsync(IpcConstants.CmdSetOperatingMode, action.TargetMode, 1200, ct);
                            if (st.Performance.FanBoostEnabled != action.TargetFanBoost)
                                await _ipc.SendAsync(IpcConstants.CmdSetFanBoost, action.TargetFanBoost, 1200, ct);
                        }
                        if (st.AppBinding.NotifyOnSwitch && !string.IsNullOrEmpty(action.NotificationTitle))
                        {
                            WindowsToastNotifier.ShowNotification(action.NotificationTitle, action.NotificationBody, "app-bind");
                        }
                    }

                    // 3. Keyboard Idle Auto-Off (Session-1 GetLastInputInfo)
                    int sleepMins = st.General.KeyboardSleepMinutes;
                    if (sleepMins > 0 && st.Lighting.PowerOn)
                    {
                        var idle = KeyboardIdleMonitor.GetIdleDuration();
                        if (!_kbIdleAsleep && idle.TotalMinutes >= sleepMins)
                        {
                            _kbIdleAsleep = true;
                            await _ipc.SendAsync(IpcConstants.CmdSetKeyboardTempSleep, true, 600, ct);
                        }
                        else if (_kbIdleAsleep && idle.TotalSeconds < 2.5)
                        {
                            _kbIdleAsleep = false;
                            await _ipc.SendAsync(IpcConstants.CmdSetKeyboardTempSleep, false, 600, ct);
                        }
                    }
                    else if (_kbIdleAsleep)
                    {
                        _kbIdleAsleep = false;
                        await _ipc.SendAsync(IpcConstants.CmdSetKeyboardTempSleep, false, 600, ct);
                    }
                }
            }
            catch { }

            tick++;
            try { await Task.Delay(2000, ct); } catch { break; }
        }
    }

    private async Task SendModeAsync(OperatingMode mode)
    {
        _bindingEvaluator.NotifyManualOverride();
        var resp = await _ipc.SendAsync(IpcConstants.CmdSetOperatingMode, mode);
        string title = mode switch
        {
            OperatingMode.Office => "办公静音",
            OperatingMode.Turbo => "狂暴性能",
            OperatingMode.Custom => "自定义模式",
            _ => "智能均衡"
        };
        string hex = mode switch
        {
            OperatingMode.Office => "#38BDF8",
            OperatingMode.Turbo => "#14B8A6",
            OperatingMode.Custom => "#14B8A6",
            _ => "#14B8A6"
        };
        if (_osdEnabled)
        {
            ShowOsdOnUi(new HardwareOsdEvent
            {
                Title = resp is { Success: false } ? "模式切换受保护" : $"已切换至{title}",
                Subtitle = resp is { Success: false } ? (resp.Error ?? "当前状态不允许切换") : "运行模式已生效",
                AccentHex = resp is { Success: false } ? "#F43F5E" : hex
            });
        }
    }

    private async Task ToggleFanBoostAsync()
    {
        _bindingEvaluator.NotifyManualOverride();
        var stResp = await _ipc.SendAsync(IpcConstants.CmdGetFullState);
        bool next = !_cachedState.Performance.FanBoostEnabled;
        if (stResp is { Success: true, PayloadJson: not null })
        {
            var st = JsonSerializer.Deserialize<ConsoleFullState>(stResp.PayloadJson);
            if (st is not null) next = !st.Performance.FanBoostEnabled;
        }
        var resp = await _ipc.SendAsync(IpcConstants.CmdSetFanBoost, next);
        if (_osdEnabled)
        {
            ShowOsdOnUi(new HardwareOsdEvent
            {
                Title = resp is { Success: false } ? "强冷切换失败" : (next ? "一键强冷已开启" : "一键强冷已关闭"),
                Subtitle = resp is { Success: false } ? (resp.Error ?? "EC 通道未就绪") : (next ? "双风扇全速散热降温" : "已恢复智能温控调速"),
                AccentHex = resp is { Success: false } ? "#F43F5E" : "#14B8A6"
            });
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static void TriggerDisplayOffSession1()
    {
        SendMessageW(new IntPtr(0xFFFF), 0x0112, new IntPtr(0xF170), new IntPtr(2));
    }

    private async Task ListenOsdEventsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", IpcConstants.OsdEventPipeName, PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2500, ct);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    var evt = JsonSerializer.Deserialize<HardwareOsdEvent>(line);
                    if (evt is not null && _osdEnabled) ShowOsdOnUi(evt);
                }
            }
            catch
            {
                try { await Task.Delay(2500, ct); } catch { break; }
            }
        }
    }

    private void InvokeUi(Action action)
    {
        try
        {
            if (_osdForm.IsHandleCreated) _osdForm.BeginInvoke(action);
            else action();
        }
        catch { }
    }

    private void ShowOsdOnUi(HardwareOsdEvent evt)
    {
        InvokeUi(() => _osdForm.ShowEvent(evt));
    }

    private string ResolveSandboxSiblingConsoleExePath()
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "..", "Console", "Mechrevo.Console.exe"),
            Path.Combine(AppContext.BaseDirectory, "Mechrevo.Console.exe")
        };
        foreach (string c in candidates)
        {
            string full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }
        return "";
    }

    private void LaunchMainConsole(string? page)
    {
        try
        {
            string expectedExe = _sandboxWirelessOnly ? ResolveSandboxSiblingConsoleExePath() : "";
            string msgName = _sandboxWirelessOnly ? SandboxWirelessNavigateMsgName : "Mechrevo.Console.NavigatePage";

            // If Mechrevo.Console is already running, restore & navigate it in-place instead of spawning a duplicate window
            var existing = Process.GetProcessesByName("Mechrevo.Console");
            try
            {
                foreach (var p in existing)
                {
                    if (_sandboxWirelessOnly && !string.IsNullOrEmpty(expectedExe))
                    {
                        string? otherPath = null;
                        try { otherPath = p.MainModule?.FileName; } catch { }
                        if (!string.Equals(otherPath, expectedExe, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        uint msg = TaskbarProbeHelper.RegisterWindowMessageW(msgName);
                        int code = string.Equals(page, "bluetooth", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                        TaskbarProbeHelper.PostMessageW(p.MainWindowHandle, msg, new IntPtr(code), IntPtr.Zero);
                        return;
                    }
                }
            }
            finally
            {
                foreach (var p in existing) p.Dispose();
            }

            string target = _sandboxWirelessOnly ? expectedExe : OemTakeoverManager.ResolveConsoleExePath();
            if (!string.IsNullOrEmpty(target))
            {
                string pageArg = string.IsNullOrWhiteSpace(page) ? "" : $"--page={page}";
                string args = _sandboxWirelessOnly
                    ? $"--sandbox-wireless {pageArg}".Trim()
                    : pageArg;
                Process.Start(new ProcessStartInfo(target, args)
                {
                    WorkingDirectory = Path.GetDirectoryName(target) ?? "",
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    private static Icon LoadUnifiedMechrevoIcon()
    {
        string? iconPath = ConsolePaths.ResolveAssetFile("app.ico");
        if (!string.IsNullOrEmpty(iconPath))
        {
            try { return new Icon(iconPath); } catch { }
        }
        return SystemIcons.Application;
    }

    private bool _completeExiting;

    private void ExecuteCompleteExitFromTray()
    {
        if (_completeExiting) return;
        _completeExiting = true;

        if (_sandboxWirelessOnly)
        {
            DisposeTrayResourcesForExit();
            string expectedConsole = ResolveSandboxSiblingConsoleExePath();
            _ = Task.Run(() =>
            {
                if (!string.IsNullOrEmpty(expectedConsole))
                {
                    try
                    {
                        var procs = Process.GetProcessesByName("Mechrevo.Console");
                        foreach (var p in procs)
                        {
                            try
                            {
                                string? path = p.MainModule?.FileName;
                                if (string.Equals(path, expectedConsole, StringComparison.OrdinalIgnoreCase))
                                {
                                    p.Kill(entireProcessTree: true);
                                    p.WaitForExit(800);
                                }
                            }
                            catch { }
                            finally { p.Dispose(); }
                        }
                    }
                    catch { }
                }
                Environment.Exit(0);
            });
            return;
        }

        // ADR-0015 hard gate: verify OEM handoff BEFORE hiding tray or terminating processes.
        _ = Task.Run(() =>
        {
            var res = OemTakeoverManager.TerminateAllAppProcessesDetailed(excludeCurrentProcess: true, forceExit: false);
            if (!res.ShouldExitApp)
            {
                _completeExiting = false;
                string errDetail = string.IsNullOrWhiteSpace(res.Message)
                    ? "原厂后台服务未能确认恢复，已阻止静默退出；请打开主界面重试或强制退出。"
                    : res.Message;
                WindowsToastNotifier.ShowNotification("彻底退出已拦截", errDetail, "complete-exit");
                ShowOsdOnUi(new HardwareOsdEvent
                {
                    Title = "彻底退出未能确认原厂交接",
                    Subtitle = errDetail,
                    AccentHex = "#F43F5E"
                });
                return;
            }

            if (res.Readiness is OemHandoffReadiness.ServiceRunningNoListener or OemHandoffReadiness.ListenerDetectedUnverified)
            {
                WindowsToastNotifier.ShowNotification("机械革命控制台已彻底退出", res.Message, "complete-exit");
            }

            InvokeUi(DisposeTrayResourcesForExit);
            Environment.Exit(0);
        });
    }

    private void DisposeTrayResourcesForExit()
    {
        try
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _cts.Cancel();
            _sandboxExitEvent?.Dispose();
            _taskbarBtController.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _osdForm.Dispose();
        }
        catch { }
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _cts.Cancel();
        _sandboxExitEvent?.Dispose();
        _taskbarBtController.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _osdForm.Dispose();
        base.ExitThreadCore();
        Environment.Exit(0);
    }
}

/// <summary>
/// Non-activating, click-through TopMost DPI-aware &amp; theme-adaptive Bezier OSD Toast Window with Lucide vector icons.
/// </summary>
internal sealed class BezierOsdOverlayForm : Form
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly System.Windows.Forms.Timer _animTimer;
    private HardwareOsdEvent _current = new() { Title = "机械革命控制台", Subtitle = "引擎就绪" };
    private Color _accent = Color.FromArgb(20, 184, 166);
    private bool _isLight;
    private float _dpiScale = 1.0f;
    private DateTime _phaseStartUtc = DateTime.UtcNow;
    private int _phase;
    private int _baseY;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000020 | 0x00000080 | 0x00000008;
            return cp;
        }
    }

    public BezierOsdOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Size = new Size(336, 66);
        BackColor = Color.FromArgb(19, 22, 28);
        Opacity = 0;

        _animTimer = new System.Windows.Forms.Timer { Interval = 8 };
        _animTimer.Tick += OnAnimTick;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int pref = DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    public void ShowEvent(HardwareOsdEvent evt)
    {
        _current = evt;
        _isLight = TaskbarProbeHelper.IsWindowsTaskbarLightTheme();
        _dpiScale = Math.Clamp(DeviceDpi / 96f, 1.0f, 3.0f);
        var pal = TaskbarBluetoothRenderer.GetPalette(_isLight);
        _accent = ParseHex(evt.AccentHex, pal.AccentTeal);
        BackColor = pal.FlyoutChrome;

        int w = (int)Math.Round(336 * _dpiScale);
        int h = (int)Math.Round(66 * _dpiScale);
        Size = new Size(w, h);

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = wa.Left + (wa.Width - w) / 2;
        _baseY = wa.Bottom - h - (int)Math.Round(44 * _dpiScale);
        Location = new Point(x, _baseY + (int)Math.Round(18 * _dpiScale));

        _phase = 1;
        _phaseStartUtc = DateTime.UtcNow;
        if (!Visible) Show();
        Invalidate();
        _animTimer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        double elapsed = (DateTime.UtcNow - _phaseStartUtc).TotalMilliseconds;
        double slidePx = 18.0 * _dpiScale;
        if (_phase == 1)
        {
            double t = Math.Clamp(elapsed / 260.0, 0.0, 1.0);
            double inv = 1.0 - t;
            double eased = 1.0 - inv * inv * inv * inv;
            Opacity = 0.97 * eased;
            Top = _baseY + (int)Math.Round((1.0 - eased) * slidePx);
            if (t >= 1.0) { _phase = 2; _phaseStartUtc = DateTime.UtcNow; }
        }
        else if (_phase == 2)
        {
            if (elapsed >= 1850.0) { _phase = 3; _phaseStartUtc = DateTime.UtcNow; }
        }
        else if (_phase == 3)
        {
            double t = Math.Clamp(elapsed / 180.0, 0.0, 1.0);
            double eased = t * t * t;
            Opacity = 0.97 * (1.0 - eased);
            Top = _baseY + (int)Math.Round(eased * (14.0 * _dpiScale));
            if (t >= 1.0)
            {
                _phase = 0;
                _animTimer.Stop();
                Hide();
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        TaskbarBluetoothRenderer.ConfigureGraphics(g);
        var pal = TaskbarBluetoothRenderer.GetPalette(_isLight);
        float sc = _dpiScale;

        g.Clear(pal.FlyoutChrome);

        // 1px architectural frame + left accent stripe
        using (var borderPen = new Pen(pal.FlyoutBorderStrong, 1f))
            g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
        using (var stripeBrush = new SolidBrush(_accent))
            g.FillRectangle(stripeBrush, 0, 0, Math.Max(2f, 2.5f * sc), Height);

        // Framed Lucide Vector Icon Box
        float boxSz = 34f * sc;
        float boxX = 16f * sc;
        float boxY = (Height - boxSz) / 2f;
        var boxRect = new RectangleF(boxX, boxY, boxSz, boxSz);
        using (var washBrush = new SolidBrush(Color.FromArgb(_isLight ? 24 : 32, _accent.R, _accent.G, _accent.B)))
            g.FillRectangle(washBrush, boxRect);
        using (var boxPen = new Pen(Color.FromArgb(_isLight ? 90 : 110, _accent.R, _accent.G, _accent.B), 1f))
            g.DrawRectangle(boxPen, boxRect.X, boxRect.Y, boxRect.Width, boxRect.Height);

        DrawOsdLucideGlyph(g, boxRect, _accent, _current, sc);

        float textX = boxX + boxSz + 12f * sc;
        float textW = Math.Max(40f, Width - textX - 14f * sc);
        using var titleFont = new Font("Segoe UI Variable Text", 13.5f * sc, FontStyle.Bold, GraphicsUnit.Pixel);
        using var subFont = new Font("Segoe UI Variable Text", 11.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var titleBrush = new SolidBrush(pal.TextPrimary);
        using var subBrush = new SolidBrush(pal.TextSub);
        using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        bool hasSub = !string.IsNullOrWhiteSpace(_current.Subtitle);
        if (hasSub)
        {
            g.DrawString(_current.Title, titleFont, titleBrush, new RectangleF(textX, 13f * sc, textW, 20f * sc), sf);
            g.DrawString(_current.Subtitle, subFont, subBrush, new RectangleF(textX, 35f * sc, textW, 18f * sc), sf);
        }
        else
        {
            g.DrawString(_current.Title, titleFont, titleBrush, new RectangleF(textX, (Height - 20f * sc) / 2f, textW, 20f * sc), sf);
        }
    }

    private static void DrawOsdLucideGlyph(Graphics g, RectangleF box, Color col, HardwareOsdEvent evt, float sc)
    {
        float pad = box.Width * 0.24f;
        float x = box.X + pad;
        float y = box.Y + pad;
        float s = box.Width - pad * 2f;
        float u = s / 24f;

        using var pen = new Pen(col, Math.Max(1.4f, 1.85f * sc))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        string title = evt.Title ?? "";
        bool isError = evt.AccentHex.Contains("F43F5E", StringComparison.OrdinalIgnoreCase)
                    || evt.AccentHex.Contains("E11D48", StringComparison.OrdinalIgnoreCase);

        if (isError)
        {
            // Lucide AlertTriangle
            g.DrawPolygon(pen, new[]
            {
                new PointF(x + 12f * u, y + 3f * u),
                new PointF(x + 21.5f * u, y + 19.5f * u),
                new PointF(x + 2.5f * u, y + 19.5f * u)
            });
            g.DrawLine(pen, x + 12f * u, y + 9.5f * u, x + 12f * u, y + 14f * u);
            g.DrawLine(pen, x + 12f * u, y + 17f * u, x + 12f * u, y + 17.2f * u);
            return;
        }

        if (title.Contains("强冷") || title.Contains("风扇"))
        {
            // Lucide Wind
            g.DrawLine(pen, x + 2f * u, y + 8f * u, x + 16f * u, y + 8f * u);
            g.DrawArc(pen, x + 14f * u, y + 4f * u, 4f * u, 4f * u, -90, 180);
            g.DrawLine(pen, x + 2f * u, y + 12f * u, x + 20f * u, y + 12f * u);
            g.DrawLine(pen, x + 2f * u, y + 16f * u, x + 14f * u, y + 16f * u);
            g.DrawArc(pen, x + 12f * u, y + 16f * u, 4f * u, 4f * u, -90, 180);
            return;
        }

        if (title.Contains("模式") || title.Contains("静音") || title.Contains("均衡") || title.Contains("狂暴") || title.Contains("自定义"))
        {
            // Lucide Gauge
            g.DrawArc(pen, x + 2.5f * u, y + 4f * u, 19f * u, 19f * u, 150, 240);
            g.DrawLine(pen, x + 12f * u, y + 14f * u, x + 16.5f * u, y + 9.5f * u);
            return;
        }

        if (title.Contains("锁"))
        {
            // Lucide Lock
            g.DrawRectangle(pen, x + 4f * u, y + 11f * u, 16f * u, 10f * u);
            g.DrawArc(pen, x + 7f * u, y + 3f * u, 10f * u, 14f * u, 180, 180);
            return;
        }

        if (title.Contains("键盘") || title.Contains("背光") || title.Contains("熄灯"))
        {
            // Lucide Keyboard
            g.DrawRectangle(pen, x + 2f * u, y + 5f * u, 20f * u, 14f * u);
            g.DrawLine(pen, x + 7f * u, y + 15f * u, x + 17f * u, y + 15f * u);
            g.DrawLine(pen, x + 6f * u, y + 10f * u, x + 8f * u, y + 10f * u);
            g.DrawLine(pen, x + 11f * u, y + 10f * u, x + 13f * u, y + 10f * u);
            g.DrawLine(pen, x + 16f * u, y + 10f * u, x + 18f * u, y + 10f * u);
            return;
        }

        if (title.Contains("屏") || title.Contains("显") || title.Contains("色"))
        {
            // Lucide Monitor
            g.DrawRectangle(pen, x + 2.5f * u, y + 3.5f * u, 19f * u, 13f * u);
            g.DrawLine(pen, x + 12f * u, y + 16.5f * u, x + 12f * u, y + 20.5f * u);
            g.DrawLine(pen, x + 8f * u, y + 20.5f * u, x + 16f * u, y + 20.5f * u);
            return;
        }

        // Default Lucide Check
        g.DrawLines(pen, new[]
        {
            new PointF(x + 4.5f * u, y + 12.5f * u),
            new PointF(x + 9.5f * u, y + 17.5f * u),
            new PointF(x + 19.5f * u, y + 6.5f * u)
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Color ParseHex(string hex, Color fallback)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            return Color.FromArgb(r, g, b);
        return fallback;
    }
}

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
    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(true, "Global\\Mechrevo.TrayOsd.SingleInstance", out bool created);
        if (!created) return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayOsdApplicationContext());
    }
}

internal sealed class TrayOsdApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly ConsoleIpcClient _ipc = new();
    private readonly BezierOsdOverlayForm _osdForm;
    private readonly CancellationTokenSource _cts = new();
    private readonly ToolStripMenuItem _statusItem;
    private readonly AppBindingEvaluator _bindingEvaluator = new();
    private readonly string _configPath = ConsolePaths.StateFilePath;

    private ConsoleFullState _cachedState = new();
    private bool _kbIdleAsleep;
    private bool _osdEnabled = true;

    public TrayOsdApplicationContext()
    {
        WindowsToastNotifier.EnsureRegistered();
        _osdForm = new BezierOsdOverlayForm();

        var menu = new ContextMenuStrip
        {
            BackColor = Color.FromArgb(19, 22, 28),
            ForeColor = Color.FromArgb(243, 244, 246),
            ShowImageMargin = false
        };

        _statusItem = new ToolStripMenuItem("机械革命控制台 · 后台守护中") { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("打开机械革命控制台", null, (_, _) => LaunchMainConsole());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("办公静音", null, async (_, _) => await SendModeAsync(OperatingMode.Office));
        menu.Items.Add("智能均衡", null, async (_, _) => await SendModeAsync(OperatingMode.Balanced));
        menu.Items.Add("狂暴性能", null, async (_, _) => await SendModeAsync(OperatingMode.Turbo));
        menu.Items.Add("自定义模式", null, async (_, _) => await SendModeAsync(OperatingMode.Custom));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("切换一键强冷", null, async (_, _) => await ToggleFanBoostAsync());
        menu.Items.Add("立即熄屏", null, (_, _) => TriggerDisplayOffSession1());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("彻底退出后台守护", null, (_, _) => ExitThread());

        _trayIcon = new NotifyIcon
        {
            Icon = LoadUnifiedMechrevoIcon(),
            Text = "机械革命控制台",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => LaunchMainConsole();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _ = Task.Run(() => ListenOsdEventsAsync(_cts.Token));
        _ = Task.Run(() => GuardianLoopAsync(_cts.Token));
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
                else if (File.Exists(_configPath))
                    st = JsonSerializer.Deserialize<ConsoleFullState>(await File.ReadAllTextAsync(_configPath, ct));

                if (st is not null)
                {
                    _cachedState = st;
                    _osdEnabled = st.General.OsdEnabled;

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
            OperatingMode.Turbo => "#F59E0B",
            OperatingMode.Custom => "#14B8A6",
            _ => "#14B8A6"
        };
        if (_osdEnabled)
        {
            ShowOsdOnUi(new HardwareOsdEvent
            {
                Title = resp is { Success: false } ? "模式切换受保护" : $"已切换至{title}",
                Subtitle = resp is { Success: false } ? (resp.Error ?? "当前状态不允许切换") : "运行模式已生效",
                AccentHex = resp is { Success: false } ? "#F59E0B" : hex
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
                AccentHex = resp is { Success: false } ? "#F43F5E" : (next ? "#F59E0B" : "#14B8A6")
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

    private static void LaunchMainConsole()
    {
        try
        {
            string target = OemTakeoverManager.ResolveConsoleExePath();
            if (!string.IsNullOrEmpty(target))
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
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

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _cts.Cancel();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _osdForm.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>
/// Non-activating, click-through TopMost 240Hz-paced Bezier OSD Toast Window.
/// </summary>
internal sealed class BezierOsdOverlayForm : Form
{
    private readonly System.Windows.Forms.Timer _animTimer;
    private HardwareOsdEvent _current = new() { Title = "机械革命控制台", Subtitle = "引擎就绪" };
    private Color _accent = Color.FromArgb(20, 184, 166);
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
        Size = new Size(332, 68);
        BackColor = Color.FromArgb(19, 22, 28);
        Opacity = 0;

        _animTimer = new System.Windows.Forms.Timer { Interval = 8 };
        _animTimer.Tick += OnAnimTick;
    }

    public void ShowEvent(HardwareOsdEvent evt)
    {
        _current = evt;
        _accent = ParseHex(evt.AccentHex);
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = wa.Left + (wa.Width - Width) / 2;
        _baseY = wa.Bottom - Height - 44;
        Location = new Point(x, _baseY + 20);

        _phase = 1;
        _phaseStartUtc = DateTime.UtcNow;
        if (!Visible) Show();
        Invalidate();
        _animTimer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        double elapsed = (DateTime.UtcNow - _phaseStartUtc).TotalMilliseconds;
        if (_phase == 1)
        {
            double t = Math.Clamp(elapsed / 280.0, 0.0, 1.0);
            double inv = 1.0 - t;
            double eased = 1.0 - inv * inv * inv * inv;
            Opacity = 0.96 * eased;
            Top = _baseY + (int)((1.0 - eased) * 20.0);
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
            Opacity = 0.96 * (1.0 - eased);
            Top = _baseY + (int)(eased * 16.0);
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
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(19, 22, 28));

        using var borderPen = new Pen(_accent, 1.5f);
        g.DrawRectangle(borderPen, 0.75f, 0.75f, Width - 1.5f, Height - 1.5f);

        using var dotBrush = new SolidBrush(_accent);
        g.FillEllipse(dotBrush, 20, 27, 12, 12);

        using var titleFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
        using var subFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
        using var titleBrush = new SolidBrush(Color.FromArgb(243, 244, 246));
        using var subBrush = new SolidBrush(Color.FromArgb(156, 163, 175));

        g.DrawString(_current.Title, titleFont, titleBrush, new PointF(44, 14));
        g.DrawString(_current.Subtitle, subFont, subBrush, new PointF(44, 37));
    }

    private static Color ParseHex(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            return Color.FromArgb(r, g, b);
        return Color.FromArgb(20, 184, 166);
    }
}

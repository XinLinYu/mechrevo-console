using Mechrevo.Console.Services;
using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Mechrevo.Console.Views;

public sealed partial class DeviceInfoPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly Action? _requestOpenExperimentalModal;
    private bool _suppress = true;
    private bool _isHardwareLockedReadOnly;

    public DeviceInfoPage(MainViewModel vm, Action<string> navigate, Action? requestOpenExperimentalModal = null)
    {
        InitializeComponent();
        _vm = vm;
        _navigate = navigate;
        _requestOpenExperimentalModal = requestOpenExperimentalModal;

        BezierMotionSystem.AttachFlatButtonMotion(CheckUpdateBtn, CheckUpdateIco);
        BezierMotionSystem.AttachFlatButtonMotion(CopySpecsBtn);
        BezierMotionSystem.AttachFlatButtonMotion(CopyDiagBtn);
        BezierMotionSystem.AttachFlatButtonMotion(OpenLogsBtn);
        BezierMotionSystem.AttachFlatButtonMotion(TakeoverActionBtn);
        BezierMotionSystem.AttachFlatButtonMotion(RestoreOemBtn);
        BezierMotionSystem.AttachFlatButtonMotion(ExperimentalActionBtn);
        BezierMotionSystem.AttachFlatButtonMotion(AuthorProfileBtn, AuthorArrowIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(GitHubRepoBtn, GitHubRepoIco, hoverNudgeX: 2f, hoverNudgeY: -2f);

        AppVersionBadgeText.Text = _vm.AppVersionDisplay;
        AuthorNameText.Text = AppVersionInfo.GitHubOwner;
        ToolTipService.SetToolTip(AuthorProfileBtn, $"打开 {AppVersionInfo.GitHubOwner} 的 GitHub 主页 ({AppVersionInfo.GitHubProfileUrl})");
        GitHubRepoSlugText.Text = AppVersionInfo.GitHubRepoSlug;
        ToolTipService.SetToolTip(GitHubRepoBtn, $"在浏览器中打开 GitHub 项目主页 ({AppVersionInfo.GitHubRepoUrl})");
        _vm.UpdateStateChanged += RefreshUpdateControl;
        RefreshUpdateControl(_vm.UpdateState);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            RefreshUpdateControl(_vm.UpdateState);
            BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandMonitor, BandBottom, BandAttribution });
        };
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var c = st.Capabilities;

        SpecModel.Text = string.IsNullOrWhiteSpace(c.DeviceModel) ? "当前电脑" : c.DeviceModel;
        SpecCpu.Text = string.IsNullOrWhiteSpace(c.CpuName) ? "—" : c.CpuName;
        SpecDGpu.Text = string.IsNullOrWhiteSpace(c.DGpuName) ? "—" : c.DGpuName;
        SpecPanel.Text = string.IsNullOrWhiteSpace(c.PanelModel) ? "—" : c.PanelModel;
        SpecRam.Text = st.Telemetry.RamTotalGb > 0 ? $"{st.Telemetry.RamTotalGb:0} GB 内存" : "—";
        string diskHealth = st.Telemetry.PrimaryDiskHealthPercent >= 0 ? $"（健康度 {st.Telemetry.PrimaryDiskHealthPercent}%）" : "";
        SpecDisk.Text = string.IsNullOrWhiteSpace(st.Telemetry.PrimaryDiskModel)
            ? $"固态硬盘{diskHealth}"
            : $"{st.Telemetry.PrimaryDiskModel}{diskHealth}";
        SpecAdapter.Text = c.AdapterWatts > 0 ? $"{c.AdapterWatts}W 电源适配器" : "—";

        StartupModeCombo.SelectedIndex = !st.Takeover.ApplyStartupModeOnBoot
            ? 0
            : Math.Clamp((int)st.Takeover.ConfiguredStartupMode, 0, 3) + 1;
        CloseBehaviorCombo.SelectedIndex = Math.Clamp((int)st.Preferences.CloseBehavior, 0, 2);

        TrayAutoStartSwitch.IsLightTheme = light;
        TrayAutoStartSwitch.SetStateSilently(st.Preferences.AutoStartEnabled);
        BatAutoSaveSwitch.IsLightTheme = light;
        BatAutoSaveSwitch.SetStateSilently(st.Preferences.BatteryAutoSaveEnabled);
        AutoRestoreSwitch.IsLightTheme = light;
        AutoRestoreSwitch.SetStateSilently(st.Preferences.AutoRestoreOnCrashEnabled);

        bool svcActive = st.Takeover.NewServiceRunning;
        bool driverMissing = c.IsCompatibilityEvaluated && !c.AcpiDriverReady;
        TakeoverStatusTitle.Text = driverMissing
            ? "系统底层硬件驱动未就绪"
            : (svcActive ? "独立硬件服务已接管" : "当前未启用后台硬件服务");
        TakeoverStatusSub.Text = driverMissing
            ? "请检查设备管理器中的机械革命 ACPI 驱动，或重装原厂驱动恢复"
            : (svcActive
                ? "原厂服务与自启入口已安全屏蔽且完整保留，随时可一键还原"
                : "启用接管可屏蔽原厂冲突并解锁独显直连与摄像头控制");
        ToolTipService.SetToolTip(TakeoverStatusSub, TakeoverStatusSub.Text);
        TakeoverActionBtn.Visibility = svcActive ? Visibility.Collapsed : Visibility.Visible;

        bool showExperimentalRow = c.CompatibilityTier is HardwareCompatibilityTier.ExperimentalCandidate or HardwareCompatibilityTier.ExperimentalUnlocked;
        ExperimentalModeRow.Visibility = showExperimentalRow ? Visibility.Visible : Visibility.Collapsed;
        if (showExperimentalRow)
        {
            bool unlocked = c.CompatibilityTier == HardwareCompatibilityTier.ExperimentalUnlocked;
            var teal = ThemeBrushHelper.Get("AccentTealBrush", light);
            var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
            var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
            var primaryText = ThemeBrushHelper.Get("TextPrimaryBrush", light);

            ExperimentalModeTitle.Text = unlocked ? "试验性兼容模式运行中" : "试验性兼容模式未开启";
            ExperimentalModeSub.Text = unlocked
                ? "当前机型正处于试验性兼容状态，如遇异常可随时关闭并恢复锁定保护"
                : "当前机型为同平台待验证型号，开启后可解锁全部硬件控制功能";
            ExperimentalActionBtn.Content = unlocked ? "关闭试验性兼容模式" : "开启试验性兼容模式";
            ExperimentalActionBtn.Background = unlocked ? new SolidColorBrush(Colors.Transparent) : tealWash;
            ExperimentalActionBtn.BorderBrush = unlocked ? hairlineStrong : teal;
            ExperimentalActionBtn.Foreground = unlocked ? primaryText : teal;
            ExperimentalModeRow.BorderBrush = unlocked ? ThemeBrushHelper.Get("HairlineBrush", light) : teal;
        }

        ApplyReadOnlyLockVisuals();
        RefreshTelemetry(st.Telemetry);
        _suppress = false;
    }

    public void SetHardwareLockedReadOnly(bool locked)
    {
        _isHardwareLockedReadOnly = locked;
        ApplyReadOnlyLockVisuals();
    }

    private void ApplyReadOnlyLockVisuals()
    {
        bool locked = _isHardwareLockedReadOnly;
        PrefsLockedHintText.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;

        double rowOpacity = locked ? 0.45 : 1.0;
        UIElement[] lockedRows =
        {
            PrefRowStartup, PrefRowAutoStart, PrefRowCloseBehavior, PrefRowBatAutoSave, PrefRowAutoRestore
        };
        foreach (var row in lockedRows)
            row.Opacity = rowOpacity;

        StartupModeCombo.IsEnabled = !locked;
        TrayAutoStartSwitch.IsEnabled = !locked;
        CloseBehaviorCombo.IsEnabled = !locked;
        BatAutoSaveSwitch.IsEnabled = !locked;
        AutoRestoreSwitch.IsEnabled = !locked;
        TakeoverActionBtn.IsEnabled = !locked;
    }

    public void RefreshTelemetry(TelemetrySnapshot tel)
    {
        FullOscilloscope.PushSample(tel.CpuTempC, tel.GpuTempC);
        DevCpuStat.Text = tel.CpuTempC > 0 ? $"CPU {tel.CpuTempC:0}°C" : "CPU —";
        DevGpuStat.Text = tel.GpuTempC > 0 ? $"GPU {tel.GpuTempC:0}°C" : "GPU —";
        DevRamStat.Text = tel.RamTotalGb > 0 ? $"内存 {tel.RamUsedGb:0.0} / {tel.RamTotalGb:0} GB" : "内存 —";
    }

    public void OnThemeChanged(bool isLightTheme)
    {
        FullOscilloscope.IsLightTheme = isLightTheme;
        TrayAutoStartSwitch.IsLightTheme = isLightTheme;
        BatAutoSaveSwitch.IsLightTheme = isLightTheme;
        AutoRestoreSwitch.IsLightTheme = isLightTheme;
        RefreshFromState(_vm.State);
        RefreshUpdateControl(_vm.UpdateState);
    }

    private void RefreshUpdateControl(UpdateStateSnapshot snap)
    {
        bool light = _vm.IsLightTheme;
        AppVersionBadgeText.Text = _vm.AppVersionDisplay;

        if (snap.Stage == UpdateStage.Checking)
        {
            CheckUpdateBtn.IsEnabled = false;
            CheckUpdateLabel.Text = "检查中...";
            CheckUpdateIco.Glyph = LucideGlyph.Loader;
            CheckUpdateIco.Foreground = ThemeBrushHelper.Get("AccentTealBrush", light);
            CheckUpdateBtn.BorderBrush = ThemeBrushHelper.Get("AccentTealBrush", light);
            BezierMotionSystem.StartSpinnerRotation(CheckUpdateIco);
            return;
        }

        BezierMotionSystem.StopSpinnerRotation(CheckUpdateIco);
        CheckUpdateBtn.IsEnabled = true;
        if (snap.Stage == UpdateStage.ReadyToInstall && snap.Release is not null)
        {
            var teal = ThemeBrushHelper.Get("AccentTealBrush", light);
            CheckUpdateLabel.Text = $"升级至 {snap.Release.Version.ToDisplayString()}";
            CheckUpdateIco.Glyph = LucideGlyph.ArrowUp;
            CheckUpdateIco.Foreground = teal;
            CheckUpdateBtn.BorderBrush = teal;
        }
        else if (snap.HasActiveUpdate && snap.Release is not null)
        {
            var teal = ThemeBrushHelper.Get("AccentTealBrush", light);
            CheckUpdateLabel.Text = snap.Stage == UpdateStage.Downloading
                ? $"下载中 {snap.DownloadProgressPercent:0}%"
                : $"发现 {snap.Release.Version.ToDisplayString()}";
            CheckUpdateIco.Glyph = LucideGlyph.ArrowDown;
            CheckUpdateIco.Foreground = teal;
            CheckUpdateBtn.BorderBrush = teal;
        }
        else
        {
            CheckUpdateLabel.Text = "检查更新";
            CheckUpdateIco.Glyph = LucideGlyph.RefreshCw;
            CheckUpdateIco.Foreground = ThemeBrushHelper.Get("TextPrimaryBrush", light);
            CheckUpdateBtn.BorderBrush = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(CheckUpdateIco, scalePeak: 1.15f);
        await _vm.CheckForUpdatesAsync(isManual: true);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void StartupModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        string? tag = (StartupModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.Equals(tag, "KeepCurrent", StringComparison.OrdinalIgnoreCase))
        {
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                new Control[] { StartupModeCombo },
                () => _vm.SetStartupModeAsync(applyOnBoot: false, _vm.State.Takeover.ConfiguredStartupMode));
            return;
        }
        if (tag is not null && Enum.TryParse<OperatingMode>(tag, out var mode))
        {
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                new Control[] { StartupModeCombo },
                () => _vm.SetStartupModeAsync(applyOnBoot: true, mode));
        }
    }

    private async void CloseBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if ((CloseBehaviorCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() is string s && Enum.TryParse<CloseWindowBehavior>(s, out var behavior))
        {
            await UiAsyncHelper.RunBusyControlsAsync(DispatcherQueue, new Control[] { CloseBehaviorCombo }, () =>
                _vm.PatchPreferencesAsync(new AppPreferencesPatch { CloseBehavior = behavior }, new HardwareOsdEvent
                {
                    Title = "关闭窗口偏好已保存",
                    Subtitle = behavior switch
                    {
                        CloseWindowBehavior.MinimizeToTray => "点击关闭按钮时将自动最小化到系统托盘",
                        CloseWindowBehavior.ExitCompletely => "点击关闭按钮时将直接彻底退出程序",
                        _ => "每次点击关闭按钮时将弹出确认选择"
                    }
                }));
        }
    }

    private async void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await UiAsyncHelper.RunBusyControlsAsync(DispatcherQueue, new Control[] { TrayAutoStartSwitch }, () => _vm.SetAutoStartAsync(TrayAutoStartSwitch.IsOn));
    }

    private async void BatAutoSaveSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool on = BatAutoSaveSwitch.IsOn;
        await UiAsyncHelper.RunBusyControlsAsync(DispatcherQueue, new Control[] { BatAutoSaveSwitch }, () =>
            _vm.PatchPreferencesAsync(new AppPreferencesPatch { BatteryAutoSaveEnabled = on }, new HardwareOsdEvent
            {
                Title = on ? "电池自动节能保护已开启" : "电池自动节能保护已关闭",
                Subtitle = on ? "离电时将自动限制狂暴与超频模式以保护电池" : "离电时将允许自由切换全部性能模式"
            }));
    }

    private async void AutoRestoreSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool on = AutoRestoreSwitch.IsOn;
        await UiAsyncHelper.RunBusyControlsAsync(DispatcherQueue, new Control[] { AutoRestoreSwitch }, () =>
            _vm.PatchPreferencesAsync(new AppPreferencesPatch { AutoRestoreOnCrashEnabled = on }, new HardwareOsdEvent
            {
                Title = on ? "异常重启自动恢复已开启" : "异常重启自动恢复已关闭",
                Subtitle = on ? "检测到意外重启或蓝屏时将自动重置超频与风扇曲线" : "意外重启后将保留当前自定义参数"
            }));
    }

    private async void TakeoverAction_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox)
        {
            _vm.TriggerOsd(new HardwareOsdEvent { Title = "测试模式已拦截接管操作", Subtitle = "沙箱模式不会修改系统服务或原厂控制台", AccentHex = "#14B8A6" });
            return;
        }
        TakeoverActionBtn.IsEnabled = false;
        TakeoverActionBtn.Content = "接管处理中...";
        try
        {
            var (ok, msg) = await OemTakeoverManager.RunElevatedTakeoverAsync(_vm.State.Preferences.AutoStartEnabled);
            if (ok)
            {
                await Task.Delay(400);
                await _vm.ReconnectBackendAsync();
                OemTakeoverManager.EnsureTrayOsdRunning();
                _vm.TriggerOsd(new HardwareOsdEvent { Title = "无损接管已完成", Subtitle = "原厂服务已停止，全部硬件通道已激活", AccentHex = "#14B8A6" });
            }
            else
            {
                _vm.TriggerOsd(new HardwareOsdEvent { Title = "接管未完成", Subtitle = msg, AccentHex = "#F43F5E" });
            }
        }
        finally
        {
            TakeoverActionBtn.Content = "启用独立接管";
            TakeoverActionBtn.IsEnabled = true;
        }
    }

    private async void RestoreOem_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox)
        {
            _vm.TriggerOsd(new HardwareOsdEvent { Title = "测试模式已拦截还原操作", Subtitle = "沙箱模式未接管系统，无需也未执行原厂还原脚本", AccentHex = "#14B8A6" });
            return;
        }
        RestoreOemBtn.IsEnabled = false;
        RestoreOemBtn.Content = "正在恢复原厂...";
        try
        {
            var (ok, msg) = await OemTakeoverManager.RunElevatedRestoreOriginalAsync();
            if (ok)
            {
                _vm.TriggerOsd(new HardwareOsdEvent { Title = "已恢复原厂控制台", Subtitle = "原厂服务与开机自启已 100% 还原", AccentHex = "#22C55E" });
                await _vm.ReconnectBackendAsync();
            }
            else
            {
                _vm.TriggerOsd(new HardwareOsdEvent { Title = "恢复原厂未完成", Subtitle = msg, AccentHex = "#F43F5E" });
            }
        }
        finally
        {
            RestoreOemBtn.Content = "恢复原厂控制台";
            RestoreOemBtn.IsEnabled = true;
        }
    }

    private void CopySpecs_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(CopySpecsIco, scalePeak: 1.16f);
        string text = $"{SpecModel.Text}\n处理器：{SpecCpu.Text}\n显卡：{SpecDGpu.Text}\n屏幕：{SpecPanel.Text}\n内存：{SpecRam.Text}\n硬盘：{SpecDisk.Text}\n电源：{SpecAdapter.Text}";
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        _vm.TriggerOsd(new HardwareOsdEvent { Title = "配置清单已复制", Subtitle = "已将整机硬件配置复制到剪贴板" });
    }

    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(CopyDiagIco, scalePeak: 1.16f);
        if (App.CurrentMainWindow is { } mainWindow)
        {
            await mainWindow.RequestCopyDiagnosticsAsync(CopyDiagBtn);
            return;
        }

        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { CopyDiagBtn },
            async () =>
            {
                var (report, outcome) = await _vm.BuildDiagnosticReportDetailedAsync();
                var dp = new DataPackage();
                dp.SetText(report);
                Clipboard.SetContent(dp);
                _vm.TriggerOsd(new HardwareOsdEvent
                {
                    Title = outcome.ToastTitle,
                    Subtitle = outcome.ToastSubtitle,
                    AccentHex = "#14B8A6"
                });
            },
            iconToSpin: CopyDiagIco);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(OpenLogsIco, scalePeak: 1.15f);
        try
        {
            string logPath = ConsolePaths.RuntimeLogPath;
            if (!File.Exists(logPath))
            {
                RuntimeDiagnosticLog.Write("LOG", "User opened runtime log directory from DeviceInfoPage");
            }
            string args = File.Exists(logPath)
                ? $"/select,\"{logPath}\""
                : $"\"{ConsolePaths.LogsDirectory}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "无法打开日志目录",
                Subtitle = ex.Message,
                AccentHex = "#F43F5E"
            });
        }
    }

    private async void ExperimentalAction_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.State.Capabilities.CompatibilityTier == HardwareCompatibilityTier.ExperimentalCandidate)
        {
            _requestOpenExperimentalModal?.Invoke();
            return;
        }

        ExperimentalActionBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _vm.SetExperimentalCompatibilityAsync(false);
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = ok ? "已关闭试验性兼容模式" : "操作未完成",
                Subtitle = ok ? "控制功能已重新锁定保护，如需继续使用可随时重新开启" : msg,
                AccentHex = ok ? "#14B8A6" : "#F43F5E"
            });
        }
        finally
        {
            ExperimentalActionBtn.IsEnabled = true;
        }
    }

    private void AuthorProfile_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(AuthorArrowIco, impulseX: 2f, impulseY: -2f, scalePeak: 1.15f);
        _vm.OpenExternalUrl(AppVersionInfo.GitHubProfileUrl);
    }

    private void GitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(GitHubRepoIco, impulseX: 2f, impulseY: -2f, scalePeak: 1.15f);
        _vm.OpenExternalUrl(AppVersionInfo.GitHubRepoUrl);
    }
}

using System.Diagnostics;
using Mechrevo.Console.Services;
using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mechrevo.Console.Views;

public sealed partial class GeneralSettingsPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly Func<MuxDisplayMode, Task> _showMuxDialog;
    private readonly CoalescedHardwareCommitter _brightnessCommitter;
    private bool _suppress = true;
    private bool _hasShown;

    public GeneralSettingsPage(MainViewModel vm, Action<string> navigate, Func<MuxDisplayMode, Task> showMuxDialog)
    {
        _vm = vm;
        _navigate = navigate;
        _showMuxDialog = showMuxDialog;
        InitializeComponent();

        _brightnessCommitter = new CoalescedHardwareCommitter(
            DispatcherQueue,
            CommitBrightnessAsync,
            onSyncVisualChanged: SetRightSyncBusy,
            debounceMs: 180);

        MuxStrip.SizeChanged += (_, _) => UpdateMuxRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, MuxStrip, BandLists });
            _hasShown = true;
        };
    }

    private void SetLeftSyncBusy(bool busy)
    {
        if (busy)
        {
            GenLeftSyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(GenLeftSyncSpin);
        }
        else
        {
            BezierMotionSystem.StopSpinnerRotation(GenLeftSyncSpin);
            GenLeftSyncBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void SetRightSyncBusy(bool busy)
    {
        if (busy)
        {
            GenRightSyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(GenRightSyncSpin);
        }
        else
        {
            BezierMotionSystem.StopSpinnerRotation(GenRightSyncSpin);
            GenRightSyncBadge.Visibility = Visibility.Collapsed;
        }
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var g = st.General;
        bool hasKnownMode = g.CurrentMuxMode is MuxDisplayMode.DiscreteOnly or MuxDisplayMode.HybridDynamic;
        bool isDiscrete = g.CurrentMuxMode == MuxDisplayMode.DiscreteOnly;
        bool isHybrid = g.CurrentMuxMode == MuxDisplayMode.HybridDynamic;
        bool isViewOnly = g.MuxStatus == HardwareItemStatus.ViewOnly;
        bool isUnsupported = g.MuxStatus == HardwareItemStatus.Unsupported;
        bool isRetryable = g.MuxStatus == HardwareItemStatus.UnavailableRetryable;

        var actBg = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var actStrongBg = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var normIco = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        string baseModeName = isDiscrete ? "独显直连" : (isHybrid ? "混合输出" : "暂未获取");
        GenMuxStatus.Text = g.MuxStatus switch
        {
            HardwareItemStatus.ViewOnly => hasKnownMode ? $"{baseModeName} · 仅可查看" : "仅可查看",
            HardwareItemStatus.Unsupported => "当前机型不支持",
            HardwareItemStatus.UnavailableRetryable => hasKnownMode ? $"{baseModeName} · 暂未获取切换权限" : "暂未获取",
            _ => baseModeName
        };
        GenMuxStatus.Foreground = isUnsupported || isRetryable ? mutedFg : actFg;

        MuxRetryBtn.Visibility = isRetryable ? Visibility.Visible : Visibility.Collapsed;
        MuxRetryText.Text = st.Capabilities.IsElevatedBackend ? "重试" : "授权读取";

        MuxHybridBtn.IsEnabled = !isUnsupported;
        MuxDiscreteBtn.IsEnabled = !isUnsupported;
        MuxHybridBtn.Opacity = isUnsupported ? 0.55 : (isViewOnly && !isHybrid ? 0.72 : 1.0);
        MuxDiscreteBtn.Opacity = isUnsupported ? 0.55 : (isViewOnly && !isDiscrete ? 0.72 : 1.0);

        MuxHybridBtn.Background = isHybrid ? actBg : transparent;
        MuxHybridTitle.Foreground = isHybrid ? actFg : normFg;
        MuxHybridIco.Foreground = isHybrid ? actFg : normIco;
        MuxHybridIconBox.Background = isHybrid ? actStrongBg : subtleBg;
        MuxHybridIconBox.BorderBrush = isHybrid ? actFg : hairlineStrong;
        MuxHybridActiveBadge.Visibility = isHybrid ? Visibility.Visible : Visibility.Collapsed;

        MuxDiscreteBtn.Background = isDiscrete ? actBg : transparent;
        MuxDiscreteTitle.Foreground = isDiscrete ? actFg : normFg;
        MuxDiscreteIco.Foreground = isDiscrete ? actFg : normIco;
        MuxDiscreteIconBox.Background = isDiscrete ? actStrongBg : subtleBg;
        MuxDiscreteIconBox.BorderBrush = isDiscrete ? actFg : hairlineStrong;
        MuxDiscreteActiveBadge.Visibility = isDiscrete ? Visibility.Visible : Visibility.Collapsed;

        MuxHybridSub.Text = isUnsupported
            ? "当前机型不支持"
            : isViewOnly && !isHybrid
                ? "暂不支持软件切换（可前往 BIOS 调整）"
                : g.PendingMuxMode == MuxDisplayMode.HybridDynamic && !isHybrid
                    ? "iGPU + dGPU · 重启后生效"
                    : "iGPU + dGPU";

        MuxDiscreteSub.Text = isUnsupported
            ? "当前机型不支持"
            : isViewOnly && !isDiscrete
                ? "暂不支持软件切换（可前往 BIOS 调整）"
                : isViewOnly && isDiscrete
                    ? "dGPU → 内屏"
                    : g.PendingMuxMode == MuxDisplayMode.DiscreteOnly && !isDiscrete
                        ? "dGPU → 内屏 · 重启后生效"
                        : "dGPU → 内屏 · 重启生效";

        UpdateMuxRail(animate: _hasShown);

        EcFlagsRetryPanel.Visibility = g.EcFlagsStatus == HardwareItemStatus.UnavailableRetryable
            ? Visibility.Visible
            : Visibility.Collapsed;

        FluidPillSwitch[] allSw = { TglWinKey, TglTouchpad, TglUsbCharge, TglFnLock, TglAcRecovery, TglOsd, TglWifi, TglBluetooth, TglWebcam };
        foreach (var s in allSw) s.IsLightTheme = light;

        TglWinKey.SetStateSilently(g.WinKeyLocked);
        TglTouchpad.SetStateSilently(g.TouchpadEnabled);
        TglUsbCharge.SetStateSilently(g.UsbSleepChargeEnabled);
        TglFnLock.SetStateSilently(g.FnKeyLocked);
        TglAcRecovery.SetStateSilently(g.AcRecoveryEnabled);
        TglOsd.SetStateSilently(g.OsdEnabled);
        TglWifi.SetStateSilently(g.WifiEnabled);
        TglBluetooth.SetStateSilently(g.BluetoothEnabled);
        TglWebcam.SetStateSilently(g.WebcamEnabled);

        bool camUnsupported = g.WebcamStatus == HardwareItemStatus.Unsupported;
        bool camRetryable = g.WebcamStatus == HardwareItemStatus.UnavailableRetryable;
        TglWebcam.IsEnabled = !camUnsupported;
        TglWebcam.Opacity = camUnsupported ? 0.45 : 1.0;
        WebcamStatusText.Visibility = camUnsupported || camRetryable ? Visibility.Visible : Visibility.Collapsed;
        WebcamStatusText.Text = camUnsupported ? "当前机型不支持" : (camRetryable ? "暂未获取" : "");

        bool brightUnsupported = g.BrightnessStatus == HardwareItemStatus.Unsupported;
        bool brightRetryable = g.BrightnessStatus == HardwareItemStatus.UnavailableRetryable;
        BrightnessSlider.IsEnabled = !brightUnsupported;
        BrightnessSlider.Opacity = brightUnsupported ? 0.45 : 1.0;
        if (!_brightnessCommitter.IsEditingOrSyncing)
        {
            BrightnessSlider.Value = Math.Clamp(g.ScreenBrightnessPercent, 10, 100);
            BrightnessValText.Text = brightUnsupported
                ? "当前机型不支持"
                : brightRetryable
                    ? "暂未获取"
                    : $"{g.ScreenBrightnessPercent}%";
        }
        KbSleepCombo.SelectedIndex = g.KeyboardSleepMinutes switch { 1 => 1, 3 => 2, 5 => 3, 15 => 4, _ => 0 };
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot telemetry) { }
    public void OnThemeChanged(bool isLightTheme) => RefreshFromState(_vm.State);

    private void UpdateMuxRail(bool animate)
    {
        var g = _vm.State.General;
        int idx = g.CurrentMuxMode switch
        {
            MuxDisplayMode.HybridDynamic => 0,
            MuxDisplayMode.DiscreteOnly => 1,
            _ => -1
        };
        if (g.MuxStatus == HardwareItemStatus.Unsupported) idx = -1;
        FlushStripHelper.UpdateSlidingIndicator(MuxStrip, MuxTopRail, idx, 2, animate);
    }

    private async void MuxRetryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.State.Capabilities.IsElevatedBackend && !_vm.IsConnectedToElevatedService)
        {
            _vm.RequestPrivilegeElevation(new PrivilegeElevationRequest(
                PrivilegeElevationReason.RetryHardwareRead,
                "授权读取显卡直连状态",
                "需要独立硬件服务或管理员权限访问主板显卡配置",
                "开启独立接管（推荐）后将立刻重新读取本机显卡输出通道，无需重启界面；或选择仅本次以管理员身份重启。",
                ContinueAfterTakeoverAsync: () => _vm.RetrySyncHardwareAsync()));
            return;
        }
        await _vm.RetrySyncHardwareAsync();
    }

    private async void HardwareRetryBtn_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RetrySyncHardwareAsync();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");
    private async void SelectHybridMux_Click(object sender, RoutedEventArgs e) => await _showMuxDialog(MuxDisplayMode.HybridDynamic);
    private async void SelectDiscreteMux_Click(object sender, RoutedEventArgs e) => await _showMuxDialog(MuxDisplayMode.DiscreteOnly);

    private async void GeneralToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool isRightCol = ReferenceEquals(sender, TglWifi) || ReferenceEquals(sender, TglBluetooth) || ReferenceEquals(sender, TglWebcam);
        var next = _vm.State.General with
        {
            WinKeyLocked = TglWinKey.IsOn,
            TouchpadEnabled = TglTouchpad.IsOn,
            UsbSleepChargeEnabled = TglUsbCharge.IsOn,
            FnKeyLocked = TglFnLock.IsOn,
            AcRecoveryEnabled = TglAcRecovery.IsOn,
            OsdEnabled = TglOsd.IsOn,
            WifiEnabled = TglWifi.IsOn,
            BluetoothEnabled = TglBluetooth.IsOn,
            WebcamEnabled = TglWebcam.IsOn
        };

        Control[] locked = sender is Control c ? new[] { c } : Array.Empty<Control>();
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            locked,
            () => _vm.UpdateGeneralAsync(next, new HardwareOsdEvent { Title = "设置已生效", Subtitle = "硬件快捷状态已实时同步" }),
            onDelayedBusyStart: () => { if (isRightCol) SetRightSyncBusy(true); else SetLeftSyncBusy(true); },
            onDelayedBusyEnd: () => { if (isRightCol) SetRightSyncBusy(false); else SetLeftSyncBusy(false); });
    }

    private void BrightnessSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        int val = (int)BrightnessSlider.Value;
        BrightnessValText.Text = $"{val}%";
        _brightnessCommitter.Schedule();
    }

    private async Task CommitBrightnessAsync()
    {
        int val = (int)BrightnessSlider.Value;
        await _vm.UpdateGeneralAsync(_vm.State.General with { ScreenBrightnessPercent = val });
    }

    private async void KbSleepCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        int mins = (KbSleepCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() is string s && int.TryParse(s, out int m) ? m : 0;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { KbSleepCombo },
            () => _vm.UpdateGeneralAsync(
                _vm.State.General with { KeyboardSleepMinutes = mins },
                new HardwareOsdEvent { Title = "键盘自动熄灯已更新", Subtitle = mins == 0 ? "键盘背光将保持常亮" : $"无操作 {mins} 分钟后自动关闭键盘背光" }),
            onDelayedBusyStart: () => SetRightSyncBusy(true),
            onDelayedBusyEnd: () => SetRightSyncBusy(false));
    }

    private async void DisplayOffBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SandboxRuntime.IsSandbox)
        {
            _vm.TriggerOsd(new HardwareOsdEvent { Title = "测试模式已模拟熄屏", Subtitle = "沙箱保护已生效，未关闭本机真实显示器" });
            return;
        }
        _vm.TriggerOsd(new HardwareOsdEvent { Title = "准备关闭屏幕", Subtitle = "移动鼠标或轻按任意键即可唤醒" });
        await _vm.Backend.TriggerDisplayOffAsync();
    }

    private void OpenPowerSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:powersleep") { UseShellExecute = true }); } catch { }
    }
}

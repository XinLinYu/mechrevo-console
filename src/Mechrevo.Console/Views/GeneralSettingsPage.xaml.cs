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
            EcFlagsRetryPanel.Visibility = Visibility.Collapsed;
            GenLeftSyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(GenLeftSyncSpin);
            return;
        }
        BezierMotionSystem.StopSpinnerRotation(GenLeftSyncSpin);
        GenLeftSyncBadge.Visibility = Visibility.Collapsed;
        EcFlagsRetryPanel.Visibility = _vm.State.General.EcFlagsStatus == HardwareItemStatus.UnavailableRetryable
            ? Visibility.Visible
            : Visibility.Collapsed;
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
        bool isDiscrete = g.CurrentMuxMode == MuxDisplayMode.DiscreteOnly;
        bool isHybrid = g.CurrentMuxMode == MuxDisplayMode.HybridDynamic;
        bool isIgpuOnly = g.CurrentMuxMode == MuxDisplayMode.IntegratedOnly;
        bool hasKnownMode = isDiscrete || isHybrid || isIgpuOnly;
        var cap = g.MuxSwitchCapability;
        bool isConnecting = cap == MuxSwitchCapability.ServiceConnecting;
        bool isNeedsPriv = cap == MuxSwitchCapability.NeedsPrivilege;
        bool isChannelMissing = cap == MuxSwitchCapability.ChannelNotIntegrated || g.MuxStatus == HardwareItemStatus.ViewOnly;
        bool isUnsupported = cap == MuxSwitchCapability.Unsupported || g.MuxStatus == HardwareItemStatus.Unsupported;
        bool isSwitchable = cap == MuxSwitchCapability.Available && !isChannelMissing && !isUnsupported;

        var actBg = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var actStrongBg = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var normIco = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        // Explicit 3-part presentation: Current Output | Pending Reboot Target | Software Switch Capability
        bool isIgpuOnlyTopology = !hasKnownMode &&
                                  st.Capabilities.ActiveDisplayTopology.Contains("仅集成显卡", StringComparison.Ordinal);
        string outputLabel = isDiscrete
            ? "内屏当前：独显直连"
            : isHybrid
                ? "内屏当前：混合输出"
                : isIgpuOnly
                    ? "内屏当前：纯核显输出"
                    : isIgpuOnlyTopology
                        ? "内屏当前：仅检测到核显"
                        : "内屏当前：暂未获取";
        bool hasPendingSwitch = g.PendingMuxMode.HasValue &&
                                g.PendingMuxMode != MuxDisplayMode.Unknown &&
                                g.PendingMuxMode != g.CurrentMuxMode;
        string pendingLabel = hasPendingSwitch
            ? g.PendingMuxMode switch
            {
                MuxDisplayMode.DiscreteOnly => " · 待重启：独显直连",
                MuxDisplayMode.IntegratedOnly => " · 待重启：纯核显",
                _ => " · 待重启：混合输出"
            }
            : "";
        string capabilityLabel = cap switch
        {
            MuxSwitchCapability.Available => "可软件切换",
            MuxSwitchCapability.ServiceConnecting => "后台服务连接中…",
            MuxSwitchCapability.NeedsPrivilege => "需服务/管理员权限切换",
            MuxSwitchCapability.ChannelNotIntegrated => "本软件暂未接入切换通道",
            _ => "当前机型不支持"
        };
        GenMuxStatus.Text = $"{outputLabel}{pendingLabel} · {capabilityLabel}";
        GenMuxStatus.Foreground = isUnsupported || isConnecting || isNeedsPriv ? mutedFg : actFg;

        MuxCancelPendingBtn.Visibility = isSwitchable && hasPendingSwitch && hasKnownMode
            ? Visibility.Visible
            : Visibility.Collapsed;
        MuxRetryBtn.Visibility = isNeedsPriv || isConnecting ? Visibility.Visible : Visibility.Collapsed;
        MuxRetryText.Text = isConnecting ? "重试连接" : (st.Capabilities.IsElevatedBackend ? "重试" : "授权读取");

        MuxHybridBtn.IsEnabled = !isUnsupported && !isConnecting;
        MuxDiscreteBtn.IsEnabled = !isUnsupported && !isConnecting;
        MuxHybridBtn.Opacity = isUnsupported ? 0.55 : (!isSwitchable && !isHybrid ? 0.72 : 1.0);
        MuxDiscreteBtn.Opacity = isUnsupported ? 0.55 : (!isSwitchable && !isDiscrete ? 0.72 : 1.0);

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
            : isConnecting && !isHybrid
                ? "正在连接后台硬件服务…"
                : isChannelMissing && !isHybrid
                    ? "本软件暂未接入切换通道（可前往原厂控制台或 BIOS）"
                    : hasPendingSwitch && isHybrid
                        ? "iGPU + dGPU · 点击可撤销待重启切换"
                        : g.PendingMuxMode == MuxDisplayMode.HybridDynamic && !isHybrid
                            ? "iGPU + dGPU · 待重启生效"
                            : "iGPU + dGPU";

        MuxDiscreteSub.Text = isUnsupported
            ? "当前机型不支持"
            : isConnecting && !isDiscrete
                ? "正在连接后台硬件服务…"
                : isChannelMissing && !isDiscrete
                    ? "本软件暂未接入切换通道（可前往原厂控制台或 BIOS）"
                    : isChannelMissing && isDiscrete
                        ? "dGPU → 内屏"
                        : hasPendingSwitch && isDiscrete
                            ? "dGPU → 内屏 · 点击可撤销待重启切换"
                            : g.PendingMuxMode == MuxDisplayMode.DiscreteOnly && !isDiscrete
                                ? "dGPU → 内屏 · 待重启生效"
                                : "dGPU → 内屏 · 重启生效";

        UpdateMuxRail(animate: _hasShown);

        EcFlagsRetryPanel.Visibility = GenLeftSyncBadge.Visibility == Visibility.Collapsed &&
                                       g.EcFlagsStatus == HardwareItemStatus.UnavailableRetryable
            ? Visibility.Visible
            : Visibility.Collapsed;

        FluidPillSwitch[] allSw = { TglWinKey, TglTouchpad, TglUsbCharge, TglFnLock, TglAcRecovery, TglOsd, TglWifi, TglBluetooth, TglWebcam };
        foreach (var s in allSw) s.IsLightTheme = light;

        ApplyHardwareToggleState(TglWinKey, WinKeyRetryPanel, g.WinKeyLocked, g.WinKeyStatus);
        ApplyHardwareToggleState(TglTouchpad, TouchpadRetryPanel, g.TouchpadEnabled, g.TouchpadStatus);
        ApplyHardwareToggleState(TglUsbCharge, UsbChargeRetryPanel, g.UsbSleepChargeEnabled, g.UsbSleepChargeStatus);
        ApplyHardwareToggleState(TglFnLock, FnLockRetryPanel, g.FnKeyLocked, g.FnKeyStatus);
        ApplyHardwareToggleState(TglAcRecovery, AcRecoveryRetryPanel, g.AcRecoveryEnabled, g.AcRecoveryStatus);
        TglOsd.SetStateSilently(g.OsdEnabled);
        TglWifi.SetStateSilently(g.WifiEnabled);
        TglBluetooth.SetStateSilently(g.BluetoothEnabled);

        bool camUnsupported = g.WebcamStatus == HardwareItemStatus.Unsupported;
        bool camRetryable = g.WebcamStatus == HardwareItemStatus.UnavailableRetryable;
        WebcamRetryPanel.Visibility = camRetryable ? Visibility.Visible : Visibility.Collapsed;
        TglWebcam.Visibility = camRetryable ? Visibility.Collapsed : Visibility.Visible;
        TglWebcam.IsEnabled = !camUnsupported;
        TglWebcam.Opacity = camUnsupported ? 0.45 : 1.0;
        if (!camRetryable)
            TglWebcam.SetStateSilently(g.WebcamEnabled);
        WebcamStatusText.Visibility = camUnsupported ? Visibility.Visible : Visibility.Collapsed;
        WebcamStatusText.Text = camUnsupported ? "当前机型不支持" : "";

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

    private async void MuxCancelPendingBtn_Click(object sender, RoutedEventArgs e)
    {
        var currentMode = _vm.State.General.CurrentMuxMode;
        if (currentMode is MuxDisplayMode.HybridDynamic or MuxDisplayMode.DiscreteOnly or MuxDisplayMode.IntegratedOnly)
        {
            await _showMuxDialog(currentMode);
        }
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

    private static void ApplyHardwareToggleState(FluidPillSwitch toggle, StackPanel retryPanel, bool isOn, HardwareItemStatus status)
    {
        bool retryable = status == HardwareItemStatus.UnavailableRetryable;
        retryPanel.Visibility = retryable ? Visibility.Visible : Visibility.Collapsed;
        toggle.Visibility = retryable ? Visibility.Collapsed : Visibility.Visible;
        if (!retryable)
            toggle.SetStateSilently(isOn);
    }

    private async void GeneralToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool isRightCol = ReferenceEquals(sender, TglWifi) || ReferenceEquals(sender, TglBluetooth) || ReferenceEquals(sender, TglWebcam);
        GeneralSettingsPatch? patch = sender switch
        {
            _ when ReferenceEquals(sender, TglWinKey) => new() { WinKeyLocked = TglWinKey.IsOn },
            _ when ReferenceEquals(sender, TglTouchpad) => new() { TouchpadEnabled = TglTouchpad.IsOn },
            _ when ReferenceEquals(sender, TglUsbCharge) => new() { UsbSleepChargeEnabled = TglUsbCharge.IsOn },
            _ when ReferenceEquals(sender, TglFnLock) => new() { FnKeyLocked = TglFnLock.IsOn },
            _ when ReferenceEquals(sender, TglAcRecovery) => new() { AcRecoveryEnabled = TglAcRecovery.IsOn },
            _ when ReferenceEquals(sender, TglOsd) => new() { OsdEnabled = TglOsd.IsOn },
            _ when ReferenceEquals(sender, TglWifi) => new() { WifiEnabled = TglWifi.IsOn },
            _ when ReferenceEquals(sender, TglBluetooth) => new() { BluetoothEnabled = TglBluetooth.IsOn },
            _ when ReferenceEquals(sender, TglWebcam) => new() { WebcamEnabled = TglWebcam.IsOn },
            _ => null
        };
        if (patch is null) return;

        Control[] locked = sender is Control c ? new[] { c } : Array.Empty<Control>();
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            locked,
            () => _vm.PatchGeneralAsync(patch, new HardwareOsdEvent { Title = "设置已生效", Subtitle = "硬件快捷状态已实时同步" }),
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
        await _vm.PatchGeneralAsync(new GeneralSettingsPatch { ScreenBrightnessPercent = val });
    }

    private async void KbSleepCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        int mins = (KbSleepCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() is string s && int.TryParse(s, out int m) ? m : 0;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { KbSleepCombo },
            () => _vm.PatchGeneralAsync(
                new GeneralSettingsPatch { KeyboardSleepMinutes = mins },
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

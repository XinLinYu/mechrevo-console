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
        bool isDiscrete = g.CurrentMuxMode == MuxDisplayMode.DiscreteOnly;

        GenMuxStatus.Text = isDiscrete ? "独显直连" : "混合输出";
        var actBg = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var actStrongBg = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var normIco = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        MuxHybridBtn.Background = !isDiscrete ? actBg : transparent;
        MuxHybridTitle.Foreground = !isDiscrete ? actFg : normFg;
        MuxHybridIco.Foreground = !isDiscrete ? actFg : normIco;
        MuxHybridIconBox.Background = !isDiscrete ? actStrongBg : subtleBg;
        MuxHybridIconBox.BorderBrush = !isDiscrete ? actFg : hairlineStrong;
        MuxHybridActiveBadge.Visibility = !isDiscrete ? Visibility.Visible : Visibility.Collapsed;

        MuxDiscreteBtn.Background = isDiscrete ? actBg : transparent;
        MuxDiscreteTitle.Foreground = isDiscrete ? actFg : normFg;
        MuxDiscreteIco.Foreground = isDiscrete ? actFg : normIco;
        MuxDiscreteIconBox.Background = isDiscrete ? actStrongBg : subtleBg;
        MuxDiscreteIconBox.BorderBrush = isDiscrete ? actFg : hairlineStrong;
        MuxDiscreteActiveBadge.Visibility = isDiscrete ? Visibility.Visible : Visibility.Collapsed;
        UpdateMuxRail(animate: _hasShown);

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

        if (!_brightnessCommitter.IsEditingOrSyncing)
        {
            BrightnessSlider.Value = g.ScreenBrightnessPercent;
            BrightnessValText.Text = $"{g.ScreenBrightnessPercent}%";
        }
        KbSleepCombo.SelectedIndex = g.KeyboardSleepMinutes switch { 1 => 1, 3 => 2, 5 => 3, 15 => 4, _ => 0 };
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot telemetry) { }
    public void OnThemeChanged(bool isLightTheme) => RefreshFromState(_vm.State);

    private void UpdateMuxRail(bool animate)
    {
        bool isDiscrete = _vm.State.General.CurrentMuxMode == MuxDisplayMode.DiscreteOnly;
        FlushStripHelper.UpdateSlidingIndicator(MuxStrip, MuxTopRail, isDiscrete ? 1 : 0, 2, animate);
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

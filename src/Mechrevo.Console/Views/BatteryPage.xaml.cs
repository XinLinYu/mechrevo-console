using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Motion;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Mechrevo.Console.Views;

public sealed partial class BatteryPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly CoalescedHardwareCommitter _sliderCommitter;
    private bool _suppress = true;
    private bool _hasShown;

    public BatteryPage(MainViewModel vm, Action<string> navigate)
    {
        _vm = vm;
        _navigate = navigate;
        InitializeComponent();

        _sliderCommitter = new CoalescedHardwareCommitter(
            DispatcherQueue,
            CommitBatterySlidersAsync,
            onSyncVisualChanged: SetBatSyncBusy,
            debounceMs: 180);

        BatModeStrip.SizeChanged += (_, _) => UpdateBatModeRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandHero, BandStrategies });
            _hasShown = true;
        };
    }

    private void SetBatSyncBusy(bool busy)
    {
        if (busy)
        {
            BatSyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(BatSyncSpin);
        }
        else
        {
            BezierMotionSystem.StopSpinnerRotation(BatSyncSpin);
            BatSyncBadge.Visibility = Visibility.Collapsed;
        }
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var b = st.Battery;
        bool unknown = b.ReadStatus == HardwareItemStatus.UnavailableRetryable;
        BatReadRetryPanel.Visibility = unknown ? Visibility.Visible : Visibility.Collapsed;

        FlushStripHelper.StyleFlushSegment(BatMode_100, BatT_100, BatD_100, !unknown && b.HealthMode == BatteryHealthMode.Performance100, light);
        FlushStripHelper.StyleFlushSegment(BatMode_80, BatT_80, BatD_80, !unknown && b.HealthMode == BatteryHealthMode.Balanced80, light);
        FlushStripHelper.StyleFlushSegment(BatMode_60, BatT_60, BatD_60, !unknown && b.HealthMode == BatteryHealthMode.Healthy60, light);
        FlushStripHelper.StyleFlushSegment(BatMode_Custom, BatT_Custom, BatD_Custom, !unknown && b.HealthMode == BatteryHealthMode.Custom, light);
        UpdateBatModeRail(animate: _hasShown);

        if (!_sliderCommitter.IsEditingOrSyncing)
        {
            BatUpSlider.Value = Math.Clamp(b.ChargeUpLimitPercent, 50, 100);
            BatUpText.Text = $"{b.ChargeUpLimitPercent}%";
            BatCapCustom.Text = $"{b.ChargeUpLimitPercent}%";
            BatDownSlider.Value = Math.Clamp(b.ChargeDownLimitPercent, 40, 95);
            BatDownText.Text = $"{b.ChargeDownLimitPercent}%";
        }

        RefreshTelemetry(st.Telemetry);
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot tel)
    {
        bool light = _vm.IsLightTheme;
        var green = ThemeBrushHelper.GetColor("AccentGreenBrush", light);
        var sky = ThemeBrushHelper.GetColor("AccentSkyBrush", light);

        HeroBatteryRing.IsLightTheme = light;
        HeroBatteryRing.SetGauge(tel.BatteryPercent / 100.0, $"{tel.BatteryPercent}%", _vm.EffectiveOnBattery ? "电池放电" : "电源供电中", _vm.EffectiveOnBattery ? sky : green, 108);

        bool showAlert = tel.BatteryAbnormal || tel.BatteryDesignWh <= 0;
        BatAlertBadge.Visibility = showAlert ? Visibility.Visible : Visibility.Collapsed;
        if (showAlert)
        {
            var brush = ThemeBrushHelper.Get(tel.BatteryAbnormal ? "AccentRoseBrush" : "AccentAmberBrush", light);
            BatAlertIcon.Foreground = brush;
            BatHealthStatusTag.Foreground = brush;
            BatHealthStatusTag.Text = tel.BatteryAbnormal ? "建议检查电池" : "未检测到电池";
        }
        BatHealthBig.Text = tel.BatteryHealthPercent > 0 ? $"{tel.BatteryHealthPercent:0}%" : "—";
        BatCyclesBig.Text = tel.BatteryDesignWh > 0 ? $"{tel.BatteryCycleCount} 次" : "—";
        BatTempBig.Text = tel.BatteryTempC > 0 ? $"{tel.BatteryTempC:0.0} °C" : "—";
        BatVoltBig.Text = tel.BatteryVoltageV > 0 ? $"{tel.BatteryVoltageV:0.00} V" : "—";
        BatPowerBig.Text = tel.BatteryDesignWh > 0 ? $"{tel.BatteryPowerWatts:0.0} W" : "—";
        BatCapBig.Text = tel.BatteryDesignWh > 0 ? $"{tel.BatteryFullChargeWh:0.0} / {tel.BatteryDesignWh:0.0} Wh" : "—";
    }

    public void OnThemeChanged(bool isLightTheme)
    {
        HeroBatteryRing.IsLightTheme = isLightTheme;
        RefreshFromState(_vm.State);
    }

    private void UpdateBatModeRail(bool animate)
    {
        int idx = _vm.State.Battery.ReadStatus == HardwareItemStatus.UnavailableRetryable
            ? -1
            : _vm.State.Battery.HealthMode switch
            {
                BatteryHealthMode.Performance100 => 0,
                BatteryHealthMode.Balanced80 => 1,
                BatteryHealthMode.Healthy60 => 2,
                _ => 3
            };
        FlushStripHelper.UpdateSlidingIndicator(BatModeStrip, BatModeRail, idx, 4, animate);
    }

    private async void BatRetryRead_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RetrySyncHardwareAsync();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void BatMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<BatteryHealthMode>(tag, out var mode))
        {
            _sliderCommitter.CancelPending();
            var next = mode switch
            {
                BatteryHealthMode.Performance100 => new BatterySettings { HealthMode = mode, ChargeUpLimitPercent = 100, ChargeDownLimitPercent = 95 },
                BatteryHealthMode.Balanced80     => new BatterySettings { HealthMode = mode, ChargeUpLimitPercent = 80, ChargeDownLimitPercent = 70 },
                BatteryHealthMode.Healthy60      => new BatterySettings { HealthMode = mode, ChargeUpLimitPercent = 60, ChargeDownLimitPercent = 50 },
                _                                => _vm.State.Battery with { HealthMode = BatteryHealthMode.Custom }
            };
            Control[] batBtns = { BatMode_100, BatMode_80, BatMode_60, BatMode_Custom };
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                batBtns,
                () => _vm.UpdateBatteryAsync(next),
                shimmerRail: BatModeRail,
                onDelayedBusyStart: () => SetBatSyncBusy(true),
                onDelayedBusyEnd: () => SetBatSyncBusy(false));
        }
    }

    private void BatSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        int up = (int)BatUpSlider.Value;
        int dn = Math.Max(40, Math.Min((int)BatDownSlider.Value, up - 5));
        BatUpText.Text = $"{up}%";
        BatCapCustom.Text = $"{up}%";
        BatDownText.Text = $"{dn}%";
        _sliderCommitter.Schedule();
    }

    private async Task CommitBatterySlidersAsync()
    {
        int up = (int)BatUpSlider.Value;
        int dn = Math.Max(40, Math.Min((int)BatDownSlider.Value, up - 5));
        await _vm.UpdateBatteryAsync(new BatterySettings
        {
            HealthMode = BatteryHealthMode.Custom,
            ChargeUpLimitPercent = up,
            ChargeDownLimitPercent = dn
        });
    }
}

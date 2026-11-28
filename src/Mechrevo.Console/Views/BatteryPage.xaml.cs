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
    private bool _suppress = true;
    private bool _hasShown;

    public BatteryPage(MainViewModel vm, Action<string> navigate)
    {
        _vm = vm;
        _navigate = navigate;
        InitializeComponent();

        BezierMotionSystem.AttachFlatButtonMotion(BackBtn, BackIco, hoverNudgeX: -3f, hoverNudgeY: 0f);
        BatModeStrip.SizeChanged += (_, _) => UpdateBatModeRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            if (_hasShown)
                BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandHero, BandStrategies });
            _hasShown = true;
        };
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var b = st.Battery;

        FlushStripHelper.StyleFlushSegment(BatMode_100, BatT_100, BatD_100, b.HealthMode == BatteryHealthMode.Performance100, light);
        FlushStripHelper.StyleFlushSegment(BatMode_80, BatT_80, BatD_80, b.HealthMode == BatteryHealthMode.Balanced80, light);
        FlushStripHelper.StyleFlushSegment(BatMode_60, BatT_60, BatD_60, b.HealthMode == BatteryHealthMode.Healthy60, light);
        FlushStripHelper.StyleFlushSegment(BatMode_Custom, BatT_Custom, BatD_Custom, b.HealthMode == BatteryHealthMode.Custom, light);
        UpdateBatModeRail(animate: _hasShown);

        BatUpSlider.Value = Math.Clamp(b.ChargeUpLimitPercent, 50, 100);
        BatUpText.Text = $"{b.ChargeUpLimitPercent}%";
        BatDownSlider.Value = Math.Clamp(b.ChargeDownLimitPercent, 40, 95);
        BatDownText.Text = $"{b.ChargeDownLimitPercent}%";

        RefreshTelemetry(st.Telemetry);
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot tel)
    {
        bool light = _vm.IsLightTheme;
        var green = ThemeBrushHelper.GetColor("AccentGreenBrush", light);
        var amber = ThemeBrushHelper.GetColor("AccentAmberBrush", light);

        HeroBatteryRing.IsLightTheme = light;
        HeroBatteryRing.SetGauge(tel.BatteryPercent / 100.0, $"{tel.BatteryPercent}%", _vm.EffectiveOnBattery ? "电池放电" : "电源供电中", _vm.EffectiveOnBattery ? amber : green, 108);

        BatHealthStatusTag.Text = tel.BatteryAbnormal ? "建议检查电池状态" : "电池状态健康";
        BatHealthBig.Text = $"{tel.BatteryHealthPercent:0}%";
        BatCyclesBig.Text = $"{tel.BatteryCycleCount} 次";
        BatTempBig.Text = $"{tel.BatteryTempC:0.0} °C";
        BatVoltBig.Text = $"{tel.BatteryVoltageV:0.00} V";
        BatPowerBig.Text = $"{tel.BatteryPowerWatts:0.0} W";
        BatCapBig.Text = $"{tel.BatteryFullChargeWh:0.0} / {tel.BatteryDesignWh:0.0} Wh";
    }

    public void OnThemeChanged(bool isLightTheme)
    {
        HeroBatteryRing.IsLightTheme = isLightTheme;
        RefreshFromState(_vm.State);
    }

    private void UpdateBatModeRail(bool animate)
    {
        int idx = _vm.State.Battery.HealthMode switch
        {
            BatteryHealthMode.Performance100 => 0,
            BatteryHealthMode.Balanced80 => 1,
            BatteryHealthMode.Healthy60 => 2,
            _ => 3
        };
        FlushStripHelper.UpdateSlidingIndicator(BatModeStrip, BatModeRail, idx, 4, animate);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void BatMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<BatteryHealthMode>(tag, out var mode))
        {
            var next = mode switch
            {
                BatteryHealthMode.Performance100 => new BatterySettings { HealthMode = mode, ChargeUpLimitPercent = 100, ChargeDownLimitPercent = 95 },
                BatteryHealthMode.Balanced80     => new BatterySettings { HealthMode = mode, ChargeUpLimitPercent = 80, ChargeDownLimitPercent = 70 },
                BatteryHealthMode.Healthy60      => new BatterySettings { HealthMode = mode, ChargeUpLimitPercent = 60, ChargeDownLimitPercent = 50 },
                _                                => _vm.State.Battery with { HealthMode = BatteryHealthMode.Custom }
            };
            await _vm.UpdateBatteryAsync(next);
        }
    }

    private async void BatSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        int up = (int)BatUpSlider.Value;
        int dn = Math.Min((int)BatDownSlider.Value, up - 5);
        await _vm.UpdateBatteryAsync(new BatterySettings { HealthMode = BatteryHealthMode.Custom, ChargeUpLimitPercent = up, ChargeDownLimitPercent = Math.Max(40, dn) });
    }
}

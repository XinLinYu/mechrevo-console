using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mechrevo.Console.Views;

public sealed partial class LightingPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private bool _suppress = true;
    private bool _hasShown;

    public LightingPage(MainViewModel vm, Action<string> navigate)
    {
        _vm = vm;
        _navigate = navigate;
        InitializeComponent();

        BezierMotionSystem.AttachFlatButtonMotion(BackBtn, BackIco, hoverNudgeX: -3f, hoverNudgeY: 0f);
        foreach (var b in new[] { LSw1, LSw2, LSw3, LSw4, LSw5, LSw6, LSw7, LSw8 })
            BezierMotionSystem.AttachFlatButtonMotion(b, pressScale: 0.90f);

        EffStrip.SizeChanged += (_, _) => UpdateEffectRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            if (_hasShown)
                BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandStage, BandControls });
            _hasShown = true;
        };
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var l = st.Lighting;

        RgbPowerSwitch.IsLightTheme = light;
        RgbPowerSwitch.SetStateSilently(l.PowerOn);
        SleepAutoOffSwitch.IsLightTheme = light;
        SleepAutoOffSwitch.SetStateSilently(st.Preferences.SleepAutoOffBacklightEnabled);

        FullKeyboardCanvas.IsLightTheme = light;
        FullKeyboardCanvas.UpdateLighting(l, _vm.EffectiveOnBattery);

        FlushStripHelper.StyleFlushSegment(EffStaticBtn, EffT_Static, null, l.Effect == KeyboardEffectMode.Static, light);
        FlushStripHelper.StyleFlushSegment(EffBreathBtn, EffT_Breath, null, l.Effect == KeyboardEffectMode.Breathing, light);
        FlushStripHelper.StyleFlushSegment(EffRainbowBtn, EffT_Rainbow, null, l.Effect == KeyboardEffectMode.Rainbow, light);
        FlushStripHelper.StyleFlushSegment(EffManualBtn, EffT_Manual, null, l.Effect == KeyboardEffectMode.ManualCycle, light);
        UpdateEffectRail(animate: _hasShown);

        string effCn = l.Effect switch
        {
            KeyboardEffectMode.Breathing => "呼吸",
            KeyboardEffectMode.Rainbow => "彩虹流光",
            KeyboardEffectMode.ManualCycle => "定时轮播",
            _ => "常亮"
        };
        FullLightStatus.Text = l.PowerOn ? $"{effCn} · 实时同步" : "背光已关闭";

        RSlider.Value = l.Red; RValText.Text = l.Red.ToString();
        GSlider.Value = l.Green; GValText.Text = l.Green.ToString();
        BSlider.Value = l.Blue; BValText.Text = l.Blue.ToString();

        string hexNow = $"#{l.Red:X2}{l.Green:X2}{l.Blue:X2}";
        FullHexLbl.Text = hexNow;
        var ringFocus = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var ringOff = new SolidColorBrush(Colors.Transparent);
        foreach (var sw in new[] { LSw1, LSw2, LSw3, LSw4, LSw5, LSw6, LSw7, LSw8 })
            sw.BorderBrush = string.Equals(sw.Tag?.ToString(), hexNow, StringComparison.OrdinalIgnoreCase) ? ringFocus : ringOff;

        AcBrightSlider.Value = l.AcBrightnessLevel; AcBrightText.Text = $"{l.AcBrightnessLevel * 25}% ({l.AcBrightnessLevel} 级)";
        DcBrightSlider.Value = l.DcBrightnessLevel; DcBrightText.Text = $"{l.DcBrightnessLevel * 25}% ({l.DcBrightnessLevel} 级)";
        IntervalSlider.Value = Math.Clamp(l.ManualIntervalSeconds, 1, 15); IntervalText.Text = $"每 {l.ManualIntervalSeconds} 秒切换";

        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot telemetry) { }

    public void OnThemeChanged(bool isLightTheme)
    {
        FullKeyboardCanvas.IsLightTheme = isLightTheme;
        RgbPowerSwitch.IsLightTheme = isLightTheme;
        SleepAutoOffSwitch.IsLightTheme = isLightTheme;
        RefreshFromState(_vm.State);
    }

    private void UpdateEffectRail(bool animate)
    {
        int idx = _vm.State.Lighting.Effect switch
        {
            KeyboardEffectMode.Breathing => 1,
            KeyboardEffectMode.Rainbow => 2,
            KeyboardEffectMode.ManualCycle => 3,
            _ => 0
        };
        FlushStripHelper.UpdateSlidingIndicator(EffStrip, EffRail, idx, 4, animate);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void RgbPowerSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await _vm.UpdateLightingAsync(_vm.State.Lighting with { PowerOn = RgbPowerSwitch.IsOn });
    }

    private async void EffectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s } && Enum.TryParse<KeyboardEffectMode>(s, out var mode))
            await _vm.UpdateLightingAsync(_vm.State.Lighting with { PowerOn = true, Effect = mode });
    }

    private async void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex })
        {
            hex = hex.TrimStart('#');
            byte r = Convert.ToByte(hex[..2], 16), g = Convert.ToByte(hex[2..4], 16), b = Convert.ToByte(hex[4..6], 16);
            await _vm.UpdateLightingAsync(_vm.State.Lighting with { PowerOn = true, Effect = KeyboardEffectMode.Static, Red = r, Green = g, Blue = b });
        }
    }

    private async void RgbSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        await _vm.UpdateLightingAsync(_vm.State.Lighting with
        {
            PowerOn = true,
            Effect = KeyboardEffectMode.Static,
            Red = (byte)RSlider.Value,
            Green = (byte)GSlider.Value,
            Blue = (byte)BSlider.Value
        });
    }

    private async void BrightSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        await _vm.UpdateLightingAsync(_vm.State.Lighting with
        {
            AcBrightnessLevel = (int)AcBrightSlider.Value,
            DcBrightnessLevel = (int)DcBrightSlider.Value,
            ManualIntervalSeconds = (int)IntervalSlider.Value
        });
    }

    private async void SleepAutoOffSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool on = SleepAutoOffSwitch.IsOn;
        await _vm.UpdatePreferencesAsync(_vm.State.Preferences with { SleepAutoOffBacklightEnabled = on }, new HardwareOsdEvent
        {
            Title = on ? "合盖自动熄灯已开启" : "合盖自动熄灯已关闭",
            Subtitle = on ? "睡眠或合盖时将自动关闭键盘背光" : "睡眠期间保持当前键盘灯光状态"
        });
    }
}

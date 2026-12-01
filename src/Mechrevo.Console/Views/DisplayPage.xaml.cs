using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mechrevo.Console.Views;

public sealed partial class DisplayPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly CoalescedHardwareCommitter _sliderCommitter;
    private bool _suppress = true;
    private bool _hasShown;

    public DisplayPage(MainViewModel vm, Action<string> navigate)
    {
        _vm = vm;
        _navigate = navigate;
        InitializeComponent();

        _sliderCommitter = new CoalescedHardwareCommitter(
            DispatcherQueue,
            CommitDisplaySlidersAsync,
            onSyncVisualChanged: SetDisplaySyncBusy,
            debounceMs: 140);

        BezierMotionSystem.AttachFlatButtonMotion(ResetColorBtn);
        PresetStrip.SizeChanged += (_, _) => UpdatePresetRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandBanner, PresetStrip, BandBottom });
            _hasShown = true;
        };
    }

    private void SetDisplaySyncBusy(bool busy)
    {
        if (busy)
        {
            DisplaySyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(DisplaySyncSpin);
        }
        else
        {
            BezierMotionSystem.StopSpinnerRotation(DisplaySyncSpin);
            DisplaySyncBadge.Visibility = Visibility.Collapsed;
        }
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var d = st.Display;

        ColorFeatureSwitch.IsLightTheme = light;
        ColorFeatureSwitch.SetStateSilently(d.ColorFeatureEnabled);

        string presetCn = d.Preset switch
        {
            DisplayPresetMode.Vibrant => "鲜艳",
            DisplayPresetMode.Internet => "网页阅读",
            DisplayPresetMode.Video => "影音视频",
            DisplayPresetMode.LowBlue => "护眼低蓝光",
            DisplayPresetMode.Cinema => "影院",
            DisplayPresetMode.Photo => "摄影修图",
            DisplayPresetMode.Custom => "自定义",
            _ => "标准"
        };
        string modeTitle = d.FactoryCalibrationActive ? "出厂校色 · ICC" : presetCn;
        string panelSummary = !string.IsNullOrWhiteSpace(st.Capabilities.DisplaySummary)
            ? st.Capabilities.DisplaySummary
            : "sRGB / 硬件伽马曲线";
        ColorCalibrationCanvas.IsLightTheme = light;
        ColorCalibrationCanvas.SetCalibration(
            modeTitle,
            panelSummary,
            d.ColorTempKelvin,
            d.Vibrance,
            d.Contrast,
            d.Gamma,
            d.RedGain,
            d.GreenGain,
            d.BlueGain,
            d.ColorFeatureEnabled);

        (Button Btn, TextBlock Lbl, DisplayPresetMode Mode)[] presets =
        {
            (PreStandard, PreT_Standard, DisplayPresetMode.Standard),
            (PreVibrant, PreT_Vibrant, DisplayPresetMode.Vibrant),
            (PreInternet, PreT_Internet, DisplayPresetMode.Internet),
            (PreVideo, PreT_Video, DisplayPresetMode.Video),
            (PreLowBlue, PreT_LowBlue, DisplayPresetMode.LowBlue),
            (PreCinema, PreT_Cinema, DisplayPresetMode.Cinema),
            (PrePhoto, PreT_Photo, DisplayPresetMode.Photo)
        };
        foreach (var (b, l, m) in presets)
            FlushStripHelper.StyleFlushSegment(b, l, null, d.Preset == m && !d.FactoryCalibrationActive, light);
        UpdatePresetRail(animate: _hasShown);

        if (!_sliderCommitter.IsEditingOrSyncing)
        {
            KelvinSlider.Value = Math.Clamp(d.ColorTempKelvin, 4000, 9500);
            KelvinText.Text = $"{d.ColorTempKelvin} K";
            VibranceSlider.Value = Math.Clamp(d.Vibrance, 0.6, 1.6);
            VibranceText.Text = $"{(int)Math.Round(d.Vibrance * 100)}%";
            ContrastSlider.Value = Math.Clamp(d.Contrast, 0.7, 1.4);
            ContrastText.Text = $"{(int)Math.Round(d.Contrast * 100)}%";
            GammaSlider.Value = Math.Clamp(d.Gamma, 0.7, 1.5);
            GammaText.Text = $"{d.Gamma:0.00}";

            RedGainSlider.Value = Math.Clamp(d.RedGain, 70, 180);
            RedGainText.Text = $"{(int)Math.Round(d.RedGain / 1.28)}%";
            GreenGainSlider.Value = Math.Clamp(d.GreenGain, 70, 180);
            GreenGainText.Text = $"{(int)Math.Round(d.GreenGain / 1.28)}%";
            BlueGainSlider.Value = Math.Clamp(d.BlueGain, 70, 180);
            BlueGainText.Text = $"{(int)Math.Round(d.BlueGain / 1.28)}%";
        }

        RebuildIccList(d.AvailableIccProfiles, d.FactoryCalibrationActive ? d.ActiveIccProfile : "", light);
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot telemetry) { }

    public void OnThemeChanged(bool isLightTheme)
    {
        ColorFeatureSwitch.IsLightTheme = isLightTheme;
        ColorCalibrationCanvas.IsLightTheme = isLightTheme;
        RefreshFromState(_vm.State);
    }

    private void UpdatePresetRail(bool animate)
    {
        var d = _vm.State.Display;
        int idx = d.FactoryCalibrationActive ? -1 : d.Preset switch
        {
            DisplayPresetMode.Standard => 0,
            DisplayPresetMode.Vibrant => 1,
            DisplayPresetMode.Internet => 2,
            DisplayPresetMode.Video => 3,
            DisplayPresetMode.LowBlue => 4,
            DisplayPresetMode.Cinema => 5,
            DisplayPresetMode.Photo => 6,
            _ => -1
        };
        FlushStripHelper.UpdateSlidingIndicator(PresetStrip, PresetRail, idx, 7, animate);
    }

    private void RebuildIccList(List<string> files, string active, bool light)
    {
        IccProfilesGrid.Children.Clear();
        IccProfilesGrid.RowDefinitions.Clear();

        string panelHwId = _vm.State.Capabilities.PanelHardwareId;
        string panelLabel = string.IsNullOrWhiteSpace(panelHwId) ? "本机内置屏幕" : $"本机屏幕 ({panelHwId})";

        if (files.Count == 0)
        {
            IccProfilesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var emptyText = new TextBlock
            {
                Text = $"未在本机原厂校色目录或系统色彩目录检测到适用于{panelLabel}的出厂校色文件。",
                FontSize = 12.5,
                Foreground = ThemeBrushHelper.Get("TextMutedBrush", light),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(24)
            };
            IccProfilesGrid.Children.Add(emptyText);
            return;
        }

        bool IsFactoryPanelProfile(string file) =>
            !file.StartsWith("sRGB", StringComparison.OrdinalIgnoreCase);

        var items = files.Take(4).Select((f, idx) => (
            File: f,
            Title: IsFactoryPanelProfile(f)
                ? (idx == 0 ? $"原厂屏幕校色方案 ({f})" : $"出厂校色档案 ({f})")
                : $"系统标准色域 ({f})",
            Desc: IsFactoryPanelProfile(f)
                ? $"面向{panelLabel}的出厂逐台校色文件 · 精准还原真实色域"
                : "Windows 系统标准 sRGB 色彩配置文件"
        )).ToList();

        for (int i = 0; i < items.Count; i++)
        {
            IccProfilesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var item = items[i];
            bool isAct = (!string.IsNullOrEmpty(item.File) && string.Equals(item.File, active, StringComparison.OrdinalIgnoreCase))
                         || (string.IsNullOrEmpty(active) && i == 0 && _vm.State.Display.FactoryCalibrationActive);

            var row = new Grid
            {
                MinHeight = 68,
                Padding = new Thickness(24, 14, 24, 14),
                Background = isAct ? ThemeBrushHelper.Get("AccentTealWashBrush", light) : new SolidColorBrush(Colors.Transparent),
                BorderBrush = ThemeBrushHelper.Get("HairlineBrush", light),
                BorderThickness = new Thickness(0, 0, 0, 1)
            };

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
            stack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrushHelper.Get(isAct ? "AccentTealBrush" : "TextPrimaryBrush", light)
            });
            stack.Children.Add(new TextBlock
            {
                Text = item.Desc,
                FontSize = 12,
                Foreground = ThemeBrushHelper.Get("TextMutedBrush", light)
            });
            row.Children.Add(stack);

            var btn = new Button
            {
                Content = isAct ? "使用中" : "应用",
                Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Background = isAct ? ThemeBrushHelper.Get("AccentTealWashStrongBrush", light) : new SolidColorBrush(Colors.Transparent),
                BorderBrush = ThemeBrushHelper.Get(isAct ? "AccentTealBrush" : "HairlineStrongBrush", light),
                Foreground = ThemeBrushHelper.Get(isAct ? "AccentTealBrush" : "TextPrimaryBrush", light)
            };
            BezierMotionSystem.AttachFlatButtonMotion(btn);
            string targetFile = item.File;
            btn.Click += async (_, _) =>
            {
                if (!string.IsNullOrEmpty(targetFile))
                {
                    await UiAsyncHelper.RunBusyControlsAsync(
                        DispatcherQueue,
                        new Control[] { btn },
                        () => _vm.ApplyIccProfileAsync(targetFile),
                        onDelayedBusyStart: () => SetDisplaySyncBusy(true),
                        onDelayedBusyEnd: () => SetDisplaySyncBusy(false));
                }
                else
                {
                    _vm.TriggerOsd(new HardwareOsdEvent { Title = "色彩方案已应用", Subtitle = item.Title });
                }
            };
            row.Children.Add(btn);

            Grid.SetRow(row, i);
            IccProfilesGrid.Children.Add(row);
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void ColorFeatureSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { ColorFeatureSwitch },
            () => _vm.UpdateDisplayAsync(_vm.State.Display with { ColorFeatureEnabled = ColorFeatureSwitch.IsOn }),
            onDelayedBusyStart: () => SetDisplaySyncBusy(true),
            onDelayedBusyEnd: () => SetDisplaySyncBusy(false));
    }

    private async void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s } && Enum.TryParse<DisplayPresetMode>(s, out var mode))
        {
            _sliderCommitter.CancelPending();
            var preset = DisplayColorEngine.CreatePreset(mode, _vm.State.Display) with { ColorFeatureEnabled = true };
            Control[] presetBtns = { PreStandard, PreVibrant, PreInternet, PreVideo, PreLowBlue, PreCinema, PrePhoto };
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                presetBtns,
                () => _vm.UpdateDisplayAsync(preset),
                shimmerRail: PresetRail,
                onDelayedBusyStart: () => SetDisplaySyncBusy(true),
                onDelayedBusyEnd: () => SetDisplaySyncBusy(false));
        }
    }

    private void DisplaySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        int kelvin = (int)KelvinSlider.Value;
        double vibrance = Math.Round(VibranceSlider.Value, 2);
        double contrast = Math.Round(ContrastSlider.Value, 2);
        double gamma = Math.Round(GammaSlider.Value, 2);
        double rGain = RedGainSlider.Value;
        double gGain = GreenGainSlider.Value;
        double bGain = BlueGainSlider.Value;

        KelvinText.Text = $"{kelvin} K";
        VibranceText.Text = $"{(int)Math.Round(vibrance * 100)}%";
        ContrastText.Text = $"{(int)Math.Round(contrast * 100)}%";
        GammaText.Text = $"{gamma:0.00}";
        RedGainText.Text = $"{(int)Math.Round(rGain / 1.28)}%";
        GreenGainText.Text = $"{(int)Math.Round(gGain / 1.28)}%";
        BlueGainText.Text = $"{(int)Math.Round(bGain / 1.28)}%";

        string panelSummary = !string.IsNullOrWhiteSpace(_vm.State.Capabilities.DisplaySummary)
            ? _vm.State.Capabilities.DisplaySummary
            : "sRGB / 硬件伽马曲线";
        ColorCalibrationCanvas.SetCalibration("自定义", panelSummary, kelvin, vibrance, contrast, gamma, rGain, gGain, bGain, featureEnabled: true);
        _sliderCommitter.Schedule();
    }

    private async Task CommitDisplaySlidersAsync()
    {
        var next = _vm.State.Display with
        {
            ColorFeatureEnabled = true,
            Preset = DisplayPresetMode.Custom,
            ColorTempKelvin = (int)KelvinSlider.Value,
            Vibrance = Math.Round(VibranceSlider.Value, 2),
            Gamma = Math.Round(GammaSlider.Value, 2),
            Contrast = Math.Round(ContrastSlider.Value, 2),
            RedGain = RedGainSlider.Value,
            GreenGain = GreenGainSlider.Value,
            BlueGain = BlueGainSlider.Value
        };
        await _vm.UpdateDisplayAsync(next);
    }

    private async void ResetColor_Click(object sender, RoutedEventArgs e)
    {
        _sliderCommitter.CancelPending();
        BezierMotionSystem.TriggerIconImpulse(ResetColorIco, scalePeak: 1.15f);
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { ResetColorBtn },
            () => _vm.ResetDisplayColorAsync(),
            iconToSpin: ResetColorIco);
    }
}

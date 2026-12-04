using System.Diagnostics;
using Mechrevo.Console.Services;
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
    private readonly CoalescedHardwareCommitter _brightnessCommitter;
    private PrimaryDisplayModeInfo _displayMode = new(0, 0, 0, Array.Empty<int>());
    private int _sandboxRefreshHz = 240;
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

        _brightnessCommitter = new CoalescedHardwareCommitter(
            DispatcherQueue,
            CommitBrightnessAsync,
            onSyncVisualChanged: SetDisplaySyncBusy,
            debounceMs: 180);

        BezierMotionSystem.AttachFlatButtonMotion(ResetColorBtn);
        PresetStrip.SizeChanged += (_, _) => UpdatePresetRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshDisplayModeInfo();
            RefreshFromState(_vm.State);
            BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandBanner, PresetStrip, BandBottom });
            _hasShown = true;
        };
    }

    private void RefreshDisplayModeInfo()
    {
        if (SandboxRuntime.IsSandbox)
        {
            _displayMode = new PrimaryDisplayModeInfo(2560, 1600, _sandboxRefreshHz, new[] { 240, 120, 60 });
            return;
        }
        _displayMode = DisplayColorEngine.QueryPrimaryDisplayMode();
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

        if (_displayMode.CurrentRefreshHz == 0)
            RefreshDisplayModeInfo();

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

        bool brightUnsupported = st.General.BrightnessStatus == HardwareItemStatus.Unsupported;
        bool brightRetryable = st.General.BrightnessStatus == HardwareItemStatus.UnavailableRetryable;
        DispBrightnessSlider.IsEnabled = !brightUnsupported;
        DispBrightnessSlider.Opacity = brightUnsupported ? 0.45 : 1.0;
        if (!_brightnessCommitter.IsEditingOrSyncing)
        {
            int bri = Math.Clamp(st.General.ScreenBrightnessPercent, 10, 100);
            DispBrightnessSlider.Value = bri;
            DispBrightnessText.Text = brightUnsupported ? "当前机型不支持" : (brightRetryable ? "暂未获取" : $"{bri}%");
        }

        RebuildIccList(d.AvailableIccProfiles, d.FactoryCalibrationActive ? d.ActiveIccProfile : "", light);
        RenderDisplayControlPanel(st, light);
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

    private void RenderDisplayControlPanel(ConsoleFullState st, bool light)
    {
        string resPart = _displayMode.Width > 0
            ? $"{_displayMode.Width}×{_displayMode.Height}"
            : (!string.IsNullOrWhiteSpace(st.Capabilities.DisplaySummary) ? st.Capabilities.DisplaySummary : "—");
        string hzPart = _displayMode.CurrentRefreshHz > 0 ? $"{_displayMode.CurrentRefreshHz}Hz" : "";
        DisplayModeMetaText.Text = string.IsNullOrEmpty(hzPart) ? resPart : $"{resPart} · {hzPart}";

        string panelId = st.Capabilities.PanelHardwareId;
        PanelSpecText.Text = string.IsNullOrWhiteSpace(panelId) ? resPart : $"{panelId} · {resPart}";

        bool viewOnly = st.General.MuxStatus == HardwareItemStatus.ViewOnly;
        string gpuTag = st.General.CurrentMuxMode switch
        {
            MuxDisplayMode.DiscreteOnly => string.IsNullOrWhiteSpace(st.Capabilities.DGpuName)
                ? (viewOnly ? "独显直连 · 仅可查看" : "独显直连")
                : (viewOnly ? $"独显直连 · {CompactGpuName(st.Capabilities.DGpuName)}（仅可查看）" : $"独显直连 · {CompactGpuName(st.Capabilities.DGpuName)}"),
            MuxDisplayMode.HybridDynamic => viewOnly ? "混合输出 · iGPU + dGPU（仅可查看）" : "混合输出 · iGPU + dGPU",
            _ => st.General.MuxStatus == HardwareItemStatus.Unsupported ? "当前机型不支持" : "暂未获取"
        };
        DisplayGpuRouteText.Text = gpuTag;

        RefreshRatesPanel.Children.Clear();
        var rates = _displayMode.SupportedRefreshRatesHz;
        if (rates.Count == 0)
        {
            RefreshRatesPanel.Children.Add(new TextBlock
            {
                Text = "当前屏幕仅单一刷新率",
                FontSize = 12,
                Foreground = ThemeBrushHelper.Get("TextMutedBrush", light),
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        var actBg = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var normBorder = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        foreach (int hz in rates.Take(5))
        {
            bool active = hz == _displayMode.CurrentRefreshHz;
            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                Background = active ? actBg : transparent,
                BorderBrush = active ? actFg : normBorder,
                Foreground = active ? actFg : normFg,
                Content = new TextBlock
                {
                    Text = $"{hz}Hz",
                    FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                    FontSize = 12,
                    FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = active ? actFg : normFg,
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            BezierMotionSystem.AttachFlatButtonMotion(btn);
            int targetHz = hz;
            btn.Click += async (_, _) => await SwitchRefreshRateAsync(targetHz, btn);
            RefreshRatesPanel.Children.Add(btn);
        }
    }

    private static string CompactGpuName(string raw)
    {
        string s = raw
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        return string.IsNullOrEmpty(s) ? raw : s;
    }

    private async Task SwitchRefreshRateAsync(int targetHz, Button sourceBtn)
    {
        if (targetHz == _displayMode.CurrentRefreshHz) return;

        if (SandboxRuntime.IsSandbox)
        {
            _sandboxRefreshHz = targetHz;
            RefreshDisplayModeInfo();
            _vm.UpdateDisplaySummaryLocally($"{_displayMode.Width}×{_displayMode.Height} · {targetHz}Hz");
            _vm.TriggerOsd(new HardwareOsdEvent { Title = $"已切换至 {targetHz}Hz", Subtitle = "测试模式模拟屏幕刷新率切换", AccentHex = "#14B8A6" });
            return;
        }

        string err = "";
        bool ok = false;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { sourceBtn },
            () => Task.Run(() => ok = DisplayColorEngine.TrySetPrimaryRefreshRate(targetHz, out err)),
            onDelayedBusyStart: () => SetDisplaySyncBusy(true),
            onDelayedBusyEnd: () => SetDisplaySyncBusy(false));

        RefreshDisplayModeInfo();
        if (ok)
        {
            string summary = _displayMode.Width > 0
                ? $"{_displayMode.Width}×{_displayMode.Height} · {_displayMode.CurrentRefreshHz}Hz"
                : $"{targetHz}Hz";
            _vm.UpdateDisplaySummaryLocally(summary);
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = $"刷新率已切换至 {_displayMode.CurrentRefreshHz}Hz",
                Subtitle = "本机内置屏幕刷新率已生效",
                AccentHex = "#14B8A6"
            });
        }
        else
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "刷新率切换失败",
                Subtitle = string.IsNullOrWhiteSpace(err) ? $"系统拒绝应用 {targetHz}Hz" : err,
                AccentHex = "#F43F5E"
            });
            RenderDisplayControlPanel(_vm.State, _vm.IsLightTheme);
        }
    }

    private void RebuildIccList(List<string> files, string active, bool light)
    {
        IccProfilesGrid.Children.Clear();
        IccProfilesGrid.RowDefinitions.Clear();
        IccCountText.Text = files.Count > 0 ? $"{Math.Min(files.Count, 4)} 个方案" : "无可用方案";

        string panelHwId = _vm.State.Capabilities.PanelHardwareId;
        string panelLabel = string.IsNullOrWhiteSpace(panelHwId) ? "本机内置屏幕" : $"本机屏幕 ({panelHwId})";

        if (files.Count == 0)
        {
            IccProfilesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var emptyText = new TextBlock
            {
                Text = $"未检测到适用于{panelLabel}的出厂校色文件",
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
                ? $"面向{panelLabel}的出厂逐台校色文件"
                : "Windows 系统标准 sRGB 色彩配置文件"
        )).ToList();

        for (int i = 0; i < items.Count; i++)
        {
            // Evenly fill the ICC band so 1-4 profiles leave zero dead vertical gap
            IccProfilesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var item = items[i];
            bool isAct = (!string.IsNullOrEmpty(item.File) && string.Equals(item.File, active, StringComparison.OrdinalIgnoreCase))
                         || (string.IsNullOrEmpty(active) && i == 0 && _vm.State.Display.FactoryCalibrationActive);
            bool isLast = i == items.Count - 1;

            var row = new Grid
            {
                MinHeight = 58,
                Padding = new Thickness(24, 10, 24, 10),
                Background = isAct ? ThemeBrushHelper.Get("AccentTealWashBrush", light) : new SolidColorBrush(Colors.Transparent),
                BorderBrush = ThemeBrushHelper.Get("HairlineBrush", light),
                BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3, Margin = new Thickness(0, 0, 12, 0) };
            stack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrushHelper.Get(isAct ? "AccentTealBrush" : "TextPrimaryBrush", light),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = item.Desc,
                FontSize = 11.5,
                Foreground = ThemeBrushHelper.Get("TextMutedBrush", light),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(stack, 0);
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
            Grid.SetColumn(btn, 1);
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

    private void DispBrightnessSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        int val = (int)DispBrightnessSlider.Value;
        DispBrightnessText.Text = $"{val}%";
        _brightnessCommitter.Schedule();
    }

    private async Task CommitBrightnessAsync()
    {
        int val = (int)DispBrightnessSlider.Value;
        await _vm.PatchGeneralAsync(new GeneralSettingsPatch { ScreenBrightnessPercent = val });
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

    private void OpenWinDisplay_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true }); } catch { }
    }

    private void OpenColorMgmt_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("colorcpl.exe") { UseShellExecute = true }); } catch { }
    }
}

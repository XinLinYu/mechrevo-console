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

public sealed partial class PerformancePage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly CoalescedHardwareCommitter _sliderCommitter;
    private readonly CoalescedHardwareCommitter _fanCurveCommitter;
    private FanCurveTable? _pendingFanCurve;
    private bool _suppress = true;
    private bool _hasShown;
    private bool _headerSyncBusy;

    public PerformancePage(MainViewModel vm, Action<string> navigate)
    {
        _vm = vm;
        _navigate = navigate;
        InitializeComponent();

        _sliderCommitter = new CoalescedHardwareCommitter(
            DispatcherQueue,
            CommitSlidersAsync,
            onSyncVisualChanged: busy => SetHeaderSyncBusy(busy, "同步功耗与显卡参数中"),
            debounceMs: 180);

        _fanCurveCommitter = new CoalescedHardwareCommitter(
            DispatcherQueue,
            CommitPendingFanCurveAsync,
            onSyncVisualChanged: SetFanCurveSyncBusy,
            debounceMs: 120);

        BezierMotionSystem.AttachFlatButtonMotion(PerfBoostBtn);
        foreach (var b in new[] { FanIndependentBtn, FanEditCpuBtn, FanEditGpuBtn, FanPresetQuiet, FanPresetBal, FanPresetCool, WhisperFpsBtn })
            BezierMotionSystem.AttachFlatButtonMotion(b);

        PerfModeStrip.SizeChanged += (_, _) => UpdateModeRail(animate: false);

        // Commit fan curve cleanly on pointer release through serialized latest-value coalescing queue
        FanCurveEditor.CurveCommitted += (pts, isGpu) =>
        {
            if (IsBatteryCustomLocked)
            {
                ShowBatteryLockedToast();
                return;
            }
            var fc = _pendingFanCurve ?? _vm.State.Performance.FanCurve;
            // Editing GPU curve automatically enables IndependentControl so EC won't overwrite GPU with CPU
            _pendingFanCurve = isGpu
                ? fc with { IndependentControl = true, GpuPoints = pts }
                : (fc.IndependentControl ? fc with { CpuPoints = pts } : fc with { CpuPoints = pts, GpuPoints = pts });
            _fanCurveCommitter.CommitImmediately();
        };
        FanCurveEditor.LockedInteractionAttempted += ShowBatteryLockedToast;

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, PerfModeStrip, BandSliders, BandCurve });
            _hasShown = true;
        };
    }

    private void SetHeaderSyncBusy(bool busy, string label)
    {
        _headerSyncBusy = busy;
        if (busy)
        {
            var teal = ThemeBrushHelper.Get("AccentTealBrush", _vm.IsLightTheme);
            PerfModeSyncSpin.Glyph = Controls.LucideGlyph.Loader;
            PerfModeSyncSpin.Foreground = teal;
            PerfModeSyncText.Foreground = teal;
            PerfModeSyncText.Text = label;
            PerfModeSyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(PerfModeSyncSpin);
            return;
        }
        UpdatePerfUnconfirmedBadge(_vm.State);
    }

    private void UpdatePerfUnconfirmedBadge(ConsoleFullState st)
    {
        if (_headerSyncBusy) return;
        bool light = _vm.IsLightTheme;
        if (st.Performance.ReadStatus == HardwareItemStatus.UnavailableRetryable)
        {
            BezierMotionSystem.StopSpinnerRotation(PerfModeSyncSpin);
            var rose = ThemeBrushHelper.Get("AccentRoseBrush", light);
            PerfModeSyncSpin.Glyph = Controls.LucideGlyph.AlertTriangle;
            PerfModeSyncSpin.Foreground = rose;
            PerfModeSyncText.Foreground = rose;
            PerfModeSyncText.Text = "硬件状态未确认";
            PerfModeSyncBadge.Visibility = Visibility.Visible;
            return;
        }
        BezierMotionSystem.StopSpinnerRotation(PerfModeSyncSpin);
        PerfModeSyncBadge.Visibility = Visibility.Collapsed;
    }

    private void SetFanCurveSyncBusy(bool busy)
    {
        if (busy)
        {
            FanCurveSyncBadge.Visibility = Visibility.Visible;
            BezierMotionSystem.StartSpinnerRotation(FanCurveSyncSpin);
        }
        else
        {
            BezierMotionSystem.StopSpinnerRotation(FanCurveSyncSpin);
            FanCurveSyncBadge.Visibility = Visibility.Collapsed;
        }
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        PerfCpuModelLabel.Text = HardwareCompatibilityEvaluator.FormatShortCpuName(st.Capabilities.CpuName);
        PerfGpuModelLabel.Text = HardwareCompatibilityEvaluator.FormatShortGpuName(st.Capabilities.DGpuName);
        var p = st.Performance;
        ModeW_Office.Text = $"{p.OfficeDefaultPl1Watts}W";
        ModeW_Balanced.Text = $"{p.BalancedDefaultPl1Watts}W";
        ModeW_Turbo.Text = $"{p.TurboDefaultPl1Watts}W";

        bool perfUnconfirmed = p.ReadStatus == HardwareItemStatus.UnavailableRetryable;
        FlushStripHelper.StyleFlushSegment(ModeBtn_Office, ModeT_Office, null, !perfUnconfirmed && p.Mode == OperatingMode.Office, light);
        FlushStripHelper.StyleFlushSegment(ModeBtn_Balanced, ModeT_Balanced, null, !perfUnconfirmed && p.Mode == OperatingMode.Balanced, light);
        FlushStripHelper.StyleFlushSegment(ModeBtn_Turbo, ModeT_Turbo, null, !perfUnconfirmed && p.Mode == OperatingMode.Turbo, light);
        FlushStripHelper.StyleFlushSegment(ModeBtn_Custom, ModeT_Custom, null, !perfUnconfirmed && p.Mode == OperatingMode.Custom, light);
        UpdateModeRail(animate: _hasShown);
        UpdatePerfUnconfirmedBadge(st);

        // Unified Emerald Teal accent for FanBoost active state
        bool boost = p.FanBoostEnabled;
        PerfBoostBtn.Background = boost ? ThemeBrushHelper.Get("AccentTealWashStrongBrush", light) : new SolidColorBrush(Colors.Transparent);
        PerfBoostBtn.BorderBrush = ThemeBrushHelper.Get(boost ? "AccentTealBrush" : "HairlineStrongBrush", light);
        PerfBoostText.Foreground = ThemeBrushHelper.Get(boost ? "AccentTealBrush" : "TextPrimaryBrush", light);
        PerfBoostIco.Foreground = ThemeBrushHelper.Get(boost ? "AccentTealBrush" : "TextPrimaryBrush", light);
        PerfBoostText.Text = boost ? "强冷运行中" : "一键强冷";

        int maxPl1 = Math.Clamp(Math.Max(140, p.CpuPl1MaxWatts), 140, 200);
        int maxPl2 = Math.Clamp(Math.Max(165, Math.Max(maxPl1, p.CpuPl2MaxWatts)), maxPl1, 220);
        bool supportsVoltage = st.Capabilities.SupportsCpuVoltageOffset;

        // Do not snap sliders backwards while the user is actively dragging or waiting for their latest drag to commit
        if (!_sliderCommitter.IsEditingOrSyncing)
        {
            Pl1Slider.Maximum = maxPl1;
            Pl2Slider.Maximum = maxPl2;
            Pl1Slider.Value = Math.Clamp(p.CpuPl1Watts, 25, maxPl1);
            Pl1ValText.Text = $"{p.CpuPl1Watts} W";
            Pl2Slider.Value = Math.Clamp(p.CpuPl2Watts, 35, maxPl2);
            Pl2ValText.Text = $"{p.CpuPl2Watts} W";
            TccSlider.Value = Math.Clamp(p.CpuTccOffsetC, 0, 20);
            TccValText.Text = $"{100 - p.CpuTccOffsetC} °C 上限";
            VoltSlider.Value = supportsVoltage ? Math.Clamp(p.CpuVoltageOffsetMv, -100, 0) : 0;
            VoltValText.Text = supportsVoltage ? $"{p.CpuVoltageOffsetMv} mV" : "当前机型不支持";

            GpuCoreSlider.Value = Math.Clamp(p.GpuCoreClockOffsetMhz, 0, 200);
            GpuCoreValText.Text = $"+{p.GpuCoreClockOffsetMhz} MHz";
            GpuMemSlider.Value = Math.Clamp(p.GpuMemClockOffsetMhz, 0, 500);
            GpuMemValText.Text = $"+{p.GpuMemClockOffsetMhz} MHz";
            int maxDbSlider = ComputeMaxDynamicBoostSlider(p);
            GpuDbSlider.Maximum = maxDbSlider;
            int clampedDb = Math.Clamp(p.GpuDynamicBoostWatts, 0, maxDbSlider);
            GpuDbSlider.Value = clampedDb;
            GpuDbValText.Text = HasProbedGpuBounds(p)
                ? $"总上限 {ComputeEffectiveGpuLimitWatts(p, clampedDb)} W"
                : "未探测";
        }

        WhisperSwitch.IsLightTheme = light;
        WhisperSwitch.SetStateSilently(p.WhisperModeEnabled);
        WhisperFpsBtn.Content = $"{(p.WhisperTargetFps is 30 or 40 ? p.WhisperTargetFps : 60)} 帧";
        StyleActiveFlatBtn(WhisperFpsBtn, p.WhisperModeEnabled);

        bool allowOc = !IsBatteryCustomLocked;
        Pl1Slider.IsEnabled = allowOc;
        Pl2Slider.IsEnabled = allowOc;
        TccSlider.IsEnabled = allowOc;
        VoltSlider.IsEnabled = allowOc && supportsVoltage;
        VoltSliderRow.Opacity = supportsVoltage ? 1.0 : 0.48;
        VoltValText.Foreground = ThemeBrushHelper.Get(supportsVoltage ? "AccentTealBrush" : "TextMutedBrush", light);
        GpuCoreSlider.IsEnabled = allowOc;
        GpuMemSlider.IsEnabled = allowOc;
        GpuDbSlider.IsEnabled = allowOc && ComputeMaxDynamicBoostSlider(p) > 0;

        FanCurveEditor.IsLightTheme = light;
        FanCurveEditor.SafetyFloorEnabled = p.FanCurve.SafetyFloorEnabled;
        FanCurveEditor.IsInteractionLocked = !allowOc;
        FanIndependentBtn.IsEnabled = allowOc;
        FanPresetQuiet.IsEnabled = allowOc;
        FanPresetBal.IsEnabled = allowOc;
        FanPresetCool.IsEnabled = allowOc;
        if (!_fanCurveCommitter.IsEditingOrSyncing)
            FanCurveEditor.SetCurves(p.FanCurve.CpuPoints, p.FanCurve.GpuPoints);
        FanIndependentBtn.Content = p.FanCurve.IndependentControl ? "独立温控" : "双风扇联动";
        StyleActiveFlatBtn(FanIndependentBtn, p.FanCurve.IndependentControl);
        StyleActiveFlatBtn(FanEditCpuBtn, !FanCurveEditor.EditGpu);
        StyleActiveFlatBtn(FanEditGpuBtn, FanCurveEditor.EditGpu);

        RefreshTelemetry(st.Telemetry);
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot tel)
    {
        string cpuTemp = tel.CpuTempC > 0 ? $"{tel.CpuTempC:0}°C" : "—";
        PerfCpuLive.Text = tel.CpuPowerWatts >= 0
            ? $"{cpuTemp} · {tel.CpuPowerWatts:0}W"
            : $"{cpuTemp} · 负载 {tel.CpuLoadPercent:0}%";
        string gpuTemp = tel.GpuTempC > 0 ? $"{tel.GpuTempC:0}°C" : "—";
        PerfGpuLive.Text = tel.GpuPowerWatts > 0
            ? $"{gpuTemp} · {tel.GpuPowerWatts:0}W"
            : $"{gpuTemp} · 负载 {tel.GpuLoadPercent:0}%";
        FanCurveEditor.LiveTempC = FanCurveEditor.EditGpu ? tel.GpuTempC : tel.CpuTempC;
    }

    public void OnThemeChanged(bool isLight)
    {
        FanCurveEditor.IsLightTheme = isLight;
        WhisperSwitch.IsLightTheme = isLight;
        RefreshFromState(_vm.State);
    }

    private void UpdateModeRail(bool animate)
    {
        int idx = _vm.State.Performance.ReadStatus == HardwareItemStatus.UnavailableRetryable
            ? -1
            : _vm.State.Performance.Mode switch
            {
                OperatingMode.Office => 0,
                OperatingMode.Turbo => 2,
                OperatingMode.Custom => 3,
                _ => 1
            };
        FlushStripHelper.UpdateSlidingIndicator(PerfModeStrip, PerfModeRail, idx, 4, animate);
    }

    private void StyleActiveFlatBtn(Button btn, bool active)
    {
        bool light = _vm.IsLightTheme;
        btn.Background = active ? ThemeBrushHelper.Get("AccentTealWashStrongBrush", light) : new SolidColorBrush(Colors.Transparent);
        btn.BorderBrush = ThemeBrushHelper.Get(active ? "AccentTealBrush" : "HairlineStrongBrush", light);
        btn.Foreground = ThemeBrushHelper.Get(active ? "AccentTealBrush" : "TextPrimaryBrush", light);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void ModeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<OperatingMode>(tag, out var m))
        {
            _sliderCommitter.CancelPending();
            _fanCurveCommitter.CancelPending();
            _pendingFanCurve = null;

            Control[] modeBtns = { ModeBtn_Office, ModeBtn_Balanced, ModeBtn_Turbo, ModeBtn_Custom };
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                modeBtns,
                () => _vm.SetOperatingModeAsync(m),
                shimmerRail: PerfModeRail,
                onDelayedBusyStart: () => SetHeaderSyncBusy(true, "切换运行模式中"),
                onDelayedBusyEnd: () => SetHeaderSyncBusy(false, ""));
        }
    }

    private async void FanBoostBtn_Click(object sender, RoutedEventArgs e)
    {
        BezierMotionSystem.TriggerIconImpulse(PerfBoostIco, impulseX: 4.5f, impulseY: 0f, scalePeak: 1.14f);
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { PerfBoostBtn },
            () => _vm.ToggleFanBoostAsync(),
            iconToSpin: PerfBoostIco);
    }

    private void PerfSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppress) return;
        int pl1 = (int)Pl1Slider.Value;
        int pl2 = Math.Max(pl1, (int)Pl2Slider.Value);
        Pl1ValText.Text = $"{pl1} W";
        Pl2ValText.Text = $"{pl2} W";
        TccValText.Text = $"{100 - (int)TccSlider.Value} °C 上限";
        if (_vm.State.Capabilities.SupportsCpuVoltageOffset)
            VoltValText.Text = $"{(int)VoltSlider.Value} mV";
        GpuCoreValText.Text = $"+{(int)GpuCoreSlider.Value} MHz";
        GpuMemValText.Text = $"+{(int)GpuMemSlider.Value} MHz";
        GpuDbValText.Text = HasProbedGpuBounds(_vm.State.Performance)
            ? $"总上限 {ComputeEffectiveGpuLimitWatts(_vm.State.Performance, (int)GpuDbSlider.Value)} W"
            : "未探测";

        _sliderCommitter.Schedule();
    }

    private static bool HasProbedGpuBounds(PerformanceSettings p) =>
        p.GpuBaseTgpWatts is >= 35 and <= 200 && p.GpuMaxTgpWatts >= p.GpuBaseTgpWatts;

    private static int ComputeMaxDynamicBoostSlider(PerformanceSettings p)
    {
        if (HasProbedGpuBounds(p))
        {
            return Math.Clamp(p.GpuMaxTgpWatts - p.GpuConfigurableTgpWatts, 0, 25);
        }
        return 0;
    }

    private static int ComputeEffectiveGpuLimitWatts(PerformanceSettings p, int dbWatts)
    {
        int total = p.GpuConfigurableTgpWatts + dbWatts;
        return p.GpuMaxTgpWatts >= p.GpuBaseTgpWatts && p.GpuMaxTgpWatts > 0
            ? Math.Min(p.GpuMaxTgpWatts, total)
            : total;
    }

    private bool IsBatteryCustomLocked =>
        _vm.EffectiveOnBattery && _vm.State.Preferences.BatteryAutoSaveEnabled;

    private void ShowBatteryLockedToast()
    {
        _vm.TriggerOsd(new HardwareOsdEvent
        {
            Title = "当前使用电池供电",
            Subtitle = "已开启离电自动节能保护，接入电源或在「我的设备」关闭离电保护后可调节自定义参数与风扇曲线",
            AccentHex = "#14B8A6"
        });
    }

    private async Task CommitSlidersAsync()
    {
        if (IsBatteryCustomLocked)
        {
            ShowBatteryLockedToast();
            RefreshFromState(_vm.State);
            return;
        }
        int pl1 = (int)Pl1Slider.Value;
        int pl2 = Math.Max(pl1, (int)Pl2Slider.Value);
        var updated = _vm.State.Performance with
        {
            Mode = OperatingMode.Custom,
            CpuPl1Watts = pl1,
            CpuPl2Watts = pl2,
            CpuTccOffsetC = (int)TccSlider.Value,
            CpuVoltageOffsetMv = _vm.State.Capabilities.SupportsCpuVoltageOffset ? (int)VoltSlider.Value : 0,
            GpuCoreClockOffsetMhz = (int)GpuCoreSlider.Value,
            GpuMemClockOffsetMhz = (int)GpuMemSlider.Value,
            GpuDynamicBoostWatts = (int)GpuDbSlider.Value
        };
        await _vm.UpdatePerformanceAsync(updated);
    }

    private async Task CommitPendingFanCurveAsync()
    {
        var curve = _pendingFanCurve;
        if (curve is null) return;
        _pendingFanCurve = null;
        if (IsBatteryCustomLocked)
        {
            ShowBatteryLockedToast();
            RefreshFromState(_vm.State);
            return;
        }
        await _vm.UpdatePerformanceAsync(_vm.State.Performance with { Mode = OperatingMode.Custom, FanCurve = curve });
    }

    private async void WhisperSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { WhisperSwitch, WhisperFpsBtn },
            () => _vm.UpdatePerformanceAsync(_vm.State.Performance with { WhisperModeEnabled = WhisperSwitch.IsOn }),
            onDelayedBusyStart: () => SetHeaderSyncBusy(true, "同步静音帧率中"),
            onDelayedBusyEnd: () => SetHeaderSyncBusy(false, ""));
    }

    private async void CycleWhisperFps_Click(object sender, RoutedEventArgs e)
    {
        int nextFps = _vm.State.Performance.WhisperTargetFps switch
        {
            30 => 40,
            40 => 60,
            _ => 30
        };
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { WhisperSwitch, WhisperFpsBtn },
            () => _vm.UpdatePerformanceAsync(_vm.State.Performance with { WhisperModeEnabled = true, WhisperTargetFps = nextFps }),
            onDelayedBusyStart: () => SetHeaderSyncBusy(true, "同步静音帧率中"),
            onDelayedBusyEnd: () => SetHeaderSyncBusy(false, ""));
    }

    private async void FanIndependent_Click(object sender, RoutedEventArgs e)
    {
        if (IsBatteryCustomLocked)
        {
            ShowBatteryLockedToast();
            return;
        }
        var fc = _vm.State.Performance.FanCurve;
        bool nextInd = !fc.IndependentControl;
        var nextFc = nextInd
            ? fc with { IndependentControl = true }
            : fc with { IndependentControl = false, GpuPoints = fc.CpuPoints.ToList() };

        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { FanIndependentBtn, FanPresetQuiet, FanPresetBal, FanPresetCool },
            () => _vm.UpdatePerformanceAsync(_vm.State.Performance with { Mode = OperatingMode.Custom, FanCurve = nextFc }),
            onDelayedBusyStart: () => SetFanCurveSyncBusy(true),
            onDelayedBusyEnd: () => SetFanCurveSyncBusy(false));
    }

    private void FanEditTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string t })
        {
            FanCurveEditor.EditGpu = t == "gpu";
            StyleActiveFlatBtn(FanEditCpuBtn, !FanCurveEditor.EditGpu);
            StyleActiveFlatBtn(FanEditGpuBtn, FanCurveEditor.EditGpu);
            FanCurveEditor.LiveTempC = FanCurveEditor.EditGpu ? _vm.State.Telemetry.GpuTempC : _vm.State.Telemetry.CpuTempC;
        }
    }

    private async void FanCurvePreset_Click(object sender, RoutedEventArgs e)
    {
        if (IsBatteryCustomLocked)
        {
            ShowBatteryLockedToast();
            return;
        }
        if (sender is Button { Tag: string s } && Enum.TryParse<OperatingMode>(s, out var mode))
        {
            _fanCurveCommitter.CancelPending();
            _pendingFanCurve = null;

            var presetCurve = PerformanceEngine.CreateDefaultCurve(mode) with
            {
                IndependentControl = _vm.State.Performance.FanCurve.IndependentControl,
                SafetyFloorEnabled = true,
                SmoothSwitchMs = _vm.State.Performance.FanCurve.SmoothSwitchMs
            };

            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                new Control[] { FanIndependentBtn, FanPresetQuiet, FanPresetBal, FanPresetCool },
                () => _vm.UpdatePerformanceAsync(_vm.State.Performance with { Mode = OperatingMode.Custom, FanCurve = presetCurve }),
                onDelayedBusyStart: () => SetFanCurveSyncBusy(true),
                onDelayedBusyEnd: () => SetFanCurveSyncBusy(false));
        }
    }
}

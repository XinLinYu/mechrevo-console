using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mechrevo.Console.Views;

public sealed partial class OverviewBentoPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private readonly Func<MuxDisplayMode, Task> _showMuxDialog;
    private bool _suppressToggle;
    private bool _hasInitialLayout;

    public OverviewBentoPage(MainViewModel vm, Action<string> navigate, Func<MuxDisplayMode, Task> showMuxDialog)
    {
        InitializeComponent();
        _vm = vm;
        _navigate = navigate;
        _showMuxDialog = showMuxDialog;

        // Wire flat button & arrow-nudge micro-choreography
        BezierMotionSystem.AttachFlatButtonMotion(OvBoostBtn);
        BezierMotionSystem.AttachFlatButtonMotion(OvMuxBtn);
        BezierMotionSystem.AttachFlatButtonMotion(LinkPerf, LinkPerfIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(LinkCurve, LinkCurveIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(LinkLight, LinkLightIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(LinkBat, LinkBatIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(LinkDisp, LinkDispIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(LinkGen, LinkGenIco, hoverNudgeX: 2f, hoverNudgeY: -2f);
        BezierMotionSystem.AttachFlatButtonMotion(LinkDev, LinkDevIco, hoverNudgeX: 2f, hoverNudgeY: -2f);

        foreach (var b in new[] { Sw1, Sw2, Sw3, Sw4, Sw5, Sw6 })
            BezierMotionSystem.AttachFlatButtonMotion(b, pressScale: 0.90f);

        OvModeStrip.SizeChanged += (_, _) => UpdateModeStripRail(animate: false);
        OvBatStrip.SizeChanged += (_, _) => UpdateBatStripRail(animate: false);

        Loaded += (_, _) =>
        {
            RefreshFromState(_vm.State);
            if (_hasInitialLayout)
                BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandRow1, BandRow2, BandRow3 });
            _hasInitialLayout = true;
        };
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        bool light = _vm.IsLightTheme;
        var caps = st.Capabilities;
        string shortCpu = HardwareCompatibilityEvaluator.FormatShortCpuName(caps.CpuName);
        string shortGpu = HardwareCompatibilityEvaluator.FormatShortGpuName(caps.DGpuName);
        CpuModelTitle.Text = shortCpu;
        GpuModelTitle.Text = shortGpu;
        bool perfUnconfirmed = st.Performance.ReadStatus == HardwareItemStatus.UnavailableRetryable;
        HeroModeLbl.Text = perfUnconfirmed ? "硬件状态未确认" : MainViewModel.GetModeFullTitle(st.Performance.Mode);
        HeroModeLbl.Foreground = ThemeBrushHelper.Get(perfUnconfirmed ? "AccentRoseBrush" : "AccentTealBrush", light);
        ModeS_Office.Text = $"{st.Performance.OfficeDefaultPl1Watts}W";
        ModeS_Balanced.Text = $"{st.Performance.BalancedDefaultPl1Watts}W";
        ModeS_Turbo.Text = $"{st.Performance.TurboDefaultPl1Watts}W";

        // Flush 4-Mode Strip + Sliding Rail (Case 1)
        FlushStripHelper.StyleFlushSegment(ModeBtn_Office, ModeT_Office, ModeS_Office, !perfUnconfirmed && st.Performance.Mode == OperatingMode.Office, light);
        FlushStripHelper.StyleFlushSegment(ModeBtn_Balanced, ModeT_Balanced, ModeS_Balanced, !perfUnconfirmed && st.Performance.Mode == OperatingMode.Balanced, light);
        FlushStripHelper.StyleFlushSegment(ModeBtn_Turbo, ModeT_Turbo, ModeS_Turbo, !perfUnconfirmed && st.Performance.Mode == OperatingMode.Turbo, light);
        FlushStripHelper.StyleFlushSegment(ModeBtn_Custom, ModeT_Custom, ModeS_Custom, !perfUnconfirmed && st.Performance.Mode == OperatingMode.Custom, light);
        UpdateModeStripRail(animate: _hasInitialLayout);

        // Fan Boost Button (unified Emerald Teal accent)
        bool boost = st.Performance.FanBoostEnabled;
        OvBoostBtn.Background = boost ? ThemeBrushHelper.Get("AccentTealWashStrongBrush", light) : new SolidColorBrush(Colors.Transparent);
        OvBoostBtn.BorderBrush = ThemeBrushHelper.Get(boost ? "AccentTealBrush" : "HairlineStrongBrush", light);
        OvBoostText.Foreground = ThemeBrushHelper.Get(boost ? "AccentTealBrush" : "TextPrimaryBrush", light);
        OvBoostIcon.Foreground = ThemeBrushHelper.Get(boost ? "AccentTealBrush" : "TextPrimaryBrush", light);
        OvBoostText.Text = boost ? "强冷运行中" : "一键强冷";

        MiniFanCurve.SetCurve(st.Performance.FanCurve.CpuPoints);

        // Keyboard Lighting (Case 4 FluidPillSwitch + Case 6 Wave Preview)
        _suppressToggle = true;
        OvLightSwitch.IsLightTheme = light;
        OvLightSwitch.SetStateSilently(st.Lighting.PowerOn);
        _suppressToggle = false;
        OvKeyboardPreview.IsLightTheme = light;
        OvKeyboardPreview.UpdateLighting(st.Lighting, _vm.EffectiveOnBattery);

        string effName = st.Lighting.Effect switch
        {
            KeyboardEffectMode.Breathing => "呼吸",
            KeyboardEffectMode.Rainbow => "彩虹",
            KeyboardEffectMode.ManualCycle => "轮播",
            _ => "常亮"
        };
        int br = _vm.EffectiveOnBattery ? st.Lighting.DcBrightnessLevel : st.Lighting.AcBrightnessLevel;
        OvLightNote.Text = st.Lighting.PowerOn ? $"{effName} · {br * 25}%" : "已关闭";
        string hexNow = $"#{st.Lighting.Red:X2}{st.Lighting.Green:X2}{st.Lighting.Blue:X2}";
        OvHexLbl.Text = hexNow;

        var ringFocus = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var ringOff = new SolidColorBrush(Colors.Transparent);
        foreach (var sw in new[] { Sw1, Sw2, Sw3, Sw4, Sw5, Sw6 })
            sw.BorderBrush = string.Equals(sw.Tag?.ToString(), hexNow, StringComparison.OrdinalIgnoreCase) ? ringFocus : ringOff;

        // Battery Care 3-Tier Strip
        bool batUnknown = st.Battery.ReadStatus == HardwareItemStatus.UnavailableRetryable;
        OvBatNote.Text = batUnknown
            ? "暂未获取"
            : st.Battery.HealthMode == BatteryHealthMode.Custom
                ? $"上限 {st.Battery.ChargeUpLimitPercent}%"
                : $"上限 {(st.Battery.HealthMode == BatteryHealthMode.Performance100 ? 100 : st.Battery.HealthMode == BatteryHealthMode.Healthy60 ? 60 : 80)}%";

        FlushStripHelper.StyleFlushSegment(BatBtn100, BatT100, null, !batUnknown && st.Battery.HealthMode == BatteryHealthMode.Performance100, light);
        FlushStripHelper.StyleFlushSegment(BatBtn80, BatT80, null, !batUnknown && st.Battery.HealthMode == BatteryHealthMode.Balanced80, light);
        FlushStripHelper.StyleFlushSegment(BatBtn60, BatT60, null, !batUnknown && st.Battery.HealthMode == BatteryHealthMode.Healthy60, light);
        UpdateBatStripRail(animate: _hasInitialLayout);

        // Display & Graphics
        string presetCn = st.Display.Preset switch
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
        OvColorLbl.Text = $"{presetCn} · {st.Display.ColorTempKelvin}K";
        OvCalibBadge.Text = st.Display.FactoryCalibrationActive ? "已出厂校色" : "实时色彩";
        string muxOutputText = st.General.CurrentMuxMode switch
        {
            MuxDisplayMode.DiscreteOnly => "独显直连",
            MuxDisplayMode.HybridDynamic => "混合输出",
            MuxDisplayMode.IntegratedOnly => "纯核显输出",
            _ => st.Capabilities.ActiveDisplayTopology.Contains("仅集成显卡", StringComparison.Ordinal)
                ? "纯核显输出"
                : "暂未获取"
        };
        string muxPendingText = st.General.PendingMuxMode.HasValue &&
                                st.General.PendingMuxMode != MuxDisplayMode.Unknown &&
                                st.General.PendingMuxMode != st.General.CurrentMuxMode
            ? st.General.PendingMuxMode switch
            {
                MuxDisplayMode.DiscreteOnly => " → 重启独显",
                MuxDisplayMode.IntegratedOnly => " → 重启纯核显",
                _ => " → 重启混合"
            }
            : "";
        string muxCapSuffix = st.General.MuxSwitchCapability switch
        {
            MuxSwitchCapability.ServiceConnecting => " · 服务连接中",
            MuxSwitchCapability.ChannelNotIntegrated => " · 暂未接入切换",
            MuxSwitchCapability.Unsupported => st.General.CurrentMuxMode == MuxDisplayMode.Unknown ? "" : " · 不支持切换",
            _ => ""
        };
        OvMuxLbl.Text = st.General.CurrentMuxMode == MuxDisplayMode.Unknown && st.General.MuxSwitchCapability == MuxSwitchCapability.Unsupported
            ? "当前机型不支持"
            : $"{muxOutputText}{muxPendingText}{muxCapSuffix}";

        // 3x2 Seamless Quick Controls
        StyleQuickTile(QtBtn_WinKey, QtIco_WinKey, QtVal_WinKey, st.General.WinKeyLocked, "已锁定", "未锁定", st.General.WinKeyStatus);
        StyleQuickTile(QtBtn_Touchpad, QtIco_Touchpad, QtVal_Touchpad, st.General.TouchpadEnabled, "已启用", "已停用", st.General.TouchpadStatus);
        StyleQuickTile(QtBtn_UsbCharge, QtIco_UsbCharge, QtVal_UsbCharge, st.General.UsbSleepChargeEnabled, "已开启", "已关闭", st.General.UsbSleepChargeStatus);
        StyleQuickTile(QtBtn_Osd, QtIco_Osd, QtVal_Osd, st.General.OsdEnabled, "已开启", "已关闭", HardwareItemStatus.Available);
        StyleQuickTile(QtBtn_Webcam, QtIco_Webcam, QtVal_Webcam, st.General.WebcamEnabled, "已开启", "已关闭", st.General.WebcamStatus);
        StyleQuickTile(QtBtn_FnLock, QtIco_FnLock, QtVal_FnLock, st.General.FnKeyLocked, "已锁定", "未锁定", st.General.FnKeyStatus);

        RefreshTelemetry(st.Telemetry);
    }

    public void RefreshTelemetry(TelemetrySnapshot tel)
    {
        bool light = _vm.IsLightTheme;
        var teal = ThemeBrushHelper.GetColor("AccentTealBrush", light);
        var sky = ThemeBrushHelper.GetColor("AccentSkyBrush", light);
        var rose = ThemeBrushHelper.GetColor("AccentRoseBrush", light);
        var green = ThemeBrushHelper.GetColor("AccentGreenBrush", light);

        CpuRingGauge.SetGauge(Math.Clamp(tel.CpuTempC / 100.0, 0.08, 1.0), tel.CpuTempC > 0 ? $"{tel.CpuTempC:0}°" : "—", "处理器", tel.CpuTempC >= 85 ? rose : teal, 68);
        GpuRingGauge.SetGauge(Math.Clamp(tel.GpuTempC / 95.0, 0.08, 1.0), tel.GpuTempC > 0 ? $"{tel.GpuTempC:0}°" : "—", "独立显卡", tel.GpuTempC >= 82 ? rose : sky, 68);
        BatteryRingGauge.SetGauge(tel.BatteryPercent / 100.0, $"{tel.BatteryPercent}%", _vm.EffectiveOnBattery ? "使用电池" : (tel.BatteryPercent >= 99 ? "已充满" : "充电中"), _vm.EffectiveOnBattery ? sky : green, 74);

        CpuLoadText.Text = $"负载 {tel.CpuLoadPercent:0}%";
        CpuPowerText.Text = tel.CpuPowerWatts >= 0 ? $"{tel.CpuPowerWatts:0.0} W" : "—";
        CpuFreqText.Text = tel.CpuFreqGhz > 0 ? $"{tel.CpuFreqGhz:0.00} GHz" : "—";

        GpuLoadText.Text = $"负载 {tel.GpuLoadPercent:0}%";
        GpuPowerText.Text = tel.GpuPowerWatts > 0 ? $"{tel.GpuPowerWatts:0.0} W" : "—";
        GpuClockText.Text = tel.GpuCoreClockMhz > 0 ? $"{tel.GpuCoreClockMhz} MHz" : "—";

        CpuTurbineSpinner.SetTelemetry(Math.Max(0, tel.CpuFanRpm), teal);
        GpuTurbineSpinner.SetTelemetry(Math.Max(0, tel.GpuFanRpm), sky);
        CpuRpmText.Text = tel.CpuFanRpm >= 0 ? $"{tel.CpuFanRpm}" : "—";
        CpuDutyText.Text = tel.CpuFanDutyPercent >= 0 ? $"转速比例 {tel.CpuFanDutyPercent}%" : "转速比例 —";
        GpuRpmText.Text = tel.GpuFanRpm >= 0 ? $"{tel.GpuFanRpm}" : "—";
        GpuDutyText.Text = tel.GpuFanDutyPercent >= 0 ? $"转速比例 {tel.GpuFanDutyPercent}%" : "转速比例 —";

        OvBatHealth.Text = tel.BatteryDesignWh > 0
            ? $"{(tel.BatteryHealthPercent >= 85 ? "良好" : "正常")} · {tel.BatteryCycleCount} 次循环"
            : "—";
        OvBatTemp.Text = tel.BatteryTempC > 0 ? $"{tel.BatteryTempC:0.0} °C" : "—";
        OvBatVolt.Text = tel.BatteryVoltageV > 0 ? $"{tel.BatteryVoltageV:0.00} V" : "—";

        OvRamText.Text = tel.RamTotalGb > 0 ? $"{tel.RamUsedGb:0.0} / {tel.RamTotalGb:0} GB" : "—";
        OvDiskText.Text = tel.PrimaryDiskHealthPercent >= 0 ? $"健康 {tel.PrimaryDiskHealthPercent}%" : "NVMe 正常";
        double totalNet = tel.NetDownloadMbps + tel.NetUploadMbps;
        OvNetText.Text = totalNet >= 0.05 ? $"{totalNet:0.0} Mbps" : "0.0 Mbps";

        if (tel.CpuTempC > 5) OvOscilloscope.PushSample(tel.CpuTempC, tel.GpuTempC);
    }

    public void OnThemeChanged(bool isLight)
    {
        CpuRingGauge.IsLightTheme = isLight;
        GpuRingGauge.IsLightTheme = isLight;
        BatteryRingGauge.IsLightTheme = isLight;
        CpuTurbineSpinner.IsLightTheme = isLight;
        GpuTurbineSpinner.IsLightTheme = isLight;
        OvOscilloscope.IsLightTheme = isLight;
        OvKeyboardPreview.IsLightTheme = isLight;
        MiniFanCurve.IsLightTheme = isLight;
        OvLightSwitch.IsLightTheme = isLight;
        RefreshFromState(_vm.State);
    }

    private void UpdateModeStripRail(bool animate)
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
        FlushStripHelper.UpdateSlidingIndicator(OvModeStrip, OvModeRail, idx, 4, animate);
    }

    private void UpdateBatStripRail(bool animate)
    {
        int idx = _vm.State.Battery.ReadStatus == HardwareItemStatus.UnavailableRetryable
            ? -1
            : _vm.State.Battery.HealthMode switch
            {
                BatteryHealthMode.Performance100 => 0,
                BatteryHealthMode.Balanced80 => 1,
                BatteryHealthMode.Healthy60 => 2,
                _ => -1
            };
        FlushStripHelper.UpdateSlidingIndicator(OvBatStrip, OvBatRail, idx, 3, animate);
    }

    private void StyleQuickTile(Button btn, LucideIcon ico, TextBlock val, bool on, string onText, string offText, HardwareItemStatus status = HardwareItemStatus.Available)
    {
        bool light = _vm.IsLightTheme;
        if (status == HardwareItemStatus.UnavailableRetryable)
        {
            btn.IsEnabled = true;
            btn.Opacity = 1.0;
            val.Text = "暂未获取 · 重试";
            btn.Background = new SolidColorBrush(Colors.Transparent);
            ico.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
            val.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
            val.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            return;
        }
        if (status == HardwareItemStatus.Unsupported)
        {
            btn.IsEnabled = false;
            btn.Opacity = 0.55;
            val.Text = "不支持";
            btn.Background = new SolidColorBrush(Colors.Transparent);
            ico.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
            val.Foreground = ThemeBrushHelper.Get("TextMutedBrush", light);
            val.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            return;
        }
        btn.IsEnabled = true;
        btn.Opacity = 1.0;
        val.Text = on ? onText : offText;
        btn.Background = on ? ThemeBrushHelper.Get("AccentTealWashBrush", light) : new SolidColorBrush(Colors.Transparent);
        ico.Foreground = ThemeBrushHelper.Get(on ? "AccentTealBrush" : "TextSecondaryBrush", light);
        val.Foreground = ThemeBrushHelper.Get(on ? "AccentTealBrush" : "TextMutedBrush", light);
        val.FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    }

    private void ExpandModule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key }) _navigate(key);
    }

    private async void ModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<OperatingMode>(tag, out var m))
        {
            Control[] modeBtns = { ModeBtn_Office, ModeBtn_Balanced, ModeBtn_Turbo, ModeBtn_Custom };
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                modeBtns,
                () => _vm.SetOperatingModeAsync(m),
                shimmerRail: OvModeRail,
                onDelayedBusyStart: () =>
                {
                    OvModeSyncBadge.Visibility = Visibility.Visible;
                    BezierMotionSystem.StartSpinnerRotation(OvModeSyncSpin);
                },
                onDelayedBusyEnd: () =>
                {
                    BezierMotionSystem.StopSpinnerRotation(OvModeSyncSpin);
                    OvModeSyncBadge.Visibility = Visibility.Collapsed;
                });
        }
    }

    private async void FanBoost_Click(object sender, RoutedEventArgs e)
    {
        // Signature Motion Case 3: Wind gust impulse on Boost toggle
        BezierMotionSystem.TriggerIconImpulse(OvBoostIcon, impulseX: 4.5f, impulseY: 0f, scalePeak: 1.14f);
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { OvBoostBtn },
            () => _vm.ToggleFanBoostAsync(),
            iconToSpin: OvBoostIcon);
    }

    private async void OvLightSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { OvLightSwitch },
            () => _vm.UpdateLightingAsync(_vm.State.Lighting with { PowerOn = OvLightSwitch.IsOn }));
    }

    private async void QuickRgbSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex })
        {
            hex = hex.TrimStart('#');
            byte r = Convert.ToByte(hex[..2], 16), g = Convert.ToByte(hex[2..4], 16), b = Convert.ToByte(hex[4..6], 16);
            Control[] swatches = { Sw1, Sw2, Sw3, Sw4, Sw5, Sw6 };
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                swatches,
                () => _vm.UpdateLightingAsync(_vm.State.Lighting with { PowerOn = true, Effect = KeyboardEffectMode.Static, Red = r, Green = g, Blue = b }));
        }
    }

    private async void QuickBattery_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s })
        {
            var next = s switch
            {
                "100" => new BatterySettings { HealthMode = BatteryHealthMode.Performance100, ChargeUpLimitPercent = 100, ChargeDownLimitPercent = 95 },
                "60"  => new BatterySettings { HealthMode = BatteryHealthMode.Healthy60, ChargeUpLimitPercent = 60, ChargeDownLimitPercent = 50 },
                _     => new BatterySettings { HealthMode = BatteryHealthMode.Balanced80, ChargeUpLimitPercent = 80, ChargeDownLimitPercent = 70 }
            };
            Control[] batBtns = { BatBtn100, BatBtn80, BatBtn60 };
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                batBtns,
                () => _vm.UpdateBatteryAsync(next),
                shimmerRail: OvBatRail,
                onDelayedBusyStart: () =>
                {
                    OvBatSyncBadge.Visibility = Visibility.Visible;
                    BezierMotionSystem.StartSpinnerRotation(OvBatSyncSpin);
                },
                onDelayedBusyEnd: () =>
                {
                    BezierMotionSystem.StopSpinnerRotation(OvBatSyncSpin);
                    OvBatSyncBadge.Visibility = Visibility.Collapsed;
                });
        }
    }

    private async void QuickMuxSwitch_Click(object sender, RoutedEventArgs e)
    {
        var g = _vm.State.General;
        if (g.PendingMuxMode is MuxDisplayMode.DiscreteOnly or MuxDisplayMode.HybridDynamic or MuxDisplayMode.IntegratedOnly &&
            g.PendingMuxMode.Value != g.CurrentMuxMode &&
            g.CurrentMuxMode is MuxDisplayMode.DiscreteOnly or MuxDisplayMode.HybridDynamic or MuxDisplayMode.IntegratedOnly)
        {
            await _showMuxDialog(g.CurrentMuxMode);
            return;
        }
        var target = g.CurrentMuxMode == MuxDisplayMode.DiscreteOnly
            ? MuxDisplayMode.HybridDynamic
            : MuxDisplayMode.DiscreteOnly;
        await _showMuxDialog(target);
    }

    private async void QuickToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } tileBtn) return;

        // Tactile icon pop impulse on every quick toggle cell
        LucideIcon ico = id switch
        {
            "WinKey" => QtIco_WinKey,
            "Touchpad" => QtIco_Touchpad,
            "UsbCharge" => QtIco_UsbCharge,
            "Osd" => QtIco_Osd,
            "Webcam" => QtIco_Webcam,
            _ => QtIco_FnLock
        };
        BezierMotionSystem.TriggerIconImpulse(ico, scalePeak: 1.18f);

        var g = _vm.State.General;
        HardwareItemStatus itemStatus = id switch
        {
            "WinKey" => g.WinKeyStatus,
            "Touchpad" => g.TouchpadStatus,
            "UsbCharge" => g.UsbSleepChargeStatus,
            "Osd" => HardwareItemStatus.Available,
            "Webcam" => g.WebcamStatus,
            _ => g.FnKeyStatus
        };
        if (itemStatus == HardwareItemStatus.UnavailableRetryable)
        {
            await UiAsyncHelper.RunBusyControlsAsync(
                DispatcherQueue,
                new Control[] { tileBtn },
                () => _vm.RetrySyncHardwareAsync(),
                iconToSpin: ico);
            return;
        }

        (GeneralSettingsPatch patch, HardwareOsdEvent osd) = id switch
        {
            "WinKey" => (new GeneralSettingsPatch { WinKeyLocked = !g.WinKeyLocked }, new HardwareOsdEvent { Title = "Win 键锁定", Subtitle = !g.WinKeyLocked ? "已切换为：已锁定" : "已切换为：未锁定" }),
            "Touchpad" => (new GeneralSettingsPatch { TouchpadEnabled = !g.TouchpadEnabled }, new HardwareOsdEvent { Title = "触控板", Subtitle = !g.TouchpadEnabled ? "已切换为：已启用" : "已切换为：已停用" }),
            "UsbCharge" => (new GeneralSettingsPatch { UsbSleepChargeEnabled = !g.UsbSleepChargeEnabled }, new HardwareOsdEvent { Title = "关机 USB 供电", Subtitle = !g.UsbSleepChargeEnabled ? "已切换为：已开启" : "已切换为：已关闭" }),
            "Osd" => (new GeneralSettingsPatch { OsdEnabled = !g.OsdEnabled }, new HardwareOsdEvent { Title = "快捷键提示", Subtitle = !g.OsdEnabled ? "已切换为：已开启" : "已切换为：已关闭" }),
            "Webcam" => (new GeneralSettingsPatch { WebcamEnabled = !g.WebcamEnabled }, new HardwareOsdEvent { Title = "摄像头", Subtitle = !g.WebcamEnabled ? "已切换为：已开启" : "已切换为：已关闭" }),
            _ => (new GeneralSettingsPatch { FnKeyLocked = !g.FnKeyLocked }, new HardwareOsdEvent { Title = "Fn 功能锁定", Subtitle = !g.FnKeyLocked ? "已切换为：已锁定" : "已切换为：未锁定" })
        };

        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { tileBtn },
            () => _vm.PatchGeneralAsync(patch, osd),
            iconToSpin: ico);
    }
}

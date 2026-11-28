using System.Runtime.InteropServices;
using Mechrevo.Console.ViewModels;
using Mechrevo.Contracts;
using Mechrevo.Controls;
using Mechrevo.Hardware.Core;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;

namespace Mechrevo.Console.Views;

public sealed partial class AppBindingsPage : UserControl, IConsoleModuleView
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private bool _suppress = true;
    private bool _hasShown;
    private HashSet<string> _runningSnapshot = new(StringComparer.OrdinalIgnoreCase);

    public AppBindingsPage(MainViewModel vm, Action<string> navigate)
    {
        InitializeComponent();
        _vm = vm;
        _navigate = navigate;

        BezierMotionSystem.AttachFlatButtonMotion(BackBtn, BackIco, hoverNudgeX: -3f, hoverNudgeY: 0f);
        BezierMotionSystem.AttachFlatButtonMotion(BrowseExeBtn);
        BezierMotionSystem.AttachFlatButtonMotion(PickRunningBtn);

        Loaded += (_, _) =>
        {
            _runningSnapshot = ShellShortcutHelper.SnapshotNormalizedRunningProcesses();
            RefreshFromState(_vm.State);
            if (_hasShown)
                BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandToolbar, RulesScroll });
            _hasShown = true;
        };
    }

    public void RefreshFromState(ConsoleFullState st)
    {
        _suppress = true;
        bool light = _vm.IsLightTheme;
        var cfg = st.AppBinding;

        GlobalBindingSwitch.IsLightTheme = light;
        GlobalBindingSwitch.SetStateSilently(cfg.GlobalEnabled);
        NotifySwitch.IsLightTheme = light;
        NotifySwitch.SetStateSilently(cfg.NotifyOnSwitch);

        RebuildRulesList(cfg, light);
        _suppress = false;
    }

    public void RefreshTelemetry(TelemetrySnapshot telemetry)
    {
        // Refresh live running indicator subtly
        var next = ShellShortcutHelper.SnapshotNormalizedRunningProcesses();
        if (!next.SetEquals(_runningSnapshot))
        {
            _runningSnapshot = next;
            RebuildRulesList(_vm.State.AppBinding, _vm.IsLightTheme);
        }
    }

    public void OnThemeChanged(bool isLightTheme) => RefreshFromState(_vm.State);

    private void RebuildRulesList(AppBindingConfig cfg, bool light)
    {
        RulesListPanel.Children.Clear();
        bool empty = cfg.Rules.Count == 0;
        EmptyStatePanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RulesScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (empty)
        {
            BindingStatusText.Text = "将 .exe 或桌面快捷方式 (.lnk) 拖至下方即可添加";
            return;
        }

        int runningMatched = cfg.Rules.Count(r => r.Enabled && _runningSnapshot.Contains(AppBindingEvaluator.NormalizeProcessKey(r.ProcessName)));
        BindingStatusText.Text = runningMatched > 0
            ? $"当前有 {runningMatched} 个绑定程序正在运行中"
            : $"已配置 {cfg.Rules.Count} 条规则 · 支持继续拖入 .exe / .lnk 添加";

        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var amberFg = ThemeBrushHelper.Get("AccentAmberBrush", light);
        var amberWash = ThemeBrushHelper.Get("AccentAmberWashBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        for (int i = 0; i < cfg.Rules.Count; i++)
        {
            var rule = cfg.Rules[i];
            bool isRunning = rule.Enabled && _runningSnapshot.Contains(AppBindingEvaluator.NormalizeProcessKey(rule.ProcessName));

            var row = new Grid
            {
                Padding = new Thickness(24, 14, 24, 14),
                BorderBrush = hairline,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Background = isRunning ? tealWash : transparent,
                ColumnSpacing = 14
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 1. App monogram badge
            var badge = new Border
            {
                Width = 34,
                Height = 34,
                Background = isRunning ? tealWash : ThemeBrushHelper.Get("SurfaceSubtleBrush", light),
                BorderBrush = isRunning ? tealFg : hairlineStrong,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center
            };
            string initial = string.IsNullOrWhiteSpace(rule.AppName) ? "A" : rule.AppName.Trim()[..1].ToUpperInvariant();
            badge.Child = new TextBlock
            {
                Text = initial,
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = isRunning ? tealFg : primaryFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(badge, 0);
            row.Children.Add(badge);

            // 2. App Name + Process Name + Live Running Tag
            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleLine.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rule.AppName) ? rule.ProcessName : rule.AppName,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primaryFg
            });
            if (isRunning)
            {
                titleLine.Children.Add(new TextBlock
                {
                    Text = "● 运行中",
                    FontSize = 11.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = tealFg,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            infoStack.Children.Add(titleLine);

            string subPath = string.IsNullOrWhiteSpace(rule.ExecutablePath) ? rule.ProcessName : $"{rule.ProcessName}  ·  {rule.ExecutablePath}";
            infoStack.Children.Add(new TextBlock
            {
                Text = subPath,
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 11,
                Foreground = mutedFg,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(infoStack, 1);
            row.Children.Add(infoStack);

            // 3. Target Operating Mode ComboBox
            var modeCombo = new ComboBox
            {
                Style = (Style)Application.Current.Resources["FlatSelectStyle"],
                MinWidth = 112,
                VerticalAlignment = VerticalAlignment.Center
            };
            modeCombo.Items.Add(new ComboBoxItem { Content = "办公静音", Tag = "Office" });
            modeCombo.Items.Add(new ComboBoxItem { Content = "智能均衡", Tag = "Balanced" });
            modeCombo.Items.Add(new ComboBoxItem { Content = "狂暴性能", Tag = "Turbo" });
            modeCombo.Items.Add(new ComboBoxItem { Content = "自定义模式", Tag = "Custom" });
            modeCombo.SelectedIndex = Math.Clamp((int)rule.TargetMode, 0, 3);
            string ruleId = rule.Id;
            modeCombo.SelectionChanged += async (_, _) =>
            {
                if (_suppress) return;
                if ((modeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() is string tag && Enum.TryParse<OperatingMode>(tag, out var m))
                    await UpdateRuleAsync(ruleId, r => r with { TargetMode = m });
            };
            Grid.SetColumn(modeCombo, 2);
            row.Children.Add(modeCombo);

            // 4. Optional FanBoost Pill Toggle
            var boostBtn = new Button
            {
                Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                VerticalAlignment = VerticalAlignment.Center,
                Background = rule.EnableFanBoost ? amberWash : transparent,
                BorderBrush = rule.EnableFanBoost ? amberFg : hairlineStrong
            };
            ToolTipService.SetToolTip(boostBtn, "启动该程序时同步开启一键强冷");
            var boostContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            boostContent.Children.Add(new LucideIcon { Glyph = LucideGlyph.Wind, IconSize = 13, Foreground = rule.EnableFanBoost ? amberFg : mutedFg });
            boostContent.Children.Add(new TextBlock { Text = "强冷", FontSize = 12, Foreground = rule.EnableFanBoost ? amberFg : primaryFg });
            boostBtn.Content = boostContent;
            BezierMotionSystem.AttachFlatButtonMotion(boostBtn);
            boostBtn.Click += async (_, _) => await UpdateRuleAsync(ruleId, r => r with { EnableFanBoost = !r.EnableFanBoost });
            Grid.SetColumn(boostBtn, 3);
            row.Children.Add(boostBtn);

            // 5. Rule Enable Switch
            var sw = new FluidPillSwitch { IsLightTheme = light, VerticalAlignment = VerticalAlignment.Center };
            sw.SetStateSilently(rule.Enabled);
            sw.Toggled += async (_, _) => await UpdateRuleAsync(ruleId, r => r with { Enabled = sw.IsOn });
            Grid.SetColumn(sw, 4);
            row.Children.Add(sw);

            // 6. Delete Button
            var delBtn = new Button
            {
                Style = (Style)Application.Current.Resources["FlatLinkButtonStyle"],
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(delBtn, "移除规则");
            delBtn.Content = new LucideIcon { Glyph = LucideGlyph.Trash, IconSize = 14, Foreground = mutedFg };
            delBtn.Click += async (_, _) => await RemoveRuleAsync(ruleId);
            Grid.SetColumn(delBtn, 5);
            row.Children.Add(delBtn);

            RulesListPanel.Children.Add(row);
        }
    }

    private async Task AddRuleFromPathAsync(string filePath)
    {
        var resolved = ShellShortcutHelper.ResolveExecutableOrShortcut(filePath);
        if (resolved is null)
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "无法识别该文件",
                Subtitle = "请选择或拖入 .exe 可执行程序或指向 .exe 的 .lnk 快捷方式",
                AccentHex = "#F59E0B"
            });
            return;
        }
        await AddDiscoveredAppAsync(resolved);
    }

    private async Task AddDiscoveredAppAsync(ShellShortcutHelper.DiscoveredApp app)
    {
        var cfg = _vm.State.AppBinding;
        string norm = AppBindingEvaluator.NormalizeProcessKey(app.ProcessName);
        if (cfg.Rules.Any(r => AppBindingEvaluator.NormalizeProcessKey(r.ProcessName) == norm))
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "该程序已在列表中",
                Subtitle = $"{app.AppName} ({app.ProcessName}) 已存在绑定规则",
                AccentHex = "#F59E0B"
            });
            return;
        }

        var nextRules = cfg.Rules.ToList();
        nextRules.Add(new AppProfileBindingRule
        {
            AppName = app.AppName,
            ProcessName = app.ProcessName,
            ExecutablePath = app.ExecutablePath,
            TargetMode = OperatingMode.Turbo,
            EnableFanBoost = false,
            Enabled = true
        });
        await _vm.UpdateAppBindingsAsync(cfg with { Rules = nextRules }, new HardwareOsdEvent
        {
            Title = "已添加应用绑定",
            Subtitle = $"{app.AppName} → 狂暴性能（可在列表随时调整）",
            AccentHex = "#14B8A6"
        });
    }

    private async Task UpdateRuleAsync(string id, Func<AppProfileBindingRule, AppProfileBindingRule> transform)
    {
        var cfg = _vm.State.AppBinding;
        var next = cfg.Rules.Select(r => r.Id == id ? transform(r) : r).ToList();
        await _vm.UpdateAppBindingsAsync(cfg with { Rules = next });
    }

    private async Task RemoveRuleAsync(string id)
    {
        var cfg = _vm.State.AppBinding;
        var next = cfg.Rules.Where(r => r.Id != id).ToList();
        await _vm.UpdateAppBindingsAsync(cfg with { Rules = next }, new HardwareOsdEvent
        {
            Title = "已移除应用规则",
            Subtitle = "后续启动该程序将不再自动切换性能模式"
        });
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private async void GlobalSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await _vm.UpdateAppBindingsAsync(_vm.State.AppBinding with { GlobalEnabled = GlobalBindingSwitch.IsOn }, new HardwareOsdEvent
        {
            Title = GlobalBindingSwitch.IsOn ? "应用自动切换已开启" : "应用自动切换已暂停",
            Subtitle = GlobalBindingSwitch.IsOn ? "检测到绑定程序启动时将自动应用目标模式" : "不再根据程序启动自动更改性能模式"
        });
    }

    private async void NotifySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await _vm.UpdateAppBindingsAsync(_vm.State.AppBinding with { NotifyOnSwitch = NotifySwitch.IsOn }, new HardwareOsdEvent
        {
            Title = NotifySwitch.IsOn ? "已开启切换通知" : "已关闭切换通知",
            Subtitle = NotifySwitch.IsOn ? "自动切换或还原模式时将弹出右下角系统通知" : "自动切换时将静默生效"
        });
    }

    private void TestToast_Click(object sender, RoutedEventArgs e)
    {
        bool ok = WindowsToastNotifier.ShowNotification(
            "应用绑定通知测试",
            "检测到绑定程序启动后，系统将在屏幕右下角以该样式提醒您",
            "test-toast");
        if (!ok)
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "Windows 系统通知调用失败",
                Subtitle = "请检查 Windows 通知与专注助手设置",
                AccentHex = "#F59E0B"
            });
        }
    }

    // Native Win32 File Open Dialog (works 100% cleanly in Unpackaged WinUI 3 with zero COM picker quirks!)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAME
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public string? lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAME ofn);

    private async void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = App.CurrentMainWindow is not null ? WindowNative.GetWindowHandle(App.CurrentMainWindow) : IntPtr.Zero;
        const int maxChars = 4096;
        IntPtr buf = Marshal.AllocHGlobal(maxChars * 2);
        try
        {
            Marshal.WriteInt16(buf, 0);
            var ofn = new OPENFILENAME
            {
                lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                hwndOwner = hwnd,
                lpstrFilter = "可执行程序与快捷方式 (*.exe;*.lnk)\0*.exe;*.lnk\0应用程序 (*.exe)\0*.exe\0快捷方式 (*.lnk)\0*.lnk\0\0",
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrTitle = "选择要绑定性能模式的程序或游戏",
                Flags = 0x00080000 | 0x00001000 | 0x00000800 | 0x00100000 // EXPLORER | FILEMUSTEXIST | PATHMUSTEXIST | NODEREFERENCELINKS (so we can preserve .lnk friendly name!)
            };

            string? picked = await Task.Run(() =>
            {
                if (GetOpenFileNameW(ref ofn))
                    return Marshal.PtrToStringUni(buf);
                return null;
            });

            if (!string.IsNullOrWhiteSpace(picked))
                await AddRuleFromPathAsync(picked);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void OpenRunningPicker_Click(object sender, RoutedEventArgs e)
    {
        RunningAppsListPanel.Children.Clear();
        bool light = _vm.IsLightTheme;
        var apps = ShellShortcutHelper.GetRunningUserApps();
        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);

        if (apps.Count == 0)
        {
            RunningAppsListPanel.Children.Add(new TextBlock
            {
                Text = "暂未检测到可添加的运行中桌面程序，您可以点击「添加程序」浏览选择。",
                FontSize = 12.5,
                Foreground = mutedFg,
                Margin = new Thickness(20, 24, 20, 24),
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            foreach (var app in apps)
            {
                var row = new Grid
                {
                    Padding = new Thickness(20, 12, 20, 12),
                    BorderBrush = hairline,
                    BorderThickness = new Thickness(0, 0, 0, 1)
                };
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Margin = new Thickness(0, 0, 84, 0) };
                info.Children.Add(new TextBlock { Text = app.AppName, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = primaryFg, TextTrimming = TextTrimming.CharacterEllipsis });
                info.Children.Add(new TextBlock { Text = app.ProcessName, FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 11, Foreground = mutedFg });
                row.Children.Add(info);

                var addBtn = new Button
                {
                    Content = "添加",
                    Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = tealFg,
                    BorderBrush = tealFg
                };
                var captured = app;
                addBtn.Click += async (_, _) =>
                {
                    CloseRunningPicker();
                    await AddDiscoveredAppAsync(captured);
                };
                row.Children.Add(addBtn);
                RunningAppsListPanel.Children.Add(row);
            }
        }

        RunningPickerBackdrop.Visibility = Visibility.Visible;
        BezierMotionSystem.AnimateModalVisibility(RunningPickerBackdrop, RunningPickerPanel, show: true);
    }

    private void CloseRunningPicker()
    {
        BezierMotionSystem.AnimateModalVisibility(RunningPickerBackdrop, RunningPickerPanel, show: false);
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(160);
        t.IsRepeating = false;
        t.Tick += (_, _) => RunningPickerBackdrop.Visibility = Visibility.Collapsed;
        t.Start();
    }

    private void CloseRunningPicker_Click(object sender, RoutedEventArgs e) => CloseRunningPicker();
    private void RunningPickerBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseRunningPicker();
    private void StopProp_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void DropRoot_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "添加到应用绑定";
            e.DragUIOverride.IsCaptionVisible = true;
            DragOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    private void DropRoot_DragLeave(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
    }

    private async void DropRoot_Drop(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is StorageFile file && !string.IsNullOrEmpty(file.Path))
                    await AddRuleFromPathAsync(file.Path);
            }
        }
        catch { }
    }
}

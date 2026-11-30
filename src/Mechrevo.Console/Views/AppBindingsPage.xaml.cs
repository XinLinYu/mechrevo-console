using System.Runtime.InteropServices;
using Mechrevo.Console.Services;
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
    private sealed class ImportRowState
    {
        public required DiscoveredPlatformGame Game { get; init; }
        public required bool AlreadyBound { get; set; }
        public bool Selected { get; set; }
        public int SelectedCandidateIndex { get; set; }

        public DiscoveredExecutableCandidate ActiveCandidate =>
            Game.Candidates[Math.Clamp(SelectedCandidateIndex, 0, Game.Candidates.Count - 1)];
    }

    private readonly MainViewModel _vm;
    private readonly Action<string> _navigate;
    private bool _suppress = true;
    private bool _hasShown;
    private bool _refreshingSnapshot;
    private HashSet<string> _runningSnapshot = new(StringComparer.OrdinalIgnoreCase);

    // Platform game import modal state
    private CancellationTokenSource? _scanCts;
    private List<ImportRowState> _importRows = new();
    private string _activeImportFilter = "All";

    public AppBindingsPage(MainViewModel vm, Action<string> navigate)
    {
        InitializeComponent();
        _vm = vm;
        _navigate = navigate;

        BezierMotionSystem.AttachFlatButtonMotion(BackBtn, BackIco, hoverNudgeX: -3f, hoverNudgeY: 0f);
        BezierMotionSystem.AttachFlatButtonMotion(ImportGamesBtn, ImportGamesIco);
        BezierMotionSystem.AttachFlatButtonMotion(BrowseExeBtn);
        BezierMotionSystem.AttachFlatButtonMotion(PickRunningBtn);
        BezierMotionSystem.AttachFlatButtonMotion(RescanGamesBtn, RescanGamesIco);
        BezierMotionSystem.AttachFlatButtonMotion(ConfirmImportBtn);

        Loaded += async (_, _) =>
        {
            RefreshFromState(_vm.State);
            if (_hasShown)
                BezierMotionSystem.AnimateArchitecturalReveal(new UIElement[] { BandHeader, BandToolbar, RulesScroll });
            _hasShown = true;
            await RefreshRunningSnapshotAsync();
        };

        Unloaded += (_, _) => CancelActiveScan();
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
        // Refresh live running indicator strictly off the UI thread
        _ = RefreshRunningSnapshotAsync();
    }

    private async Task RefreshRunningSnapshotAsync()
    {
        if (_refreshingSnapshot) return;
        _refreshingSnapshot = true;
        try
        {
            var next = await Task.Run(ShellShortcutHelper.SnapshotNormalizedRunningProcesses);
            if (!next.SetEquals(_runningSnapshot))
            {
                _runningSnapshot = next;
                RebuildRulesList(_vm.State.AppBinding, _vm.IsLightTheme);
            }
        }
        catch { }
        finally
        {
            _refreshingSnapshot = false;
        }
    }

    public void OnThemeChanged(bool isLightTheme)
    {
        RefreshFromState(_vm.State);
        if (PlatformImportBackdrop.Visibility == Visibility.Visible && _importRows.Count > 0)
            RebuildImportRowsUi();
    }

    private void RebuildRulesList(AppBindingConfig cfg, bool light)
    {
        RulesListPanel.Children.Clear();
        bool empty = cfg.Rules.Count == 0;
        EmptyStatePanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RulesScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (empty)
        {
            BindingStatusText.Text = "可一键导入 Steam / Epic / Ubisoft / EA 游戏，或直接拖入 .exe / .lnk";
            return;
        }

        int runningMatched = cfg.Rules.Count(r => r.Enabled && _runningSnapshot.Contains(AppBindingEvaluator.NormalizeProcessKey(r.ProcessName)));
        BindingStatusText.Text = runningMatched > 0
            ? $"当前有 {runningMatched} 个绑定程序正在运行中"
            : $"已配置 {cfg.Rules.Count} 条规则 · 支持一键导入或继续拖入添加";

        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var tealWashStrong = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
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

            // 1. App real executable icon (instant monogram fallback -> async native .exe icon)
            var badge = new Border
            {
                Width = 34,
                Height = 34,
                Background = isRunning ? tealWash : subtleBg,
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
            AppIconHelper.ApplyExecutableIconAsync(badge, rule.ExecutablePath, 22, DispatcherQueue);
            Grid.SetColumn(badge, 0);
            row.Children.Add(badge);

            // 2. App Name + Source Platform Tag + Live Running Tag + Process Path
            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleLine.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rule.AppName) ? rule.ProcessName : rule.AppName,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primaryFg
            });
            if (!string.IsNullOrWhiteSpace(rule.SourcePlatform))
            {
                var platPill = new Border
                {
                    Background = tealWash,
                    BorderBrush = hairlineStrong,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(6, 1, 6, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = rule.SourcePlatform,
                        FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                        FontSize = 10.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = tealFg
                    }
                };
                titleLine.Children.Add(platPill);
            }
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

            // 4. Optional FanBoost Pill Toggle (unified Emerald Teal accent)
            var boostBtn = new Button
            {
                Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
                VerticalAlignment = VerticalAlignment.Center,
                Background = rule.EnableFanBoost ? tealWashStrong : transparent,
                BorderBrush = rule.EnableFanBoost ? tealFg : hairlineStrong
            };
            ToolTipService.SetToolTip(boostBtn, "启动该程序时同步开启一键强冷");
            var boostContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            boostContent.Children.Add(new LucideIcon { Glyph = LucideGlyph.Wind, IconSize = 13, Foreground = rule.EnableFanBoost ? tealFg : mutedFg });
            boostContent.Children.Add(new TextBlock { Text = "强冷", FontSize = 12, Foreground = rule.EnableFanBoost ? tealFg : primaryFg });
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

    #region Platform Game Import Modal (Steam / Epic / Ubisoft / EA)

    private void OpenPlatformImport_Click(object sender, RoutedEventArgs e)
    {
        _activeImportFilter = "All";
        PlatformImportBackdrop.Visibility = Visibility.Visible;
        BezierMotionSystem.AnimateModalVisibility(PlatformImportBackdrop, PlatformImportPanel, show: true);
        _ = RunPlatformScanAsync();
    }

    private void RescanPlatformGames_Click(object sender, RoutedEventArgs e) => _ = RunPlatformScanAsync();

    private void CancelPlatformScan_Click(object sender, RoutedEventArgs e) => CancelActiveScan();

    private void CancelActiveScan()
    {
        var cts = _scanCts;
        _scanCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        BezierMotionSystem.StopSpinnerRotation(ImportScanSpinner);
    }

    private async Task RunPlatformScanAsync()
    {
        CancelActiveScan();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        _importRows = new List<ImportRowState>();
        ImportFilterStrip.Visibility = Visibility.Collapsed;
        ImportNoticeBanner.Visibility = Visibility.Collapsed;
        ImportResultsScroll.Visibility = Visibility.Collapsed;
        ImportEmptyPanel.Visibility = Visibility.Collapsed;
        ImportScanningPanel.Visibility = Visibility.Visible;
        RescanGamesBtn.IsEnabled = false;
        ConfirmImportBtn.IsEnabled = false;
        ConfirmImportText.Text = "扫描中...";
        ImportScanProgressBar.Value = 0;
        ImportScanStageText.Text = "正在扫描本机已安装的平台游戏...";
        ImportScanSubText.Text = "仅读取官方元数据，单目录 1.5 秒 / 总计 8 秒超时保护";
        BezierMotionSystem.StartSpinnerRotation(ImportScanSpinner);

        var progress = new Progress<PlatformScanProgress>(p =>
        {
            if (cts.IsCancellationRequested) return;
            ImportScanStageText.Text = p.StageMessage;
            ImportScanProgressBar.Value = p.CompletedPlatforms;
            ImportScanSubText.Text = p.DiscoveredCount > 0
                ? $"已发现 {p.DiscoveredCount} 款游戏（{p.CompletedPlatforms}/{p.TotalPlatforms} 平台）"
                : $"正在读取官方安装记录（{p.CompletedPlatforms}/{p.TotalPlatforms} 平台）";
        });

        PlatformScanResult result;
        try
        {
            result = await PlatformGameDiscovery.ScanAsync(
                new PlatformScanOptions(
                    GlobalTimeoutMs: 8000,
                    PerPlatformTimeoutMs: 4000,
                    PerDirectoryTimeoutMs: 1500,
                    MaxDepth: 3,
                    MaxFilesPerGameDir: 400),
                progress,
                cts.Token);
        }
        catch
        {
            result = new PlatformScanResult(Array.Empty<DiscoveredPlatformGame>(), Array.Empty<PlatformScanStatus>(), false, true, TimeSpan.Zero);
        }
        finally
        {
            BezierMotionSystem.StopSpinnerRotation(ImportScanSpinner);
            RescanGamesBtn.IsEnabled = true;
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanCts = null;
                cts.Dispose();
            }
        }

        if (PlatformImportBackdrop.Visibility != Visibility.Visible)
            return;

        ImportScanningPanel.Visibility = Visibility.Collapsed;

        // Build row models against current bound process keys (never overwrite existing user rules)
        var existingProcKeys = new HashSet<string>(
            _vm.State.AppBinding.Rules.Select(r => AppBindingEvaluator.NormalizeProcessKey(r.ProcessName)),
            StringComparer.OrdinalIgnoreCase);

        _importRows = result.Games.Select(g =>
        {
            bool bound = existingProcKeys.Contains(AppBindingEvaluator.NormalizeProcessKey(g.SelectedProcessName));
            return new ImportRowState
            {
                Game = g,
                AlreadyBound = bound,
                Selected = !bound,
                SelectedCandidateIndex = 0
            };
        }).ToList();

        // Notice banner for timeout / partial platform errors / manual cancel
        var noticeParts = new List<string>();
        if (result.Cancelled)
        {
            noticeParts.Add(_importRows.Count > 0
                ? $"已手动取消扫描，已保留此前发现的 {_importRows.Count} 款游戏"
                : "已手动取消扫描");
        }
        else if (result.TimedOut)
        {
            noticeParts.Add(_importRows.Count > 0
                ? $"扫描触发 8 秒超时保护已自动中止，已保留发现的 {_importRows.Count} 款游戏"
                : "扫描触发 8 秒超时保护并已自动中止，请稍后重试或手动添加");
        }
        else
        {
            var timedOutPlats = result.PlatformStatuses.Where(s => s.TimedOut).Select(s => s.PlatformName).ToList();
            var errorPlats = result.PlatformStatuses.Where(s => !s.TimedOut && !string.IsNullOrWhiteSpace(s.ErrorMessage)).Select(s => s.PlatformName).ToList();
            if (timedOutPlats.Count > 0)
                noticeParts.Add($"{string.Join(" / ", timedOutPlats)} 扫描超时已跳过，其余平台结果已保留");
            if (errorPlats.Count > 0)
                noticeParts.Add($"{string.Join(" / ", errorPlats)} 读取受限，其余平台结果已保留");
        }

        if (noticeParts.Count > 0)
        {
            ImportNoticeText.Text = string.Join("；", noticeParts);
            ImportNoticeBanner.Visibility = Visibility.Visible;
        }

        if (_importRows.Count == 0)
        {
            ImportFilterStrip.Visibility = Visibility.Collapsed;
            ImportResultsScroll.Visibility = Visibility.Collapsed;
            ImportEmptyPanel.Visibility = Visibility.Visible;
            ImportEmptyTitle.Text = result.Cancelled
                ? "已取消扫描"
                : (result.TimedOut ? "扫描已超时中止" : "未检测到可导入的平台游戏");
            ImportEmptySubtitle.Text = result.Cancelled
                ? "您随时可以点击「重新扫描」，或手动选择游戏可执行文件。"
                : "未在 Steam、Epic、Ubisoft Connect 或 EA App 的本地安装记录中发现有效游戏主程序，您也可以直接手动添加程序。";
            UpdateImportSummaryAndConfirmButton();
            return;
        }

        ImportFilterStrip.Visibility = Visibility.Visible;
        ImportResultsScroll.Visibility = Visibility.Visible;
        ImportEmptyPanel.Visibility = Visibility.Collapsed;

        UpdateFilterCounts();
        RebuildImportRowsUi();
    }

    private void UpdateFilterCounts()
    {
        int total = _importRows.Count;
        int steam = _importRows.Count(r => r.Game.Platform == GamePlatform.Steam);
        int epic = _importRows.Count(r => r.Game.Platform == GamePlatform.Epic);
        int ubi = _importRows.Count(r => r.Game.Platform == GamePlatform.Ubisoft);
        int ea = _importRows.Count(r => r.Game.Platform == GamePlatform.EA);

        FilterBtn_All.Content = $"全部 ({total})";
        FilterBtn_Steam.Content = $"Steam ({steam})";
        FilterBtn_Epic.Content = $"Epic ({epic})";
        FilterBtn_Ubisoft.Content = $"Ubisoft ({ubi})";
        FilterBtn_EA.Content = $"EA ({ea})";

        bool light = _vm.IsLightTheme;
        var actBg = ThemeBrushHelper.Get("AccentTealWashStrongBrush", light);
        var actFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var normFg = ThemeBrushHelper.Get("TextSecondaryBrush", light);
        var normBorder = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        Button[] btns = { FilterBtn_All, FilterBtn_Steam, FilterBtn_Epic, FilterBtn_Ubisoft, FilterBtn_EA };
        foreach (var b in btns)
        {
            bool act = string.Equals(b.Tag?.ToString(), _activeImportFilter, StringComparison.OrdinalIgnoreCase);
            b.Background = act ? actBg : transparent;
            b.BorderBrush = act ? actFg : normBorder;
            b.Foreground = act ? actFg : normFg;
        }
    }

    private IEnumerable<ImportRowState> GetFilteredImportRows() => _activeImportFilter switch
    {
        "Steam" => _importRows.Where(r => r.Game.Platform == GamePlatform.Steam),
        "Epic" => _importRows.Where(r => r.Game.Platform == GamePlatform.Epic),
        "Ubisoft" => _importRows.Where(r => r.Game.Platform == GamePlatform.Ubisoft),
        "EA" => _importRows.Where(r => r.Game.Platform == GamePlatform.EA),
        _ => _importRows
    };

    private void RebuildImportRowsUi()
    {
        ImportGamesListPanel.Children.Clear();
        UpdateFilterCounts();

        bool light = _vm.IsLightTheme;
        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);
        var tealWash = ThemeBrushHelper.Get("AccentTealWashBrush", light);
        var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
        var transparent = new SolidColorBrush(Colors.Transparent);

        var existingProcKeys = new HashSet<string>(
            _vm.State.AppBinding.Rules.Select(r => AppBindingEvaluator.NormalizeProcessKey(r.ProcessName)),
            StringComparer.OrdinalIgnoreCase);

        var filtered = GetFilteredImportRows().ToList();
        if (filtered.Count == 0)
        {
            ImportGamesListPanel.Children.Add(new TextBlock
            {
                Text = "当前筛选平台下未发现已安装游戏。",
                FontSize = 12.5,
                Foreground = mutedFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(20, 40, 20, 40)
            });
            UpdateImportSummaryAndConfirmButton();
            return;
        }

        foreach (var item in filtered)
        {
            var activeCand = item.ActiveCandidate;
            item.AlreadyBound = existingProcKeys.Contains(AppBindingEvaluator.NormalizeProcessKey(activeCand.FileName));
            if (item.AlreadyBound) item.Selected = false;

            var row = new Grid
            {
                Padding = new Thickness(20, 11, 20, 11),
                BorderBrush = hairline,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Background = item.AlreadyBound ? subtleBg : transparent,
                Opacity = item.AlreadyBound ? 0.65 : 1.0,
                ColumnSpacing = 12
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new CheckBox
            {
                IsChecked = item.Selected,
                IsEnabled = !item.AlreadyBound,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            var captured = item;
            cb.Checked += (_, _) => { captured.Selected = true; UpdateImportSummaryAndConfirmButton(); };
            cb.Unchecked += (_, _) => { captured.Selected = false; UpdateImportSummaryAndConfirmButton(); };
            Grid.SetColumn(cb, 0);
            row.Children.Add(cb);

            // Real game executable icon (Gamepad outline fallback -> async .exe icon, updates on candidate change)
            var gameIconBox = new Border
            {
                Width = 34,
                Height = 34,
                Background = subtleBg,
                BorderBrush = hairlineStrong,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new LucideIcon
                {
                    Glyph = LucideGlyph.Gamepad,
                    IconSize = 16,
                    Foreground = mutedFg
                }
            };
            AppIconHelper.ApplyExecutableIconAsync(gameIconBox, activeCand.FullPath, 24, DispatcherQueue);
            Grid.SetColumn(gameIconBox, 1);
            row.Children.Add(gameIconBox);

            // Title + Platform pill + Bound tag + Process path
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            topLine.Children.Add(new TextBlock
            {
                Text = item.Game.GameName,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primaryFg,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            topLine.Children.Add(new Border
            {
                Background = tealWash,
                BorderBrush = hairlineStrong,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.Game.PlatformName,
                    FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = tealFg
                }
            });
            if (item.AlreadyBound)
            {
                topLine.Children.Add(new TextBlock
                {
                    Text = "已绑定",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = tealFg,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            info.Children.Add(topLine);

            var subText = new TextBlock
            {
                Text = $"{activeCand.FileName}  ·  {item.Game.InstallDirectory}",
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 10.5,
                Foreground = mutedFg,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            info.Children.Add(subText);
            Grid.SetColumn(info, 2);
            row.Children.Add(info);

            // Multi-exe candidate selector when >1 candidate exists for an unbound game
            if (!item.AlreadyBound && item.Game.Candidates.Count > 1)
            {
                var exeCombo = new ComboBox
                {
                    Style = (Style)Application.Current.Resources["FlatSelectStyle"],
                    MinWidth = 160,
                    MaxWidth = 210,
                    Height = 28,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ToolTipService.SetToolTip(exeCombo, "检测到多个候选程序，可按需手动切换游戏主进程");
                foreach (var c in item.Game.Candidates)
                    exeCombo.Items.Add(new ComboBoxItem { Content = c.FileName });
                exeCombo.SelectedIndex = Math.Clamp(item.SelectedCandidateIndex, 0, item.Game.Candidates.Count - 1);
                exeCombo.SelectionChanged += (_, _) =>
                {
                    if (exeCombo.SelectedIndex < 0) return;
                    captured.SelectedCandidateIndex = exeCombo.SelectedIndex;
                    var nextCand = captured.ActiveCandidate;
                    bool nowBound = existingProcKeys.Contains(AppBindingEvaluator.NormalizeProcessKey(nextCand.FileName));
                    captured.AlreadyBound = nowBound;
                    if (nowBound)
                    {
                        captured.Selected = false;
                        cb.IsChecked = false;
                        cb.IsEnabled = false;
                    }
                    else
                    {
                        cb.IsEnabled = true;
                    }
                    subText.Text = $"{nextCand.FileName}  ·  {captured.Game.InstallDirectory}";
                    gameIconBox.Child = new LucideIcon { Glyph = LucideGlyph.Gamepad, IconSize = 16, Foreground = mutedFg };
                    AppIconHelper.ApplyExecutableIconAsync(gameIconBox, nextCand.FullPath, 24, DispatcherQueue);
                    UpdateImportSummaryAndConfirmButton();
                };
                Grid.SetColumn(exeCombo, 3);
                row.Children.Add(exeCombo);
            }
            else if (item.AlreadyBound)
            {
                var boundLbl = new TextBlock
                {
                    Text = "跳过（保留现有配置）",
                    FontSize = 11,
                    Foreground = mutedFg,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(boundLbl, 3);
                row.Children.Add(boundLbl);
            }

            ImportGamesListPanel.Children.Add(row);
        }

        UpdateImportSummaryAndConfirmButton();
    }

    private void UpdateImportSummaryAndConfirmButton()
    {
        int totalSelected = _importRows.Count(r => r.Selected && !r.AlreadyBound);
        var filteredSelectable = GetFilteredImportRows().Where(r => !r.AlreadyBound).ToList();
        bool allFilteredSelected = filteredSelectable.Count > 0 && filteredSelectable.All(r => r.Selected);

        ImportSelectionSummary.Text = $"已选 {totalSelected} 款";
        ImportToggleAllText.Text = allFilteredSelected ? "取消全选" : "全选当前";
        ImportToggleAllBtn.IsEnabled = filteredSelectable.Count > 0;

        ConfirmImportText.Text = $"导入所选 ({totalSelected})";
        ConfirmImportBtn.IsEnabled = totalSelected > 0;
    }

    private void ImportFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _activeImportFilter = tag;
            RebuildImportRowsUi();
        }
    }

    private void ImportToggleAll_Click(object sender, RoutedEventArgs e)
    {
        var selectable = GetFilteredImportRows().Where(r => !r.AlreadyBound).ToList();
        if (selectable.Count == 0) return;
        bool shouldSelect = !selectable.All(r => r.Selected);
        foreach (var r in selectable) r.Selected = shouldSelect;
        RebuildImportRowsUi();
    }

    private async void ConfirmPlatformImport_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _importRows.Where(r => r.Selected && !r.AlreadyBound).ToList();
        if (chosen.Count == 0) return;

        var defaultMode = (ImportDefaultModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() is string mTag &&
                          Enum.TryParse<OperatingMode>(mTag, out var parsedMode)
            ? parsedMode
            : OperatingMode.Turbo;
        bool defaultBoost = ImportDefaultBoostCheck.IsChecked == true;

        var cfg = _vm.State.AppBinding;
        var existingKeys = new HashSet<string>(
            cfg.Rules.Select(r => AppBindingEvaluator.NormalizeProcessKey(r.ProcessName)),
            StringComparer.OrdinalIgnoreCase);

        var nextRules = cfg.Rules.ToList();
        int importedCount = 0;

        foreach (var item in chosen)
        {
            var cand = item.ActiveCandidate;
            string procKey = AppBindingEvaluator.NormalizeProcessKey(cand.FileName);
            if (string.IsNullOrEmpty(procKey) || !existingKeys.Add(procKey))
                continue;

            nextRules.Add(new AppProfileBindingRule
            {
                AppName = item.Game.GameName,
                ProcessName = cand.FileName,
                ExecutablePath = cand.FullPath,
                SourcePlatform = item.Game.PlatformName,
                TargetMode = defaultMode,
                EnableFanBoost = defaultBoost,
                Enabled = true
            });
            importedCount++;
        }

        if (importedCount == 0)
        {
            ClosePlatformImport();
            return;
        }

        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { ConfirmImportBtn, RescanGamesBtn },
            async () =>
            {
                await _vm.UpdateAppBindingsAsync(cfg with { Rules = nextRules }, new HardwareOsdEvent
                {
                    Title = $"已导入 {importedCount} 款平台游戏",
                    Subtitle = $"默认绑定：{MainViewModel.GetModeFullTitle(defaultMode)}{(defaultBoost ? " + 一键强冷" : "")}（可在列表随时调整）",
                    AccentHex = "#14B8A6"
                });
            },
            iconToSpin: ConfirmImportIco);

        ClosePlatformImport();
    }

    private void ClosePlatformImport()
    {
        CancelActiveScan();
        BezierMotionSystem.AnimateModalVisibility(PlatformImportBackdrop, PlatformImportPanel, show: false);
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(160);
        t.IsRepeating = false;
        t.Tick += (_, _) => PlatformImportBackdrop.Visibility = Visibility.Collapsed;
        t.Start();
    }

    private void ClosePlatformImport_Click(object sender, RoutedEventArgs e) => ClosePlatformImport();
    private void PlatformImportBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => ClosePlatformImport();

    private void SwitchToManualBrowse_Click(object sender, RoutedEventArgs e)
    {
        ClosePlatformImport();
        BrowseExe_Click(sender, e);
    }

    #endregion

    private async Task AddRuleFromPathAsync(string filePath)
    {
        var resolved = await Task.Run(() => ShellShortcutHelper.ResolveExecutableOrShortcut(filePath));
        if (resolved is null)
        {
            _vm.TriggerOsd(new HardwareOsdEvent
            {
                Title = "无法识别该文件",
                Subtitle = "请选择或拖入 .exe 可执行程序或指向 .exe 的 .lnk 快捷方式",
                AccentHex = "#F43F5E"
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
                AccentHex = "#14B8A6"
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
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { GlobalBindingSwitch },
            () => _vm.UpdateAppBindingsAsync(_vm.State.AppBinding with { GlobalEnabled = GlobalBindingSwitch.IsOn }, new HardwareOsdEvent
            {
                Title = GlobalBindingSwitch.IsOn ? "应用自动切换已开启" : "应用自动切换已暂停",
                Subtitle = GlobalBindingSwitch.IsOn ? "检测到绑定程序启动时将自动应用目标模式" : "不再根据程序启动自动更改性能模式"
            }));
    }

    private async void NotifySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        await UiAsyncHelper.RunBusyControlsAsync(
            DispatcherQueue,
            new Control[] { NotifySwitch },
            () => _vm.UpdateAppBindingsAsync(_vm.State.AppBinding with { NotifyOnSwitch = NotifySwitch.IsOn }, new HardwareOsdEvent
            {
                Title = NotifySwitch.IsOn ? "已开启切换通知" : "已关闭切换通知",
                Subtitle = NotifySwitch.IsOn ? "自动切换或还原模式时将弹出右下角系统通知" : "自动切换时将静默生效"
            }));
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
                Flags = 0x00080000 | 0x00001000 | 0x00000800 | 0x00100000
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

    private async void OpenRunningPicker_Click(object sender, RoutedEventArgs e)
    {
        RunningAppsListPanel.Children.Clear();
        RunningAppsScroll.Visibility = Visibility.Collapsed;
        RunningAppsLoadingPanel.Visibility = Visibility.Visible;
        RunningPickerBackdrop.Visibility = Visibility.Visible;
        BezierMotionSystem.AnimateModalVisibility(RunningPickerBackdrop, RunningPickerPanel, show: true);
        BezierMotionSystem.StartSpinnerRotation(RunningAppsLoadingSpin);

        List<ShellShortcutHelper.DiscoveredApp> apps;
        try
        {
            apps = await Task.Run(ShellShortcutHelper.GetRunningUserApps);
        }
        catch
        {
            apps = new List<ShellShortcutHelper.DiscoveredApp>();
        }
        finally
        {
            BezierMotionSystem.StopSpinnerRotation(RunningAppsLoadingSpin);
            RunningAppsLoadingPanel.Visibility = Visibility.Collapsed;
            RunningAppsScroll.Visibility = Visibility.Visible;
        }

        if (RunningPickerBackdrop.Visibility != Visibility.Visible)
            return;

        bool light = _vm.IsLightTheme;
        var hairline = ThemeBrushHelper.Get("HairlineBrush", light);
        var primaryFg = ThemeBrushHelper.Get("TextPrimaryBrush", light);
        var mutedFg = ThemeBrushHelper.Get("TextMutedBrush", light);
        var tealFg = ThemeBrushHelper.Get("AccentTealBrush", light);

        if (apps.Count == 0)
        {
            RunningAppsListPanel.Children.Add(new TextBlock
            {
                Text = "暂未检测到可添加的运行中桌面程序，您可以点击「导入平台游戏」或「添加程序」。",
                FontSize = 12.5,
                Foreground = mutedFg,
                Margin = new Thickness(20, 24, 20, 24),
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            var hairlineStrong = ThemeBrushHelper.Get("HairlineStrongBrush", light);
            var subtleBg = ThemeBrushHelper.Get("SurfaceSubtleBrush", light);
            foreach (var app in apps)
            {
                var row = new Grid
                {
                    Padding = new Thickness(20, 11, 20, 11),
                    BorderBrush = hairline,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    ColumnSpacing = 12
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var appIconBox = new Border
                {
                    Width = 32,
                    Height = 32,
                    Background = subtleBg,
                    BorderBrush = hairlineStrong,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(app.AppName) ? "A" : app.AppName.Trim()[..1].ToUpperInvariant(),
                        FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                        FontSize = 13,
                        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                        Foreground = primaryFg,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                AppIconHelper.ApplyExecutableIconAsync(appIconBox, app.ExecutablePath, 22, DispatcherQueue);
                Grid.SetColumn(appIconBox, 0);
                row.Children.Add(appIconBox);

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                info.Children.Add(new TextBlock { Text = app.AppName, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = primaryFg, TextTrimming = TextTrimming.CharacterEllipsis });
                info.Children.Add(new TextBlock { Text = app.ProcessName, FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 11, Foreground = mutedFg });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var addBtn = new Button
                {
                    Content = "添加",
                    Style = (Style)Application.Current.Resources["FlatActionButtonStyle"],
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
                Grid.SetColumn(addBtn, 2);
                row.Children.Add(addBtn);
                RunningAppsListPanel.Children.Add(row);
            }
        }
    }

    private void CloseRunningPicker()
    {
        BezierMotionSystem.StopSpinnerRotation(RunningAppsLoadingSpin);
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

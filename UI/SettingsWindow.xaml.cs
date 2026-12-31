using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;
using GlassDesk.Models;
using GlassDesk.Services;

namespace GlassDesk.UI;

/// <summary>
/// GlassDesk 现代化分栏式液态控制中心（左分类导航 + 右精炼卡片 + 一键脱敏诊断导出）。
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly SolidColorBrush ActiveBd = CreateFrozen(Color.FromRgb(122, 178, 255));
    private static readonly SolidColorBrush ActiveBg = CreateFrozen(Color.FromRgb(38, 56, 92));
    private static readonly SolidColorBrush IdleBd = CreateFrozen(Color.FromRgb(54, 70, 102));
    private static readonly SolidColorBrush IdleBg = CreateFrozen(Color.FromRgb(30, 38, 59));
    private static readonly SolidColorBrush NavActiveBg = CreateFrozen(Color.FromRgb(34, 48, 80));
    private static readonly SolidColorBrush NavActiveBd = CreateFrozen(Color.FromRgb(86, 134, 214));
    private static readonly SolidColorBrush NavActiveFg = CreateFrozen(Color.FromRgb(245, 249, 255));
    private static readonly SolidColorBrush NavIdleFg = CreateFrozen(Color.FromRgb(186, 202, 232));

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly GlassConfig _config;
    private readonly Action<bool> _applyVisuals;
    private readonly Action _applySystemSwitches;
    private readonly Action<string> _switchLayout;
    private readonly Action<bool> _setAllCollapsed;
    private readonly Action _refreshDesktop;
    private readonly Action _autoClassifyDesktop;
    private readonly Action<string>? _createCategoryFromSettings;
    private readonly Action _moveFencesNextScreen;
    private readonly Action _restoreNative;
    private readonly Action _exitApp;
    private bool _loading = true;
    private int _activePage;

    public SettingsWindow(
        GlassConfig config,
        Action<bool> applyVisuals,
        Action applySystemSwitches,
        Action<string> switchLayout,
        Action<bool> setAllCollapsed,
        Action refreshDesktop,
        Action autoClassifyDesktop,
        Action<string>? createCategoryFromSettings,
        Action moveFencesNextScreen,
        Action restoreNative,
        Action exitApp)
    {
        InitializeComponent();
        _config = config;
        _applyVisuals = applyVisuals;
        _applySystemSwitches = applySystemSwitches;
        _switchLayout = switchLayout;
        _setAllCollapsed = setAllCollapsed;
        _refreshDesktop = refreshDesktop;
        _autoClassifyDesktop = autoClassifyDesktop;
        _createCategoryFromSettings = createCategoryFromSettings;
        _moveFencesNextScreen = moveFencesNextScreen;
        _restoreNative = restoreNative;
        _exitApp = exitApp;

        Closing += (_, e) =>
        {
            e.Cancel = true;
            Hide();
        };

        // 按当前主屏逻辑分辨率自动适配控制中心宽高，确保 720P/1366×768 笔记本与 4K 大屏都恰到好处
        var (winW, winH) = ResponsiveLayout.ComputeSettingsWindowSize(
            SystemParameters.PrimaryScreenWidth,
            SystemParameters.PrimaryScreenHeight);
        Width = winW;
        Height = winH;

        SwitchPage(0);
        SyncFromConfig();
    }

    private void SwitchPage(int idx)
    {
        _activePage = idx;
        PageAppearance.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageDock.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageDesktop.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageGameIme.Visibility = idx == 3 ? Visibility.Visible : Visibility.Collapsed;
        PageSecurity.Visibility = idx == 4 ? Visibility.Visible : Visibility.Collapsed;

        var navs = new[] { NavAppearance, NavDock, NavDesktop, NavGameIme, NavSecurity };
        for (int i = 0; i < navs.Length; i++)
        {
            bool active = i == idx;
            navs[i].Tag = active ? "Active" : null;
            navs[i].Background = active ? NavActiveBg : Brushes.Transparent;
            navs[i].BorderBrush = active ? NavActiveBd : Brushes.Transparent;
            navs[i].Foreground = active ? NavActiveFg : NavIdleFg;
        }
        PageScroll.ScrollToTop();
        if (idx == 4) RefreshLiveStatsPanel();
    }

    private void NavAppearance_Click(object sender, RoutedEventArgs e) => SwitchPage(0);
    private void NavDock_Click(object sender, RoutedEventArgs e) => SwitchPage(1);
    private void NavDesktop_Click(object sender, RoutedEventArgs e) => SwitchPage(2);
    private void NavGameIme_Click(object sender, RoutedEventArgs e) => SwitchPage(3);
    private void NavSecurity_Click(object sender, RoutedEventArgs e) => SwitchPage(4);

    public void SyncFromConfig(int desktopCount = 0)
    {
        _loading = true;
        SliderOpacity.Value = _config.GlassOpacity;
        SliderGlow.Value = _config.BorderGlow;
        SliderIconSize.Value = _config.IconSize;
        SliderStripIconSize.Value = Math.Clamp(_config.ConsoleStripIconSize, 48, 160);
        SliderStripHeaderFont.Value = Math.Clamp(_config.ConsoleStripHeaderFontSize, 14, 34);
        SliderStripAppNameFont.Value = Math.Clamp(_config.ConsoleStripAppNameFontSize, 11, 28);
        SliderDockScale.Value = Math.Clamp(_config.DockScale, 0.70, 1.65);
        SliderDockMargin.Value = Math.Clamp(_config.DockBottomMargin, 0, 48);
        SliderDockMagnify.Value = Math.Clamp(_config.DockMagnifyScale, 1.15, 1.65);
        SliderDockMagnify.IsEnabled = _config.DockMagnifyEnabled;
        SliderAppsOffset.Value = Math.Clamp(_config.DockAppsOffsetX, -400, 400);
        SliderIslandGap.Value = Math.Clamp(_config.DockIslandGap, 4, 36);
        SliderIslandGap.IsEnabled = _config.DockSplitIslands;

        ChkHideShortcutArrows.IsChecked = _config.HideShortcutArrows;
        ChkShowClock.IsChecked = _config.ShowDesktopClock;
        ChkStripFillIcons.IsChecked = _config.ConsoleStripFillIcons;
        ChkStripDefaultFocus.IsChecked = _config.ConsoleStripDefaultFocusEnabled;
        ChkStripShowNames.IsChecked = _config.ConsoleStripShowCardNames;
        ChkAutoRollUp.IsChecked = _config.AutoRollUpFences;
        ChkHideDesktopIcons.IsChecked = _config.HideNativeDesktopIcons;
        ChkEnableDock.IsChecked = _config.EnableDock;
        ChkSplitIslands.IsChecked = _config.DockSplitIslands;
        ChkShowLeftIsland.IsChecked = _config.DockShowLeftIsland;
        ChkShowRightIsland.IsChecked = _config.DockShowRightIsland;
        ChkUnifiedTrack.IsChecked = _config.DockUnifiedTrackEnabled;
        ChkDragReorder.IsChecked = _config.DockDragReorderEnabled;
        ChkGroupSameApp.IsChecked = _config.GroupSameAppWindows;
        ChkDockMagnify.IsChecked = _config.DockMagnifyEnabled;
        ChkHoverLabel.IsChecked = _config.DockHoverLabelEnabled;
        ChkSideAnimations.IsChecked = _config.DockSideAnimationsEnabled;
        ChkMessageBadge.IsChecked = _config.DockMessageBadgeEnabled;
        ChkHideTaskbar.IsChecked = _config.HideNativeTaskbar;
        ChkHideTaskbar.IsEnabled = _config.EnableDock;
        ChkReleaseWorkArea.IsChecked = _config.ReleaseTaskbarWorkArea;
        ChkReleaseWorkArea.IsEnabled = _config.EnableDock && _config.HideNativeTaskbar;
        ChkFullscreenHide.IsChecked = _config.DockAutoHideInFullscreen;
        ChkAutoSwitchIme.IsChecked = _config.AutoSwitchInputMethod;
        ChkEdgeAutoHide.IsChecked = _config.DockAutoHideEdge;
        ChkAutoStart.IsChecked = _config.StartWithWindows;

        UpdateValueLabels();
        UpdateInkModeButtons();
        UpdateFontStyleButtons();
        UpdateAppsAlignButtons();
        UpdateFpsModeButtons();
        UpdatePreviewModeButtons();
        UpdateLayoutButtons();
        UpdateStripEffectButtons();
        UpdateStripCountButtons();

        int primaryHz = Win32.GetMonitorRefreshRate(Forms.Screen.PrimaryScreen?.DeviceName);
        double gateMs = DockWindow.ComputeAdaptiveFrameIntervalMs(primaryHz, _config.DockFrameRateMode);
        string fpsDesc = gateMs <= 0.1 ? $"当前主屏 {primaryHz} Hz · 原生满帧同步" : $"当前主屏 {primaryHz} Hz · 自动匹配 ~{Math.Round(1000.0 / (gateMs / 0.82))}fps";
        RefreshRateHintText.Text = $"动画刷新率策略（{fpsDesc}，多屏各自独立适配）";

        int memCount = _config.AppLastInputMemory?.Count ?? 0;
        ImeMemoryHint.Text = $"已自动记住 {memCount} 个软件的输入法习惯 · 右键 Dock 图标可强制锁定";
        if (desktopCount > 0)
        {
            DiagText.Text = $"布局 {_config.LayoutMode} · 主题 {_config.ThemePreset} · 已收纳 {desktopCount} 项 · 所有设置自动原子保存";
        }
        if (_activePage == 4) RefreshLiveStatsPanel();
        _loading = false;
    }

    private void RefreshLiveStatsPanel()
    {
        var s = DiagnosticExporter.CaptureLiveStats();
        int hz = Win32.GetMonitorRefreshRate(Forms.Screen.PrimaryScreen?.DeviceName);
        LiveStatsText.Text =
            $"主进程内存：{s.PrivateMB:0.0} MB（工作集 {s.WorkingSetMB:0.0} MB） · 句柄：{s.Handles} · GDI：{s.Gdi} · USER：{s.User}\n" +
            $"守护进程（--tray-guard）：{(s.HasGuard ? $"在线保护中（{s.GuardMB:0.0} MB）" : "待命")} · GPU 驱动：纯软件 0% 显存 · 主屏：{hz} Hz";
        SidebarStatusText.Text = $"内存 {s.PrivateMB:0.0} MB · 0% GPU";
    }

    private void UpdateValueLabels()
    {
        ValOpacity.Text = $"{Math.Round(_config.GlassOpacity * 100)}%";
        ValGlow.Text = $"{Math.Round(_config.BorderGlow * 100)}%";
        ValIconSize.Text = $"{Math.Round(_config.IconSize)} px";
        ValStripIconSize.Text = $"{Math.Round(_config.ConsoleStripIconSize)} px";
        ValStripHeaderFont.Text = $"{Math.Round(_config.ConsoleStripHeaderFontSize)} px";
        ValStripAppNameFont.Text = $"{Math.Round(_config.ConsoleStripAppNameFontSize)} px";
        UpdateStripAutoDimHint();
        ValDockScale.Text = $"{Math.Round(_config.DockScale * 100)}%";
        ValDockMargin.Text = $"{Math.Round(_config.DockBottomMargin)} px";
        ValDockMagnify.Text = _config.DockMagnifyEnabled ? $"{Math.Round(_config.DockMagnifyScale * 100)}%" : "已关闭";
        ValAppsOffset.Text = $"{Math.Round(_config.DockAppsOffsetX):+#;-#;0} px";
        ValIslandGap.Text = _config.DockSplitIslands ? $"{Math.Round(_config.DockIslandGap)} px" : "未拆分";
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        bool iconChanged = Math.Abs(_config.IconSize - Math.Round(SliderIconSize.Value)) > 0.1
            || Math.Abs(_config.ConsoleStripIconSize - Math.Round(SliderStripIconSize.Value)) >= 1.5
            || Math.Abs(_config.ConsoleStripHeaderFontSize - Math.Round(SliderStripHeaderFont.Value)) >= 0.5
            || Math.Abs(_config.ConsoleStripAppNameFontSize - Math.Round(SliderStripAppNameFont.Value)) >= 0.5
            || Math.Abs(_config.DockScale - Math.Round(SliderDockScale.Value, 2)) >= 0.05
            || Math.Abs(_config.DockMagnifyScale - Math.Round(SliderDockMagnify.Value, 2)) >= 0.05;
        _config.GlassOpacity = Math.Round(SliderOpacity.Value, 2);
        _config.BorderGlow = Math.Round(SliderGlow.Value, 2);
        _config.IconSize = Math.Round(SliderIconSize.Value);
        _config.ConsoleStripIconSize = Math.Round(SliderStripIconSize.Value);
        _config.ConsoleStripHeaderFontSize = Math.Round(SliderStripHeaderFont.Value);
        _config.ConsoleStripAppNameFontSize = Math.Round(SliderStripAppNameFont.Value);
        _config.DockScale = Math.Round(SliderDockScale.Value, 2);
        _config.DockBottomMargin = Math.Round(SliderDockMargin.Value);
        _config.DockMagnifyScale = Math.Round(SliderDockMagnify.Value, 2);
        _config.DockAppsOffsetX = Math.Round(SliderAppsOffset.Value);
        _config.DockIslandGap = Math.Round(SliderIslandGap.Value);
        UpdateValueLabels();
        _applyVisuals(iconChanged);
    }

    private void ClearImeMemoryBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.AppLastInputMemory.Clear();
        SyncFromConfig();
        _applySystemSwitches();
    }

    private void FullWidthDockBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.DockCustomWidth = 9999;
        _config.DockBottomMargin = 0;
        SyncFromConfig();
        _applyVisuals(false);
    }

    private void ResetDockSizeBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.DockScale = 1.0;
        _config.DockCustomWidth = 0;
        _config.DockBottomMargin = 6;
        SyncFromConfig();
        _applyVisuals(false);
    }

    private void Switch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.HideShortcutArrows = ChkHideShortcutArrows.IsChecked == true;
        _config.ShowDesktopClock = ChkShowClock.IsChecked == true;
        _config.ConsoleStripFillIcons = ChkStripFillIcons.IsChecked == true;
        _config.ConsoleStripDefaultFocusEnabled = ChkStripDefaultFocus.IsChecked == true;
        _config.ConsoleStripShowCardNames = ChkStripShowNames.IsChecked == true;
        _config.AutoRollUpFences = ChkAutoRollUp.IsChecked == true;
        _config.HideNativeDesktopIcons = ChkHideDesktopIcons.IsChecked == true;
        _config.EnableDock = ChkEnableDock.IsChecked == true;
        _config.DockSplitIslands = ChkSplitIslands.IsChecked == true;
        _config.DockShowLeftIsland = ChkShowLeftIsland.IsChecked == true;
        _config.DockShowRightIsland = ChkShowRightIsland.IsChecked == true;
        _config.DockUnifiedTrackEnabled = ChkUnifiedTrack.IsChecked == true;
        _config.DockDragReorderEnabled = ChkDragReorder.IsChecked == true;
        _config.GroupSameAppWindows = ChkGroupSameApp.IsChecked == true;
        _config.DockMagnifyEnabled = ChkDockMagnify.IsChecked == true;
        _config.DockHoverLabelEnabled = ChkHoverLabel.IsChecked == true;
        _config.DockSideAnimationsEnabled = ChkSideAnimations.IsChecked == true;
        _config.DockMessageBadgeEnabled = ChkMessageBadge.IsChecked == true;
        SliderDockMagnify.IsEnabled = _config.DockMagnifyEnabled;
        SliderIslandGap.IsEnabled = _config.DockSplitIslands;
        UpdateValueLabels();
        _config.HideNativeTaskbar = ChkHideTaskbar.IsChecked == true;
        _config.ReleaseTaskbarWorkArea = ChkReleaseWorkArea.IsChecked == true;
        _config.DockAutoHideInFullscreen = ChkFullscreenHide.IsChecked == true;
        _config.AutoSwitchInputMethod = ChkAutoSwitchIme.IsChecked == true;
        _config.DockAutoHideEdge = ChkEdgeAutoHide.IsChecked == true;
        _config.StartWithWindows = ChkAutoStart.IsChecked == true;
        ChkHideTaskbar.IsEnabled = _config.EnableDock;
        ChkReleaseWorkArea.IsEnabled = _config.EnableDock && _config.HideNativeTaskbar;
        _applySystemSwitches();
    }

    private void ApplyPreset(string preset, double opacity, double glow)
    {
        _config.ThemePreset = preset;
        _config.GlassOpacity = opacity;
        _config.BorderGlow = glow;
        SyncFromConfig();
        _applyVisuals(true);
    }

    private void ThemeCrystal_Click(object sender, RoutedEventArgs e) => ApplyPreset("crystal", 0.22, 0.65);
    private void ThemeSakura_Click(object sender, RoutedEventArgs e) => ApplyPreset("sakura", 0.26, 0.68);
    private void ThemeObsidian_Click(object sender, RoutedEventArgs e) => ApplyPreset("obsidian", 0.46, 0.44);
    private void ThemeTransparent_Click(object sender, RoutedEventArgs e)
    {
        _config.DockInkMode = "auto";
        ApplyPreset("sakura", 0.0, 0.0);
    }

    private static void StyleToggleBtn(Button btn, bool active)
    {
        btn.BorderBrush = active ? ActiveBd : IdleBd;
        btn.Background = active ? ActiveBg : IdleBg;
    }

    private void InkAuto_Click(object sender, RoutedEventArgs e) => SetDockInkMode("auto");
    private void InkDark_Click(object sender, RoutedEventArgs e) => SetDockInkMode("dark");
    private void InkLight_Click(object sender, RoutedEventArgs e) => SetDockInkMode("light");

    private void SetDockInkMode(string mode)
    {
        _config.DockInkMode = mode;
        UpdateInkModeButtons();
        _applyVisuals(true);
    }

    private void UpdateInkModeButtons()
    {
        string cur = (_config.DockInkMode ?? "auto").ToLowerInvariant();
        StyleToggleBtn(BtnInkAuto, cur == "auto");
        StyleToggleBtn(BtnInkDark, cur == "dark");
        StyleToggleBtn(BtnInkLight, cur == "light");
    }

    private void FontYahei_Click(object sender, RoutedEventArgs e) => SetFontPreset("yahei");
    private void FontHei_Click(object sender, RoutedEventArgs e) => SetFontPreset("hei");
    private void FontDengxian_Click(object sender, RoutedEventArgs e) => SetFontPreset("dengxian");
    private void FontKaiti_Click(object sender, RoutedEventArgs e) => SetFontPreset("kaiti");
    private void FontFangsong_Click(object sender, RoutedEventArgs e) => SetFontPreset("fangsong");
    private void FontMono_Click(object sender, RoutedEventArgs e) => SetFontPreset("mono");

    private void SetFontPreset(string preset)
    {
        _config.FontPreset = FontStyleHelper.NormalizeFontPreset(preset);
        UpdateFontStyleButtons();
        _applyVisuals(true);
    }

    private void ClarityCrisp_Click(object sender, RoutedEventArgs e) => SetFontClarityMode("crisp");
    private void ClarityOutline_Click(object sender, RoutedEventArgs e) => SetFontClarityMode("outline");
    private void ClarityClean_Click(object sender, RoutedEventArgs e) => SetFontClarityMode("clean");

    private void SetFontClarityMode(string mode)
    {
        _config.FontClarityMode = FontStyleHelper.NormalizeClarityMode(mode);
        UpdateFontStyleButtons();
        _applyVisuals(true);
    }

    private void UpdateFontStyleButtons()
    {
        string fp = FontStyleHelper.NormalizeFontPreset(_config.FontPreset);
        string cm = FontStyleHelper.NormalizeClarityMode(_config.FontClarityMode);
        StyleToggleBtn(BtnFontYahei, fp == "yahei");
        StyleToggleBtn(BtnFontHei, fp == "hei");
        StyleToggleBtn(BtnFontDengxian, fp == "dengxian");
        StyleToggleBtn(BtnFontKaiti, fp == "kaiti");
        StyleToggleBtn(BtnFontFangsong, fp == "fangsong");
        StyleToggleBtn(BtnFontMono, fp == "mono");
        StyleToggleBtn(BtnClarityCrisp, cm == "crisp");
        StyleToggleBtn(BtnClarityOutline, cm == "outline");
        StyleToggleBtn(BtnClarityClean, cm == "clean");
    }

    private void AppsAlignCenter_Click(object sender, RoutedEventArgs e) => SetAppsAlignment("center");
    private void AppsAlignLeft_Click(object sender, RoutedEventArgs e) => SetAppsAlignment("left");
    private void AppsAlignRight_Click(object sender, RoutedEventArgs e) => SetAppsAlignment("right");

    private void SetAppsAlignment(string align)
    {
        _config.DockAppsAlignment = align;
        _config.DockAppsOffsetX = 0;
        SyncFromConfig();
        _applyVisuals(false);
    }

    private void ResetAppsOffsetBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.DockAppsAlignment = "center";
        _config.DockAppsOffsetX = 0;
        SyncFromConfig();
        _applyVisuals(false);
    }

    private void UpdateAppsAlignButtons()
    {
        string a = (_config.DockAppsAlignment ?? "center").ToLowerInvariant();
        StyleToggleBtn(BtnAppsAlignCenter, a == "center");
        StyleToggleBtn(BtnAppsAlignLeft, a == "left");
        StyleToggleBtn(BtnAppsAlignRight, a == "right");
    }

    private void FpsAuto_Click(object sender, RoutedEventArgs e) => SetFpsMode("auto");
    private void Fps60_Click(object sender, RoutedEventArgs e) => SetFpsMode("60");
    private void FpsNative_Click(object sender, RoutedEventArgs e) => SetFpsMode("native");

    private void SetFpsMode(string mode)
    {
        _config.DockFrameRateMode = mode;
        SyncFromConfig();
        _applyVisuals(false);
    }

    private void UpdateFpsModeButtons()
    {
        string m = (_config.DockFrameRateMode ?? "auto").ToLowerInvariant();
        StyleToggleBtn(BtnFpsAuto, m == "auto");
        StyleToggleBtn(BtnFps60, m == "60");
        StyleToggleBtn(BtnFpsNative, m == "native");
    }

    private void PreviewMulti_Click(object sender, RoutedEventArgs e) => SetPreviewMode("multi");
    private void PreviewAll_Click(object sender, RoutedEventArgs e) => SetPreviewMode("all");
    private void PreviewOff_Click(object sender, RoutedEventArgs e) => SetPreviewMode("off");

    private void SetPreviewMode(string mode)
    {
        _config.DockWindowPreviewMode = mode;
        UpdatePreviewModeButtons();
        _applyVisuals(false);
    }

    private void UpdatePreviewModeButtons()
    {
        string m = (_config.DockWindowPreviewMode ?? "multi").ToLowerInvariant();
        StyleToggleBtn(BtnPreviewMulti, m == "multi");
        StyleToggleBtn(BtnPreviewAll, m == "all");
        StyleToggleBtn(BtnPreviewOff, m == "off");
    }

    private void AutoClassifyBtn_Click(object sender, RoutedEventArgs e) => _autoClassifyDesktop();

    private void CreateCategoryBtn_Click(object sender, RoutedEventArgs e)
    {
        string? name = InputPromptDialog.Show("新建自定义分类", "输入新分类名称（如：设计素材、我的工具、常用游戏）：", "", "创建");
        if (!string.IsNullOrWhiteSpace(name))
        {
            _createCategoryFromSettings?.Invoke(name);
        }
    }

    private void RefreshDiagBtn_Click(object sender, RoutedEventArgs e) => RefreshLiveStatsPanel();

    private void ExportDiagBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string filePath = DiagnosticExporter.ExportToFile(_config);
            ExportResultText.Text = $"✓ 已导出脱敏诊断报告：{filePath}（已自动在文件夹中为你选中，可直接发送排查）";
            ExportResultText.Visibility = Visibility.Visible;
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ExportResultText.Text = $"导出失败：{ex.Message}";
            ExportResultText.Visibility = Visibility.Visible;
        }
    }

    private void LayoutTabbed_Click(object sender, RoutedEventArgs e) => _switchLayout("tabbed");
    private void LayoutDual_Click(object sender, RoutedEventArgs e) => _switchLayout("dual");
    private void LayoutQuad_Click(object sender, RoutedEventArgs e) => _switchLayout("quad");
    private void LayoutPs5Strip_Click(object sender, RoutedEventArgs e) => _switchLayout("ps5strip");
    private void LayoutPs4Strip_Click(object sender, RoutedEventArgs e) => _switchLayout("ps4strip");
    private void LayoutQuadStrip_Click(object sender, RoutedEventArgs e) => _switchLayout("quadstrip");

    private void UpdateLayoutButtons()
    {
        string l = (_config.LayoutMode ?? "tabbed").ToLowerInvariant();
        StyleToggleBtn(BtnLayoutTabbed, l == "tabbed");
        StyleToggleBtn(BtnLayoutDual, l == "dual");
        StyleToggleBtn(BtnLayoutQuad, l == "quad");
        StyleToggleBtn(BtnLayoutPs5, l == "ps5strip");
        StyleToggleBtn(BtnLayoutPs4, l == "ps4strip");
        StyleToggleBtn(BtnLayoutQuadStrip, l == "quadstrip");
    }

    private void StripEffectNative_Click(object sender, RoutedEventArgs e) => SetStripEffectMode("native");
    private void StripEffectWave_Click(object sender, RoutedEventArgs e) => SetStripEffectMode("wave");
    private void StripEffectNone_Click(object sender, RoutedEventArgs e) => SetStripEffectMode("none");

    private void StripCountAuto_Click(object sender, RoutedEventArgs e) => SetStripVisibleCount(0);
    private void StripCount4_Click(object sender, RoutedEventArgs e) => SetStripVisibleCount(4);
    private void StripCount5_Click(object sender, RoutedEventArgs e) => SetStripVisibleCount(5);
    private void StripCount6_Click(object sender, RoutedEventArgs e) => SetStripVisibleCount(6);
    private void StripCount8_Click(object sender, RoutedEventArgs e) => SetStripVisibleCount(8);
    private void StripCount10_Click(object sender, RoutedEventArgs e) => SetStripVisibleCount(10);

    private void SetStripVisibleCount(int count)
    {
        _config.ConsoleStripVisibleCount = count;
        UpdateStripCountButtons();
        UpdateStripAutoDimHint();
        _applyVisuals(true);
    }

    private void UpdateStripCountButtons()
    {
        int c = _config.ConsoleStripVisibleCount;
        StyleToggleBtn(BtnStripCountAuto, c == 0);
        StyleToggleBtn(BtnStripCount4, c == 4);
        StyleToggleBtn(BtnStripCount5, c == 5);
        StyleToggleBtn(BtnStripCount6, c == 6);
        StyleToggleBtn(BtnStripCount8, c == 8);
        StyleToggleBtn(BtnStripCount10, c == 10);
    }

    private void UpdateStripAutoDimHint()
    {
        bool isPs5 = !string.Equals(_config.LayoutMode, "ps4strip", StringComparison.OrdinalIgnoreCase);
        bool isQuadStrip = string.Equals(_config.LayoutMode, "quadstrip", StringComparison.OrdinalIgnoreCase);
        double sw = SystemParameters.PrimaryScreenWidth;
        double autoFrac = isQuadStrip ? (sw < 1160 ? 0.92 : 0.45) : 1.0;
        var m = ResponsiveLayout.ComputeConsoleStripMetrics(
            isPs5,
            sw,
            SystemParameters.PrimaryScreenHeight,
            _config.ConsoleStripIconSize,
            _config.ConsoleStripVisibleCount,
            _config.ConsoleStripShowCardNames,
            autoWidthFraction: autoFrac,
            headerFontPx: _config.ConsoleStripHeaderFontSize,
            appNameFontPx: _config.ConsoleStripAppNameFontSize);
        string capNote = (_config.ConsoleStripVisibleCount > 0 && m.VisibleCardCount < _config.ConsoleStripVisibleCount)
            ? $"（当前屏宽最多完整显示 {m.MaxFitCardCount} 个）"
            : string.Empty;
        string prefix = isQuadStrip ? "每条独立横条" : "自动计算精确框体";
        StripAutoDimHint.Text = $"{prefix}：{m.WindowWidth:0} × {m.WindowHeight:0} px · 每页 {m.VisibleCardCount} 个完整封面{capNote}";
    }

    private void ResetStripSizeBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.ConsoleStripIconSize = 100;
        _config.ConsoleStripVisibleCount = 0;
        _config.ConsoleStripHeaderFontSize = 26;
        _config.ConsoleStripAppNameFontSize = 21;
        SyncFromConfig();
        if (_config.LayoutMode.Equals("ps4strip", StringComparison.OrdinalIgnoreCase)
            || _config.LayoutMode.Equals("ps5strip", StringComparison.OrdinalIgnoreCase)
            || _config.LayoutMode.Equals("quadstrip", StringComparison.OrdinalIgnoreCase))
        {
            _switchLayout(_config.LayoutMode);
        }
        else
        {
            _applyVisuals(true);
        }
    }

    private void SetStripEffectMode(string mode)
    {
        _config.ConsoleStripEffectMode = mode;
        _config.Ps4StripWaveEnabled = mode != "none";
        UpdateStripEffectButtons();
        _applyVisuals(true);
    }

    private void UpdateStripEffectButtons()
    {
        string m = (_config.ConsoleStripEffectMode ?? "native").ToLowerInvariant();
        StyleToggleBtn(BtnStripEffectNative, m == "native");
        StyleToggleBtn(BtnStripEffectWave, m == "wave");
        StyleToggleBtn(BtnStripEffectNone, m == "none");
    }

    private void ExpandAllBtn_Click(object sender, RoutedEventArgs e) => _setAllCollapsed(false);
    private void CollapseAllBtn_Click(object sender, RoutedEventArgs e) => _setAllCollapsed(true);
    private void RefreshBtn_Click(object sender, RoutedEventArgs e) => _refreshDesktop();
    private void MoveFencesScreenBtn_Click(object sender, RoutedEventArgs e) => _moveFencesNextScreen();
    private void RestoreNativeBtn_Click(object sender, RoutedEventArgs e) => _restoreNative();
    private void ExitAppBtn_Click(object sender, RoutedEventArgs e) => _exitApp();

    private void OpenConfigDirBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", ConfigStore.ConfigDirectory) { UseShellExecute = true });
        }
        catch { }
    }
}

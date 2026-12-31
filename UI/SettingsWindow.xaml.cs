using System.Diagnostics;
using System.Windows;
using GlassDesk.Models;

namespace GlassDesk.UI;

/// <summary>
/// GlassDesk v3 实时可视化颜值与布局控制中心。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly GlassConfig _config;
    private readonly Action<bool> _applyVisuals;
    private readonly Action _applySystemSwitches;
    private readonly Action<string> _switchLayout;
    private readonly Action<bool> _setAllCollapsed;
    private readonly Action _refreshDesktop;
    private readonly Action _moveFencesNextScreen;
    private readonly Action _restoreNative;
    private readonly Action _exitApp;
    private bool _loading = true;

    public SettingsWindow(
        GlassConfig config,
        Action<bool> applyVisuals,
        Action applySystemSwitches,
        Action<string> switchLayout,
        Action<bool> setAllCollapsed,
        Action refreshDesktop,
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
        _moveFencesNextScreen = moveFencesNextScreen;
        _restoreNative = restoreNative;
        _exitApp = exitApp;

        Closing += (_, e) =>
        {
            e.Cancel = true;
            Hide();
        };

        SyncFromConfig();
    }

    public void SyncFromConfig(int desktopCount = 0)
    {
        _loading = true;
        SliderOpacity.Value = _config.GlassOpacity;
        SliderGlow.Value = _config.BorderGlow;
        SliderIconSize.Value = _config.IconSize;
        SliderDockScale.Value = Math.Clamp(_config.DockScale, 0.70, 1.65);
        SliderDockMargin.Value = Math.Clamp(_config.DockBottomMargin, 0, 48);

        ChkHideShortcutArrows.IsChecked = _config.HideShortcutArrows;
        ChkShowClock.IsChecked = _config.ShowDesktopClock;
        ChkAutoRollUp.IsChecked = _config.AutoRollUpFences;
        ChkHideDesktopIcons.IsChecked = _config.HideNativeDesktopIcons;
        ChkEnableDock.IsChecked = _config.EnableDock;
        ChkHideTaskbar.IsChecked = _config.HideNativeTaskbar;
        ChkHideTaskbar.IsEnabled = _config.EnableDock;
        ChkReleaseWorkArea.IsChecked = _config.ReleaseTaskbarWorkArea;
        ChkReleaseWorkArea.IsEnabled = _config.EnableDock && _config.HideNativeTaskbar;
        ChkFullscreenHide.IsChecked = _config.DockAutoHideInFullscreen;
        ChkAutoSwitchIme.IsChecked = _config.AutoSwitchInputMethod;
        ChkEdgeAutoHide.IsChecked = _config.DockAutoHideEdge;
        ChkAutoStart.IsChecked = _config.StartWithWindows;

        UpdateValueLabels();
        int memCount = _config.AppLastInputMemory?.Count ?? 0;
        ImeMemoryHint.Text = $"已自动记住 {memCount} 个软件的输入法习惯 · 右键 Dock 图标可强制锁定";
        if (desktopCount > 0)
        {
            DiagText.Text = $"布局 {_config.LayoutMode} · 主题 {_config.ThemePreset} · 已收纳 {desktopCount} 项 · 所有设置自动原子保存";
        }
        _loading = false;
    }

    private void UpdateValueLabels()
    {
        ValOpacity.Text = $"{Math.Round(_config.GlassOpacity * 100)}%";
        ValGlow.Text = $"{Math.Round(_config.BorderGlow * 100)}%";
        ValIconSize.Text = $"{Math.Round(_config.IconSize)} px";
        ValDockScale.Text = $"{Math.Round(_config.DockScale * 100)}%";
        ValDockMargin.Text = $"{Math.Round(_config.DockBottomMargin)} px";
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        bool iconChanged = Math.Abs(_config.IconSize - Math.Round(SliderIconSize.Value)) > 0.1
            || Math.Abs(_config.DockScale - Math.Round(SliderDockScale.Value, 2)) >= 0.08;
        _config.GlassOpacity = Math.Round(SliderOpacity.Value, 2);
        _config.BorderGlow = Math.Round(SliderGlow.Value, 2);
        _config.IconSize = Math.Round(SliderIconSize.Value);
        _config.DockScale = Math.Round(SliderDockScale.Value, 2);
        _config.DockBottomMargin = Math.Round(SliderDockMargin.Value);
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
        // 设置超大自定义宽触发满屏自动吸附（兼容所有分辨率与多屏），同时贴紧屏幕最底边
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
        _config.AutoRollUpFences = ChkAutoRollUp.IsChecked == true;
        _config.HideNativeDesktopIcons = ChkHideDesktopIcons.IsChecked == true;
        _config.EnableDock = ChkEnableDock.IsChecked == true;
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

    private void LayoutTabbed_Click(object sender, RoutedEventArgs e) => _switchLayout("tabbed");
    private void LayoutDual_Click(object sender, RoutedEventArgs e) => _switchLayout("dual");
    private void LayoutQuad_Click(object sender, RoutedEventArgs e) => _switchLayout("quad");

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

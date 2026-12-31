using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using GlassDesk.Interop;
using GlassDesk.Models;
using GlassDesk.Services;

namespace GlassDesk.UI;

/// <summary>
/// 桌面收纳盒。使用 WPF 分层窗口，让壁纸直接透过底色。
/// </summary>
public partial class FenceWindow : Window
{
    private const double CollapsedHeight = 46;

    public FenceConfig Fence { get; }
    private readonly GlassConfig _globalConfig;
    private readonly Action _onConfigChanged;
    private readonly Action<string, string> _onMoveItemToCategory;
    private readonly Action<string, string> _onPinToDock;
    private readonly Action<string> _onHideItem;
    private readonly Action _onOpenSettings;
    private readonly Action<FenceConfig> _onDeleteFence;
    private readonly Action<string, string>? _onRenameCategory;
    private readonly Func<string, FenceConfig?, CategoryDef?>? _onCreateCategory;
    private readonly Action<string>? _onDeleteCategory;
    private readonly Action<string?, string?, string?>? _onDesktopFilesChanged;

    private double _expandedHeight;
    private Point _dragStartPoint;
    private DesktopEntry? _dragCandidate;
    private Dictionary<string, IReadOnlyList<DesktopEntry>> _groupedEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<UIElement>> _categoryTileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _autoRollTimer;
    private readonly DispatcherTimer _dpiDebounceTimer;
    private bool _isDragging;
    private bool _pendingDpiRefresh;
    private long _lastResizeTick;
    private Win32.POINT _dragStartCursorPhys;
    private Win32.RECT _dragStartWinRect;
    public bool IsDragging => _isDragging;

    public FenceWindow(
        FenceConfig fence,
        GlassConfig globalConfig,
        Action onConfigChanged,
        Action<string, string> onMoveItemToCategory,
        Action<string, string> onPinToDock,
        Action<string> onHideItem,
        Action onOpenSettings,
        Action<FenceConfig> onDeleteFence,
        Action<string, string>? onRenameCategory = null,
        Func<string, FenceConfig?, CategoryDef?>? onCreateCategory = null,
        Action<string>? onDeleteCategory = null,
        Action<string?, string?, string?>? onDesktopFilesChanged = null)
    {
        InitializeComponent();
        ShowActivated = false;
        Fence = fence;
        _globalConfig = globalConfig;
        _onConfigChanged = onConfigChanged;
        _onMoveItemToCategory = onMoveItemToCategory;
        _onPinToDock = onPinToDock;
        _onHideItem = onHideItem;
        _onOpenSettings = onOpenSettings;
        _onDeleteFence = onDeleteFence;
        _onRenameCategory = onRenameCategory;
        _onCreateCategory = onCreateCategory;
        _onDeleteCategory = onDeleteCategory;
        _onDesktopFilesChanged = onDesktopFilesChanged;

        if (Fence.TabCategories.Count == 0)
        {
            Fence.TabCategories = [Fence.Id];
        }
        if (string.IsNullOrWhiteSpace(Fence.ActiveCategory)
            || !Fence.TabCategories.Contains(Fence.ActiveCategory, StringComparer.OrdinalIgnoreCase))
        {
            Fence.ActiveCategory = Fence.TabCategories[0];
        }

        _expandedHeight = Math.Max(180, fence.Height);
        Left = fence.Left;
        Top = fence.Top;
        Width = Math.Max(260, fence.Width);
        Height = fence.Collapsed ? CurrentCollapsedHeight : _expandedHeight;

        TitleText.Text = fence.Title;
        SetVectorHeaderIcon(fence.Icon);

        _autoRollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(480) };
        _autoRollTimer.Tick += (_, _) =>
        {
            _autoRollTimer.Stop();
            if (!_globalConfig.AutoRollUpFences || IsMouseOver || Fence.Collapsed) return;
            // 若用户正在拖拽图标或右键菜单正打开，推迟自动卷帘绝不打断操作
            if (_dragCandidate != null || IsAnyContextMenuOpen()) return;
            Fence.Collapsed = true;
            ApplyCollapseState(save: false);
        };

        MouseEnter += (_, _) =>
        {
            _autoRollTimer.Stop();
            if (_globalConfig.AutoRollUpFences && Fence.Collapsed)
            {
                Fence.Collapsed = false;
                ApplyCollapseState(save: false);
            }
        };
        MouseLeave += (_, _) =>
        {
            if (_globalConfig.AutoRollUpFences && !Fence.Collapsed)
            {
                _autoRollTimer.Stop();
                _autoRollTimer.Start();
            }
        };

        _dpiDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _dpiDebounceTimer.Tick += (_, _) =>
        {
            _dpiDebounceTimer.Stop();
            if (_isDragging) { _pendingDpiRefresh = true; return; }
            _pendingDpiRefresh = false;
            RenderHeaderTabsAndItems();
        };

        SourceInitialized += OnSourceInitialized;
        Deactivated += (_, _) => { if (_isDragging) EndManualDrag(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _isDragging) EndManualDrag(); };
        DpiChanged += (_, e) =>
        {
            // 跨 150%/100% 异构 DPI 屏幕或远程桌面切分辨率时严防无限重绘风暴：
            // 拖拽中完全推迟，松手停稳 450ms 后仅轻刷新一次高清图标
            if (Math.Abs(e.NewDpi.DpiScaleX - e.OldDpi.DpiScaleX) < 0.02) return;
            if (_isDragging)
            {
                _pendingDpiRefresh = true;
                return;
            }
            _dpiDebounceTimer.Stop();
            _dpiDebounceTimer.Start();
        };
        DragOver += OnFenceDragOver;
        Drop += OnFenceDrop;
        HeaderBar.MouseRightButtonUp += HeaderBar_MouseRightButtonUp;

        ApplyVisualStyle();
        ApplyCollapseState(save: false);
    }

    private bool _allowingZSync;
    private double _lastSampledBgLuminance = -1;
    private bool _lastResolvedLightInk;
    private long _lastBgSampleTick;

    private GlassPalette GetEffectivePalette()
    {
        var basePalette = GetThemePalette(_globalConfig.ThemePreset);
        bool useLight = GlassSurface.ResolveUseLightInk(
            basePalette.IsDark,
            _globalConfig.GlassOpacity,
            _globalConfig.DockInkMode,
            _lastSampledBgLuminance,
            _lastResolvedLightInk);
        _lastResolvedLightInk = useLight;
        return GlassSurface.AdaptPaletteForInk(basePalette, useLight);
    }

    public void SampleWallpaperLuminanceIfNeeded(bool force = false)
    {
        if (!string.Equals(_globalConfig.DockInkMode, "auto", StringComparison.OrdinalIgnoreCase)) return;
        if (_globalConfig.GlassOpacity >= 0.48) return;

        long now = Environment.TickCount64;
        if (!force && now - _lastBgSampleTick < 6000) return;
        _lastBgSampleTick = now;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !Win32.GetWindowRect(hwnd, out var rect)) return;

        double lum = GlassSurface.TrySampleDesktopBackgroundLuminance(
            rect.Left, rect.Top, Math.Max(40, rect.Width), Math.Max(40, rect.Height), (uint)Environment.ProcessId);
        if (lum < 0) return;

        var basePalette = GetThemePalette(_globalConfig.ThemePreset);
        bool prev = _lastResolvedLightInk;
        _lastSampledBgLuminance = lum;
        bool next = GlassSurface.ResolveUseLightInk(basePalette.IsDark, _globalConfig.GlassOpacity, _globalConfig.DockInkMode, lum, prev);
        if (next != prev)
        {
            _lastResolvedLightInk = next;
            ApplyVisualStyle(rebuildItems: true);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);

        _lastResolvedLightInk = GetThemePalette(_globalConfig.ThemePreset).IsDark;
        // 常驻 WS_EX_NOACTIVATE 确保点横条切分类/滚轮浏览绝不抢普通软件焦点、绝不被 Windows 顶到应用窗口头上挡鼠标
        Win32.MakeToolWindow(hwnd, noActivate: true);
        SyncAboveDesktopHost(Win32.FindDesktopHostWindow());
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SampleWallpaperLuminanceIfNeeded(force: true));
    }

    /// <summary>
    /// O(1) 级确保收纳盒永远紧贴桌面宿主正上方：按 Win+D 显示桌面或开动态壁纸绝不消失，平时绝不挡任何窗口。
    /// 拖拽移动期间自动暂停，绝不与跨屏/远程拖动冲突。
    /// </summary>
    public void SyncAboveDesktopHost(IntPtr desktopHost)
    {
        if (_isDragging) return;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || desktopHost == IntPtr.Zero) return;
        _allowingZSync = true;
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (Visibility != Visibility.Visible) Show();
            Win32.EnsureDirectlyAboveDesktopHost(hwnd, desktopHost);
        }
        finally
        {
            _allowingZSync = false;
        }
        SampleWallpaperLuminanceIfNeeded(force: false);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_WINDOWPOSCHANGING && !_allowingZSync)
        {
            // 非主动同步时保持现有 Z-order（SWP_NOZORDER），点盒子不盖住普通软件，也不把自己打回 Progman 后面
            var pos = Marshal.PtrToStructure<Win32.WINDOWPOS>(lParam);
            pos.flags |= Win32.SWP_NOZORDER;
            Marshal.StructureToPtr(pos, lParam, false);
        }
        else if (msg == Win32.WM_SYSCOMMAND && (wParam.ToInt32() & 0xFFF0) == Win32.SC_MINIMIZE)
        {
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 主题调色板：纯白冰晶浅玻璃 / 樱雾粉紫浅玻璃 / 暗夜黑曜深玻璃。
    /// </summary>
    public readonly record struct GlassPalette(
        bool IsDark,
        Color TopTint,
        Color BotTint,
        Color TextPrimary,
        Color TextSecondary,
        Color TextShadowColor,
        double TextShadowOpacity,
        Color HoverBg,
        Color ActiveTabBg,
        Color ActiveTabBorder,
        Color DividerColor);

    public static GlassPalette GetThemePalette(string? preset)
    {
        return (preset ?? "crystal").ToLowerInvariant() switch
        {
            "sakura" => new GlassPalette(
                IsDark: false,
                TopTint: Color.FromRgb(255, 244, 252),
                BotTint: Color.FromRgb(236, 224, 255),
                TextPrimary: Color.FromRgb(22, 14, 42),
                TextSecondary: Color.FromRgb(42, 28, 72),
                TextShadowColor: Colors.White,
                TextShadowOpacity: 0.92,
                HoverBg: Color.FromArgb(128, 255, 255, 255),
                ActiveTabBg: Color.FromArgb(178, 255, 255, 255),
                ActiveTabBorder: Color.FromArgb(200, 214, 176, 255),
                DividerColor: Color.FromArgb(88, 255, 255, 255)),

            "obsidian" => new GlassPalette(
                IsDark: true,
                TopTint: Color.FromRgb(24, 28, 44),
                BotTint: Color.FromRgb(14, 17, 30),
                TextPrimary: Color.FromRgb(252, 253, 255),
                TextSecondary: Color.FromRgb(208, 218, 240),
                TextShadowColor: Colors.Black,
                TextShadowOpacity: 0.85,
                HoverBg: Color.FromArgb(54, 255, 255, 255),
                ActiveTabBg: Color.FromArgb(62, 255, 255, 255),
                ActiveTabBorder: Color.FromArgb(125, 165, 195, 255),
                DividerColor: Color.FromArgb(38, 255, 255, 255)),

            _ => new GlassPalette( // crystal 纯白冰晶液态浅玻璃（默认，绝配明亮二次元壁纸）
                IsDark: false,
                TopTint: Color.FromRgb(255, 255, 255),
                BotTint: Color.FromRgb(236, 244, 255),
                TextPrimary: Color.FromRgb(14, 22, 40),
                TextSecondary: Color.FromRgb(32, 46, 72),
                TextShadowColor: Colors.White,
                TextShadowOpacity: 0.92,
                HoverBg: Color.FromArgb(140, 255, 255, 255),
                ActiveTabBg: Color.FromArgb(196, 255, 255, 255),
                ActiveTabBorder: Color.FromArgb(210, 180, 206, 255),
                DividerColor: Color.FromArgb(105, 255, 255, 255)),
        };
    }

    public void ApplyVisualStyle(bool rebuildItems = false)
    {
        var palette = GetEffectivePalette();
        var accent = ParseColor(Fence.AccentHex, Color.FromRgb(140, 185, 255));
        GlassSurface.Apply(GlassBorder, _globalConfig, palette, accent);
        bool isPs5 = IsPs5StripMode;
        bool isConsole = IsConsoleStripMode;
        double headerFontPx = Math.Clamp(_globalConfig.ConsoleStripHeaderFontSize, 14.0, 34.0);
        double consoleHeaderH = Math.Ceiling(Math.Max(44.0, headerFontPx + 24.0));
        GlassBorder.CornerRadius = new CornerRadius(isPs5 ? 20 : (isConsole ? 18 : 8));
        HeaderRowDef.Height = new GridLength(isConsole ? consoleHeaderH : CollapsedHeight);
        HeaderBar.BorderThickness = new Thickness(0, 0, 0, isConsole ? 0 : 0.8);
        HeaderBar.Padding = isPs5 ? new Thickness(20, 4, 14, 2) : (isConsole ? new Thickness(18, 2, 12, 0) : new Thickness(10, 0, 8, 0));
        FontFamily = FontStyleHelper.GetFontFamily(_globalConfig.FontPreset, preferLatinDigits: false);
        var titleWeight = FontStyleHelper.ResolvePrimaryWeight(_globalConfig.FontPreset, _globalConfig.FontClarityMode);
        static SolidColorBrush Frozen(Color c, double opacity = 1.0)
        {
            var b = new SolidColorBrush(c) { Opacity = opacity };
            b.Freeze();
            return b;
        }
        var primaryBrush = Frozen(palette.TextPrimary);
        var secondaryBrush = Frozen(palette.TextSecondary);
        // 分层窗口的全透明像素会穿透鼠标。标题和图标热区保留 1/255 的命中层。
        HeaderBar.Background = GlassSurface.HitSurface;
        HeaderBar.BorderBrush = Frozen(palette.DividerColor, _globalConfig.BorderGlow);
        TitleText.Foreground = primaryBrush;
        TitleText.FontSize = isConsole ? headerFontPx : 14.0;
        TitleText.FontWeight = isConsole ? FontWeights.Bold : titleWeight;
        HeaderIconPath.Stroke = primaryBrush;
        HeaderIconPath.StrokeThickness = 1.8;
        CollapseBtn.Foreground = primaryBrush;
        CollapseBtn.Opacity = isPs5 ? 0.48 : 0.88;

        // PS4 / PS5 主机横条极简去噪：隐藏冗余数量气泡，留出纯净画廊视觉
        CountBadge.Visibility = isConsole ? Visibility.Collapsed : Visibility.Visible;
        CountBadge.Background = Frozen(palette.ActiveTabBg);
        CountBadge.BorderBrush = Frozen(palette.DividerColor);
        CountText.Foreground = secondaryBrush;
        CountText.FontWeight = titleWeight;

        if (rebuildItems)
        {
            _categoryTileCache.Clear();
            RenderHeaderTabsAndItems();
        }
    }

    /// <summary>
    /// 传入全部分类的桌面项字典，本盒按单分类或多标签页模式即时渲染。
    /// </summary>
    public void UpdateAllCategories(Dictionary<string, IReadOnlyList<DesktopEntry>> grouped)
    {
        _groupedEntries = grouped;
        _categoryTileCache.Clear();
        RenderHeaderTabsAndItems();
    }

    private void RenderHeaderTabsAndItems()
    {
        var palette = GetEffectivePalette();
        bool isTabbed = Fence.TabCategories.Count > 1;

        SingleTitlePanel.Visibility = isTabbed ? Visibility.Collapsed : Visibility.Visible;
        TabsPanel.Visibility = isTabbed ? Visibility.Visible : Visibility.Collapsed;

        if (isTabbed)
        {
            RebuildTabBar(palette);
        }
        else
        {
            TitleText.Text = Fence.Title;
            SetVectorHeaderIcon(Fence.Icon);
        }

        ShowActiveCategoryItems(palette);
    }

    private void ShowActiveCategoryItems(GlassPalette palette)
    {
        string activeCat = string.IsNullOrWhiteSpace(Fence.ActiveCategory)
            ? (Fence.TabCategories.FirstOrDefault() ?? Fence.Id)
            : Fence.ActiveCategory;

        IReadOnlyList<DesktopEntry> entries = _groupedEntries.TryGetValue(activeCat, out var list) ? list : [];
        CountText.Text = entries.Count.ToString();

        // PS4 / PS5 透明横条画廊模式：启用纯大圆角卡片 + 丝滑滚轮横滑 + 主机原生零遮挡动效（完全保留原有常规网格盒互不干扰）
        if (IsConsoleStripMode)
        {
            ContentScroll.Visibility = Visibility.Collapsed;
            Ps4StripHost.Visibility = Fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;
            BuildPs4StripItems(entries, palette);
            return;
        }

        StopPs4LoopImmediate();
        Ps4StripHost.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;

        // 命中缓存直接 <1ms 瞬切，彻底消除每次点标签重建几十个控件的迟钝感
        if (!_categoryTileCache.TryGetValue(activeCat, out var tiles))
        {
            double iconSize = Math.Clamp(_globalConfig.IconSize, 28, 52);
            double tileW = Math.Max(80, iconSize + 44);
            var fontFam = FontStyleHelper.GetFontFamily(_globalConfig.FontPreset, preferLatinDigits: false);
            var labelWeight = FontStyleHelper.ResolvePrimaryWeight(_globalConfig.FontPreset, _globalConfig.FontClarityMode);
            var outlineOffsets = FontStyleHelper.ResolveOutlineOffsets(_globalConfig.FontClarityMode, _globalConfig.GlassOpacity);
            var textBrush = new SolidColorBrush(palette.TextPrimary); textBrush.Freeze();
            Brush? outlineBrush = null;
            if (outlineOffsets.Length > 0)
            {
                byte alpha = FontStyleHelper.ResolveOutlineAlpha(_globalConfig.FontClarityMode, isDarkText: !palette.IsDark);
                var sb = new SolidColorBrush(Color.FromArgb(alpha, palette.TextShadowColor.R, palette.TextShadowColor.G, palette.TextShadowColor.B));
                sb.Freeze();
                outlineBrush = sb;
            }
            var hoverBrush = new SolidColorBrush(palette.HoverBg); hoverBrush.Freeze();
            var hoverBorderBrush = new SolidColorBrush(palette.ActiveTabBorder); hoverBorderBrush.Freeze();

            tiles = new List<UIElement>(entries.Count);
            foreach (var entry in entries)
            {
                tiles.Add(CreateItemTile(entry, iconSize, tileW, fontFam, labelWeight, outlineOffsets, textBrush, outlineBrush, hoverBrush, hoverBorderBrush));
            }
            _categoryTileCache[activeCat] = tiles;
        }

        ItemsPanel.Children.Clear();
        foreach (var tile in tiles)
        {
            ItemsPanel.Children.Add(tile);
        }
        ContentScroll.ScrollToTop();
    }

    private void RebuildTabBar(GlassPalette palette)
    {
        TabsPanel.Children.Clear();
        bool isPs5 = IsPs5StripMode;
        bool isConsole = IsConsoleStripMode;
        var tabFont = FontStyleHelper.GetFontFamily(_globalConfig.FontPreset, preferLatinDigits: false);
        var primaryWeight = FontStyleHelper.ResolvePrimaryWeight(_globalConfig.FontPreset, _globalConfig.FontClarityMode);
        var secondaryWeight = FontStyleHelper.ResolveSecondaryWeight(_globalConfig.FontPreset, _globalConfig.FontClarityMode);

        foreach (var catId in Fence.TabCategories)
        {
            var def = _globalConfig.Categories.FirstOrDefault(c => c.Id.Equals(catId, StringComparison.OrdinalIgnoreCase));
            string label = def?.Title ?? catId;
            bool isActive = catId.Equals(Fence.ActiveCategory, StringComparison.OrdinalIgnoreCase);
            Color dotColor = ParseColor(def?.AccentHex ?? "#8BB8FF", Color.FromRgb(139, 184, 255));

            var activeBg = new SolidColorBrush(palette.ActiveTabBg); activeBg.Freeze();
            var activeBd = new SolidColorBrush(palette.ActiveTabBorder); activeBd.Freeze();
            var hoverBg = new SolidColorBrush(palette.HoverBg); hoverBg.Freeze();
            var fgBrush = new SolidColorBrush(isActive ? palette.TextPrimary : palette.TextSecondary); fgBrush.Freeze();

            Border tab;
            double headerFontPx = Math.Clamp(_globalConfig.ConsoleStripHeaderFontSize, 14.0, 34.0);
            if (isPs5)
            {
                // 纯净无框 PS5 原生文字标签：选中字号由用户自由设定(14~34px)，未选中优雅按 0.68x 协同缩放 + 干净短下划线
                var barBrush = new SolidColorBrush(isActive ? (palette.IsDark ? Color.FromArgb(238, 240, 246, 255) : palette.TextPrimary) : Colors.Transparent);
                barBrush.Freeze();

                double inactiveFontPx = Math.Round(Math.Clamp(headerFontPx * 0.68, 12.0, 22.0), 1);
                double barWidth = Math.Round(Math.Clamp(headerFontPx * 1.20, 18.0, 42.0));
                double tabHeight = Math.Ceiling(Math.Max(36.0, headerFontPx + 16.0));

                var col = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Bottom };
                col.Children.Add(new TextBlock
                {
                    Text = label,
                    FontFamily = tabFont,
                    FontSize = isActive ? headerFontPx : inactiveFontPx,
                    FontWeight = isActive ? FontWeights.Bold : secondaryWeight,
                    Foreground = fgBrush,
                    Opacity = isActive ? 1.0 : 0.56,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
                col.Children.Add(new Border
                {
                    Height = 2.4,
                    Width = isActive ? barWidth : 0,
                    CornerRadius = new CornerRadius(1.2),
                    Background = barBrush,
                    Margin = new Thickness(0, 3, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });

                tab = new Border
                {
                    Height = tabHeight,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 0, 8, 2),
                    Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Cursor = Cursors.Hand,
                    AllowDrop = true,
                    Background = GlassSurface.HitSurface,
                    BorderBrush = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Child = col,
                };
            }
            else
            {
                double ps4ActiveFont = Math.Clamp(headerFontPx, 14.0, 34.0);
                double ps4InactiveFont = Math.Round(Math.Clamp(ps4ActiveFont * 0.72, 12.0, 22.0), 1);
                tab = new Border
                {
                    Height = isConsole ? Math.Ceiling(Math.Max(34.0, ps4ActiveFont + 14.0)) : 32,
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(isConsole && isActive ? 12 : 9, 0, isConsole && isActive ? 12 : 9, 0),
                    Margin = new Thickness(0, 0, isConsole ? 8 : 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = Cursors.Hand,
                    AllowDrop = true,
                    Background = isActive ? activeBg : GlassSurface.HitSurface,
                    BorderBrush = isActive ? activeBd : Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                };

                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                if (isActive)
                {
                    var dotBrush = new SolidColorBrush(dotColor); dotBrush.Freeze();
                    row.Children.Add(new Border
                    {
                        Width = isConsole ? 7 : 6,
                        Height = isConsole ? 7 : 6,
                        CornerRadius = new CornerRadius(3.5),
                        Background = dotBrush,
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                }
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    FontFamily = tabFont,
                    FontSize = isConsole ? (isActive ? ps4ActiveFont : ps4InactiveFont) : 13.0,
                    FontWeight = isActive ? primaryWeight : secondaryWeight,
                    Foreground = fgBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                tab.Child = row;
            }

            string targetCatId = catId;
            tab.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (!Fence.ActiveCategory.Equals(targetCatId, StringComparison.OrdinalIgnoreCase))
                {
                    Fence.ActiveCategory = targetCatId;
                    RebuildTabBar(palette);
                    ShowActiveCategoryItems(palette);
                    _onConfigChanged();
                }
            };
            // 在任意分类标签上右键：支持重命名分类、新建自定义分类、删除分类（点击外部 0ms 关闭）
            string capturedLabel = label;
            tab.MouseRightButtonUp += (_, e) =>
            {
                var ctx = BuildCategoryTagContextMenu(targetCatId, capturedLabel);
                GlassSurface.OpenContextMenuReliably(this, tab, ctx, () => SyncAboveDesktopHost(Win32.FindDesktopHostWindow()));
                e.Handled = true;
            };
            tab.MouseEnter += (_, _) =>
            {
                if (!isActive) tab.Background = hoverBg;
            };
            tab.MouseLeave += (_, _) =>
            {
                if (!isActive) tab.Background = GlassSurface.HitSurface;
            };
            // 支持直接把桌面图标拖到某个标签页上完成跨分类归档
            tab.DragOver += (_, e) =>
            {
                if (e.Data.GetDataPresent("GlassDeskItem"))
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                }
            };
            tab.Drop += (_, e) =>
            {
                if (e.Data.GetDataPresent("GlassDeskItem") && e.Data.GetData("GlassDeskItem") is string fileName)
                {
                    _onMoveItemToCategory(fileName, targetCatId);
                    e.Handled = true;
                }
            };

            TabsPanel.Children.Add(tab);
        }
    }

    private UIElement CreateItemTile(
        DesktopEntry entry,
        double iconSize,
        double tileW,
        FontFamily fontFamily,
        FontWeight labelWeight,
        (int Dx, int Dy)[] outlineOffsets,
        Brush textBrush,
        Brush? outlineBrush,
        Brush hoverBrush,
        Brush hoverBorderBrush)
    {
        var border = new Border
        {
            Width = tileW,
            Height = iconSize + 48,
            Margin = new Thickness(1, 2, 1, 4),
            Padding = new Thickness(3, 6, 3, 4),
            CornerRadius = new CornerRadius(10),
            Background = GlassSurface.HitSurface,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = $"{entry.DisplayName}\n{entry.FullPath}",
            Tag = entry,
        };

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Orientation = Orientation.Vertical,
        };

        var img = new Image
        {
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            Source = IconHelper.GetIcon(entry.FullPath, _globalConfig.HideShortcutArrows, iconSize * VisualTreeHelper.GetDpi(this).DpiScaleX),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 5),
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        // 严格整数像素对齐字体 + 按所选清晰度模式渲染（加粗实墨 / 4 向超清描边 / 清爽单层）
        var labelHost = new Grid { Width = tileW - 8, HorizontalAlignment = HorizontalAlignment.Center };
        if (outlineBrush != null && outlineOffsets.Length > 0)
        {
            foreach (var (dx, dy) in outlineOffsets)
            {
                labelHost.Children.Add(new TextBlock
                {
                    Text = entry.DisplayName,
                    FontFamily = fontFamily,
                    Foreground = outlineBrush,
                    FontSize = 12,
                    FontWeight = labelWeight,
                    LineHeight = 16,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 32,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(dx, dy, -dx, -dy),
                    IsHitTestVisible = false,
                });
            }
        }
        var label = new TextBlock
        {
            Text = entry.DisplayName,
            FontFamily = fontFamily,
            Foreground = textBrush,
            FontSize = 12,
            FontWeight = labelWeight,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 32,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        labelHost.Children.Add(label);

        stack.Children.Add(img);
        stack.Children.Add(labelHost);
        border.Child = stack;

        border.MouseEnter += (_, _) =>
        {
            border.Background = hoverBrush;
            border.BorderBrush = hoverBorderBrush;
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = GlassSurface.HitSurface;
            border.BorderBrush = Brushes.Transparent;
        };
        border.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                LaunchEntry(entry);
                e.Handled = true;
                return;
            }
            _dragStartPoint = e.GetPosition(this);
            _dragCandidate = entry;
        };
        border.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null) return;
            Vector diff = e.GetPosition(this) - _dragStartPoint;
            if (Math.Abs(diff.X) > 7 || Math.Abs(diff.Y) > 7)
            {
                var dragged = _dragCandidate;
                _dragCandidate = null;
                var data = new DataObject("GlassDeskItem", dragged.FileName);
                DragDrop.DoDragDrop(border, data, DragDropEffects.Move);
            }
        };
        border.MouseLeftButtonUp += (_, _) => _dragCandidate = null;
        // 懒加载右键菜单：按需构建、点击外部/按 Esc 0ms 秒关、关闭即释放零内存驻留
        border.MouseRightButtonUp += (_, e) =>
        {
            var ctx = BuildItemContextMenu(entry);
            GlassSurface.OpenContextMenuReliably(this, border, ctx, () => SyncAboveDesktopHost(Win32.FindDesktopHostWindow()));
            e.Handled = true;
        };

        return border;
    }

    private void PromptRenameCategory(string categoryId, string currentTitle)
    {
        if (_onRenameCategory == null) return;
        string? input = InputPromptDialog.Show("重命名分类", $"为「{currentTitle}」输入新的分类名称：", currentTitle, "保存");
        if (!string.IsNullOrWhiteSpace(input) && !string.Equals(input, currentTitle, StringComparison.Ordinal))
        {
            _onRenameCategory(categoryId, input);
        }
    }

    private CategoryDef? PromptCreateCategory()
    {
        if (_onCreateCategory == null) return null;
        string? input = InputPromptDialog.Show("新建自定义分类", "输入新分类名称（如：设计素材、我的工具、常用游戏）：", "", "创建");
        if (string.IsNullOrWhiteSpace(input)) return null;
        return _onCreateCategory(input, Fence);
    }

    private void PromptDeleteCategory(string categoryId, string currentTitle)
    {
        if (_onDeleteCategory == null || _globalConfig.Categories.Count <= 1) return;
        var res = MessageBox.Show(
            $"确定删除分类「{currentTitle}」吗？\n\n仅删除分类标签，桌面原文件不会受任何影响，该分类下的应用会自动归入其他分类。",
            "GlassDesk · 删除分类",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
        {
            _onDeleteCategory(categoryId);
        }
    }

    private void HandlePasteToCurrentCategory()
    {
        int pasted = ShellContextMenu.PasteClipboardToDesktop(out string? firstFile);
        if (pasted > 0)
        {
            string activeCat = string.IsNullOrWhiteSpace(Fence.ActiveCategory)
                ? (Fence.TabCategories.FirstOrDefault() ?? Fence.Id)
                : Fence.ActiveCategory;
            _onDesktopFilesChanged?.Invoke(null, firstFile, activeCat);
        }
    }

    private ContextMenu BuildCategoryTagContextMenu(string categoryId, string currentTitle)
    {
        var menu = new ContextMenu();

        var renameItem = new MenuItem { Header = $"✏ 重命名分类「{currentTitle}」…" };
        renameItem.Click += (_, _) => PromptRenameCategory(categoryId, currentTitle);
        menu.Items.Add(renameItem);

        var addItem = new MenuItem { Header = "➕ 新建自定义分类…" };
        addItem.Click += (_, _) => PromptCreateCategory();
        menu.Items.Add(addItem);

        if (_globalConfig.Categories.Count > 1)
        {
            var delItem = new MenuItem { Header = $"🗑 删除分类「{currentTitle}」" };
            delItem.Click += (_, _) => PromptDeleteCategory(categoryId, currentTitle);
            menu.Items.Add(delItem);
        }

        menu.Items.Add(new Separator());
        var settings = new MenuItem { Header = "⚙ 打开控制中心" };
        settings.Click += (_, _) => _onOpenSettings();
        menu.Items.Add(settings);
        return menu;
    }

    private void HeaderBar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        var ctx = BuildHeaderContextMenuDynamic();
        GlassSurface.OpenContextMenuReliably(this, HeaderBar, ctx, () => SyncAboveDesktopHost(Win32.FindDesktopHostWindow()));
        e.Handled = true;
    }

    private void BodyBlank_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        var menu = new ContextMenu();

        bool canPaste = ShellContextMenu.CanPasteFromClipboard();
        var pasteItem = new MenuItem { Header = "📋 粘贴到桌面", IsEnabled = canPaste };
        pasteItem.Click += (_, _) => HandlePasteToCurrentCategory();
        menu.Items.Add(pasteItem);

        menu.Items.Add(new Separator());
        string activeCat = string.IsNullOrWhiteSpace(Fence.ActiveCategory)
            ? (Fence.TabCategories.FirstOrDefault() ?? Fence.Id)
            : Fence.ActiveCategory;
        var catDef = _globalConfig.Categories.FirstOrDefault(c => c.Id.Equals(activeCat, StringComparison.OrdinalIgnoreCase));
        if (catDef != null)
        {
            var renameCat = new MenuItem { Header = $"✏ 重命名当前分类「{catDef.Title}」…" };
            renameCat.Click += (_, _) => PromptRenameCategory(catDef.Id, catDef.Title);
            menu.Items.Add(renameCat);
        }

        var createCat = new MenuItem { Header = "➕ 新建自定义分类…" };
        createCat.Click += (_, _) => PromptCreateCategory();
        menu.Items.Add(createCat);

        menu.Items.Add(new Separator());
        var settings = new MenuItem { Header = "⚙ 打开 GlassDesk 控制中心" };
        settings.Click += (_, _) => _onOpenSettings();
        menu.Items.Add(settings);

        GlassSurface.OpenContextMenuReliably(this, sender as FrameworkElement, menu, () => SyncAboveDesktopHost(Win32.FindDesktopHostWindow()));
        e.Handled = true;
    }

    private ContextMenu BuildItemContextMenu(DesktopEntry entry)
    {
        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = "▶ 打开" };
        openItem.Click += (_, _) => LaunchEntry(entry);
        menu.Items.Add(openItem);

        var pinItem = new MenuItem { Header = "📌 固定到底部液态 Dock" };
        pinItem.Click += (_, _) => _onPinToDock(entry.DisplayName, entry.FullPath);
        menu.Items.Add(pinItem);

        if (IsConsoleStripMode)
        {
            string activeCat = string.IsNullOrWhiteSpace(Fence.ActiveCategory)
                ? (Fence.TabCategories.FirstOrDefault() ?? Fence.Id)
                : Fence.ActiveCategory;
            bool isPinnedDefault = _globalConfig.ConsoleStripPinnedFocus != null
                && _globalConfig.ConsoleStripPinnedFocus.TryGetValue(activeCat, out var curPin)
                && string.Equals(curPin, entry.FileName, StringComparison.OrdinalIgnoreCase);

            var defaultFocusItem = new MenuItem
            {
                Header = isPinnedDefault ? "取消本分类默认展示指定（恢复第 1 个应用）" : "⭐ 设为本分类横条默认展示应用"
            };
            defaultFocusItem.Click += (_, _) =>
            {
                _globalConfig.ConsoleStripPinnedFocus ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (isPinnedDefault)
                {
                    _globalConfig.ConsoleStripPinnedFocus.Remove(activeCat);
                }
                else
                {
                    _globalConfig.ConsoleStripPinnedFocus[activeCat] = entry.FileName;
                    _globalConfig.ConsoleStripDefaultFocusEnabled = true;
                }
                _onConfigChanged();
                EnsurePs4LoopStarted();
            };
            menu.Items.Add(defaultFocusItem);
        }

        // 移动到其他分类（支持一键新建分类并立刻移入）
        var moveMenu = new MenuItem { Header = "📁 移动到其他分类" };
        foreach (var cat in _globalConfig.Categories)
        {
            if (cat.Id.Equals(entry.FenceId, StringComparison.OrdinalIgnoreCase)) continue;
            var sub = new MenuItem { Header = cat.Title };
            string targetId = cat.Id;
            sub.Click += (_, _) => _onMoveItemToCategory(entry.FileName, targetId);
            moveMenu.Items.Add(sub);
        }
        if (moveMenu.Items.Count > 0) moveMenu.Items.Add(new Separator());
        var moveToNew = new MenuItem { Header = "➕ 移动到新建分类…" };
        moveToNew.Click += (_, _) =>
        {
            var created = PromptCreateCategory();
            if (created != null) _onMoveItemToCategory(entry.FileName, created.Id);
        };
        moveMenu.Items.Add(moveToNew);
        menu.Items.Add(moveMenu);

        // 系统桌面默认右键选项子菜单（完整覆盖剪切/复制/粘贴/重命名/删除/管理员运行/打开所在位置/复制路径/属性 + 完整系统原生扩展菜单）
        menu.Items.Add(new Separator());
        var desktopDefaultMenu = new MenuItem { Header = "🖥 桌面默认选项" };

        var sysOpen = new MenuItem { Header = "▶ 打开" };
        sysOpen.Click += (_, _) => LaunchEntry(entry);
        desktopDefaultMenu.Items.Add(sysOpen);

        if (!entry.IsDirectory)
        {
            var runAdmin = new MenuItem { Header = "🛡 以管理员身份运行" };
            runAdmin.Click += (_, _) => ShellContextMenu.RunAsAdministrator(entry.FullPath);
            desktopDefaultMenu.Items.Add(runAdmin);
        }

        desktopDefaultMenu.Items.Add(new Separator());

        var cutItem = new MenuItem { Header = "✂ 剪切" };
        cutItem.Click += (_, _) => ShellContextMenu.CopyToClipboard(entry.FullPath, cut: true);
        desktopDefaultMenu.Items.Add(cutItem);

        var copyItem = new MenuItem { Header = "📄 复制" };
        copyItem.Click += (_, _) => ShellContextMenu.CopyToClipboard(entry.FullPath, cut: false);
        desktopDefaultMenu.Items.Add(copyItem);

        var pasteItem = new MenuItem { Header = "📋 粘贴到桌面", IsEnabled = ShellContextMenu.CanPasteFromClipboard() };
        pasteItem.Click += (_, _) => HandlePasteToCurrentCategory();
        desktopDefaultMenu.Items.Add(pasteItem);

        var renameFile = new MenuItem { Header = "✏ 重命名…" };
        renameFile.Click += (_, _) =>
        {
            string? nextName = InputPromptDialog.Show("重命名桌面项目", $"为「{entry.DisplayName}」输入新名称（快捷方式将自动保留原后缀）：", entry.DisplayName, "重命名");
            if (string.IsNullOrWhiteSpace(nextName)) return;
            if (ShellContextMenu.RenameDesktopItem(entry.FullPath, nextName, out string? newFileName, out string err))
            {
                _onDesktopFilesChanged?.Invoke(entry.FileName, newFileName, entry.FenceId);
            }
            else if (!string.IsNullOrWhiteSpace(err))
            {
                MessageBox.Show(err, "GlassDesk · 重命名失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        desktopDefaultMenu.Items.Add(renameFile);

        var delRecycle = new MenuItem { Header = "🗑 删除（移入回收站）" };
        delRecycle.Click += (_, _) =>
        {
            var confirm = MessageBox.Show(
                $"确定将「{entry.DisplayName}」删除并移入 Windows 回收站吗？",
                "GlassDesk · 删除确认",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes && ShellContextMenu.MoveToRecycleBin(entry.FullPath))
            {
                _onDesktopFilesChanged?.Invoke(entry.FileName, null, null);
            }
        };
        desktopDefaultMenu.Items.Add(delRecycle);

        desktopDefaultMenu.Items.Add(new Separator());

        var openLoc = new MenuItem { Header = "📂 打开文件所在的位置" };
        openLoc.Click += (_, _) => ShellContextMenu.OpenFileLocation(entry.FullPath);
        desktopDefaultMenu.Items.Add(openLoc);

        var copyPath = new MenuItem { Header = "🔗 复制文件地址" };
        copyPath.Click += (_, _) => ShellContextMenu.CopyPathToClipboard(entry.FullPath);
        desktopDefaultMenu.Items.Add(copyPath);

        var propItem = new MenuItem { Header = "🔧 属性" };
        propItem.Click += (_, _) => ShellContextMenu.ShowFileProperties(entry.FullPath);
        desktopDefaultMenu.Items.Add(propItem);

        desktopDefaultMenu.Items.Add(new Separator());
        var fullNativeItem = new MenuItem { Header = "⚡ 展开完整 Windows 系统菜单（发送 / 压缩 / 更多…）" };
        fullNativeItem.Click += (_, _) =>
        {
            IntPtr owner = new WindowInteropHelper(this).Handle;
            Win32.GetCursorPos(out var pt);
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                ShellContextMenu.ShowNativeShellContextMenu(owner, entry.FullPath, pt.X, pt.Y);
            });
        };
        desktopDefaultMenu.Items.Add(fullNativeItem);

        menu.Items.Add(desktopDefaultMenu);

        menu.Items.Add(new Separator());
        var hideItem = new MenuItem { Header = "仅从桌面盒隐藏（不删原文件）" };
        hideItem.Click += (_, _) => _onHideItem(entry.FileName);
        menu.Items.Add(hideItem);

        return menu;
    }

    private ContextMenu BuildHeaderContextMenuDynamic()
    {
        var menu = new ContextMenu();

        string activeCat = string.IsNullOrWhiteSpace(Fence.ActiveCategory)
            ? (Fence.TabCategories.FirstOrDefault() ?? Fence.Id)
            : Fence.ActiveCategory;
        var catDef = _globalConfig.Categories.FirstOrDefault(c => c.Id.Equals(activeCat, StringComparison.OrdinalIgnoreCase));

        if (catDef != null)
        {
            var renameCat = new MenuItem { Header = $"✏ 重命名分类「{catDef.Title}」…" };
            renameCat.Click += (_, _) => PromptRenameCategory(catDef.Id, catDef.Title);
            menu.Items.Add(renameCat);
        }

        var createCat = new MenuItem { Header = "➕ 新建自定义分类…" };
        createCat.Click += (_, _) => PromptCreateCategory();
        menu.Items.Add(createCat);

        if (catDef != null && _globalConfig.Categories.Count > 1)
        {
            var delCat = new MenuItem { Header = $"🗑 删除分类「{catDef.Title}」" };
            delCat.Click += (_, _) => PromptDeleteCategory(catDef.Id, catDef.Title);
            menu.Items.Add(delCat);
        }

        menu.Items.Add(new Separator());
        var pasteItem = new MenuItem { Header = "📋 粘贴到桌面", IsEnabled = ShellContextMenu.CanPasteFromClipboard() };
        pasteItem.Click += (_, _) => HandlePasteToCurrentCategory();
        menu.Items.Add(pasteItem);

        menu.Items.Add(new Separator());
        var toggle = new MenuItem { Header = "折叠 / 展开此盒子" };
        toggle.Click += (_, _) => ToggleCollapsed();
        menu.Items.Add(toggle);

        if (IsConsoleStripMode)
        {
            var resetRatio = new MenuItem { Header = "恢复横条默认图标大小与自动个数" };
            resetRatio.Click += (_, _) =>
            {
                _globalConfig.ConsoleStripIconSize = 100;
                _globalConfig.ConsoleStripVisibleCount = 0;
                _globalConfig.ConsoleStripHeaderFontSize = 26;
                _globalConfig.ConsoleStripAppNameFontSize = 21;
                Fence.Collapsed = false;
                ApplyCollapseState(save: false);
                RenderHeaderTabsAndItems();
                _onConfigChanged();
            };
            menu.Items.Add(resetRatio);
        }

        var settings = new MenuItem { Header = "⚙ 打开 GlassDesk 控制中心" };
        settings.Click += (_, _) => _onOpenSettings();
        menu.Items.Add(settings);

        if (_globalConfig.Fences.Count > 1)
        {
            menu.Items.Add(new Separator());
            var del = new MenuItem { Header = "删除此分区盒" };
            del.Click += (_, _) => _onDeleteFence(Fence);
            menu.Items.Add(del);
        }

        return menu;
    }

    private void SetVectorHeaderIcon(string key)
    {
        string pathData = key.ToLowerInvariant() switch
        {
            "code" or "💻" => "M 8,5 L 3,10 L 8,15 M 16,5 L 21,10 L 16,15 M 13.5,3.5 L 10.5,16.5",
            "doc" or "📄" => "M 6,3 L 14,3 L 19,8 L 19,21 L 6,21 Z M 14,3 L 14,8 L 19,8 M 9,13 L 16,13 M 9,17 L 14,17",
            "game" or "🎮" => "M 6,9 L 18,9 C 20.5,9 22,11 21.5,14 L 20.5,18 C 20,19.5 18.5,20 17,19 L 14.5,17 L 9.5,17 L 7,19 C 5.5,20 4,19.5 3.5,18 L 2.5,14 C 2,11 3.5,9 6,9 Z M 7.5,12 L 7.5,15 M 6,13.5 L 9,13.5 M 16,12.5 L 16.2,12.5 M 18,14.2 L 18.2,14.2",
            "chat" or "💬" => "M 4,6 C 4,4.5 5.2,3.5 6.8,3.5 L 17.2,3.5 C 18.8,3.5 20,4.5 20,6 L 20,14 C 20,15.5 18.8,16.5 17.2,16.5 L 10,16.5 L 6,20 L 6,16.5 L 6.8,16.5 C 5.2,16.5 4,15.5 4,14 Z",
            "folder" or "📁" => "M 3.5,6 L 9.5,6 L 11.5,8.5 L 20.5,8.5 L 20.5,19 L 3.5,19 Z",
            "grid" or "🧰" => "M 4,4 L 10,4 L 10,10 L 4,10 Z M 14,4 L 20,4 L 20,10 L 14,10 Z M 4,14 L 10,14 L 10,20 L 4,20 Z M 14,14 L 20,14 L 20,20 L 14,20 Z",
            _ => "M 4,6 L 10,6 L 12,8.5 L 20,8.5 L 20,19 L 4,19 Z",
        };
        try
        {
            HeaderIconPath.Data = Geometry.Parse(pathData);
        }
        catch { }
    }

    private static void LaunchEntry(DesktopEntry entry)
    {
        try
        {
            Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开：{entry.DisplayName}\n{ex.Message}", "GlassDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleCollapsed();
            return;
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!Win32.GetCursorPos(out _dragStartCursorPhys) || !Win32.GetWindowRect(hwnd, out _dragStartWinRect))
            return;

        // 非阻塞物理像素拖拽：彻底告别 WPF 模态 DragMove() 在远程桌面 / 150%↔100% 异构双屏边界的死锁与鼠标卡死！
        _isDragging = true;
        _autoRollTimer.Stop();
        HeaderBar.CaptureMouse();
        e.Handled = true;
    }

    private void HeaderBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        // 若远程桌面重连或意外丢失 MouseUp，一旦发现左键未按下立刻自愈结束拖拽，永不卡死鼠标
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndManualDrag();
            return;
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !Win32.GetCursorPos(out var cur)) return;

        int nx = _dragStartWinRect.Left + (cur.X - _dragStartCursorPhys.X);
        int ny = _dragStartWinRect.Top + (cur.Y - _dragStartCursorPhys.Y);
        Win32.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    private void HeaderBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        EndManualDrag();
        e.Handled = true;
    }

    private void HeaderBar_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging) EndManualDrag();
    }

    private void EndManualDrag()
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (HeaderBar.IsMouseCaptured) HeaderBar.ReleaseMouseCapture();

        // 直接记录当前已落稳坐标，不再回写 Left/Top 触发边界二次 WM_DPICHANGED 反弹
        if (!double.IsNaN(Left) && !double.IsNaN(Top))
        {
            Fence.Left = Math.Round(Left);
            Fence.Top = Math.Round(Top);
            _onConfigChanged();
        }
        if (_pendingDpiRefresh)
        {
            _dpiDebounceTimer.Stop();
            _dpiDebounceTimer.Start();
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32.SendToDesktopBottom(hwnd);
            SampleWallpaperLuminanceIfNeeded(force: true);
        }
    }

    /// <summary>
    /// 按物理像素坐标跨屏直达投放（免疫主副屏 150%/100% 异构 DPI 换算偏差，无须销毁重建窗口）。
    /// </summary>
    public void MoveToPhysicalPosition(int physX, int physY)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Win32.SetWindowPos(hwnd, IntPtr.Zero, physX, physY, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!double.IsNaN(Left) && !double.IsNaN(Top))
            {
                Fence.Left = Math.Round(Left);
                Fence.Top = Math.Round(Top);
                _onConfigChanged();
            }
            Win32.SendToDesktopBottom(hwnd);
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        StopPs4LoopImmediate();
        _autoRollTimer.Stop();
        _dpiDebounceTimer.Stop();
        if (_isDragging)
        {
            _isDragging = false;
            if (HeaderBar.IsMouseCaptured) HeaderBar.ReleaseMouseCapture();
        }
        base.OnClosed(e);
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e) => ToggleCollapsed();

    public void SetCollapsed(bool collapsed)
    {
        if (Fence.Collapsed == collapsed) return;
        Fence.Collapsed = collapsed;
        ApplyCollapseState(save: true);
    }

    private void ToggleCollapsed()
    {
        Fence.Collapsed = !Fence.Collapsed;
        ApplyCollapseState(save: true);
    }

    private double CurrentCollapsedHeight =>
        IsConsoleStripMode
            ? Math.Ceiling(Math.Max(44.0, Math.Clamp(_globalConfig.ConsoleStripHeaderFontSize, 14.0, 34.0) + 24.0))
            : CollapsedHeight;

    private void ApplyCollapseState(bool save)
    {
        double collapsedH = CurrentCollapsedHeight;
        if (Fence.Collapsed)
        {
            StopPs4LoopImmediate();
            if (Height > collapsedH + 20) _expandedHeight = Height;
            Height = collapsedH;
            ContentScroll.Visibility = Visibility.Collapsed;
            Ps4StripHost.Visibility = Visibility.Collapsed;
            ResizeThumb.Visibility = Visibility.Collapsed;
            ResizeLeftThumb.Visibility = Visibility.Collapsed;
            ResizeRightThumb.Visibility = Visibility.Collapsed;
            ResizeBottomThumb.Visibility = Visibility.Collapsed;
            CollapseBtn.Content = "▸";
        }
        else
        {
            double minOpenH = IsConsoleStripMode ? 148 : 180;
            Height = Math.Max(minOpenH, _expandedHeight);
            ContentScroll.Visibility = IsConsoleStripMode ? Visibility.Collapsed : Visibility.Visible;
            Ps4StripHost.Visibility = IsConsoleStripMode ? Visibility.Visible : Visibility.Collapsed;
            // PS4 / PS5 横条采用「挡位个数 × 图标大小」精确自动决定框体长宽，不提供手动拉框防拉歪截断；常规盒保留四向自由缩放
            Visibility resizeVis = IsConsoleStripMode ? Visibility.Collapsed : Visibility.Visible;
            ResizeThumb.Visibility = resizeVis;
            ResizeLeftThumb.Visibility = resizeVis;
            ResizeRightThumb.Visibility = resizeVis;
            ResizeBottomThumb.Visibility = resizeVis;
            CollapseBtn.Content = "▾";
        }
        if (save) _onConfigChanged();
    }

    private Brush? _savedResizeBorderBrush;
    private Thickness _savedResizeBorderThickness;

    private void ResizeEdge_MouseEnter(object sender, MouseEventArgs e)
    {
        // 全透明无边框模式下，鼠标移上缩放边时柔和显出一圈定位引导线，方便精准抓边自由调整大小
        if (_globalConfig.BorderGlow < 0.08 && _savedResizeBorderBrush == null)
        {
            _savedResizeBorderBrush = GlassBorder.BorderBrush;
            _savedResizeBorderThickness = GlassBorder.BorderThickness;
            var guide = new SolidColorBrush(Color.FromArgb(145, 130, 175, 255));
            guide.Freeze();
            GlassBorder.BorderBrush = guide;
            GlassBorder.BorderThickness = new Thickness(1.2);
        }
    }

    private void ResizeEdge_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isDragging) RestoreResizeGuideBorder();
    }

    private void RestoreResizeGuideBorder()
    {
        if (_savedResizeBorderBrush != null)
        {
            GlassBorder.BorderBrush = _savedResizeBorderBrush;
            GlassBorder.BorderThickness = _savedResizeBorderThickness;
            _savedResizeBorderBrush = null;
        }
    }

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        _isDragging = true;
        _autoRollTimer.Stop();
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ApplyResizeDelta(e.HorizontalChange, e.VerticalChange);
    }

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - _lastResizeTick < 16) return;
        _lastResizeTick = now;

        double dx = e.HorizontalChange;
        if (Math.Abs(dx) <= 0.1) return;

        var (lw, lh, _) = GetCurrentMonitorLogicalMetrics();
        var bounds = ResponsiveLayout.ComputeMaxFenceBounds(lw, lh, IsConsoleStripMode);
        double newW = Math.Clamp(Width - dx, bounds.MinWidth, bounds.MaxWidth);
        double actualDelta = Width - newW;
        if (Math.Abs(actualDelta) > 0.1)
        {
            Left += actualDelta;
            Width = newW;
        }
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ApplyResizeDelta(e.HorizontalChange, 0);
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ApplyResizeDelta(0, e.VerticalChange);
    }

    private void ApplyResizeDelta(double dx, double dy)
    {
        // 16ms (~60fps) 节流，避免高回报率电竞鼠标或远程桌面在一帧内狂发 20 次排版请求导致卡顿
        long now = Environment.TickCount64;
        if (now - _lastResizeTick < 16) return;
        _lastResizeTick = now;

        // 动态按当前所在显示器的真实逻辑宽高限定缩放边界（全面支持 1080P/2K/4K/21:9 带鱼屏/竖屏，不再锁死 1400px）
        var (lw, lh, _) = GetCurrentMonitorLogicalMetrics();
        var bounds = ResponsiveLayout.ComputeMaxFenceBounds(lw, lh, IsConsoleStripMode);

        if (Math.Abs(dx) > 0.1) Width = Math.Clamp(Width + dx, bounds.MinWidth, bounds.MaxWidth);
        if (Math.Abs(dy) > 0.1)
        {
            Height = Math.Clamp(Height + dy, bounds.MinHeight, bounds.MaxHeight);
            _expandedHeight = Height;
        }
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDragging = false;
        RestoreResizeGuideBorder();
        var (lw, lh, _) = GetCurrentMonitorLogicalMetrics();
        var bounds = ResponsiveLayout.ComputeMaxFenceBounds(lw, lh, IsConsoleStripMode);

        if (IsConsoleStripMode)
        {
            _onConfigChanged();
            return;
        }

        Width = Math.Clamp(Math.Round(Width / 8.0) * 8.0, bounds.MinWidth, bounds.MaxWidth);
        Height = Math.Clamp(Math.Round(Height / 8.0) * 8.0, bounds.MinHeight, bounds.MaxHeight);
        _expandedHeight = Height;
        Fence.Left = Left;
        Fence.Width = Width;
        Fence.Height = Height;
        _onConfigChanged();
    }

    private void OnFenceDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("GlassDeskItem"))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void OnFenceDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("GlassDeskItem") && e.Data.GetData("GlassDeskItem") is string fileName)
        {
            string target = string.IsNullOrWhiteSpace(Fence.ActiveCategory) ? Fence.Id : Fence.ActiveCategory;
            _onMoveItemToCategory(fileName, target);
            e.Handled = true;
        }
    }

    private bool IsAnyContextMenuOpen()
    {
        if (HeaderBar.ContextMenu is { IsOpen: true }) return true;
        foreach (UIElement child in ItemsPanel.Children)
        {
            if (child is FrameworkElement fe && fe.ContextMenu is { IsOpen: true })
                return true;
        }
        return false;
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return fallback;
        }
    }
}

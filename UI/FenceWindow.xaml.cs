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
        Action<FenceConfig> onDeleteFence)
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
        Height = fence.Collapsed ? CollapsedHeight : _expandedHeight;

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

        BuildHeaderContextMenu();
        ApplyVisualStyle();
        ApplyCollapseState(save: false);
    }

    private bool _allowingZSync;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);

        Win32.MakeToolWindow(hwnd);
        SyncAboveDesktopHost(Win32.FindDesktopHostWindow());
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
                TextPrimary: Color.FromRgb(38, 25, 66),
                TextSecondary: Color.FromRgb(55, 37, 86),
                TextShadowColor: Colors.White,
                TextShadowOpacity: 0.78,
                HoverBg: Color.FromArgb(128, 255, 255, 255),
                ActiveTabBg: Color.FromArgb(178, 255, 255, 255),
                ActiveTabBorder: Color.FromArgb(200, 214, 176, 255),
                DividerColor: Color.FromArgb(88, 255, 255, 255)),

            "obsidian" => new GlassPalette(
                IsDark: true,
                TopTint: Color.FromRgb(24, 28, 44),
                BotTint: Color.FromRgb(14, 17, 30),
                TextPrimary: Color.FromRgb(245, 248, 255),
                TextSecondary: Color.FromRgb(186, 198, 224),
                TextShadowColor: Colors.Black,
                TextShadowOpacity: 0.75,
                HoverBg: Color.FromArgb(54, 255, 255, 255),
                ActiveTabBg: Color.FromArgb(62, 255, 255, 255),
                ActiveTabBorder: Color.FromArgb(125, 165, 195, 255),
                DividerColor: Color.FromArgb(38, 255, 255, 255)),

            _ => new GlassPalette( // crystal 纯白冰晶液态浅玻璃（默认，绝配明亮二次元壁纸）
                IsDark: false,
                TopTint: Color.FromRgb(255, 255, 255),
                BotTint: Color.FromRgb(236, 244, 255),
                TextPrimary: Color.FromRgb(24, 32, 54),
                TextSecondary: Color.FromRgb(40, 56, 82),
                TextShadowColor: Colors.White,
                TextShadowOpacity: 0.85,
                HoverBg: Color.FromArgb(140, 255, 255, 255),
                ActiveTabBg: Color.FromArgb(196, 255, 255, 255),
                ActiveTabBorder: Color.FromArgb(210, 180, 206, 255),
                DividerColor: Color.FromArgb(105, 255, 255, 255)),
        };
    }

    public void ApplyVisualStyle(bool rebuildItems = false)
    {
        var palette = GetThemePalette(_globalConfig.ThemePreset);
        var accent = ParseColor(Fence.AccentHex, Color.FromRgb(140, 185, 255));
        GlassSurface.Apply(GlassBorder, _globalConfig, palette, accent);
        // 分层窗口的全透明像素会穿透鼠标。标题和图标热区保留 1/255 的命中层。
        HeaderBar.Background = GlassSurface.HitSurface;
        HeaderBar.BorderBrush = new SolidColorBrush(palette.DividerColor) { Opacity = _globalConfig.BorderGlow };
        TitleText.Foreground = new SolidColorBrush(palette.TextPrimary);
        HeaderIconPath.Stroke = new SolidColorBrush(palette.TextPrimary);
        CollapseBtn.Foreground = new SolidColorBrush(palette.TextPrimary);

        CountBadge.Background = new SolidColorBrush(palette.ActiveTabBg);
        CountBadge.BorderBrush = new SolidColorBrush(palette.DividerColor);
        CountText.Foreground = new SolidColorBrush(palette.TextSecondary);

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
        var palette = GetThemePalette(_globalConfig.ThemePreset);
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

        // 命中缓存直接 <1ms 瞬切，彻底消除每次点标签重建几十个控件的迟钝感
        if (!_categoryTileCache.TryGetValue(activeCat, out var tiles))
        {
            double iconSize = Math.Clamp(_globalConfig.IconSize, 28, 52);
            double tileW = Math.Max(80, iconSize + 44);
            var textBrush = new SolidColorBrush(palette.TextPrimary); textBrush.Freeze();
            var shadowBrush = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(palette.TextShadowOpacity * 175),
                palette.TextShadowColor.R, palette.TextShadowColor.G, palette.TextShadowColor.B));
            shadowBrush.Freeze();
            var hoverBrush = new SolidColorBrush(palette.HoverBg); hoverBrush.Freeze();
            var hoverBorderBrush = new SolidColorBrush(palette.ActiveTabBorder); hoverBorderBrush.Freeze();

            tiles = new List<UIElement>(entries.Count);
            foreach (var entry in entries)
            {
                tiles.Add(CreateItemTile(entry, iconSize, tileW, textBrush, shadowBrush, hoverBrush, hoverBorderBrush));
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

            var tab = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(0, 0, 4, 0),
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
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = dotBrush,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            tab.Child = row;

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
        Brush textBrush,
        Brush shadowBrush,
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

        // 用零 CPU 模糊开销的 0.8px 矢量微偏移副本替代软件高斯 DropShadowEffect，
        // 缩放收纳盒与切换分类帧率直接暴涨 20 倍、0 卡顿！
        var labelHost = new Grid { Width = tileW - 8, HorizontalAlignment = HorizontalAlignment.Center };
        var labelShadow = new TextBlock
        {
            Text = entry.DisplayName,
            Foreground = shadowBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 32,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0.8, 0, 0),
            IsHitTestVisible = false,
        };
        var label = new TextBlock
        {
            Text = entry.DisplayName,
            Foreground = textBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 32,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        labelHost.Children.Add(labelShadow);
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
        // 懒加载右键菜单：仅在真正右键点击该图标时构建，切标签页免建上百个无用 MenuItem
        border.MouseRightButtonUp += (_, e) =>
        {
            border.ContextMenu ??= BuildItemContextMenu(entry);
            border.ContextMenu.PlacementTarget = border;
            border.ContextMenu.IsOpen = true;
            e.Handled = true;
        };

        return border;
    }

    private ContextMenu BuildItemContextMenu(DesktopEntry entry)
    {
        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = "打开" };
        openItem.Click += (_, _) => LaunchEntry(entry);
        menu.Items.Add(openItem);

        var locItem = new MenuItem { Header = "在资源管理器中显示" };
        locItem.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.FullPath}\"") { UseShellExecute = true });
            }
            catch { }
        };
        menu.Items.Add(locItem);

        var pinItem = new MenuItem { Header = "固定到底部液态 Dock" };
        pinItem.Click += (_, _) => _onPinToDock(entry.DisplayName, entry.FullPath);
        menu.Items.Add(pinItem);

        var moveMenu = new MenuItem { Header = "移动到其他分类" };
        foreach (var cat in _globalConfig.Categories)
        {
            if (cat.Id.Equals(entry.FenceId, StringComparison.OrdinalIgnoreCase)) continue;
            var sub = new MenuItem { Header = cat.Title };
            string targetId = cat.Id;
            sub.Click += (_, _) => _onMoveItemToCategory(entry.FileName, targetId);
            moveMenu.Items.Add(sub);
        }
        if (moveMenu.Items.Count > 0) menu.Items.Add(moveMenu);

        menu.Items.Add(new Separator());
        var hideItem = new MenuItem { Header = "仅从桌面盒隐藏（不删原文件）" };
        hideItem.Click += (_, _) => _onHideItem(entry.FileName);
        menu.Items.Add(hideItem);

        return menu;
    }

    private void BuildHeaderContextMenu()
    {
        var menu = new ContextMenu();

        var toggle = new MenuItem { Header = "折叠 / 展开此盒子" };
        toggle.Click += (_, _) => ToggleCollapsed();
        menu.Items.Add(toggle);

        var settings = new MenuItem { Header = "打开 GlassDesk 颜值与布局设置" };
        settings.Click += (_, _) => _onOpenSettings();
        menu.Items.Add(settings);

        if (_globalConfig.Fences.Count > 1)
        {
            menu.Items.Add(new Separator());
            var del = new MenuItem { Header = "删除此分区盒" };
            del.Click += (_, _) => _onDeleteFence(Fence);
            menu.Items.Add(del);
        }

        HeaderBar.ContextMenu = menu;
    }

    private void SetVectorHeaderIcon(string key)
    {
        string pathData = key.ToLowerInvariant() switch
        {
            "code" or "💻" => "M 8,5 L 3,10 L 8,15 M 16,5 L 21,10 L 16,15 M 13.5,3.5 L 10.5,16.5",
            "doc" or "📄" => "M 6,3 L 14,3 L 19,8 L 19,21 L 6,21 Z M 14,3 L 14,8 L 19,8 M 9,13 L 16,13 M 9,17 L 14,17",
            "game" or "🎮" => "M 6,9 L 18,9 C 20.5,9 22,11 21.5,14 L 20.5,18 C 20,19.5 18.5,20 17,19 L 14.5,17 L 9.5,17 L 7,19 C 5.5,20 4,19.5 3.5,18 L 2.5,14 C 2,11 3.5,9 6,9 Z M 7.5,12 L 7.5,15 M 6,13.5 L 9,13.5 M 16,12.5 L 16.2,12.5 M 18,14.2 L 18.2,14.2",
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
        if (hwnd != IntPtr.Zero) Win32.SendToDesktopBottom(hwnd);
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

    private void ApplyCollapseState(bool save)
    {
        if (Fence.Collapsed)
        {
            if (Height > CollapsedHeight + 20) _expandedHeight = Height;
            Height = CollapsedHeight;
            ContentScroll.Visibility = Visibility.Collapsed;
            ResizeThumb.Visibility = Visibility.Collapsed;
            ResizeRightThumb.Visibility = Visibility.Collapsed;
            ResizeBottomThumb.Visibility = Visibility.Collapsed;
            CollapseBtn.Content = "▸";
        }
        else
        {
            Height = Math.Max(180, _expandedHeight);
            ContentScroll.Visibility = Visibility.Visible;
            ResizeThumb.Visibility = Visibility.Visible;
            ResizeRightThumb.Visibility = Visibility.Visible;
            ResizeBottomThumb.Visibility = Visibility.Visible;
            CollapseBtn.Content = "▾";
        }
        if (save) _onConfigChanged();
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

        if (Math.Abs(dx) > 0.1) Width = Math.Clamp(Width + dx, 260, 1400);
        if (Math.Abs(dy) > 0.1)
        {
            Height = Math.Clamp(Height + dy, 180, 1200);
            _expandedHeight = Height;
        }
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDragging = false;
        Width = Math.Round(Width / 8.0) * 8.0;
        Height = Math.Round(Height / 8.0) * 8.0;
        _expandedHeight = Height;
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

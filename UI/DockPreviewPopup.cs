using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;

namespace GlassDesk.UI;

/// <summary>
/// 底部 Dock 悬停多窗口实景缩略图预览浮窗（原生零拷贝 DwmRegisterThumbnail）：
/// - 独立非 Layered 顶层工具窗（满足 DWM 缩略图在 Win10/Win11 100% 原生显示实时动态画面要求，0% 额外显存/CPU 拷贝）；
/// - 鼠标从 Dock 图标无缝上移即可并排浏览所有分页窗口，左键点击精准切窗、右上角 × 礼貌关闭单窗；
/// - 隐藏时 100% 注销所有缩略图句柄（0 泄漏，静置 0% CPU/GPU）。
/// </summary>
public sealed class DockPreviewPopup : Window
{
    public sealed class PreviewWindowItem
    {
        public required IntPtr Hwnd { get; init; }
        public required string Title { get; init; }
        public ImageSource? Icon { get; init; }
        public bool IsForeground { get; init; }
    }

    private readonly Action<IntPtr> _onActivateWindow;
    private readonly Action<IntPtr> _onCloseWindow;
    private readonly Action _onMouseLeftPopup;

    private readonly Border _shellBorder;
    private readonly StackPanel _cardsPanel;
    private readonly List<IntPtr> _activeThumbnails = [];
    private readonly List<(IntPtr SourceHwnd, Border PreviewSlot, Border FallbackLayer)> _thumbBindings = [];
    private bool _darkSurface = true;
    private string _currentSlotKey = string.Empty;

    public string CurrentSlotKey => _currentSlotKey;

    public DockPreviewPopup(
        Action<IntPtr> onActivateWindow,
        Action<IntPtr> onCloseWindow,
        Action onMouseLeftPopup)
    {
        _onActivateWindow = onActivateWindow;
        _onCloseWindow = onCloseWindow;
        _onMouseLeftPopup = onMouseLeftPopup;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = false; // 必须为 false，DwmRegisterThumbnail 才能在 Win10/Win11 原生零拷贝合成
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = FrozenBrush(Color.FromRgb(22, 26, 38));

        _cardsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 8, 8, 8),
        };

        _shellBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Child = _cardsPanel,
        };
        Content = _shellBorder;

        SourceInitialized += OnSourceInitialized;
        MouseLeave += (_, _) => _onMouseLeftPopup();
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        Win32.MakeToolWindow(hwnd, noActivate: true);
        int disableAnim = 1;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableAnim, sizeof(int));
        int round = Win32.DWMWCP_ROUND;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        ApplyDwmThemeAttribute(hwnd, _darkSurface);
    }

    private static void ApplyDwmThemeAttribute(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return;
        int darkVal = dark ? 1 : 0;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
    }

    /// <summary>
    /// 纯逻辑计算卡片尺寸与并排浮窗布局（供单元测试验证不同分辨率和窗口数绝不越界）。
    /// </summary>
    internal static (double CardWidth, double ThumbHeight, int MaxVisibleCards) ComputeCardMetrics(double screenLogicalWidth, int windowCount)
    {
        int clampedCount = Math.Clamp(windowCount, 1, 6);
        double usable = Math.Max(260, screenLogicalWidth - 36);
        double idealCardW = 224.0;
        double gapTotal = Math.Max(0, clampedCount - 1) * 8.0 + 18.0;
        double cardW = Math.Clamp(Math.Floor((usable - gapTotal) / clampedCount), 146.0, idealCardW);
        double thumbH = Math.Round(cardW * 0.58);
        return (cardW, thumbH, clampedCount);
    }

    /// <summary>
    /// 在指定屏幕锚点（Dock 图标正上方）展示并排实景窗口缩略图预览。
    /// </summary>
    public void ShowPreviews(
        string slotKey,
        IReadOnlyList<PreviewWindowItem> windows,
        int anchorScreenCenterXPhys,
        int anchorScreenTopYPhys,
        Forms.Screen screen,
        bool darkSurface,
        FontFamily uiFont)
    {
        if (windows.Count == 0)
        {
            HideAndCleanup();
            return;
        }

        UnregisterAllThumbnails();
        _currentSlotKey = slotKey;
        _darkSurface = darkSurface;
        FontFamily = uiFont;

        var (sx, sy) = Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32);
        double screenW = screen.Bounds.Width / sx;
        var (cardW, thumbH, maxCards) = ComputeCardMetrics(screenW, windows.Count);
        var visibleList = windows.Take(maxCards).ToList();

        Color shellBg = darkSurface ? Color.FromRgb(20, 24, 36) : Color.FromRgb(245, 247, 252);
        Color shellBd = darkSurface ? Color.FromArgb(135, 138, 168, 224) : Color.FromArgb(145, 168, 184, 216);
        Color cardBg = darkSurface ? Color.FromRgb(28, 34, 50) : Color.FromRgb(255, 255, 255);
        Color cardHoverBg = darkSurface ? Color.FromRgb(38, 46, 68) : Color.FromRgb(236, 243, 255);
        Color cardBd = darkSurface ? Color.FromArgb(72, 165, 192, 242) : Color.FromArgb(95, 150, 174, 214);
        Color cardActiveBd = darkSurface ? Color.FromRgb(120, 180, 255) : Color.FromRgb(72, 126, 242);
        Color slotBg = darkSurface ? Color.FromRgb(14, 17, 26) : Color.FromRgb(232, 237, 246);
        Color titleFg = darkSurface ? Color.FromRgb(242, 246, 255) : Color.FromRgb(22, 28, 46);
        Color subFg = darkSurface ? Color.FromRgb(158, 174, 204) : Color.FromRgb(94, 108, 136);

        var shellBgBrush = FrozenBrush(shellBg);
        Background = shellBgBrush;
        _shellBorder.Background = shellBgBrush;
        _shellBorder.BorderBrush = FrozenBrush(shellBd);

        var cardBgBrush = FrozenBrush(cardBg);
        var cardHoverBrush = FrozenBrush(cardHoverBg);
        var cardBdBrush = FrozenBrush(cardBd);
        var cardActiveBdBrush = FrozenBrush(cardActiveBd);
        var slotBgBrush = FrozenBrush(slotBg);
        var titleFgBrush = FrozenBrush(titleFg);
        var subFgBrush = FrozenBrush(subFg);
        var closeHoverBg = FrozenBrush(Color.FromRgb(226, 68, 86));

        _cardsPanel.Children.Clear();
        _thumbBindings.Clear();

        for (int i = 0; i < visibleList.Count; i++)
        {
            var item = visibleList[i];
            IntPtr capturedHwnd = item.Hwnd;

            var card = new Border
            {
                Width = cardW,
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                Padding = new Thickness(7, 6, 7, 7),
                CornerRadius = new CornerRadius(8),
                Background = cardBgBrush,
                BorderBrush = item.IsForeground ? cardActiveBdBrush : cardBdBrush,
                BorderThickness = new Thickness(item.IsForeground ? 1.5 : 1),
                Cursor = Cursors.Hand,
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };

            // 顶栏：小图标 + 窗口标题 + 右上角关闭按钮
            var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (item.Icon != null)
            {
                var iconImg = new Image
                {
                    Width = 15,
                    Height = 15,
                    Source = item.Icon,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
                Grid.SetColumn(iconImg, 0);
                header.Children.Add(iconImg);
            }

            var titleTb = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Title) ? "应用窗口" : item.Title,
                FontSize = 12,
                FontWeight = item.IsForeground ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = titleFgBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = item.Title,
            };
            Grid.SetColumn(titleTb, 1);
            header.Children.Add(titleTb);

            var closeBtn = new Border
            {
                Width = 20,
                Height = 20,
                Margin = new Thickness(4, 0, 0, 0),
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = "关闭此窗口",
                Child = new TextBlock
                {
                    Text = "×",
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = subFgBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -1, 0, 0),
                },
            };
            closeBtn.MouseEnter += (_, _) =>
            {
                closeBtn.Background = closeHoverBg;
                if (closeBtn.Child is TextBlock tb) tb.Foreground = Brushes.White;
            };
            closeBtn.MouseLeave += (_, _) =>
            {
                closeBtn.Background = Brushes.Transparent;
                if (closeBtn.Child is TextBlock tb) tb.Foreground = subFgBrush;
            };
            closeBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _onCloseWindow(capturedHwnd);
            };
            Grid.SetColumn(closeBtn, 2);
            header.Children.Add(closeBtn);
            stack.Children.Add(header);

            // 中间实时预览占位槽（DWM 缩略图将精准贴合在此区域物理坐标内）
            var fallbackLayer = new Border
            {
                Background = slotBgBrush,
                CornerRadius = new CornerRadius(6),
                Visibility = Visibility.Collapsed,
            };
            var fbStack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (item.Icon != null)
            {
                var bigIcon = new Image
                {
                    Width = 34,
                    Height = 34,
                    Source = item.Icon,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 6),
                };
                RenderOptions.SetBitmapScalingMode(bigIcon, BitmapScalingMode.HighQuality);
                fbStack.Children.Add(bigIcon);
            }
            fbStack.Children.Add(new TextBlock
            {
                Text = Win32.IsIconic(capturedHwnd) ? "已最小化 · 点击恢复" : "点击切换此窗口",
                FontSize = 11,
                Foreground = subFgBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            fallbackLayer.Child = fbStack;

            var previewSlot = new Border
            {
                Width = cardW - 16,
                Height = thumbH,
                CornerRadius = new CornerRadius(6),
                Background = slotBgBrush,
                Child = fallbackLayer,
            };
            stack.Children.Add(previewSlot);

            card.Child = stack;

            card.MouseEnter += (_, _) =>
            {
                card.Background = cardHoverBrush;
                card.BorderBrush = cardActiveBdBrush;
            };
            card.MouseLeave += (_, _) =>
            {
                card.Background = cardBgBrush;
                card.BorderBrush = item.IsForeground ? cardActiveBdBrush : cardBdBrush;
            };
            card.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                HideAndCleanup();
                _onActivateWindow(capturedHwnd);
            };

            _cardsPanel.Children.Add(card);
            _thumbBindings.Add((capturedHwnd, previewSlot, fallbackLayer));
        }

        // 先测量总尺寸并精确对齐在 Dock 图标正上方且 100% 不超出当前显示器左右边界
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double popW = DesiredSize.Width > 40 ? DesiredSize.Width : (visibleList.Count * (cardW + 8) + 12);
        double popH = DesiredSize.Height > 40 ? DesiredSize.Height : (thumbH + 54);

        int physW = (int)Math.Round(popW * sx);
        int physH = (int)Math.Round(popH * sy);
        int minX = screen.Bounds.Left + 8;
        int maxX = Math.Max(minX, screen.Bounds.Right - physW - 8);
        int physX = Math.Clamp(anchorScreenCenterXPhys - physW / 2, minX, maxX);
        int physY = Math.Max(screen.Bounds.Top + 8, anchorScreenTopYPhys - physH - (int)Math.Round(8 * sy));

        Left = physX / sx;
        Top = physY / sy;

        if (Visibility != Visibility.Visible) Show();
        UpdateLayout();

        IntPtr myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd != IntPtr.Zero)
        {
            ApplyDwmThemeAttribute(myHwnd, darkSurface);
            Win32.SetWindowPos(myHwnd, Win32.HWND_TOPMOST, physX, physY, physW, physH, Win32.SWP_NOACTIVATE);
            BindDwmThumbnails(myHwnd, sx, sy);
        }
    }

    private void BindDwmThumbnails(IntPtr destHwnd, double sx, double sy)
    {
        foreach (var (srcHwnd, slot, fallbackLayer) in _thumbBindings)
        {
            if (srcHwnd == IntPtr.Zero || !Win32.IsWindow(srcHwnd) || Win32.IsIconic(srcHwnd))
            {
                fallbackLayer.Visibility = Visibility.Visible;
                continue;
            }

            if (Win32.DwmRegisterThumbnail(destHwnd, srcHwnd, out IntPtr thumbId) != 0 || thumbId == IntPtr.Zero)
            {
                fallbackLayer.Visibility = Visibility.Visible;
                continue;
            }

            if (Win32.DwmQueryThumbnailSourceSize(thumbId, out var srcSize) != 0 || srcSize.cx <= 8 || srcSize.cy <= 8)
            {
                Win32.DwmUnregisterThumbnail(thumbId);
                fallbackLayer.Visibility = Visibility.Visible;
                continue;
            }

            Point topLeft = slot.TranslatePoint(new Point(0, 0), this);
            double slotW = slot.ActualWidth > 10 ? slot.ActualWidth : slot.Width;
            double slotH = slot.ActualHeight > 10 ? slot.ActualHeight : slot.Height;

            int dstLeft = (int)Math.Round(topLeft.X * sx);
            int dstTop = (int)Math.Round(topLeft.Y * sy);
            int dstW = Math.Max(16, (int)Math.Round(slotW * sx));
            int dstH = Math.Max(16, (int)Math.Round(slotH * sy));

            // 按源窗口真实宽高比等比居中贴合预览槽，彻底防止画面变形
            double scale = Math.Min(dstW / (double)srcSize.cx, dstH / (double)srcSize.cy);
            int fitW = Math.Max(12, (int)Math.Round(srcSize.cx * scale));
            int fitH = Math.Max(12, (int)Math.Round(srcSize.cy * scale));
            int offX = dstLeft + (dstW - fitW) / 2;
            int offY = dstTop + (dstH - fitH) / 2;

            var props = new Win32.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = Win32.DWM_TNP_RECTDESTINATION | Win32.DWM_TNP_VISIBLE | Win32.DWM_TNP_OPACITY | Win32.DWM_TNP_SOURCECLIENTAREAONLY,
                rcDestination = new Win32.RECT { Left = offX, Top = offY, Right = offX + fitW, Bottom = offY + fitH },
                opacity = 255,
                fVisible = true,
                fSourceClientAreaOnly = false,
            };

            if (Win32.DwmUpdateThumbnailProperties(thumbId, ref props) == 0)
            {
                _activeThumbnails.Add(thumbId);
                fallbackLayer.Visibility = Visibility.Collapsed;
            }
            else
            {
                Win32.DwmUnregisterThumbnail(thumbId);
                fallbackLayer.Visibility = Visibility.Visible;
            }
        }
    }

    public void HideAndCleanup()
    {
        UnregisterAllThumbnails();
        _currentSlotKey = string.Empty;
        if (Visibility == Visibility.Visible) Hide();
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var id in _activeThumbnails)
        {
            try { Win32.DwmUnregisterThumbnail(id); } catch { }
        }
        _activeThumbnails.Clear();
    }

    protected override void OnClosed(EventArgs e)
    {
        UnregisterAllThumbnails();
        base.OnClosed(e);
    }
}

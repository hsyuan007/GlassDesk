using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;
using GlassDesk.Models;
using GlassDesk.Services;

namespace GlassDesk.UI;

/// <summary>
/// 多屏通用的透明液态玻璃悬浮 Dock（主屏集成系统托盘，副屏自动同步主题与运行窗口）。
/// </summary>
public partial class DockWindow : Window
{
    private const int IconSide = 30;
    private readonly GlassConfig _config;
    private readonly string _targetDeviceName;
    private readonly bool _isPrimary;
    private readonly Action _onOpenSettings;
    private readonly Action _onConfigChanged;
    private readonly Action? _onTrayStateChanged;
    private readonly Action? _onAfterShowDesktop;
    private readonly SmartInputService? _smartInput;
    private readonly Action? _onExplorerRestarted;
    private readonly DispatcherTimer _refreshTimer;
    private uint _taskbarCreatedMsg;
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly Dictionary<string, int> _runningOrder = new(StringComparer.OrdinalIgnoreCase);
    private int _runningOrderSeq;
    private readonly List<DockSlotRef> _slotRefs = [];
    private string _lastStructureSig = string.Empty;
    private IntPtr _lastForegroundHwnd = IntPtr.Zero;
    private int _lastPhysX = int.MinValue, _lastPhysY = int.MinValue, _lastPhysW = -1, _lastPhysH = -1;
    private long _lastDpiRefreshTick;
    private long _lastDockResizeTick;
    private long _shellWakeUntilTick;
    private long _dockInteractUntilTick;
    private bool _hiddenByFullscreen;
    private int _nonFullscreenStreak;
    internal static volatile bool IsPrimaryInFullscreenGame;

    // 共享运行窗口快照，避免主副双屏各自重复 EnumWindows（CPU 消耗直接减半）
    private static long _sharedEnumTick;
    private static List<RunningWindowInfo> _sharedRunning = [];
    private static readonly Dictionary<uint, string> SharedPidPathCache = new();

    private enum AppDragMode
    {
        None = 0,
        ScrollPan = 1,
        ReorderPin = 2,
    }

    private bool _appDragPointerDown;
    private bool _appDragMoved;
    private AppDragMode _appDragMode;
    private Point _appDragStartPoint;
    private double _appDragStartOffset;
    private int _appDragPinnedIndex = -1;
    private int _appDragTargetPinIndex = -1;
    private long _suppressNextIconClickUntilTick;

    private sealed class DockSlotRef
    {
        public required Border Container { get; init; }
        public Border? IndicatorDot { get; init; }
        public required HashSet<IntPtr> Hwnds { get; init; }
        public bool IsForeground { get; set; }
        public int PinnedIndex { get; init; } = -1;
    }

    private static readonly Dictionary<string, string> SharedLnkTargetKeyCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 纯矢量零高斯模糊文字配色方案（绝不使用触发 D3DCompiler/NVIDIA 驱动加载且放大发糊的 DropShadowEffect）：
    /// 低透明度通透 Dock 使用亮白字 + 0.8px 矢量微阴影副本，70%~165% 任意放大始终锐利清晰且 0 GPU 占用。
    /// </summary>
    internal (Color Primary, Color Secondary, Color HoverBg, bool UseVectorShadow) GetDockInk(FenceWindow.GlassPalette palette)
    {
        bool useLightInk = palette.IsDark || _config.GlassOpacity < 0.52;
        if (useLightInk)
        {
            return (
                Color.FromRgb(248, 251, 255),
                Color.FromRgb(226, 235, 250),
                Color.FromArgb(58, 255, 255, 255),
                true);
        }
        return (
            palette.TextPrimary,
            palette.TextSecondary,
            Color.FromArgb(92, 255, 255, 255),
            false);
    }

    private sealed class RunningWindowInfo
    {
        public IntPtr Hwnd { get; init; }
        public string Title { get; init; } = string.Empty;
        public string ExePath { get; init; } = string.Empty;
        public string ProcessKey { get; init; } = string.Empty;
        public bool IsForeground { get; init; }
    }

    public DockWindow(
        GlassConfig config,
        string targetDeviceName,
        bool isPrimary,
        Action onOpenSettings,
        Action onConfigChanged,
        Action? onTrayStateChanged = null,
        Action? onAfterShowDesktop = null,
        SmartInputService? smartInput = null,
        Action? onExplorerRestarted = null)
    {
        InitializeComponent();
        ShowActivated = false;
        _config = config;
        _targetDeviceName = targetDeviceName;
        _isPrimary = isPrimary;
        _onOpenSettings = onOpenSettings;
        _onConfigChanged = onConfigChanged;
        _onTrayStateChanged = onTrayStateChanged;
        _onAfterShowDesktop = onAfterShowDesktop;
        _smartInput = smartInput;
        _onExplorerRestarted = onExplorerRestarted;

        SourceInitialized += OnSourceInitialized;
        PreviewMouseDown += (_, _) => _dockInteractUntilTick = Environment.TickCount64 + 850;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _refreshTimer.Tick += (_, _) => RefreshTick();
        _refreshTimer.Start();

        DpiChanged += (_, e) =>
        {
            // 仅在 DPI 实际发生明显变化且距上次超过 1.5 秒时轻刷新，彻底根除 WM_DPICHANGED 死循环
            if (Math.Abs(e.NewDpi.DpiScaleX - e.OldDpi.DpiScaleX) < 0.02) return;
            long now = Environment.TickCount64;
            if (now - _lastDpiRefreshTick < 1500) return;
            _lastDpiRefreshTick = now;
            _lastPhysW = -1;
            Dispatcher.BeginInvoke(() => ResizeAndReposition());
        };
        ApplyVisualStyle(rebuildItems: true);
    }

    private Forms.Screen? ResolveTargetScreen()
    {
        var all = Forms.Screen.AllScreens;
        var exact = all.FirstOrDefault(s => s.DeviceName.Equals(_targetDeviceName, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        return _isPrimary ? Forms.Screen.PrimaryScreen : null;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        // 常驻 WS_EX_NOACTIVATE 确保按 Win 键展开开始菜单时鼠标移上 Dock 100% 触发悬停高亮且不误藏；
        // 仅在真正点击应用图标的 1ms 瞬间临时交接前台以自动收起开始菜单并强力拉起网易云 / UU 等窗口！
        Win32.MakeToolWindow(hwnd, noActivate: true);
        // 禁用 Windows DWM 窗口淡入/缩放过渡动画，确保按 Win 键瞬间第 1 帧直接全亮弹出零拖沓
        int disableAnim = 1;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableAnim, sizeof(int));
        if (_isPrimary)
        {
            _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");
            HwndSource.FromHwnd(hwnd)?.AddHook(DockWndProc);
        }
        ResizeAndReposition(force: true);
    }

    private IntPtr DockWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            Dispatcher.BeginInvoke(() => _onExplorerRestarted?.Invoke());
        }
        return IntPtr.Zero;
    }

    public void ApplyVisualStyle(bool rebuildItems = false)
    {
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        GlassSurface.Apply(DockBorder, _config, palette, Color.FromRgb(182, 206, 255));
        var ink = GetDockInk(palette);
        var primaryBrush = new SolidColorBrush(ink.Primary);
        var secondaryBrush = new SolidColorBrush(ink.Secondary);
        var dividerBrush = new SolidColorBrush(palette.DividerColor);
        primaryBrush.Freeze();
        secondaryBrush.Freeze();
        dividerBrush.Freeze();

        ClockTimeText.Foreground = primaryBrush;
        ClockDateText.Foreground = secondaryBrush;
        var shadowVis = ink.UseVectorShadow ? Visibility.Visible : Visibility.Collapsed;
        ClockTimeShadow.Visibility = shadowVis;
        ClockDateShadow.Visibility = shadowVis;
        QuickSettingsBtn.Foreground = primaryBrush;
        SettingsBtn.Foreground = primaryBrush;
        ScrollLeftBtn.Foreground = primaryBrush;
        ScrollRightBtn.Foreground = primaryBrush;
        DividerLeft.Background = dividerBrush;
        DividerRight.Background = dividerBrush;

        DockItemsHost.LayoutTransform = Math.Abs(_config.DockScale - 1) < 0.001
            ? Transform.Identity
            : new ScaleTransform(_config.DockScale, _config.DockScale);

        DrawTray();
        if (rebuildItems)
        {
            _lastStructureSig = string.Empty;
            RefreshTick(force: true);
        }
        else
        {
            ResizeAndReposition(force: true);
        }
    }

    public void ResizeAndReposition(bool force = false)
    {
        var screen = ResolveTargetScreen();
        if (screen == null) return;

        var (sx, sy) = Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32);
        double screenW = screen.Bounds.Width / sx;
        bool barHidden = _isPrimary ? TrayLayout.Merged : TrayLayout.IsSecondaryMerged;
        int bottomPhys = barHidden ? screen.Bounds.Bottom : screen.WorkingArea.Bottom;

        double scale = Math.Clamp(_config.DockScale, 0.70, 1.65);
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        AppScroll.MaxWidth = double.PositiveInfinity;
        DockLeftGroup.Measure(free);
        AppsPanel.Measure(free);
        DockRightGroup.Measure(free);

        double leftUnscaledW = DockLeftGroup.DesiredSize.Width;
        double appsUnscaledW = AppsPanel.DesiredSize.Width;
        double rightUnscaledW = DockRightGroup.DesiredSize.Width;
        double sideControlsUnscaled = leftUnscaledW + rightUnscaledW;
        const double chromePadX = 20; // Border Padding(8+8) + BorderThickness(1+1) + 余量(2)

        var (targetW, appScrollMaxW) = ComputeDockWidthLayout(
            screenW,
            scale,
            _config.DockCustomWidth,
            sideControlsUnscaled,
            appsUnscaledW,
            chromePadX);

        // 若缩窄导致应用图标溢出，为左右微型 ‹ › 翻页箭头预留出宽裕空间，绝不挤爆外框
        bool willOverflow = appsUnscaledW > appScrollMaxW + 2;
        double effectiveAppMaxW = willOverflow ? Math.Max(44, appScrollMaxW - 36) : appScrollMaxW;
        AppScroll.MaxWidth = effectiveAppMaxW;
        DockItemsHost.Measure(new Size(Math.Max(120, targetW - chromePadX), double.PositiveInfinity));

        double contentH = Math.Max(DockLeftGroup.DesiredSize.Height,
            Math.Max(AppsPanel.DesiredSize.Height, DockRightGroup.DesiredSize.Height)) * scale;
        double targetH = Math.Max(Math.Ceiling(50 * scale), Math.Ceiling(contentH + 10));

        // 贴底且拉满整屏时自动收小圆角，视觉更干净利落；居中悬浮态保持圆润胶囊
        bool fullWidthDocked = targetW >= screenW - 10 && _config.DockBottomMargin <= 1;
        DockBorder.CornerRadius = fullWidthDocked ? new CornerRadius(6, 6, 0, 0) : new CornerRadius(8);

        int physW = (int)Math.Round(targetW * sx);
        int physH = (int)Math.Round(targetH * sy);
        int physX = screen.Bounds.Left + (screen.Bounds.Width - physW) / 2;
        int physY = bottomPhys - physH - (int)Math.Round(_config.DockBottomMargin * sy);

        if (!force && Math.Abs(physX - _lastPhysX) <= 1 && Math.Abs(physY - _lastPhysY) <= 1
            && Math.Abs(physW - _lastPhysW) <= 1 && Math.Abs(physH - _lastPhysH) <= 1)
            return;

        _lastPhysX = physX;
        _lastPhysY = physY;
        _lastPhysW = physW;
        _lastPhysH = physH;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        double logicalX = physX / sx;
        double logicalY = physY / sy;
        if (double.IsNaN(Width) || Math.Abs(Width - targetW) > 0.5) Width = targetW;
        if (double.IsNaN(Height) || Math.Abs(Height - targetH) > 0.5) Height = targetH;
        if (double.IsNaN(Left) || Math.Abs(Left - logicalX) > 0.5) Left = logicalX;
        if (double.IsNaN(Top) || Math.Abs(Top - logicalY) > 0.5) Top = logicalY;
        if (hwnd != IntPtr.Zero)
        {
            Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, physX, physY, physW, physH, Win32.SWP_NOACTIVATE);
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateScrollNavButtons);
    }

    internal static (double TargetWidth, double AppScrollMaxWidth) ComputeDockWidthLayout(
        double screenWidth,
        double scale,
        double customWidth,
        double sideControlsUnscaled,
        double appsUnscaledWidth,
        double chromePadX = 20)
    {
        double clampedScale = Math.Clamp(scale, 0.70, 1.65);
        double maxScreenW = Math.Max(240, screenWidth);

        if (customWidth >= 240)
        {
            // 保证即使缩到最窄极限也完整保留左右段 + 至少 1 个应用图标与 ‹ › 滑轨箭头，绝不裁爆右侧时钟
            double minSafeW = Math.Min(maxScreenW, Math.Max(240, Math.Ceiling((sideControlsUnscaled + 84) * clampedScale + chromePadX)));
            double targetW = Math.Clamp(customWidth, minSafeW, maxScreenW);
            if (maxScreenW - targetW <= 14) targetW = maxScreenW; // 接近满屏自动吸附满宽
            double appMax = Math.Max(44, Math.Floor((targetW - chromePadX) / clampedScale - sideControlsUnscaled));
            return (targetW, appMax);
        }

        double autoMaxApp = Math.Max(44, Math.Floor((maxScreenW - 44) / clampedScale - sideControlsUnscaled));
        double naturalW = Math.Ceiling((sideControlsUnscaled + Math.Min(appsUnscaledWidth, autoMaxApp)) * clampedScale + chromePadX);
        double clampedAutoW = Math.Max(240, Math.Min(maxScreenW - 12, naturalW));
        return (clampedAutoW, autoMaxApp);
    }

    private void ScrollApps(object sender, MouseWheelEventArgs e)
    {
        if (AppScroll.ScrollableWidth <= 0) return;
        AppScroll.ScrollToHorizontalOffset(Math.Clamp(AppScroll.HorizontalOffset - Math.Sign(e.Delta) * 88, 0, AppScroll.ScrollableWidth));
        UpdateScrollNavButtons();
        e.Handled = true;
    }

    private void ScrollLeftBtn_Click(object sender, RoutedEventArgs e)
    {
        DismissStartMenuIfOpen();
        if (AppScroll.ScrollableWidth <= 0) return;
        double step = Math.Max(88, AppScroll.ViewportWidth * 0.72);
        AppScroll.ScrollToHorizontalOffset(Math.Max(0, AppScroll.HorizontalOffset - step));
        UpdateScrollNavButtons();
    }

    private void ScrollRightBtn_Click(object sender, RoutedEventArgs e)
    {
        DismissStartMenuIfOpen();
        if (AppScroll.ScrollableWidth <= 0) return;
        double step = Math.Max(88, AppScroll.ViewportWidth * 0.72);
        AppScroll.ScrollToHorizontalOffset(Math.Min(AppScroll.ScrollableWidth, AppScroll.HorizontalOffset + step));
        UpdateScrollNavButtons();
    }

    private void AppScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateScrollNavButtons();

    private void UpdateScrollNavButtons()
    {
        bool overflow = AppScroll.ScrollableWidth > 2;
        if (!overflow)
        {
            ScrollLeftBtn.Visibility = Visibility.Collapsed;
            ScrollRightBtn.Visibility = Visibility.Collapsed;
            return;
        }
        ScrollLeftBtn.Visibility = AppScroll.HorizontalOffset > 1 ? Visibility.Visible : Visibility.Collapsed;
        ScrollRightBtn.Visibility = AppScroll.HorizontalOffset < AppScroll.ScrollableWidth - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AppScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dockInteractUntilTick = Environment.TickCount64 + 850;
        _appDragPointerDown = true;
        _appDragMoved = false;
        _appDragMode = AppDragMode.None;
        _appDragStartPoint = e.GetPosition(AppScroll);
        _appDragStartOffset = AppScroll.HorizontalOffset;
        _appDragPinnedIndex = ResolvePinnedIndexFromVisual(e.OriginalSource as DependencyObject);
        _appDragTargetPinIndex = _appDragPinnedIndex;
    }

    private void AppScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_appDragPointerDown) return;
        // 远程桌面丢 MouseUp 自愈：松开左键立刻退出拖拽，绝不死锁鼠标
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndAppDrag(commitReorder: false);
            return;
        }

        Point cur = e.GetPosition(AppScroll);
        double dx = cur.X - _appDragStartPoint.X;
        if (!_appDragMoved)
        {
            if (Math.Abs(dx) < 6) return;

            if (AppScroll.ScrollableWidth > 2)
            {
                _appDragMode = AppDragMode.ScrollPan;
            }
            else if (_appDragPinnedIndex >= 0 && _config.PinnedApps.Count > 1)
            {
                _appDragMode = AppDragMode.ReorderPin;
            }
            else
            {
                return;
            }

            _appDragMoved = true;
            AppScroll.CaptureMouse();
            AppScroll.Cursor = _appDragMode == AppDragMode.ScrollPan ? Cursors.ScrollWE : Cursors.SizeWE;
        }

        _dockInteractUntilTick = Environment.TickCount64 + 650;

        if (_appDragMode == AppDragMode.ScrollPan)
        {
            double nextOffset = Math.Clamp(_appDragStartOffset - dx, 0, AppScroll.ScrollableWidth);
            AppScroll.ScrollToHorizontalOffset(nextOffset);
            UpdateScrollNavButtons();
            e.Handled = true;
            return;
        }

        if (_appDragMode == AppDragMode.ReorderPin)
        {
            Point inPanel = e.GetPosition(AppsPanel);
            int targetIdx = ComputePinnedDropIndex(inPanel.X, _config.PinnedApps.Count);
            if (targetIdx != _appDragTargetPinIndex)
            {
                _appDragTargetPinIndex = targetIdx;
                UpdatePinDragPreviewVisuals(_appDragPinnedIndex, _appDragTargetPinIndex);
            }
            e.Handled = true;
        }
    }

    private void AppScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_appDragPointerDown) return;
        bool wasMoved = _appDragMoved;
        EndAppDrag(commitReorder: wasMoved && _appDragMode == AppDragMode.ReorderPin);
        if (wasMoved)
        {
            _suppressNextIconClickUntilTick = Environment.TickCount64 + 180;
            e.Handled = true;
        }
    }

    private void AppScroll_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_appDragPointerDown)
        {
            EndAppDrag(commitReorder: false);
        }
    }

    private void EndAppDrag(bool commitReorder)
    {
        int fromIdx = _appDragPinnedIndex;
        int toIdx = _appDragTargetPinIndex;
        bool wasReorder = _appDragMode == AppDragMode.ReorderPin;

        _appDragPointerDown = false;
        _appDragMoved = false;
        _appDragMode = AppDragMode.None;
        _appDragPinnedIndex = -1;
        _appDragTargetPinIndex = -1;
        AppScroll.ClearValue(CursorProperty);
        if (AppScroll.IsMouseCaptured) AppScroll.ReleaseMouseCapture();
        if (wasReorder) UpdatePinDragPreviewVisuals(-1, -1);

        if (commitReorder && fromIdx >= 0 && toIdx >= 0 && fromIdx != toIdx
            && MovePinnedAppOrder(_config.PinnedApps, fromIdx, toIdx))
        {
            _lastStructureSig = string.Empty;
            _onConfigChanged();
            ForceRefresh();
        }
    }

    private int ResolvePinnedIndexFromVisual(DependencyObject? source)
    {
        while (source != null && source != AppsPanel)
        {
            if (source is Border b)
            {
                var slot = _slotRefs.FirstOrDefault(s => ReferenceEquals(s.Container, b));
                if (slot != null) return slot.PinnedIndex;
            }
            source = VisualTreeHelper.GetParent(source);
        }
        return -1;
    }

    private void UpdatePinDragPreviewVisuals(int draggingIdx, int targetIdx)
    {
        var dropBrush = new SolidColorBrush(Color.FromArgb(215, 130, 196, 255));
        dropBrush.Freeze();
        var activeBd = new SolidColorBrush(Color.FromArgb(115, 255, 255, 255));
        activeBd.Freeze();

        foreach (var slot in _slotRefs)
        {
            if (slot.PinnedIndex < 0) continue;
            slot.Container.Opacity = slot.PinnedIndex == draggingIdx ? 0.52 : 1.0;
            if (draggingIdx >= 0 && slot.PinnedIndex == targetIdx && targetIdx != draggingIdx)
            {
                slot.Container.BorderBrush = dropBrush;
                slot.Container.BorderThickness = new Thickness(1.5);
            }
            else
            {
                slot.Container.BorderBrush = slot.IsForeground ? activeBd : Brushes.Transparent;
                slot.Container.BorderThickness = new Thickness(1);
            }
        }
    }

    internal static int ComputePinnedDropIndex(double localX, int pinnedCount, double slotWidth = 44.0)
    {
        if (pinnedCount <= 0) return -1;
        int raw = (int)Math.Floor(localX / Math.Max(1.0, slotWidth));
        return Math.Clamp(raw, 0, pinnedCount - 1);
    }

    internal static bool MovePinnedAppOrder(List<DockPinItem> pinnedApps, int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || toIndex < 0 || fromIndex >= pinnedApps.Count || toIndex >= pinnedApps.Count || fromIndex == toIndex)
            return false;
        var item = pinnedApps[fromIndex];
        pinnedApps.RemoveAt(fromIndex);
        pinnedApps.Insert(toIndex, item);
        return true;
    }

    private void DockResizeTop_DragDelta(object sender, DragDeltaEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - _lastDockResizeTick < 16) return;
        _lastDockResizeTick = now;
        _dockInteractUntilTick = now + 600;

        // 向上拖放大，向下拖缩小，实时响应并居中贴底
        double deltaScale = -e.VerticalChange / 64.0;
        double next = Math.Round(Math.Clamp(_config.DockScale + deltaScale, 0.70, 1.65), 2);
        if (Math.Abs(next - _config.DockScale) < 0.01) return;
        _config.DockScale = next;
        DockItemsHost.LayoutTransform = Math.Abs(next - 1.0) < 0.001
            ? Transform.Identity
            : new ScaleTransform(next, next);
        ResizeAndReposition(force: true);
    }

    private void DockResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - _lastDockResizeTick < 16) return;
        _lastDockResizeTick = now;
        _dockInteractUntilTick = now + 600;

        // 向下拖紧贴屏底 (0px)，向上拖抬起悬浮 (最高 48px)
        double next = Math.Round(Math.Clamp(_config.DockBottomMargin - e.VerticalChange, 0, 48));
        if (Math.Abs(next - _config.DockBottomMargin) < 0.5) return;
        _config.DockBottomMargin = next;
        ResizeAndReposition(force: true);
    }

    private void DockResizeLeft_DragDelta(object sender, DragDeltaEventArgs e) => AdjustDockCustomWidth(-e.HorizontalChange * 2.0);
    private void DockResizeRight_DragDelta(object sender, DragDeltaEventArgs e) => AdjustDockCustomWidth(e.HorizontalChange * 2.0);

    private void AdjustDockCustomWidth(double widthDelta)
    {
        long now = Environment.TickCount64;
        if (now - _lastDockResizeTick < 16) return;
        _lastDockResizeTick = now;
        _dockInteractUntilTick = now + 600;

        var screen = ResolveTargetScreen();
        if (screen == null) return;
        var (sx, _) = Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32);
        double maxW = screen.Bounds.Width / sx;
        double scale = Math.Clamp(_config.DockScale, 0.70, 1.65);
        double sideW = DockLeftGroup.ActualWidth + DockRightGroup.ActualWidth;
        double minW = Math.Min(maxW, Math.Max(240, Math.Ceiling((sideW + 84) * scale + 20)));
        double baseW = _config.DockCustomWidth >= 240 ? _config.DockCustomWidth : (ActualWidth > 200 ? ActualWidth : Width);
        double nextW = Math.Round(Math.Clamp(baseW + widthDelta, minW, maxW));
        if (maxW - nextW <= 14) nextW = Math.Round(maxW);
        _config.DockCustomWidth = nextW;
        ResizeAndReposition(force: true);
    }

    private double _lastIconScale = 1.0;

    private void DockResize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        bool scaleChanged = Math.Abs(_config.DockScale - _lastIconScale) >= 0.08;
        if (scaleChanged) _lastIconScale = _config.DockScale;
        _onConfigChanged();
        if (scaleChanged) ApplyVisualStyle(rebuildItems: true);
    }

    private void DockResizeTop_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        _config.DockScale = 1.0;
        _onConfigChanged();
        e.Handled = true;
    }

    private void DockResizeBottom_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        _config.DockBottomMargin = 6;
        _onConfigChanged();
        e.Handled = true;
    }

    private void DockResizeWidth_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        _config.DockCustomWidth = 0;
        _onConfigChanged();
        e.Handled = true;
    }

    public void ForceRefresh() => RefreshTick(force: true);

    public void EnsureVisibleNow()
    {
        if (!_config.EnableDock || _closed) return;
        if (Visibility != Visibility.Visible) Show();
        ResizeAndReposition();
    }

    private bool IsUserInteractingWithDock()
    {
        if (Environment.TickCount64 < _dockInteractUntilTick) return true;
        if (Visibility != Visibility.Visible) return false;
        if (IsMouseOver || IsActive) return true;

        // 同时用物理光标坐标兜底（含 ±10px 缓冲），确保鼠标正指在或刚点击 Dock 时绝对不会被误隐藏
        if (_lastPhysW > 0 && _lastPhysH > 0 && Win32.GetCursorPos(out var pt))
        {
            if (pt.X >= _lastPhysX - 10 && pt.X <= _lastPhysX + _lastPhysW + 10
                && pt.Y >= _lastPhysY - 10 && pt.Y <= _lastPhysY + _lastPhysH + 10)
                return true;
        }

        // 若前台窗口正是本程序自身（用户刚点到 Dock 或控制中心），绝不自杀隐藏
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == _selfPid) return true;
        }
        return false;
    }

    /// <summary>
    /// 零延迟事件驱动入口（由 EVENT_SYSTEM_FOREGROUND / EVENT_OBJECT_UNCLOAKED 0ms 直调）：
    /// - 按 Win 键呼出开始菜单/搜索/任务切换时 < 5ms 先亮屏，绝不等 500ms 轮询也不等 EnumWindows 重建；
    /// - 关掉开始菜单或切回全屏游戏时 < 5ms 立刻隐藏退让（但只要鼠标正指在或刚点过 Dock 绝不误藏！）。
    /// </summary>
    public void OnShellOrForegroundEvent(IntPtr hwnd, bool isShellWake)
    {
        if (_closed || !_config.EnableDock) return;
        if (isShellWake && _isPrimary)
        {
            // 无论是否启用全屏自动隐藏，只要开始菜单/搜索弹出就立刻防 Shell_TrayWnd 重置区域拦截鼠标
            TrayLayout.EnsurePrimaryClippedIfMerged(checkWorkArea: false);
        }
        if (!_config.DockAutoHideInFullscreen) return;
        if (hwnd != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(hwnd, out uint evPid);
            if (evPid == _selfPid) return;
        }
        var screen = ResolveTargetScreen();
        if (screen == null) return;

        if (isShellWake)
        {
            // 按下 Win 键 / 搜索 / 任务切换：立即给 1200ms 初始保护窗并 0ms 亮屏
            _shellWakeUntilTick = Environment.TickCount64 + 1200;
            InstantShowForShell(screen, hwnd);
            return;
        }

        // 若焦点明确切回了覆盖本屏的全屏游戏，先检查用户是不是正在指着/点击 Dock（防开始菜单失焦回弹误杀 Dock！）
        if (hwnd != IntPtr.Zero && Win32.IsFullscreenWindowOnScreen(hwnd, screen.Bounds, _selfPid))
        {
            if (IsUserInteractingWithDock() || Win32.IsAnyStartMenuVisibleOnScreen())
                return;
            _shellWakeUntilTick = 0;
            _hiddenByFullscreen = true;
            _nonFullscreenStreak = 0;
            if (_isPrimary) IsPrimaryInFullscreenGame = true;
            if (Visibility == Visibility.Visible) Hide();
            return;
        }

        // 若原本处于全屏隐藏态，且新焦点切到了当前屏幕上的非全屏普通应用（如 Alt+Tab 切回桌面/聊天），0ms 检查放行
        if (_hiddenByFullscreen && hwnd != IntPtr.Zero && Win32.GetWindowRect(hwnd, out var r))
        {
            int cx = (r.Left + r.Right) / 2;
            int cy = (r.Top + r.Bottom) / 2;
            bool onThisScreen = cx >= screen.Bounds.Left && cx < screen.Bounds.Right
                && cy >= screen.Bounds.Top && cy < screen.Bounds.Bottom;
            if (onThisScreen && !Win32.IsScreenCoveredByFullscreen(screen.Bounds, _selfPid, _isPrimary))
            {
                InstantShowForShell(screen, hwnd);
            }
        }
    }

    private void InstantShowForShell(Forms.Screen screen, IntPtr triggerHwnd = default)
    {
        // 副屏若已正常显示则直接跳过，把 100% 瞬间算力留给主屏 Dock 首帧弹出
        if (!_isPrimary && Visibility == Visibility.Visible && !_hiddenByFullscreen)
            return;

        // 防止按 Win 键瞬间 Explorer 重设 Shell_TrayWnd 区域盖在 Dock 头上拦截鼠标悬停与点击
        if (_isPrimary) TrayLayout.EnsurePrimaryClippedIfMerged();

        bool wasHidden = Visibility != Visibility.Visible;
        _hiddenByFullscreen = false;
        _nonFullscreenStreak = 0;
        if (_isPrimary) IsPrimaryInFullscreenGame = false;

        // 仅在极端冷态（尚未构建过图标）时才同步构建；正常情况直接用预热好的界面 < 5ms 秒弹！
        if (_slotRefs.Count == 0 || _lastPhysW <= 0)
        {
            var (preRun, preFg) = GetSharedRunningWindows();
            _lastStructureSig = BuildStructureSignature(preRun) + screen.Bounds + (TrayLayout.IsSecondaryMerged ? "S1" : "S0") + (TrayLayout.Merged ? "M1" : "M0");
            _lastForegroundHwnd = preFg;
            RebuildAppsPanel(preRun, screen);
            UpdateLayout();
            ResizeAndReposition(force: true);
        }

        if (Visibility != Visibility.Visible)
        {
            Show();
            if (ActualWidth < 10) UpdateLayout();
        }

        IntPtr myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd != IntPtr.Zero && _lastPhysW > 0 && _lastPhysH > 0)
        {
            Win32.SetWindowPos(myHwnd, Win32.HWND_TOPMOST, _lastPhysX, _lastPhysY, _lastPhysW, _lastPhysH,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }
        else
        {
            ResizeAndReposition(force: true);
        }

        // 先亮屏后再在后台低优先级同步新开的窗口、二次确认顶部 Z-order 并记录一次诊断命中结果
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_closed && Visibility == Visibility.Visible)
            {
                if (_isPrimary) TrayLayout.EnsurePrimaryClippedIfMerged();
                IntPtr h = new WindowInteropHelper(this).Handle;
                if (h != IntPtr.Zero && _lastPhysW > 0 && _lastPhysH > 0)
                    Win32.SetWindowPos(h, Win32.HWND_TOPMOST, _lastPhysX, _lastPhysY, _lastPhysW, _lastPhysH, Win32.SWP_NOACTIVATE);
                if (wasHidden && _isPrimary) LogShellWakeHitDiagnostic(triggerHwnd, h);
                RefreshTick(force: false);
            }
        });
    }

    private void LogShellWakeHitDiagnostic(IntPtr triggerHwnd, IntPtr myHwnd)
    {
        try
        {
            var pt = new Win32.POINT { X = _lastPhysX + _lastPhysW / 2, Y = _lastPhysY + _lastPhysH / 2 };
            IntPtr hit = Win32.WindowFromPoint(pt);
            IntPtr hitRoot = hit != IntPtr.Zero ? Win32.GetAncestor(hit, 2) : IntPtr.Zero;
            string hitCls = hitRoot != IntPtr.Zero ? Win32.GetClassNameFast(hitRoot) : string.Empty;
            uint hitPid = 0;
            if (hitRoot != IntPtr.Zero) Win32.GetWindowThreadProcessId(hitRoot, out hitPid);
            string hitProc = hitPid == _selfPid ? "GlassDesk(SELF)" : Path.GetFileNameWithoutExtension(Win32.TryGetProcessPath(hitPid));

            string trigCls = triggerHwnd != IntPtr.Zero ? Win32.GetClassNameFast(triggerHwnd) : string.Empty;
            App.Log($"ShellWake: trig=0x{triggerHwnd.ToInt64():X}({trigCls}) dock=({_lastPhysX},{_lastPhysY} {_lastPhysW}x{_lastPhysH}) hitCenter={hitProc}({hitCls}) matchSelf={hitRoot == myHwnd}");
        }
        catch { }
    }

    private void PrewarmForFullscreen(Forms.Screen screen)
    {
        // 先提前在隐藏态创建底层 Win32 HWND 并禁用 DWM 动画（不显示、不抢焦），彻底消除首次按 Win 键冷建延迟！
        var helper = new WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero)
        {
            IntPtr h = helper.EnsureHandle();
            if (h != IntPtr.Zero)
            {
                Win32.MakeToolWindow(h, noActivate: true);
                int disableAnim = 1;
                Win32.DwmSetWindowAttribute(h, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableAnim, sizeof(int));
            }
        }

        if (_slotRefs.Count == 0 || _lastPhysW <= 0)
        {
            var (preRun, preFg) = GetSharedRunningWindows();
            _lastStructureSig = BuildStructureSignature(preRun) + screen.Bounds + (TrayLayout.IsSecondaryMerged ? "S1" : "S0") + (TrayLayout.Merged ? "M1" : "M0");
            _lastForegroundHwnd = preFg;
            RebuildAppsPanel(preRun, screen);
            UpdateLayout();
            ResizeAndReposition(force: true);
        }
    }

    private void RefreshTick(bool force = false)
    {
        if (_closed) return;
        var now = DateTime.Now;
        string timeStr = now.ToString("HH:mm");
        string dateStr = now.ToString("MM/dd");
        if (ClockTimeText.Text != timeStr)
        {
            ClockTimeText.Text = timeStr;
            ClockTimeShadow.Text = timeStr;
        }
        if (ClockDateText.Text != dateStr)
        {
            ClockDateText.Text = dateStr;
            ClockDateShadow.Text = dateStr;
        }

        var screen = ResolveTargetScreen();
        if (!_config.EnableDock || screen == null)
        {
            if (Visibility == Visibility.Visible) Hide();
            return;
        }

        if (_isPrimary)
        {
            _smartInput?.PollForegroundFallback(Win32.GetForegroundWindow());
            // O(1) 轻量核验：防开始菜单/显示抖动后 Shell_TrayWnd 复原抢鼠标，或系统抢回 48px 底部工作区空带
            TrayLayout.EnsurePrimaryClippedIfMerged(checkWorkArea: true);
        }

        if (_config.DockAutoHideInFullscreen)
        {
            // 全屏游戏期间只认 Win 键与 左Alt+Tab 唤醒，彻底免疫音量条与通知浮窗误弹
            bool shellWantsDock = Environment.TickCount64 < _shellWakeUntilTick
                || IsUserInteractingWithDock()
                || Win32.IsFullscreenAllowedWakeWindow(Win32.GetForegroundWindow());
            bool fullscreen = !shellWantsDock && Win32.IsScreenCoveredByFullscreen(screen.Bounds, _selfPid, _isPrimary);
            if (_isPrimary) IsPrimaryInFullscreenGame = fullscreen;
            if (fullscreen)
            {
                // 若主屏在全屏游戏中启动或未预热，静默完成图标与底层 HWND 预热（不 Show），保证第 1 下按 Win 键即 < 5ms 完整秒弹！
                PrewarmForFullscreen(screen);
                // 全屏游戏中绝对免打扰：彻底停止托盘轮询、任务栏重绘与底边呼出，并将保底轮询降频至 1.5s（0ms 事件驱动照常瞬弹）
                if (_refreshTimer.Interval != TimeSpan.FromMilliseconds(1500))
                    _refreshTimer.Interval = TimeSpan.FromMilliseconds(1500);
                _hiddenByFullscreen = true;
                _nonFullscreenStreak = 0;
                if (Visibility == Visibility.Visible) Hide();
                return;
            }

            if (_hiddenByFullscreen)
            {
                // 按下 Win 键呼出开始菜单/任务切换时 0ms 瞬弹，无需等待防抖；普通退出全屏防抖 2 帧防误闪
                if (!shellWantsDock)
                {
                    _nonFullscreenStreak++;
                    if (_nonFullscreenStreak < 2) return;
                }
                _hiddenByFullscreen = false;
                if (_isPrimary) IsPrimaryInFullscreenGame = false;
            }
        }
        else
        {
            _hiddenByFullscreen = false;
            if (_isPrimary) IsPrimaryInFullscreenGame = false;
        }

        // 日常稳态 750ms 保底轮询（前台切换/Win键已走 0ms 事件驱动），游戏期副屏 1500ms 极限省电零干扰
        var desiredInterval = (!_isPrimary && IsPrimaryInFullscreenGame)
            ? TimeSpan.FromMilliseconds(1500)
            : TimeSpan.FromMilliseconds(750);
        if (_refreshTimer.Interval != desiredInterval) _refreshTimer.Interval = desiredInterval;

        // 仅在非全屏的「Dock 自动贴底隐藏」模式下监听底边鼠标呼出
        if (_config.DockAutoHideEdge)
        {
            bool cursorAtBottomEdge = false;
            if (Win32.GetCursorPos(out var pt))
            {
                bool barHidden = _isPrimary ? TrayLayout.Merged : TrayLayout.IsSecondaryMerged;
                int trigger = barHidden ? screen.Bounds.Bottom : screen.WorkingArea.Bottom;
                cursorAtBottomEdge = pt.X >= screen.Bounds.Left && pt.X < screen.Bounds.Right
                    && pt.Y >= trigger - 16 && pt.Y <= screen.Bounds.Bottom;
            }
            if (!cursorAtBottomEdge && !IsMouseOver)
            {
                if (Visibility == Visibility.Visible) Hide();
                return;
            }
        }

        // 获取双屏共享运行窗口快照：仅在应用集合变化时重建按钮；切屏只换激活窗口时 0ms 原地高亮，零卡顿零错位！
        var (running, fgHwnd) = GetSharedRunningWindows();
        string structSig = BuildStructureSignature(running) + screen.Bounds + (TrayLayout.IsSecondaryMerged ? "S1" : "S0") + (TrayLayout.Merged ? "M1" : "M0");
        bool structureChanged = force || structSig != _lastStructureSig;
        if (structureChanged)
        {
            _lastStructureSig = structSig;
            _lastForegroundHwnd = fgHwnd;
            RebuildAppsPanel(running, screen);
        }
        else if (fgHwnd != _lastForegroundHwnd)
        {
            _lastForegroundHwnd = fgHwnd;
            UpdateActiveHighlightInPlace(fgHwnd);
        }

        if (Visibility != Visibility.Visible)
        {
            // 先把内容测量布局完再显示，并立刻同步一次物理宽度，彻底解决第 1 次按 Win 键弹出被截断一半的问题
            UpdateLayout();
            Show();
            UpdateLayout();
            ResizeAndReposition(force: true);
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!_closed && Visibility == Visibility.Visible)
                {
                    UpdateLayout();
                    ResizeAndReposition(force: true);
                }
            });
        }
        else if (structureChanged)
        {
            UpdateLayout();
            ResizeAndReposition(force: true);
            if (_isPrimary) ScheduleQuickTrayRefresh();
        }

        if (_isPrimary) PollTray();
    }

    private string BuildStructureSignature(List<RunningWindowInfo> running)
    {
        var sb = new StringBuilder();
        sb.Append(_config.ThemePreset).Append('|').Append(_config.HideShortcutArrows ? '1' : '0').Append('|');
        foreach (var p in _config.PinnedApps) sb.Append(p.Path).Append('|');
        sb.Append("##");
        foreach (var r in running.OrderBy(x => x.Hwnd.ToInt64()))
            sb.Append(r.Hwnd.ToInt64()).Append('|');
        return sb.ToString();
    }

    private static readonly SolidColorBrush FrozenActiveBg = CreateFrozenBrush(Color.FromArgb(62, 255, 255, 255));
    private static readonly SolidColorBrush FrozenActiveBd = CreateFrozenBrush(Color.FromArgb(115, 255, 255, 255));
    private static readonly SolidColorBrush FrozenLightActiveDot = CreateFrozenBrush(Color.FromRgb(152, 206, 255));
    private static readonly SolidColorBrush FrozenLightIdleDot = CreateFrozenBrush(Color.FromArgb(215, 232, 240, 255));
    private static readonly SolidColorBrush FrozenDarkActiveDot = CreateFrozenBrush(Color.FromRgb(90, 126, 255));
    private static readonly SolidColorBrush FrozenDarkIdleDot = CreateFrozenBrush(Color.FromArgb(170, 96, 110, 150));

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void UpdateActiveHighlightInPlace(IntPtr fgHwnd)
    {
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        bool useLight = palette.IsDark || _config.GlassOpacity < 0.52;
        var activeBg = FrozenActiveBg;
        var activeBd = FrozenActiveBd;
        var activeDot = useLight ? FrozenLightActiveDot : FrozenDarkActiveDot;
        var idleDot = useLight ? FrozenLightIdleDot : FrozenDarkIdleDot;

        foreach (var slot in _slotRefs)
        {
            bool isFg = slot.Hwnds.Contains(fgHwnd);
            if (slot.IsForeground == isFg) continue;
            slot.IsForeground = isFg;
            slot.Container.Background = isFg ? activeBg : GlassSurface.HitSurface;
            slot.Container.BorderBrush = isFg ? activeBd : Brushes.Transparent;
            if (slot.IndicatorDot != null)
            {
                slot.IndicatorDot.Width = isFg ? 15 : 5;
                slot.IndicatorDot.Background = isFg ? activeDot : idleDot;
            }
        }
    }

    private string ResolvePinProcessKey(string pinPath)
    {
        if (string.IsNullOrWhiteSpace(pinPath)) return string.Empty;
        if (SharedLnkTargetKeyCache.TryGetValue(pinPath, out var cached)) return cached;

        string key = Path.GetFileNameWithoutExtension(pinPath);
        if (pinPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(pinPath))
        {
            object? shellObj = null;
            object? scObj = null;
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t != null)
                {
                    shellObj = Activator.CreateInstance(t);
                    if (shellObj != null)
                    {
                        dynamic shell = shellObj;
                        dynamic sc = shell.CreateShortcut(pinPath);
                        scObj = sc;
                        string target = (string)(sc.TargetPath ?? string.Empty);
                        if (!string.IsNullOrWhiteSpace(target))
                        {
                            key = Path.GetFileNameWithoutExtension(target);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (scObj != null && Marshal.IsComObject(scObj)) Marshal.FinalReleaseComObject(scObj);
                if (shellObj != null && Marshal.IsComObject(shellObj)) Marshal.FinalReleaseComObject(shellObj);
            }
        }
        if (SharedLnkTargetKeyCache.Count >= 128) SharedLnkTargetKeyCache.Clear();
        SharedLnkTargetKeyCache[pinPath] = key;
        return key;
    }

    private void RebuildAppsPanel(List<RunningWindowInfo> running, Forms.Screen screen)
    {
        _lastIconScale = _config.DockScale;
        double preservedScrollOffset = AppScroll.HorizontalOffset;
        AppsPanel.Children.Clear();
        _slotRefs.Clear();
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        var ink = GetDockInk(palette);
        var consumedHwnds = new HashSet<IntPtr>();
        var (sx, _) = Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32);
        double iconPixels = IconSide * _config.DockScale * sx;

        for (int pinIndex = 0; pinIndex < _config.PinnedApps.Count; pinIndex++)
        {
            var pin = _config.PinnedApps[pinIndex];
            string pinKey = ResolvePinProcessKey(pin.Path);
            string fileStem = Path.GetFileNameWithoutExtension(pin.Path);

            // 将同一应用的所有顶层窗口合并归入该固定图标（例如微信主窗 + 微信音视频通话窗不再分裂出两个微信！）
            var matchedList = running.Where(r =>
                !consumedHwnds.Contains(r.Hwnd)
                && (r.ProcessKey.Equals(pinKey, StringComparison.OrdinalIgnoreCase)
                    || r.ProcessKey.Equals(fileStem, StringComparison.OrdinalIgnoreCase)
                    || r.Title.Contains(pin.Name, StringComparison.OrdinalIgnoreCase))).ToList();

            foreach (var m in matchedList) consumedHwnds.Add(m.Hwnd);
            var matched = matchedList.FirstOrDefault(m => m.IsForeground) ?? matchedList.FirstOrDefault();

            string iconPath = matched != null && !string.IsNullOrEmpty(matched.ExePath) ? matched.ExePath : pin.Path;
            var iconSrc = IconHelper.GetIcon(iconPath, _config.HideShortcutArrows, iconPixels)
                ?? IconHelper.GetIcon(pin.Path, _config.HideShortcutArrows, iconPixels);

            var pinHwnds = matchedList.Select(m => m.Hwnd).ToHashSet();
            AppsPanel.Children.Add(CreateDockIconButton(
                title: matched?.Title ?? pin.Name,
                iconSource: iconSrc,
                isRunning: matched != null,
                isForeground: matchedList.Any(m => m.IsForeground),
                hwnds: pinHwnds,
                palette: palette,
                hoverColor: ink.HoverBg,
                onClick: () =>
                {
                    if (pinHwnds.Count > 0) ToggleGroupWindows(pinHwnds, matched?.Hwnd ?? IntPtr.Zero);
                    else LaunchPath(pin.Path);
                },
                contextMenu: BuildPinContextMenu(pin, pinKey, matched, pinHwnds),
                pinnedIndex: pinIndex));
        }

        // 其余未固定的运行应用按进程/路径合并去重、跳过无图标幽灵窗，并按首次打开顺序固定占位（切窗口不乱跳！）
        var rawGroups = running
            .Where(r => !consumedHwnds.Contains(r.Hwnd))
            .GroupBy(r => string.IsNullOrEmpty(r.ExePath) ? r.ProcessKey : r.ExePath, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var rep = g.FirstOrDefault(x => x.IsForeground) ?? g.First();
                var src = IconHelper.GetIcon(rep.ExePath, _config.HideShortcutArrows, iconPixels);
                return (Key: g.Key, Rep: rep, Hwnds: g.Select(x => x.Hwnd).ToHashSet(), IsFg: g.Any(x => x.IsForeground), Icon: src);
            })
            .Where(x => x.Icon != null)
            .ToList();

        var activeKeys = rawGroups.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _runningOrder.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            _runningOrder.Remove(stale);
        foreach (var item in rawGroups)
        {
            if (!_runningOrder.ContainsKey(item.Key))
                _runningOrder[item.Key] = ++_runningOrderSeq;
        }
        var otherGroups = rawGroups.OrderBy(x => _runningOrder[x.Key]).ToList();

        if (otherGroups.Count > 0 && _config.PinnedApps.Count > 0)
        {
            AppsPanel.Children.Add(new Border
            {
                Width = 1,
                Height = 20,
                Background = new SolidColorBrush(palette.DividerColor),
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        foreach (var item in otherGroups)
        {
            AppsPanel.Children.Add(CreateDockIconButton(
                title: item.Rep.Title,
                iconSource: item.Icon,
                isRunning: true,
                isForeground: item.IsFg,
                hwnds: item.Hwnds,
                palette: palette,
                hoverColor: ink.HoverBg,
                onClick: () => ToggleGroupWindows(item.Hwnds, item.Rep.Hwnd),
                contextMenu: BuildRunningContextMenu(item.Rep, item.Hwnds)));
        }

        if (preservedScrollOffset > 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!_closed && AppScroll.ScrollableWidth > 0)
                {
                    AppScroll.ScrollToHorizontalOffset(Math.Min(preservedScrollOffset, AppScroll.ScrollableWidth));
                }
                UpdateScrollNavButtons();
            });
        }
    }

    private UIElement CreateDockIconButton(
        string title,
        ImageSource? iconSource,
        bool isRunning,
        bool isForeground,
        HashSet<IntPtr> hwnds,
        FenceWindow.GlassPalette palette,
        Color hoverColor,
        Action onClick,
        ContextMenu? contextMenu,
        int pinnedIndex = -1)
    {
        var scale = new ScaleTransform(1, 1);
        var hoverBrush = new SolidColorBrush(hoverColor);
        hoverBrush.Freeze();

        var activeBg = new SolidColorBrush(Color.FromArgb(62, 255, 255, 255));
        activeBg.Freeze();
        var activeBd = new SolidColorBrush(Color.FromArgb(115, 255, 255, 255));
        activeBd.Freeze();

        var container = new Border
        {
            Width = 40,
            Height = 40,
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(9),
            Background = isForeground ? activeBg : GlassSurface.HitSurface,
            BorderBrush = isForeground ? activeBd : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = title,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = scale,
            ContextMenu = contextMenu,
        };

        var grid = new Grid();
        var img = new Image
        {
            Width = IconSide,
            Height = IconSide,
            Source = iconSource,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        grid.Children.Add(img);

        Border? dotRef = null;
        if (isRunning)
        {
            bool useLight = palette.IsDark || _config.GlassOpacity < 0.52;
            Color activeDot = useLight ? Color.FromRgb(152, 206, 255) : Color.FromRgb(90, 126, 255);
            Color idleDot = useLight ? Color.FromArgb(215, 232, 240, 255) : Color.FromArgb(170, 96, 110, 150);
            dotRef = new Border
            {
                Width = isForeground ? 15 : 5,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2),
                Background = new SolidColorBrush(isForeground ? activeDot : idleDot),
            };
            grid.Children.Add(dotRef);
        }

        var slot = new DockSlotRef
        {
            Container = container,
            IndicatorDot = dotRef,
            Hwnds = hwnds,
            IsForeground = isForeground,
            PinnedIndex = pinnedIndex,
        };
        _slotRefs.Add(slot);

        container.Child = grid;

        container.MouseEnter += (_, _) =>
        {
            AnimateScale(scale, 1.16);
            if (!slot.IsForeground) container.Background = hoverBrush;
        };
        container.MouseLeave += (_, _) =>
        {
            AnimateScale(scale, 1.0);
            if (!slot.IsForeground) container.Background = GlassSurface.HitSurface;
        };
        container.MouseLeftButtonDown += (_, _) =>
        {
            // 按下鼠标瞬间立刻开启 850ms 交互保护期，彻底杜绝鼠标按下到抬起之间因开始菜单失焦回弹导致 Dock 自隐藏
            _dockInteractUntilTick = Environment.TickCount64 + 850;
        };
        container.MouseLeftButtonUp += (_, e) =>
        {
            if (Environment.TickCount64 < _suppressNextIconClickUntilTick)
            {
                e.Handled = true;
                return;
            }
            _dockInteractUntilTick = Environment.TickCount64 + 450;
            onClick();
            e.Handled = true;
        };

        return container;
    }

    private static void AnimateScale(ScaleTransform transform, double target)
    {
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(115))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private ContextMenu BuildPinContextMenu(DockPinItem pin, string pinProcessKey, RunningWindowInfo? running, HashSet<IntPtr> hwnds)
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = $"启动 / 切换到 {pin.Name}" };
        open.Click += (_, _) =>
        {
            if (hwnds.Count > 0) ToggleGroupWindows(hwnds, running?.Hwnd ?? IntPtr.Zero);
            else LaunchPath(pin.Path);
        };
        menu.Items.Add(open);

        if (hwnds.Count > 0)
        {
            var min = new MenuItem { Header = "最小化窗口" };
            min.Click += (_, _) =>
            {
                IntPtr prevFg = GetForegroundBeforeDockClick();
                IntPtr target = hwnds.Contains(prevFg) ? prevFg : (running?.Hwnd ?? hwnds.First());
                Win32.ShowWindowAsync(target, Win32.SW_MINIMIZE);
            };
            menu.Items.Add(min);
        }

        if (!string.IsNullOrWhiteSpace(pinProcessKey))
        {
            menu.Items.Add(BuildAppInputRuleSubMenu(pinProcessKey));
        }

        menu.Items.Add(new Separator());
        var unpin = new MenuItem { Header = "从液态 Dock 取消固定" };
        unpin.Click += (_, _) =>
        {
            _config.PinnedApps.Remove(pin);
            _onConfigChanged();
            ForceRefresh();
        };
        menu.Items.Add(unpin);
        return menu;
    }

    private ContextMenu BuildRunningContextMenu(RunningWindowInfo win, HashSet<IntPtr> hwnds)
    {
        var menu = new ContextMenu();
        if (!string.IsNullOrEmpty(win.ExePath) && File.Exists(win.ExePath))
        {
            var pin = new MenuItem { Header = "固定到液态 Dock" };
            pin.Click += (_, _) =>
            {
                if (!_config.PinnedApps.Any(p => p.Path.Equals(win.ExePath, StringComparison.OrdinalIgnoreCase)))
                {
                    _config.PinnedApps.Add(new DockPinItem
                    {
                        Name = Path.GetFileNameWithoutExtension(win.ExePath),
                        Path = win.ExePath,
                    });
                    _onConfigChanged();
                    ForceRefresh();
                }
            };
            menu.Items.Add(pin);
        }

        if (!string.IsNullOrWhiteSpace(win.ProcessKey))
        {
            menu.Items.Add(BuildAppInputRuleSubMenu(win.ProcessKey));
        }

        var min = new MenuItem { Header = "最小化" };
        min.Click += (_, _) =>
        {
            IntPtr prevFg = GetForegroundBeforeDockClick();
            IntPtr target = hwnds.Contains(prevFg) ? prevFg : win.Hwnd;
            Win32.ShowWindowAsync(target, Win32.SW_MINIMIZE);
        };
        menu.Items.Add(min);
        return menu;
    }

    private MenuItem BuildAppInputRuleSubMenu(string processKey)
    {
        string current = _config.AppInputRules.TryGetValue(processKey, out var r) ? r.ToLowerInvariant() : "auto";
        var root = new MenuItem { Header = "⌨ 自动输入法偏好" };

        void AddOpt(string code, string label)
        {
            var item = new MenuItem
            {
                Header = (current == code ? "✓ " : "   ") + label,
            };
            item.Click += (_, _) =>
            {
                if (code == "auto") _config.AppInputRules.Remove(processKey);
                else _config.AppInputRules[processKey] = code;
                _onConfigChanged();
                _smartInput?.ReapplyForCurrentWindow();
            };
            root.Items.Add(item);
        }

        AddOpt("auto", "智能自动（游戏英文 / 聊天中文）");
        AddOpt("zh", "切到此应用自动切【中文拼音】");
        AddOpt("en", "切到此应用自动切【纯英文】");
        AddOpt("preserve", "不自动切换（保持独立记忆）");
        return root;
    }

    private (List<RunningWindowInfo> Windows, IntPtr Foreground) GetSharedRunningWindows()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        long now = Environment.TickCount64;
        if (now - _sharedEnumTick < 420 && _sharedRunning.Count > 0)
        {
            return (_sharedRunning, fg);
        }
        _sharedEnumTick = now;
        _sharedRunning = EnumerateRunningWindows(fg);
        return (_sharedRunning, fg);
    }

    private List<RunningWindowInfo> EnumerateRunningWindows(IntPtr fg)
    {
        var list = new List<RunningWindowInfo>();

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd)) return true;
            if (Win32.GetWindow(hwnd, 4) != IntPtr.Zero) return true;

            long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0) return true;

            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            int len = Win32.GetWindowTextLength(hwnd);
            if (len <= 0) return true;

            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == _selfPid) return true;

            string title = Win32.GetWindowTextFast(hwnd, Math.Min(len + 1, 256)).Trim();
            if (string.IsNullOrEmpty(title)) return true;

            string className = Win32.GetClassNameFast(hwnd);
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow")
                return true;

            if (!SharedPidPathCache.TryGetValue(pid, out string? exePath))
            {
                exePath = Win32.TryGetProcessPath(pid);
                if (SharedPidPathCache.Count > 128) SharedPidPathCache.Clear();
                SharedPidPathCache[pid] = exePath;
            }
            string procKey = string.IsNullOrEmpty(exePath) ? title : Path.GetFileNameWithoutExtension(exePath);

            list.Add(new RunningWindowInfo
            {
                Hwnd = hwnd,
                Title = title,
                ExePath = exePath,
                ProcessKey = procKey,
                IsForeground = hwnd == fg,
            });
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private IntPtr GetForegroundBeforeDockClick()
    {
        IntPtr curFg = Win32.GetForegroundWindow();
        if (curFg != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(curFg, out uint pid);
            if (pid != 0 && pid != _selfPid) return curFg;
        }
        if (_smartInput != null && _smartInput.LastNonSelfForegroundHwnd != IntPtr.Zero)
            return _smartInput.LastNonSelfForegroundHwnd;
        return _lastForegroundHwnd;
    }

    private void ToggleGroupWindows(IReadOnlyCollection<IntPtr> hwnds, IntPtr fallbackHwnd)
    {
        IntPtr prevFg = GetForegroundBeforeDockClick();
        if (prevFg != IntPtr.Zero && hwnds.Contains(prevFg) && !Win32.IsIconic(prevFg))
        {
            Win32.ShowWindowAsync(prevFg, Win32.SW_MINIMIZE);
            return;
        }

        // 优先挑选未最小化且面积最大的主窗口（避开最小化副窗/小壳窗），其次回退到代表窗口
        IntPtr target = PickBestWindowToActivate(hwnds, fallbackHwnd);
        if (target != IntPtr.Zero)
        {
            ActivateTargetReliable(target);
        }
    }

    internal static IntPtr PickBestWindowToActivate(IReadOnlyCollection<IntPtr> hwnds, IntPtr fallbackHwnd)
    {
        IntPtr bestVisible = IntPtr.Zero;
        long bestArea = -1;
        foreach (var h in hwnds)
        {
            if (h == IntPtr.Zero || !Win32.IsWindow(h) || Win32.IsIconic(h)) continue;
            if (Win32.GetWindowRect(h, out var r))
            {
                long area = (long)Math.Max(0, r.Width) * Math.Max(0, r.Height);
                if (area > bestArea)
                {
                    bestArea = area;
                    bestVisible = h;
                }
            }
            else if (bestVisible == IntPtr.Zero)
            {
                bestVisible = h;
            }
        }
        if (bestVisible != IntPtr.Zero) return bestVisible;
        if (fallbackHwnd != IntPtr.Zero && Win32.IsWindow(fallbackHwnd)) return fallbackHwnd;
        return hwnds.FirstOrDefault(h => h != IntPtr.Zero && Win32.IsWindow(h));
    }

    private void ActivateTargetReliable(IntPtr targetHwnd)
    {
        // 常驻 WS_EX_NOACTIVATE 保障开始菜单打开时 100% 悬停高亮；
        // 点击瞬间 1ms 摘除 WS_EX_NOACTIVATE 合法接管焦点（自动收起开始菜单并拿到前台移交权），
        // 立刻通过 SwitchToThisWindow + SetForegroundWindow 拉起网易云/UU 等目标窗口，随即恢复 WS_EX_NOACTIVATE。
        _shellWakeUntilTick = 0;
        _dockInteractUntilTick = Environment.TickCount64 + 450;

        IntPtr myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd != IntPtr.Zero)
        {
            Win32.SetNoActivate(myHwnd, false);
            try
            {
                Win32.SetForegroundWindow(myHwnd);
                Win32.BringWindowToFrontReliable(targetHwnd);
            }
            finally
            {
                Win32.SetNoActivate(myHwnd, true);
            }
        }
        else
        {
            Win32.BringWindowToFrontReliable(targetHwnd);
        }

        int attempts = 0;
        var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
        retry.Tick += (_, _) =>
        {
            attempts++;
            if (_closed || !Win32.IsWindow(targetHwnd) || Win32.GetForegroundWindow() == targetHwnd || attempts > 2)
            {
                retry.Stop();
                return;
            }
            Win32.BringWindowToFrontReliable(targetHwnd);
        };
        retry.Start();
    }

    /// <summary>
    /// 当开始菜单/搜索/壳层弹窗正在展开时，1ms 瞬态摘除 WS_EX_NOACTIVATE 合法接管焦点，
    /// 使开始菜单立刻平滑收起，随即还原 WS_EX_NOACTIVATE 保障下次悬停高亮。
    /// </summary>
    internal bool DismissStartMenuIfOpen()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (!Win32.IsStartMenuOrShellWindow(fg) && !Win32.IsAnyStartMenuVisibleOnScreen())
            return false;

        _shellWakeUntilTick = 0;
        _dockInteractUntilTick = Environment.TickCount64 + 450;

        IntPtr myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd != IntPtr.Zero)
        {
            Win32.SetNoActivate(myHwnd, false);
            try
            {
                Win32.SetForegroundWindow(myHwnd);
            }
            finally
            {
                Win32.SetNoActivate(myHwnd, true);
            }
        }
        return true;
    }

    private void LaunchPath(string path)
    {
        DismissStartMenuIfOpen();
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    private void DockBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 点击 Dock 空白玻璃区域时，若开始菜单正开着则立刻收起（与点击原生任务栏空白处一致）
        if (DismissStartMenuIfOpen())
        {
            e.Handled = true;
        }
    }

    private void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        // 若开始菜单已经展开，直接 1ms 合法接管焦点收起，彻底修复“再点开始键无反应”！
        if (DismissStartMenuIfOpen()) return;

        // 在当前鼠标点击消息完全结算后的下一输入帧发送标准 SendInput(VK_LWIN + EXTENDEDKEY)，
        // 并双次复核 Shell_TrayWnd 空裁切与 Dock 置顶，确保开始菜单弹出后点击 Dock 及屏幕其他位置 100% 灵敏响应。
        _dockInteractUntilTick = Environment.TickCount64 + 850;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_closed) return;
            Win32.ToggleStartMenu();
            SchedulePostStartMenuEnsure();
        });
    }

    private void SchedulePostStartMenuEnsure()
    {
        int step = 0;
        var guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        guard.Tick += (_, _) =>
        {
            step++;
            if (_closed || step > 3)
            {
                guard.Stop();
                return;
            }
            if (_isPrimary) TrayLayout.EnsurePrimaryClippedIfMerged(checkWorkArea: false);
            IntPtr h = new WindowInteropHelper(this).Handle;
            if (h != IntPtr.Zero && Visibility == Visibility.Visible && _lastPhysW > 0 && _lastPhysH > 0)
            {
                Win32.SetWindowPos(h, Win32.HWND_TOPMOST, _lastPhysX, _lastPhysY, _lastPhysW, _lastPhysH, Win32.SWP_NOACTIVATE);
            }
        };
        guard.Start();
    }

    private void QuickSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        bool dismissed = DismissStartMenuIfOpen();
        if (dismissed)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(45);
                if (!_closed) Win32.OpenQuickSettings();
            });
        }
        else
        {
            Win32.OpenQuickSettings();
        }
    }

    private void Clock_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool dismissed = DismissStartMenuIfOpen();
        if (dismissed)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(45);
                if (!_closed) Win32.OpenNotificationCenter();
            });
        }
        else
        {
            Win32.OpenNotificationCenter();
        }
    }

    private void Clock_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        DismissStartMenuIfOpen();
        _onOpenSettings();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        DismissStartMenuIfOpen();
        _onOpenSettings();
    }

    private void ShowDesktopBtn_Click(object sender, RoutedEventArgs e)
    {
        DismissStartMenuIfOpen();
        Win32.ToggleShowDesktop();
        // 延迟 90ms 触发一次桌面层同步，让收纳盒和时钟在显示桌面瞬间立刻清晰浮在壁纸上
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(90);
            _onAfterShowDesktop?.Invoke();
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        StopLockOverflowPopup();
        _refreshTimer.Stop();
        if (_isPrimary) TrayLayout.Restore();
        base.OnClosed(e);
    }
}

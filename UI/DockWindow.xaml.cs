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
    private uint _shellHookMsg;
    private bool _shellHookRegistered;

    // 跨双屏共享的新消息闪烁窗口集合（由主屏零注入 RegisterShellHookWindow 驱动，0% 轮询 CPU 开销）
    private static readonly object FlashLock = new();
    private static readonly HashSet<IntPtr> FlashingHwnds = [];
    private static event Action? AlertStateChanged;

    private static readonly HashSet<string> MessagingGroupKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "wechat", "qq", "wxwork", "dingtalk", "feishu", "discord", "telegram", "slack",
        "wemail", "foxmail", "outlook", "teams", "thunderbird", "tim",
    };

    private DockPreviewPopup? _previewPopup;
    private readonly DispatcherTimer _previewShowTimer;
    private readonly DispatcherTimer _previewHideTimer;
    private DispatcherTimer? _previewCloseRefreshTimer;
    private DispatcherTimer? _activateRetryTimer;
    private IntPtr _activateRetryTarget;
    private int _activateRetryAttempts;
    private DispatcherTimer? _postStartMenuGuardTimer;
    private int _postStartMenuStep;
    private int _pendingPreviewSlotIndex = -1;
    private bool _isClosingPreviewOnRefresh;
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly Dictionary<string, int> _runningOrder = new(StringComparer.OrdinalIgnoreCase);
    private int _runningOrderSeq;
    private readonly List<DockSlotRef> _slotRefs = [];
    private readonly StringBuilder _sigBuilder = new(256);
    private string _lastStructureSig = string.Empty;
    private IntPtr _lastForegroundHwnd = IntPtr.Zero;
    private int _lastPhysX = int.MinValue, _lastPhysY = int.MinValue, _lastPhysW = -1, _lastPhysH = -1;
    private int _barTopOffsetPhys;
    private long _lastDpiRefreshTick;
    private long _lastDockResizeTick;
    private long _shellWakeUntilTick;
    private long _dockInteractUntilTick;
    private bool _hiddenByFullscreen;
    private int _nonFullscreenStreak;
    internal static volatile bool IsPrimaryInFullscreenGame;

    private double CurrentSlotSide => Math.Round(40 * Math.Clamp(_config.DockScale, 0.70, 1.65));
    private double CurrentSlotPitch => CurrentSlotSide + 4;
    private double CurrentMagnifyHeadroom => ComputeMagnifyHeadroom(_config.DockMagnifyEnabled, _config.DockScale, _config.DockMagnifyScale, _config.DockHoverLabelEnabled);

    // 共享运行窗口快照，避免主副双屏各自重复 EnumWindows（CPU 消耗直接减半）
    private static long _sharedEnumTick;
    private static List<RunningWindowInfo> _sharedRunning = [];
    private static readonly Dictionary<uint, string> SharedPidPathCache = new();
    private static readonly Dictionary<uint, string> SharedPidNameCache = new();

    internal enum AppDragMode
    {
        None = 0,
        ScrollPan = 1,
        ReorderSlot = 2,
    }

    private bool _appDragPointerDown;
    private bool _appDragMoved;
    private AppDragMode _appDragMode;
    private Point _appDragStartPoint;
    private double _appDragStartOffset;
    private int _appDragSlotIndex = -1;
    private int _appDragTargetSlotIndex = -1;
    private double _appDragSlotOriginCenterX;
    private long _suppressNextIconClickUntilTick;

    /// <summary>
    /// 纯逻辑判定底部 Dock 应用栏左键拖拽模式（供单元测试回归覆盖）：
    /// 只要开启自由拖排且按在合法图标槽位上（且 >= 2 个图标），无论是否出现横向滚动条均优先进入图标拖排，
    /// 绝不因 ScrollableWidth > 2 劫持锁死排序；仅在拖空白处或关闭拖排时进入横向滑轨滚动。
    /// </summary>
    internal static AppDragMode DecideAppDragMode(bool dragReorderEnabled, int slotIndex, int slotCount, double scrollableWidth)
    {
        if (dragReorderEnabled && slotIndex >= 0 && slotCount > 1)
            return AppDragMode.ReorderSlot;
        if (scrollableWidth > 4)
            return AppDragMode.ScrollPan;
        return AppDragMode.None;
    }

    private sealed class DockSlotRef
    {
        public required Border Container { get; init; }
        public required Image IconImage { get; init; }
        public Border? IndicatorDot { get; init; }
        public Panel? IndicatorHost { get; init; }
        public Border? AlertBadge { get; init; }
        public required List<IntPtr> OrderedHwnds { get; init; }
        public required HashSet<IntPtr> Hwnds { get; init; }
        public required List<(IntPtr Hwnd, string Title)> WindowItems { get; init; }
        public required string DisplayLabel { get; init; }
        public required ScaleTransform ScaleTx { get; init; }
        public required TranslateTransform MoveTx { get; init; }
        public double CurrentScale { get; set; } = 1.0;
        public double CurrentShiftX { get; set; }
        public double CurrentLiftY { get; set; }
        public double CachedCenterX { get; set; }
        public bool IsForeground { get; set; }
        public bool HasTitleUnreadHint { get; set; }
        public int PinnedIndex { get; init; } = -1;
        public string GroupKey { get; init; } = string.Empty;
        public string SlotOrderId { get; init; } = string.Empty;
        public string RunningOrderKey { get; init; } = string.Empty;
        public string RunningExePath { get; init; } = string.Empty;
        public string RunningAppName { get; init; } = string.Empty;
    }

    /// <summary>
    /// 纯逻辑判断是否应在悬停该应用图标时弹出多窗口实景缩略图预览（供单元测试覆盖）。
    /// </summary>
    internal static bool ShouldShowWindowPreview(string? previewMode, int windowCount)
    {
        if (windowCount <= 0) return false;
        string mode = (previewMode ?? "multi").Trim().ToLowerInvariant();
        return mode switch
        {
            "off" => false,
            "all" => windowCount >= 1,
            _ => windowCount >= 2,
        };
    }

    /// <summary>
    /// 纯逻辑识别通讯/邮件类后台窗口标题中的未读新消息标记（如 "(3)"、"[2]"、"新消息"、"条未读"，供单元测试覆盖）。
    /// </summary>
    internal static bool HasUnreadMessageTitleHint(string? groupKey, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(groupKey) || string.IsNullOrWhiteSpace(windowTitle)) return false;
        if (!MessagingGroupKeys.Contains(groupKey.Trim())) return false;

        string t = windowTitle.Trim();
        if (t.Contains("新消息", StringComparison.OrdinalIgnoreCase)
            || t.Contains("条未读", StringComparison.OrdinalIgnoreCase)
            || t.Contains("未读消息", StringComparison.OrdinalIgnoreCase))
            return true;

        // 匹配括号内的正整数未读计数：(3) / [12] / （2） / 【5】
        for (int i = 0; i < t.Length - 2; i++)
        {
            char open = t[i];
            char close = open switch
            {
                '(' => ')',
                '[' => ']',
                '（' => '）',
                '【' => '】',
                _ => '\0',
            };
            if (close == '\0') continue;

            int j = i + 1;
            int val = 0;
            bool hasDigit = false;
            while (j < t.Length && t[j] >= '0' && t[j] <= '9')
            {
                hasDigit = true;
                val = Math.Min(9999, val * 10 + (t[j] - '0'));
                j++;
            }
            if (hasDigit && val > 0 && j < t.Length && (t[j] == close || (t[j] == '+' && j + 1 < t.Length && t[j + 1] == close)))
                return true;
        }
        return false;
    }

    private static readonly Dictionary<string, string> SharedLnkTargetKeyCache = new(StringComparer.OrdinalIgnoreCase);

    private double _lastSampledBgLuminance = -1;
    private bool _lastResolvedLightInk;
    private long _lastBgSampleTick;

    /// <summary>
    /// 根据配色模式、玻璃透明度与背后像素亮度（合成亮度 + 迟滞防闪烁带）精准决定使用亮白字还是深墨字。
    /// </summary>
    internal static bool ResolveUseLightInk(
        bool paletteIsDark,
        double glassOpacity,
        string? dockInkMode,
        double sampledBgLuminance,
        bool previousUseLight)
        => GlassSurface.ResolveUseLightInk(paletteIsDark, glassOpacity, dockInkMode, sampledBgLuminance, previousUseLight);

    /// <summary>
    /// 纯矢量零高斯模糊文字配色方案（支持 0% 全透明无边框下按壁纸/窗口明暗自动切换深墨字或亮白字）：
    /// - 亮背景（深墨字）：高对比深靛紫/炭蓝 + 柔和白晕描边，粉白二次元壁纸上清晰锐利；
    /// - 暗背景（亮白字）：通透亮白 + 0.8px 深色微投影，深色窗口/暗壁纸上同样清晰。
    /// </summary>
    internal (Color Primary, Color Secondary, Color HoverBg, Color ShadowColor, Color DividerColor, bool UseLightInk) GetDockInk(FenceWindow.GlassPalette palette)
    {
        bool useLightInk = ResolveUseLightInk(
            palette.IsDark,
            _config.GlassOpacity,
            _config.DockInkMode,
            _lastSampledBgLuminance,
            _lastResolvedLightInk);
        _lastResolvedLightInk = useLightInk;

        if (useLightInk)
        {
            return (
                Color.FromRgb(255, 255, 255),
                Color.FromRgb(234, 240, 255),
                Color.FromArgb(58, 255, 255, 255),
                Color.FromArgb(FontStyleHelper.ResolveOutlineAlpha(_config.FontClarityMode, isDarkText: false), 8, 12, 22),
                Color.FromArgb(88, 255, 255, 255),
                true);
        }

        // 亮壁纸/浅玻璃下的实心高对比深墨配色（绝不发灰发虚）
        bool isSakura = string.Equals(_config.ThemePreset, "sakura", StringComparison.OrdinalIgnoreCase);
        return (
            isSakura ? Color.FromRgb(20, 12, 40) : Color.FromRgb(12, 18, 34),
            isSakura ? Color.FromRgb(42, 30, 72) : Color.FromRgb(34, 46, 70),
            Color.FromArgb(46, 36, 28, 64),
            Color.FromArgb(FontStyleHelper.ResolveOutlineAlpha(_config.FontClarityMode, isDarkText: true), 255, 255, 255),
            Color.FromArgb(78, 36, 26, 62),
            false);
    }

    private sealed class RunningWindowInfo
    {
        public IntPtr Hwnd { get; init; }
        public uint Pid { get; init; }
        public string Title { get; init; } = string.Empty;
        public string ExePath { get; init; } = string.Empty;
        public string ProcessKey { get; init; } = string.Empty;
        public string GroupKey { get; init; } = string.Empty;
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

        _previewShowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(210) };
        _previewShowTimer.Tick += (_, _) =>
        {
            _previewShowTimer.Stop();
            ShowPreviewForSlotIndex(_pendingPreviewSlotIndex);
        };
        _previewHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _previewHideTimer.Tick += (_, _) =>
        {
            _previewHideTimer.Stop();
            if (_previewPopup != null && _previewPopup.IsMouseOver) return;
            if (_dockPointerInside && _pendingPreviewSlotIndex >= 0) return;
            HidePreviewPopupImmediate();
        };
        AlertStateChanged += OnGlobalAlertStateChanged;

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
        // 按当前主题深浅初始化明暗字色，避免浅色主题首次进入灰阶迟滞带时误显示白字看不清
        _lastResolvedLightInk = FenceWindow.GetThemePalette(_config.ThemePreset).IsDark;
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
            _shellHookMsg = Win32.RegisterWindowMessage("SHELLHOOK");
            _shellHookRegistered = Win32.RegisterShellHookWindow(hwnd);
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
        else if (_shellHookMsg != 0 && (uint)msg == _shellHookMsg && lParam != IntPtr.Zero)
        {
            int code = unchecked((int)wParam.ToInt64());
            if (code == Win32.HSHELL_FLASH)
            {
                // 任何后台应用调用 FlashWindow/FlashWindowEx 来新消息时，0ms 点亮 Dock 应用右上角红点！
                if (Win32.GetForegroundWindow() != lParam)
                {
                    bool added;
                    lock (FlashLock) added = FlashingHwnds.Add(lParam);
                    if (added) AlertStateChanged?.Invoke();
                }
            }
            else if (code == Win32.HSHELL_WINDOWDESTROYED)
            {
                bool removed;
                lock (FlashLock) removed = FlashingHwnds.Remove(lParam);
                if (removed) AlertStateChanged?.Invoke();
            }
        }
        return IntPtr.Zero;
    }

    private void OnGlobalAlertStateChanged()
    {
        if (_closed) return;
        if (Dispatcher.CheckAccess()) UpdateAlertBadgesInPlace();
        else Dispatcher.BeginInvoke(UpdateAlertBadgesInPlace);
    }

    private static void ClearFlashingForHwnds(IntPtr primaryHwnd, IEnumerable<IntPtr>? groupHwnds = null)
    {
        bool changed = false;
        lock (FlashLock)
        {
            if (primaryHwnd != IntPtr.Zero) changed |= FlashingHwnds.Remove(primaryHwnd);
            if (groupHwnds != null)
            {
                foreach (var h in groupHwnds) changed |= FlashingHwnds.Remove(h);
            }
        }
        if (changed) AlertStateChanged?.Invoke();
    }

    private bool HasFlashingHwnd(HashSet<IntPtr> hwnds)
    {
        if (hwnds.Count == 0) return false;
        lock (FlashLock)
        {
            if (FlashingHwnds.Count == 0) return false;
            foreach (var h in hwnds)
            {
                if (FlashingHwnds.Contains(h)) return true;
            }
        }
        return false;
    }

    private void UpdateAlertBadgesInPlace()
    {
        bool enabled = _config.DockMessageBadgeEnabled;
        foreach (var slot in _slotRefs)
        {
            if (slot.AlertBadge == null) continue;
            bool show = enabled && !slot.IsForeground && (slot.HasTitleUnreadHint || HasFlashingHwnd(slot.Hwnds));
            var vis = show ? Visibility.Visible : Visibility.Collapsed;
            if (slot.AlertBadge.Visibility != vis)
                slot.AlertBadge.Visibility = vis;
        }
    }

    private void SchedulePreviewForSlot(DockSlotRef slot)
    {
        _previewHideTimer.Stop();
        int idx = _slotRefs.IndexOf(slot);
        if (idx < 0 || _appDragMoved || !ShouldShowWindowPreview(_config.DockWindowPreviewMode, slot.OrderedHwnds.Count))
        {
            _pendingPreviewSlotIndex = -1;
            _previewShowTimer.Stop();
            if (_previewPopup?.Visibility == Visibility.Visible)
                _previewHideTimer.Start();
            return;
        }

        _pendingPreviewSlotIndex = idx;
        if (_previewPopup != null && _previewPopup.Visibility == Visibility.Visible)
        {
            if (!string.Equals(_previewPopup.CurrentSlotKey, slot.SlotOrderId, StringComparison.OrdinalIgnoreCase))
            {
                ShowPreviewForSlotIndex(idx);
            }
            return;
        }
        _previewShowTimer.Stop();
        _previewShowTimer.Start();
    }

    private void ScheduleHidePreview()
    {
        _previewShowTimer.Stop();
        _pendingPreviewSlotIndex = -1;
        if (_previewPopup != null && _previewPopup.Visibility == Visibility.Visible)
        {
            _previewHideTimer.Stop();
            _previewHideTimer.Start();
        }
    }

    internal void HidePreviewPopupImmediate()
    {
        _previewShowTimer.Stop();
        _previewHideTimer.Stop();
        _pendingPreviewSlotIndex = -1;
        _previewPopup?.HideAndCleanup();
    }

    internal bool IsPreviewPopupVisible => _previewPopup != null && _previewPopup.Visibility == Visibility.Visible;

    private void ShowPreviewForSlotIndex(int slotIndex)
    {
        if (_closed || Visibility != Visibility.Visible || _appDragMoved) return;
        if (slotIndex < 0 || slotIndex >= _slotRefs.Count) return;

        var slot = _slotRefs[slotIndex];
        if (!ShouldShowWindowPreview(_config.DockWindowPreviewMode, slot.OrderedHwnds.Count)) return;
        var screen = ResolveTargetScreen();
        if (screen == null) return;

        IntPtr fg = Win32.GetForegroundWindow();
        var items = new List<DockPreviewPopup.PreviewWindowItem>(slot.OrderedHwnds.Count);
        foreach (var h in slot.OrderedHwnds)
        {
            if (!Win32.IsWindow(h)) continue;
            string liveTitle = Win32.GetWindowTextFast(h);
            if (string.IsNullOrWhiteSpace(liveTitle))
                liveTitle = slot.WindowItems.FirstOrDefault(w => w.Hwnd == h).Title;
            if (string.IsNullOrWhiteSpace(liveTitle))
                liveTitle = slot.DisplayLabel;
            items.Add(new DockPreviewPopup.PreviewWindowItem
            {
                Hwnd = h,
                Title = liveTitle,
                Icon = slot.IconImage.Source,
                IsForeground = h == fg,
            });
        }
        if (items.Count == 0) return;

        _previewPopup ??= new DockPreviewPopup(
            onActivateWindow: targetHwnd =>
            {
                ClearFlashingForHwnds(targetHwnd);
                ActivateTargetReliable(targetHwnd);
            },
            onCloseWindow: targetHwnd =>
            {
                Win32.PostMessage(targetHwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                _isClosingPreviewOnRefresh = true;
                if (_previewCloseRefreshTimer == null)
                {
                    _previewCloseRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                    _previewCloseRefreshTimer.Tick += (_, _) =>
                    {
                        _previewCloseRefreshTimer.Stop();
                        if (_closed) return;
                        _lastStructureSig = string.Empty;
                        ForceRefresh();
                        if (_isClosingPreviewOnRefresh && _previewPopup != null && _previewPopup.Visibility == Visibility.Visible)
                        {
                            var sameSlot = _slotRefs.FindIndex(s => s.SlotOrderId.Equals(_previewPopup.CurrentSlotKey, StringComparison.OrdinalIgnoreCase));
                            if (sameSlot >= 0 && ShouldShowWindowPreview(_config.DockWindowPreviewMode, _slotRefs[sameSlot].OrderedHwnds.Count))
                                ShowPreviewForSlotIndex(sameSlot);
                            else
                                HidePreviewPopupImmediate();
                        }
                        _isClosingPreviewOnRefresh = false;
                    };
                }
                _previewCloseRefreshTimer.Stop();
                _previewCloseRefreshTimer.Start();
            },
            onMouseLeftPopup: ScheduleHidePreview);

        // 计算图标中心点与 Dock 顶部在屏幕上的物理像素坐标
        Point iconCenterScreen;
        try
        {
            iconCenterScreen = slot.Container.PointToScreen(new Point(slot.Container.ActualWidth * 0.5, 0));
        }
        catch
        {
            return;
        }

        int anchorX = (int)Math.Round(iconCenterScreen.X);
        int anchorTopY = _lastPhysY + _barTopOffsetPhys;
        bool darkSurface = _lastResolvedLightInk || FenceWindow.GetThemePalette(_config.ThemePreset).IsDark;

        // 浮窗弹出时立即隐藏单行胶囊标签避免重叠
        HoverLabelPill.Opacity = 0;
        HoverLabelPill.Visibility = Visibility.Collapsed;

        _previewPopup.ShowPreviews(
            slot.SlotOrderId,
            items,
            anchorX,
            anchorTopY,
            screen,
            darkSurface,
            FontStyleHelper.GetFontFamily(_config.FontPreset, preferLatinDigits: false));
    }

    public void ApplyVisualStyle(bool rebuildItems = false)
    {
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        var accent = Color.FromRgb(182, 206, 255);
        GlassSurface.Apply(DockGlassBackdrop, _config, palette, accent);
        GlassSurface.Apply(LeftIslandBg, _config, palette, accent);
        GlassSurface.Apply(CenterIslandBg, _config, palette, accent);
        GlassSurface.Apply(RightIslandBg, _config, palette, accent);
        ApplySplitIslandMode();
        ApplyDockMetricScale(Math.Clamp(_config.DockScale, 0.70, 1.65));
        ApplyInkBrushes(palette, redrawTray: true);
        UpdateMonitorRefreshRate(_currentMonitorHz);

        if (!AnyDockAnimationEnabled) StopMagnifyLoopImmediate();
        if (_config.DockWindowPreviewMode == "off") HidePreviewPopupImmediate();
        UpdateAlertBadgesInPlace();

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

    /// <summary>
    /// 切换「整条一体 Dock」与「三岛独立悬浮（左开始岛 · 中应用岛 · 右状态岛）」视觉结构及左右块独立显隐。
    /// </summary>
    private void ApplySplitIslandMode()
    {
        bool split = _config.DockSplitIslands;
        bool showLeft = _config.DockShowLeftIsland;
        bool showRight = _config.DockShowRightIsland;
        double gap = Math.Clamp(_config.DockIslandGap, 4, 36);

        DockLeftHost.Visibility = showLeft ? Visibility.Visible : Visibility.Collapsed;
        DockRightHost.Visibility = showRight ? Visibility.Visible : Visibility.Collapsed;

        // 三岛模式：隐藏整条大底板与内部竖线，三块各自亮出独立圆角液态胶囊，岛间透出壁纸并 100% 鼠标穿透
        DockGlassBackdrop.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        DockHitBackdrop.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        LeftIslandBg.Visibility = (split && showLeft) ? Visibility.Visible : Visibility.Collapsed;
        CenterIslandBg.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        RightIslandBg.Visibility = (split && showRight) ? Visibility.Visible : Visibility.Collapsed;

        DividerLeft.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        DividerRight.Visibility = split ? Visibility.Collapsed : Visibility.Visible;

        DockLeftGroup.Margin = split ? new Thickness(6, 0, 2, 0) : new Thickness(0);
        DockRightGroup.Margin = split ? new Thickness(8, 0, 8, 0) : new Thickness(0);
        DockLeftHost.Margin = (split && showLeft) ? new Thickness(0, 0, gap, 0) : new Thickness(0);
        DockRightHost.Margin = (split && showRight) ? new Thickness(gap, 0, 0, 0) : new Thickness(0);
    }

    /// <summary>
    /// 原生整数像素尺寸缩放（彻底替代 LayoutTransform.ScaleTransform）：
    /// 无论 Dock 缩放到 70% / 95% / 100% / 165%，所有文字与图标均 1:1 严格对齐像素网格，彻底告别拉伸模糊与锯齿。
    /// </summary>
    private void ApplyDockMetricScale(double scale)
    {
        double s = Math.Clamp(scale, 0.70, 1.65);
        double startSide = Math.Round(36 * s);
        StartBtn.Width = startSide;
        StartBtn.Height = startSide;
        StartBtn.Padding = new Thickness(Math.Max(5, Math.Round(9 * s)));

        double divH = Math.Round(22 * s);
        DividerLeft.Height = divH;
        DividerRight.Height = divH;

        double navH = Math.Round(34 * s);
        ScrollLeftBtn.Height = navH;
        ScrollRightBtn.Height = navH;

        QuickSettingsBtn.Width = Math.Round(32 * s);
        QuickSettingsBtn.Height = navH;
        QuickSettingsBtn.Padding = new Thickness(Math.Max(4, Math.Round(8 * s)));
        ClockHitArea.MinWidth = Math.Round(48 * s);
        SettingsBtn.Width = Math.Round(32 * s);
        SettingsBtn.Height = Math.Round(32 * s);
        SettingsBtn.Padding = new Thickness(Math.Max(4, Math.Round(8 * s)));
        ShowDesktopBtn.Width = Math.Round(16 * s);
        ShowDesktopBtn.Height = Math.Round(32 * s);

        // 时钟字号严格四舍五入为整数 DIP，在 Display 模式下笔画边缘精准落入物理像素格
        double timeFont = Math.Clamp(Math.Round(13 * s), 10, 22);
        double dateFont = Math.Clamp(Math.Round(11 * s), 9, 18);
        var uiFam = FontStyleHelper.GetFontFamily(_config.FontPreset, preferLatinDigits: false);
        var clockFam = FontStyleHelper.GetFontFamily(_config.FontPreset, preferLatinDigits: true);
        var timeWeight = FontStyleHelper.ResolvePrimaryWeight(_config.FontPreset, _config.FontClarityMode);
        var dateWeight = FontStyleHelper.ResolveSecondaryWeight(_config.FontPreset, _config.FontClarityMode);

        FontFamily = uiFam;
        HoverLabelText.FontFamily = uiFam;
        HoverLabelText.FontWeight = timeWeight;

        foreach (var tb in new[] { ClockTimeText, ClockTimeShadow, ClockTimeOutlineL, ClockTimeOutlineR, ClockTimeOutlineT })
        {
            tb.FontFamily = clockFam;
            tb.FontSize = timeFont;
            tb.FontWeight = timeWeight;
        }
        foreach (var tb in new[] { ClockDateText, ClockDateShadow, ClockDateOutlineL, ClockDateOutlineR, ClockDateOutlineT })
        {
            tb.FontFamily = clockFam;
            tb.FontSize = dateFont;
            tb.FontWeight = dateWeight;
        }

        double slotSide = Math.Round(40 * s);
        double iconSide = Math.Round(IconSide * s);
        foreach (var slot in _slotRefs)
        {
            slot.Container.Width = slotSide;
            slot.Container.Height = slotSide;
            slot.IconImage.Width = iconSide;
            slot.IconImage.Height = iconSide;
        }
    }

    private void ApplyInkBrushes(FenceWindow.GlassPalette palette, bool redrawTray)
    {
        var ink = GetDockInk(palette);
        var primaryBrush = new SolidColorBrush(ink.Primary);
        var secondaryBrush = new SolidColorBrush(ink.Secondary);
        var shadowBrush = new SolidColorBrush(ink.ShadowColor);
        var dividerBrush = new SolidColorBrush(ink.DividerColor);
        primaryBrush.Freeze();
        secondaryBrush.Freeze();
        shadowBrush.Freeze();
        dividerBrush.Freeze();

        ClockTimeText.Foreground = primaryBrush;
        ClockDateText.Foreground = secondaryBrush;
        foreach (var tb in new[] { ClockTimeShadow, ClockTimeOutlineL, ClockTimeOutlineR, ClockTimeOutlineT,
            ClockDateShadow, ClockDateOutlineL, ClockDateOutlineR, ClockDateOutlineT })
        {
            tb.Foreground = shadowBrush;
        }

        string clarity = FontStyleHelper.NormalizeClarityMode(_config.FontClarityMode);
        var fourWayVis = clarity == "outline" ? Visibility.Visible : Visibility.Collapsed;
        var bottomShadowVis = clarity == "outline"
            || (clarity == "crisp" && _config.GlassOpacity < 0.45)
            || (clarity == "clean" && _config.GlassOpacity < 0.18)
            ? Visibility.Visible
            : Visibility.Collapsed;

        ClockTimeOutlineL.Visibility = fourWayVis;
        ClockTimeOutlineR.Visibility = fourWayVis;
        ClockTimeOutlineT.Visibility = fourWayVis;
        ClockDateOutlineL.Visibility = fourWayVis;
        ClockDateOutlineR.Visibility = fourWayVis;
        ClockDateOutlineT.Visibility = fourWayVis;
        ClockTimeShadow.Visibility = bottomShadowVis;
        ClockDateShadow.Visibility = bottomShadowVis;

        QuickSettingsBtn.Foreground = primaryBrush;
        SettingsBtn.Foreground = primaryBrush;
        ShowDesktopBtn.Foreground = primaryBrush;
        ScrollLeftBtn.Foreground = primaryBrush;
        ScrollRightBtn.Foreground = primaryBrush;
        DividerLeft.Background = dividerBrush;
        DividerRight.Background = dividerBrush;
        ApplyHoverPillTheme(ink.UseLightInk);

        if (redrawTray) DrawTray();
    }

    /// <summary>
    /// 在 0%~48% 通透玻璃 + auto 模式下，每 1.5s 采样 Dock 玻璃底板正上方 6px 处背景亮度，
    /// 浅色壁纸/白网页自动切深墨字，黑窗口/暗壁纸自动切亮白字（单次 < 0.15ms，零闪烁）。
    /// </summary>
    private void SampleAdaptiveInkIfNeeded(Forms.Screen screen, bool forceSample = false)
    {
        if (Visibility != Visibility.Visible || _lastPhysW <= 0 || _lastPhysH <= 0) return;
        if (!string.Equals(_config.DockInkMode, "auto", StringComparison.OrdinalIgnoreCase)) return;
        if (_config.GlassOpacity >= 0.48) return;

        long now = Environment.TickCount64;
        if (!forceSample && now - _lastBgSampleTick < 2500) return;
        _lastBgSampleTick = now;

        int sampleW = Math.Clamp(_lastPhysW / 3, 60, 220);
        int rightX = Math.Clamp(_lastPhysX + _lastPhysW - sampleW - 8, screen.Bounds.Left + 2, screen.Bounds.Right - sampleW - 2);
        int leftX = Math.Clamp(_lastPhysX + 8, screen.Bounds.Left + 2, screen.Bounds.Right - sampleW - 2);
        int barTopPhys = _lastPhysY + _barTopOffsetPhys;
        int sampleY = Math.Max(screen.Bounds.Top + 2, barTopPhys - 6);
        // 双区采样（时钟侧 70% + 左侧 30%），既贴合时钟/托盘实际底色又避免单个深色元素误触发白字
        double lumR = Win32.SampleScreenLuminance(rightX, sampleY, sampleW);
        double lumL = Win32.SampleScreenLuminance(leftX, sampleY, sampleW);
        double lum = (lumR >= 0 && lumL >= 0) ? (lumR * 0.7 + lumL * 0.3) : (lumR >= 0 ? lumR : lumL);
        if (lum < 0) return;

        bool prev = _lastResolvedLightInk;
        _lastSampledBgLuminance = lum;
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        bool next = ResolveUseLightInk(palette.IsDark, _config.GlassOpacity, _config.DockInkMode, lum, prev);
        if (next != prev)
        {
            ApplyInkBrushes(palette, redrawTray: true);
            UpdateActiveHighlightInPlace(_lastForegroundHwnd);
        }
    }

    public void ResizeAndReposition(bool force = false)
    {
        var screen = ResolveTargetScreen();
        if (screen == null) return;

        var (sx, sy) = Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32);
        UpdateMonitorRefreshRate(Win32.GetMonitorRefreshRate(screen.DeviceName));
        double screenW = screen.Bounds.Width / sx;
        bool barHidden = _isPrimary ? TrayLayout.Merged : TrayLayout.IsSecondaryMerged;
        int bottomPhys = barHidden ? screen.Bounds.Bottom : screen.WorkingArea.Bottom;

        double scale = Math.Clamp(_config.DockScale, 0.70, 1.65);
        double headroom = CurrentMagnifyHeadroom;
        bool split = _config.DockSplitIslands;
        bool showLeft = _config.DockShowLeftIsland;
        bool showRight = _config.DockShowRightIsland;

        // 全高直通布局：AppScroll 直接拥有 barH + headroom 完整高度，不再依赖负 Margin，彻底杜绝 ScrollContentPresenter 裁剪跃起图标；
        // 给 AppsPanel 两侧留出充裕呼吸余量（三岛模式额外留 6px 胶囊内边距）
        double sidePad = (_config.DockMagnifyEnabled
            ? Math.Round(CurrentSlotSide * (Math.Clamp(_config.DockMagnifyScale, 1.15, 1.65) - 1.0) * 0.65) + 4
            : 0) + (split ? 6 : 0);
        DockLeftHost.Height = double.NaN;
        DockLeftGroup.Height = double.NaN;
        DockRightHost.Height = double.NaN;
        DockRightGroup.Height = double.NaN;
        AppsPanel.Margin = new Thickness(sidePad, 0, sidePad, 0);

        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        AppScroll.MaxWidth = double.PositiveInfinity;
        if (showLeft) DockLeftHost.Measure(free);
        AppsPanel.Measure(free);
        if (showRight) DockRightHost.Measure(free);

        // 所有内部元素已按真实整数像素缩放，因此传入 ComputeDockWidthLayout 时 scale 传 1.0
        double leftW = showLeft ? DockLeftHost.DesiredSize.Width : 0;
        double appsW = AppsPanel.DesiredSize.Width;
        double rightW = showRight ? DockRightHost.DesiredSize.Width : 0;
        double sideControlsW = leftW + rightW;
        // 相比 DockItemsHost 左右 18px 边距留足 10px 缓冲余量，彻底避免自动宽度下因时钟/DPI 舍入触发假滚动条
        const double chromePadX = 28;

        var (targetW, appScrollMaxW) = ComputeDockWidthLayout(
            screenW,
            scale: 1.0,
            _config.DockCustomWidth,
            sideControlsW,
            appsW,
            chromePadX);

        // 若缩窄导致应用图标溢出，为左右微型 ‹ › 翻页箭头预留出宽裕空间，绝不挤爆外框
        bool willOverflow = appsW > appScrollMaxW + 2;
        double effectiveAppMaxW = willOverflow ? Math.Max(CurrentSlotPitch, appScrollMaxW - 36) : appScrollMaxW;
        AppScroll.MaxWidth = effectiveAppMaxW;

        double leftH = showLeft ? DockLeftGroup.DesiredSize.Height : 0;
        double rightH = showRight ? DockRightGroup.DesiredSize.Height : 0;
        double contentH = Math.Max(leftH, Math.Max(CurrentSlotSide, rightH));
        double barH = Math.Max(Math.Ceiling(50 * scale), Math.Ceiling(contentH + 10));
        double targetH = barH + headroom;

        // 应用中间应用图标栏的水平对齐方式（居中 / 靠左 / 靠右）与自由水平偏移（安全钳制绝不越出可用空闲区）
        string align = (_config.DockAppsAlignment ?? "center").Trim().ToLowerInvariant();
        AppStripHost.HorizontalAlignment = align switch
        {
            "left" => HorizontalAlignment.Left,
            "right" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
        double freeSpace = Math.Max(0, appScrollMaxW - appsW);
        double clampedOffset = align switch
        {
            "left" => Math.Clamp(_config.DockAppsOffsetX, 0, freeSpace),
            "right" => Math.Clamp(_config.DockAppsOffsetX, -freeSpace, 0),
            _ => Math.Clamp(_config.DockAppsOffsetX, -freeSpace * 0.5, freeSpace * 0.5),
        };
        AppStripHost.Margin = Math.Abs(clampedOffset) >= 0.5
            ? new Thickness(clampedOffset > 0 ? clampedOffset : 0, 0, clampedOffset < 0 ? -clampedOffset : 0, 0)
            : new Thickness(0);

        // 让左右两段与中岛底板严格贴底并同高，上方享受全量 headroom 净空！
        DockBorder.Height = barH;
        DockLeftHost.Height = barH;
        DockLeftGroup.Height = barH;
        CenterIslandBg.Height = barH;
        DockRightHost.Height = barH;
        DockRightGroup.Height = barH;
        double appBottomPad = Math.Max(0, Math.Floor((barH - CurrentSlotSide) * 0.5));
        AppsPanel.Margin = new Thickness(sidePad, 0, sidePad, appBottomPad);
        double navBottomPad = Math.Max(0, Math.Floor((barH - ScrollLeftBtn.Height) * 0.5));
        ScrollLeftBtn.Margin = new Thickness(0, 0, 2, navBottomPad);
        ScrollRightBtn.Margin = new Thickness(2, 0, 0, navBottomPad);
        DockItemsHost.Measure(new Size(Math.Max(120, targetW - chromePadX), targetH));

        double maxLiftOffset = _config.DockMagnifyEnabled
            ? Math.Round(CurrentSlotSide * (Math.Clamp(_config.DockMagnifyScale, 1.15, 1.65) - 1.0) + CurrentSlotSide * 0.24)
            : 0;
        HoverLabelPill.Margin = new Thickness(0, 0, 0, appBottomPad + CurrentSlotSide + maxLiftOffset + 8);

        // 贴底且拉满整屏时自动收小圆角；三岛悬浮模式保持精致胶囊圆角
        bool fullWidthDocked = !split && targetW >= screenW - 10 && _config.DockBottomMargin <= 1;
        var radius = fullWidthDocked ? new CornerRadius(6, 6, 0, 0) : new CornerRadius(10);
        DockGlassBackdrop.CornerRadius = radius;
        DockHitBackdrop.CornerRadius = radius;
        LeftIslandBg.CornerRadius = new CornerRadius(10);
        CenterIslandBg.CornerRadius = new CornerRadius(10);
        RightIslandBg.CornerRadius = new CornerRadius(10);

        int physW = (int)Math.Round(targetW * sx);
        int physH = (int)Math.Round(targetH * sy);
        int physX = screen.Bounds.Left + (screen.Bounds.Width - physW) / 2;
        int physY = bottomPhys - physH - (int)Math.Round(_config.DockBottomMargin * sy);
        _barTopOffsetPhys = (int)Math.Round(headroom * sy);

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
        MarkMagnifyLayoutDirty();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            UpdateScrollNavButtons();
            MarkMagnifyLayoutDirty();
        });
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
        bool overflow = AppScroll.ScrollableWidth > 4;
        if (!overflow)
        {
            ScrollLeftBtn.Visibility = Visibility.Collapsed;
            ScrollRightBtn.Visibility = Visibility.Collapsed;
            return;
        }
        ScrollLeftBtn.Visibility = AppScroll.HorizontalOffset > 2 ? Visibility.Visible : Visibility.Collapsed;
        ScrollRightBtn.Visibility = AppScroll.HorizontalOffset < AppScroll.ScrollableWidth - 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AppScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dockInteractUntilTick = Environment.TickCount64 + 850;
        _appDragPointerDown = true;
        _appDragMoved = false;
        _appDragMode = AppDragMode.None;
        _appDragStartPoint = e.GetPosition(AppScroll);
        _appDragStartOffset = AppScroll.HorizontalOffset;
        _appDragSlotIndex = ResolveSlotIndexFromVisual(e.OriginalSource as DependencyObject);
        // 若点在相邻图标 4px 缝隙上，按 X 坐标温柔吸附到最近槽位，提高拖拽命中率
        if (_appDragSlotIndex < 0 && _slotRefs.Count > 0)
        {
            Point inPanel = e.GetPosition(AppsPanel);
            int near = ResolveNearestSlotIndex(inPanel.X);
            if (near >= 0)
            {
                var c = _slotRefs[near].Container;
                double cx = VisualTreeHelper.GetOffset(c).X + c.ActualWidth * 0.5;
                if (Math.Abs(inPanel.X - cx) <= CurrentSlotPitch * 0.58)
                    _appDragSlotIndex = near;
            }
        }
        _appDragTargetSlotIndex = _appDragSlotIndex;
        if (_appDragSlotIndex >= 0 && _appDragSlotIndex < _slotRefs.Count)
        {
            var c = _slotRefs[_appDragSlotIndex].Container;
            _appDragSlotOriginCenterX = VisualTreeHelper.GetOffset(c).X + c.ActualWidth * 0.5;
        }
    }

    private void AppScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_appDragPointerDown) return;
        // 远程桌面（如 GameViewer）偶发丢 MouseUp 自愈：若已把图标拖到新槽位则自动提交落位，否则安全取消，绝不死锁鼠标
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            bool shouldCommit = _appDragMoved
                && _appDragMode == AppDragMode.ReorderSlot
                && _appDragSlotIndex >= 0
                && _appDragTargetSlotIndex >= 0
                && _appDragTargetSlotIndex != _appDragSlotIndex;
            EndAppDrag(commitReorder: shouldCommit);
            return;
        }

        Point cur = e.GetPosition(AppScroll);
        double dx = cur.X - _appDragStartPoint.X;
        if (!_appDragMoved)
        {
            if (Math.Abs(dx) < 5) return;

            var decided = DecideAppDragMode(_config.DockDragReorderEnabled, _appDragSlotIndex, _slotRefs.Count, AppScroll.ScrollableWidth);
            if (decided == AppDragMode.None) return;

            _appDragMode = decided;
            HidePreviewPopupImmediate();
            if (_appDragMode == AppDragMode.ReorderSlot)
            {
                StopMagnifyLoopImmediate();
                if (_appDragSlotIndex >= 0 && _appDragSlotIndex < _slotRefs.Count)
                {
                    var c = _slotRefs[_appDragSlotIndex].Container;
                    _appDragSlotOriginCenterX = VisualTreeHelper.GetOffset(c).X + c.ActualWidth * 0.5;
                }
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

        if (_appDragMode == AppDragMode.ReorderSlot)
        {
            // 若 Dock 处于可滚溢出态，拖至左右边缘 30px 自动平顺跟滚，支持跨滚动区长距离自由拖排
            if (AppScroll.ScrollableWidth > 4)
            {
                if (cur.X < 30 && AppScroll.HorizontalOffset > 0)
                {
                    AppScroll.ScrollToHorizontalOffset(Math.Max(0, AppScroll.HorizontalOffset - 12));
                    UpdateScrollNavButtons();
                }
                else if (cur.X > AppScroll.ViewportWidth - 30 && AppScroll.HorizontalOffset < AppScroll.ScrollableWidth)
                {
                    AppScroll.ScrollToHorizontalOffset(Math.Min(AppScroll.ScrollableWidth, AppScroll.HorizontalOffset + 12));
                    UpdateScrollNavButtons();
                }
            }

            Point inPanel = e.GetPosition(AppsPanel);
            int targetIdx = ResolveNearestSlotIndex(inPanel.X);
            _appDragTargetSlotIndex = targetIdx;
            UpdateSlotDragPreviewVisuals(_appDragSlotIndex, _appDragTargetSlotIndex, inPanel.X);
            e.Handled = true;
        }
    }

    private void AppScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_appDragPointerDown) return;
        bool wasMoved = _appDragMoved;
        EndAppDrag(commitReorder: wasMoved && _appDragMode == AppDragMode.ReorderSlot);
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
            // 兼容远程桌面 / Win10 先触发 WM_CAPTURECHANGED 再发 MouseUp 的时序：若松手且已拖到新位则照常落位提交
            bool shouldCommit = _appDragMoved
                && _appDragMode == AppDragMode.ReorderSlot
                && Mouse.LeftButton != MouseButtonState.Pressed
                && _appDragSlotIndex >= 0
                && _appDragTargetSlotIndex >= 0
                && _appDragTargetSlotIndex != _appDragSlotIndex;
            EndAppDrag(commitReorder: shouldCommit);
        }
    }

    private void EndAppDrag(bool commitReorder)
    {
        int fromIdx = _appDragSlotIndex;
        int toIdx = _appDragTargetSlotIndex;
        bool wasReorder = _appDragMode == AppDragMode.ReorderSlot;

        _appDragPointerDown = false;
        _appDragMoved = false;
        _appDragMode = AppDragMode.None;
        _appDragSlotIndex = -1;
        _appDragTargetSlotIndex = -1;
        AppScroll.ClearValue(CursorProperty);
        if (AppScroll.IsMouseCaptured) AppScroll.ReleaseMouseCapture();
        if (wasReorder) UpdateSlotDragPreviewVisuals(-1, -1);

        if (!commitReorder || fromIdx < 0 || toIdx < 0 || fromIdx == toIdx
            || fromIdx >= _slotRefs.Count || toIdx >= _slotRefs.Count)
            return;

        var srcSlot = _slotRefs[fromIdx];
        var dstSlot = _slotRefs[toIdx];

        // 0) 统一自由轨道模式：打破固定与运行区围墙！任何图标（固定/未固定）均可任意跨区穿插摆放（如把三个浏览器放一块），并自动持久记住顺序！
        if (_config.DockUnifiedTrackEnabled)
        {
            var visibleOrderIds = _slotRefs.Select(s => s.SlotOrderId).ToList();
            if (MoveUnifiedSlotOrder(_config.DockUnifiedOrder, visibleOrderIds, fromIdx, toIdx))
            {
                // 同步保持 PinnedApps 内部的相对顺序一致
                SyncPinnedRelativeOrderFromUnified(_config.PinnedApps, _config.DockUnifiedOrder);
                _lastStructureSig = string.Empty;
                _onConfigChanged();
                ForceRefresh();
            }
            return;
        }

        // 1) 经典分栏模式：固定区内部自由拖拽排序
        if (srcSlot.PinnedIndex >= 0 && dstSlot.PinnedIndex >= 0)
        {
            if (MovePinnedAppOrder(_config.PinnedApps, srcSlot.PinnedIndex, dstSlot.PinnedIndex))
            {
                _lastStructureSig = string.Empty;
                _onConfigChanged();
                ForceRefresh();
            }
            return;
        }

        // 2) 经典分栏模式：运行区（未固定打开窗口）内部自由拖拽排序
        if (srcSlot.PinnedIndex < 0 && dstSlot.PinnedIndex < 0)
        {
            var runningSlots = _slotRefs.Where(s => s.PinnedIndex < 0 && !string.IsNullOrEmpty(s.RunningOrderKey)).ToList();
            int runFrom = runningSlots.IndexOf(srcSlot);
            int runTo = runningSlots.IndexOf(dstSlot);
            var keys = runningSlots.Select(s => s.RunningOrderKey).ToList();
            if (MoveRunningOrderKey(_runningOrder, keys, runFrom, runTo))
            {
                _lastStructureSig = string.Empty;
                ForceRefresh();
            }
            return;
        }

        // 3) 经典分栏模式：把运行区窗口拖进固定区 -> 自动固定到目标槽位
        if (srcSlot.PinnedIndex < 0 && dstSlot.PinnedIndex >= 0
            && !string.IsNullOrEmpty(srcSlot.RunningExePath) && File.Exists(srcSlot.RunningExePath))
        {
            int insertAt = Math.Clamp(dstSlot.PinnedIndex, 0, _config.PinnedApps.Count);
            if (!_config.PinnedApps.Any(p => p.Path.Equals(srcSlot.RunningExePath, StringComparison.OrdinalIgnoreCase)))
            {
                _config.PinnedApps.Insert(insertAt, new DockPinItem
                {
                    Name = string.IsNullOrWhiteSpace(srcSlot.RunningAppName)
                        ? Path.GetFileNameWithoutExtension(srcSlot.RunningExePath)
                        : srcSlot.RunningAppName,
                    Path = srcSlot.RunningExePath,
                });
                _lastStructureSig = string.Empty;
                _onConfigChanged();
                ForceRefresh();
            }
        }
    }

    /// <summary>
    /// 统一自由轨道排序算法（纯函数可单元测试）：
    /// 将当前屏幕上可见的全部槽位（含固定应用与未固定运行窗口）按拖拽结果重排，并无损合并回持久化列表
    /// （当前未打开但曾排过序的后台软件位置会被温柔保留，下次打开自动回到老地方！）。
    /// </summary>
    internal static bool MoveUnifiedSlotOrder(List<string> savedOrder, List<string> visibleOrderIds, int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || toIndex < 0 || fromIndex >= visibleOrderIds.Count || toIndex >= visibleOrderIds.Count || fromIndex == toIndex)
            return false;

        var reordered = new List<string>(visibleOrderIds);
        string moved = reordered[fromIndex];
        reordered.RemoveAt(fromIndex);
        reordered.Insert(toIndex, moved);

        // 先把所有当前可见的 ID 按新顺序放好，再保留 savedOrder 中当前未显示的历史记忆项（避免丢记忆）
        var visibleSet = new HashSet<string>(reordered, StringComparer.OrdinalIgnoreCase);
        var merged = new List<string>(reordered.Count + savedOrder.Count);
        int visCursor = 0;

        foreach (var old in savedOrder)
        {
            if (visibleSet.Contains(old))
            {
                if (visCursor < reordered.Count) merged.Add(reordered[visCursor++]);
            }
            else if (!string.IsNullOrWhiteSpace(old))
            {
                merged.Add(old);
            }
        }
        while (visCursor < reordered.Count) merged.Add(reordered[visCursor++]);

        // 去重保序
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        savedOrder.Clear();
        foreach (var id in merged)
        {
            if (seen.Add(id)) savedOrder.Add(id);
        }
        return true;
    }

    private void SyncPinnedRelativeOrderFromUnified(List<DockPinItem> pinnedApps, List<string> unifiedOrder)
    {
        if (pinnedApps.Count <= 1 || unifiedOrder.Count == 0) return;
        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < unifiedOrder.Count; i++) rank[unifiedOrder[i]] = i;

        var sorted = pinnedApps
            .Select((p, idx) => (Pin: p, OldIdx: idx, Rank: rank.TryGetValue(BuildPinSlotOrderId(p), out int r) ? r : int.MaxValue))
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.OldIdx)
            .Select(x => x.Pin)
            .ToList();
        pinnedApps.Clear();
        pinnedApps.AddRange(sorted);
    }

    internal string BuildPinSlotOrderId(DockPinItem pin)
    {
        string key = ResolvePinProcessKey(pin.Path);
        if (!string.IsNullOrWhiteSpace(key)) return "app:" + key.ToLowerInvariant();
        return "pin:" + (pin.Path ?? pin.Name).Trim().ToLowerInvariant();
    }

    private int ResolveSlotIndexFromVisual(DependencyObject? source)
    {
        while (source != null && source != AppsPanel)
        {
            if (source is Border b)
            {
                for (int i = 0; i < _slotRefs.Count; i++)
                {
                    if (ReferenceEquals(_slotRefs[i].Container, b)) return i;
                }
            }
            source = VisualTreeHelper.GetParent(source);
        }
        return -1;
    }

    private int ResolveNearestSlotIndex(double localXInAppsPanel)
    {
        if (_slotRefs.Count == 0) return -1;
        int best = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < _slotRefs.Count; i++)
        {
            var c = _slotRefs[i].Container;
            double cx = VisualTreeHelper.GetOffset(c).X + c.ActualWidth * 0.5;
            double d = Math.Abs(localXInAppsPanel - cx);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    private void UpdateSlotDragPreviewVisuals(int draggingIdx, int targetIdx, double pointerXInPanel = double.NaN)
    {
        var dropBrush = CreateFrozenBrush(Color.FromArgb(240, 118, 192, 255));
        bool useLight = _lastResolvedLightInk;
        var activeBd = useLight ? FrozenActiveBd : FrozenDarkActiveBd;
        double pitch = CurrentSlotPitch;

        for (int i = 0; i < _slotRefs.Count; i++)
        {
            var slot = _slotRefs[i];
            if (draggingIdx < 0)
            {
                slot.Container.Opacity = 1.0;
                slot.MoveTx.X = 0;
                slot.MoveTx.Y = 0;
                Panel.SetZIndex(slot.Container, 0);
                slot.Container.BorderBrush = slot.IsForeground ? activeBd : Brushes.Transparent;
                slot.Container.BorderThickness = new Thickness(1);
                continue;
            }

            if (i == draggingIdx)
            {
                // 被拖图标轻抬跟手平滑移动，最顶层清晰可见
                slot.Container.Opacity = 0.90;
                double shift = double.IsNaN(pointerXInPanel) ? 0 : (pointerXInPanel - _appDragSlotOriginCenterX);
                double maxSpan = Math.Max(pitch, _slotRefs.Count * pitch);
                slot.MoveTx.X = Math.Clamp(shift, -maxSpan, maxSpan);
                slot.MoveTx.Y = -5;
                Panel.SetZIndex(slot.Container, 50);
                slot.Container.BorderBrush = dropBrush;
                slot.Container.BorderThickness = new Thickness(1.5);
                continue;
            }

            // 邻近图标实时平滑让开目标槽位，直观呈现落位预览
            double neighborShift = 0;
            if (targetIdx > draggingIdx && i > draggingIdx && i <= targetIdx)
                neighborShift = -pitch;
            else if (targetIdx < draggingIdx && i >= targetIdx && i < draggingIdx)
                neighborShift = pitch;

            slot.Container.Opacity = 1.0;
            slot.MoveTx.X = neighborShift;
            slot.MoveTx.Y = 0;
            Panel.SetZIndex(slot.Container, 0);

            if (i == targetIdx && targetIdx != draggingIdx)
            {
                slot.Container.BorderBrush = dropBrush;
                slot.Container.BorderThickness = targetIdx > draggingIdx
                    ? new Thickness(1, 1, 2.5, 1)
                    : new Thickness(2.5, 1, 1, 1);
            }
            else
            {
                slot.Container.BorderBrush = slot.IsForeground ? activeBd : Brushes.Transparent;
                slot.Container.BorderThickness = new Thickness(1);
            }
        }
    }

    internal static bool MoveRunningOrderKey(Dictionary<string, int> orderMap, List<string> orderedKeys, int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || toIndex < 0 || fromIndex >= orderedKeys.Count || toIndex >= orderedKeys.Count || fromIndex == toIndex)
            return false;
        string item = orderedKeys[fromIndex];
        orderedKeys.RemoveAt(fromIndex);
        orderedKeys.Insert(toIndex, item);
        for (int i = 0; i < orderedKeys.Count; i++)
        {
            orderMap[orderedKeys[i]] = i + 1;
        }
        return true;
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

        // 向上拖放大，向下拖缩小，实时原生整数缩放并居中贴底（0 拉伸模糊）
        double deltaScale = -e.VerticalChange / 64.0;
        double next = Math.Round(Math.Clamp(_config.DockScale + deltaScale, 0.70, 1.65), 2);
        if (Math.Abs(next - _config.DockScale) < 0.01) return;
        _config.DockScale = next;
        ApplyDockMetricScale(next);
        DrawTray();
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
        double minW = Math.Min(maxW, Math.Max(240, Math.Ceiling(sideW + 84 * scale + 20)));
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
        if (IsMouseOver || IsActive || (_previewPopup != null && _previewPopup.Visibility == Visibility.Visible && _previewPopup.IsMouseOver)) return true;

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
            ClearFlashingForHwnds(hwnd);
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
            ClockTimeOutlineL.Text = timeStr;
            ClockTimeOutlineR.Text = timeStr;
            ClockTimeOutlineT.Text = timeStr;
        }
        if (ClockDateText.Text != dateStr)
        {
            ClockDateText.Text = dateStr;
            ClockDateShadow.Text = dateStr;
            ClockDateOutlineL.Text = dateStr;
            ClockDateOutlineR.Text = dateStr;
            ClockDateOutlineT.Text = dateStr;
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
                if (Visibility == Visibility.Visible)
                {
                    HidePreviewPopupImmediate();
                    Hide();
                }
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

        // 日常稳态 1000ms 保底轮询（前台切换/Win键/ShellHook新消息均走 0ms 事件驱动），游戏期副屏 1500ms 极限省电
        var desiredInterval = (!_isPrimary && IsPrimaryInFullscreenGame)
            ? TimeSpan.FromMilliseconds(1500)
            : TimeSpan.FromMilliseconds(1000);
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
                if (Visibility == Visibility.Visible)
                {
                    HidePreviewPopupImmediate();
                    Hide();
                }
                return;
            }
        }

        // 正在左键拖拽排序/滚动期间暂停重建应用槽位，彻底杜绝 750ms 定时器中途清空正在拖动的图标！
        if (_appDragPointerDown || _appDragMoved)
        {
            return;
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
                    SampleAdaptiveInkIfNeeded(screen, forceSample: true);
                }
            });
        }
        else if (structureChanged)
        {
            UpdateLayout();
            ResizeAndReposition(force: true);
            SampleAdaptiveInkIfNeeded(screen, forceSample: true);
            if (_isPrimary) ScheduleQuickTrayRefresh();
        }
        else
        {
            // O(1) 轻巡检通讯/邮件类后台窗口标题未读提示变化，0 槽位重建即时点亮右上角红点
            if (_config.DockMessageBadgeEnabled)
            {
                bool badgeDirty = false;
                foreach (var slot in _slotRefs)
                {
                    if (slot.IsForeground || slot.OrderedHwnds.Count == 0 || !MessagingGroupKeys.Contains(slot.GroupKey))
                        continue;
                    bool nextHint = false;
                    foreach (var h in slot.OrderedHwnds)
                    {
                        if (HasUnreadMessageTitleHint(slot.GroupKey, Win32.GetWindowTextFast(h)))
                        {
                            nextHint = true;
                            break;
                        }
                    }
                    if (slot.HasTitleUnreadHint != nextHint)
                    {
                        slot.HasTitleUnreadHint = nextHint;
                        badgeDirty = true;
                    }
                }
                if (badgeDirty) UpdateAlertBadgesInPlace();
            }
            SampleAdaptiveInkIfNeeded(screen, forceSample: false);
        }

        if (_isPrimary) PollTray();
    }

    private string BuildStructureSignature(List<RunningWindowInfo> running)
    {
        var sb = _sigBuilder;
        sb.Clear();
        sb.Append(_config.ThemePreset).Append('|')
            .Append(_config.HideShortcutArrows ? '1' : '0').Append('|')
            .Append(_config.GroupSameAppWindows ? 'G' : 'S').Append('|')
            .Append(_config.DockUnifiedTrackEnabled ? 'U' : 'D').Append('|')
            .Append(_config.DockSplitIslands ? 'I' : 'F').Append('|')
            .Append(_config.DockShowLeftIsland ? '1' : '0').Append(_config.DockShowRightIsland ? '1' : '0').Append('|')
            .Append(_config.DockMagnifyEnabled ? 'M' : 'N').Append('|')
            .Append(_config.DockHoverLabelEnabled ? 'L' : 'X').Append('|')
            .Append(_config.DockSideAnimationsEnabled ? 'B' : 'P').Append('|')
            .Append(Math.Round(_config.DockMagnifyScale, 2)).Append('|')
            .Append(Math.Round(_config.DockScale, 2)).Append('|');
        for (int i = 0; i < _config.PinnedApps.Count; i++) sb.Append(_config.PinnedApps[i].Path).Append('|');
        if (_config.DockUnifiedTrackEnabled)
        {
            sb.Append("UO:");
            for (int i = 0; i < _config.DockUnifiedOrder.Count; i++) sb.Append(_config.DockUnifiedOrder[i]).Append(',');
        }
        sb.Append("##");
        // 避免每 750ms 的 LINQ OrderBy 托管分配：按 HWND 顺序轻量追加
        int rc = running.Count;
        if (rc > 0)
        {
            Span<long> keys = rc <= 64 ? stackalloc long[rc] : new long[rc];
            for (int i = 0; i < rc; i++) keys[i] = running[i].Hwnd.ToInt64();
            keys.Sort();
            for (int i = 0; i < rc; i++) sb.Append(keys[i]).Append('|');
        }
        return sb.ToString();
    }

    private static readonly SolidColorBrush FrozenActiveBg = CreateFrozenBrush(Color.FromArgb(62, 255, 255, 255));
    private static readonly SolidColorBrush FrozenActiveBd = CreateFrozenBrush(Color.FromArgb(115, 255, 255, 255));
    private static readonly SolidColorBrush FrozenDarkActiveBg = CreateFrozenBrush(Color.FromArgb(42, 40, 32, 72));
    private static readonly SolidColorBrush FrozenDarkActiveBd = CreateFrozenBrush(Color.FromArgb(88, 56, 44, 96));
    private static readonly SolidColorBrush FrozenLightActiveDot = CreateFrozenBrush(Color.FromRgb(152, 206, 255));
    private static readonly SolidColorBrush FrozenLightIdleDot = CreateFrozenBrush(Color.FromArgb(215, 232, 240, 255));
    private static readonly SolidColorBrush FrozenDarkActiveDot = CreateFrozenBrush(Color.FromRgb(74, 108, 242));
    private static readonly SolidColorBrush FrozenDarkIdleDot = CreateFrozenBrush(Color.FromArgb(185, 62, 54, 96));
    private static readonly SolidColorBrush FrozenAlertRed = CreateFrozenBrush(Color.FromRgb(255, 68, 88));
    private static readonly SolidColorBrush FrozenAlertRingLight = CreateFrozenBrush(Color.FromArgb(238, 255, 255, 255));
    private static readonly SolidColorBrush FrozenAlertRingDark = CreateFrozenBrush(Color.FromArgb(228, 22, 26, 40));

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void UpdateActiveHighlightInPlace(IntPtr fgHwnd)
    {
        bool useLight = _lastResolvedLightInk;
        var activeBg = useLight ? FrozenActiveBg : FrozenDarkActiveBg;
        var activeBd = useLight ? FrozenActiveBd : FrozenDarkActiveBd;
        var activeDot = useLight ? FrozenLightActiveDot : FrozenDarkActiveDot;
        var idleDot = useLight ? FrozenLightIdleDot : FrozenDarkIdleDot;

        foreach (var slot in _slotRefs)
        {
            bool isFg = slot.Hwnds.Contains(fgHwnd);
            if (isFg) ClearFlashingForHwnds(fgHwnd, slot.Hwnds);
            if (slot.IsForeground == isFg) continue;
            slot.IsForeground = isFg;
            slot.Container.Background = isFg ? activeBg : GlassSurface.HitSurface;
            slot.Container.BorderBrush = isFg ? activeBd : Brushes.Transparent;
            if (slot.IndicatorDot != null)
            {
                slot.IndicatorDot.Width = isFg ? 14 : 5;
                slot.IndicatorDot.Background = isFg ? activeDot : idleDot;
            }
            if (slot.IndicatorHost != null)
            {
                foreach (UIElement child in slot.IndicatorHost.Children)
                {
                    if (child is Border b && !ReferenceEquals(b, slot.IndicatorDot))
                        b.Background = isFg ? activeDot : idleDot;
                }
            }
        }
        UpdateAlertBadgesInPlace();
    }

    /// <summary>
    /// 归一化应用归并 Key：
    /// 1) 忽略安装目录与版本号子目录差异（如 WXWork\4.1.x\WXWork.exe 与 WXWork\WXWork.exe 统一合并）；
    /// 2) 归并常见多进程外壳与独立网页/小程序子窗（企业微信、微信、QQ/QQNT、钉钉、飞书、Chrome 等），彻底避免同应用分裂成多个图标。
    /// </summary>
    internal static string NormalizeAppGroupKey(string? processKey, string? exePath)
    {
        string raw = !string.IsNullOrWhiteSpace(processKey)
            ? processKey.Trim()
            : (!string.IsNullOrWhiteSpace(exePath) ? Path.GetFileNameWithoutExtension(exePath) : string.Empty);
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string k = raw.ToLowerInvariant();
        if (k.EndsWith(".exe", StringComparison.Ordinal)) k = k[..^4];

        // 常见桌面应用 / 游戏平台多进程与 CEF 网页子窗合并映射
        if (k is "wxwork" or "wxworkweb" or "wxworkminiprogram" or "wxworkmail") return "wxwork";
        if (k is "wechat" or "weixin" or "wechatappex" or "wechatplayer" or "wechatbrowser") return "wechat";
        if (k is "qq" or "qqnt") return "qq";
        if (k is "dingtalk" or "dingtalkweb" or "dingtalklauncher") return "dingtalk";
        if (k is "feishu" or "lark" or "feishumini") return "feishu";
        if (k is "steam" or "steamwebhelper" or "steamservice") return "steam";
        if (k is "epicgameslauncher" or "epicwebhelper") return "epicgameslauncher";
        if (k is "wegame" or "tgp_daemon" or "rail") return "wegame";
        if (k is "battlenet" or "battle.net") return "battlenet";
        if (k is "chrome" or "chrome_proxy") return "chrome";
        if (k is "msedge" or "msedge_proxy") return "msedge";
        if (k is "code" or "code - insiders") return "code";

        // 通用启动器后缀规整（如 xxxlauncher -> xxx）
        if (k.Length > 10 && k.EndsWith("launcher", StringComparison.Ordinal))
        {
            string trimmed = k[..^8].TrimEnd('_', '-', ' ');
            if (trimmed.Length >= 3) k = trimmed;
        }
        return k;
    }

    /// <summary>
    /// 从快捷方式的 TargetPath 与 Arguments 中提取真实目标进程名（兼容 Squirrel/Electron 的 Update.exe --processStart xxx.exe）。
    /// </summary>
    internal static string ExtractShortcutTargetKey(string? targetPath, string? arguments, string? fallbackName)
    {
        string targetStem = string.IsNullOrWhiteSpace(targetPath) ? string.Empty : Path.GetFileNameWithoutExtension(targetPath);
        if (targetStem.Equals("Update", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(arguments))
        {
            const string flag = "--processStart";
            int idx = arguments.IndexOf(flag, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string rest = arguments[(idx + flag.Length)..].TrimStart(' ', '=', '"');
                int end = rest.IndexOfAny(['"', ' ', '\t']);
                string argExe = end > 0 ? rest[..end] : rest;
                if (!string.IsNullOrWhiteSpace(argExe))
                {
                    return NormalizeAppGroupKey(Path.GetFileNameWithoutExtension(argExe), argExe);
                }
            }
        }
        string chosen = !string.IsNullOrWhiteSpace(targetStem) ? targetStem : (fallbackName ?? string.Empty);
        return NormalizeAppGroupKey(chosen, targetPath);
    }

    private string ResolvePinProcessKey(string pinPath)
    {
        if (string.IsNullOrWhiteSpace(pinPath)) return string.Empty;
        if (SharedLnkTargetKeyCache.TryGetValue(pinPath, out var cached)) return cached;

        string fallbackStem = Path.GetFileNameWithoutExtension(pinPath);
        string key = NormalizeAppGroupKey(fallbackStem, pinPath);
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
                        string args = (string)(sc.Arguments ?? string.Empty);
                        string resolved = ExtractShortcutTargetKey(target, args, fallbackStem);
                        if (!string.IsNullOrWhiteSpace(resolved)) key = resolved;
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
        StopMagnifyLoopImmediate();
        double scale = Math.Clamp(_config.DockScale, 0.70, 1.65);
        _lastIconScale = scale;
        double preservedScrollOffset = AppScroll.HorizontalOffset;
        AppsPanel.Children.Clear();
        _slotRefs.Clear();
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        var ink = GetDockInk(palette);
        var sharedHoverBrush = CreateFrozenBrush(ink.HoverBg);
        var consumedHwnds = new HashSet<IntPtr>();
        var (sx, _) = Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32);
        // 按开启波浪放大后的峰值物理像素提取高清源图，放大 1.65x 依然水晶般锐利
        double maxMagFactor = _config.DockMagnifyEnabled ? Math.Clamp(_config.DockMagnifyScale, 1.15, 1.65) : 1.0;
        double iconPixels = IconSide * scale * maxMagFactor * sx;
        bool groupSameApp = _config.GroupSameAppWindows;
        bool unifiedTrack = _config.DockUnifiedTrackEnabled;

        // 统一收集固定槽位与未固定运行槽位，统一自由轨道下打破竖线围墙支持全栏跨区穿插排布！
        var pinnedDescriptors = new List<(string SlotOrderId, int FallbackOrder, Func<UIElement> Build)>();
        for (int pinIndex = 0; pinIndex < _config.PinnedApps.Count; pinIndex++)
        {
            var pin = _config.PinnedApps[pinIndex];
            string pinGroupKey = ResolvePinProcessKey(pin.Path);
            string fileStemKey = NormalizeAppGroupKey(Path.GetFileNameWithoutExtension(pin.Path), pin.Path);

            var allMatched = running.Where(r =>
                !consumedHwnds.Contains(r.Hwnd)
                && ((!string.IsNullOrEmpty(pinGroupKey) && r.GroupKey.Equals(pinGroupKey, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(fileStemKey) && r.GroupKey.Equals(fileStemKey, StringComparison.OrdinalIgnoreCase))
                    || (string.IsNullOrEmpty(r.ExePath) && pin.Name.Length >= 3 && r.Title.Contains(pin.Name, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            List<RunningWindowInfo> boundWindows = groupSameApp
                ? allMatched
                : (allMatched.Count > 0 ? [allMatched[0]] : []);

            foreach (var m in boundWindows) consumedHwnds.Add(m.Hwnd);
            var matched = boundWindows.FirstOrDefault(m => m.IsForeground) ?? boundWindows.FirstOrDefault();

            string iconPath = matched != null && !string.IsNullOrEmpty(matched.ExePath) ? matched.ExePath : pin.Path;
            var iconSrc = IconHelper.GetIcon(iconPath, _config.HideShortcutArrows, iconPixels)
                ?? IconHelper.GetIcon(pin.Path, _config.HideShortcutArrows, iconPixels);

            var orderedHwnds = boundWindows.Select(m => m.Hwnd).ToList();
            var pinHwnds = orderedHwnds.ToHashSet();
            var winItems = boundWindows.Select(m => (m.Hwnd, m.Title)).ToList();
            string label = FormatSlotDisplayLabel(pin.Name, matched?.Title, boundWindows.Count);
            string slotId = BuildPinSlotOrderId(pin);
            int capturedPinIndex = pinIndex;
            string effectiveGroupKey = !string.IsNullOrEmpty(pinGroupKey) ? pinGroupKey : fileStemKey;
            bool hasUnreadTitle = !boundWindows.Any(m => m.IsForeground)
                && boundWindows.Any(m => HasUnreadMessageTitleHint(effectiveGroupKey, m.Title));

            pinnedDescriptors.Add((slotId, pinIndex, () => CreateDockIconButton(
                displayLabel: label,
                iconSource: iconSrc,
                isRunning: matched != null,
                isForeground: boundWindows.Any(m => m.IsForeground),
                orderedHwnds: orderedHwnds,
                hwnds: pinHwnds,
                windowItems: winItems,
                groupKey: effectiveGroupKey,
                hasTitleUnreadHint: hasUnreadTitle,
                hoverBrush: sharedHoverBrush,
                onClick: () =>
                {
                    HidePreviewPopupImmediate();
                    if (orderedHwnds.Count > 0)
                    {
                        ClearFlashingForHwnds(matched?.Hwnd ?? IntPtr.Zero, orderedHwnds);
                        ToggleGroupWindows(orderedHwnds, matched?.Hwnd ?? IntPtr.Zero);
                    }
                    else LaunchPath(pin.Path);
                },
                contextMenuFactory: () => BuildPinContextMenu(pin, pinGroupKey, matched, boundWindows, pinHwnds),
                pinnedIndex: capturedPinIndex,
                slotOrderId: slotId)));
        }

        // 其余未固定的运行窗口：合并模式按归一化 GroupKey 叠加，不叠加模式按每个窗口 Hwnd 独立展开
        List<(string OrderKey, string SlotOrderId, RunningWindowInfo Rep, List<RunningWindowInfo> Windows, List<IntPtr> OrderedHwnds, HashSet<IntPtr> Hwnds, bool IsFg, ImageSource? Icon)> rawEntries;
        if (groupSameApp)
        {
            rawEntries = running
                .Where(r => !consumedHwnds.Contains(r.Hwnd))
                .GroupBy(r => string.IsNullOrEmpty(r.GroupKey) ? $"hwnd:{r.Hwnd.ToInt64()}" : r.GroupKey, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var winList = g.ToList();
                    var rep = winList.FirstOrDefault(x => x.IsForeground) ?? winList[0];
                    var src = ResolveRunningWindowIcon(rep, iconPixels);
                    var ord = winList.Select(x => x.Hwnd).ToList();
                    string sid = string.IsNullOrEmpty(rep.GroupKey) ? $"win:{rep.Hwnd.ToInt64()}" : $"app:{rep.GroupKey.ToLowerInvariant()}";
                    return (OrderKey: "G|" + g.Key, SlotOrderId: sid, Rep: rep, Windows: winList, OrderedHwnds: ord, Hwnds: ord.ToHashSet(), IsFg: winList.Any(x => x.IsForeground), Icon: src);
                })
                .Where(x => x.Icon != null)
                .ToList();
        }
        else
        {
            rawEntries = running
                .Where(r => !consumedHwnds.Contains(r.Hwnd))
                .Select(r =>
                {
                    var src = ResolveRunningWindowIcon(r, iconPixels);
                    var winList = new List<RunningWindowInfo> { r };
                    var ord = new List<IntPtr> { r.Hwnd };
                    string sid = $"win:{r.Hwnd.ToInt64()}";
                    return (OrderKey: "W|" + r.Hwnd.ToInt64(), SlotOrderId: sid, Rep: r, Windows: winList, OrderedHwnds: ord, Hwnds: new HashSet<IntPtr> { r.Hwnd }, IsFg: r.IsForeground, Icon: src);
                })
                .Where(x => x.Icon != null)
                .ToList();
        }

        var activeKeys = rawEntries.Select(x => x.OrderKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _runningOrder.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            _runningOrder.Remove(stale);
        foreach (var item in rawEntries)
        {
            if (!_runningOrder.ContainsKey(item.OrderKey))
                _runningOrder[item.OrderKey] = ++_runningOrderSeq;
        }
        var otherGroups = rawEntries.OrderBy(x => _runningOrder[x.OrderKey]).ToList();

        var runningDescriptors = new List<(string SlotOrderId, int FallbackOrder, Func<UIElement> Build)>();
        for (int i = 0; i < otherGroups.Count; i++)
        {
            var item = otherGroups[i];
            string appName = !string.IsNullOrEmpty(item.Rep.ExePath)
                ? Path.GetFileNameWithoutExtension(item.Rep.ExePath)
                : item.Rep.ProcessKey;
            string label = FormatSlotDisplayLabel(appName, item.Rep.Title, item.Windows.Count);
            var winItems = item.Windows.Select(w => (w.Hwnd, w.Title)).ToList();
            bool hasUnreadTitle = !item.IsFg
                && item.Windows.Any(w => HasUnreadMessageTitleHint(item.Rep.GroupKey, w.Title));

            runningDescriptors.Add((item.SlotOrderId, 10000 + i, () => CreateDockIconButton(
                displayLabel: label,
                iconSource: item.Icon,
                isRunning: true,
                isForeground: item.IsFg,
                orderedHwnds: item.OrderedHwnds,
                hwnds: item.Hwnds,
                windowItems: winItems,
                groupKey: item.Rep.GroupKey,
                hasTitleUnreadHint: hasUnreadTitle,
                hoverBrush: sharedHoverBrush,
                onClick: () =>
                {
                    HidePreviewPopupImmediate();
                    ClearFlashingForHwnds(item.Rep.Hwnd, item.OrderedHwnds);
                    ToggleGroupWindows(item.OrderedHwnds, item.Rep.Hwnd);
                },
                contextMenuFactory: () => BuildRunningContextMenu(item.Rep, item.Windows, item.Hwnds),
                slotOrderId: item.SlotOrderId,
                runningOrderKey: item.OrderKey,
                runningExePath: item.Rep.ExePath,
                runningAppName: appName)));
        }

        if (unifiedTrack)
        {
            // 统一自由轨道：取消竖线围墙，所有固定与运行图标按用户自由排好的 DockUnifiedOrder 统一排序！
            var orderRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _config.DockUnifiedOrder.Count; i++)
            {
                orderRank[_config.DockUnifiedOrder[i]] = i;
            }

            var combined = pinnedDescriptors
                .Concat(runningDescriptors)
                .OrderBy(x => orderRank.TryGetValue(x.SlotOrderId, out int r) ? r : int.MaxValue)
                .ThenBy(x => x.FallbackOrder)
                .ToList();

            foreach (var entry in combined)
            {
                AppsPanel.Children.Add(entry.Build());
            }
        }
        else
        {
            // 经典分栏模式：左侧固定区 | 右侧运行区
            foreach (var entry in pinnedDescriptors) AppsPanel.Children.Add(entry.Build());
            if (runningDescriptors.Count > 0 && pinnedDescriptors.Count > 0)
            {
                AppsPanel.Children.Add(new Border
                {
                    Width = 1,
                    Height = Math.Round(20 * scale),
                    Background = CreateFrozenBrush(ink.DividerColor),
                    Margin = new Thickness(4, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            foreach (var entry in runningDescriptors) AppsPanel.Children.Add(entry.Build());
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

    private ImageSource? ResolveRunningWindowIcon(RunningWindowInfo win, double iconPixels)
    {
        if (!string.IsNullOrEmpty(win.ExePath))
        {
            var src = IconHelper.GetIcon(win.ExePath, _config.HideShortcutArrows, iconPixels);
            if (src != null) return src;
        }
        return null;
    }

    private static string FormatSlotDisplayLabel(string fallbackName, string? windowTitle, int windowCount)
    {
        string baseTitle = !string.IsNullOrWhiteSpace(windowTitle) ? windowTitle.Trim() : fallbackName;
        if (windowCount >= 2)
            return $"{baseTitle} ({windowCount} 个窗口)";
        return baseTitle;
    }

    private UIElement CreateDockIconButton(
        string displayLabel,
        ImageSource? iconSource,
        bool isRunning,
        bool isForeground,
        List<IntPtr> orderedHwnds,
        HashSet<IntPtr> hwnds,
        List<(IntPtr Hwnd, string Title)> windowItems,
        string groupKey,
        bool hasTitleUnreadHint,
        Brush hoverBrush,
        Action onClick,
        Func<ContextMenu>? contextMenuFactory,
        int pinnedIndex = -1,
        string slotOrderId = "",
        string runningOrderKey = "",
        string runningExePath = "",
        string runningAppName = "")
    {
        double scale = Math.Clamp(_config.DockScale, 0.70, 1.65);
        double slotSide = Math.Round(40 * scale);
        double iconSide = Math.Round(IconSide * scale);

        var scaleTx = new ScaleTransform(1, 1);
        var moveTx = new TranslateTransform(0, 0);
        var txGroup = new TransformGroup();
        txGroup.Children.Add(scaleTx);
        txGroup.Children.Add(moveTx);

        bool useLight = _lastResolvedLightInk;
        var activeBg = useLight ? FrozenActiveBg : FrozenDarkActiveBg;
        var activeBd = useLight ? FrozenActiveBd : FrozenDarkActiveBd;

        var container = new Border
        {
            Width = slotSide,
            Height = slotSide,
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(Math.Round(9 * scale)),
            Background = isForeground ? activeBg : GlassSurface.HitSurface,
            BorderBrush = isForeground ? activeBd : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            // 开启上方零延迟胶囊提示时关闭原生滞后 ToolTip；关闭胶囊时自动切回原生 ToolTip
            ToolTip = _config.DockHoverLabelEnabled ? null : displayLabel,
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = txGroup,
        };

        if (contextMenuFactory != null)
        {
            // 按需惰性构建右键菜单 + 点击外部/按 Esc 0ms 秒关 + 关闭即释放内存
            container.MouseRightButtonUp += (_, e) =>
            {
                HidePreviewPopupImmediate();
                var menu = contextMenuFactory();
                GlassSurface.OpenContextMenuReliably(this, container, menu);
                e.Handled = true;
            };
        }

        var grid = new Grid();
        var img = new Image
        {
            Width = iconSide,
            Height = iconSide,
            Source = iconSource,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, Math.Round(4 * scale)),
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        grid.Children.Add(img);

        Border? dotRef = null;
        StackPanel? indicatorHost = null;
        if (isRunning)
        {
            var activeDot = useLight ? FrozenLightActiveDot : FrozenDarkActiveDot;
            var idleDot = useLight ? FrozenLightIdleDot : FrozenDarkIdleDot;
            var dotBrush = isForeground ? activeDot : idleDot;

            indicatorHost = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2),
                IsHitTestVisible = false,
            };

            dotRef = new Border
            {
                Width = isForeground ? 14 : 5,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = dotBrush,
            };
            indicatorHost.Children.Add(dotRef);

            // 同应用叠加 >= 2 个窗口时，追加精致微点直观提示叠加数量（2窗=+1点，3窗+=+2点）
            int extraDots = Math.Min(2, Math.Max(0, orderedHwnds.Count - 1));
            for (int d = 0; d < extraDots; d++)
            {
                indicatorHost.Children.Add(new Border
                {
                    Width = 3,
                    Height = 3,
                    CornerRadius = new CornerRadius(1.5),
                    Margin = new Thickness(2, 0, 0, 0),
                    Background = dotBrush,
                    Opacity = 0.85,
                });
            }
            grid.Children.Add(indicatorHost);
        }

        // 应用右上角新消息醒目红点提醒（零注入 ShellHook 闪烁 + 通讯软件后台未读标题联动）
        double badgeSize = Math.Clamp(Math.Round(9.5 * scale), 7, 14);
        bool initialShowAlert = _config.DockMessageBadgeEnabled
            && !isForeground
            && (hasTitleUnreadHint || HasFlashingHwnd(hwnds));
        var alertBadge = new Border
        {
            Width = badgeSize,
            Height = badgeSize,
            CornerRadius = new CornerRadius(badgeSize * 0.5),
            Background = FrozenAlertRed,
            BorderBrush = useLight ? FrozenAlertRingDark : FrozenAlertRingLight,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 2, 0),
            IsHitTestVisible = false,
            Visibility = initialShowAlert ? Visibility.Visible : Visibility.Collapsed,
        };
        grid.Children.Add(alertBadge);

        var slot = new DockSlotRef
        {
            Container = container,
            IconImage = img,
            IndicatorDot = dotRef,
            IndicatorHost = indicatorHost,
            AlertBadge = alertBadge,
            OrderedHwnds = orderedHwnds,
            Hwnds = hwnds,
            WindowItems = windowItems,
            DisplayLabel = displayLabel,
            ScaleTx = scaleTx,
            MoveTx = moveTx,
            IsForeground = isForeground,
            HasTitleUnreadHint = hasTitleUnreadHint,
            PinnedIndex = pinnedIndex,
            GroupKey = groupKey,
            SlotOrderId = slotOrderId,
            RunningOrderKey = runningOrderKey,
            RunningExePath = runningExePath,
            RunningAppName = runningAppName,
        };
        _slotRefs.Add(slot);

        container.Child = grid;

        container.MouseEnter += (_, _) =>
        {
            if (!_config.DockMagnifyEnabled) AnimateScale(scaleTx, 1.14);
            if (!slot.IsForeground) container.Background = hoverBrush;
            SchedulePreviewForSlot(slot);
        };
        container.MouseLeave += (_, _) =>
        {
            if (!_config.DockMagnifyEnabled) AnimateScale(scaleTx, 1.0);
            if (!slot.IsForeground) container.Background = GlassSurface.HitSurface;
            ScheduleHidePreview();
        };
        container.MouseLeftButtonDown += (_, _) =>
        {
            // 按下鼠标瞬间立刻开启 850ms 交互保护期，彻底杜绝鼠标按下到抬起之间因开始菜单失焦回弹导致 Dock 自隐藏
            _dockInteractUntilTick = Environment.TickCount64 + 850;
            _previewShowTimer.Stop();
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

    private void AppendWindowListAndGroupToggle(ContextMenu menu, List<RunningWindowInfo> boundWindows)
    {
        if (boundWindows.Count >= 2)
        {
            var headerItem = new MenuItem
            {
                Header = $"已叠加 {boundWindows.Count} 个窗口（点击直切）",
                IsEnabled = false,
            };
            menu.Items.Add(headerItem);
            foreach (var w in boundWindows.Take(10))
            {
                string shortTitle = w.Title.Length > 34 ? w.Title[..34] + "…" : w.Title;
                var winItem = new MenuItem
                {
                    Header = (w.IsForeground ? "● " : "   ") + shortTitle,
                };
                IntPtr targetHwnd = w.Hwnd;
                winItem.Click += (_, _) => ActivateTargetReliable(targetHwnd);
                menu.Items.Add(winItem);
            }
            menu.Items.Add(new Separator());
        }
    }

    private MenuItem BuildGroupToggleMenuItem()
    {
        var toggle = new MenuItem
        {
            Header = (_config.GroupSameAppWindows ? "✓ " : "   ") + "合并同应用多窗口（取消即独立展开）",
        };
        toggle.Click += (_, _) =>
        {
            _config.GroupSameAppWindows = !_config.GroupSameAppWindows;
            _lastStructureSig = string.Empty;
            _onConfigChanged();
            ForceRefresh();
        };
        return toggle;
    }

    private ContextMenu BuildPinContextMenu(
        DockPinItem pin,
        string pinProcessKey,
        RunningWindowInfo? running,
        List<RunningWindowInfo> boundWindows,
        HashSet<IntPtr> hwnds)
    {
        var menu = new ContextMenu();
        AppendWindowListAndGroupToggle(menu, boundWindows);

        var open = new MenuItem { Header = $"启动 / 切换到 {pin.Name}" };
        open.Click += (_, _) =>
        {
            if (boundWindows.Count > 0) ToggleGroupWindows(boundWindows.Select(x => x.Hwnd).ToList(), running?.Hwnd ?? IntPtr.Zero);
            else LaunchPath(pin.Path);
        };
        menu.Items.Add(open);

        if (hwnds.Count > 0)
        {
            var min = new MenuItem { Header = hwnds.Count >= 2 ? "全部最小化" : "最小化窗口" };
            min.Click += (_, _) =>
            {
                if (hwnds.Count >= 2)
                {
                    foreach (var h in hwnds) Win32.ShowWindowAsync(h, Win32.SW_MINIMIZE);
                }
                else
                {
                    IntPtr prevFg = GetForegroundBeforeDockClick();
                    IntPtr target = hwnds.Contains(prevFg) ? prevFg : (running?.Hwnd ?? hwnds.First());
                    Win32.ShowWindowAsync(target, Win32.SW_MINIMIZE);
                }
            };
            menu.Items.Add(min);
        }

        if (!string.IsNullOrWhiteSpace(pinProcessKey))
        {
            menu.Items.Add(BuildAppInputRuleSubMenu(pinProcessKey));
        }

        menu.Items.Add(BuildGroupToggleMenuItem());
        var openSettingsItem = new MenuItem { Header = "⚙ 打开 GlassDesk 控制中心" };
        openSettingsItem.Click += (_, _) => _onOpenSettings();
        menu.Items.Add(openSettingsItem);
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

    private ContextMenu BuildRunningContextMenu(RunningWindowInfo win, List<RunningWindowInfo> boundWindows, HashSet<IntPtr> hwnds)
    {
        var menu = new ContextMenu();
        AppendWindowListAndGroupToggle(menu, boundWindows);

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

        menu.Items.Add(BuildGroupToggleMenuItem());
        var openSettingsItem = new MenuItem { Header = "⚙ 打开 GlassDesk 控制中心" };
        openSettingsItem.Click += (_, _) => _onOpenSettings();
        menu.Items.Add(openSettingsItem);

        var min = new MenuItem { Header = hwnds.Count >= 2 ? "全部最小化" : "最小化" };
        min.Click += (_, _) =>
        {
            if (hwnds.Count >= 2)
            {
                foreach (var h in hwnds) Win32.ShowWindowAsync(h, Win32.SW_MINIMIZE);
            }
            else
            {
                IntPtr prevFg = GetForegroundBeforeDockClick();
                IntPtr target = hwnds.Contains(prevFg) ? prevFg : win.Hwnd;
                Win32.ShowWindowAsync(target, Win32.SW_MINIMIZE);
            }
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
            string procKey;
            if (!string.IsNullOrEmpty(exePath))
            {
                procKey = Path.GetFileNameWithoutExtension(exePath);
            }
            else
            {
                if (!SharedPidNameCache.TryGetValue(pid, out string? pName))
                {
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        pName = p.ProcessName;
                    }
                    catch
                    {
                        pName = string.Empty;
                    }
                    if (SharedPidNameCache.Count > 128) SharedPidNameCache.Clear();
                    SharedPidNameCache[pid] = pName;
                }
                procKey = !string.IsNullOrEmpty(pName) ? pName : $"pid_{pid}";
            }

            list.Add(new RunningWindowInfo
            {
                Hwnd = hwnd,
                Pid = pid,
                Title = title,
                ExePath = exePath,
                ProcessKey = procKey,
                GroupKey = NormalizeAppGroupKey(procKey, exePath),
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

    /// <summary>
    /// 挑选同应用多窗口轮切时的下一个目标句柄（纯函数，便于单元测试）。
    /// </summary>
    internal static IntPtr PickNextCycleWindow(IReadOnlyList<IntPtr> orderedHwnds, IntPtr currentForeground)
    {
        if (orderedHwnds.Count < 2) return IntPtr.Zero;
        int curIdx = -1;
        for (int i = 0; i < orderedHwnds.Count; i++)
        {
            if (orderedHwnds[i] == currentForeground)
            {
                curIdx = i;
                break;
            }
        }
        if (curIdx < 0) return orderedHwnds[0];
        return orderedHwnds[(curIdx + 1) % orderedHwnds.Count];
    }

    private void ToggleGroupWindows(IReadOnlyList<IntPtr> orderedHwnds, IntPtr fallbackHwnd)
    {
        IntPtr prevFg = GetForegroundBeforeDockClick();
        if (prevFg != IntPtr.Zero && orderedHwnds.Contains(prevFg) && !Win32.IsIconic(prevFg))
        {
            // 若该应用叠加了多个窗口，再点一次智能轮切到同应用下一个窗口；单窗口时直接最小化
            if (orderedHwnds.Count >= 2)
            {
                IntPtr next = PickNextCycleWindow(orderedHwnds, prevFg);
                if (next != IntPtr.Zero && next != prevFg)
                {
                    ActivateTargetReliable(next);
                    return;
                }
            }
            Win32.ShowWindowAsync(prevFg, Win32.SW_MINIMIZE);
            return;
        }

        // 优先挑选未最小化且面积最大的主窗口（避开最小化副窗/小壳窗），其次回退到代表窗口
        IntPtr target = PickBestWindowToActivate(orderedHwnds, fallbackHwnd);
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

        _activateRetryTarget = targetHwnd;
        _activateRetryAttempts = 0;
        if (_activateRetryTimer == null)
        {
            _activateRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
            _activateRetryTimer.Tick += (_, _) =>
            {
                _activateRetryAttempts++;
                IntPtr t = _activateRetryTarget;
                if (_closed || t == IntPtr.Zero || !Win32.IsWindow(t) || Win32.GetForegroundWindow() == t || _activateRetryAttempts > 2)
                {
                    _activateRetryTimer.Stop();
                    return;
                }
                Win32.BringWindowToFrontReliable(t);
            };
        }
        _activateRetryTimer.Stop();
        _activateRetryTimer.Start();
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
        _postStartMenuStep = 0;
        if (_postStartMenuGuardTimer == null)
        {
            _postStartMenuGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
            _postStartMenuGuardTimer.Tick += (_, _) =>
            {
                _postStartMenuStep++;
                if (_closed || _postStartMenuStep > 3)
                {
                    _postStartMenuGuardTimer.Stop();
                    return;
                }
                if (_isPrimary) TrayLayout.EnsurePrimaryClippedIfMerged(checkWorkArea: false);
                IntPtr h = new WindowInteropHelper(this).Handle;
                if (h != IntPtr.Zero && Visibility == Visibility.Visible && _lastPhysW > 0 && _lastPhysH > 0)
                {
                    Win32.SetWindowPos(h, Win32.HWND_TOPMOST, _lastPhysX, _lastPhysY, _lastPhysW, _lastPhysH, Win32.SWP_NOACTIVATE);
                }
            };
        }
        _postStartMenuGuardTimer.Stop();
        _postStartMenuGuardTimer.Start();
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
        AlertStateChanged -= OnGlobalAlertStateChanged;
        HidePreviewPopupImmediate();
        if (_previewPopup != null)
        {
            try { _previewPopup.Close(); } catch { }
            _previewPopup = null;
        }
        if (_shellHookRegistered)
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            if (h != IntPtr.Zero) Win32.DeregisterShellHookWindow(h);
            _shellHookRegistered = false;
        }
        StopMagnifyLoopImmediate();
        StopLockOverflowPopup();
        _refreshTimer.Stop();
        _previewCloseRefreshTimer?.Stop();
        _activateRetryTimer?.Stop();
        _postStartMenuGuardTimer?.Stop();
        if (_isPrimary) TrayLayout.Restore();
        base.OnClosed(e);
    }
}

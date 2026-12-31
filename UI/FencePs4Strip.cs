using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;
using GlassDesk.Models;
using GlassDesk.Services;

namespace GlassDesk.UI;

/// <summary>
/// PS4 / PS5 主机风格透明圆角横条画廊引擎（完整保留原有三套常规收纳盒，并列提供两套主机级极简横条）：
/// - PS5 极简横条（ps5strip）：纯图标大圆角方格、双层微距呼吸白光环聚焦、整卡滚轮吸附零半卡、下方优雅呈现默认/悬停完整名；
/// - PS4 经典横条（ps4strip）：顶部齐平圆角大卡、焦点向下舒展、整卡滚轮吸附零半卡、下方完整大标题；
/// - 图标大小 / 横条卡片缩放 / 拖拽四边自由改尺寸全自动双向协同适配，零底部削平、零左右半截残卡、零互相遮挡；
/// - 支持静置时默认展示首项或右键指定的默认应用名称（可一键开关），静止自动退订 0% CPU / 0% GPU。
/// </summary>
public partial class FenceWindow
{
    private sealed class ConsoleCardSlot
    {
        public required DesktopEntry Entry { get; init; }
        public required Border OuterRing { get; init; }
        public required Border InnerCard { get; init; }
        public required Image IconImage { get; init; }
        public required ScaleTransform ScaleTx { get; init; }
        public required TranslateTransform MoveTx { get; init; }
        public bool IsFullBleed { get; init; }
        public double CachedLeft { get; set; }
        public double CachedCenterX { get; set; }
        public double CurrentScale { get; set; } = 1.0;
        public double CurrentShiftX { get; set; }
        public double CurrentLiftY { get; set; }
        public double CurrentOpacity { get; set; } = 1.0;
        public bool IsHighlighted { get; set; }
    }

    private readonly List<ConsoleCardSlot> _ps4Slots = [];
    private ConsoleStripMetrics _stripMetrics;
    private bool _ps4LoopRunning;
    private bool _ps4PointerInside;
    private double _ps4PointerXInScroll;
    private bool _ps4LayoutDirty = true;
    private bool _ps4InFastScaling;
    private int _ps4LastZFocus = -1;
    private int _ps4ActiveCaptionIndex = -1;

    // 丝滑惯性滚轮横向滚动状态（目标值严格吸附整张卡片节距，杜绝左侧出现半张残卡）
    private double _ps4CurrentScrollX;
    private double _ps4TargetScrollX;
    private bool _ps4ScrollAnimating;

    // 浮动焦点标题平滑滑行与显隐状态（零重排，仅操作 TranslateTransform 与 Opacity）
    private double _floatTitleCurX;
    private double _floatTitleCurY;
    private double _floatTitleCurOpacity;
    private bool _floatTitlePosInitialized;
    private string _floatTitleTextCache = string.Empty;

    // 自适应屏幕刷新率帧门限
    private long _ps4FrameGateTicks;
    private long _ps4LastFrameGateTs;
    private long _ps4LastStepTs;

    // 聚焦 / 非聚焦冻结画刷缓存
    private Brush _ps4IdleCardBg = Brushes.Transparent;
    private Brush _ps4IdleCardBd = Brushes.Transparent;
    private Brush _ps4FocusCardBg = Brushes.Transparent;
    private Brush _ps4FocusCardBd = Brushes.Transparent;
    private Brush _ps5OuterRingFocusBrush = Brushes.Transparent;

    internal bool IsQuadStripMode =>
        string.Equals(_globalConfig.LayoutMode, "quadstrip", StringComparison.OrdinalIgnoreCase)
        || Fence.Id.StartsWith("strip_", StringComparison.OrdinalIgnoreCase);

    internal bool IsPs5StripMode =>
        IsQuadStripMode
        || string.Equals(_globalConfig.LayoutMode, "ps5strip", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Fence.Id, "ps5_strip", StringComparison.OrdinalIgnoreCase);

    internal bool IsPs4StripMode =>
        string.Equals(_globalConfig.LayoutMode, "ps4strip", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Fence.Id, "ps4_strip", StringComparison.OrdinalIgnoreCase);

    internal bool IsConsoleStripMode => IsPs4StripMode || IsPs5StripMode;

    /// <summary>
    /// 解析当前横条的有效动效模式。
    /// </summary>
    internal string ResolveConsoleEffectMode()
    {
        string mode = (_globalConfig.ConsoleStripEffectMode ?? "native").Trim().ToLowerInvariant();
        if (mode == "wave") return "wave";
        if (mode == "none") return "none";
        return "native";
    }

    /// <summary>
    /// 主机横条头尾整卡平滑显隐函数（彻底根治左右安全留白区内露出半张上一张/下一张卡片！）：
    /// - 当前可视整卡页 [firstVisibleFloat .. firstVisibleFloat + visibleCardCount - 1] 内为 1.0 完全可见；
    /// - 滚出左边界或尚未滚入右边界的页外卡片在滚轮停稳后严格为 0.0 彻底隐藏（0 像素半截残影），滑动途中呈丝滑淡入淡出！
    /// </summary>
    internal static double ComputeEdgeCardOpacity(int cardIndex, double firstVisibleFloat, int visibleCardCount)
    {
        int vis = Math.Max(1, visibleCardCount);
        double lastVisibleFloat = firstVisibleFloat + (vis - 1);
        if (cardIndex < firstVisibleFloat)
        {
            double outDist = firstVisibleFloat - cardIndex;
            if (outDist <= 0.06) return 1.0;
            if (outDist >= 0.72) return 0.0;
            return Math.Clamp(1.0 - (outDist - 0.06) / 0.66, 0.0, 1.0);
        }
        if (cardIndex > lastVisibleFloat)
        {
            double outDist = cardIndex - lastVisibleFloat;
            if (outDist <= 0.06) return 1.0;
            if (outDist >= 0.72) return 0.0;
            return Math.Clamp(1.0 - (outDist - 0.06) / 0.66, 0.0, 1.0);
        }
        return 1.0;
    }

    private int GetEffectiveVisibleCardCount()
    {
        // 框体宽度已按 _stripMetrics 像素级零误差锁定，直接返回精确整卡挡位
        return Math.Max(1, _stripMetrics.VisibleCardCount);
    }

    private void UpdateCardEdgeVisibility(double currentScrollX, int highlightIdx = -1)
    {
        int count = _ps4Slots.Count;
        if (count == 0) return;
        double pitch = Math.Max(40.0, _stripMetrics.CardPitch);
        double firstFloat = currentScrollX / pitch;
        int visCount = GetEffectiveVisibleCardCount();

        for (int i = 0; i < count; i++)
        {
            var s = _ps4Slots[i];
            double edgeOp = ComputeEdgeCardOpacity(i, firstFloat, visCount);
            // 当存在明确选中焦点时，其余页内邻卡轻度柔化退后至 0.84，形成主机级聚光灯主角突出感
            double spotlightMul = (highlightIdx >= 0 && i != highlightIdx) ? 0.84 : 1.0;
            double op = edgeOp * spotlightMul;
            if (Math.Abs(s.CurrentOpacity - op) > 0.005)
            {
                s.CurrentOpacity = op;
                s.OuterRing.Opacity = op;
                s.OuterRing.IsHitTestVisible = edgeOp >= 0.15;
            }
        }
    }

    /// <summary>
    /// 计算鼠标滚轮触发后的目标横向滚动坐标（整卡吸附版，向后兼容旧单测签名并升级为严格整卡对齐）。
    /// </summary>
    internal static double ComputePs4WheelScrollTarget(
        double currentTargetX,
        int wheelDelta,
        double cardPitch,
        double scrollableWidth,
        int totalItems = 0,
        int visibleCards = 6)
    {
        return ResponsiveLayout.ComputeSnappedWheelScrollTarget(
            currentTargetX,
            wheelDelta,
            cardPitch,
            totalItems,
            visibleCards,
            scrollableWidth);
    }

    /// <summary>
    /// PS4 / PS5 主机原生聚焦让位算法（纯数学零重叠保证）：
    /// 仅当前焦点卡平滑舒展放大，左右所有邻卡按焦点实际新增宽度精准对称让位，
    /// 数学保证任意两张相邻卡片间隙永远 >= 原始间距，绝不重叠遮挡！
    /// </summary>
    internal static void ComputeConsoleNativeTargets(
        ReadOnlySpan<double> slotCenters,
        double pointerX,
        double outerCardWidth,
        double focusScale,
        bool active,
        bool isPs5,
        Span<double> targetScales,
        Span<double> targetShiftX,
        Span<double> targetLiftY,
        out int focusIndex)
    {
        int n = slotCenters.Length;
        focusIndex = -1;
        if (n == 0) return;

        for (int i = 0; i < n; i++)
        {
            targetScales[i] = 1.0;
            targetShiftX[i] = 0.0;
            targetLiftY[i] = 0.0;
        }
        if (!active) return;

        double bestDist = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double d = Math.Abs(slotCenters[i] - pointerX);
            if (d < bestDist)
            {
                bestDist = d;
                focusIndex = i;
            }
        }
        // 鼠标落在卡片以外的大片空白区域（距离最近卡片中心超过半卡宽+间距容差）时，不误放大末尾/首张卡片
        double maxHitDist = Math.Max(outerCardWidth * 0.65, 52.0);
        if (focusIndex < 0 || bestDist > maxHitDist)
        {
            focusIndex = -1;
            return;
        }

        ApplyNativeTargetsForIndex(focusIndex, outerCardWidth, focusScale, isPs5, targetScales, targetShiftX, targetLiftY);
    }

    private static void ApplyNativeTargetsForIndex(
        int focusIndex,
        double outerCardWidth,
        double focusScale,
        bool isPs5,
        Span<double> targetScales,
        Span<double> targetShiftX,
        Span<double> targetLiftY)
    {
        int n = targetScales.Length;
        if (focusIndex < 0 || focusIndex >= n) return;

        double clampedScale = Math.Clamp(focusScale, 1.0, 1.45);
        double extraBreath = isPs5 ? 5.0 : 4.0;
        double halfPush = 0.5 * (outerCardWidth * (clampedScale - 1.0) + extraBreath);

        targetScales[focusIndex] = clampedScale;
        targetShiftX[focusIndex] = 0.0;
        targetLiftY[focusIndex] = 0.0;

        for (int i = 0; i < focusIndex; i++) targetShiftX[i] = -halfPush;
        for (int i = focusIndex + 1; i < n; i++) targetShiftX[i] = halfPush;
    }

    /// <summary>
    /// 零重叠累加前缀和波浪算法（纯数学保证波浪态下相邻卡片间隙严格等于原始间距，绝不互相遮挡裁切）。
    /// </summary>
    internal static void ComputeConsoleWaveTargets(
        ReadOnlySpan<double> slotCenters,
        double pointerX,
        double outerCardWidth,
        double cardPitch,
        double maxScale,
        bool active,
        Span<double> targetScales,
        Span<double> targetShiftX,
        Span<double> targetLiftY,
        out int focusIndex)
    {
        int n = slotCenters.Length;
        focusIndex = -1;
        if (n == 0) return;

        for (int i = 0; i < n; i++)
        {
            targetScales[i] = 1.0;
            targetShiftX[i] = 0.0;
            targetLiftY[i] = 0.0;
        }
        if (!active) return;

        double clampedMax = Math.Clamp(maxScale, 1.0, 1.40);
        double radius = Math.Max(140.0, cardPitch * 2.25);

        double bestDist = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double d = Math.Abs(slotCenters[i] - pointerX);
            if (d < bestDist)
            {
                bestDist = d;
                focusIndex = i;
            }
        }

        // 鼠标落在卡片列以外的大片空白区时，不误放大末尾卡片，全部平滑归回 1.0x
        double maxHitDist = Math.Max(outerCardWidth * 0.65, cardPitch * 0.68);
        if (focusIndex < 0 || bestDist > maxHitDist)
        {
            focusIndex = -1;
            return;
        }

        for (int i = 0; i < n; i++)
        {
            double d = Math.Abs(slotCenters[i] - pointerX);
            if (d < radius)
            {
                double t = 0.5 * (1.0 + Math.Cos(Math.PI * d / radius));
                double s = 1.0 + (clampedMax - 1.0) * t;
                targetScales[i] = s;
                targetLiftY[i] = -2.5 * t;
            }
        }

        // 累加前缀和精准推开：焦点不动，左右两侧严格累加每张卡新增宽度，保证数学上 0 重叠
        targetShiftX[focusIndex] = 0.0;
        for (int i = focusIndex + 1; i < n; i++)
        {
            double dwPrev = outerCardWidth * (targetScales[i - 1] - 1.0);
            double dwCur = outerCardWidth * (targetScales[i] - 1.0);
            targetShiftX[i] = targetShiftX[i - 1] + 0.5 * (dwPrev + dwCur);
        }
        for (int i = focusIndex - 1; i >= 0; i--)
        {
            double dwNext = outerCardWidth * (targetScales[i + 1] - 1.0);
            double dwCur = outerCardWidth * (targetScales[i] - 1.0);
            targetShiftX[i] = targetShiftX[i + 1] - 0.5 * (dwNext + dwCur);
        }
    }

    /// <summary>
    /// 计算当前焦点卡片正下方专属净空带内的标题坐标：
    /// 严格水平居中对齐于焦点卡片正中央下方（短名如 Steam 精准居中；超长名贴近左右窗边自动平滑夹紧绝不裁切！）。
    /// </summary>
    internal static (double X, double Y, double MaxWidth) ComputeFloatingTitlePosition(
        double focusLeft,
        double focusRight,
        double focusBottom,
        double viewportWidth,
        double viewportHeight,
        double titleWidth,
        double titleHeight,
        double gap)
    {
        double sideMargin = 14.0;
        double safeVpW = Math.Max(220.0, viewportWidth);
        double safeVpH = Math.Max(90.0, viewportHeight);
        double maxAllowedW = Math.Max(140.0, safeVpW - sideMargin * 2.0);
        double actualW = Math.Clamp(titleWidth, 16.0, maxAllowedW);

        double focusCenter = (focusLeft + focusRight) * 0.5;
        double idealX = focusCenter - actualW * 0.5;
        double maxX = Math.Max(sideMargin, safeVpW - actualW - sideMargin);
        double x = Math.Clamp(idealX, sideMargin, maxX);

        // 稳稳落在焦点卡片正下方的专属标题净空带中，绝不撞上卡片底边圆角
        double y = Math.Clamp(focusBottom + 8.0, 4.0, Math.Max(4.0, safeVpH - titleHeight - 4.0));
        return (x, y, maxAllowedW);
    }

    /// <summary>
    /// 计算静置默认聚焦索引（优先取用户右键指定的本分类默认应用；若滚出可视区或未指定则回落到当前可视区最左第 1 张完整卡）。
    /// </summary>
    internal int ResolveDefaultFocusIndex(double currentScrollX)
    {
        int count = _ps4Slots.Count;
        if (count == 0) return -1;

        double pitch = Math.Max(40.0, _stripMetrics.CardPitch);
        int firstVisible = Math.Clamp((int)Math.Round(currentScrollX / pitch), 0, count - 1);
        int lastVisible = Math.Clamp(firstVisible + GetEffectiveVisibleCardCount() - 1, firstVisible, count - 1);

        string activeCat = string.IsNullOrWhiteSpace(Fence.ActiveCategory)
            ? (Fence.TabCategories.FirstOrDefault() ?? Fence.Id)
            : Fence.ActiveCategory;

        if (_globalConfig.ConsoleStripPinnedFocus != null
            && _globalConfig.ConsoleStripPinnedFocus.TryGetValue(activeCat, out var pinnedFile)
            && !string.IsNullOrWhiteSpace(pinnedFile))
        {
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(_ps4Slots[i].Entry.FileName, pinnedFile, StringComparison.OrdinalIgnoreCase))
                {
                    if (i >= firstVisible && i <= lastVisible) return i;
                    break;
                }
            }
        }

        return firstVisible;
    }

    /// <summary>
    /// 读取本窗口当前所在显示器的真实逻辑尺寸与刷新率，确保跨屏、远程切分辨率、高刷屏全部丝滑适配。
    /// </summary>
    internal (double LogicalW, double LogicalH, int RefreshHz) GetCurrentMonitorLogicalMetrics()
    {
        try
        {
            var center = new System.Drawing.Point(
                (int)(double.IsFinite(Left) ? Left + Math.Max(Width, 200) * 0.5 : 300),
                (int)(double.IsFinite(Top) ? Top + Math.Max(Height, 120) * 0.5 : 300));
            var scr = Forms.Screen.FromPoint(center);
            var (sx, sy) = Win32.GetMonitorDpiScale(scr.Bounds.Left + 32, scr.Bounds.Top + 32);
            double lw = Math.Max(640, scr.Bounds.Width / Math.Max(0.5, sx));
            double lh = Math.Max(480, scr.Bounds.Height / Math.Max(0.5, sy));
            int hz = Win32.GetMonitorRefreshRate(scr.DeviceName);
            return (lw, lh, hz);
        }
        catch
        {
            return (
                Math.Max(640, SystemParameters.PrimaryScreenWidth),
                Math.Max(480, SystemParameters.PrimaryScreenHeight),
                60);
        }
    }

    private void UpdatePs4RefreshGate()
    {
        var (_, _, hz) = GetCurrentMonitorLogicalMetrics();
        double gateMs = DockWindow.ComputeAdaptiveFrameIntervalMs(hz, _globalConfig.DockFrameRateMode);
        _ps4FrameGateTicks = gateMs <= 0.1 ? 0 : (long)(Stopwatch.Frequency * (gateMs / 1000.0));
    }

    internal void RefreshConsoleStripForDisplayChange()
    {
        if (!IsConsoleStripMode) return;
        UpdatePs4RefreshGate();
        var (lw, lh, _) = GetCurrentMonitorLogicalMetrics();
        var bounds = ResponsiveLayout.ComputeMaxFenceBounds(lw, lh, isConsoleStrip: true);
        if (Width > bounds.MaxWidth)
        {
            Width = bounds.MaxWidth;
            Fence.Width = Width;
        }
        if (Height > bounds.MaxHeight)
        {
            Height = bounds.MaxHeight;
            _expandedHeight = Height;
            Fence.Height = Height;
        }
        RenderHeaderTabsAndItems();
    }

    private void SetPs4BitmapQuality(bool fastLinear)
    {
        if (_ps4InFastScaling == fastLinear) return;
        _ps4InFastScaling = fastLinear;
        var mode = fastLinear ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality;
        foreach (var s in _ps4Slots)
        {
            RenderOptions.SetBitmapScalingMode(s.IconImage, mode);
        }
    }

    private void BuildPs4StripItems(IReadOnlyList<DesktopEntry> entries, GlassPalette palette)
    {
        StopPs4LoopImmediate();
        Ps4ItemsPanel.Children.Clear();
        _ps4Slots.Clear();
        _ps4CurrentScrollX = 0;
        _ps4TargetScrollX = 0;
        _ps4ScrollAnimating = false;
        _ps4ActiveCaptionIndex = -1;
        _floatTitlePosInitialized = false;
        _floatTitleCurOpacity = 0;
        _floatTitleTextCache = string.Empty;
        Ps4FloatingTitleHost.Opacity = 0;
        Ps4Scroll.OpacityMask = null;
        Ps4Scroll.ScrollToHorizontalOffset(0);

        bool isPs5 = IsPs5StripMode;
        bool showCardNames = _globalConfig.ConsoleStripShowCardNames;
        var (monW, monH, _) = GetCurrentMonitorLogicalMetrics();
        UpdatePs4RefreshGate();

        // 完全由「图标尺寸(48~160px) × 单页个数挡位(自动或 3~12) × 标题/名称字号」精确零误差推导框体长宽
        double autoFrac = IsQuadStripMode ? (monW < 1160 ? 0.92 : 0.45) : 1.0;
        _stripMetrics = ResponsiveLayout.ComputeConsoleStripMetrics(
            isPs5,
            monW,
            monH,
            _globalConfig.ConsoleStripIconSize,
            _globalConfig.ConsoleStripVisibleCount,
            showCardNames,
            autoWidthFraction: autoFrac,
            headerFontPx: _globalConfig.ConsoleStripHeaderFontSize,
            appNameFontPx: _globalConfig.ConsoleStripAppNameFontSize);

        if (!Fence.Collapsed)
        {
            double targetH = _stripMetrics.WindowHeight;
            double targetW = _stripMetrics.WindowWidth;
            if (Math.Abs(Height - targetH) > 0.5)
            {
                Height = targetH;
                _expandedHeight = targetH;
                Fence.Height = targetH;
            }
            if (Math.Abs(Width - targetW) > 0.5)
            {
                Width = targetW;
                Fence.Width = targetW;
            }
            // 若用户调大了图标或挡位导致横条向右超出主屏范围，自动优雅收回屏内绝不越界
            if (double.IsFinite(Left) && Left >= 0 && Left + Width > monW - 8)
            {
                Left = Math.Max(12, monW - Width - 16);
                Fence.Left = Left;
            }
        }
        else
        {
            _expandedHeight = _stripMetrics.WindowHeight;
            Fence.Height = _stripMetrics.WindowHeight;
            Fence.Width = _stripMetrics.WindowWidth;
        }

        // 关键：Margin.Bottom 必须设为 0！让卡片底部圆角永远拥有完整舒展空间，绝不被 WPF VerticalScrollBar=Disabled 反压削平！
        Ps4ItemsPanel.Margin = new Thickness(_stripMetrics.SidePad, _stripMetrics.TopPad, _stripMetrics.SidePad, 0);

        var dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        bool willScale = ResolveConsoleEffectMode() != "none";
        bool fillIcons = _globalConfig.ConsoleStripFillIcons;
        double targetRenderSide = fillIcons ? _stripMetrics.BaseCardWidth : _stripMetrics.IconSize;
        double extractPx = targetRenderSide * (willScale ? _stripMetrics.FocusScale : 1.0) * dpiScale;

        // 共享冻结圆角裁剪几何，让满幅游戏/应用封面 100% 沿大圆角贴边铺满且 0 额外内存分配
        var fullBleedClip = new RectangleGeometry(
            new Rect(0, 0, _stripMetrics.BaseCardWidth, _stripMetrics.BaseCardHeight),
            _stripMetrics.CardCornerRadius,
            _stripMetrics.CardCornerRadius);
        fullBleedClip.Freeze();
        double shapedIconSide = Math.Round(_stripMetrics.BaseCardWidth * (fillIcons ? 0.76 : (isPs5 ? 0.62 : 0.60)));

        var fontFam = FontStyleHelper.GetFontFamily(_globalConfig.FontPreset, preferLatinDigits: false);
        var labelWeight = FontStyleHelper.ResolvePrimaryWeight(_globalConfig.FontPreset, _globalConfig.FontClarityMode);

        static SolidColorBrush MakeFrozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        static LinearGradientBrush MakeGlowRing(Color c1, Color c2, Color c3)
        {
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            g.GradientStops.Add(new GradientStop(c1, 0.0));
            g.GradientStops.Add(new GradientStop(c2, 0.5));
            g.GradientStops.Add(new GradientStop(c3, 1.0));
            g.Freeze();
            return g;
        }

        if (isPs5)
        {
            if (palette.IsDark)
            {
                _ps4IdleCardBg = MakeFrozen(Color.FromArgb(118, 16, 22, 38));
                _ps4IdleCardBd = MakeFrozen(Color.FromArgb(58, 210, 226, 255));
                _ps4FocusCardBg = MakeFrozen(Color.FromArgb(182, 26, 38, 66));
                _ps4FocusCardBd = MakeFrozen(Color.FromArgb(140, 232, 244, 255));
                // 深色壁纸：高亮雪白冰蓝极光环，极具 PS5 辨识度
                _ps5OuterRingFocusBrush = MakeGlowRing(
                    Color.FromArgb(255, 255, 255, 255),
                    Color.FromArgb(255, 130, 200, 255),
                    Color.FromArgb(255, 255, 255, 255));
            }
            else
            {
                _ps4IdleCardBg = MakeFrozen(Color.FromArgb(96, 255, 255, 255));
                _ps4IdleCardBd = MakeFrozen(Color.FromArgb(148, 255, 255, 255));
                _ps4FocusCardBg = MakeFrozen(Color.FromArgb(205, 255, 255, 255));
                _ps4FocusCardBd = MakeFrozen(Color.FromArgb(235, 110, 165, 255));
                // 浅色/樱花壁纸：高对比冰晶蓝紫流光环（彻底解决纯白环融进浅壁纸不明显的问题！）
                _ps5OuterRingFocusBrush = MakeGlowRing(
                    Color.FromArgb(255, 74, 144, 255),
                    Color.FromArgb(255, 152, 116, 255),
                    Color.FromArgb(255, 68, 178, 255));
            }
        }
        else
        {
            if (palette.IsDark)
            {
                _ps4IdleCardBg = MakeFrozen(Color.FromArgb(108, 18, 24, 42));
                _ps4IdleCardBd = MakeFrozen(Color.FromArgb(88, 185, 206, 255));
                _ps4FocusCardBg = MakeFrozen(Color.FromArgb(178, 28, 42, 74));
                _ps4FocusCardBd = MakeGlowRing(
                    Color.FromArgb(255, 255, 255, 255),
                    Color.FromArgb(255, 125, 198, 255),
                    Color.FromArgb(255, 238, 248, 255));
                _ps5OuterRingFocusBrush = Brushes.Transparent;
            }
            else
            {
                _ps4IdleCardBg = MakeFrozen(Color.FromArgb(94, 255, 255, 255));
                _ps4IdleCardBd = MakeFrozen(Color.FromArgb(162, 255, 255, 255));
                _ps4FocusCardBg = MakeFrozen(Color.FromArgb(196, 255, 255, 255));
                _ps4FocusCardBd = MakeGlowRing(
                    Color.FromArgb(255, 68, 140, 255),
                    Color.FromArgb(255, 152, 114, 255),
                    Color.FromArgb(255, 64, 176, 255));
                _ps5OuterRingFocusBrush = Brushes.Transparent;
            }
        }

        var textBrush = MakeFrozen(palette.TextPrimary);
        var captionShadowColor = Color.FromArgb(
            FontStyleHelper.ResolveOutlineAlpha(_globalConfig.FontClarityMode, isDarkText: !palette.IsDark),
            palette.TextShadowColor.R, palette.TextShadowColor.G, palette.TextShadowColor.B);
        var shadowBrush = MakeFrozen(captionShadowColor);
        var pillFootBg = MakeFrozen(palette.IsDark ? Color.FromArgb(95, 8, 12, 24) : Color.FromArgb(108, 255, 255, 255));

        Ps4FloatingTitleText.FontFamily = fontFam;
        Ps4FloatingTitleText.FontSize = _stripMetrics.TitleFontSize;
        Ps4FloatingTitleText.FontWeight = labelWeight;
        Ps4FloatingTitleText.Foreground = textBrush;
        Ps4FloatingTitleText.TextAlignment = TextAlignment.Center;
        Ps4FloatingTitleShadow.FontFamily = fontFam;
        Ps4FloatingTitleShadow.FontSize = _stripMetrics.TitleFontSize;
        Ps4FloatingTitleShadow.FontWeight = labelWeight;
        Ps4FloatingTitleShadow.Foreground = shadowBrush;
        Ps4FloatingTitleShadow.TextAlignment = TextAlignment.Center;

        double halfGap = _stripMetrics.CardGap * 0.5;
        double outerRadius = _stripMetrics.CardCornerRadius + _stripMetrics.OuterRingPad;
        var origin = isPs5 ? new Point(0.5, 0.22) : new Point(0.5, 0.08);

        for (int idx = 0; idx < entries.Count; idx++)
        {
            var entry = entries[idx];
            var scaleTx = new ScaleTransform(1, 1);
            var moveTx = new TranslateTransform(0, 0);
            var txGroup = new TransformGroup();
            txGroup.Children.Add(scaleTx);
            txGroup.Children.Add(moveTx);

            ConsoleTileIconResult tileIcon = fillIcons
                ? IconHelper.GetConsoleTileIcon(entry.FullPath, _globalConfig.HideShortcutArrows, extractPx)
                : new ConsoleTileIconResult(IconHelper.GetIcon(entry.FullPath, _globalConfig.HideShortcutArrows, extractPx), false);
            bool isFullBleed = fillIcons && tileIcon.IsFullBleed;

            var innerCard = new Border
            {
                Width = _stripMetrics.BaseCardWidth,
                Height = _stripMetrics.BaseCardHeight,
                CornerRadius = new CornerRadius(_stripMetrics.CardCornerRadius),
                Background = isFullBleed ? Brushes.Transparent : _ps4IdleCardBg,
                BorderBrush = isFullBleed ? Brushes.Transparent : _ps4IdleCardBd,
                BorderThickness = new Thickness(isFullBleed ? 0.0 : (isPs5 ? 1.0 : 1.2)),
            };

            var img = new Image
            {
                Width = isFullBleed ? _stripMetrics.BaseCardWidth : shapedIconSide,
                Height = isFullBleed ? _stripMetrics.BaseCardHeight : shapedIconSide,
                Stretch = isFullBleed ? Stretch.UniformToFill : Stretch.Uniform,
                Source = tileIcon.Source,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            if (showCardNames)
            {
                var rootGrid = new Grid { Clip = isFullBleed ? fullBleedClip : null };
                if (isFullBleed)
                {
                    // 满幅封面作底图，底部叠半透明精致文件名脚条
                    rootGrid.Children.Add(img);
                    var foot = new Border
                    {
                        Background = pillFootBg,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Padding = new Thickness(5, 2, 5, 3),
                    };
                    foot.Child = new TextBlock
                    {
                        Text = entry.DisplayName,
                        FontFamily = fontFam,
                        FontSize = 11,
                        FontWeight = labelWeight,
                        Foreground = textBrush,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    rootGrid.Children.Add(foot);
                }
                else
                {
                    rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    img.Width = Math.Round(_stripMetrics.BaseCardWidth * 0.62);
                    img.Height = img.Width;
                    img.Margin = new Thickness(0, 5, 0, 2);
                    Grid.SetRow(img, 0);
                    rootGrid.Children.Add(img);

                    var foot = new Border
                    {
                        Background = pillFootBg,
                        CornerRadius = new CornerRadius(0, 0, Math.Max(6, _stripMetrics.CardCornerRadius - 2), Math.Max(6, _stripMetrics.CardCornerRadius - 2)),
                        Padding = new Thickness(5, 2, 5, 3),
                    };
                    foot.Child = new TextBlock
                    {
                        Text = entry.DisplayName,
                        FontFamily = fontFam,
                        FontSize = 11,
                        FontWeight = labelWeight,
                        Foreground = textBrush,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    Grid.SetRow(foot, 1);
                    rootGrid.Children.Add(foot);
                }
                innerCard.Child = rootGrid;
            }
            else
            {
                if (isFullBleed) img.Clip = fullBleedClip;
                innerCard.Child = img;
            }

            // 首卡左缘与末卡右缘去掉多余半间距，确保整卡宽度对齐精确到 1 像素、零半卡！
            double leftM = idx == 0 ? 0 : halfGap;
            double rightM = idx == entries.Count - 1 ? 0 : halfGap;

            var outerRing = new Border
            {
                Padding = new Thickness(_stripMetrics.OuterRingPad),
                Margin = new Thickness(leftM, 0, rightM, 0),
                CornerRadius = new CornerRadius(outerRadius),
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(_stripMetrics.OuterRingBorder),
                Cursor = Cursors.Hand,
                RenderTransformOrigin = origin,
                RenderTransform = txGroup,
                VerticalAlignment = VerticalAlignment.Top,
                Child = innerCard,
                Tag = entry,
            };

            var capturedEntry = entry;
            outerRing.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    LaunchEntry(capturedEntry);
                    e.Handled = true;
                    return;
                }
                _dragStartPoint = e.GetPosition(this);
                _dragCandidate = capturedEntry;
            };
            outerRing.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null) return;
                Vector diff = e.GetPosition(this) - _dragStartPoint;
                if (Math.Abs(diff.X) > 7 || Math.Abs(diff.Y) > 7)
                {
                    var dragged = _dragCandidate;
                    _dragCandidate = null;
                    StopPs4LoopImmediate();
                    var data = new DataObject("GlassDeskItem", dragged.FileName);
                    DragDrop.DoDragDrop(outerRing, data, DragDropEffects.Move);
                }
            };
            outerRing.MouseLeftButtonUp += (_, _) => _dragCandidate = null;
            outerRing.MouseRightButtonUp += (_, e) =>
            {
                // 每次按需实时构建（实时同步默认展示应用、新建分类、剪贴板粘贴状态），点击外部 0ms 秒关并释放
                var ctx = BuildItemContextMenu(capturedEntry);
                GlassSurface.OpenContextMenuReliably(this, outerRing, ctx, () => SyncAboveDesktopHost(Win32.FindDesktopHostWindow()));
                e.Handled = true;
            };

            _ps4Slots.Add(new ConsoleCardSlot
            {
                Entry = entry,
                OuterRing = outerRing,
                InnerCard = innerCard,
                IconImage = img,
                ScaleTx = scaleTx,
                MoveTx = moveTx,
                IsFullBleed = isFullBleed,
            });
            Ps4ItemsPanel.Children.Add(outerRing);
        }

        _ps4LayoutDirty = true;
        UpdateCardEdgeVisibility(0);

        // 若开启「默认显示第一个/指定应用名字」，在布局完成后立即优雅呈现首项或指定应用的标题与默认柔和聚焦
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsConsoleStripMode || _ps4Slots.Count == 0 || Fence.Collapsed) return;
            _ps4LayoutDirty = true;
            UpdateCardEdgeVisibility(Ps4Scroll.HorizontalOffset);
            if (_globalConfig.ConsoleStripDefaultFocusEnabled) EnsurePs4LoopStarted();
        }));
    }

    private void RefreshPs4LayoutCache()
    {
        _ps4LayoutDirty = false;
        for (int i = 0; i < _ps4Slots.Count; i++)
        {
            var c = _ps4Slots[i].OuterRing;
            double x = VisualTreeHelper.GetOffset(c).X;
            double w = c.ActualWidth > 1 ? c.ActualWidth : _stripMetrics.OuterCardWidth;
            _ps4Slots[i].CachedLeft = x;
            _ps4Slots[i].CachedCenterX = x + w * 0.5;
        }
    }

    private void Ps4Scroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsConsoleStripMode) return;
        double maxScroll = Ps4Scroll.ScrollableWidth;
        if (maxScroll <= 1) return;

        if (!_ps4ScrollAnimating)
        {
            _ps4CurrentScrollX = Ps4Scroll.HorizontalOffset;
            _ps4TargetScrollX = _ps4CurrentScrollX;
        }
        // 整卡吸附滚动：每次停稳后最左边与最右边均严格为完整卡片，页外卡片丝滑淡出绝无半截残影
        _ps4TargetScrollX = ComputePs4WheelScrollTarget(
            _ps4TargetScrollX,
            e.Delta,
            _stripMetrics.CardPitch,
            maxScroll,
            _ps4Slots.Count,
            GetEffectiveVisibleCardCount());
        _ps4ScrollAnimating = true;
        EnsurePs4LoopStarted();
        e.Handled = true;
    }

    private void Ps4Scroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsConsoleStripMode || _ps4Slots.Count == 0) return;
        Point inScroll = e.GetPosition(Ps4Scroll);
        // 过滤 Windows 窗口激活/重绘时的 0px 幽灵 MouseMove，彻底杜绝无意义唤醒
        if (_ps4PointerInside && Math.Abs(inScroll.X - _ps4PointerXInScroll) < 0.5) return;
        _ps4PointerInside = true;
        _ps4PointerXInScroll = inScroll.X;
        EnsurePs4LoopStarted();
    }

    private void Ps4Scroll_MouseLeave(object sender, MouseEventArgs e)
    {
        _ps4PointerInside = false;
        if (_ps4Slots.Count > 0 || _ps4LoopRunning)
        {
            EnsurePs4LoopStarted();
        }
    }

    private void EnsurePs4LoopStarted()
    {
        if (_ps4LoopRunning) return;
        long now = Stopwatch.GetTimestamp();
        _ps4LastStepTs = now;
        _ps4LastFrameGateTs = 0;
        _ps4LoopRunning = true;
        if (ResolveConsoleEffectMode() != "none") SetPs4BitmapQuality(fastLinear: true);
        CompositionTarget.Rendering += OnPs4Rendering;
    }

    private void StopPs4LoopImmediate()
    {
        if (_ps4LoopRunning)
        {
            CompositionTarget.Rendering -= OnPs4Rendering;
            _ps4LoopRunning = false;
        }
        SetPs4BitmapQuality(fastLinear: false);
        _ps4PointerInside = false;
        _ps4ScrollAnimating = false;
        _ps4LayoutDirty = true;
        _ps4LastZFocus = -1;
        _ps4ActiveCaptionIndex = -1;
        _floatTitleCurOpacity = 0;
        _floatTitlePosInitialized = false;
        if (Ps4FloatingTitleHost != null) Ps4FloatingTitleHost.Opacity = 0;

        bool isPs5 = IsPs5StripMode;
        foreach (var s in _ps4Slots)
        {
            s.CurrentScale = 1.0;
            s.CurrentShiftX = 0;
            s.CurrentLiftY = 0;
            s.ScaleTx.ScaleX = 1.0;
            s.ScaleTx.ScaleY = 1.0;
            s.MoveTx.X = 0;
            s.MoveTx.Y = 0;
            if (s.IsHighlighted)
            {
                s.IsHighlighted = false;
                if (!s.IsFullBleed)
                {
                    s.InnerCard.Background = _ps4IdleCardBg;
                    s.InnerCard.BorderBrush = _ps4IdleCardBd;
                    s.InnerCard.BorderThickness = new Thickness(isPs5 ? 1.0 : 1.2);
                }
                else
                {
                    s.InnerCard.BorderBrush = Brushes.Transparent;
                    s.InnerCard.BorderThickness = new Thickness(0);
                }
                if (isPs5) s.OuterRing.BorderBrush = Brushes.Transparent;
            }
            Panel.SetZIndex(s.OuterRing, 0);
        }
    }

    private void OnPs4Rendering(object? sender, EventArgs e)
    {
        if (!IsConsoleStripMode || Visibility != Visibility.Visible || Fence.Collapsed || _ps4Slots.Count == 0)
        {
            StopPs4LoopImmediate();
            return;
        }

        long nowTs = Stopwatch.GetTimestamp();
        if (_ps4FrameGateTicks > 0 && _ps4LastFrameGateTs != 0 && (nowTs - _ps4LastFrameGateTs) < _ps4FrameGateTicks)
        {
            return;
        }
        _ps4LastFrameGateTs = nowTs;

        double dt = (nowTs - _ps4LastStepTs) / (double)Stopwatch.Frequency;
        _ps4LastStepTs = nowTs;
        dt = Math.Clamp(dt, 0.002, 0.040);

        if (_ps4LayoutDirty) RefreshPs4LayoutCache();

        bool anyMoving = false;
        bool isPs5 = IsPs5StripMode;

        if (_ps4ScrollAnimating)
        {
            double maxScroll = Ps4Scroll.ScrollableWidth;
            _ps4TargetScrollX = Math.Clamp(_ps4TargetScrollX, 0, maxScroll);
            double scrollAlpha = 1.0 - Math.Exp(-15.0 * dt);
            _ps4CurrentScrollX += (_ps4TargetScrollX - _ps4CurrentScrollX) * scrollAlpha;
            if (Math.Abs(_ps4TargetScrollX - _ps4CurrentScrollX) > 0.45)
            {
                anyMoving = true;
            }
            else
            {
                _ps4CurrentScrollX = _ps4TargetScrollX;
                _ps4ScrollAnimating = false;
            }
            Ps4Scroll.ScrollToHorizontalOffset(_ps4CurrentScrollX);
        }

        int count = _ps4Slots.Count;
        Span<double> centers = count <= 64 ? stackalloc double[count] : new double[count];
        Span<double> tgtScales = count <= 64 ? stackalloc double[count] : new double[count];
        Span<double> tgtShiftX = count <= 64 ? stackalloc double[count] : new double[count];
        Span<double> tgtLiftY = count <= 64 ? stackalloc double[count] : new double[count];

        for (int i = 0; i < count; i++) centers[i] = _ps4Slots[i].CachedCenterX;

        double panelLeftMargin = Ps4ItemsPanel.Margin.Left;
        double curScrollX = Ps4Scroll.HorizontalOffset;
        UpdateCardEdgeVisibility(curScrollX);

        double pointerInPanel = _ps4PointerXInScroll + curScrollX - panelLeftMargin;
        bool menuOpen = IsAnyContextMenuOpen();
        bool activePointer = _ps4PointerInside && !menuOpen;
        string effectMode = ResolveConsoleEffectMode();
        double outerW = _stripMetrics.OuterCardWidth;
        int focusIdx = -1;

        // 严格限定悬停仅在当前页真实存在的卡片横向覆盖区内生效；
        // 当卡片数量较少、鼠标停在右侧/左侧大片空白区时，绝不硬吸附并误放大最后一张卡片！
        int visCount = GetEffectiveVisibleCardCount();
        double pitch = Math.Max(40.0, _stripMetrics.CardPitch);
        int visStart = Math.Clamp((int)Math.Floor(curScrollX / pitch + 0.25), 0, Math.Max(0, count - 1));
        int visEnd = Math.Clamp(visStart + visCount - 1, visStart, Math.Max(0, count - 1));
        double hitPad = Math.Max(outerW * 0.56, pitch * 0.54);
        bool pointerOnCards = activePointer
            && count > 0
            && pointerInPanel >= centers[visStart] - hitPad
            && pointerInPanel <= centers[visEnd] + hitPad;
        bool useDefaultFocus = !pointerOnCards && _globalConfig.ConsoleStripDefaultFocusEnabled && !menuOpen;

        if (pointerOnCards)
        {
            if (effectMode == "native")
            {
                ComputeConsoleNativeTargets(
                    centers,
                    pointerInPanel,
                    outerW,
                    _stripMetrics.FocusScale,
                    active: true,
                    isPs5: isPs5,
                    tgtScales,
                    tgtShiftX,
                    tgtLiftY,
                    out focusIdx);
            }
            else if (effectMode == "wave")
            {
                ComputeConsoleWaveTargets(
                    centers,
                    pointerInPanel,
                    outerW,
                    _stripMetrics.CardPitch,
                    _stripMetrics.FocusScale,
                    active: true,
                    tgtScales,
                    tgtShiftX,
                    tgtLiftY,
                    out focusIdx);
            }
            else
            {
                for (int i = 0; i < count; i++) { tgtScales[i] = 1.0; tgtShiftX[i] = 0; tgtLiftY[i] = 0; }
                double bestD = double.MaxValue;
                for (int i = visStart; i <= visEnd; i++)
                {
                    double d = Math.Abs(centers[i] - pointerInPanel);
                    if (d < bestD) { bestD = d; focusIdx = i; }
                }
                if (bestD > hitPad) focusIdx = -1;
            }
        }
        else if (useDefaultFocus)
        {
            // 静置默认聚焦态（或鼠标停在空白处时）：优雅回到首项/指定应用，不再误放大末尾项
            for (int i = 0; i < count; i++) { tgtScales[i] = 1.0; tgtShiftX[i] = 0; tgtLiftY[i] = 0; }
            focusIdx = ResolveDefaultFocusIndex(curScrollX);
            if (focusIdx >= 0 && effectMode != "none")
            {
                // 静置默认选中态也保持醒目主角气场（1.24x）+ 零重叠让位，一眼区分当前选中应用
                ApplyNativeTargetsForIndex(focusIdx, outerW, Math.Min(1.24, _stripMetrics.FocusScale), isPs5, tgtScales, tgtShiftX, tgtLiftY);
            }
        }
        else
        {
            for (int i = 0; i < count; i++) { tgtScales[i] = 1.0; tgtShiftX[i] = 0; tgtLiftY[i] = 0; }
        }

        double speed = pointerOnCards ? 24.0 : 18.0;
        double alpha = 1.0 - Math.Exp(-speed * dt);
        bool hasFocusVisual = (pointerOnCards || useDefaultFocus) && focusIdx >= 0;

        for (int i = 0; i < count; i++)
        {
            var s = _ps4Slots[i];
            s.CurrentScale += (tgtScales[i] - s.CurrentScale) * alpha;
            s.CurrentShiftX += (tgtShiftX[i] - s.CurrentShiftX) * alpha;
            s.CurrentLiftY += (tgtLiftY[i] - s.CurrentLiftY) * alpha;

            if (Math.Abs(tgtScales[i] - s.CurrentScale) > 0.0012
                || Math.Abs(tgtShiftX[i] - s.CurrentShiftX) > 0.05
                || Math.Abs(tgtLiftY[i] - s.CurrentLiftY) > 0.05)
            {
                anyMoving = true;
            }
            else
            {
                s.CurrentScale = tgtScales[i];
                s.CurrentShiftX = tgtShiftX[i];
                s.CurrentLiftY = tgtLiftY[i];
            }

            if (Math.Abs(s.ScaleTx.ScaleX - s.CurrentScale) > 0.0005)
            {
                s.ScaleTx.ScaleX = s.CurrentScale;
                s.ScaleTx.ScaleY = s.CurrentScale;
            }
            if (Math.Abs(s.MoveTx.X - s.CurrentShiftX) > 0.04) s.MoveTx.X = s.CurrentShiftX;
            if (Math.Abs(s.MoveTx.Y - s.CurrentLiftY) > 0.04) s.MoveTx.Y = s.CurrentLiftY;

            bool shouldHighlight = hasFocusVisual && i == focusIdx;
            if (s.IsHighlighted != shouldHighlight)
            {
                s.IsHighlighted = shouldHighlight;
                if (!s.IsFullBleed)
                {
                    s.InnerCard.Background = shouldHighlight ? _ps4FocusCardBg : _ps4IdleCardBg;
                    s.InnerCard.BorderBrush = shouldHighlight ? _ps4FocusCardBd : _ps4IdleCardBd;
                    if (!isPs5) s.InnerCard.BorderThickness = new Thickness(shouldHighlight ? 2.0 : 1.2);
                }
                else if (!isPs5)
                {
                    // PS4 满幅封面在聚焦时亮起一圈紧贴大圆角的 3px 高对比流光细边，平时 0 边框纯封面
                    s.InnerCard.BorderBrush = shouldHighlight ? _ps4FocusCardBd : Brushes.Transparent;
                    s.InnerCard.BorderThickness = new Thickness(shouldHighlight ? 3.0 : 0.0);
                }
                if (isPs5)
                {
                    s.OuterRing.BorderBrush = shouldHighlight ? _ps5OuterRingFocusBrush : Brushes.Transparent;
                }
            }
        }

        int newZFocus = (hasFocusVisual && effectMode != "none") ? focusIdx : -1;
        if (newZFocus != _ps4LastZFocus)
        {
            if (_ps4LastZFocus >= 0 && _ps4LastZFocus < count)
                Panel.SetZIndex(_ps4Slots[_ps4LastZFocus].OuterRing, 0);
            if (newZFocus >= 0 && newZFocus < count)
                Panel.SetZIndex(_ps4Slots[newZFocus].OuterRing, 10);
            _ps4LastZFocus = newZFocus;
        }

        // 更新卡片正下方专属净空带的完整标题（悬停跟手、静置按开关显示首项/指定应用名）
        UpdateFloatingTitleFrame(hasFocusVisual, focusIdx, dt, ref anyMoving);
        // 同步刷新页内聚光灯微退透明度（确保新切中的主角瞬间满亮 1.0，其余邻卡柔化至 0.84）
        UpdateCardEdgeVisibility(curScrollX, hasFocusVisual ? focusIdx : -1);

        // 只要滚轮与全部过渡全部到位，即便处于默认聚焦或鼠标停在卡片上也立即退订并恢复 HighQuality 极致锐利（CPU 归 0.00%）
        if (!_ps4ScrollAnimating && !anyMoving)
        {
            CompositionTarget.Rendering -= OnPs4Rendering;
            _ps4LoopRunning = false;
            SetPs4BitmapQuality(fastLinear: false);
        }
    }

    private void UpdateFloatingTitleFrame(bool showTitle, int focusIdx, double dt, ref bool anyMoving)
    {
        double targetOpacity = (showTitle && focusIdx >= 0 && focusIdx < _ps4Slots.Count) ? 1.0 : 0.0;
        if (targetOpacity > 0.5 && focusIdx >= 0)
        {
            string title = _ps4Slots[focusIdx].Entry.DisplayName;
            if (!string.Equals(_floatTitleTextCache, title, StringComparison.Ordinal))
            {
                _floatTitleTextCache = title;
                _ps4ActiveCaptionIndex = focusIdx;
                Ps4FloatingTitleText.Text = title;
                Ps4FloatingTitleShadow.Text = title;
                Ps4FloatingTitleHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }

            var slot = _ps4Slots[focusIdx];
            double outerW = slot.OuterRing.ActualWidth > 1 ? slot.OuterRing.ActualWidth : _stripMetrics.OuterCardWidth;
            double outerH = slot.OuterRing.ActualHeight > 1 ? slot.OuterRing.ActualHeight : _stripMetrics.OuterCardHeight;
            double originY = IsPs5StripMode ? 0.22 : 0.08;

            double scaledW = outerW * slot.CurrentScale;
            double scaledH = outerH * slot.CurrentScale;
            double centerInVp = Ps4ItemsPanel.Margin.Left + slot.CachedCenterX + slot.CurrentShiftX - Ps4Scroll.HorizontalOffset;
            double focusLeft = centerInVp - scaledW * 0.5;
            double focusRight = centerInVp + scaledW * 0.5;
            double topInVp = Ps4ItemsPanel.Margin.Top + slot.CurrentLiftY - (scaledH - outerH) * originY;
            double focusBottom = topInVp + scaledH;

            double vpW = Ps4StripHost.ActualWidth > 10 ? Ps4StripHost.ActualWidth : Width;
            double vpH = Ps4StripHost.ActualHeight > 10 ? Ps4StripHost.ActualHeight : Math.Max(100, Height - _stripMetrics.HeaderHeight);
            // 使用真实测量宽度（不再人为硬撑 80px 下限），确保短名如 Steam / QQ 100% 精准落在卡片几何正中央下方！
            double desiredW = Math.Max(Ps4FloatingTitleHost.DesiredSize.Width, 16.0);
            double desiredH = Math.Max(Ps4FloatingTitleHost.DesiredSize.Height, _stripMetrics.TitleFontSize + 6.0);

            var (tgtX, tgtY, maxW) = ComputeFloatingTitlePosition(
                focusLeft, focusRight, focusBottom, vpW, vpH, desiredW, desiredH, _stripMetrics.CardGap);

            if (Math.Abs(Ps4FloatingTitleText.MaxWidth - maxW) > 1.0)
            {
                Ps4FloatingTitleText.MaxWidth = maxW;
                Ps4FloatingTitleShadow.MaxWidth = maxW;
            }

            if (!_floatTitlePosInitialized)
            {
                _floatTitleCurX = tgtX;
                _floatTitleCurY = tgtY;
                _floatTitlePosInitialized = true;
            }
            else
            {
                double moveAlpha = 1.0 - Math.Exp(-22.0 * dt);
                _floatTitleCurX += (tgtX - _floatTitleCurX) * moveAlpha;
                _floatTitleCurY += (tgtY - _floatTitleCurY) * moveAlpha;
                if (Math.Abs(tgtX - _floatTitleCurX) > 0.4 || Math.Abs(tgtY - _floatTitleCurY) > 0.4)
                {
                    anyMoving = true;
                }
                else
                {
                    _floatTitleCurX = tgtX;
                    _floatTitleCurY = tgtY;
                }
            }
            Ps4FloatingTitleTx.X = Math.Round(_floatTitleCurX, 1);
            Ps4FloatingTitleTx.Y = Math.Round(_floatTitleCurY, 1);
        }

        double opAlpha = 1.0 - Math.Exp(-(targetOpacity > 0.5 ? 20.0 : 14.0) * dt);
        _floatTitleCurOpacity += (targetOpacity - _floatTitleCurOpacity) * opAlpha;
        if (Math.Abs(targetOpacity - _floatTitleCurOpacity) > 0.015)
        {
            anyMoving = true;
        }
        else
        {
            _floatTitleCurOpacity = targetOpacity;
            if (targetOpacity < 0.01) _floatTitlePosInitialized = false;
        }
        Ps4FloatingTitleHost.Opacity = _floatTitleCurOpacity;
    }
}

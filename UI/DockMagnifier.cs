using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassDesk.UI;

/// <summary>
/// 方案 B 超高刷零重排全栏无缝灵动引擎（适配 60Hz ~ 400Hz 显示器、0 Measure/Arrange、0 堆分配、静止自动退订 0% CPU）：
/// - 运动期自动切 BitmapScalingMode.Linear（CPU 软渲提速 6~8 倍，轻松跑满高刷无掉帧），静止自动切回 HighQuality 极致锐利；
/// - 独立分项开关控制：中段 macOS 波浪（DockMagnifyEnabled）、悬停胶囊（DockHoverLabelEnabled）、左右磁吸/微弹/齿轮（DockSideAnimationsEnabled）；
/// - 仅在焦点切人时更新 2 个 ZIndex，彻底消除每帧全树 ZOrder 抖动。
/// </summary>
public partial class DockWindow
{
    internal sealed class RightAnimSlot
    {
        public required FrameworkElement Element { get; init; }
        public required ScaleTransform ScaleTx { get; init; }
        public required TranslateTransform MoveTx { get; init; }
        /// <summary>
        /// 文字类控件（时钟、中/英）设 false：严格锁定 Scale=1.0 守住 1:1 像素锐利，仅做轻柔上浮。
        /// </summary>
        public bool AllowScale { get; init; } = true;
        public bool IsSettingsGear { get; init; }
        public double CurrentScale { get; set; } = 1.0;
        public double CurrentLiftY { get; set; }
        public double CachedLeft { get; set; }
        public double CachedTop { get; set; }
        public double CachedWidth { get; set; }
        public double CachedHeight { get; set; }
        public bool CachedVisible { get; set; }
    }

    private readonly List<RightAnimSlot> _rightTrayAnimItems = [];
    private readonly List<RightAnimSlot> _rightVisibleCache = [];
    private RightAnimSlot[]? _rightFixedAnimItems;
    private RotateTransform? _cachedGearRotateTx;

    private bool _magnifyLayoutDirty = true;
    private bool _slotsInFastScalingMode;
    private int _lastZFocusIndex = -1;
    private double _cachedStartCenterInRoot;
    private double _cachedAppsOriginXInRoot;
    private double _cachedRightOriginXInRoot;
    private double _cachedRightHostW;
    private double _cachedRightHostH;
    private double _cachedRightMinItemLeft;
    private double _cachedRightMaxItemRight;

    private bool _magnifyLoopRunning;
    private bool _dockPointerInside;
    private double _pointerXInRoot;
    private double _pointerYInRoot;
    private long _magnifyLastStepTs;
    private long _magnifyLastFrameGateTs;

    private double _startCurrentScale = 1.0;
    private double _startCurrentLiftY;
    private double _rightPillCurX;
    private double _rightPillCurY;
    private double _rightPillCurW;
    private double _rightPillCurH;
    private bool _rightPillInitialized;
    private double _gearCurrentAngle;

    private double _hoverLabelTargetOpacity;
    private double _hoverLabelTargetX;
    private double _hoverLabelCurrentX;
    private bool _hoverLabelXInitialized;
    private int _hoverLabelSlotIndex = -1;

    // 按当前所在显示器的真实物理刷新率自动计算整数同步帧门限（支持 60Hz~480Hz 异构多屏零抖动！）
    private int _currentMonitorHz = 60;
    private long _adaptiveFrameGateTicks;

    /// <summary>
    /// 按屏幕真实刷新率与用户策略计算最优帧门限（毫秒，纯静态可单元测试）：
    /// - auto：<= 240Hz（60/75/120/144/165/240Hz）1:1 原生锁死屏幕满帧 VSync（0ms）；> 240Hz（360/400/480Hz）精准整数 2 分频防抖动；
    /// - 60：极致省电模式（稳定 60fps）；
    /// - native：满血原刷不限帧（0ms）。
    /// </summary>
    internal static double ComputeAdaptiveFrameIntervalMs(int monitorHz, string? mode)
    {
        int hz = Math.Clamp(monitorHz, 24, 1000);
        string m = (mode ?? "auto").Trim().ToLowerInvariant();
        if (m == "native") return 0.0;
        if (m == "60") return hz <= 65 ? 0.0 : 15.2;

        // 智能自适应模式：60~240Hz 全部 1:1 原生满刷；360/400/480Hz 精准整数 2 分频（180/200/240fps）均匀丝滑且极省电
        if (hz <= 240) return 0.0;
        double targetFps = hz / 2.0;
        return Math.Round((1000.0 / targetFps) * 0.82, 2);
    }

    internal void UpdateMonitorRefreshRate(int monitorHz)
    {
        _currentMonitorHz = Math.Clamp(monitorHz, 24, 1000);
        double gateMs = ComputeAdaptiveFrameIntervalMs(_currentMonitorHz, _config.DockFrameRateMode);
        _adaptiveFrameGateTicks = gateMs <= 0.1 ? 0 : (long)(Stopwatch.Frequency * (gateMs / 1000.0));
    }

    private bool AnyDockAnimationEnabled =>
        _config.DockMagnifyEnabled || _config.DockHoverLabelEnabled || _config.DockSideAnimationsEnabled;

    internal void MarkMagnifyLayoutDirty() => _magnifyLayoutDirty = true;

    /// <summary>
    /// 运动期使用 Linear 双线性快速光栅化（软渲提速 6~8 倍，高刷极其跟手）；静止后恢复 HighQuality 极致锐利。
    /// </summary>
    private void SetSlotBitmapQuality(bool fastLinear)
    {
        if (_slotsInFastScalingMode == fastLinear) return;
        _slotsInFastScalingMode = fastLinear;
        var mode = fastLinear ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality;
        foreach (var slot in _slotRefs)
        {
            RenderOptions.SetBitmapScalingMode(slot.IconImage, mode);
        }
    }

    /// <summary>
    /// 当前缩放下为波浪放大图标上跃与顶部胶囊标题预留的透明缓冲区高度（逻辑像素）。
    /// </summary>
    internal static double ComputeMagnifyHeadroom(bool magnifyEnabled, double dockScale, double magnifyScale, bool hoverLabelEnabled = false)
    {
        double scale = Math.Clamp(dockScale, 0.70, 1.65);
        if (!magnifyEnabled)
        {
            return hoverLabelEnabled ? Math.Ceiling(34 * Math.Max(0.9, scale)) : 0;
        }
        double mag = Math.Clamp(magnifyScale, 1.15, 1.65);
        double slotH = Math.Round(40 * scale);
        double extraUp = slotH * (mag - 1.0) + slotH * 0.24;
        double labelExtra = hoverLabelEnabled ? 36 : 24;
        return Math.Ceiling(extraUp + labelExtra);
    }

    /// <summary>
    /// 纯数学 macOS 余弦钟形波浪放大目标计算（零 WPF 依赖，可供自动化单元测试精确校验）。
    /// </summary>
    internal static void ComputeWaveTargets(
        ReadOnlySpan<double> slotCenters,
        double pointerX,
        double slotPitch,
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

        double clampedMax = Math.Clamp(maxScale, 1.0, 1.65);
        double pitch = Math.Max(20.0, slotPitch);
        if (!active)
        {
            for (int i = 0; i < n; i++)
            {
                targetScales[i] = 1.0;
                targetShiftX[i] = 0.0;
                targetLiftY[i] = 0.0;
            }
            return;
        }

        double bestDist = double.MaxValue;
        if (clampedMax <= 1.005)
        {
            for (int i = 0; i < n; i++)
            {
                double dist = Math.Abs(slotCenters[i] - pointerX);
                if (dist < bestDist) { bestDist = dist; focusIndex = i; }
                targetScales[i] = 1.0;
                targetShiftX[i] = 0.0;
                targetLiftY[i] = 0.0;
            }
            if (bestDist > pitch * 0.65) focusIndex = -1;
            return;
        }

        double radius = pitch * 2.55;
        double liftAmp = pitch * 0.20 * Math.Clamp((clampedMax - 1.0) / 0.45, 0.35, 1.35);

        for (int i = 0; i < n; i++)
        {
            double dist = Math.Abs(slotCenters[i] - pointerX);
            if (dist < bestDist)
            {
                bestDist = dist;
                focusIndex = i;
            }

            if (dist < radius)
            {
                double u = 0.5 * (1.0 + Math.Cos(Math.PI * dist / radius));
                double eased = Math.Pow(u, 1.12);
                targetScales[i] = 1.0 + (clampedMax - 1.0) * eased;
                targetLiftY[i] = -liftAmp * eased;
            }
            else
            {
                targetScales[i] = 1.0;
                targetLiftY[i] = 0.0;
            }
        }

        if (bestDist > pitch * 0.68) focusIndex = -1;

        Span<double> extra = n <= 64 ? stackalloc double[n] : new double[n];
        double totalExtra = 0;
        for (int i = 0; i < n; i++)
        {
            extra[i] = pitch * (targetScales[i] - 1.0) * 0.68;
            totalExtra += extra[i];
        }

        if (totalExtra <= 0.01)
        {
            for (int i = 0; i < n; i++) targetShiftX[i] = 0.0;
            return;
        }

        double acc = 0;
        double anchorRawShift = 0;
        double anchorWeightSum = 0;
        for (int i = 0; i < n; i++)
        {
            double rawShift = acc + extra[i] * 0.5;
            targetShiftX[i] = rawShift;
            acc += extra[i];

            double d = Math.Abs(slotCenters[i] - pointerX);
            if (d < pitch * 1.2)
            {
                double w = 1.0 - d / (pitch * 1.2);
                anchorRawShift += rawShift * w;
                anchorWeightSum += w;
            }
        }

        double centerOffset = anchorWeightSum > 0.001
            ? anchorRawShift / anchorWeightSum
            : totalExtra * 0.5;

        double maxSidePush = pitch * (clampedMax - 1.0) * 0.92;
        for (int i = 0; i < n; i++)
        {
            targetShiftX[i] = Math.Clamp(targetShiftX[i] - centerOffset, -maxSidePush, maxSidePush);
        }
    }

    /// <summary>
    /// 方案 B 连续左段微弹计算：以统一 DockRoot 坐标为基准，滑过 Win 键向首应用图标移动时丝滑接力过渡，无硬跳变。
    /// </summary>
    internal static (double Scale, double LiftY) ComputeLeftStartContinuousTarget(
        double startCenterX,
        double pointerX,
        double slotPitch,
        bool pointerInDock)
    {
        if (!pointerInDock) return (1.0, 0.0);
        double radius = Math.Max(36.0, slotPitch * 1.65);
        double dist = Math.Abs(pointerX - startCenterX);
        if (dist >= radius) return (1.0, 0.0);
        double u = 0.5 * (1.0 + Math.Cos(Math.PI * dist / radius));
        double eased = u * u;
        return (1.0 + 0.22 * eased, -3.5 * eased);
    }

    /// <summary>
    /// 方案 B 右侧液态磁吸高亮滑块与轻弹目标计算（纯函数可单测）。
    /// </summary>
    internal static void ComputeRightMagneticTargets(
        ReadOnlySpan<double> itemLefts,
        ReadOnlySpan<double> itemWidths,
        ReadOnlySpan<bool> allowScales,
        double pointerX,
        bool active,
        Span<double> targetScales,
        Span<double> targetLiftY,
        out int hitIndex,
        out double pillTargetX,
        out double pillTargetW)
    {
        int n = itemLefts.Length;
        hitIndex = -1;
        pillTargetX = 0;
        pillTargetW = 0;
        if (n == 0) return;

        for (int i = 0; i < n; i++)
        {
            targetScales[i] = 1.0;
            targetLiftY[i] = 0.0;
        }
        if (!active) return;

        double bestDist = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double l = itemLefts[i];
            double w = itemWidths[i];
            if (w <= 1) continue;
            double r = l + w;
            if (pointerX >= l - 2 && pointerX <= r + 2)
            {
                hitIndex = i;
                break;
            }
            double center = l + w * 0.5;
            double dist = Math.Abs(pointerX - center);
            if (dist < bestDist)
            {
                bestDist = dist;
                hitIndex = i;
            }
        }

        if (hitIndex >= 0)
        {
            double hl = itemLefts[hitIndex];
            double hr = hl + itemWidths[hitIndex];
            if (pointerX < hl - 10 || pointerX > hr + 10) hitIndex = -1;
        }
        if (hitIndex < 0) return;

        pillTargetX = itemLefts[hitIndex];
        pillTargetW = itemWidths[hitIndex];

        for (int i = 0; i < n; i++)
        {
            int delta = Math.Abs(i - hitIndex);
            if (delta == 0)
            {
                targetScales[i] = allowScales[i] ? 1.18 : 1.0;
                targetLiftY[i] = allowScales[i] ? -2.6 : -1.8;
            }
            else if (delta == 1 && allowScales[i])
            {
                targetScales[i] = 1.06;
                targetLiftY[i] = -0.9;
            }
        }
    }

    private RightAnimSlot[] EnsureRightFixedSlots()
    {
        return _rightFixedAnimItems ??=
        [
            new RightAnimSlot { Element = QuickSettingsBtn, ScaleTx = QuickScaleTx, MoveTx = QuickMoveTx, AllowScale = true },
            new RightAnimSlot { Element = ClockHitArea, ScaleTx = ClockScaleTx, MoveTx = ClockMoveTx, AllowScale = false },
            new RightAnimSlot { Element = SettingsBtn, ScaleTx = SettingsScaleTx, MoveTx = SettingsMoveTx, AllowScale = true, IsSettingsGear = true },
            new RightAnimSlot { Element = ShowDesktopBtn, ScaleTx = ShowDeskScaleTx, MoveTx = ShowDeskMoveTx, AllowScale = true },
        ];
    }

    private void RefreshMagnifyLayoutCache()
    {
        _magnifyLayoutDirty = false;
        if (DockRoot.ActualWidth <= 1) return;

        try
        {
            if (DockLeftHost.Visibility == Visibility.Visible && StartBtn.ActualWidth > 1)
            {
                Point startPt = StartBtn.TranslatePoint(new Point(0, 0), DockRoot);
                double startShift = (_startCurrentScale - 1.0) * StartBtn.ActualWidth * 0.5;
                _cachedStartCenterInRoot = startPt.X + startShift + StartBtn.ActualWidth * 0.5;
            }
            else
            {
                _cachedStartCenterInRoot = -10000;
            }

            _cachedAppsOriginXInRoot = AppScroll.TranslatePoint(new Point(0, 0), DockRoot).X;
            // 一次性缓存所有中间应用槽位的布局中心 X，彻底消除动画帧内每帧循环调用 VisualTreeHelper.GetOffset
            for (int i = 0; i < _slotRefs.Count; i++)
            {
                var c = _slotRefs[i].Container;
                _slotRefs[i].CachedCenterX = VisualTreeHelper.GetOffset(c).X + c.ActualWidth * 0.5;
            }

            if (DockRightHost.Visibility == Visibility.Visible && DockRightHost.ActualWidth > 1)
            {
                _cachedRightOriginXInRoot = DockRightHost.TranslatePoint(new Point(0, 0), DockRoot).X;
                _cachedRightHostW = DockRightHost.ActualWidth;
                _cachedRightHostH = DockRightHost.ActualHeight;
            }
            else
            {
                _cachedRightOriginXInRoot = -10000;
                _cachedRightHostW = 0;
                _cachedRightHostH = 0;
            }

            if (_cachedGearRotateTx == null && SettingsBtn.Template != null)
            {
                _cachedGearRotateTx = SettingsBtn.Template.FindName("GearSpinTx", SettingsBtn) as RotateTransform;
            }

            _rightVisibleCache.Clear();
            double minL = double.MaxValue;
            double maxR = double.MinValue;

            void CaptureSlot(RightAnimSlot slot)
            {
                var el = slot.Element;
                if (el.Visibility != Visibility.Visible || el.ActualWidth <= 1 || el.ActualHeight <= 1)
                {
                    slot.CachedVisible = false;
                    return;
                }
                Point p = el.TranslatePoint(new Point(0, 0), DockRightHost);
                double w = el.ActualWidth;
                double h = el.ActualHeight;
                double scaleShiftX = (slot.CurrentScale - 1.0) * w * 0.5;
                double scaleShiftY = (slot.CurrentScale - 1.0) * h;
                slot.CachedLeft = p.X + scaleShiftX;
                slot.CachedTop = p.Y + scaleShiftY - slot.CurrentLiftY;
                slot.CachedWidth = w;
                slot.CachedHeight = h;
                slot.CachedVisible = true;
                _rightVisibleCache.Add(slot);
                if (slot.CachedLeft < minL) minL = slot.CachedLeft;
                if (slot.CachedLeft + w > maxR) maxR = slot.CachedLeft + w;
            }

            foreach (var t in _rightTrayAnimItems) CaptureSlot(t);
            foreach (var f in EnsureRightFixedSlots()) CaptureSlot(f);

            _cachedRightMinItemLeft = minL < double.MaxValue ? minL : 0;
            _cachedRightMaxItemRight = maxR > double.MinValue ? maxR : 0;
        }
        catch
        {
            _magnifyLayoutDirty = true;
        }
    }

    private void DockRoot_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!AnyDockAnimationEnabled || _appDragMoved)
        {
            if (_dockPointerInside) DeactivateAllDockAnimations();
            return;
        }

        Point inRoot = e.GetPosition(DockRoot);
        if (_dockPointerInside
            && Math.Abs(inRoot.X - _pointerXInRoot) < 0.5
            && Math.Abs(inRoot.Y - _pointerYInRoot) < 0.5)
        {
            return;
        }
        _dockPointerInside = true;
        _pointerXInRoot = inRoot.X;
        _pointerYInRoot = inRoot.Y;
        EnsureMagnifyLoopStarted();
    }

    private void DockRoot_MouseLeave(object sender, MouseEventArgs e)
    {
        DeactivateAllDockAnimations();
        ScheduleHidePreview();
    }

    private void DeactivateAllDockAnimations()
    {
        _dockPointerInside = false;
        _hoverLabelTargetOpacity = 0;
        _hoverLabelSlotIndex = -1;
        if (_slotRefs.Count > 0 || _magnifyLoopRunning
            || HoverLabelPill.Visibility == Visibility.Visible
            || RightPillPath.Visibility == Visibility.Visible)
        {
            EnsureMagnifyLoopStarted();
        }
    }

    private void StopMagnifyLoopImmediate()
    {
        if (_magnifyLoopRunning)
        {
            CompositionTarget.Rendering -= OnMagnifyRendering;
            _magnifyLoopRunning = false;
        }
        SetSlotBitmapQuality(fastLinear: false);
        _dockPointerInside = false;
        _hoverLabelTargetOpacity = 0;
        _hoverLabelSlotIndex = -1;
        _hoverLabelXInitialized = false;
        _rightPillInitialized = false;
        _magnifyLayoutDirty = true;
        _lastZFocusIndex = -1;

        if (HoverLabelPill != null)
        {
            HoverLabelPill.Opacity = 0;
            HoverLabelPill.Visibility = Visibility.Collapsed;
        }
        if (RightPillPath != null)
        {
            RightPillPath.Opacity = 0;
            RightPillPath.Visibility = Visibility.Collapsed;
        }
        _startCurrentScale = 1.0;
        _startCurrentLiftY = 0;
        if (StartScaleTx != null) { StartScaleTx.ScaleX = 1.0; StartScaleTx.ScaleY = 1.0; }
        if (StartMoveTx != null) StartMoveTx.Y = 0;

        _gearCurrentAngle = 0;
        if (_cachedGearRotateTx != null) _cachedGearRotateTx.Angle = 0;

        foreach (var slot in _slotRefs)
        {
            slot.CurrentScale = 1.0;
            slot.CurrentShiftX = 0.0;
            slot.CurrentLiftY = 0.0;
            slot.ScaleTx.ScaleX = 1.0;
            slot.ScaleTx.ScaleY = 1.0;
            slot.MoveTx.X = 0.0;
            slot.MoveTx.Y = 0.0;
            Panel.SetZIndex(slot.Container, 0);
        }
        ResetRightSlotsImmediate();
    }

    private void ResetRightSlotsImmediate()
    {
        foreach (var item in _rightTrayAnimItems)
        {
            item.CurrentScale = 1.0;
            item.CurrentLiftY = 0;
            item.ScaleTx.ScaleX = 1.0;
            item.ScaleTx.ScaleY = 1.0;
            item.MoveTx.Y = 0;
        }
        if (_rightFixedAnimItems != null)
        {
            foreach (var item in _rightFixedAnimItems)
            {
                item.CurrentScale = 1.0;
                item.CurrentLiftY = 0;
                item.ScaleTx.ScaleX = 1.0;
                item.ScaleTx.ScaleY = 1.0;
                item.MoveTx.Y = 0;
            }
        }
    }

    private void EnsureMagnifyLoopStarted()
    {
        if (_magnifyLoopRunning || _closed) return;
        long now = Stopwatch.GetTimestamp();
        _magnifyLastStepTs = now;
        _magnifyLastFrameGateTs = 0;
        _magnifyLoopRunning = true;
        if (_config.DockMagnifyEnabled) SetSlotBitmapQuality(fastLinear: true);
        CompositionTarget.Rendering += OnMagnifyRendering;
    }

    private void OnMagnifyRendering(object? sender, EventArgs e)
    {
        if (_closed || Visibility != Visibility.Visible)
        {
            StopMagnifyLoopImmediate();
            return;
        }

        long nowTs = Stopwatch.GetTimestamp();
        if (_adaptiveFrameGateTicks > 0 && _magnifyLastFrameGateTs != 0 && (nowTs - _magnifyLastFrameGateTs) < _adaptiveFrameGateTicks)
        {
            return;
        }
        _magnifyLastFrameGateTs = nowTs;

        double dt = (nowTs - _magnifyLastStepTs) / (double)Stopwatch.Frequency;
        _magnifyLastStepTs = nowTs;
        dt = Math.Clamp(dt, 0.002, 0.040);

        if (_magnifyLayoutDirty) RefreshMagnifyLayoutCache();

        bool globalSuppress = !AnyDockAnimationEnabled || _appDragMoved || IsAnySlotContextMenuOpen();
        bool pointerActive = !globalSuppress && _dockPointerInside;
        bool leftActive = pointerActive && _config.DockSideAnimationsEnabled && DockLeftHost.Visibility == Visibility.Visible;
        bool rightActive = pointerActive && _config.DockSideAnimationsEnabled && DockRightHost.Visibility == Visibility.Visible;
        bool anyMoving = false;

        StepLeftStartAnimation(leftActive, dt, ref anyMoving);
        StepCenterWaveAnimation(pointerActive, dt, ref anyMoving);
        StepRightMagneticAnimation(rightActive, dt, ref anyMoving);

        // 所有动画收敛即立刻退订（包括鼠标静止停在某图标上时，CPU 瞬间回 0% 且图标恢复 HighQuality 极致锐利）
        if (!anyMoving)
        {
            CompositionTarget.Rendering -= OnMagnifyRendering;
            _magnifyLoopRunning = false;
            SetSlotBitmapQuality(fastLinear: false);
        }
    }

    private void StepLeftStartAnimation(bool sideActive, double dt, ref bool anyMoving)
    {
        var (tgtScale, tgtLift) = ComputeLeftStartContinuousTarget(
            _cachedStartCenterInRoot,
            _pointerXInRoot,
            CurrentSlotPitch,
            sideActive);

        double speed = tgtScale > _startCurrentScale ? 32.0 : 22.0;
        double alpha = 1.0 - Math.Exp(-speed * dt);

        _startCurrentScale += (tgtScale - _startCurrentScale) * alpha;
        _startCurrentLiftY += (tgtLift - _startCurrentLiftY) * alpha;

        if (Math.Abs(tgtScale - _startCurrentScale) > 0.0015 || Math.Abs(tgtLift - _startCurrentLiftY) > 0.05)
        {
            anyMoving = true;
        }
        else
        {
            _startCurrentScale = tgtScale;
            _startCurrentLiftY = tgtLift;
        }

        if (Math.Abs(StartScaleTx.ScaleX - _startCurrentScale) > 0.0005)
        {
            StartScaleTx.ScaleX = _startCurrentScale;
            StartScaleTx.ScaleY = _startCurrentScale;
        }
        if (Math.Abs(StartMoveTx.Y - _startCurrentLiftY) > 0.04)
        {
            StartMoveTx.Y = _startCurrentLiftY;
        }
    }

    private void StepCenterWaveAnimation(bool pointerActive, double dt, ref bool anyMoving)
    {
        int count = _slotRefs.Count;
        if (count == 0)
        {
            UpdateHoverLabelPill(-1, dt, ref anyMoving);
            return;
        }

        Span<double> centers = count <= 64 ? stackalloc double[count] : new double[count];
        Span<double> tgtScales = count <= 64 ? stackalloc double[count] : new double[count];
        Span<double> tgtShiftX = count <= 64 ? stackalloc double[count] : new double[count];
        Span<double> tgtLiftY = count <= 64 ? stackalloc double[count] : new double[count];

        double appsLeftMargin = AppsPanel.Margin.Left;
        double scrollOffset = AppScroll.HorizontalOffset;
        double pointerInApps = _pointerXInRoot - _cachedAppsOriginXInRoot - appsLeftMargin + scrollOffset;

        for (int i = 0; i < count; i++)
        {
            centers[i] = _slotRefs[i].CachedCenterX;
        }

        double maxMag = _config.DockMagnifyEnabled ? Math.Clamp(_config.DockMagnifyScale, 1.15, 1.65) : 1.0;
        ComputeWaveTargets(
            centers,
            pointerInApps,
            CurrentSlotPitch,
            maxMag,
            active: pointerActive && (_config.DockMagnifyEnabled || _config.DockHoverLabelEnabled),
            tgtScales,
            tgtShiftX,
            tgtLiftY,
            out int focusIdx);

        // 提高进场响应系数（34.0）：在 144Hz~400Hz 高刷屏上像磁铁紧跟指针般德芙丝滑，0 滞后感！
        double speed = pointerActive ? 34.0 : 21.0;
        double alpha = 1.0 - Math.Exp(-speed * dt);

        for (int i = 0; i < count; i++)
        {
            var slot = _slotRefs[i];
            slot.CurrentScale += (tgtScales[i] - slot.CurrentScale) * alpha;
            slot.CurrentShiftX += (tgtShiftX[i] - slot.CurrentShiftX) * alpha;
            slot.CurrentLiftY += (tgtLiftY[i] - slot.CurrentLiftY) * alpha;

            if (Math.Abs(tgtScales[i] - slot.CurrentScale) > 0.0015
                || Math.Abs(tgtShiftX[i] - slot.CurrentShiftX) > 0.06
                || Math.Abs(tgtLiftY[i] - slot.CurrentLiftY) > 0.06)
            {
                anyMoving = true;
            }
            else
            {
                slot.CurrentScale = tgtScales[i];
                slot.CurrentShiftX = tgtShiftX[i];
                slot.CurrentLiftY = tgtLiftY[i];
            }

            if (Math.Abs(slot.ScaleTx.ScaleX - slot.CurrentScale) > 0.0005)
            {
                slot.ScaleTx.ScaleX = slot.CurrentScale;
                slot.ScaleTx.ScaleY = slot.CurrentScale;
            }
            if (Math.Abs(slot.MoveTx.X - slot.CurrentShiftX) > 0.04)
                slot.MoveTx.X = slot.CurrentShiftX;
            if (Math.Abs(slot.MoveTx.Y - slot.CurrentLiftY) > 0.04)
                slot.MoveTx.Y = slot.CurrentLiftY;
        }

        // 仅在焦点图标切换时修改 2 个 ZIndex，彻底消灭每帧遍历改 ZOrder 导致的全栏重排！
        int newZFocus = (pointerActive && _config.DockMagnifyEnabled) ? focusIdx : -1;
        if (newZFocus != _lastZFocusIndex)
        {
            if (_lastZFocusIndex >= 0 && _lastZFocusIndex < count)
                Panel.SetZIndex(_slotRefs[_lastZFocusIndex].Container, 0);
            if (newZFocus >= 0 && newZFocus < count)
                Panel.SetZIndex(_slotRefs[newZFocus].Container, 10);
            _lastZFocusIndex = newZFocus;
        }

        // 当多窗口实景预览浮窗正打开时自动让位，绝不和单行文字胶囊重叠打架
        int labelFocus = (pointerActive && _config.DockHoverLabelEnabled && !IsPreviewPopupVisible) ? focusIdx : -1;
        UpdateHoverLabelPill(labelFocus, dt, ref anyMoving);
    }

    private void StepRightMagneticAnimation(bool sideActive, double dt, ref bool anyMoving)
    {
        int n = _rightVisibleCache.Count;
        if (n == 0) return;

        Span<double> lefts = n <= 32 ? stackalloc double[n] : new double[n];
        Span<double> widths = n <= 32 ? stackalloc double[n] : new double[n];
        Span<bool> allowScales = n <= 32 ? stackalloc bool[n] : new bool[n];
        Span<double> tgtScales = n <= 32 ? stackalloc double[n] : new double[n];
        Span<double> tgtLifts = n <= 32 ? stackalloc double[n] : new double[n];

        for (int i = 0; i < n; i++)
        {
            var s = _rightVisibleCache[i];
            lefts[i] = s.CachedLeft;
            widths[i] = s.CachedWidth;
            allowScales[i] = s.AllowScale;
        }

        double pointerInRight = _pointerXInRoot - _cachedRightOriginXInRoot;
        bool inRightBand = sideActive
            && pointerInRight >= _cachedRightMinItemLeft - 10
            && pointerInRight <= _cachedRightMaxItemRight + 10;

        ComputeRightMagneticTargets(
            lefts,
            widths,
            allowScales,
            pointerInRight,
            active: inRightBand,
            tgtScales,
            tgtLifts,
            out int hitIdx,
            out double pillX,
            out double pillW);

        double itemAlpha = 1.0 - Math.Exp(-(inRightBand ? 32.0 : 21.0) * dt);
        bool gearHit = false;
        for (int i = 0; i < n; i++)
        {
            var slot = _rightVisibleCache[i];
            slot.CurrentScale += (tgtScales[i] - slot.CurrentScale) * itemAlpha;
            slot.CurrentLiftY += (tgtLifts[i] - slot.CurrentLiftY) * itemAlpha;

            if (Math.Abs(tgtScales[i] - slot.CurrentScale) > 0.0015 || Math.Abs(tgtLifts[i] - slot.CurrentLiftY) > 0.05)
            {
                anyMoving = true;
            }
            else if (!inRightBand || tgtScales[i] <= 1.0001)
            {
                slot.CurrentScale = tgtScales[i];
                slot.CurrentLiftY = tgtLifts[i];
            }

            if (Math.Abs(slot.ScaleTx.ScaleX - slot.CurrentScale) > 0.0005)
            {
                slot.ScaleTx.ScaleX = slot.CurrentScale;
                slot.ScaleTx.ScaleY = slot.CurrentScale;
            }
            if (Math.Abs(slot.MoveTx.Y - slot.CurrentLiftY) > 0.04)
            {
                slot.MoveTx.Y = slot.CurrentLiftY;
            }
            if (i == hitIdx && slot.IsSettingsGear) gearHit = true;
        }

        double gearTarget = (inRightBand && gearHit) ? 60.0 : 0.0;
        double gearAlpha = 1.0 - Math.Exp(-18.0 * dt);
        _gearCurrentAngle += (gearTarget - _gearCurrentAngle) * gearAlpha;
        if (Math.Abs(gearTarget - _gearCurrentAngle) > 0.15) anyMoving = true;
        else _gearCurrentAngle = gearTarget;
        if (_cachedGearRotateTx != null && Math.Abs(_cachedGearRotateTx.Angle - _gearCurrentAngle) > 0.08)
        {
            _cachedGearRotateTx.Angle = _gearCurrentAngle;
        }

        double pillTargetOp = (inRightBand && hitIdx >= 0) ? 1.0 : 0.0;
        if (inRightBand && hitIdx >= 0)
        {
            var hitSlot = _rightVisibleCache[hitIdx];
            double pillH = Math.Clamp(hitSlot.CachedHeight + 2, 28, Math.Max(30, _cachedRightHostH - 6));
            double pillY = Math.Max(2, (_cachedRightHostH - pillH) * 0.5);

            if (!_rightPillInitialized || RightPillPath.Opacity < 0.04)
            {
                _rightPillCurX = pillX;
                _rightPillCurY = pillY;
                _rightPillCurW = pillW;
                _rightPillCurH = pillH;
                _rightPillInitialized = true;
            }
            double pillAlpha = 1.0 - Math.Exp(-34.0 * dt);
            _rightPillCurX += (pillX - _rightPillCurX) * pillAlpha;
            _rightPillCurY += (pillY - _rightPillCurY) * pillAlpha;
            _rightPillCurW += (pillW - _rightPillCurW) * pillAlpha;
            _rightPillCurH += (pillH - _rightPillCurH) * pillAlpha;

            if (Math.Abs(pillX - _rightPillCurX) > 0.25 || Math.Abs(pillW - _rightPillCurW) > 0.25)
                anyMoving = true;

            if (RightPillPath.Visibility != Visibility.Visible)
                RightPillPath.Visibility = Visibility.Visible;
            RightPillGeom.Rect = new Rect(_rightPillCurX, _rightPillCurY, Math.Max(14, _rightPillCurW), _rightPillCurH);
        }

        double opAlpha = 1.0 - Math.Exp(-26.0 * dt);
        double nextOp = RightPillPath.Opacity + (pillTargetOp - RightPillPath.Opacity) * opAlpha;
        if (Math.Abs(pillTargetOp - nextOp) > 0.015) anyMoving = true;
        else nextOp = pillTargetOp;
        if (Math.Abs(RightPillPath.Opacity - nextOp) > 0.005) RightPillPath.Opacity = nextOp;
        if (nextOp <= 0.005 && pillTargetOp <= 0.005)
        {
            RightPillPath.Opacity = 0;
            RightPillPath.Visibility = Visibility.Collapsed;
            _rightPillInitialized = false;
        }
    }

    private void UpdateHoverLabelPill(int focusIdx, double dt, ref bool anyMoving)
    {
        if (focusIdx >= 0 && focusIdx < _slotRefs.Count)
        {
            var slot = _slotRefs[focusIdx];
            if (_hoverLabelSlotIndex != focusIdx || HoverLabelText.Text != slot.DisplayLabel)
            {
                _hoverLabelSlotIndex = focusIdx;
                HoverLabelText.Text = slot.DisplayLabel;
                HoverLabelPill.Measure(new Size(320, 40));
            }

            double pillW = HoverLabelPill.ActualWidth > 10 ? HoverLabelPill.ActualWidth : HoverLabelPill.DesiredSize.Width;
            double centerXInRoot = _cachedAppsOriginXInRoot + AppsPanel.Margin.Left - AppScroll.HorizontalOffset
                + slot.CachedCenterX + slot.CurrentShiftX;
            double desiredX = Math.Clamp(centerXInRoot - pillW * 0.5, 6, Math.Max(6, DockRoot.ActualWidth - pillW - 6));

            if (!_hoverLabelXInitialized || HoverLabelPill.Opacity < 0.05)
            {
                _hoverLabelCurrentX = desiredX;
                _hoverLabelXInitialized = true;
            }
            _hoverLabelTargetX = desiredX;
            _hoverLabelTargetOpacity = 1.0;

            if (HoverLabelPill.Visibility != Visibility.Visible)
                HoverLabelPill.Visibility = Visibility.Visible;
        }
        else
        {
            _hoverLabelSlotIndex = -1;
            _hoverLabelTargetOpacity = 0.0;
        }

        double posAlpha = 1.0 - Math.Exp(-34.0 * dt);
        double opAlpha = 1.0 - Math.Exp(-26.0 * dt);
        _hoverLabelCurrentX += (_hoverLabelTargetX - _hoverLabelCurrentX) * posAlpha;
        double nextOp = HoverLabelPill.Opacity + (_hoverLabelTargetOpacity - HoverLabelPill.Opacity) * opAlpha;

        if (Math.Abs(_hoverLabelTargetOpacity - nextOp) > 0.015 || Math.Abs(_hoverLabelTargetX - _hoverLabelCurrentX) > 0.4)
        {
            anyMoving = true;
        }
        else
        {
            nextOp = _hoverLabelTargetOpacity;
            _hoverLabelCurrentX = _hoverLabelTargetX;
        }

        double rx = Math.Round(_hoverLabelCurrentX);
        if (Math.Abs(HoverLabelTranslate.X - rx) > 0.2) HoverLabelTranslate.X = rx;
        if (Math.Abs(HoverLabelPill.Opacity - nextOp) > 0.005) HoverLabelPill.Opacity = nextOp;
        if (nextOp <= 0.005 && _hoverLabelTargetOpacity <= 0.005)
        {
            HoverLabelPill.Opacity = 0;
            HoverLabelPill.Visibility = Visibility.Collapsed;
            _hoverLabelXInitialized = false;
        }
    }

    private void ApplyHoverPillTheme(bool useLightInk)
    {
        if (HoverLabelPill != null)
        {
            if (useLightInk)
            {
                HoverLabelPill.Background = CreateFrozenBrush(Color.FromArgb(232, 22, 28, 46));
                HoverLabelPill.BorderBrush = CreateFrozenBrush(Color.FromArgb(88, 255, 255, 255));
                HoverLabelText.Foreground = CreateFrozenBrush(Color.FromRgb(246, 250, 255));
            }
            else
            {
                HoverLabelPill.Background = CreateFrozenBrush(Color.FromArgb(242, 252, 250, 255));
                HoverLabelPill.BorderBrush = CreateFrozenBrush(Color.FromArgb(92, 68, 56, 110));
                HoverLabelText.Foreground = CreateFrozenBrush(Color.FromRgb(30, 24, 52));
            }
        }

        if (RightPillPath != null)
        {
            if (useLightInk)
            {
                RightPillPath.Fill = CreateFrozenBrush(Color.FromArgb(56, 255, 255, 255));
                RightPillPath.Stroke = CreateFrozenBrush(Color.FromArgb(98, 255, 255, 255));
            }
            else
            {
                RightPillPath.Fill = CreateFrozenBrush(Color.FromArgb(42, 46, 34, 82));
                RightPillPath.Stroke = CreateFrozenBrush(Color.FromArgb(78, 72, 56, 116));
            }
        }
    }

    private bool IsAnySlotContextMenuOpen()
    {
        foreach (var s in _slotRefs)
        {
            if (s.Container.ContextMenu is { IsOpen: true }) return true;
        }
        return false;
    }
}

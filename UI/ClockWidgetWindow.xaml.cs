using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using GlassDesk.Interop;
using GlassDesk.Models;

namespace GlassDesk.UI;

/// <summary>
/// 左上角全透明极简桌面大时钟组件（零边框、置底不挡应用、支持拖拽与右键隐藏）。
/// </summary>
public partial class ClockWidgetWindow : Window
{
    private readonly GlassConfig _config;
    private readonly Action _onConfigChanged;
    private readonly Action _onOpenSettings;
    private readonly DispatcherTimer _timer;
    private static readonly CultureInfo ZhCn = new("zh-CN");

    public ClockWidgetWindow(GlassConfig config, Action onConfigChanged, Action onOpenSettings)
    {
        InitializeComponent();
        ShowActivated = false;
        _config = config;
        _onConfigChanged = onConfigChanged;
        _onOpenSettings = onOpenSettings;

        Left = config.ClockLeft;
        Top = config.ClockTop;

        SourceInitialized += OnSourceInitialized;

        ClockRoot.MouseRightButtonUp += (_, e) =>
        {
            var menu = new ContextMenu();
            var openSet = new MenuItem { Header = "打开 GlassDesk 颜值与布局设置" };
            openSet.Click += (_, _) => _onOpenSettings();
            menu.Items.Add(openSet);

            var hide = new MenuItem { Header = "隐藏桌面极简时钟" };
            hide.Click += (_, _) =>
            {
                _config.ShowDesktopClock = false;
                _onConfigChanged();
                Hide();
            };
            menu.Items.Add(hide);
            GlassSurface.OpenContextMenuReliably(this, ClockRoot, menu, () => SyncAboveDesktopHost(Win32.FindDesktopHostWindow()));
            e.Handled = true;
        };

        // 大时钟仅显示到分钟，5 秒检查一次比 2 秒再降 60% 后台 UI 唤醒
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (_, _) => UpdateClock();
        _timer.Start();
        ApplyVisualStyle();
        UpdateClock();
    }

    public void ApplyVisualStyle()
    {
        var timeFam = FontStyleHelper.GetFontFamily(_config.FontPreset, preferLatinDigits: true);
        var dateFam = FontStyleHelper.GetFontFamily(_config.FontPreset, preferLatinDigits: false);
        var dateWeight = FontStyleHelper.ResolvePrimaryWeight(_config.FontPreset, _config.FontClarityMode);
        bool crispOrOutline = FontStyleHelper.NormalizeClarityMode(_config.FontClarityMode) != "clean";

        TimeText.FontFamily = timeFam;
        TimeShadowText.FontFamily = timeFam;
        TimeText.FontWeight = crispOrOutline ? FontWeights.SemiBold : FontWeights.Normal;
        TimeShadowText.FontWeight = TimeText.FontWeight;

        DateText.FontFamily = dateFam;
        DateShadowText.FontFamily = dateFam;
        DateText.FontWeight = dateWeight;
        DateShadowText.FontWeight = dateWeight;

        var basePalette = FenceWindow.GetThemePalette(_config.ThemePreset);
        bool useLight = GlassSurface.ResolveUseLightInk(
            basePalette.IsDark, 0.0, _config.DockInkMode, _lastSampledBgLuminance, _lastResolvedLightInk);
        _lastResolvedLightInk = useLight;
        ApplyClockInk(useLight);
    }

    private double _lastSampledBgLuminance = -1;
    private bool _lastResolvedLightInk;
    private long _lastBgSampleTick;

    private void ApplyClockInk(bool useLightInk)
    {
        static System.Windows.Media.SolidColorBrush Frozen(System.Windows.Media.Color c)
        {
            var b = new System.Windows.Media.SolidColorBrush(c);
            b.Freeze();
            return b;
        }
        if (useLightInk)
        {
            TimeText.Foreground = Frozen(System.Windows.Media.Colors.White);
            DateText.Foreground = Frozen(System.Windows.Media.Color.FromRgb(248, 246, 255));
            TimeShadowText.Foreground = Frozen(System.Windows.Media.Color.FromArgb(95, 18, 12, 42));
            DateShadowText.Foreground = Frozen(System.Windows.Media.Color.FromArgb(105, 18, 12, 42));
        }
        else
        {
            TimeText.Foreground = Frozen(System.Windows.Media.Color.FromRgb(22, 16, 44));
            DateText.Foreground = Frozen(System.Windows.Media.Color.FromRgb(42, 32, 72));
            TimeShadowText.Foreground = Frozen(System.Windows.Media.Color.FromArgb(160, 255, 255, 255));
            DateShadowText.Foreground = Frozen(System.Windows.Media.Color.FromArgb(175, 255, 255, 255));
        }
    }

    public void SampleWallpaperLuminanceIfNeeded(bool force = false)
    {
        if (!_config.ShowDesktopClock) return;
        if (!string.Equals(_config.DockInkMode, "auto", StringComparison.OrdinalIgnoreCase)) return;
        long now = Environment.TickCount64;
        if (!force && now - _lastBgSampleTick < 6000) return;
        _lastBgSampleTick = now;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !Win32.GetWindowRect(hwnd, out var rect)) return;

        double lum = GlassSurface.TrySampleDesktopBackgroundLuminance(
            rect.Left, rect.Top, Math.Max(40, rect.Width), Math.Max(40, rect.Height), (uint)Environment.ProcessId);
        if (lum < 0) return;

        var basePalette = FenceWindow.GetThemePalette(_config.ThemePreset);
        bool prev = _lastResolvedLightInk;
        _lastSampledBgLuminance = lum;
        bool next = GlassSurface.ResolveUseLightInk(basePalette.IsDark, 0.0, _config.DockInkMode, lum, prev);
        if (next != prev)
        {
            _lastResolvedLightInk = next;
            ApplyClockInk(next);
        }
    }

    private bool _allowingZSync;
    private bool _isDragging;
    private Win32.POINT _dragStartCursorPhys;
    private Win32.RECT _dragStartWinRect;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _lastResolvedLightInk = FenceWindow.GetThemePalette(_config.ThemePreset).IsDark;
        Win32.MakeToolWindow(hwnd, noActivate: true);
        SyncAboveDesktopHost(Win32.FindDesktopHostWindow());
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
        Deactivated += (_, _) => { if (_isDragging) EndManualDrag(); };
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SampleWallpaperLuminanceIfNeeded(force: true));
    }

    public void SyncAboveDesktopHost(IntPtr desktopHost)
    {
        if (!_config.ShowDesktopClock || _isDragging) return;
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

    private void UpdateClock()
    {
        var now = DateTime.Now;
        string t = now.ToString("HH:mm");
        string d = now.ToString("M月d日 · dddd", ZhCn);
        if (TimeText.Text != t)
        {
            TimeText.Text = t;
            TimeShadowText.Text = t;
        }
        if (DateText.Text != d)
        {
            DateText.Text = d;
            DateShadowText.Text = d;
        }
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _onOpenSettings();
            return;
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!Win32.GetCursorPos(out _dragStartCursorPhys) || !Win32.GetWindowRect(hwnd, out _dragStartWinRect))
            return;

        _isDragging = true;
        ClockRoot.CaptureMouse();
        e.Handled = true;
    }

    private void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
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

    private void Root_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        EndManualDrag();
        e.Handled = true;
    }

    private void Root_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging) EndManualDrag();
    }

    private void EndManualDrag()
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (ClockRoot.IsMouseCaptured) ClockRoot.ReleaseMouseCapture();

        if (!double.IsNaN(Left) && !double.IsNaN(Top))
        {
            _config.ClockLeft = Math.Round(Left);
            _config.ClockTop = Math.Round(Top);
            _onConfigChanged();
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32.SendToDesktopBottom(hwnd);
            SampleWallpaperLuminanceIfNeeded(force: true);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}

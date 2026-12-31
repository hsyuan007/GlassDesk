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
        ContextMenu = menu;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => UpdateClock();
        _timer.Start();
        UpdateClock();
    }

    private bool _allowingZSync;
    private bool _isDragging;
    private Win32.POINT _dragStartCursorPhys;
    private Win32.RECT _dragStartWinRect;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        Win32.MakeToolWindow(hwnd, noActivate: true);
        SyncAboveDesktopHost(Win32.FindDesktopHostWindow());
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
        Deactivated += (_, _) => { if (_isDragging) EndManualDrag(); };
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
        if (hwnd != IntPtr.Zero) Win32.SendToDesktopBottom(hwnd);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}

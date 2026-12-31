using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GlassDesk.Interop;
using GlassDesk.Services;
using Item = GlassDesk.Interop.TrayAutomation.Item;

namespace GlassDesk.UI;

public partial class DockWindow
{
    private List<(Item Button, ImageSource? Image)> _buttons = [];
    private long _nextCheck;
    private long _readStarted;
    private bool _reading, _closed;
    private int _generation;
    private bool _integrate;
    private string _traySignature = "";
    private IntPtr _overflowHook;
    private Win32.WinEventDelegate? _overflowCallback;
    private DispatcherTimer? _overflowGuardTimer;
    private Border? _moreCell;
    private Border? _imeCell;
    private TextBlock? _imeTextBlock;
    private IntPtr _overflowHwnd;
    private uint _explorerPid;
    private int _overflowAnchorX, _overflowDockTop, _overflowMinX, _overflowMaxRight, _overflowMinY;
    private long _overflowLockUntil;

    public void ConfigureTray()
    {
        if (!_isPrimary)
        {
            TrayPanel.Visibility = Visibility.Collapsed;
            ResizeAndReposition();
            return;
        }

        bool next = _config.EnableDock && _config.HideNativeTaskbar;
        if (_integrate != next)
        {
            ++_generation;
            _integrate = next;
            _buttons.Clear();
            _traySignature = "";
            _nextCheck = 0;
            TrayLayout.Configure(next, _config.ReleaseTaskbarWorkArea);
        }
        else if (!next)
        {
            TrayLayout.Configure(false, false);
        }
        else
        {
            TrayLayout.SetWorkAreaRelease(_config.ReleaseTaskbarWorkArea);
            TrayLayout.SyncSecondaryBars();
        }
        DrawTray();
        ResizeAndReposition();
        PollTray();
    }

    // 复用原生 COM UIA 单例并严格释放元素，6 秒稳健轮询，零内存泄漏。
    private async void PollTray()
    {
        if (!_isPrimary || !_integrate || _closed) return;

        long now = Environment.TickCount64;
        if (_reading)
        {
            if (now - _readStarted > 6000 && TrayLayout.Merged) UseSystemBar();
            return;
        }
        if (now < _nextCheck) return;
        _reading = true;
        _readStarted = now;
        // 闲置 30 秒保底轮询 + 打开/关闭应用窗口或点击托盘后按需 1 秒快刷，极低内存与 CPU 占用
        _nextCheck = now + 30000;
        int generation = _generation;
        var hwnd = Win32.FindWindow("Shell_TrayWnd", null);
        try
        {
            if (hwnd == IntPtr.Zero) { UseSystemBar(); return; }
            var snapshot = await Task.Run(() =>
            {
                var items = TrayAutomation.Read(hwnd);
                TrayImages.Resolve(items);
                return items.Select(i => (Button: i, Image: TrayImages.Get(i))).ToList();
            });
            if (_closed || generation != _generation || !_integrate) return;
            // Win11 需读到托盘项再合并；Win10 若系统托盘全收起或无图标时也允许合并隐藏原生任务栏避免双底栏重叠
            if (Win32.IsWindows11 && !snapshot.Any(x => x.Button.Kind is "app" or "more")) { UseSystemBar(); return; }
            // 用稳定的「是否已有图」状态替代易变的 GetHashCode，彻底消除每 45 秒无意义重建整条托盘与整条 Dock 缓冲
            var signature = string.Join("|", snapshot.Select(x => $"{x.Button.Id}:{x.Button.Name}:{(x.Image != null ? '1' : '0')}"));
            bool wasMerged = TrayLayout.Merged;
            bool changed = signature != _traySignature || !wasMerged;
            if (changed)
            {
                _buttons = snapshot;
                _traySignature = signature;
                DrawTray();
            }
            if (!TrayLayout.TryMerge(hwnd)) { UseSystemBar(); return; }
            if (changed)
            {
                ResizeAndReposition(force: true);
                _onTrayStateChanged?.Invoke();
            }
            if (!wasMerged)
                App.Log($"Tray merged: apps={snapshot.Count(x => x.Button.Kind == "app")}, icons={snapshot.Count(x => x.Image != null)}, overflow={snapshot.Any(x => x.Button.Kind == "more")}, secondaryMerged={TrayLayout.IsSecondaryMerged}, dock={Left},{Top} {Width}x{Height}");
        }
        catch (Exception)
        {
            if (!_closed && generation == _generation) UseSystemBar();
        }
        finally { _reading = false; }
    }

    private void UseSystemBar()
    {
        bool changed = TrayLayout.Merged || TrayLayout.IsSecondaryMerged || _buttons.Count != 0;
        TrayLayout.Restore();
        _buttons.Clear();
        _traySignature = "";
        if (changed)
        {
            App.Log("Using the full Windows taskbar while the tray is unavailable.");
            DrawTray();
            ResizeAndReposition();
            _onTrayStateChanged?.Invoke();
        }
    }

    private void DrawTray()
    {
        if (!_isPrimary)
        {
            TrayPanel.Children.Clear();
            TrayPanel.Visibility = Visibility.Collapsed;
            return;
        }

        TrayPanel.Visibility = _buttons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TrayPanel.Children.Clear();
        _rightTrayAnimItems.Clear();
        _moreCell = null;
        _imeCell = null;
        _imeTextBlock = null;
        var palette = FenceWindow.GetThemePalette(_config.ThemePreset);
        var ink = GetDockInk(palette);
        var fg = new SolidColorBrush(ink.Primary);
        fg.Freeze();

        double scale = Math.Clamp(_config.DockScale, 0.70, 1.65);
        double cellW = Math.Round(28 * scale);
        double cellH = Math.Round(36 * scale);
        double trayIconSide = Math.Round(16 * scale);
        double symbolFontSize = Math.Clamp(Math.Round(15 * scale), 11, 24);
        double textFontSize = Math.Clamp(Math.Round(13 * scale), 10, 20);

        bool hasIme = false;
        foreach (var (item, icon) in _buttons)
        {
            // 音量、时间和显示桌面沿用 Dock 本来的控件。
            if (item.Kind == "volume") continue;
            if (item.Kind == "ime")
            {
                if (hasIme) continue;
                hasIme = true;
            }
            string title = string.IsNullOrEmpty(item.Name) ? "通知区图标" : item.Name;
            var scaleTx = new ScaleTransform(1, 1);
            var moveTx = new TranslateTransform(0, 0);
            var txGroup = new TransformGroup();
            txGroup.Children.Add(scaleTx);
            txGroup.Children.Add(moveTx);

            var cell = new Border
            {
                Width = cellW,
                Height = cellH,
                CornerRadius = new CornerRadius(Math.Round(7 * scale)),
                Background = GlassSurface.HitSurface,
                Cursor = Cursors.Hand,
                ToolTip = title,
                Focusable = true,
                SnapsToDevicePixels = true,
                RenderTransformOrigin = new Point(0.5, 1.0),
                RenderTransform = txGroup,
            };
            AutomationProperties.SetName(cell, title);
            _rightTrayAnimItems.Add(new RightAnimSlot
            {
                Element = cell,
                ScaleTx = scaleTx,
                MoveTx = moveTx,
                // 中/英纯文字格锁定 1:1 像素渲染不缩放，彩色图标与矢量符号做轻弹微跃
                AllowScale = item.Kind != "ime",
            });
            if (icon != null)
            {
                var img = new Image
                {
                    Width = trayIconSide,
                    Height = trayIconSide,
                    Source = icon,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                cell.Child = img;
            }
            else
            {
                string glyph = item.Kind switch
                {
                    "more" => "\uE70E",
                    "privacy" => "\uE720",
                    "network" => item.Name.Contains("Wi-Fi") ? "\uE701" : "\uE839",
                    "ime" => _smartInput != null
                        ? _smartInput.GetActiveIndicatorGlyph()
                        : (item.Name.Contains("英文") || item.Name.Contains("English") ? "英" : "中"),
                    _ => System.Globalization.StringInfo.GetNextTextElement(title),
                };
                bool symbol = item.Kind is "more" or "privacy" or "network";
                var textFontFam = FontStyleHelper.GetFontFamily(_config.FontPreset, preferLatinDigits: false);
                var textWeight = FontStyleHelper.ResolvePrimaryWeight(_config.FontPreset, _config.FontClarityMode);
                var tb = new TextBlock
                {
                    Text = glyph,
                    Foreground = fg,
                    FontSize = symbol ? symbolFontSize : textFontSize,
                    FontWeight = symbol ? FontWeights.Normal : textWeight,
                    FontFamily = symbol ? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") : textFontFam,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (item.Kind == "ime")
                {
                    _imeTextBlock = tb;
                    _imeCell = cell;
                    cell.ToolTip = $"当前输入法：{glyph}（左键一键切换中/英，自动记住该软件习惯）";
                }
                cell.Child = tb;
            }
            cell.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                DismissStartMenuIfOpen();
                if (item.Kind == "ime" && _smartInput != null)
                {
                    _smartInput.ToggleActiveWindowLanguage();
                    return;
                }
                Trigger(item, cell, false);
            };
            cell.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                DismissStartMenuIfOpen();
                Trigger(item, cell, true);
            };
            cell.KeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Enter or Key.Space or Key.Apps)) return;
                e.Handled = true;
                Trigger(item, cell, e.Key == Key.Apps);
            };
            if (item.Kind == "more") _moreCell = cell;
            TrayPanel.Children.Add(cell);
        }
        MarkMagnifyLayoutDirty();
    }

    private async void Trigger(Item item, Border cell, bool context)
    {
        if (!TrayLayout.Merged || !cell.IsLoaded) return;
        if (item.Kind == "more" && context) { _onOpenSettings(); return; }
        var anchor = cell.PointToScreen(new Point(cell.ActualWidth / 2, 0));
        var bar = Win32.FindWindow("Shell_TrayWnd", null);

        // 点击 ^ 前先挂上零注入进程外 WinEventHook（仅监听 Explorer 进程），
        // 在系统弹出溢出框的第 0ms 起全程将其锁定在 ^ 正上方，直至关闭。
        if (item.Kind == "more")
        {
            BeginLockOverflowPopup(bar, anchor);
        }

        bool opened = await Task.Run(() => TrayAutomation.Activate(bar, item, context));
        if (_closed || !_integrate)
        {
            StopLockOverflowPopup();
            return;
        }
        if (!opened)
        {
            StopLockOverflowPopup();
            _nextCheck = Environment.TickCount64 + 10000;
            ++_generation;
            UseSystemBar();
            return;
        }
        // 点击后安排一次快速刷新以同步最新图标状态
        _nextCheck = Environment.TickCount64 + 800;

        if (item.Kind == "more")
        {
            // 启动仅在弹窗可见期间运行的 25ms 轻守护，一旦弹窗关闭自动停止（0% 平时开销）
            StartOverflowGuardTimer();
        }
    }

    /// <summary>
    /// 兼容 Win11 (TopLevelWindowForOverflowXamlIsland) 与 Win10 (NotifyIconOverflowWindow) 托盘溢出框句柄查找。
    /// </summary>
    private static IntPtr FindTrayOverflowWindow()
    {
        IntPtr h = Win32.FindWindow("TopLevelWindowForOverflowXamlIsland", null);
        if (h != IntPtr.Zero) return h;
        return Win32.FindWindow("NotifyIconOverflowWindow", null);
    }

    private void StartOverflowGuardTimer()
    {
        _overflowGuardTimer?.Stop();
        int unseenCount = 0;
        _overflowGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _overflowGuardTimer.Tick += (_, _) =>
        {
            if (_closed || !_integrate || Environment.TickCount64 > _overflowLockUntil)
            {
                StopLockOverflowPopup();
                return;
            }
            IntPtr popup = FindTrayOverflowWindow();
            if (popup != IntPtr.Zero && Win32.IsWindowVisible(popup))
            {
                unseenCount = 0;
                _overflowHwnd = popup;
                SnapOverflowWindow(popup, requireVisible: true, log: false);
                HideStrayTrayTooltips();
            }
            else
            {
                unseenCount++;
                // 弹窗出现前等待最多 500ms，关闭后连续 6 帧不可见即自动退出守护
                if (unseenCount > 20)
                {
                    StopLockOverflowPopup();
                }
            }
        };
        _overflowGuardTimer.Start();
    }

    public void RefreshImeBadgeInPlace()
    {
        if (!_isPrimary || _closed || _imeTextBlock == null || _smartInput == null) return;
        string glyph = _smartInput.GetActiveIndicatorGlyph();
        if (_imeTextBlock.Text != glyph)
        {
            _imeTextBlock.Text = glyph;
        }
        if (_imeCell != null)
        {
            _imeCell.ToolTip = $"当前输入法：{glyph}（左键一键切换中/英，右键打开系统菜单）";
        }
    }

    public void ScheduleQuickTrayRefresh()
    {
        if (!_isPrimary || !_integrate || _closed) return;
        long soon = Environment.TickCount64 + 1200;
        if (_nextCheck > soon) _nextCheck = soon;
    }

    public void OnExplorerRestarted()
    {
        if (_closed) return;
        _traySignature = "";
        _nextCheck = 0;
        ConfigureTray();
    }

    private int GetDockRightPhysical()
    {
        if (_lastPhysW > 0 && _lastPhysX > int.MinValue)
            return _lastPhysX + _lastPhysW + 40;
        var screen = ResolveTargetScreen();
        var (sx, _) = screen != null
            ? Win32.GetMonitorDpiScale(screen.Bounds.Left + 32, screen.Bounds.Top + 32)
            : (1.0, 1.0);
        return (int)Math.Round((double.IsNaN(Left) ? 0 : Left + (double.IsNaN(Width) ? 0 : Width)) * sx) + 40;
    }

    /// <summary>
    /// 隐藏 Explorer 误弹在屏幕原右下角的「显示隐藏的图标」等幽灵系统提示气泡。
    /// </summary>
    private void HideStrayTrayTooltips()
    {
        if (_explorerPid == 0) return;
        int dockRightPhys = GetDockRightPhysical();
        Win32.EnumWindows((h, _) =>
        {
            if (h == _overflowHwnd || !Win32.IsWindowVisible(h)) return true;
            Win32.GetWindowThreadProcessId(h, out uint pid);
            if (pid != _explorerPid) return true;

            string c = Win32.GetClassNameFast(h);
            if (c is not ("tooltips_class32" or "Xaml_WindowedPopupClass")) return true;

            if (Win32.GetWindowRect(h, out var r) && r.Width > 20 && r.Width < 260 && r.Height > 14 && r.Height < 68
                && r.Left > dockRightPhys && r.Bottom >= _overflowDockTop - 160)
            {
                Win32.ShowWindow(h, Win32.SW_HIDE);
            }
            return true;
        }, IntPtr.Zero);
    }

    private void BeginLockOverflowPopup(IntPtr taskbarHwnd, Point anchorPhys)
    {
        StopLockOverflowPopup();
        var screen = ResolveTargetScreen();
        _overflowAnchorX = (int)Math.Round(anchorPhys.X);
        _overflowDockTop = (int)Math.Round(anchorPhys.Y) - 6;
        _overflowMinX = (screen?.Bounds.Left ?? 0) + 4;
        _overflowMaxRight = (screen?.Bounds.Right ?? (int)(anchorPhys.X * 2)) - 4;
        _overflowMinY = (screen?.Bounds.Top ?? 0) + 4;
        _overflowLockUntil = Environment.TickCount64 + 60000;

        _overflowHwnd = FindTrayOverflowWindow();
        if (_overflowHwnd != IntPtr.Zero)
        {
            // 禁用溢出窗飞入过渡动画，杜绝首帧在右下角闪现再瞬移
            int disableAnim = 1;
            Win32.DwmSetWindowAttribute(_overflowHwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, ref disableAnim, sizeof(int));
            SnapOverflowWindow(_overflowHwnd, requireVisible: false, log: false);
        }

        if (taskbarHwnd != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(taskbarHwnd, out uint explorerPid);
            _explorerPid = explorerPid;
            if (explorerPid != 0)
            {
                _overflowCallback = OnOverflowWinEvent;
                _overflowHook = Win32.SetWinEventHook(
                    Win32.EVENT_OBJECT_SHOW,
                    Win32.EVENT_OBJECT_LOCATIONCHANGE,
                    IntPtr.Zero,
                    _overflowCallback,
                    explorerPid,
                    0,
                    Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
            }
        }
    }

    private void OnOverflowWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (_closed || Environment.TickCount64 > _overflowLockUntil)
        {
            StopLockOverflowPopup();
            return;
        }

        if (_overflowHwnd == IntPtr.Zero)
        {
            _overflowHwnd = FindTrayOverflowWindow();
        }

        if (hwnd == _overflowHwnd)
        {
            if (eventType == Win32.EVENT_OBJECT_HIDE)
            {
                StopLockOverflowPopup();
                return;
            }
            if (eventType is Win32.EVENT_OBJECT_SHOW or Win32.EVENT_OBJECT_LOCATIONCHANGE)
            {
                SnapOverflowWindow(hwnd, requireVisible: true, log: false);
            }
            return;
        }

        // 同时拦截 Explorer 误弹在右下角原位的幽灵 ToolTip（「显示隐藏的图标」）
        if (eventType == Win32.EVENT_OBJECT_SHOW)
        {
            if (Win32.GetClassNameFast(hwnd) is "tooltips_class32" or "Xaml_WindowedPopupClass")
            {
                int dockRightPhys = GetDockRightPhysical();
                if (Win32.GetWindowRect(hwnd, out var r) && r.Width > 20 && r.Width < 260 && r.Height > 14 && r.Height < 68
                    && r.Left > dockRightPhys && r.Bottom >= _overflowDockTop - 160)
                {
                    Win32.ShowWindow(hwnd, Win32.SW_HIDE);
                }
            }
        }
    }

    private void SnapOverflowWindow(IntPtr popup, bool requireVisible, bool log)
    {
        if (popup == IntPtr.Zero) return;
        if (requireVisible && !Win32.IsWindowVisible(popup)) return;
        if (!Win32.GetWindowRect(popup, out var r) || r.Width < 20 || r.Height < 20) return;

        // 动态读取当前 ^ 按钮的实时屏幕坐标，哪怕 Dock 刚变化宽度也 0 像素错位
        if (_moreCell is { IsLoaded: true } && Visibility == Visibility.Visible)
        {
            try
            {
                var live = _moreCell.PointToScreen(new Point(_moreCell.ActualWidth / 2, 0));
                _overflowAnchorX = (int)Math.Round(live.X);
                _overflowDockTop = (int)Math.Round(live.Y) - 6;
            }
            catch { }
        }

        int x = Math.Clamp(_overflowAnchorX - r.Width / 2, _overflowMinX, Math.Max(_overflowMinX, _overflowMaxRight - r.Width));
        int y = Math.Max(_overflowMinY, _overflowDockTop - r.Height - 10);
        if (Math.Abs(r.Left - x) > 2 || Math.Abs(r.Top - y) > 2)
        {
            Win32.SetWindowPos(popup, Win32.HWND_TOPMOST, x, y, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            if (log)
            {
                Win32.GetWindowRect(popup, out var after);
                App.Log($"Overflow snap: anchor=({_overflowAnchorX},{_overflowDockTop}) before=({r.Left},{r.Top}) target=({x},{y}) after=({after.Left},{after.Top})");
            }
        }
    }

    internal void StopLockOverflowPopup()
    {
        _overflowGuardTimer?.Stop();
        _overflowGuardTimer = null;
        if (_overflowHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_overflowHook);
            _overflowHook = IntPtr.Zero;
        }
        _overflowCallback = null;
    }
}

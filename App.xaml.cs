using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using GlassDesk.Models;
using GlassDesk.Services;
using GlassDesk.UI;

namespace GlassDesk;

/// <summary>
/// GlassDesk v1.0.0 主应用入口：支持主/副多屏液态 Dock 联动、单实例唤醒护栏与零内存泄漏托盘合并。
/// </summary>
public partial class App : System.Windows.Application
{
    private const string WakeEventName = "Local\\GlassDesk_WakeSettings_v32";
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;
    private GlassConfig _config = null!;
    private readonly DesktopScanner _scanner = new();
    private readonly List<FenceWindow> _fenceWindows = [];
    private readonly List<DockWindow> _dockWindows = [];
    private ClockWidgetWindow? _clockWindow;
    private SettingsWindow? _settingsWindow;
    private SmartInputService? _smartInput;
    private Forms.NotifyIcon? _trayIcon;
    private System.Windows.Threading.DispatcherTimer? _desktopLayerTimer;
    private System.Windows.Threading.DispatcherTimer? _saveDebounceTimer;
    private System.Windows.Threading.DispatcherTimer? _displayDebounceTimer;
    private bool _pendingConfigSave;
    private string _dockScreenSig = string.Empty;
    private IntPtr _cachedDesktopHost;
    private int _lastItemCount;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--tray-guard", var owner])
        {
            TrayLayout.WaitForOwner(owner);
            Shutdown();
            return;
        }

        // 彻底禁用 WPF 遗留 D3D9 硬件渲染管线：
        // 1) 永不加载 d3d9.dll / nvd3dumx.dll / nvspcap64.dll (NVIDIA Overlay Hook)，根除 PAGE_WRITECOMBINE 显存持续暴涨至 8GB+ 的隐患；
        // 2) AllowsTransparency 分层窗口本就需回读到 CPU 做 UpdateLayeredWindow，SoftwareOnly 内存减半、零 GPU 占用、绝不干扰 DX12 游戏！
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        _singleInstanceMutex = new Mutex(true, "Local\\GlassDesk_SingleInstance_v1", out bool isNew);
        if (!isNew)
        {
            // 若已在运行，再次点击快捷方式直接唤醒主实例控制中心并确保所有 Dock 可见
            try
            {
                using var ev = EventWaitHandle.OpenExisting(WakeEventName);
                ev.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        StartWakeListener();

        // 正常退出、关机和界面异常时均先归还主屏及全部副屏任务栏，并恢复输入法会话参数
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            _smartInput?.Dispose();
            TaskbarManager.EnsureTaskbarRestoredOnExit();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            Log($"[UnhandledException] {args.Exception}");
            _smartInput?.Dispose();
            TaskbarManager.EnsureTaskbarRestoredOnExit();
            args.Handled = false;
        };
        SessionEnding += (_, _) =>
        {
            _smartInput?.Dispose();
            TaskbarManager.EnsureTaskbarRestoredOnExit();
        };

        var (workW, workH) = GetPrimaryLogicalSize();
        Log($"Startup v1.0.0 (ZeroGpuSoftwareOnly) screens={Forms.Screen.AllScreens.Length}, primary={workW}x{workH}");
        _config = ConfigStore.LoadOrCreate(workW, workH);
        ClampFencesIntoPrimaryScreen(workW, workH);
        _config.StartWithWindows = TaskbarManager.IsAutoStartEnabled() || _config.StartWithWindows;

        _smartInput = new SmartInputService(_config);
        _smartInput.InputStateChanged += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                foreach (var d in _dockWindows) d.RefreshImeBadgeInPlace();
            });
        };
        _smartInput.MemoryUpdated += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                SaveConfigDebounced();
                _settingsWindow?.SyncFromConfig(_lastItemCount);
            });
        };
        _smartInput.ForegroundOrShellEvent += (hwnd, isShellWake) =>
        {
            if (Dispatcher.CheckAccess())
            {
                foreach (var d in _dockWindows) d.OnShellOrForegroundEvent(hwnd, isShellWake);
                if (!isShellWake && GlassDesk.Interop.Win32.IsDesktopForeground()) SyncDesktopLayerNow();
            }
            else
            {
                Dispatcher.BeginInvoke(() =>
                {
                    foreach (var d in _dockWindows) d.OnShellOrForegroundEvent(hwnd, isShellWake);
                    if (!isShellWake && GlassDesk.Interop.Win32.IsDesktopForeground()) SyncDesktopLayerNow();
                });
            }
        };

        SetupTrayIcon();
        SetupClockWidget();
        RebuildFenceWindows();
        RebuildDockWindows();
        _smartInput.Start();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        ApplySystemSwitches(save: false);

        _scanner.DesktopChanged += () => Dispatcher.BeginInvoke(RefreshDesktopItems);
        _scanner.StartWatching();
        RefreshDesktopItems();

        // 切回桌面已由 0ms 事件即时触发；平时保底间隔放宽至 1000ms（减少 80% 后台空转唤醒）
        _cachedDesktopHost = GlassDesk.Interop.Win32.FindDesktopHostWindow();
        _desktopLayerTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _desktopLayerTimer.Tick += (_, _) => SyncDesktopLayerNow();
        _desktopLayerTimer.Start();
        SyncDesktopLayerNow();

        // 启动后 6 秒执行一次轻量垃圾回收，释放 73 项图标冷扫描期的一次性临时托管对象
        var trimOnce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        trimOnce.Tick += (_, _) =>
        {
            trimOnce.Stop();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        };
        trimOnce.Start();

        var (enHkl, zhHkl) = SmartInputService.DiscoverInstalledLayouts();
        Log($"Ready v1.0.0: layout={_config.LayoutMode}, theme={_config.ThemePreset}, fences={_fenceWindows.Count}, docks={_dockWindows.Count}, items={_lastItemCount}, autoIme={_config.AutoSwitchInputMethod} (EN=0x{enHkl.ToInt64():X8}, ZH=0x{zhHkl.ToInt64():X8}, mem={_config.AppLastInputMemory.Count}), releaseWorkArea={_config.ReleaseTaskbarWorkArea}");
    }

    private void SyncDesktopLayerNow()
    {
        // 主屏全屏游戏中完全静默休眠，绝不触发任何桌面 Z-order 系统调用干扰游戏帧率
        if (DockWindow.IsPrimaryInFullscreenGame) return;

        if (_cachedDesktopHost == IntPtr.Zero || !GlassDesk.Interop.Win32.IsWindowVisible(_cachedDesktopHost))
            _cachedDesktopHost = GlassDesk.Interop.Win32.FindDesktopHostWindow();
        if (_cachedDesktopHost == IntPtr.Zero) return;

        // 先放时钟再放盒子，都紧贴在 Progman 正上方（相邻指针 O(1) 命中时直接 0 系统调用返回）
        _clockWindow?.SyncAboveDesktopHost(_cachedDesktopHost);
        foreach (var f in _fenceWindows) f.SyncAboveDesktopHost(_cachedDesktopHost);
    }

    private void StartWakeListener()
    {
        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeCts = new CancellationTokenSource();
            var token = _wakeCts.Token;
            Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (_wakeEvent.WaitOne(500))
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            foreach (var d in _dockWindows) d.EnsureVisibleNow();
                            OpenSettings();
                        });
                    }
                }
            }, token);
        }
        catch { }
    }

    private static string BuildScreenListSignature() =>
        string.Join("|", Forms.Screen.AllScreens.OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select(s => $"{s.DeviceName}:{s.Primary}"));

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // 远程桌面(UU远程/向日葵/RDP)连入或断开时 1 秒内会连发多次 DisplaySettingsChanged，
        // 统一 400ms 防抖合并，防止连环重算或与跨屏拖拽竞争卡顿
        Dispatcher.BeginInvoke(() =>
        {
            if (_displayDebounceTimer == null)
            {
                _displayDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                _displayDebounceTimer.Tick += (_, _) =>
                {
                    _displayDebounceTimer.Stop();
                    ApplyDisplaySettingsChange();
                };
            }
            _displayDebounceTimer.Stop();
            _displayDebounceTimer.Start();
        });
    }

    private void ApplyDisplaySettingsChange()
    {
        string nextSig = BuildScreenListSignature();
        // 仅在真正热插拔显示器时才重建 Dock；远程切 DPI 或游戏改分辨率时仅静默重算坐标
        if (nextSig != _dockScreenSig)
        {
            RebuildDockWindows();
            foreach (var d in _dockWindows) d.ConfigureTray();
        }
        else
        {
            foreach (var d in _dockWindows) d.ResizeAndReposition(force: true);
        }
        SyncDesktopLayerNow();
    }

    internal static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.ConfigDirectory);
            string logPath = Path.Combine(ConfigStore.ConfigDirectory, "glassdesk.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 262144)
            {
                var tail = File.ReadLines(logPath).TakeLast(200).ToList();
                File.WriteAllLines(logPath, tail);
            }
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private void ClampFencesIntoPrimaryScreen(double workW, double workH)
    {
        bool changed = false;
        var allScreens = Forms.Screen.AllScreens;
        foreach (var f in _config.Fences)
        {
            double cx = f.Left + f.Width / 2.0;
            double cy = f.Top + f.Height / 2.0;
            bool insideAny = allScreens.Any(s =>
            {
                var (sx, sy) = GlassDesk.Interop.Win32.GetMonitorDpiScale(s.Bounds.Left + 32, s.Bounds.Top + 32);
                return cx >= s.Bounds.Left / sx && cx <= s.Bounds.Right / sx
                    && cy >= s.Bounds.Top / sy && cy <= s.Bounds.Bottom / sy;
            });
            if (insideAny) continue;

            if (f.Width > workW - 32) { f.Width = Math.Max(300, workW * 0.25); changed = true; }
            if (f.Height > workH - 110) { f.Height = Math.Max(220, (workH - 120) * 0.45); changed = true; }
            f.Left = Math.Clamp(f.Left, 16, Math.Max(16, workW - f.Width - 20));
            f.Top = Math.Clamp(f.Top, 16, Math.Max(16, workH - f.Height - 80));
            changed = true;
        }
        if (changed) ConfigStore.Save(_config);
    }

    private (double Width, double Height) GetPrimaryLogicalSize()
    {
        double w = SystemParameters.PrimaryScreenWidth;
        double h = SystemParameters.PrimaryScreenHeight;
        return (w > 400 ? w : 1707, h > 300 ? h : 960);
    }

    private void SetupClockWidget()
    {
        _clockWindow = new ClockWidgetWindow(_config, SaveConfig, OpenSettings);
        if (_config.ShowDesktopClock) _clockWindow.Show();
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Text = "GlassDesk v1.0.0 · 液态玻璃桌面与智能输入法",
            Icon = CreateGlassTrayIcon(),
            Visible = true,
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("⚙ 打开控制中心", null, (_, _) => Dispatcher.Invoke(OpenSettings));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("💎 纯白冰晶主题", null, (_, _) => Dispatcher.Invoke(() => QuickTheme("crystal", 0.22, 0.65)));
        menu.Items.Add("🌸 樱雾粉紫主题", null, (_, _) => Dispatcher.Invoke(() => QuickTheme("sakura", 0.26, 0.68)));
        menu.Items.Add("🌌 暗夜黑曜主题", null, (_, _) => Dispatcher.Invoke(() => QuickTheme("obsidian", 0.46, 0.44)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("✨ 切换单盒多标签布局", null, (_, _) => Dispatcher.Invoke(() => SwitchLayoutMode("tabbed")));
        menu.Items.Add("📐 切换左右双盒布局", null, (_, _) => Dispatcher.Invoke(() => SwitchLayoutMode("dual")));
        menu.Items.Add("🧩 切换四盒展开布局", null, (_, _) => Dispatcher.Invoke(() => SwitchLayoutMode("quad")));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("🛡 恢复系统原生任务栏与图标", null, (_, _) => Dispatcher.Invoke(RestoreNativeDesktop));
        menu.Items.Add("❌ 安全退出 GlassDesk", null, (_, _) => Dispatcher.Invoke(ExitCleanly));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(OpenSettings);
    }

    private void QuickTheme(string preset, double opacity, double glow)
    {
        _config.ThemePreset = preset;
        _config.GlassOpacity = opacity;
        _config.BorderGlow = glow;
        ApplyVisuals(rebuildItems: true);
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    private static Icon CreateGlassTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(2, 2, 28, 28),
                System.Drawing.Color.FromArgb(255, 130, 188, 255),
                System.Drawing.Color.FromArgb(255, 206, 156, 255),
                45f);
            using var path = RoundedRect(new Rectangle(2, 2, 28, 28), 8);
            g.FillPath(bgBrush, path);

            using var whitePen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(230, 255, 255, 255), 2f);
            g.DrawRectangle(whitePen, 8, 8, 6, 6);
            g.DrawRectangle(whitePen, 18, 8, 6, 6);
            g.DrawRectangle(whitePen, 8, 18, 16, 5);
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            GlassDesk.Interop.Win32.DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void RebuildFenceWindows()
    {
        foreach (var w in _fenceWindows)
        {
            try { w.Close(); } catch { }
        }
        _fenceWindows.Clear();

        foreach (var fence in _config.Fences)
        {
            var win = new FenceWindow(
                fence,
                _config,
                SaveConfigDebounced,
                MoveItemToCategory,
                PinToDock,
                HideDesktopItem,
                OpenSettings,
                DeleteFence);
            win.Show();
            _fenceWindows.Add(win);
        }
    }

    private void RebuildDockWindows()
    {
        foreach (var d in _dockWindows)
        {
            try { d.Close(); } catch { }
        }
        _dockWindows.Clear();
        _dockScreenSig = BuildScreenListSignature();

        // 为每一块显示器创建同步外观的液态玻璃悬浮 Dock（主屏带托盘合并，副屏同样完整生效）
        foreach (var screen in Forms.Screen.AllScreens.OrderByDescending(s => s.Primary))
        {
            var dock = new DockWindow(
                _config,
                screen.DeviceName,
                screen.Primary,
                OpenSettings,
                () =>
                {
                    SaveConfig();
                    foreach (var other in _dockWindows) other.ApplyVisualStyle(rebuildItems: false);
                    _settingsWindow?.SyncFromConfig(_lastItemCount);
                },
                onTrayStateChanged: () =>
                {
                    foreach (var other in _dockWindows) other.ResizeAndReposition(force: true);
                },
                onAfterShowDesktop: SyncDesktopLayerNow,
                smartInput: _smartInput,
                onExplorerRestarted: HandleExplorerRestarted);
            // 若该屏正处于全屏游戏，启动时不强制 Show()（已在后台预热图标，按 Win 键 0ms 完整弹出）
            if (_config.EnableDock && !(_config.DockAutoHideInFullscreen && GlassDesk.Interop.Win32.IsScreenCoveredByFullscreen(screen.Bounds, (uint)Environment.ProcessId, screen.Primary)))
            {
                dock.Show();
            }
            _dockWindows.Add(dock);
        }
    }

    private void RefreshDesktopItems()
    {
        var entries = _scanner.Scan(_config);
        _lastItemCount = entries.Count;
        var grouped = entries.GroupBy(e => e.FenceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DesktopEntry>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var win in _fenceWindows)
        {
            win.UpdateAllCategories(grouped);
        }
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    private void MoveItemToCategory(string fileName, string targetCategoryId)
    {
        _config.ItemAssignments[fileName] = targetCategoryId;
        SaveConfig();
        RefreshDesktopItems();
    }

    private void PinToDock(string displayName, string fullPath)
    {
        if (!_config.PinnedApps.Any(p => p.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            _config.PinnedApps.Add(new DockPinItem { Name = displayName, Path = fullPath });
            SaveConfig();
            foreach (var d in _dockWindows) d.ForceRefresh();
        }
    }

    private void HideDesktopItem(string fileName)
    {
        _config.HiddenItems.Add(fileName);
        SaveConfig();
        RefreshDesktopItems();
    }

    private void DeleteFence(FenceConfig fence)
    {
        if (_config.Fences.Count <= 1) return;
        _config.Fences.Remove(fence);
        SaveConfig();
        RebuildFenceWindows();
        RefreshDesktopItems();
    }

    private void SwitchLayoutMode(string layoutMode)
    {
        var (w, h) = GetPrimaryLogicalSize();
        _config.LayoutMode = layoutMode;
        _config.Fences = ConfigStore.BuildFencesForLayout(layoutMode, w, h);
        SaveConfig();
        RebuildFenceWindows();
        RefreshDesktopItems();
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    private void SetAllCollapsed(bool collapsed)
    {
        foreach (var win in _fenceWindows) win.SetCollapsed(collapsed);
        SaveConfig();
    }

    private void ApplyVisuals(bool rebuildItems)
    {
        SaveConfigDebounced();
        foreach (var win in _fenceWindows) win.ApplyVisualStyle(rebuildItems);
        foreach (var dock in _dockWindows) dock.ApplyVisualStyle(rebuildItems);
    }

    private void ApplySystemSwitches(bool save = true)
    {
        if (save) SaveConfig();
        IconHelper.ClearCache();

        if (_clockWindow != null)
        {
            if (_config.ShowDesktopClock) _clockWindow.Show();
            else _clockWindow.Hide();
        }

        foreach (var win in _fenceWindows) win.ApplyVisualStyle(rebuildItems: true);
        RefreshDesktopItems();
        foreach (var dock in _dockWindows)
        {
            dock.ApplyVisualStyle(rebuildItems: true);
            dock.ConfigureTray();
        }

        _smartInput?.SyncConfigState();
        TaskbarManager.SetDesktopIconsVisible(!_config.HideNativeDesktopIcons);

        string exePath = Environment.ProcessPath ?? string.Empty;
        if (save && _config.StartWithWindows != TaskbarManager.IsAutoStartEnabled() && exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            TaskbarManager.SetAutoStart(_config.StartWithWindows, exePath);
        }
    }

    private void RestoreNativeDesktop()
    {
        _config.HideNativeTaskbar = false;
        _config.HideNativeDesktopIcons = false;
        SaveConfig();
        foreach (var dock in _dockWindows) dock.ConfigureTray();
        TaskbarManager.SetDesktopIconsVisible(true);
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    private void MoveFencesToNextScreen()
    {
        var screens = Forms.Screen.AllScreens;
        if (screens.Length < 2 || _fenceWindows.Count == 0) return;

        var primary = Forms.Screen.PrimaryScreen ?? screens[0];
        var firstWin = _fenceWindows[0];
        IntPtr firstHwnd = new System.Windows.Interop.WindowInteropHelper(firstWin).Handle;
        bool currentlyOnPrimary = true;
        if (firstHwnd != IntPtr.Zero && GlassDesk.Interop.Win32.GetWindowRect(firstHwnd, out var fr))
        {
            int cx = (fr.Left + fr.Right) / 2;
            int cy = (fr.Top + fr.Bottom) / 2;
            currentlyOnPrimary = primary.Bounds.Contains(cx, cy);
        }
        var target = currentlyOnPrimary
            ? screens.First(s => !s.Primary)
            : primary;

        var (sx, sy) = GlassDesk.Interop.Win32.GetMonitorDpiScale(target.Bounds.Left + 32, target.Bounds.Top + 32);
        int topPhys = Math.Clamp(target.Bounds.Top + (int)Math.Round(54 * sy), target.Bounds.Top + 32, Math.Max(target.Bounds.Top + 32, target.Bounds.Bottom - (int)Math.Round(640 * sy)));
        // 若为竖屏高画布副屏（如 Y=-1997..1443），优先放到与主屏视线齐平的 Y≈40 附近，避免跑到最顶端看不见
        if (target.Bounds.Top < -200 && target.Bounds.Bottom > 800)
        {
            topPhys = Math.Clamp(24, target.Bounds.Top + 48, target.Bounds.Bottom - (int)Math.Round(640 * sy));
        }

        for (int i = 0; i < _fenceWindows.Count; i++)
        {
            var win = _fenceWindows[i];
            int boxPhysW = (int)Math.Round(win.Fence.Width * sx);
            int targetPhysX = target.Bounds.Left + Math.Max(20, target.Bounds.Width - boxPhysW - (int)Math.Round(28 * sx));
            int targetPhysY = topPhys + i * (int)Math.Round(32 * sy);
            win.MoveToPhysicalPosition(targetPhysX, targetPhysY);
        }
    }

    private void OpenSettings()
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(
                _config,
                ApplyVisuals,
                () => ApplySystemSwitches(save: true),
                SwitchLayoutMode,
                SetAllCollapsed,
                RefreshDesktopItems,
                MoveFencesToNextScreen,
                RestoreNativeDesktop,
                ExitCleanly);
        }
        _settingsWindow.SyncFromConfig(_lastItemCount);
        _settingsWindow.Show();
        if (_settingsWindow.WindowState == WindowState.Minimized)
            _settingsWindow.WindowState = WindowState.Normal;
        _settingsWindow.Activate();
        IntPtr sh = new System.Windows.Interop.WindowInteropHelper(_settingsWindow).Handle;
        if (sh != IntPtr.Zero) GlassDesk.Interop.Win32.BringWindowToFrontReliable(sh);
    }

    private void SaveConfig()
    {
        _saveDebounceTimer?.Stop();
        _pendingConfigSave = false;
        ConfigStore.Save(_config);
    }

    /// <summary>
    /// 滑块连续拖动时 300ms 防抖落盘，消除高频同步写文件引起的微卡顿；退出时强制刷盘。
    /// </summary>
    private void SaveConfigDebounced()
    {
        _pendingConfigSave = true;
        if (_saveDebounceTimer == null)
        {
            _saveDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _saveDebounceTimer.Tick += (_, _) =>
            {
                _saveDebounceTimer.Stop();
                if (_pendingConfigSave)
                {
                    _pendingConfigSave = false;
                    ConfigStore.Save(_config);
                }
            };
        }
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void HandleExplorerRestarted()
    {
        Log("Explorer restarted (TaskbarCreated): re-syncing desktop layer & dual-screen docks.");
        _cachedDesktopHost = GlassDesk.Interop.Win32.FindDesktopHostWindow();
        TaskbarManager.SetDesktopIconsVisible(!_config.HideNativeDesktopIcons);
        SyncDesktopLayerNow();
        foreach (var d in _dockWindows) d.OnExplorerRestarted();
    }

    private void ExitCleanly()
    {
        if (_pendingConfigSave) SaveConfig();
        _saveDebounceTimer?.Stop();
        _displayDebounceTimer?.Stop();
        _desktopLayerTimer?.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _wakeCts?.Cancel();
        _wakeEvent?.Dispose();
        _scanner.Dispose();
        _smartInput?.Dispose();
        TaskbarManager.EnsureTaskbarRestoredOnExit();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        try { _clockWindow?.Close(); } catch { }
        foreach (var win in _fenceWindows)
        {
            try { win.Close(); } catch { }
        }
        foreach (var dock in _dockWindows)
        {
            try { dock.Close(); } catch { }
        }
        Shutdown();
    }
}

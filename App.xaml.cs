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
/// GlassDesk v1.1.0 主应用入口：支持主/副多屏液态 Dock 联动、单实例唤醒护栏与零内存泄漏托盘合并。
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
    private System.Windows.Threading.DispatcherTimer? _postFgDesktopRecheckTimer;
    private System.Windows.Threading.DispatcherTimer? _idleMemoryTrimTimer;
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
        Log($"Startup v1.1.0 (ZeroGpuSoftwareOnly, os={(GlassDesk.Interop.Win32.IsWindows11 ? "Win11" : "Win10")}) screens={Forms.Screen.AllScreens.Length}, primary={workW}x{workH}");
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
            void HandleFg()
            {
                foreach (var d in _dockWindows) d.OnShellOrForegroundEvent(hwnd, isShellWake);
                if (!isShellWake)
                {
                    // 双向 0ms 瞬时同步：按 Win+D/回桌面立刻浮到壁纸上方；切回普通软件立刻沉回窗口下方，绝不挡鼠标与标题栏
                    SyncDesktopLayerNow();
                    if (!GlassDesk.Interop.Win32.IsDesktopForeground())
                    {
                        // 复用单一防抖计时器兜底 Win10 从 Win+D 退回软件后 desktopHost 的短暂延迟回落（零分配）
                        if (_postFgDesktopRecheckTimer == null)
                        {
                            _postFgDesktopRecheckTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
                            _postFgDesktopRecheckTimer.Tick += (_, _) =>
                            {
                                _postFgDesktopRecheckTimer.Stop();
                                SyncDesktopLayerNow();
                            };
                        }
                        _postFgDesktopRecheckTimer.Stop();
                        _postFgDesktopRecheckTimer.Start();
                    }
                }
            }

            if (Dispatcher.CheckAccess()) HandleFg();
            else Dispatcher.BeginInvoke(HandleFg);
        };

        // 若为全新电脑首次启动，先按本机真实桌面项目智能生成最贴合的分类列表（绝不生搬硬套固定个人分类）
        if (!_config.CategoriesInitializedFromDesktop)
        {
            ApplyAdaptiveCategoriesFromDesktop(clearManualAssignments: false, saveAndRebuild: false);
        }

        SetupTrayIcon();
        SetupClockWidget();
        RebuildFenceWindows();
        RebuildDockWindows();
        _smartInput.Start();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        ApplySystemSwitches(save: false);

        _scanner.DesktopChanged += () => Dispatcher.BeginInvoke(RefreshDesktopItems);
        _scanner.StartWatching();
        RefreshDesktopItems();

        // 切回桌面已由 0ms WinEvent 即时直驱；平时保底间隔放宽至 2500ms 极限省电
        _cachedDesktopHost = GlassDesk.Interop.Win32.FindDesktopHostWindow();
        _desktopLayerTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _desktopLayerTimer.Tick += (_, _) => SyncDesktopLayerNow();
        _desktopLayerTimer.Start();
        SyncDesktopLayerNow();

        // 启动后 6 秒首次温和清理冷扫描临时对象，随后每 8 分钟在非游戏空闲态温和整理 Gen2/LOH，防止长时运行内存累积
        _idleMemoryTrimTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _idleMemoryTrimTimer.Tick += (_, _) =>
        {
            if (_idleMemoryTrimTimer.Interval < TimeSpan.FromMinutes(1))
                _idleMemoryTrimTimer.Interval = TimeSpan.FromMinutes(8);
            if (!DockWindow.IsPrimaryInFullscreenGame)
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        };
        _idleMemoryTrimTimer.Start();

        var (enHkl, zhHkl) = SmartInputService.DiscoverInstalledLayouts();
        Log($"Ready v1.1.0: layout={_config.LayoutMode}, theme={_config.ThemePreset}, ink={_config.DockInkMode}, group={_config.GroupSameAppWindows}, mag={_config.DockMagnifyEnabled}({_config.DockMagnifyScale:0.00}x), fences={_fenceWindows.Count}, docks={_dockWindows.Count}, items={_lastItemCount}, autoIme={_config.AutoSwitchInputMethod} (EN=0x{enHkl.ToInt64():X8}, ZH=0x{zhHkl.ToInt64():X8}, mem={_config.AppLastInputMemory.Count}), releaseWorkArea={_config.ReleaseTaskbarWorkArea}");
    }

    private void SyncDesktopLayerNow()
    {
        // 主屏全屏游戏中完全静默休眠，绝不触发任何桌面 Z-order 系统调用干扰游戏帧率
        if (DockWindow.IsPrimaryInFullscreenGame) return;

        if (!GlassDesk.Interop.Win32.IsValidDesktopHost(_cachedDesktopHost))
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
        var (w, h) = GetPrimaryLogicalSize();
        ClampFencesIntoPrimaryScreen(w, h);
        foreach (var f in _fenceWindows) f.RefreshConsoleStripForDisplayChange();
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
            Text = "GlassDesk v1.1.0 · 液态玻璃桌面与智能输入法",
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
                DeleteFence,
                RenameCategory,
                CreateCategory,
                DeleteCategory,
                HandleDesktopFilesChanged);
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

    private void RenameCategory(string categoryId, string newTitle)
    {
        if (!ConfigStore.RenameCategory(_config, categoryId, newTitle)) return;
        SaveConfig();
        foreach (var win in _fenceWindows) win.ApplyVisualStyle(rebuildItems: true);
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    private CategoryDef? CreateCategory(string title, FenceConfig? hostFence)
    {
        int prevFenceCount = _config.Fences.Count;
        var created = ConfigStore.CreateCategory(_config, title, hostFence);
        if (created == null) return null;
        SaveConfig();
        if (_config.Fences.Count != prevFenceCount)
            RebuildFenceWindows();
        RefreshDesktopItems();
        _settingsWindow?.SyncFromConfig(_lastItemCount);
        return created;
    }

    private void DeleteCategory(string categoryId)
    {
        int prevFenceCount = _config.Fences.Count;
        if (!ConfigStore.DeleteCategory(_config, categoryId)) return;
        SaveConfig();
        if (_config.Fences.Count != prevFenceCount)
            RebuildFenceWindows();
        RefreshDesktopItems();
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    private void HandleDesktopFilesChanged(string? oldFileName, string? newFileName, string? targetCategoryId)
    {
        if (!string.IsNullOrWhiteSpace(oldFileName))
        {
            if (_config.ItemAssignments.Remove(oldFileName, out var oldCat) && !string.IsNullOrWhiteSpace(newFileName))
                _config.ItemAssignments[newFileName] = oldCat;
            else if (!string.IsNullOrWhiteSpace(newFileName) && !string.IsNullOrWhiteSpace(targetCategoryId))
                _config.ItemAssignments[newFileName] = targetCategoryId;
        }
        else if (!string.IsNullOrWhiteSpace(newFileName) && !string.IsNullOrWhiteSpace(targetCategoryId))
        {
            _config.ItemAssignments[newFileName] = targetCategoryId;
        }
        SaveConfig();
        RefreshDesktopItems();
    }

    private void SwitchLayoutMode(string layoutMode)
    {
        var (w, h) = GetPrimaryLogicalSize();
        _config.LayoutMode = layoutMode;
        _config.Fences = ConfigStore.BuildFencesForLayout(
            layoutMode, w, h, _config.IconSize, _config.ConsoleStripShowCardNames,
            _config.ConsoleStripIconSize, _config.ConsoleStripVisibleCount,
            _config.ConsoleStripHeaderFontSize, _config.ConsoleStripAppNameFontSize,
            _config.Categories);
        SaveConfig();
        RebuildFenceWindows();
        RefreshDesktopItems();
        _settingsWindow?.SyncFromConfig(_lastItemCount);
    }

    /// <summary>
    /// 按当前电脑的真实桌面文件与软件，动态生成最贴合该电脑的分类并重排当前布局（老配置可手动点击一键重分类触发）。
    /// </summary>
    private void ApplyAdaptiveCategoriesFromDesktop(bool clearManualAssignments, bool saveAndRebuild)
    {
        if (clearManualAssignments) _config.ItemAssignments.Clear();
        var rawEntries = _scanner.Scan(_config);
        var adaptive = DesktopScanner.BuildAdaptiveCategories(rawEntries);
        _config.Categories = adaptive;
        _config.CategoriesInitializedFromDesktop = true;

        var (w, h) = GetPrimaryLogicalSize();
        _config.Fences = ConfigStore.BuildFencesForLayout(
            _config.LayoutMode, w, h, _config.IconSize, _config.ConsoleStripShowCardNames,
            _config.ConsoleStripIconSize, _config.ConsoleStripVisibleCount,
            _config.ConsoleStripHeaderFontSize, _config.ConsoleStripAppNameFontSize,
            _config.Categories);

        if (saveAndRebuild)
        {
            SaveConfig();
            RebuildFenceWindows();
            RefreshDesktopItems();
            _settingsWindow?.SyncFromConfig(_lastItemCount);
        }
        else
        {
            SaveConfig();
        }
    }

    private void SetAllCollapsed(bool collapsed)
    {
        foreach (var win in _fenceWindows) win.SetCollapsed(collapsed);
        SaveConfig();
    }

    private void ApplyVisuals(bool rebuildItems)
    {
        SaveConfigDebounced();
        _clockWindow?.ApplyVisualStyle();
        foreach (var win in _fenceWindows) win.ApplyVisualStyle(rebuildItems);
        foreach (var dock in _dockWindows) dock.ApplyVisualStyle(rebuildItems);
    }

    private void ApplySystemSwitches(bool save = true)
    {
        if (save) SaveConfig();
        IconHelper.ClearCache();

        if (_clockWindow != null)
        {
            _clockWindow.ApplyVisualStyle();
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
        double targetLogicalW = Math.Max(640, target.Bounds.Width / Math.Max(0.5, sx));
        double targetLogicalH = Math.Max(480, target.Bounds.Height / Math.Max(0.5, sy));
        int topPhys = Math.Clamp(target.Bounds.Top + (int)Math.Round(54 * sy), target.Bounds.Top + 32, Math.Max(target.Bounds.Top + 32, target.Bounds.Bottom - (int)Math.Round(640 * sy)));
        // 若为竖屏高画布副屏（如 Y=-1997..1443），优先放到与主屏视线齐平的 Y≈40 附近，避免跑到最顶端看不见
        if (target.Bounds.Top < -200 && target.Bounds.Bottom > 800)
        {
            topPhys = Math.Clamp(24, target.Bounds.Top + 48, target.Bounds.Bottom - (int)Math.Round(640 * sy));
        }

        if (_fenceWindows.All(w => w.IsQuadStripMode))
        {
            // 四条独立横条整体移至目标屏时，按目标屏逻辑尺寸重算 2×2（宽屏）或纵向错落（竖屏）排布，绝不叠成一团
            var planned = ResponsiveLayout.BuildFencesForLayout(
                "quadstrip", targetLogicalW, targetLogicalH, _config.IconSize, _config.ConsoleStripShowCardNames,
                _config.ConsoleStripIconSize, _config.ConsoleStripVisibleCount,
                _config.ConsoleStripHeaderFontSize, _config.ConsoleStripAppNameFontSize);
            bool tallPortrait = target.Bounds.Top < -200 && target.Bounds.Bottom > 800;
            for (int i = 0; i < _fenceWindows.Count; i++)
            {
                var win = _fenceWindows[i];
                var plan = planned[Math.Min(i, planned.Count - 1)];
                win.Width = plan.Width;
                win.Height = plan.Height;
                win.Fence.Width = plan.Width;
                win.Fence.Height = plan.Height;
                int targetPhysX = target.Bounds.Left + (int)Math.Round(plan.Left * sx);
                int targetPhysY = tallPortrait
                    ? Math.Clamp((int)Math.Round(40 + i * (plan.Height + 16) * sy), target.Bounds.Top + 40, target.Bounds.Bottom - (int)Math.Round(plan.Height * sy) - 60)
                    : target.Bounds.Top + (int)Math.Round(plan.Top * sy);
                win.MoveToPhysicalPosition(targetPhysX, targetPhysY);
                win.RefreshConsoleStripForDisplayChange();
            }
            return;
        }

        for (int i = 0; i < _fenceWindows.Count; i++)
        {
            var win = _fenceWindows[i];
            if (win.IsConsoleStripMode)
            {
                // 跨屏移动 PS4/PS5 横条时按目标屏真实分辨率重算黄金宽度与高度并居中，绝不爆出窄屏/竖屏
                var m = ResponsiveLayout.ComputeConsoleStripMetrics(
                    win.IsPs5StripMode, targetLogicalW, targetLogicalH,
                    _config.ConsoleStripIconSize, _config.ConsoleStripVisibleCount, _config.ConsoleStripShowCardNames,
                    autoWidthFraction: 1.0,
                    headerFontPx: _config.ConsoleStripHeaderFontSize,
                    appNameFontPx: _config.ConsoleStripAppNameFontSize);
                win.Width = m.WindowWidth;
                win.Height = m.WindowHeight;
                win.Fence.Width = m.WindowWidth;
                win.Fence.Height = m.WindowHeight;
                int boxPhysW = (int)Math.Round(m.WindowWidth * sx);
                int targetPhysX = target.Bounds.Left + Math.Max(16, (target.Bounds.Width - boxPhysW) / 2);
                int targetPhysY = target.Bounds.Top < -200 && target.Bounds.Bottom > 800
                    ? Math.Clamp(80, target.Bounds.Top + 48, target.Bounds.Bottom - (int)Math.Round(m.WindowHeight * sy) - 60)
                    : target.Bounds.Top + (int)Math.Round(m.WindowTop * sy);
                win.MoveToPhysicalPosition(targetPhysX, targetPhysY);
                win.RefreshConsoleStripForDisplayChange();
                continue;
            }
            int regPhysW = (int)Math.Round(win.Fence.Width * sx);
            int regX = target.Bounds.Left + Math.Max(20, target.Bounds.Width - regPhysW - (int)Math.Round(28 * sx));
            int regY = topPhys + i * (int)Math.Round(32 * sy);
            win.MoveToPhysicalPosition(regX, regY);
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
                () => ApplyAdaptiveCategoriesFromDesktop(clearManualAssignments: true, saveAndRebuild: true),
                name => CreateCategory(name, _config.Fences.FirstOrDefault()),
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

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _clockWindow?.SampleWallpaperLuminanceIfNeeded(force: true);
                foreach (var f in _fenceWindows) f.SampleWallpaperLuminanceIfNeeded(force: true);
            });
        }
    }

    private void ExitCleanly()
    {
        if (_pendingConfigSave) SaveConfig();
        _saveDebounceTimer?.Stop();
        _displayDebounceTimer?.Stop();
        _desktopLayerTimer?.Stop();
        _postFgDesktopRecheckTimer?.Stop();
        _idleMemoryTrimTimer?.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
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

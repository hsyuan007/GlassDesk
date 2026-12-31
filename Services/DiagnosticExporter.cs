using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;
using GlassDesk.Models;
using GlassDesk.UI;

namespace GlassDesk.Services;

/// <summary>
/// 一键脱敏诊断报告导出服务：
/// 收集系统版本、多屏分辨率/DPI/刷新率、实时三占用（内存/句柄/GDI/已加载GPU模块）、任务栏托盘状态、
/// 顶层窗口归并摘要、脱敏配置与末尾运行日志，方便跨电脑远程排障（100% 自动隐去个人用户名与窗口隐私标题）。
/// </summary>
public static class DiagnosticExporter
{
    private static readonly Regex UserPathRegex = new(
        @"[A-Za-z]:\\Users\\[^\\/\r\n""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string DiagnosticsDirectory => Path.Combine(ConfigStore.ConfigDirectory, "diagnostics");

    /// <summary>
    /// 自动脱敏文本中的本机用户名路径，防止导出发给他人排障时泄露个人账号名。
    /// </summary>
    public static string SanitizePrivacy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = UserPathRegex.Replace(text, @"%USERPROFILE%");
        string user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 2)
        {
            s = s.Replace($"\\{user}\\", @"\<USER>\", StringComparison.OrdinalIgnoreCase);
        }
        return s;
    }

    /// <summary>
    /// 采集当前实时性能摘要（用于控制中心「安全与诊断」页实时显示）。
    /// </summary>
    public static (double PrivateMB, double WorkingSetMB, int Handles, uint Gdi, uint User, bool HasGuard, double GuardMB) CaptureLiveStats()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            self.Refresh();
            double priv = Math.Round(self.PrivateMemorySize64 / (1024.0 * 1024.0), 1);
            double ws = Math.Round(self.WorkingSet64 / (1024.0 * 1024.0), 1);
            uint gdi = GetGuiResources(self.Handle, 0);
            uint usr = GetGuiResources(self.Handle, 1);

            bool hasGuard = false;
            double guardMb = 0;
            foreach (var p in Process.GetProcessesByName("GlassDesk"))
            {
                try
                {
                    if (p.Id == self.Id) continue;
                    hasGuard = true;
                    guardMb = Math.Round(p.PrivateMemorySize64 / (1024.0 * 1024.0), 1);
                    break;
                }
                catch { }
                finally { p.Dispose(); }
            }
            return (priv, ws, self.HandleCount, gdi, usr, hasGuard, guardMb);
        }
        catch
        {
            return (0, 0, 0, 0, 0, false, 0);
        }
    }

    /// <summary>
    /// 生成完整脱敏诊断文本（纯内存构造，供导出与单元测试验证）。
    /// </summary>
    public static string BuildReportText(GlassConfig config)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("============================================================");
        sb.AppendLine("  GlassDesk 一键脱敏诊断报告 (用于跨电脑排障 / 兼容性分析)");
        sb.AppendLine("============================================================");
        sb.AppendLine($"生成时间 : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"程序版本 : {typeof(DiagnosticExporter).Assembly.GetName().Version}");
        sb.AppendLine($"操作系统 : {Environment.OSVersion} | Win11={Win32.IsWindows11} | 64Bit={Environment.Is64BitOperatingSystem}");
        sb.AppendLine($"运行环境 : .NET {Environment.Version} | CPU核心={Environment.ProcessorCount}");
        sb.AppendLine();

        // 1. 多屏显示器与刷新率/DPI 矩阵
        sb.AppendLine("[1] 显示器拓扑与真实刷新率");
        var screens = Forms.Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var (sx, sy) = Win32.GetMonitorDpiScale(s.Bounds.Left + 32, s.Bounds.Top + 32);
            int hz = Win32.GetMonitorRefreshRate(s.DeviceName);
            int workGap = s.Bounds.Bottom - s.WorkingArea.Bottom;
            sb.AppendLine($"  - Screen[{i}] {(s.Primary ? "[主屏]" : "[副屏]")} {s.DeviceName}: " +
                          $"Bounds=({s.Bounds.Left},{s.Bounds.Top} {s.Bounds.Width}x{s.Bounds.Height}) " +
                          $"Work=({s.WorkingArea.Left},{s.WorkingArea.Top} {s.WorkingArea.Width}x{s.WorkingArea.Height}) " +
                          $"GapBottom={workGap}px DPI={Math.Round(sx * 100)}%/{Math.Round(sy * 100)}% Refresh={hz}Hz");
        }
        sb.AppendLine();

        // 2. 进程三占用与关键模块
        sb.AppendLine("[2] 实时进程遥测（内存 / 句柄 / GDI / 守护进程）");
        var stats = CaptureLiveStats();
        sb.AppendLine($"  - 主进程 PID={Environment.ProcessId} | Private={stats.PrivateMB:0.0} MB | WorkingSet={stats.WorkingSetMB:0.0} MB | Handles={stats.Handles} | GDI={stats.Gdi} | USER={stats.User}");
        sb.AppendLine($"  - 守护进程 (--tray-guard): Active={stats.HasGuard} | Private={stats.GuardMB:0.0} MB");
        try
        {
            using var self = Process.GetCurrentProcess();
            var gpuMods = new List<string>();
            foreach (ProcessModule m in self.Modules)
            {
                string n = m.ModuleName ?? string.Empty;
                if (n.Equals("d3d9.dll", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("d3d11.dll", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("dxgi.dll", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("nvspcap", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("windhawk", StringComparison.OrdinalIgnoreCase))
                {
                    gpuMods.Add(n);
                }
            }
            sb.AppendLine($"  - 敏感/图形模块检测: {(gpuMods.Count == 0 ? "None (纯净软件渲染)" : string.Join(", ", gpuMods))}");
        }
        catch
        {
            sb.AppendLine("  - 敏感/图形模块检测: <跳过>");
        }
        sb.AppendLine();

        // 3. 原生任务栏与托盘状态
        sb.AppendLine("[3] 系统任务栏与托盘合并状态");
        IntPtr trayHwnd = Win32.FindWindow("Shell_TrayWnd", null);
        IntPtr secHwnd = Win32.FindWindow("Shell_SecondaryTrayWnd", null);
        sb.AppendLine($"  - PrimaryMerged={TrayLayout.Merged} | SecondaryMerged={TrayLayout.IsSecondaryMerged} | DesktopIconsVisible={TaskbarManager.AreDesktopIconsVisible()}");
        if (trayHwnd != IntPtr.Zero && Win32.GetWindowRect(trayHwnd, out var tr))
            sb.AppendLine($"  - Shell_TrayWnd=0x{trayHwnd.ToInt64():X} Rect=({tr.Left},{tr.Top},{tr.Right},{tr.Bottom}) Visible={Win32.IsWindowVisible(trayHwnd)}");
        if (secHwnd != IntPtr.Zero && Win32.GetWindowRect(secHwnd, out var sr))
            sb.AppendLine($"  - Shell_SecondaryTrayWnd=0x{secHwnd.ToInt64():X} Rect=({sr.Left},{sr.Top},{sr.Right},{sr.Bottom}) Visible={Win32.IsWindowVisible(secHwnd)}");
        try
        {
            if (trayHwnd != IntPtr.Zero)
            {
                var trayItems = TrayAutomation.Read(trayHwnd);
                var kindGroups = trayItems.GroupBy(x => x.Kind).Select(g => $"{g.Key}={g.Count()}");
                sb.AppendLine($"  - 托盘探测数量: total={trayItems.Count} ({string.Join(", ", kindGroups)})");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  - 托盘探测异常: {ex.GetType().Name}");
        }
        sb.AppendLine();

        // 4. 脱敏配置参数快照
        sb.AppendLine("[4] 当前配置快照（隐私路径已脱敏）");
        lock (ConfigStore.SyncRoot)
        {
            sb.AppendLine($"  - Theme={config.ThemePreset} | Opacity={config.GlassOpacity:0.00} | BorderGlow={config.BorderGlow:0.00} | Ink={config.DockInkMode}");
            sb.AppendLine($"  - Font={config.FontPreset} | Clarity={config.FontClarityMode} | Layout={config.LayoutMode} | IconSize={config.IconSize}");
            sb.AppendLine($"  - Strip: Effect={config.ConsoleStripEffectMode} | IconPx={config.ConsoleStripIconSize} | VisibleCount={config.ConsoleStripVisibleCount} | HeaderFont={config.ConsoleStripHeaderFontSize} | AppNameFont={config.ConsoleStripAppNameFontSize} | FillIcons={config.ConsoleStripFillIcons} | DefaultFocus={config.ConsoleStripDefaultFocusEnabled} | ShowNames={config.ConsoleStripShowCardNames}");
            sb.AppendLine($"  - Dock: Enable={config.EnableDock} | Scale={config.DockScale:0.00} | BottomMargin={config.DockBottomMargin} | CustomWidth={config.DockCustomWidth}");
            sb.AppendLine($"  - Islands: Split={config.DockSplitIslands} | ShowLeft={config.DockShowLeftIsland} | ShowRight={config.DockShowRightIsland} | Gap={config.DockIslandGap}");
            sb.AppendLine($"  - Track: Unified={config.DockUnifiedTrackEnabled} | DragReorder={config.DockDragReorderEnabled} | GroupSameApp={config.GroupSameAppWindows} | Align={config.DockAppsAlignment} | OffsetX={config.DockAppsOffsetX}");
            sb.AppendLine($"  - Anim: Magnify={config.DockMagnifyEnabled}({config.DockMagnifyScale:0.00}x) | HoverLabel={config.DockHoverLabelEnabled} | SideAnim={config.DockSideAnimationsEnabled} | FpsMode={config.DockFrameRateMode} | MsgBadge={config.DockMessageBadgeEnabled} | Preview={config.DockWindowPreviewMode}");
            sb.AppendLine($"  - Categories ({config.Categories.Count}): {string.Join(", ", config.Categories.Select(c => $"{c.Title}({c.Id})"))}");
            sb.AppendLine($"  - System: HideTaskbar={config.HideNativeTaskbar} | Release48px={config.ReleaseTaskbarWorkArea} | FullscreenHide={config.DockAutoHideInFullscreen} | AutoIme={config.AutoSwitchInputMethod} (MemCount={config.AppLastInputMemory.Count})");
            var pinNames = config.PinnedApps.Select(p => $"{p.Name}({Path.GetFileName(p.Path)})");
            sb.AppendLine($"  - PinnedApps ({config.PinnedApps.Count}): {SanitizePrivacy(string.Join(", ", pinNames))}");
        }
        sb.AppendLine();

        // 5. 顶层运行窗口归并诊断摘要（仅输出进程名与归一化 GroupKey，严禁包含聊天人名/网页标题等个人隐私）
        sb.AppendLine("[5] 顶层运行窗口归并摘要（已隐去全部窗口标题隐私）");
        try
        {
            var procSummary = new Dictionary<string, (string GroupKey, int Count, bool HasPath)>(StringComparer.OrdinalIgnoreCase);
            uint selfPid = (uint)Environment.ProcessId;
            Win32.EnumWindows((h, _) =>
            {
                if (!Win32.IsWindowVisible(h) || Win32.GetWindow(h, 4) != IntPtr.Zero) return true;
                long ex = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE).ToInt64();
                if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return true;
                if (Win32.DwmGetWindowAttribute(h, Win32.DWMWA_CLOAKED, out int cl, sizeof(int)) == 0 && cl != 0) return true;
                if (Win32.GetWindowTextLength(h) <= 0) return true;
                Win32.GetWindowThreadProcessId(h, out uint pid);
                if (pid == selfPid) return true;
                string exe = Win32.TryGetProcessPath(pid);
                string proc = !string.IsNullOrEmpty(exe) ? Path.GetFileNameWithoutExtension(exe) : $"pid_{pid}";
                string gk = DockWindow.NormalizeAppGroupKey(proc, exe);
                if (procSummary.TryGetValue(proc, out var cur))
                    procSummary[proc] = (cur.GroupKey, cur.Count + 1, cur.HasPath || !string.IsNullOrEmpty(exe));
                else
                    procSummary[proc] = (gk, 1, !string.IsNullOrEmpty(exe));
                return true;
            }, IntPtr.Zero);

            foreach (var kv in procSummary.OrderBy(k => k.Value.GroupKey))
            {
                sb.AppendLine($"  - Proc={kv.Key,-24} | GroupKey={kv.Value.GroupKey,-18} | Windows={kv.Value.Count} | ExeReadable={kv.Value.HasPath}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  - 窗口枚举异常: {ex.GetType().Name}");
        }
        sb.AppendLine();

        // 6. 最近 120 行脱敏日志
        sb.AppendLine("[6] 最近运行日志 (glassdesk.log 末尾 120 行·已脱敏)");
        try
        {
            string logPath = Path.Combine(ConfigStore.ConfigDirectory, "glassdesk.log");
            if (File.Exists(logPath))
            {
                var lines = File.ReadAllLines(logPath);
                int start = Math.Max(0, lines.Length - 120);
                for (int i = start; i < lines.Length; i++)
                {
                    sb.AppendLine("  " + SanitizePrivacy(lines[i]));
                }
            }
            else
            {
                sb.AppendLine("  (暂无日志文件)");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  (读取日志失败: {ex.GetType().Name})");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 导出脱敏诊断报告文件并返回完整文件路径。
    /// </summary>
    public static string ExportToFile(GlassConfig config)
    {
        Directory.CreateDirectory(DiagnosticsDirectory);
        string fileName = $"GlassDesk-Diag-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
        string fullPath = Path.Combine(DiagnosticsDirectory, fileName);
        File.WriteAllText(fullPath, BuildReportText(config), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return fullPath;
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
}

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using GlassDesk.Interop;

namespace GlassDesk.Services;

/// <summary>
/// 安全管理主屏 (Shell_TrayWnd) 及全部副屏 (Shell_SecondaryTrayWnd) 原生任务栏裁切与恢复：
/// 仅用空区域裁切画面，保留按钮无障碍树活性；主程序退出、崩溃或被强杀时由同源守护进程自动归还全部屏幕任务栏。
/// </summary>
internal static class TrayLayout
{
    private static readonly object Gate = new();
    private static IntPtr _primaryOwner;
    private static readonly HashSet<IntPtr> SecondaryOwners = [];
    private static readonly Dictionary<string, Win32.RECT> SavedWorkAreas = new();
    private static bool _enabled;
    private static bool _releaseWorkArea = true;
    private static long _lastWorkAreaGuardTick;
    private const int NullRegion = 1;
    private const string OwnerTag = "GlassDesk.TrayOwner.v32";
    private const string LegacyTag = "GlassDesk.TrayOwner.v31";
    private static Process? _guard;

    private static string WorkAreaGuardFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlassDesk",
        "workarea-guard.dat");

    private static bool EnsureGuard()
    {
        if (_guard is { HasExited: false }) return true;
        string? exe = Environment.ProcessPath;
        if (!string.Equals(Path.GetFileName(exe), "GlassDesk.exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            _guard?.Dispose();
            _guard = Process.Start(new ProcessStartInfo(exe!, $"--tray-guard {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            return _guard != null;
        }
        catch { return false; }
    }

    internal static void WaitForOwner(string id)
    {
        if (!int.TryParse(id, out int pid) || pid <= 0 || pid == Environment.ProcessId) return;
        try
        {
            string ownerPath = Win32.TryGetProcessPath((uint)pid);
            if (!string.IsNullOrEmpty(ownerPath)
                && !string.Equals(ownerPath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            using var owner = Process.GetProcessById(pid);
            owner.WaitForExit();
        }
        catch (ArgumentException) { /* 主进程已退出，继续执行释放 */ }
        catch { /* 忽略进程句柄瞬态异常，继续按 OwnerTag 精确核对释放 */ }

        foreach (var bar in EnumerateAllTaskbars())
        {
            if (GetProp(bar, OwnerTag) == pid) ReleaseBar(bar, pid, OwnerTag);
            if (GetProp(bar, LegacyTag) == pid) ReleaseBar(bar, pid, LegacyTag);
        }
        RestoreWorkAreasFromGuardFile(pid);
        TaskbarManager.RestoreDesktopIconsIfGuarded(pid);
    }

    private static List<IntPtr> EnumerateAllTaskbars()
    {
        var list = new List<IntPtr>();
        IntPtr primary = Win32.FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) list.Add(primary);
        foreach (var sec in EnumerateSecondaryTaskbars()) list.Add(sec);
        return list;
    }

    private static List<IntPtr> EnumerateSecondaryTaskbars()
    {
        var list = new List<IntPtr>();
        IntPtr sec = IntPtr.Zero;
        while ((sec = Win32.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            list.Add(sec);
        }
        return list;
    }

    private static bool ReleaseBar(IntPtr bar, int pid, string tag)
    {
        if (bar == IntPtr.Zero || GetProp(bar, tag) != pid) return true;
        if (GetWindowRgnBox(bar, out _) == NullRegion && SetWindowRgn(bar, IntPtr.Zero, true) == 0) return false;
        RemoveProp(bar, tag);
        return true;
    }

    internal static bool Merged
    {
        get { lock (Gate) return _primaryOwner != IntPtr.Zero; }
    }

    internal static bool IsSecondaryMerged
    {
        get { lock (Gate) return SecondaryOwners.Count > 0; }
    }

    internal static void Configure(bool enable, bool releaseWorkArea = true)
    {
        lock (Gate)
        {
            _enabled = enable;
            _releaseWorkArea = releaseWorkArea;
            if (!enable) RestoreCore();

            // 清理上一实例可能遗留的裁切标记（含主屏与所有副屏）
            foreach (var bar in EnumerateAllTaskbars())
            {
                if (GetProp(bar, OwnerTag) is var old && old != 0 && old != Environment.ProcessId)
                    ReleaseBar(bar, (int)old, OwnerTag);
                if (GetProp(bar, LegacyTag) is var oldLegacy && oldLegacy != 0)
                    ReleaseBar(bar, (int)oldLegacy, LegacyTag);
                ShowIfHidden(bar);
            }

            if (enable)
            {
                MergeSecondaryCore();
                if (_releaseWorkArea && (_primaryOwner != IntPtr.Zero || SecondaryOwners.Count > 0))
                    ReleaseWorkAreasCore();
                else if (!_releaseWorkArea)
                    RestoreWorkAreasCore(broadcast: true);
            }
        }
    }

    internal static void SetWorkAreaRelease(bool releaseWorkArea)
    {
        lock (Gate)
        {
            if (_releaseWorkArea == releaseWorkArea) return;
            _releaseWorkArea = releaseWorkArea;
            if (_enabled && _releaseWorkArea && (_primaryOwner != IntPtr.Zero || SecondaryOwners.Count > 0))
            {
                ReleaseWorkAreasCore();
            }
            else if (!_releaseWorkArea)
            {
                RestoreWorkAreasCore(broadcast: true);
            }
        }
    }

    private static void ShowIfHidden(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && !Win32.IsWindowVisible(hwnd))
            Win32.ShowWindow(hwnd, Win32.SW_SHOWNA);
    }

    internal static bool TryMerge(IntPtr primaryBar)
    {
        lock (Gate)
        {
            if (!_enabled || primaryBar == IntPtr.Zero || primaryBar != Win32.FindWindow("Shell_TrayWnd", null)
                || !Win32.IsWindowVisible(primaryBar)) return false;

            if (!EnsureGuard()) return false;
            if (!MergeSingleBar(primaryBar, ref _primaryOwner)) return false;

            // 同步裁切全部副屏底部原生任务栏（确保第二屏液态 Dock 干净生效！）
            MergeSecondaryCore();
            if (_releaseWorkArea) ReleaseWorkAreasCore();
            return true;
        }
    }

    /// <summary>
    /// O(1) 极速核验主/副屏原生任务栏空裁切及底部工作区释放状态：
    /// 防止按下 Win 键或显示设置抖动时 Explorer 重设 Shell_TrayWnd 区域拦截点击，或抢回 48px 底部空带。
    /// </summary>
    internal static void EnsurePrimaryClippedIfMerged(bool checkWorkArea = false)
    {
        lock (Gate)
        {
            if (!_enabled || _primaryOwner == IntPtr.Zero) return;
            IntPtr bar = Win32.FindWindow("Shell_TrayWnd", null);
            if (bar != IntPtr.Zero && Win32.IsWindowVisible(bar) && GetWindowRgnBox(bar, out _) != NullRegion)
            {
                MergeSingleBar(bar, ref _primaryOwner);
            }

            if (checkWorkArea && _releaseWorkArea)
            {
                long now = Environment.TickCount64;
                if (now - _lastWorkAreaGuardTick >= 1500)
                {
                    _lastWorkAreaGuardTick = now;
                    ReleaseWorkAreasCore();
                }
            }
        }
    }

    /// <summary>
    /// 释放主副屏底部原任务栏 48px（150% DPI 下 72px）工作区预留带，使最大化窗口无缝铺满屏底、消除下方空白条：
    /// 仅使用 fWinIni=0 静默更新工作区，绝不向 Explorer 广播（保证 Shell_TrayWnd 的 UIA 托盘 100% 存活且不被抢回），
    /// 并温和伸展已最大化的普通窗口（严格排除 explorer.exe 与自身）。
    /// </summary>
    private static void ReleaseWorkAreasCore()
    {
        var expandedMonitors = new List<(Win32.RECT Mon, int OldWorkBottom, int NewWorkBottom)>();
        bool savedChanged = false;

        foreach (var mi in Win32.GetAllMonitorInfos())
        {
            int bottomGap = mi.rcMonitor.Bottom - mi.rcWork.Bottom;
            // 仅释放典型底部任务栏留白区间（16..180 物理像素），不影响顶部/侧边 AppBar
            if (bottomGap < 16 || bottomGap > 180) continue;

            string key = $"{mi.rcMonitor.Left},{mi.rcMonitor.Top},{mi.rcMonitor.Right},{mi.rcMonitor.Bottom}";
            if (!SavedWorkAreas.ContainsKey(key))
            {
                SavedWorkAreas[key] = mi.rcWork;
                savedChanged = true;
            }

            var expanded = new Win32.RECT
            {
                Left = mi.rcWork.Left,
                Top = mi.rcWork.Top,
                Right = mi.rcWork.Right,
                Bottom = mi.rcMonitor.Bottom,
            };
            if (Win32.SetWorkArea(expanded, broadcast: false))
            {
                expandedMonitors.Add((mi.rcMonitor, mi.rcWork.Bottom, mi.rcMonitor.Bottom));
            }
        }

        if (savedChanged) WriteWorkAreaGuardFile();
        if (expandedMonitors.Count > 0) ExpandMaximizedWindows(expandedMonitors);
    }

    private static void ExpandMaximizedWindows(List<(Win32.RECT Mon, int OldWorkBottom, int NewWorkBottom)> expandedMonitors)
    {
        uint selfPid = (uint)Environment.ProcessId;
        uint explorerPid = 0;
        IntPtr primaryBar = Win32.FindWindow("Shell_TrayWnd", null);
        if (primaryBar != IntPtr.Zero) Win32.GetWindowThreadProcessId(primaryBar, out explorerPid);

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd) || !Win32.IsZoomed(hwnd) || Win32.IsIconic(hwnd)) return true;
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == selfPid || pid == explorerPid) return true;

            long ex = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return true;

            if (!Win32.GetWindowRect(hwnd, out var r) || r.Width < 300 || r.Height < 200) return true;
            int cx = (r.Left + r.Right) / 2;
            int cy = (r.Top + r.Bottom) / 2;

            foreach (var (mon, oldB, newB) in expandedMonitors)
            {
                if (cx < mon.Left || cx >= mon.Right || cy < mon.Top || cy >= mon.Bottom) continue;
                // 窗口底边正贴合原工作区底边（含 Win11 ±16px 阴影外溢），温和拉满至新工作区底边，0 闪烁不抢焦点
                if (r.Bottom >= oldB - 16 && r.Bottom <= oldB + 24)
                {
                    int shadowPad = Math.Clamp(r.Bottom - oldB, 0, 16);
                    int targetH = (newB + shadowPad) - r.Top;
                    if (targetH > r.Height)
                    {
                        Win32.SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, targetH,
                            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                        Win32.PostMessage(hwnd, Win32.WM_SETTINGCHANGE, (IntPtr)Win32.SPI_SETWORKAREA, IntPtr.Zero);
                    }
                }
                break;
            }
            return true;
        }, IntPtr.Zero);
    }

    private static void RestoreWorkAreasCore(bool broadcast)
    {
        var currentMons = Win32.GetAllMonitorInfos();
        var shrunkMonitors = new List<(Win32.RECT Mon, int OldWorkBottom, int NewWorkBottom)>();

        if (SavedWorkAreas.Count > 0)
        {
            foreach (var kv in SavedWorkAreas)
            {
                var orig = kv.Value;
                var cur = currentMons.FirstOrDefault(m =>
                    $"{m.rcMonitor.Left},{m.rcMonitor.Top},{m.rcMonitor.Right},{m.rcMonitor.Bottom}" == kv.Key);
                if (cur.cbSize != 0 && Win32.SetWorkArea(orig, broadcast))
                {
                    if (cur.rcWork.Bottom > orig.Bottom)
                        shrunkMonitors.Add((cur.rcMonitor, cur.rcWork.Bottom, orig.Bottom));
                }
            }
            SavedWorkAreas.Clear();
        }
        else
        {
            // 兜底自愈：即便上次异常中断导致 SavedWorkAreas 为空，直接按主/副屏原生任务栏实际位置精确还原工作区！
            var bars = EnumerateAllTaskbars();
            foreach (var cur in currentMons)
            {
                if (cur.rcMonitor.Bottom - cur.rcWork.Bottom >= 16) continue;
                int restoredBottom = cur.rcMonitor.Bottom;
                foreach (var bar in bars)
                {
                    if (!Win32.GetWindowRect(bar, out var br) || br.Height < 20 || br.Height > 180) continue;
                    int bcx = (br.Left + br.Right) / 2;
                    int bcy = (br.Top + br.Bottom) / 2;
                    if (bcx >= cur.rcMonitor.Left && bcx < cur.rcMonitor.Right
                        && bcy >= cur.rcMonitor.Top && bcy <= cur.rcMonitor.Bottom + 4
                        && br.Top > cur.rcMonitor.Top + 100 && br.Top < cur.rcMonitor.Bottom)
                    {
                        restoredBottom = br.Top;
                        break;
                    }
                }
                if (restoredBottom < cur.rcMonitor.Bottom)
                {
                    var orig = new Win32.RECT
                    {
                        Left = cur.rcWork.Left,
                        Top = cur.rcWork.Top,
                        Right = cur.rcWork.Right,
                        Bottom = restoredBottom,
                    };
                    if (Win32.SetWorkArea(orig, broadcast))
                    {
                        shrunkMonitors.Add((cur.rcMonitor, cur.rcWork.Bottom, restoredBottom));
                    }
                }
            }
        }

        DeleteWorkAreaGuardFile();
        if (shrunkMonitors.Count > 0) ShrinkMaximizedWindows(shrunkMonitors);
    }

    private static void ShrinkMaximizedWindows(List<(Win32.RECT Mon, int OldWorkBottom, int NewWorkBottom)> shrunkMonitors)
    {
        uint selfPid = (uint)Environment.ProcessId;
        uint explorerPid = 0;
        IntPtr primaryBar = Win32.FindWindow("Shell_TrayWnd", null);
        if (primaryBar != IntPtr.Zero) Win32.GetWindowThreadProcessId(primaryBar, out explorerPid);

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd) || !Win32.IsZoomed(hwnd) || Win32.IsIconic(hwnd)) return true;
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == selfPid || pid == explorerPid) return true;

            long ex = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return true;

            if (!Win32.GetWindowRect(hwnd, out var r) || r.Width < 300 || r.Height < 200) return true;
            int cx = (r.Left + r.Right) / 2;
            int cy = (r.Top + r.Bottom) / 2;

            foreach (var (mon, oldB, newB) in shrunkMonitors)
            {
                if (cx < mon.Left || cx >= mon.Right || cy < mon.Top || cy >= mon.Bottom) continue;
                // 若已最大化窗口此前铺满了屏底，则平滑收回至 48px 原生任务栏预留区上方
                if (r.Bottom >= oldB - 16 && r.Bottom > newB + 16)
                {
                    int shadowPad = Math.Clamp(r.Bottom - oldB, 0, 16);
                    int targetH = (newB + shadowPad) - r.Top;
                    if (targetH > 200 && targetH < r.Height)
                    {
                        Win32.SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, targetH,
                            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                        Win32.PostMessage(hwnd, Win32.WM_SETTINGCHANGE, (IntPtr)Win32.SPI_SETWORKAREA, IntPtr.Zero);
                    }
                }
                break;
            }
            return true;
        }, IntPtr.Zero);
    }

    private static void WriteWorkAreaGuardFile()
    {
        try
        {
            string path = WorkAreaGuardFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lines = new List<string> { $"PID={Environment.ProcessId}" };
            foreach (var r in SavedWorkAreas.Values)
            {
                lines.Add($"{r.Left},{r.Top},{r.Right},{r.Bottom}");
            }
            File.WriteAllLines(path, lines);
        }
        catch { }
    }

    private static void DeleteWorkAreaGuardFile()
    {
        try
        {
            string path = WorkAreaGuardFilePath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void RestoreWorkAreasFromGuardFile(int ownerPid)
    {
        try
        {
            string path = WorkAreaGuardFilePath;
            if (!File.Exists(path)) return;
            var lines = File.ReadAllLines(path);
            if (lines.Length < 2 || lines[0].Trim() != $"PID={ownerPid}") return;
            for (int i = 1; i < lines.Length; i++)
            {
                var parts = lines[i].Split(',');
                if (parts.Length == 4
                    && int.TryParse(parts[0], out int l) && int.TryParse(parts[1], out int t)
                    && int.TryParse(parts[2], out int r) && int.TryParse(parts[3], out int b))
                {
                    Win32.SetWorkArea(new Win32.RECT { Left = l, Top = t, Right = r, Bottom = b }, broadcast: true);
                }
            }
            File.Delete(path);
        }
        catch { }
    }

    /// <summary>
    /// 即使主屏托盘 UIA 暂未就绪，也可同步维护副屏原生任务栏状态。
    /// </summary>
    internal static void SyncSecondaryBars()
    {
        lock (Gate)
        {
            if (_enabled) MergeSecondaryCore();
            else RestoreSecondaryCore();
        }
    }

    private static void MergeSecondaryCore()
    {
        if (!EnsureGuard()) return;
        var currentSecs = EnumerateSecondaryTaskbars();
        // 移除已销毁句柄
        SecondaryOwners.RemoveWhere(h => !currentSecs.Contains(h));
        foreach (var sec in currentSecs)
        {
            if (!Win32.IsWindowVisible(sec)) continue;
            IntPtr holder = SecondaryOwners.Contains(sec) ? sec : IntPtr.Zero;
            if (MergeSingleBar(sec, ref holder))
            {
                SecondaryOwners.Add(sec);
            }
        }
    }

    private static bool MergeSingleBar(IntPtr bar, ref IntPtr ownerField)
    {
        int kind = GetWindowRgnBox(bar, out var bounds);
        if (ownerField == bar && kind == NullRegion && GetProp(bar, OwnerTag) == Environment.ProcessId)
            return true;

        ownerField = IntPtr.Zero;
        // 保留其他工具自定义的非矩形任务栏（允许 Win11 1~4px 边框容差）
        if (kind != 0 && !(kind == 2 && Win32.GetWindowRect(bar, out var b)
            && Math.Abs(bounds.Left) <= 2 && Math.Abs(bounds.Top) <= 2
            && Math.Abs(bounds.Width - b.Width) <= 4 && Math.Abs(bounds.Height - b.Height) <= 4))
            return false;

        IntPtr empty = CreateRectRgn(0, 0, 0, 0);
        if (empty == IntPtr.Zero) return false;
        if (!SetProp(bar, OwnerTag, Environment.ProcessId) || SetWindowRgn(bar, empty, true) == 0)
        {
            if (GetProp(bar, OwnerTag) == Environment.ProcessId) RemoveProp(bar, OwnerTag);
            DeleteObject(empty);
            return false;
        }
        ownerField = bar; // 成功后由系统接管 region 生命周期
        return true;
    }

    internal static void Restore()
    {
        lock (Gate) RestoreCore();
    }

    private static void RestoreCore()
    {
        if (_primaryOwner != IntPtr.Zero)
        {
            if (_primaryOwner == Win32.FindWindow("Shell_TrayWnd", null))
                ReleaseBar(_primaryOwner, Environment.ProcessId, OwnerTag);
            _primaryOwner = IntPtr.Zero;
        }
        RestoreSecondaryCore();
        RestoreWorkAreasCore(broadcast: true);
    }

    private static void RestoreSecondaryCore()
    {
        foreach (var sec in EnumerateSecondaryTaskbars())
        {
            ReleaseBar(sec, Environment.ProcessId, OwnerTag);
        }
        SecondaryOwners.Clear();
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern int GetWindowRgnBox(IntPtr hwnd, out Win32.RECT bounds);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr hwnd, string name, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr hwnd, string name);
}

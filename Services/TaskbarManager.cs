using System.IO;
using Microsoft.Win32;
using GlassDesk.Interop;

namespace GlassDesk.Services;

/// <summary>
/// 管理 Windows 原生任务栏、原生桌面图标层的安全显隐，以及开机自启注册表项。
/// </summary>
public static class TaskbarManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "GlassDesk";
    private const int ToggleDesktopIconsCmd = 0x7402;
    private static volatile bool _hidDesktopIconsThisSession;

    private static string DesktopIconsGuardFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlassDesk",
        "desktop-icons-guard.dat");

    /// <summary>
    /// 安全退出 / 崩溃退出时归还全部屏幕任务栏、工作区，并自动恢复系统原生桌面图标显示（不篡改用户 config.json 偏好）。
    /// </summary>
    public static void EnsureTaskbarRestoredOnExit()
    {
        TrayLayout.Restore();
        if (_hidDesktopIconsThisSession || File.Exists(DesktopIconsGuardFilePath))
        {
            SetDesktopIconsVisible(true);
        }
    }

    /// <summary>
    /// 供独立守护进程 (--tray-guard) 在主进程崩溃或被强杀后调用：若本实例曾隐藏桌面图标，自动将其恢复显示。
    /// </summary>
    internal static void RestoreDesktopIconsIfGuarded(int ownerPid)
    {
        try
        {
            if (!File.Exists(DesktopIconsGuardFilePath)) return;
            string raw = File.ReadAllText(DesktopIconsGuardFilePath).Trim();
            if (int.TryParse(raw, out int savedPid) && savedPid == ownerPid)
            {
                SetDesktopIconsVisible(true);
                try { File.Delete(DesktopIconsGuardFilePath); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// 查询当前桌面原生图标是否处于隐藏状态。
    /// </summary>
    public static bool AreDesktopIconsVisible()
    {
        IntPtr listView = FindDesktopListView();
        if (listView == IntPtr.Zero) return true;
        return Win32.IsWindowVisible(listView);
    }

    /// <summary>
    /// 通过向 SHELLDLL_DefView 发送标准菜单命令安全切换原生桌面图标显隐（零注入、防挂起超时、带状态复核与强杀恢复护栏）。
    /// </summary>
    public static void SetDesktopIconsVisible(bool visible)
    {
        IntPtr defView = FindDesktopDefView();
        IntPtr listView = FindDesktopListView();
        if (defView == IntPtr.Zero || listView == IntPtr.Zero) return;

        bool currentlyVisible = Win32.IsWindowVisible(listView);
        if (currentlyVisible != visible)
        {
            Win32.SendMessageTimeout(
                defView,
                Win32.WM_COMMAND,
                new IntPtr(ToggleDesktopIconsCmd),
                IntPtr.Zero,
                Win32.SMTO_ABORTIFHUNG,
                600,
                out _);

            // 若 Explorer 瞬态未响应第一次切换，短间隔后补发一次并复核
            if (Win32.IsWindowVisible(listView) != visible)
            {
                Thread.Sleep(45);
                Win32.SendMessageTimeout(
                    defView,
                    Win32.WM_COMMAND,
                    new IntPtr(ToggleDesktopIconsCmd),
                    IntPtr.Zero,
                    Win32.SMTO_ABORTIFHUNG,
                    600,
                    out _);
            }
        }

        if (!visible)
        {
            _hidDesktopIconsThisSession = true;
            WriteDesktopIconsGuard();
        }
        else
        {
            _hidDesktopIconsThisSession = false;
            ClearDesktopIconsGuard();
        }
    }

    private static void WriteDesktopIconsGuard()
    {
        try
        {
            string? dir = Path.GetDirectoryName(DesktopIconsGuardFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(DesktopIconsGuardFilePath, Environment.ProcessId.ToString());
        }
        catch { }
    }

    private static void ClearDesktopIconsGuard()
    {
        try
        {
            if (File.Exists(DesktopIconsGuardFilePath)) File.Delete(DesktopIconsGuardFilePath);
        }
        catch { }
    }

    private static IntPtr FindDesktopDefView()
    {
        IntPtr progman = Win32.FindWindow("Progman", null);
        IntPtr defView = Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView != IntPtr.Zero) return defView;

        IntPtr found = IntPtr.Zero;
        Win32.EnumWindows((hwnd, _) =>
        {
            IntPtr child = Win32.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (child != IntPtr.Zero)
            {
                found = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr FindDesktopListView()
    {
        IntPtr defView = FindDesktopDefView();
        if (defView == IntPtr.Zero) return IntPtr.Zero;
        return Win32.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
    }

    /// <summary>
    /// 配置或取消当前用户开机自启。
    /// </summary>
    public static void SetAutoStart(bool enable, string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            if (enable && !string.IsNullOrWhiteSpace(exePath))
            {
                key.SetValue(RunValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 忽略权限异常
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }
}

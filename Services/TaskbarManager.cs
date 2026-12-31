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

    public static void EnsureTaskbarRestoredOnExit() => TrayLayout.Restore();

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
    /// 通过向 SHELLDLL_DefView 发送标准菜单命令安全切换原生桌面图标显隐（零注入、随时可右键桌面恢复）。
    /// </summary>
    public static void SetDesktopIconsVisible(bool visible)
    {
        IntPtr defView = FindDesktopDefView();
        IntPtr listView = FindDesktopListView();
        if (defView == IntPtr.Zero || listView == IntPtr.Zero) return;
        bool currentlyVisible = Win32.IsWindowVisible(listView);
        if (currentlyVisible != visible)
        {
            Win32.SendMessage(defView, Win32.WM_COMMAND, new IntPtr(ToggleDesktopIconsCmd), IntPtr.Zero);
        }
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

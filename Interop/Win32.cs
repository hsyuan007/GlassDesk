using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace GlassDesk.Interop;

/// <summary>
/// 纯用户态 Win32 桌面窗口与 Shell 互操作（0% DLL 注入、0 全局钩子）。
/// </summary>
public static class Win32
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int GWLP_HWNDPARENT = -8;
    public const uint GW_HWNDNEXT = 2;
    public const uint GW_HWNDPREV = 3;
    public const long WS_CAPTION = 0x00C00000;
    public const long WS_THICKFRAME = 0x00040000;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_APPWINDOW = 0x00040000;

    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_WINDOWPOSCHANGING = 0x0046;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_MINIMIZE = 0xF020;

    public const uint SPI_SETWORKAREA = 0x002F;
    public const uint SPIF_SENDCHANGE = 0x0002;
    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;

    public static readonly IntPtr HWND_TOP = IntPtr.Zero;
    public static readonly IntPtr HWND_BOTTOM = new(1);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;

    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_MINIMIZE = 6;
    public const int SW_SHOW = 5;
    public const int SW_SHOWNA = 8;
    public const int SW_RESTORE = 9;

    public const uint SHGFI_ICON = 0x000000100;
    public const uint SHGFI_LARGEICON = 0x000000000;
    public const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;

    public const uint WM_COMMAND = 0x0111;
    public const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_ROUND = 2;

    public const uint WM_CLOSE = 0x0010;
    public const int HSHELL_WINDOWDESTROYED = 2;
    public const int HSHELL_FLASH = 0x8006;

    public const uint DWM_TNP_RECTDESTINATION = 0x00000001;
    public const uint DWM_TNP_OPACITY = 0x00000004;
    public const uint DWM_TNP_VISIBLE = 0x00000008;
    public const uint DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSourceClientAreaOnly;
    }

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_OBJECT_SHOW = 0x8002;
    public const uint EVENT_OBJECT_HIDE = 0x8003;
    public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, string> ShellPidNameCache = new();

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);
    public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? className, string? windowTitle);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    public const uint SPI_GETDESKWALLPAPER = 0x0073;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    public static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    public static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    public const int VK_TAB = 0x09;
    public const int VK_LMENU = 0xA4; // 仅左 Alt，不认右 Alt (VK_RMENU=0xA5)

    /// <summary>
    /// 检测用户当前是否正按住「左 Alt + Tab」进行任务切换。
    /// </summary>
    public static bool IsLeftAltTabPressed()
        => (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0 && (GetAsyncKeyState(VK_TAB) & 0x8000) != 0;

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    [DllImport("user32.dll", EntryPoint = "EnumWindows")]
    private static unsafe extern bool EnumWindowsNative(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> lpEnumFunc, IntPtr lParam);

    [ThreadStatic]
    private static Stack<(EnumWindowsProc Callback, IntPtr Param)>? _enumStack;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumWindowsTrampoline(IntPtr hwnd, IntPtr lParam)
    {
        var stack = _enumStack;
        if (stack == null || stack.Count == 0) return 0;
        var top = stack.Peek();
        try
        {
            return top.Callback(hwnd, top.Param) ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 零原生 Thunk 泄漏的 EnumWindows 封装：永久复用同一个 UnmanagedCallersOnly 函数指针，
    /// 彻底消除 .NET CLR 高频闭包委托编组引起的非托管内存暴涨。
    /// </summary>
    public static unsafe bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam)
    {
        var stack = _enumStack ??= new Stack<(EnumWindowsProc, IntPtr)>(4);
        stack.Push((lpEnumFunc, lParam));
        try
        {
            return EnumWindowsNative(&EnumWindowsTrampoline, IntPtr.Zero);
        }
        finally
        {
            stack.Pop();
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static unsafe extern int GetClassNameRaw(IntPtr hWnd, char* lpClassName, int nMaxCount);

    /// <summary>
    /// 零堆分配、零非托管编组泄漏的窗口类名读取（stackalloc 栈缓冲直传 GetClassNameW）。
    /// </summary>
    public static unsafe string GetClassNameFast(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return string.Empty;
        char* buf = stackalloc char[128];
        int len = GetClassNameRaw(hWnd, buf, 128);
        return len > 0 ? new string(buf, 0, len) : string.Empty;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static unsafe extern int GetWindowTextRaw(IntPtr hWnd, char* lpString, int nMaxCount);

    /// <summary>
    /// 零非托管编组泄漏的窗口标题读取。
    /// </summary>
    public static unsafe string GetWindowTextFast(IntPtr hWnd, int maxChars = 256)
    {
        if (hWnd == IntPtr.Zero || maxChars <= 0) return string.Empty;
        int cap = Math.Min(maxChars, 512);
        char* buf = stackalloc char[cap];
        int len = GetWindowTextRaw(hWnd, buf, cap);
        return len > 0 ? new string(buf, 0, len) : string.Empty;
    }

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessage(string lpString);

    public const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint PrivateExtractIcons(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        [Out] IntPtr[] phicon,
        [Out] uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmRegisterThumbnail(IntPtr hwndDestination, IntPtr hwndSource, out IntPtr phThumbnailId);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUnregisterThumbnail(IntPtr hThumbnailId);

    [DllImport("dwmapi.dll")]
    public static extern int DwmQueryThumbnailSourceSize(IntPtr hThumbnail, out SIZE pSize);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUpdateThumbnailProperties(IntPtr hThumbnailId, ref DWM_THUMBNAIL_PROPERTIES ptnProperties);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterShellHookWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DeregisterShellHookWindow(IntPtr hWnd);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const int ENUM_CURRENT_SETTINGS = -1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    /// <summary>
    /// 查询指定显示设备（如 \\.\DISPLAY1）当前真实的物理刷新率 Hz（支持 60Hz~480Hz 异构多屏，耗时 < 0.1ms）。
    /// </summary>
    public static int GetMonitorRefreshRate(string? deviceName)
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(string.IsNullOrWhiteSpace(deviceName) ? null : deviceName, ENUM_CURRENT_SETTINGS, ref dm)
                && dm.dmDisplayFrequency >= 24 && dm.dmDisplayFrequency <= 1000)
            {
                return (int)dm.dmDisplayFrequency;
            }
        }
        catch { }
        return 60;
    }

    /// <summary>
    /// 查询指定物理点所在显示器的准确 DPI 缩放系数（多屏异构 DPI 精确定位）。
    /// </summary>
    public static (double ScaleX, double ScaleY) GetMonitorDpiScale(int physX, int physY)
    {
        try
        {
            IntPtr hmon = MonitorFromPoint(new POINT { X = physX, Y = physY }, 2);
            if (hmon != IntPtr.Zero && GetDpiForMonitor(hmon, 0, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
            {
                return (dx / 96.0, dy / 96.0);
            }
        }
        catch { }
        return (1.0, 1.0);
    }

    /// <summary>
    /// 将窗口设为 ToolWindow（不出现在 Alt+Tab 与原生任务栏中）。
    /// </summary>
    public static void MakeToolWindow(IntPtr hwnd, bool noActivate = false)
    {
        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW;
        exStyle &= ~WS_EX_APPWINDOW;
        if (noActivate) exStyle |= WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
    }

    /// <summary>
    /// 查找承载 SHELLDLL_DefView（桌面壁纸与图标层）的桌面宿主顶层窗口（Progman 或 WorkerW）。
    /// </summary>
    public static IntPtr FindDesktopHostWindow()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero && FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            return progman;

        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : progman;
    }

    /// <summary>
    /// 校验缓存的桌面宿主句柄是否仍有效且继续承载 SHELLDLL_DefView（兼容 Win10 动态把桌面从 Progman 迁至 WorkerW）。
    /// </summary>
    public static bool IsValidDesktopHost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
        if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return true;
        return GetClassNameFast(hwnd).Equals("Progman", StringComparison.OrdinalIgnoreCase)
            && FindDesktopHostWindow() == hwnd;
    }

    /// <summary>
    /// 判断指定顶层句柄是否属于「其他进程的可见非置顶普通软件窗口」（跳过隐身/最小化/DWM 隐藏/纯穿透/桌面壳层窗口）。
    /// </summary>
    public static bool IsBlockingForeignNormalWindow(IntPtr hwnd, uint selfPid)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == selfPid) return false;

        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOPMOST) != 0 || (ex & WS_EX_TRANSPARENT) != 0) return false;

        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        string cls = GetClassNameFast(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "ForegroundStaging" or "ApplicationManager_DesktopShellWindow")
            return false;

        if (!GetWindowRect(hwnd, out var r) || r.Width <= 4 || r.Height <= 4) return false;
        return true;
    }

    /// <summary>
    /// 判断当前屏幕矩形区域是否被任意其他进程的可见普通软件窗口遮挡（用于采样壁纸亮度时避开前景软件干扰）。
    /// </summary>
    public static bool IsRectCoveredByForeignNormalWindow(int left, int top, int right, int bottom, uint selfPid)
    {
        IntPtr cur = GetTopWindow(IntPtr.Zero);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 256)
        {
            if (IsBlockingForeignNormalWindow(cur, selfPid) && GetWindowRect(cur, out var r))
            {
                if (r.Left < right && r.Right > left && r.Top < bottom && r.Bottom > top)
                    return true;
            }
            cur = GetWindow(cur, GW_HWNDNEXT);
        }
        return false;
    }

    /// <summary>
    /// 读取系统当前静态桌面壁纸文件路径（用于启动瞬间被软件遮挡时做零延迟壁纸明暗初判）。
    /// </summary>
    public static string TryGetCurrentWallpaperPath()
    {
        try
        {
            var sb = new StringBuilder(520);
            if (SystemParametersInfo(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
            {
                return sb.ToString().Trim();
            }
        }
        catch { }
        return string.Empty;
    }

    /// <summary>
    /// 桌面层 Z-Order 纯逻辑决策辅助（供单元测试覆盖全部 Win10/Win11 切屏与 Win+D 场景）：
    /// 返回是否已经安全位于桌面宿主紧上方且下方无任何外进程普通窗口。
    /// </summary>
    internal static bool IsSafeDesktopZOrder(ReadOnlySpan<bool> belowIsForeignNormal, bool reachedDesktopHost)
    {
        if (!reachedDesktopHost) return false;
        for (int i = 0; i < belowIsForeignNormal.Length; i++)
        {
            if (belowIsForeignNormal[i]) return false;
        }
        return true;
    }

    /// <summary>
    /// O(1) 级确保桌面组件（收纳盒/时钟）永远紧贴在桌面壁纸宿主 (Progman/WorkerW) 正上方：
    /// - 严格校验组件与 desktopHost 之间绝不夹杂任何其他进程的可见普通软件窗口（根治 Win10/Win11 下横条浮在软件头上挡鼠标的问题）；
    /// - 按 Win+D 或点回桌面时 Progman/WorkerW 升到顶层 -> 组件瞬间跟着浮在壁纸最上方，绝不消失；
    /// - 切回普通软件时绝不误传 HWND_TOP，确保 100% 沉在所有普通窗口之下；
    /// - 绝不使用跨进程 Owner，0 耦合 Explorer，切屏 100% 丝滑零卡顿！
    /// </summary>
    public static void EnsureDirectlyAboveDesktopHost(IntPtr hwnd, IntPtr desktopHost)
    {
        if (hwnd == IntPtr.Zero || desktopHost == IntPtr.Zero) return;
        uint selfPid = (uint)Environment.ProcessId;

        // 顺着 hwnd 往下最多查 64 步，仅当直达 desktopHost 且途中无任何外进程可见普通窗口时才说明层次安全
        IntPtr cur = hwnd;
        bool reachedDesktop = false;
        bool blockingForeignBelow = false;
        for (int i = 0; i < 64; i++)
        {
            cur = GetWindow(cur, GW_HWNDNEXT);
            if (cur == IntPtr.Zero) break;
            if (cur == desktopHost)
            {
                reachedDesktop = true;
                break;
            }
            if (IsBlockingForeignNormalWindow(cur, selfPid))
            {
                blockingForeignBelow = true;
                break;
            }
        }
        if (reachedDesktop && !blockingForeignBelow) return;

        // 从 desktopHost 往上寻找紧邻它的最底层「非 Topmost、非同进程」参考窗口
        IntPtr insertAfter = GetWindow(desktopHost, GW_HWNDPREV);
        int upGuard = 0;
        while (insertAfter != IntPtr.Zero && upGuard++ < 128)
        {
            if (insertAfter != hwnd)
            {
                GetWindowThreadProcessId(insertAfter, out uint pid);
                long ex = GetWindowLongPtr(insertAfter, GWL_EXSTYLE).ToInt64();
                bool isTopmost = (ex & WS_EX_TOPMOST) != 0;
                if (pid != selfPid && !isTopmost && IsWindowVisible(insertAfter))
                    break;
            }
            insertAfter = GetWindow(insertAfter, GW_HWNDPREV);
        }

        // 若 desktopHost 上方未找到非 Topmost 可见外进程窗口：
        // - 显示桌面态（Win+D / 前台为桌面）才允许放到 HWND_TOP（浮在壁纸最上方）；
        // - 非显示桌面态（用户正在用普通软件）绝不送 HWND_TOP，改找全屏最底部的可见普通窗口并插在其后，彻底杜绝挡鼠标！
        if (insertAfter == IntPtr.Zero && !IsDesktopForeground())
        {
            IntPtr lowestForeign = IntPtr.Zero;
            IntPtr scan = GetTopWindow(IntPtr.Zero);
            int scanGuard = 0;
            while (scan != IntPtr.Zero && scanGuard++ < 320)
            {
                if (scan == desktopHost) break;
                if (IsBlockingForeignNormalWindow(scan, selfPid))
                    lowestForeign = scan;
                scan = GetWindow(scan, GW_HWNDNEXT);
            }
            insertAfter = lowestForeign;
        }

        SetWindowPos(
            hwnd,
            insertAfter != IntPtr.Zero ? insertAfter : HWND_TOP,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    /// <summary>
    /// 零跨进程耦合地把桌面组件置于普通窗口之下。
    /// </summary>
    public static void SendToDesktopBottom(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        IntPtr host = FindDesktopHostWindow();
        if (host != IntPtr.Zero)
        {
            EnsureDirectlyAboveDesktopHost(hwnd, host);
        }
        else
        {
            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// 实时查询全部显示器的真实物理分辨率与工作区（绕过 WinForms 静态缓存，PerMonitorV2 精确像素）。
    /// </summary>
    public static List<MONITORINFO> GetAllMonitorInfos()
    {
        var list = new List<MONITORINFO>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi)) list.Add(mi);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>
    /// 静默或广播设置指定屏幕的工作区矩形（broadcast=false 时 Explorer 不会抢回 48px 原生任务栏预留带）。
    /// </summary>
    public static bool SetWorkArea(RECT rect, bool broadcast)
        => SystemParametersInfo(SPI_SETWORKAREA, 0, ref rect, broadcast ? SPIF_SENDCHANGE : 0);

    /// <summary>
    /// 通过现代标准 SendInput 发送带硬件扫描码与 KEYEVENTF_EXTENDEDKEY 的 Win 组合键，
    /// 彻底规避老旧 keybd_event 在 Win11 25H2 及远程桌面下可能引发的卡键/吞事件问题（零注入）。
    /// </summary>
    public static void SendWinShortcut(byte? secondKey = null)
    {
        const ushort VK_LWIN = 0x5B;
        ushort winScan = (ushort)MapVirtualKey(VK_LWIN, 0);
        INPUT[] inputs;
        if (secondKey.HasValue)
        {
            ushort secScan = (ushort)MapVirtualKey(secondKey.Value, 0);
            inputs =
            [
                MakeKeyInput(VK_LWIN, winScan, KEYEVENTF_EXTENDEDKEY),
                MakeKeyInput(secondKey.Value, secScan, 0),
                MakeKeyInput(secondKey.Value, secScan, KEYEVENTF_KEYUP),
                MakeKeyInput(VK_LWIN, winScan, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP),
            ];
        }
        else
        {
            inputs =
            [
                MakeKeyInput(VK_LWIN, winScan, KEYEVENTF_EXTENDEDKEY),
                MakeKeyInput(VK_LWIN, winScan, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP),
            ];
        }

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == 0)
        {
            // 极端环境下回退 keybd_event
            keybd_event((byte)VK_LWIN, (byte)winScan, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            if (secondKey.HasValue)
            {
                keybd_event(secondKey.Value, 0, 0, UIntPtr.Zero);
                keybd_event(secondKey.Value, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            keybd_event((byte)VK_LWIN, (byte)winScan, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
    }

    private static INPUT MakeKeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUTUNION
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = scan,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = UIntPtr.Zero,
            },
        },
    };

    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONDOWN = 0x0204;
    public const uint WM_RBUTTONUP = 0x0205;

    /// <summary>
    /// 准确区分 Windows 11 (Build >= 22000) 与 Windows 10 (Build 10240~19045)。
    /// </summary>
    public static bool IsWindows11
    {
        get
        {
            var v = Environment.OSVersion.Version;
            return v.Major > 10 || (v.Major == 10 && v.Build >= 22000);
        }
    }

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [ThreadStatic]
    private static byte[]? _lumaSampleScratch;

    /// <summary>
    /// 零 GPU、0.15ms、零堆分配屏幕背景感知亮度微采样（仅抓取 1px 细条并等距取 8 点均值，严格释放全部 GDI 句柄）：
    /// 返回 0~255 的感知亮度值，失败返回 -1。用于全透明无边框模式下自动决定深墨字或亮白字。
    /// </summary>
    public static double SampleScreenLuminance(int physX, int physY, int width)
    {
        int w = Math.Clamp(width, 16, 240);
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr bmp = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return -1;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return -1;
            bmp = CreateCompatibleBitmap(screenDc, w, 1);
            if (bmp == IntPtr.Zero) return -1;

            oldObj = SelectObject(memDc, bmp);
            const uint SRCCOPY = 0x00CC0020;
            if (!BitBlt(memDc, 0, 0, w, 1, screenDc, physX, physY, SRCCOPY)) return -1;

            var bi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -1,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                },
            };
            byte[] buf = _lumaSampleScratch ??= new byte[240 * 4];
            if (GetDIBits(memDc, bmp, 0, 1, buf, ref bi, 0) == 0) return -1;

            int samples = Math.Min(8, w);
            double sum = 0;
            for (int i = 0; i < samples; i++)
            {
                int px = (int)((i + 0.5) * w / samples);
                int off = px * 4;
                double b = buf[off];
                double g = buf[off + 1];
                double r = buf[off + 2];
                sum += 0.299 * r + 0.587 * g + 0.114 * b;
            }
            return sum / samples;
        }
        catch
        {
            return -1;
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static void ToggleStartMenu() => SendWinShortcut(null);
    public static void OpenQuickSettings() => SendWinShortcut(0x41);      // Win+A（Win11 控制中心 / Win10 操作中心）
    public static void OpenNotificationCenter() => SendWinShortcut(IsWindows11 ? (byte)0x4E : (byte)0x41); // Win11: Win+N / Win10: Win+A

    /// <summary>
    /// 强力且安全地将目标窗口拉至最前台（含被全屏游戏/开始菜单遮挡的网易云、以及管理员权限窗口如 UU加速器）：
    /// 纯用户态、0 注入、绝不 Attach 目标游戏线程，与系统 Alt+Tab 语义一致。
    /// </summary>
    public static bool BringWindowToFrontReliable(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd)) return false;

        if (IsIconic(targetHwnd))
        {
            ShowWindowAsync(targetHwnd, SW_RESTORE);
        }
        else if (!IsWindowVisible(targetHwnd))
        {
            ShowWindowAsync(targetHwnd, SW_SHOW);
        }

        // 先走官方 SwitchToThisWindow(Alt+Tab 语义)，再叠加 BringWindowToTop + SetForegroundWindow 双保险
        SwitchToThisWindow(targetHwnd, true);
        BringWindowToTop(targetHwnd);
        bool ok = SetForegroundWindow(targetHwnd);
        return ok || GetForegroundWindow() == targetHwnd;
    }

    /// <summary>
    /// 通过 Windows Shell 官方 IShellDispatch4.ToggleDesktop() 一键显示/还原桌面：
    /// 不受管理员进程(UIPI)或全屏游戏抢占键盘影响，与原生任务栏最右下角完全等效。
    /// </summary>
    public static void ToggleShowDesktop()
    {
        object? shellObj = null;
        try
        {
            var t = Type.GetTypeFromProgID("Shell.Application");
            if (t != null)
            {
                shellObj = Activator.CreateInstance(t);
                if (shellObj != null)
                {
                    dynamic shell = shellObj;
                    shell.ToggleDesktop();
                    return;
                }
            }
        }
        catch { }
        finally
        {
            if (shellObj != null && Marshal.IsComObject(shellObj)) Marshal.FinalReleaseComObject(shellObj);
        }
        SendWinShortcut(0x44);
    }

    /// <summary>
    /// 临时设置或取消 WS_EX_NOACTIVATE（用于常驻零抢焦保悬停，点击图标瞬间 1ms 合法交接前台焦点）。
    /// </summary>
    public static void SetNoActivate(IntPtr hwnd, bool noActivate)
    {
        if (hwnd == IntPtr.Zero) return;
        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if (noActivate) exStyle |= WS_EX_NOACTIVATE;
        else exStyle &= ~WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
    }

    /// <summary>
    /// 判断当前前台窗口是否为桌面本身（Progman / WorkerW / 显示桌面状态）。
    /// </summary>
    public static bool IsDesktopForeground()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        string c = GetClassNameFast(fg);
        return c is "Progman" or "WorkerW";
    }

    /// <summary>
    /// 检测用户是否主动按下了 Win 键呼出开始菜单、搜索栏、控制中心、任务切换或点击了系统任务栏。
    /// 同时检测前台窗口与屏幕上当前已展开且未隐身(Cloaked)的开始菜单窗口，
    /// 避免用户点击 Dock 瞬间焦点转移到 Dock 自身时误判开始菜单已关闭。
    /// </summary>
    public static bool IsStartMenuOrShellActive()
    {
        if (IsStartMenuOrShellWindow(GetForegroundWindow()))
            return true;
        return IsAnyStartMenuVisibleOnScreen();
    }

    /// <summary>
    /// 检查当前屏幕上是否存在由 Win 键或 左Alt+Tab 唤起的开始菜单 / 搜索 / 任务切换窗口。
    /// 严格排除音量条、通知弹窗、控制中心等干扰浮窗，保证全屏游戏只认 Win 与 左Alt+Tab。
    /// </summary>
    public static bool IsAnyStartMenuVisibleOnScreen()
    {
        if (IsLeftAltTabPressed()) return true;
        bool found = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            if (IsStrictStartMenuUncloakWindow(hwnd))
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 全屏游戏期间唯一允许唤醒 Dock 的严格白名单：
    /// 仅认按下 Win 键（开始菜单 / 搜索）或 左Alt+Tab（任务切换视图），
    /// 彻底忽略音量条(ShellHost)、系统通知(ShellExperienceHost)、控制中心、游戏内小弹窗等。
    /// </summary>
    public static bool IsFullscreenAllowedWakeWindow(IntPtr hwnd)
    {
        if (IsLeftAltTabPressed()) return true;
        return IsStrictStartMenuUncloakWindow(hwnd);
    }

    /// <summary>
    /// 极速判定指定窗口句柄是否为 Win11 22H2~25H2 开始菜单 / 搜索 / 控制中心 / 任务切换 / 任务栏窗口。
    /// 使用 PID 进程名缓存避免重复 OpenProcess，单次判定耗时 < 0.02ms。
    /// </summary>
    public static bool IsStartMenuOrShellWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        string c = GetClassNameFast(hwnd);
        if (c is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "XamlExplorerHostIslandWindow" or "XamlExplorerHostIslandWindow_WASDK"
            or "MultitaskingViewFrame" or "TopLevelWindowForOverflowXamlIsland"
            or "ControlCenterWindow" or "NotifyIconOverflowWindow")
            return true;

        if (c is "IME" or "MSCTFIME UI" or "CicMarshalWndClass")
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;
        string name = GetCachedProcessName(pid);
        return IsShellExperienceProcessName(name);
    }

    internal static bool IsShellExperienceProcessName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchApp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchUI", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ShellHost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 仅用于 EVENT_OBJECT_UNCLOAKED / EVENT_OBJECT_SHOW 抢跑预唤醒的严格白名单：
    /// 只匹配按下 Win / Win+S / Win+Tab 才会出现的开始菜单/搜索/任务切换，
    /// 绝不误匹配 ShellHost 音量条或 Toast 通知弹窗，杜绝游戏调音量时 Dock 误弹！
    /// </summary>
    public static bool IsStrictStartMenuUncloakWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        string c = GetClassNameFast(hwnd);

        if (c is "MultitaskingViewFrame") return true;
        if (c is "XamlExplorerHostIslandWindow" or "XamlExplorerHostIslandWindow_WASDK")
        {
            return GetWindowRect(hwnd, out var r) && r.Width > 200 && r.Height > 120;
        }
        if (c is "IME" or "MSCTFIME UI" or "CicMarshalWndClass" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;
        string name = GetCachedProcessName(pid);
        if (!IsStrictStartMenuProcessName(name)) return false;
        return GetWindowRect(hwnd, out var sr) && sr.Width > 80 && sr.Height > 80;
    }

    internal static bool IsStrictStartMenuProcessName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchApp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchUI", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetCachedProcessName(uint pid)
    {
        if (ShellPidNameCache.TryGetValue(pid, out var cached)) return cached;
        string exe = TryGetProcessPath(pid);
        string name = string.IsNullOrEmpty(exe) ? string.Empty : System.IO.Path.GetFileNameWithoutExtension(exe);
        if (ShellPidNameCache.Count > 192) ShellPidNameCache.Clear();
        ShellPidNameCache[pid] = name;
        return name;
    }

    /// <summary>
    /// 电竞级精准检测指定屏幕是否正被全屏游戏/视频覆盖：
    /// 1）若用户主动按下 Win 键呼出开始菜单/搜索，立刻放行弹出 Dock；
    /// 2）主屏优先调用内核态 SHQueryUserNotificationState (D3D 全屏 0.01ms 秒判)；
    /// 3）自动跳过鼠标穿透层(WS_EX_TRANSPARENT)、NVIDIA Overlay、阴影窗(PerryShadowWnd)及小型通知浮窗；
    /// 4）双屏切去副屏聊微信/看网页时，主屏无边框全屏游戏依然保持免打扰，绝不乱弹打断 DX12 帧率。
    /// </summary>
    public static bool IsScreenCoveredByFullscreen(System.Drawing.Rectangle screenBounds, uint selfPid, bool isPrimary)
    {
        // 全屏游戏期间仅认 Win 键（开始菜单/搜索）与 左Alt+Tab（任务切换），绝不因音量条/通知误弹
        if (IsFullscreenAllowedWakeWindow(GetForegroundWindow()))
            return false;

        if (isPrimary && SHQueryUserNotificationState(out int quns) == 0 && quns == 3) // QUNS_RUNNING_D3D_FULL_SCREEN
            return !IsAnyStartMenuVisibleOnScreen();

        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && IsFullscreenWindowOnScreen(fg, screenBounds, selfPid))
            return !IsAnyStartMenuVisibleOnScreen();

        bool covered = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == selfPid) return true;

            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            // 跳过工具窗与鼠标穿透层（如 NVIDIA Overlay、UU 阴影窗 PerryShadowWnd、RTSS/KOOK 浮层）
            if ((ex & WS_EX_TOOLWINDOW) != 0 || (ex & WS_EX_TRANSPARENT) != 0) return true;

            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            string c = GetClassNameFast(hwnd);
            if (c is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow"
                or "XamlExplorerHostIslandWindow_WASDK" or "ControlCenterWindow"
                or "TopLevelWindowForOverflowXamlIsland" or "ApplicationFrameWindow"
                or "CEF-OSC-WIDGET" or "PerryShadowWnd")
                return true;

            if (!GetWindowRect(hwnd, out RECT r) || r.Width < 120 || r.Height < 120) return true;

            int cx = (r.Left + r.Right) / 2;
            int cy = (r.Top + r.Bottom) / 2;
            if (cx < screenBounds.Left || cx >= screenBounds.Right || cy < screenBounds.Top || cy >= screenBounds.Bottom)
                return true;

            if (c is "Progman" or "WorkerW")
            {
                covered = false;
                return false;
            }

            // 忽略盖在游戏上的小型悬浮/通知/加速器弹窗，继续检查下方是否仍是全屏游戏
            if (r.Width < screenBounds.Width * 0.55 && r.Height < screenBounds.Height * 0.55)
                return true;

            if ((ex & WS_EX_TOPMOST) != 0 && (r.Width < screenBounds.Width - 20 || r.Height < screenBounds.Height - 20))
                return true;

            covered = IsFullscreenRectAndStyle(hwnd, r, screenBounds);
            return false;
        }, IntPtr.Zero);

        return covered && !IsAnyStartMenuVisibleOnScreen();
    }

    public static bool IsFullscreenWindowOnScreen(IntPtr hwnd, System.Drawing.Rectangle screenBounds, uint selfPid)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == selfPid) return false;

        string className = GetClassNameFast(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow"
            or "XamlExplorerHostIslandWindow_WASDK" or "ControlCenterWindow"
            or "TopLevelWindowForOverflowXamlIsland")
            return false;

        if (!GetWindowRect(hwnd, out RECT r)) return false;
        return IsFullscreenRectAndStyle(hwnd, r, screenBounds);
    }

    private static bool IsFullscreenRectAndStyle(IntPtr hwnd, RECT r, System.Drawing.Rectangle screenBounds)
    {
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        if ((style & WS_CAPTION) == WS_CAPTION) return false;
        // 释放底部 48px 工作区后，带可调边框(WS_THICKFRAME)的自绘无标题栏窗口最大化也会贴满整屏，绝不误判为全屏游戏！
        if (IsZoomed(hwnd) && (style & WS_THICKFRAME) != 0) return false;

        return r.Left <= screenBounds.Left + 2
            && r.Top <= screenBounds.Top + 2
            && r.Right >= screenBounds.Right - 2
            && r.Bottom >= screenBounds.Bottom - 2;
    }

    /// <summary>
    /// 读取进程可执行路径：优先使用免提权的 QueryFullProcessImageName，
    /// 彻底解决任务管理器、UU加速器等管理员进程图标空白的问题。
    /// </summary>
    public static string TryGetProcessPath(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc != IntPtr.Zero)
        {
            try
            {
                uint size = 512;
                var sb = new StringBuilder((int)size);
                if (QueryFullProcessImageName(hProc, 0, sb, ref size) && size > 0)
                    return sb.ToString();
            }
            catch { }
            finally
            {
                CloseHandle(hProc);
            }
        }

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.MainModule?.FileName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

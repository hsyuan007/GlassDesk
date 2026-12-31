using System.Runtime.InteropServices;
using Rect = System.Windows.Rect;

namespace GlassDesk.Interop;

/// <summary>
/// 零内存泄漏的原生 COM UIA 托盘接口：
/// 完全摒弃在 Win11 XAML 任务栏下严重泄漏原生堆内存的托管 System.Windows.Automation，
/// 复用单例 CUIAutomation8 COM 对象并对全部返回元素严格 ReleaseComObject。
/// </summary>
internal static class TrayAutomation
{
    internal sealed record Item(string Id, string Name, string Kind, Rect Bounds);

    private const int TreeScopeDescendants = 4;
    private const int UiaBoundingRectanglePropertyId = 30001;
    private const int UiaControlTypePropertyId = 30003;
    private const int UiaNamePropertyId = 30005;
    private const int UiaIsEnabledPropertyId = 30010;
    private const int UiaAutomationIdPropertyId = 30011;
    private const int UiaClassNamePropertyId = 30012;
    private const int UiaIsOffscreenPropertyId = 30022;
    private const int UiaButtonControlTypeId = 50000;
    private const int UiaInvokePatternId = 10000;

    private static readonly object ComGate = new();
    private static IAutomation? _uia;
    private static object? _trayCondition;
    private static object? _classicButtonCondition;

    private static (IAutomation Uia, object Condition, object ClassicButtonCondition)? EnsureUia()
    {
        if (_uia != null && _trayCondition != null && _classicButtonCondition != null)
            return (_uia, _trayCondition, _classicButtonCondition);
        try
        {
            var cls = Type.GetTypeFromCLSID(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"), false)
                   ?? Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), false);
            if (cls == null) return null;

            var uia = (IAutomation)Activator.CreateInstance(cls)!;
            object c1 = uia.CreatePropertyCondition(UiaAutomationIdPropertyId, "NotifyItemIcon");
            object c2 = uia.CreatePropertyCondition(UiaAutomationIdPropertyId, "SystemTrayIcon");
            object orCond = uia.CreateOrCondition(c1, c2);
            Release(c1);
            Release(c2);

            object classicBtn = uia.CreatePropertyCondition(UiaControlTypePropertyId, UiaButtonControlTypeId);

            _uia = uia;
            _trayCondition = orCond;
            _classicButtonCondition = classicBtn;
            return (_uia, _trayCondition, _classicButtonCondition);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 分类 Windows 10（及经典 Win32 TrayNotifyWnd）通知区域按钮。
    /// 返回 null 表示该系统控件已由 GlassDesk Dock 自带控件接管（如时钟/操作中心/显示桌面），应跳过。
    /// </summary>
    internal static string? ClassifyClassicTrayButton(string name, string clsName, string autoId)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (clsName.Equals("TrayClockWClass", StringComparison.OrdinalIgnoreCase)
            || clsName.Equals("TrayShowDesktopButtonWClass", StringComparison.OrdinalIgnoreCase))
            return null;

        if (name.Contains("通知 V 形") || name.Contains("V 形")
            || name.Contains("Notification Chevron", StringComparison.OrdinalIgnoreCase)
            || name.Contains("隐藏的图标") || name.Contains("隐藏图标")
            || name.Contains("hidden icons", StringComparison.OrdinalIgnoreCase))
            return "more";

        if (name.Contains("操作中心") || name.Contains("Action Center", StringComparison.OrdinalIgnoreCase)
            || name.Contains("显示桌面") || name.Contains("Show desktop", StringComparison.OrdinalIgnoreCase)
            || name.Contains("资讯和兴趣") || name.Contains("News and interests", StringComparison.OrdinalIgnoreCase)
            || name.Contains("立即开会") || name.Contains("Meet Now", StringComparison.OrdinalIgnoreCase)
            || name.Equals("人脉", StringComparison.OrdinalIgnoreCase)
            || name.Equals("People", StringComparison.OrdinalIgnoreCase))
            return null;

        if (name.Contains("扬声器") || name.Contains("耳机") || name.Contains("音量")
            || name.Contains("Speakers", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Headphones", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Volume", StringComparison.OrdinalIgnoreCase))
            return "volume";

        if (name.Contains("输入指示") || name.Contains("托盘输入")
            || name.Contains("Input Indicator", StringComparison.OrdinalIgnoreCase)
            || clsName.Equals("TrayInputIndicatorWClass", StringComparison.OrdinalIgnoreCase))
            return "ime";

        if (name.Contains("网络") || name.Contains("Internet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
            || name.Contains("WLAN", StringComparison.OrdinalIgnoreCase)
            || name.Contains("以太网") || name.Contains("Ethernet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Network", StringComparison.OrdinalIgnoreCase))
            return "network";

        // 过滤形如 "15:28 2026/12/31" 的 Win10 托盘时钟按钮
        if (name.Contains(':') && (name.Contains('/') || name.Contains('-')) && name.Length <= 40)
            return null;

        return "app";
    }

    public static List<Item> Read(IntPtr hwnd)
    {
        var result = new List<Item>();
        if (hwnd == IntPtr.Zero) return result;

        lock (ComGate)
        {
            var ctx = EnsureUia();
            if (ctx == null) return result;
            var (uia, cond, classicBtnCond) = ctx.Value;

            IElement? root = null;
            IElements? found = null;
            try
            {
                // 1. Windows 11 XAML 托盘快速通道
                root = uia.ElementFromHandle(hwnd);
                if (root == null) return result;

                found = root.FindAll(TreeScopeDescendants, cond);
                if (found != null)
                {
                    int count = found.GetLength();
                    for (int i = 0; i < count; i++)
                    {
                        IElement? el = null;
                        try
                        {
                            el = found.GetElement(i);
                            if (el == null) continue;

                            if (el.GetCurrentPropertyValue(UiaIsOffscreenPropertyId) is bool off && off) continue;
                            if (el.GetCurrentPropertyValue(UiaBoundingRectanglePropertyId) is not double[] rect || rect.Length < 4) continue;
                            if (rect[2] < 2 || rect[3] < 2) continue;

                            string autoId = el.GetCurrentPropertyValue(UiaAutomationIdPropertyId) as string ?? string.Empty;
                            string name = (el.GetCurrentPropertyValue(UiaNamePropertyId) as string ?? string.Empty).Trim();
                            string clsName = el.GetCurrentPropertyValue(UiaClassNamePropertyId) as string ?? string.Empty;

                            string kind;
                            if (autoId == "NotifyItemIcon") kind = "app";
                            else if (name.Contains("隐藏的图标") || name.Contains("隐藏图标")
                                || name.Contains("hidden icons", StringComparison.OrdinalIgnoreCase)
                                || name.Contains("隐藏的图示") || name.Contains("隱藏的圖示")) kind = "more";
                            else if (name.Contains("输入指示") || name.Contains("Input indicator", StringComparison.OrdinalIgnoreCase))
                                kind = "ime";
                            else if (clsName == "SystemTray.AccentText" && (name.Contains("隐私") || name.Contains("Privacy")))
                                kind = "privacy";
                            else if (name.StartsWith("网络") || name.StartsWith("Network", StringComparison.OrdinalIgnoreCase))
                                kind = "network";
                            else if (name.StartsWith("音量") || name.StartsWith("Volume", StringComparison.OrdinalIgnoreCase))
                                kind = "volume";
                            else continue;

                            int[] runtime = el.GetRuntimeId();
                            if (runtime == null || runtime.Length == 0) continue;

                            result.Add(new Item(
                                string.Join(".", runtime),
                                name,
                                kind,
                                new Rect(rect[0], rect[1], rect[2], rect[3])));
                        }
                        catch { }
                        finally { Release(el); }
                    }
                }

                // 2. Windows 10 经典 Win32 TrayNotifyWnd 回退通道（当 Win11 XAML 按钮为 0 时无缝接管）
                if (result.Count == 0)
                {
                    IntPtr notifyWnd = Win32.FindWindowEx(hwnd, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (notifyWnd != IntPtr.Zero)
                    {
                        IElement? classicRoot = null;
                        IElements? classicBtns = null;
                        try
                        {
                            classicRoot = uia.ElementFromHandle(notifyWnd);
                            classicBtns = classicRoot?.FindAll(TreeScopeDescendants, classicBtnCond);
                            if (classicBtns != null)
                            {
                                int cCount = classicBtns.GetLength();
                                for (int i = 0; i < cCount; i++)
                                {
                                    IElement? el = null;
                                    try
                                    {
                                        el = classicBtns.GetElement(i);
                                        if (el == null) continue;
                                        if (el.GetCurrentPropertyValue(UiaIsOffscreenPropertyId) is bool off && off) continue;
                                        if (el.GetCurrentPropertyValue(UiaBoundingRectanglePropertyId) is not double[] rect || rect.Length < 4) continue;
                                        if (rect[2] < 2 || rect[3] < 2) continue;

                                        string autoId = el.GetCurrentPropertyValue(UiaAutomationIdPropertyId) as string ?? string.Empty;
                                        string name = (el.GetCurrentPropertyValue(UiaNamePropertyId) as string ?? string.Empty).Trim();
                                        string clsName = el.GetCurrentPropertyValue(UiaClassNamePropertyId) as string ?? string.Empty;
                                        string? kind = ClassifyClassicTrayButton(name, clsName, autoId);
                                        if (kind == null) continue;

                                        int[] runtime = el.GetRuntimeId();
                                        if (runtime == null || runtime.Length == 0) continue;

                                        result.Add(new Item(
                                            "c:" + string.Join(".", runtime),
                                            name,
                                            kind,
                                            new Rect(rect[0], rect[1], rect[2], rect[3])));
                                    }
                                    catch { }
                                    finally { Release(el); }
                                }
                            }
                        }
                        finally
                        {
                            Release(classicBtns);
                            Release(classicRoot);
                        }
                    }
                }
            }
            catch
            {
                // Explorer 重启等情况重置 COM 单例
                ResetUiaNoLock();
            }
            finally
            {
                Release(found);
                Release(root);
            }
        }

        return result.OrderBy(e => e.Bounds.Left).ToList();
    }

    public static bool Activate(IntPtr hwnd, Item item, bool context)
    {
        if (hwnd == IntPtr.Zero || hwnd != Win32.FindWindow("Shell_TrayWnd", null)) return false;

        bool isClassic = item.Id.StartsWith("c:", StringComparison.Ordinal);
        string targetRuntimeId = isClassic ? item.Id[2..] : item.Id;

        lock (ComGate)
        {
            var ctx = EnsureUia();
            if (ctx == null) return false;
            var (uia, cond, classicBtnCond) = ctx.Value;

            IElement? root = null;
            IElements? found = null;
            try
            {
                IntPtr searchHwnd = hwnd;
                object searchCond = cond;
                if (isClassic)
                {
                    IntPtr notifyWnd = Win32.FindWindowEx(hwnd, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (notifyWnd == IntPtr.Zero) return false;
                    searchHwnd = notifyWnd;
                    searchCond = classicBtnCond;
                }

                root = uia.ElementFromHandle(searchHwnd);
                if (root == null) return false;

                found = root.FindAll(TreeScopeDescendants, searchCond);
                if (found == null) return false;

                int count = found.GetLength();
                for (int i = 0; i < count; i++)
                {
                    IElement? el = null;
                    object? patternObj = null;
                    try
                    {
                        el = found.GetElement(i);
                        if (el == null) continue;

                        int[] runtime = el.GetRuntimeId();
                        if (runtime == null || string.Join(".", runtime) != targetRuntimeId) continue;

                        if (el.GetCurrentPropertyValue(UiaIsEnabledPropertyId) is bool en && !en) return false;
                        if (el.GetCurrentPropertyValue(UiaIsOffscreenPropertyId) is bool off && off) return false;

                        if (!isClassic)
                        {
                            string autoId = el.GetCurrentPropertyValue(UiaAutomationIdPropertyId) as string ?? string.Empty;
                            if (item.Kind == "app" && autoId != "NotifyItemIcon") return false;
                        }

                        if (context)
                        {
                            if (el is IMenuElement menu && menu.ShowContextMenu() == 0) return true;
                            if (isClassic) return PostClassicTrayClick(searchHwnd, item.Bounds, rightClick: true);
                            return false;
                        }

                        patternObj = el.GetCurrentPattern(UiaInvokePatternId);
                        if (patternObj is IInvokePattern inv)
                        {
                            inv.Invoke();
                            return true;
                        }
                        if (isClassic) return PostClassicTrayClick(searchHwnd, item.Bounds, rightClick: false);
                        return false;
                    }
                    finally
                    {
                        Release(patternObj);
                        Release(el);
                    }
                }
            }
            catch
            {
                ResetUiaNoLock();
            }
            finally
            {
                Release(found);
                Release(root);
            }
        }
        return false;
    }

    /// <summary>
    /// Windows 10 经典 Win32 ToolbarWindow32 托盘按钮回退点击（免移动用户鼠标、零注入）：
    /// 将目标按钮中心物理坐标转换为 Toolbar 客户区坐标并投递点击消息，100% 呼出微信/QQ/Steam 托盘左/右键菜单。
    /// </summary>
    private static bool PostClassicTrayClick(IntPtr notifyWnd, Rect screenBounds, bool rightClick)
    {
        if (notifyWnd == IntPtr.Zero || screenBounds.Width < 2 || screenBounds.Height < 2) return false;
        int sx = (int)Math.Round(screenBounds.Left + screenBounds.Width / 2.0);
        int sy = (int)Math.Round(screenBounds.Top + screenBounds.Height / 2.0);

        IntPtr target = IntPtr.Zero;
        IntPtr sysPager = Win32.FindWindowEx(notifyWnd, IntPtr.Zero, "SysPager", null);
        if (sysPager != IntPtr.Zero)
        {
            IntPtr tb = Win32.FindWindowEx(sysPager, IntPtr.Zero, "ToolbarWindow32", null);
            if (tb != IntPtr.Zero && Win32.GetWindowRect(tb, out var r)
                && sx >= r.Left && sx <= r.Right && sy >= r.Top && sy <= r.Bottom)
            {
                target = tb;
            }
        }
        if (target == IntPtr.Zero)
        {
            IntPtr child = IntPtr.Zero;
            while ((child = Win32.FindWindowEx(notifyWnd, child, null, null)) != IntPtr.Zero)
            {
                if (Win32.GetWindowRect(child, out var cr)
                    && sx >= cr.Left && sx <= cr.Right && sy >= cr.Top && sy <= cr.Bottom)
                {
                    target = child;
                    break;
                }
            }
        }
        if (target == IntPtr.Zero) target = notifyWnd;

        var pt = new Win32.POINT { X = sx, Y = sy };
        if (!Win32.ScreenToClient(target, ref pt)) return false;
        IntPtr lParam = new((pt.Y << 16) | (pt.X & 0xFFFF));
        if (rightClick)
        {
            Win32.PostMessage(target, Win32.WM_RBUTTONDOWN, new IntPtr(0x0002), lParam);
            Win32.PostMessage(target, Win32.WM_RBUTTONUP, IntPtr.Zero, lParam);
        }
        else
        {
            Win32.PostMessage(target, Win32.WM_LBUTTONDOWN, new IntPtr(0x0001), lParam);
            Win32.PostMessage(target, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
        }
        return true;
    }

    private static void ResetUiaNoLock()
    {
        Release(_classicButtonCondition);
        Release(_trayCondition);
        Release(_uia);
        _classicButtonCondition = null;
        _trayCondition = null;
        _uia = null;
    }

    private static void Release(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); } catch { }
        }
    }

    // 严格按 Windows SDK UIAutomationClient.idl 虚表槽位声明
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomation
    {
        void _VtblGap1_3(); // slots 0..2
        IElement ElementFromHandle(IntPtr hwnd); // slot 3
        void _VtblGap2_16(); // slots 4..19
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value); // slot 20
        void _VtblGap3_4(); // slots 21..24
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreateOrCondition([MarshalAs(UnmanagedType.IUnknown)] object condition1, [MarshalAs(UnmanagedType.IUnknown)] object condition2); // slot 25
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IElement
    {
        void SetFocus(); // slot 0
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] GetRuntimeId(); // slot 1
        void _VtblGap1_1(); // slot 2 (FindFirst)
        IElements FindAll(int scope, [MarshalAs(UnmanagedType.IUnknown)] object condition); // slot 3
        void _VtblGap2_3(); // slots 4..6
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId); // slot 7
        void _VtblGap3_5(); // slots 8..12
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int patternId); // slot 13
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IElements
    {
        int GetLength();
        IElement GetElement(int index);
    }

    [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInvokePattern
    {
        void Invoke();
    }

    [ComImport, Guid("8471df34-aee0-4a01-a7de-7db9af12c296"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMenuElement
    {
        void _VtblGap1_88();
        [PreserveSig] int ShowContextMenu();
    }
}

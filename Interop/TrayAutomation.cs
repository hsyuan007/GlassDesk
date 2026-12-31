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
    private const int UiaNamePropertyId = 30005;
    private const int UiaIsEnabledPropertyId = 30010;
    private const int UiaAutomationIdPropertyId = 30011;
    private const int UiaClassNamePropertyId = 30012;
    private const int UiaIsOffscreenPropertyId = 30022;
    private const int UiaInvokePatternId = 10000;

    private static readonly object ComGate = new();
    private static IAutomation? _uia;
    private static object? _trayCondition;

    private static (IAutomation Uia, object Condition)? EnsureUia()
    {
        if (_uia != null && _trayCondition != null) return (_uia, _trayCondition);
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

            _uia = uia;
            _trayCondition = orCond;
            return (_uia, _trayCondition);
        }
        catch
        {
            return null;
        }
    }

    public static List<Item> Read(IntPtr hwnd)
    {
        var result = new List<Item>();
        if (hwnd == IntPtr.Zero) return result;

        lock (ComGate)
        {
            var ctx = EnsureUia();
            if (ctx == null) return result;
            var (uia, cond) = ctx.Value;

            IElement? root = null;
            IElements? found = null;
            try
            {
                root = uia.ElementFromHandle(hwnd);
                if (root == null) return result;

                found = root.FindAll(TreeScopeDescendants, cond);
                if (found == null) return result;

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
                    catch
                    {
                        // 忽略瞬态消失的元素
                    }
                    finally
                    {
                        Release(el);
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

        lock (ComGate)
        {
            var ctx = EnsureUia();
            if (ctx == null) return false;
            var (uia, cond) = ctx.Value;

            IElement? root = null;
            IElements? found = null;
            try
            {
                root = uia.ElementFromHandle(hwnd);
                if (root == null) return false;

                found = root.FindAll(TreeScopeDescendants, cond);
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
                        if (runtime == null || string.Join(".", runtime) != item.Id) continue;

                        if (el.GetCurrentPropertyValue(UiaIsEnabledPropertyId) is bool en && !en) return false;
                        if (el.GetCurrentPropertyValue(UiaIsOffscreenPropertyId) is bool off && off) return false;

                        string autoId = el.GetCurrentPropertyValue(UiaAutomationIdPropertyId) as string ?? string.Empty;
                        if (item.Kind == "app" && autoId != "NotifyItemIcon") return false;

                        if (context)
                        {
                            return el is IMenuElement menu && menu.ShowContextMenu() == 0;
                        }

                        patternObj = el.GetCurrentPattern(UiaInvokePatternId);
                        if (patternObj is IInvokePattern inv)
                        {
                            inv.Invoke();
                            return true;
                        }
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

    private static void ResetUiaNoLock()
    {
        Release(_trayCondition);
        Release(_uia);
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

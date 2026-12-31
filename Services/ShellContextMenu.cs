using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace GlassDesk.Services;

/// <summary>
/// 原生 Windows 桌面文件操作与完整 Shell 右键菜单服务（0% 注入、严格释放全部 COM/PIDL/HMENU 句柄，零泄漏）：
/// 提供剪切、复制、粘贴、安全重命名、回收站删除、管理员运行、打开目标所在位置、复制地址、属性弹窗，
/// 以及按需展开 100% 完整的 Windows 原生 Shell 上下文菜单（含 QQ 发送、压缩软件、记事本编辑等全部扩展项）。
/// </summary>
public static class ShellContextMenu
{
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;

    private const uint CMF_NORMAL = 0x00000000;
    private const uint CMF_EXPLORE = 0x00000004;
    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint CMD_FIRST = 1;
    private const uint CMD_LAST = 0x7FFF;

    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");

    /// <summary>
    /// 将桌面文件/文件夹以标准 Windows FileDrop 格式写入剪贴板（支持复制或剪切，与资源管理器/微信/QQ 完全互通）。
    /// </summary>
    public static bool CopyToClipboard(string fullPath, bool cut)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
            return false;

        try
        {
            var files = new StringCollection { fullPath };
            var data = new DataObject();
            data.SetFileDropList(files);
            byte[] dropEffect = BitConverter.GetBytes(cut ? 2 : 1); // 2=DROPEFFECT_MOVE, 1=DROPEFFECT_COPY
            data.SetData("Preferred DropEffect", new MemoryStream(dropEffect));
            Clipboard.SetDataObject(data, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool CanPasteFromClipboard()
    {
        try
        {
            return Clipboard.ContainsFileDropList();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 将剪贴板中的文件或文件夹粘贴到当前用户桌面（自动识别复制/剪切，自动避重名不覆盖原文件）。
    /// </summary>
    public static int PasteClipboardToDesktop(out string? firstPastedFileName)
    {
        firstPastedFileName = null;
        try
        {
            if (!Clipboard.ContainsFileDropList()) return 0;
            var files = Clipboard.GetFileDropList();
            if (files == null || files.Count == 0) return 0;

            bool isMove = false;
            try
            {
                if (Clipboard.GetDataObject()?.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
                {
                    byte[] buf = new byte[4];
                    ms.Position = 0;
                    _ = ms.Read(buf, 0, 4);
                    isMove = (BitConverter.ToInt32(buf, 0) & 2) != 0;
                }
            }
            catch { }

            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            int count = 0;

            foreach (string? src in files)
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                bool isDir = Directory.Exists(src);
                bool isFile = File.Exists(src);
                if (!isDir && !isFile) continue;

                string name = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(name)) continue;

                string target = BuildUniqueDestinationPath(desktopDir, name, isDir);
                try
                {
                    if (isFile)
                    {
                        if (isMove)
                        {
                            if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                                continue;
                            File.Move(src, target);
                        }
                        else
                        {
                            File.Copy(src, target, overwrite: false);
                        }
                    }
                    else
                    {
                        if (isMove && string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
                        {
                            Directory.Move(src, target);
                        }
                        else
                        {
                            CopyDirectoryRecursive(src, target);
                            if (isMove) Directory.Delete(src, recursive: true);
                        }
                    }
                    firstPastedFileName ??= Path.GetFileName(target);
                    count++;
                }
                catch { }
            }

            if (isMove && count > 0)
            {
                try { Clipboard.Clear(); } catch { }
            }
            return count;
        }
        catch
        {
            return 0;
        }
    }

    internal static string BuildUniqueDestinationPath(string directory, string fileName, bool isDirectory)
    {
        string candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;

        string stem = isDirectory ? fileName : Path.GetFileNameWithoutExtension(fileName);
        string ext = isDirectory ? string.Empty : Path.GetExtension(fileName);

        string copyFirst = Path.Combine(directory, $"{stem} - 副本{ext}");
        if (!File.Exists(copyFirst) && !Directory.Exists(copyFirst)) return copyFirst;

        for (int i = 2; i < 1000; i++)
        {
            string next = Path.Combine(directory, $"{stem} - 副本 ({i}){ext}");
            if (!File.Exists(next) && !Directory.Exists(next)) return next;
        }
        return Path.Combine(directory, $"{stem}_{DateTime.Now:HHmmss}{ext}");
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: false);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
        }
    }

    /// <summary>
    /// 纯逻辑计算桌面文件安全重命名路径（过滤 Windows 非法文件名字符，自动保留 .lnk/.url 快捷方式后缀）。
    /// </summary>
    internal static bool TryComputeRenamedPath(
        string fullPath,
        string newDisplayName,
        out string newFullPath,
        out string newFileName,
        out string error)
    {
        newFullPath = string.Empty;
        newFileName = string.Empty;
        error = string.Empty;

        string trimmed = (newDisplayName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "名称不能为空。";
            return false;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        if (trimmed.IndexOfAny(invalid) >= 0)
        {
            error = "名称不能包含 \\ / : * ? \" < > | 等系统保留字符。";
            return false;
        }

        string dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string oldExt = Path.GetExtension(fullPath);
        bool keepShortcutExt = oldExt.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            || oldExt.Equals(".url", StringComparison.OrdinalIgnoreCase);

        if (keepShortcutExt && !trimmed.EndsWith(oldExt, StringComparison.OrdinalIgnoreCase))
            newFileName = trimmed + oldExt;
        else
            newFileName = trimmed;

        newFullPath = Path.Combine(dir, newFileName);
        return true;
    }

    public static bool RenameDesktopItem(string fullPath, string newDisplayName, out string? newFileName, out string error)
    {
        newFileName = null;
        if (!TryComputeRenamedPath(fullPath, newDisplayName, out string newFullPath, out string computedName, out error))
            return false;

        if (string.Equals(fullPath, newFullPath, StringComparison.OrdinalIgnoreCase))
        {
            newFileName = computedName;
            return true;
        }

        if (File.Exists(newFullPath) || Directory.Exists(newFullPath))
        {
            error = $"桌面上已存在同名项目「{computedName}」。";
            return false;
        }

        try
        {
            if (Directory.Exists(fullPath)) Directory.Move(fullPath, newFullPath);
            else if (File.Exists(fullPath)) File.Move(fullPath, newFullPath);
            else
            {
                error = "源文件不存在。";
                return false;
            }
            newFileName = computedName;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void RunAsAdministrator(string fullPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(fullPath)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 弹窗点击了取消
        }
        catch (Exception ex)
        {
            MessageBox.Show($"以管理员身份运行失败：{ex.Message}", "GlassDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 模拟 Windows 快捷方式右键「打开文件所在的位置」：若为 .lnk 优先解析并定位到真实目标程序所在目录。
    /// </summary>
    public static void OpenFileLocation(string fullPath)
    {
        string target = fullPath;
        if (fullPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
        {
            object? shellObj = null;
            object? scObj = null;
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t != null)
                {
                    shellObj = Activator.CreateInstance(t);
                    if (shellObj != null)
                    {
                        dynamic shell = shellObj;
                        dynamic sc = shell.CreateShortcut(fullPath);
                        scObj = sc;
                        string resolved = (string)(sc.TargetPath ?? string.Empty);
                        if (!string.IsNullOrWhiteSpace(resolved) && (File.Exists(resolved) || Directory.Exists(resolved)))
                            target = resolved;
                    }
                }
            }
            catch { }
            finally
            {
                if (scObj != null && Marshal.IsComObject(scObj)) Marshal.FinalReleaseComObject(scObj);
                if (shellObj != null && Marshal.IsComObject(shellObj)) Marshal.FinalReleaseComObject(shellObj);
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public static void CopyPathToClipboard(string fullPath)
    {
        try { Clipboard.SetText(fullPath); } catch { }
    }

    public static bool ShowFileProperties(string fullPath)
    {
        try
        {
            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_INVOKEIDLIST,
                lpVerb = "properties",
                lpFile = fullPath,
                nShow = SW_SHOW,
            };
            return ShellExecuteEx(ref info);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 安全删除桌面文件/文件夹并移入 Windows 回收站（可随时还原）。
    /// </summary>
    public static bool MoveToRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
            return false;

        try
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = fullPath + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT,
            };
            return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 按需弹出 100% 完整的 Windows 原生 Shell 文件右键菜单（含通过 QQ 发送、压缩软件、记事本编辑、共享、属性等全部系统与第三方扩展），
    /// 关闭后严格释放全部 PIDL / COM / HMENU 句柄，保证零内存与句柄泄漏。
    /// </summary>
    public static bool ShowNativeShellContextMenu(IntPtr ownerHwnd, string fullPath, int screenX, int screenY)
    {
        if (ownerHwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(fullPath)) return false;
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return false;

        IntPtr pidl = IntPtr.Zero;
        IntPtr hMenu = IntPtr.Zero;
        object? parentObj = null;
        object? cmObj = null;

        try
        {
            int hr = SHParseDisplayName(fullPath, IntPtr.Zero, out pidl, 0, out _);
            if (hr != 0 || pidl == IntPtr.Zero) return false;

            Guid iidSf = IID_IShellFolder;
            hr = SHBindToParent(pidl, ref iidSf, out parentObj, out IntPtr childPidl);
            if (hr != 0 || parentObj is not IShellFolder shellFolder || childPidl == IntPtr.Zero)
                return false;

            Guid iidCm = IID_IContextMenu;
            IntPtr[] apidl = [childPidl];
            hr = shellFolder.GetUIObjectOf(ownerHwnd, 1, apidl, ref iidCm, IntPtr.Zero, out cmObj);
            if (hr != 0 || cmObj is not IContextMenu contextMenu)
                return false;

            hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return false;

            contextMenu.QueryContextMenu(hMenu, 0, CMD_FIRST, CMD_LAST, CMF_NORMAL | CMF_EXPLORE);

            // 允许菜单响应键盘与点击失焦自动关闭
            SetForegroundWindow(ownerHwnd);
            uint selected = TrackPopupMenuEx(
                hMenu,
                TPM_LEFTALIGN | TPM_RETURNCMD | TPM_RIGHTBUTTON,
                screenX,
                screenY,
                ownerHwnd,
                IntPtr.Zero);

            if (selected >= CMD_FIRST)
            {
                var invoke = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    hwnd = ownerHwnd,
                    lpVerb = (IntPtr)(selected - CMD_FIRST),
                    nShow = SW_SHOW,
                };
                contextMenu.InvokeCommand(ref invoke);
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
            if (cmObj != null && Marshal.IsComObject(cmObj))
                try { Marshal.FinalReleaseComObject(cmObj); } catch { }
            if (parentObj != null && Marshal.IsComObject(parentObj))
                try { Marshal.FinalReleaseComObject(parentObj); } catch { }
            if (pidl != IntPtr.Zero) ILFree(pidl);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr lpTitle;
        public IntPtr lpVerbW;
        public IntPtr lpParametersW;
        public IntPtr lpDirectoryW;
        public IntPtr lpTitleW;
        public int ptInvokeX;
        public int ptInvokeY;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E6-0000-0000-C000-000000000046")]
    private interface IShellFolder
    {
        void ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, out uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
        void EnumObjects(IntPtr hwnd, uint grfFlags, out IntPtr ppenumIDList);
        void BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        void BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        void CreateViewObject(IntPtr hwndOwner, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        void GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E4-0000-0000-C000-000000000046")]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT FileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv, out IntPtr ppidlLast);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}

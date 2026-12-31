using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using GlassDesk.Interop;

namespace GlassDesk.Services;

/// <summary>
/// 高清 Windows Shell 图标提取与缓存服务：
/// 按实际像素选择源图，快捷方式优先使用目标图标，文件夹和文档使用大图标列表。
/// </summary>
public static class IconHelper
{
    private const int MaxCacheEntries = 360;
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? GetIcon(string path, bool hideShortcutArrows = true, double displayPixels = 38)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        // 按常用资源档位缓存，避免把一张小图反复放大，超过上限时自动清理防长周期内存累积
        int pixels = displayPixels <= 32 ? 32 : displayPixels <= 48 ? 48 : displayPixels <= 64 ? 64 : 128;
        string key = pixels + (hideShortcutArrows ? "NA|" : "AR|") + path;
        if (Cache.Count >= MaxCacheEntries && !Cache.ContainsKey(key)) Cache.Clear();
        return Cache.GetOrAdd(key, _ => ExtractIconInternal(path, hideShortcutArrows, pixels));
    }

    public static void ClearCache() => Cache.Clear();

    private static ImageSource? ExtractIconInternal(string path, bool hideShortcutArrows, int pixels)
    {
        try
        {
            // 1. Steam / 游戏 .url 快捷方式：解析 IconFile 直接获取高清游戏图标（天然无箭头）
            if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            {
                var urlIcon = TryExtractUrlFileIcon(path, pixels);
                if (urlIcon != null) return urlIcon;
            }

            // 2. .lnk 快捷方式去箭头：解析目标 IconLocation 或 TargetPath，提取目标图标
            if (hideShortcutArrows && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            {
                var cleanLnk = TryExtractCleanLnkIcon(path, pixels);
                if (cleanLnk != null) return cleanLnk;
            }

            // 3. .exe / .ico 直接用 PrivateExtractIcons 按档位提取图标
            if (File.Exists(path) && (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)))
            {
                var hi = TryPrivateExtract(path, 0, pixels);
                if (hi != null) return hi;
            }

            // 4. 文件夹与普通文档直接走 Shell 提取（无快捷方式叠标）
            return ExtractShellIcon(path, hideShortcutArrows);
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? TryExtractCleanLnkIcon(string lnkPath, int pixels)
    {
        object? shellObj = null;
        object? shortcutObj = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            shellObj = Activator.CreateInstance(shellType);
            if (shellObj == null) return null;

            dynamic shell = shellObj;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcutObj = shortcut;

            string iconLocation = (string)(shortcut.IconLocation ?? string.Empty);
            string targetPath = (string)(shortcut.TargetPath ?? string.Empty);

            // 优先使用快捷方式指定的 IconLocation（格式如 "C:\foo\app.exe,0" 或 "C:\foo\icon.ico,0"）
            if (!string.IsNullOrWhiteSpace(iconLocation))
            {
                var (iconFile, iconIdx) = ParseIconLocation(iconLocation);
                if (!string.IsNullOrWhiteSpace(iconFile))
                {
                    iconFile = Environment.ExpandEnvironmentVariables(iconFile);
                    if (File.Exists(iconFile))
                    {
                        var img = TryLoadIcoOrExtract(iconFile, iconIdx, pixels);
                        if (img != null) return img;
                    }
                }
            }

            // 其次使用 TargetPath 指向的程序或目录
            if (!string.IsNullOrWhiteSpace(targetPath))
            {
                targetPath = Environment.ExpandEnvironmentVariables(targetPath);
                if (File.Exists(targetPath))
                {
                    var img = TryLoadIcoOrExtract(targetPath, 0, pixels) ?? ExtractShellIcon(targetPath);
                    if (img != null) return img;
                }
                else if (Directory.Exists(targetPath))
                {
                    return ExtractShellIcon(targetPath);
                }
            }
            else return TryPackageLogo(lnkPath, pixels);
        }
        catch
        {
            // 回退到默认 Shell 图标
        }
        finally
        {
            if (shortcutObj != null && Marshal.IsComObject(shortcutObj)) Marshal.FinalReleaseComObject(shortcutObj);
            if (shellObj != null && Marshal.IsComObject(shellObj)) Marshal.FinalReleaseComObject(shellObj);
        }
        return null;
    }

    // 商店应用快捷方式可能没有文件目标。按应用 ID 在已安装应用中查询徽标。
    private static ImageSource? TryPackageLogo(string link, int pixels)
    {
        List<object> refs = [];
        dynamic Keep(object obj) { refs.Add(obj); return obj; }
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return null;
            dynamic shell = Keep(Activator.CreateInstance(type)!);
            dynamic folder = Keep(shell.NameSpace(Path.GetDirectoryName(link)));
            dynamic shortcut = Keep(folder.ParseName(Path.GetFileName(link)));
            if (shortcut.ExtendedProperty("System.Link.TargetParsingPath") is not string id
                || !id.Contains('!') || id.IndexOfAny(['\\', '/', ':']) >= 0) return null;
            dynamic apps = Keep(shell.NameSpace("shell:AppsFolder"));
            dynamic app = Keep(apps.ParseName(id));
            if (app.ExtendedProperty("System.AppUserModel.PackageInstallPath") is not string dir
                || string.IsNullOrWhiteSpace(dir)) return null;
            var xml = XDocument.Load(Path.Combine(dir, "AppxManifest.xml"));
            string? logo = xml.Descendants().FirstOrDefault(x => x.Name.LocalName == "Application"
                && (string?)x.Attribute("Id") == id.Split('!')[1])?.Elements()
                .FirstOrDefault(x => x.Name.LocalName == "VisualElements")?.Attribute("Square44x44Logo")?.Value;
            if (string.IsNullOrEmpty(logo)) return null;
            string path = Path.GetFullPath(logo, dir);
            if (!path.StartsWith(Path.TrimEndingDirectorySeparator(dir) + "\\", StringComparison.OrdinalIgnoreCase)) return null;
            string stem = Path.ChangeExtension(path, null);
            foreach (string file in new[] { $"{stem}.targetsize-{pixels}_altform-unplated.png",
                $"{stem}.targetsize-256_altform-unplated.png", $"{stem}.scale-200.png", path })
                if (File.Exists(file)) return TryLoadIcoOrExtract(file, 0, pixels);
        }
        catch { /* 保留普通 Shell 回退路径。 */ }
        finally
        {
            for (int i = refs.Count - 1; i >= 0; i--)
                if (refs[i] != null && Marshal.IsComObject(refs[i])) Marshal.FinalReleaseComObject(refs[i]);
        }
        return null;
    }

    private static (string FilePath, int Index) ParseIconLocation(string raw)
    {
        string trimmed = raw.Trim();
        int comma = trimmed.LastIndexOf(',');
        if (comma > 0)
        {
            string left = trimmed[..comma].Trim().Trim('"');
            string right = trimmed[(comma + 1)..].Trim();
            if (int.TryParse(right, out int idx))
            {
                return (left, idx);
            }
        }
        return (trimmed.Trim('"'), 0);
    }

    private static ImageSource? TryExtractUrlFileIcon(string urlPath, int pixels)
    {
        string? iconFile = null;
        int iconIndex = 0;
        foreach (var line in File.ReadLines(urlPath))
        {
            if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
            {
                iconFile = Environment.ExpandEnvironmentVariables(line["IconFile=".Length..].Trim().Trim('"'));
            }
            else if (line.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line["IconIndex=".Length..].Trim(), out iconIndex);
            }
        }

        if (string.IsNullOrWhiteSpace(iconFile) || !File.Exists(iconFile)) return null;
        return TryLoadIcoOrExtract(iconFile, iconIndex, pixels);
    }

    private static ImageSource? TryLoadIcoOrExtract(string iconFile, int iconIndex, int pixels)
    {
        if (iconFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || iconFile.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(iconFile, UriKind.Absolute);
                bmp.DecodePixelWidth = pixels;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { }
        }

        // 用 PrivateExtractIcons 提取透明 HICON（兼容 .ico/.exe/.dll）
        var hi = TryPrivateExtract(iconFile, iconIndex, pixels);
        if (hi != null) return hi;

        var large = new IntPtr[1];
        uint extracted = Win32.ExtractIconEx(iconFile, iconIndex, large, null, 1);
        if (extracted > 0 && large[0] != IntPtr.Zero)
        {
            try
            {
                return ConvertHIconToImageSource(large[0]);
            }
            finally
            {
                Win32.DestroyIcon(large[0]);
            }
        }
        return null;
    }

    private static ImageSource? TryPrivateExtract(string file, int index, int size)
    {
        var icons = new IntPtr[1];
        var ids = new uint[1];
        uint count = Win32.PrivateExtractIcons(file, index, size, size, icons, ids, 1, 0);
        if (count > 0 && icons[0] != IntPtr.Zero)
        {
            try
            {
                return ConvertHIconToImageSource(icons[0]);
            }
            finally
            {
                Win32.DestroyIcon(icons[0]);
            }
        }
        return null;
    }

    private static ImageSource? ExtractShellIcon(string path, bool clean = true)
    {
        var shinfo = new Win32.SHFILEINFO();
        if (clean && (Directory.Exists(path) || File.Exists(path)))
        {
            var large = TryGetExtraLargeIcon(path);
            if (large != null) return large;
        }
        uint flags = Win32.SHGFI_ICON | Win32.SHGFI_LARGEICON;
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            flags |= Win32.SHGFI_USEFILEATTRIBUTES;
        }

        IntPtr res = Win32.SHGetFileInfo(path, 0, ref shinfo, (uint)Marshal.SizeOf<Win32.SHFILEINFO>(), flags);
        if (res == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero) return null;

        try
        {
            return ConvertHIconToImageSource(shinfo.hIcon);
        }
        finally
        {
            Win32.DestroyIcon(shinfo.hIcon);
        }
    }

    private static ImageSource? TryGetExtraLargeIcon(string path)
    {
        const uint SHGFI_SYSICONINDEX = 0x4000;
        const int SHIL_EXTRALARGE = 2;
        const uint ILD_TRANSPARENT = 1;
        Guid imageListId = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
        IntPtr list = IntPtr.Zero, icon = IntPtr.Zero;
        try
        {
            var info = new Win32.SHFILEINFO();
            if (Win32.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<Win32.SHFILEINFO>(),
                    SHGFI_SYSICONINDEX) == IntPtr.Zero || info.iIcon < 0) return null;
            if (SHGetImageList(SHIL_EXTRALARGE, ref imageListId, out list) != 0 || list == IntPtr.Zero)
                return null;
            icon = ImageList_GetIcon(list, info.iIcon, ILD_TRANSPARENT);
            return icon != IntPtr.Zero ? ConvertHIconToImageSource(icon) : null;
        }
        catch (Exception) { return null; } // 取不到扩展图标时保留普通 Shell 图标。
        finally
        {
            if (icon != IntPtr.Zero) Win32.DestroyIcon(icon);
            if (list != IntPtr.Zero) Marshal.Release(list);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetImageList(int size, ref Guid iid, out IntPtr list);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr ImageList_GetIcon(IntPtr list, int index, uint flags);

    private static ImageSource? ConvertHIconToImageSource(IntPtr hIcon)
    {
        var src = Imaging.CreateBitmapSourceFromHIcon(
            hIcon,
            Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());
        src.Freeze();
        return src;
    }
}

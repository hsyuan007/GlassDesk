using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using GlassDesk.Interop;

namespace GlassDesk.Services;

/// <summary>
/// 只读取 Windows 缓存的图标。显示哪些图标、顺序、提示文字和可用操作均来自当前的系统按钮。
/// 优先按 Windows 返回的图标坐标匹配，无法取得图标位置时才按名称匹配。
/// </summary>
internal static class TrayImages
{
    private sealed record Candidate(string File, string Tip, string Folder, byte[]? Png, Guid Guid, uint? Uid, bool Pinned);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ImageSource> Images = new();
    private static string _lastIds = "";
    private static DateTime _nextRead;

    internal static void Resolve(IEnumerable<TrayAutomation.Item> visible)
    {
        var apps = visible.Where(x => x.Kind == "app").ToList();
        lock (Gate)
        {
            if (apps.Count == 0) { Images.Clear(); _lastIds = ""; return; }
            string ids = string.Join("|", apps.Select(a => a.Id));
            if (DateTime.UtcNow >= _nextRead || _lastIds != ids)
            {
                var candidates = ReadIcons();
                _lastIds = ids;
                Images.Clear();
                var handles = GetCandidateWindows(candidates);
                foreach (var icon in candidates)
                {
                    if (Images.Count == apps.Count) break;
                    foreach (var rect in Locate(icon, handles))
                    {
                        var app = apps.FirstOrDefault(a => a.Bounds.Contains(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
                        if (app != null && !Images.ContainsKey(app.Id) && Decode(icon.Png) is { } png)
                            Images[app.Id] = png;
                    }
                }

                foreach (var app in apps.Where(x => !Images.ContainsKey(x.Id)))
                {
                    var record = candidates.Where(x => Match(x, app.Name) > 0)
                        .OrderByDescending(x => Match(x, app.Name)).ThenByDescending(x => x.Pinned).FirstOrDefault();
                    if (record != null && Decode(record.Png) is { } png) Images[app.Id] = png;
                }
                _nextRead = DateTime.UtcNow.AddSeconds(Images.Count < apps.Count ? 12 : 45);
            }
        }
    }

    internal static ImageSource? Get(TrayAutomation.Item app)
    {
        lock (Gate) return Images.GetValueOrDefault(app.Id);
    }

    private static int Match(Candidate c, string name)
    {
        int Score(string s) => s.Length >= 2 && name.StartsWith(s, StringComparison.OrdinalIgnoreCase) ? s.Length : 0;
        return Math.Max(Score(c.Tip), Math.Max(Score(c.Folder), Score(c.File)));
    }

    private static List<Candidate> ReadIcons()
    {
        List<Candidate> entries = [];
        using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", writable: false);
        if (root == null) return entries;
        foreach (string key in root.GetSubKeyNames())
        {
            try
            {
                using var item = root.OpenSubKey(key, writable: false);
                if (item?.GetValue("ExecutablePath") is not string path) continue;
                string exe = Path.GetFileNameWithoutExtension(path);
                Guid.TryParse(item.GetValue("IconGuid")?.ToString(), out var guid);
                uint? uid = item.GetValue("UID") is int id ? unchecked((uint)id) : null;
                if (item.GetValue("IconSnapshot") is not byte[] bytes || bytes.Length is < 16 or > 1048576) continue;
                entries.Add(new(exe, (item.GetValue("InitialTooltip") as string ?? "").Trim(),
                    Path.GetFileName(Path.GetDirectoryName(path)) ?? "", bytes, guid, uid, item.GetValue("IsPromoted") is 1));
            }
            catch (Exception) { /* Explorer 刷新图标时可能同时移除键。 */ }
        }
        return entries.OrderByDescending(x => x.Pinned).ToList();
    }

    private static Dictionary<string, List<IntPtr>> GetCandidateWindows(List<Candidate> entries)
    {
        var names = entries.Where(c => c.Uid.HasValue).Select(c => c.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var windows = new Dictionary<string, List<IntPtr>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<uint,string> processes = [];
        void Collect(IntPtr hwnd)
        {
            Win32.GetWindowThreadProcessId(hwnd, out var pid);
            if (!processes.TryGetValue(pid, out string? name))
            {
                // 免提权极速读取进程路径，告别 Process.GetProcessById 高开销全进程表枚举
                string exePath = Win32.TryGetProcessPath(pid);
                name = string.IsNullOrEmpty(exePath) ? string.Empty : Path.GetFileNameWithoutExtension(exePath);
                processes[pid] = name;
            }
            if (!names.Contains(name)) return;
            if (!windows.TryGetValue(name, out var list)) windows[name] = list = [];
            list.Add(hwnd);
        }

        Win32.EnumWindows((hwnd, _) => { Collect(hwnd); return true; }, IntPtr.Zero);
        // 部分程序使用仅消息窗口注册通知图标。
        IntPtr next = IntPtr.Zero;
        for (int i = 0; i < 2048; i++)
        {
            next = Win32.FindWindowEx(new IntPtr(-3), next, null, null);
            if (next == IntPtr.Zero) break;
            Collect(next);
        }
        return windows;
    }

    private static IEnumerable<Win32.RECT> Locate(Candidate entry, Dictionary<string,List<IntPtr>> windows)
    {
        var id = new Identifier { Size = (uint)Marshal.SizeOf<Identifier>(), Guid = entry.Guid };
        if (entry.Guid != Guid.Empty)
        {
            if (Shell_NotifyIconGetRect(ref id, out var rect) == 0) yield return rect;
        }
        else if (entry.Uid is uint uid && windows.TryGetValue(entry.File, out var handles))
        {
            id.Uid = uid;
            foreach (var hwnd in handles)
            {
                id.Window = hwnd;
                if (Shell_NotifyIconGetRect(ref id, out var rect) == 0) yield return rect;
            }
        }
    }

    private static BitmapSource? Decode(byte[]? bytes)
    {
        if (bytes == null) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Uid;
        public Guid Guid;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(ref Identifier identifier, out Win32.RECT rect);
}

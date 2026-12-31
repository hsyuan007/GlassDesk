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
    private sealed record ExeMeta(string FileStem, string Desc, string Product);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ImageSource> Images = new(StringComparer.OrdinalIgnoreCase);
    // 永久缓存已读取过的 EXE 版本描述（上限 256），杜绝 Win10 下反复对 200+ 进程执行 FileVersionInfo 磁盘读与句柄开销
    private static readonly Dictionary<string, ExeMeta> ExeMetaCache = new(StringComparer.OrdinalIgnoreCase);
    // 对无法匹配到进程的托盘项做失败冷却（5 分钟内不再重复全进程枚举），根治长时运行内存/句柄上涨
    private static readonly Dictionary<string, DateTime> FailedResolveCooldown = new(StringComparer.OrdinalIgnoreCase);
    private static string _lastIds = "";
    private static DateTime _nextRead;

    internal static void Resolve(IEnumerable<TrayAutomation.Item> visible)
    {
        var apps = visible.Where(x => x.Kind == "app").ToList();
        lock (Gate)
        {
            if (apps.Count == 0)
            {
                Images.Clear();
                FailedResolveCooldown.Clear();
                _lastIds = "";
                return;
            }

            var currentIds = new HashSet<string>(apps.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
            // 仅清理已退出消失的托盘图标，绝不清空已命中的冻结位图反复重解码！
            foreach (var stale in Images.Keys.Where(k => !currentIds.Contains(k)).ToList())
                Images.Remove(stale);
            foreach (var stale in FailedResolveCooldown.Keys.Where(k => !currentIds.Contains(k)).ToList())
                FailedResolveCooldown.Remove(stale);

            string ids = string.Join("|", apps.Select(a => a.Id));
            var now = DateTime.UtcNow;
            var missing = apps.Where(a => !Images.ContainsKey(a.Id)
                && (!FailedResolveCooldown.TryGetValue(a.Id, out var until) || now >= until)).ToList();

            bool idsChanged = _lastIds != ids;
            if (!idsChanged && missing.Count == 0 && now < _nextRead)
                return;

            _lastIds = ids;

            if (missing.Count > 0)
            {
                var candidates = ReadIcons();
                if (candidates.Count > 0)
                {
                    var handles = GetCandidateWindows(candidates);
                    foreach (var icon in candidates)
                    {
                        if (missing.All(a => Images.ContainsKey(a.Id))) break;
                        foreach (var rect in Locate(icon, handles))
                        {
                            var app = missing.FirstOrDefault(a => !Images.ContainsKey(a.Id)
                                && a.Bounds.Contains(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
                            if (app != null && Decode(icon.Png) is { } png)
                                Images[app.Id] = png;
                        }
                    }

                    foreach (var app in missing.Where(x => !Images.ContainsKey(x.Id)))
                    {
                        var record = candidates.Where(x => Match(x, app.Name) > 0)
                            .OrderByDescending(x => Match(x, app.Name)).ThenByDescending(x => x.Pinned).FirstOrDefault();
                        if (record != null && Decode(record.Png) is { } png) Images[app.Id] = png;
                    }
                }

                // Windows 10 无 NotifyIconSettings PNG 缓存：仅针对本次缺失且未在冷却期的图标按运行进程提取一次
                var unresolved = missing.Where(x => !Images.ContainsKey(x.Id)).ToList();
                if (unresolved.Count > 0)
                {
                    ResolveFromRunningProcesses(unresolved);
                    foreach (var stillMissing in unresolved.Where(x => !Images.ContainsKey(x.Id)))
                    {
                        FailedResolveCooldown[stillMissing.Id] = now.AddMinutes(5);
                    }
                }
            }
            _nextRead = now.AddMinutes(2);
        }
    }

    private static void ResolveFromRunningProcesses(List<TrayAutomation.Item> unresolved)
    {
        var procInfos = new List<(string ExePath, string FileStem, string Desc, string Product)>();
        var seenExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                string exe = Win32.TryGetProcessPath((uint)p.Id);
                if (string.IsNullOrEmpty(exe) || !seenExes.Add(exe)) continue;
                if (!ExeMetaCache.TryGetValue(exe, out var meta))
                {
                    string stem = Path.GetFileNameWithoutExtension(exe);
                    string desc = string.Empty, prod = string.Empty;
                    try
                    {
                        var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
                        desc = (fvi.FileDescription ?? string.Empty).Trim();
                        prod = (fvi.ProductName ?? string.Empty).Trim();
                    }
                    catch { }
                    meta = new ExeMeta(stem, desc, prod);
                    if (ExeMetaCache.Count >= 256) ExeMetaCache.Clear();
                    ExeMetaCache[exe] = meta;
                }
                procInfos.Add((exe, meta.FileStem, meta.Desc, meta.Product));
            }
            catch { }
            finally { p.Dispose(); }
        }

        foreach (var app in unresolved)
        {
            string? bestExe = MatchProcessExeForTrayTooltip(app.Name, procInfos);
            if (!string.IsNullOrEmpty(bestExe))
            {
                var icon = IconHelper.GetIcon(bestExe, hideShortcutArrows: true, displayPixels: 32);
                if (icon != null) Images[app.Id] = icon;
            }
        }
    }

    internal static string? MatchProcessExeForTrayTooltip(
        string tooltip,
        IEnumerable<(string ExePath, string FileStem, string Desc, string Product)> processes)
    {
        if (string.IsNullOrWhiteSpace(tooltip)) return null;
        string tip = tooltip.Trim();
        int bestScore = 0;
        string? bestExe = null;

        static int ScoreTerm(string tipText, string term)
        {
            if (string.IsNullOrWhiteSpace(term) || term.Length < 2) return 0;
            if (tipText.Equals(term, StringComparison.OrdinalIgnoreCase)) return term.Length + 40;
            if (tipText.StartsWith(term, StringComparison.OrdinalIgnoreCase)) return term.Length + 20;
            if (tipText.Contains(term, StringComparison.OrdinalIgnoreCase)) return term.Length + 8;
            return 0;
        }

        foreach (var p in processes)
        {
            int s = Math.Max(ScoreTerm(tip, p.Desc), Math.Max(ScoreTerm(tip, p.Product), ScoreTerm(tip, p.FileStem)));
            if (s > bestScore)
            {
                bestScore = s;
                bestExe = p.ExePath;
            }
        }
        return bestScore >= 10 ? bestExe : null;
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
            // 托盘图标仅以 16~24px 渲染，直接按 32px 解码可避免将 256/512px PNG 解码成大图浪费 98% 内存
            image.DecodePixelWidth = 32;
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

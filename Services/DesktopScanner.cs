using System.IO;
using GlassDesk.Models;

namespace GlassDesk.Services;

/// <summary>
/// 扫描用户桌面与公共桌面，按分类自动归类并监听实时变更（零物理挪动，绝不破坏任何工程/脚本路径）。
/// </summary>
public sealed class DesktopScanner : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private Timer? _debounceTimer;
    public event Action? DesktopChanged;

    private static readonly string[] GameKeywords =
    [
        "英雄联盟", "wegame", "steam", "epic", "rockstar", "终末地", "鹰角",
        "apex", "grand theft auto", "gta", "slay the spire", "stardew",
        "berserker", "khazan", "dispatch", "超英派遣", "消逝的光芒",
        "三国无双", "艾尔登法环", "黑夜君临", "魔女审判", "uu加速器",
    ];

    private static readonly string[] DevKeywords =
    [
        "antigravity", "chatgpt", "claude", "gemini", "cursor", "trae", "visual studio",
        "code", "rider", "pycharm", "idea", "git", "github", "docker", "postman",
        "tuanjie", "ue5", "unreal", "unity", "blender", "codex", "terminal",
    ];

    private static readonly string[] DocExtensions =
    [
        ".html", ".htm", ".txt", ".md", ".pdf", ".doc", ".docx", ".xlsx", ".xls",
        ".pptx", ".csv", ".zip", ".rar", ".7z", ".png", ".jpg", ".jpeg", ".webp",
    ];

    public void StartWatching()
    {
        StopWatching();
        string[] dirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        ];

        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                var w = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true,
                };
                w.Created += OnFsEvent;
                w.Deleted += OnFsEvent;
                w.Renamed += OnFsEvent;
                _watchers.Add(w);
            }
            catch
            {
                // 公共桌面权限不足时静默跳过监听
            }
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ => DesktopChanged?.Invoke(), null, 350, Timeout.Infinite);
    }

    public List<DesktopEntry> Scan(GlassConfig config)
    {
        var entries = new List<DesktopEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 收集当前全部有效分类 ID（既含 Categories，也含自定义独立盒 ID）
        var validIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in config.Categories) validIds.Add(c.Id);
        foreach (var f in config.Fences)
        {
            if (f.TabCategories.Count > 0)
            {
                foreach (var t in f.TabCategories) validIds.Add(t);
            }
            else
            {
                validIds.Add(f.Id);
            }
        }

        void Collect(string folder, bool isPublic)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                string fileName = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(fileName)) continue;
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase)) continue;
                if (fileName.StartsWith("~$")) continue;
                if (config.HiddenItems.Contains(fileName)) continue;
                if (!seenNames.Add(fileName)) continue;

                bool isDir = Directory.Exists(path);
                string ext = isDir ? string.Empty : Path.GetExtension(path);
                string display = (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                    ? Path.GetFileNameWithoutExtension(fileName)
                    : fileName;

                string categoryId = ResolveCategoryId(fileName, display, ext, isDir, config, validIds);
                entries.Add(new DesktopEntry
                {
                    FileName = fileName,
                    DisplayName = display,
                    FullPath = path,
                    Extension = ext,
                    IsDirectory = isDir,
                    IsPublicDesktop = isPublic,
                    FenceId = categoryId,
                });
            }
        }

        Collect(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false);
        Collect(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), true);

        return entries
            .OrderBy(e => e.IsDirectory ? 0 : 1)
            .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    internal static string ResolveCategoryId(
        string fileName,
        string display,
        string ext,
        bool isDir,
        GlassConfig config,
        HashSet<string> validIds)
    {
        if (config.ItemAssignments.TryGetValue(fileName, out var assigned) && validIds.Contains(assigned))
        {
            return assigned;
        }

        string lower = (fileName + " " + display).ToLowerInvariant();
        string Pick(string preferred) => validIds.Contains(preferred) ? preferred : (validIds.FirstOrDefault() ?? "dev");

        // 1. 游戏与游戏启动器
        if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase) && !lower.Contains("wallpaper"))
        {
            return Pick("games");
        }
        if (GameKeywords.Any(k => lower.Contains(k)))
        {
            return Pick("games");
        }

        // 2. 策划案、文档、压缩包、图片与临时文件夹
        if (lower.Contains("新建文件夹") || lower.Contains("文档") || lower.Contains("笔记") || lower.Contains("gdd") || lower.Contains("策划"))
        {
            return Pick("docs");
        }
        if (!isDir && DocExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            return Pick("docs");
        }

        // 3. 开发工具、AI 与工程文件夹
        if (DevKeywords.Any(k => lower.Contains(k)) || isDir)
        {
            return Pick("dev");
        }

        // 4. 其余归入社交、影音与系统工具
        return Pick("tools");
    }

    public void StopWatching()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        foreach (var w in _watchers)
        {
            try { w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    public void Dispose() => StopWatching();
}

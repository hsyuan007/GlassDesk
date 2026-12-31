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
        "英雄联盟", "lol", "wegame", "steam", "epic", "rockstar", "battle.net", "战网",
        "ubisoft", "ea app", "origin", "riot", "valorant", "无畏契约", "cs2", "dota",
        "原神", "崩坏", "星穹铁道", "绝区零", "鸣潮", "终末地", "鹰角", "黑神话",
        "apex", "grand theft auto", "gta", "slay the spire", "stardew", "minecraft", "roblox",
        "berserker", "khazan", "dispatch", "超英派遣", "消逝的光芒",
        "三国无双", "艾尔登法环", "黑夜君临", "魔女审判",
        "uu加速器", "雷神加速器", "奇游", "biubiu", "迅游", "加速器",
        "mumu", "雷电模拟器", "夜神模拟器", "蓝叠", "bluestacks", "gameviewer", "网易uu", "taptap",
    ];

    private static readonly string[] SocialMediaKeywords =
    [
        "微信", "wechat", "weixin", "qq", "tim", "企业微信", "wxwork", "钉钉", "dingtalk",
        "飞书", "feishu", "lark", "discord", "telegram", "slack", "zoom", "腾讯会议", "teams",
        "wemail", "foxmail", "outlook", "thunderbird", "邮箱",
        "网易云音乐", "cloudmusic", "qq音乐", "酷狗", "酷我", "spotify", "apple music",
        "哔哩哔哩", "bilibili", "爱奇艺", "腾讯视频", "优酷", "抖音", "小红书", "斗鱼", "虎牙",
        "potplayer", "vlc", "mpv", "obs", "剪映", "jianying", "capcut",
    ];

    private static readonly string[] DevKeywords =
    [
        "antigravity", "chatgpt", "claude", "gemini", "cursor", "trae", "豆包", "doubao", "deepseek", "kimi",
        "visual studio", "vs code", "vscode", "code", "rider", "pycharm", "intellij", "idea", "webstorm", "android studio",
        "git", "github", "docker", "postman", "apifox", "navicat", "dbeaver", "xshell", "mobaxterm", "termius",
        "tuanjie", "ue5", "unreal", "unity", "godot", "blender", "figma", "codex", "terminal", "python", "anaconda",
    ];

    private static readonly string[] OfficeKeywords =
    [
        "wps", "word", "excel", "powerpoint", "onenote", "office", "libreoffice",
        "notion", "obsidian", "typora", "xmind", "印象笔记", "有道云笔记", "腾讯文档", "金山文档",
        "百度网盘", "阿里云盘", "夸克网盘", "onedrive", "dropbox",
        "adobe", "photoshop", "premiere", "after effects", "illustrator", "acrobat", "cajviewer", "福昕", "pdf",
        "新建文件夹", "文档", "笔记", "表格", "报告", "合同", "方案", "gdd", "策划",
    ];

    private static readonly string[] DocExtensions =
    [
        ".html", ".htm", ".txt", ".md", ".pdf", ".doc", ".docx", ".xlsx", ".xls",
        ".pptx", ".ppt", ".csv", ".zip", ".rar", ".7z", ".png", ".jpg", ".jpeg", ".webp",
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

    /// <summary>
    /// 通用语义分类推断：返回标准通用分类键（games / social / office / dev / folders / apps）。
    /// </summary>
    internal static string InferSemanticCategory(string fileName, string display, string ext, bool isDir)
    {
        string lower = (fileName + " " + display).ToLowerInvariant();

        if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase) && !lower.Contains("wallpaper"))
            return "games";
        if (GameKeywords.Any(k => lower.Contains(k)))
            return "games";

        if (SocialMediaKeywords.Any(k => lower.Contains(k)))
            return "social";

        if (!isDir && DocExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return "office";
        if (OfficeKeywords.Any(k => lower.Contains(k)))
            return "office";

        if (DevKeywords.Any(k => lower.Contains(k)))
            return "dev";

        if (isDir)
            return "folders";

        return "apps";
    }

    /// <summary>
    /// 根据当前用户本机真实桌面项目自动生成最贴切的分类列表：
    /// 仅保留桌面上真实存在应用的类别，并按数量从多到少排序（保证默认主分类就是该用户最常用的类别，绝不强行写死「游戏库 / 策划文档」）。
    /// </summary>
    public static List<CategoryDef> BuildAdaptiveCategories(IReadOnlyList<DesktopEntry> entries)
    {
        var catalog = ConfigStore.AdaptiveCategoryCatalog();
        if (entries.Count == 0)
        {
            return
            [
                catalog.First(c => c.Id == "apps"),
                catalog.First(c => c.Id == "office"),
            ];
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            string sem = InferSemanticCategory(e.FileName, e.DisplayName, e.Extension, e.IsDirectory);
            counts[sem] = counts.TryGetValue(sem, out int c) ? c + 1 : 1;
        }

        var present = catalog
            .Select((def, idx) => (Def: def, Priority: idx, Count: counts.TryGetValue(def.Id, out int c) ? c : 0))
            .Where(x => x.Count > 0)
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Priority)
            .Select(x => new CategoryDef
            {
                Id = x.Def.Id,
                Title = x.Def.Title,
                Icon = x.Def.Icon,
                AccentHex = x.Def.AccentHex,
            })
            .ToList();

        return present.Count > 0 ? present : ConfigStore.DefaultCategories();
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

        string PickFirst(params string[] preferred)
        {
            foreach (var id in preferred)
            {
                if (validIds.Contains(id)) return id;
            }
            return validIds.FirstOrDefault() ?? "apps";
        }

        string sem = InferSemanticCategory(fileName, display, ext, isDir);
        return sem switch
        {
            "games" => PickFirst("games", "apps", "tools"),
            "social" => PickFirst("social", "tools", "apps"),
            "office" => PickFirst("office", "docs", "apps"),
            "dev" => PickFirst("dev", "apps", "tools"),
            "folders" => PickFirst("folders", "dev", "office", "docs", "apps"),
            _ => PickFirst("apps", "tools", "dev", "office"),
        };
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

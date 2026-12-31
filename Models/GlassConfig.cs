using System.IO;
using System.Text.Json;

namespace GlassDesk.Models;

/// <summary>
/// 单个桌面液态玻璃分区盒的配置（支持单分类独立盒，也支持多标签合一收纳盒）。
/// </summary>
public sealed class FenceConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = "新分区";
    public string Icon { get; set; } = "grid";
    public double Left { get; set; } = 40;
    public double Top { get; set; } = 56;
    public double Width { get; set; } = 446;
    public double Height { get; set; } = 520;
    public bool Collapsed { get; set; } = false;
    public string AccentHex { get; set; } = "#8BB8FF";
    /// <summary>
    /// 若包含多个分类 ID，则此盒渲染为多标签页合一收纳柜（如 ["dev","docs","games","tools"]）。
    /// </summary>
    public List<string> TabCategories { get; set; } = [];
    public string ActiveCategory { get; set; } = string.Empty;
}

/// <summary>
/// 桌面分类定义（用于标签页名称与自动归类）。
/// </summary>
public sealed class CategoryDef
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Icon { get; set; } = "grid";
    public string AccentHex { get; set; } = "#8BB8FF";
}

/// <summary>
/// 底部液态玻璃 Dock 固定的快捷应用项。
/// </summary>
public sealed class DockPinItem
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// GlassDesk 全局持久化配置（存放在 %LOCALAPPDATA%\GlassDesk\config.json）。
/// </summary>
public sealed class GlassConfig
{
    public int Version { get; set; } = 3;

    /// <summary>
    /// 主题风格：crystal（纯白冰晶浅玻璃）| sakura（樱雾粉紫浅玻璃）| obsidian（暗夜黑曜深玻璃）
    /// </summary>
    public string ThemePreset { get; set; } = "crystal";

    /// <summary>
    /// 布局预设：tabbed（右侧单盒多标签·85%壁纸留白）| dual（左右双盒多标签）| quad（四盒展开）
    /// </summary>
    public string LayoutMode { get; set; } = "tabbed";

    public double GlassOpacity { get; set; } = 0.22;
    public double BorderGlow { get; set; } = 0.65;
    public double IconSize { get; set; } = 38;

    // 与早期版本共享配置文件时明确禁用旧磨砂效果。
    public bool EnableAcrylic => false;

    public bool HideShortcutArrows { get; set; } = true;
    public bool AutoRollUpFences { get; set; } = false;
    public bool ShowDesktopClock { get; set; } = true;
    public double ClockLeft { get; set; } = 42;
    public double ClockTop { get; set; } = 42;

    public bool HideNativeDesktopIcons { get; set; } = true;
    public bool EnableDock { get; set; } = true;
    // 沿用 v3 的配置键。启用时将托盘按钮合并进 Dock。
    public bool HideNativeTaskbar { get; set; } = true;
    /// <summary>
    /// 隐藏原生任务栏时同步释放屏幕底部 48px 工作区预留带，使最大化窗口无缝铺满至屏底（退出/强杀 100% 恢复）。
    /// </summary>
    public bool ReleaseTaskbarWorkArea { get; set; } = true;
    public bool DockAutoHideInFullscreen { get; set; } = true;
    public bool DockAutoHideEdge { get; set; } = false;
    public bool AutoSwitchInputMethod { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public double DockBottomMargin { get; set; } = 6;
    public double DockScale { get; set; } = 1.0;
    /// <summary>
    /// 用户拖拽 Dock 左右边缘设定的自定义宽度（逻辑像素）；0 表示按图标数量自动贴合宽度。
    /// </summary>
    public double DockCustomWidth { get; set; } = 0;

    public List<CategoryDef> Categories { get; set; } = [];
    public List<FenceConfig> Fences { get; set; } = [];

    /// <summary>
    /// 桌面项（小写文件名）到所属分类 Id 的自定义映射。
    /// </summary>
    public Dictionary<string, string> ItemAssignments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 从玻璃盒视图中手动隐藏的桌面文件名（不删除磁盘原文件）。
    /// </summary>
    public HashSet<string> HiddenItems { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 单应用输入法偏好覆盖（小写进程名 -> "en" | "zh" | "preserve"，最高优先级）。
    /// </summary>
    public Dictionary<string, string> AppInputRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 自学习记忆库：自动记录每个软件用户最后一次使用的输入法（小写进程名 -> "en" | "zh"），
    /// 持久化到磁盘，重启后仍按用户习惯自动还原，冷门新软件切一次就永远记住。
    /// </summary>
    public Dictionary<string, string> AppLastInputMemory { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<DockPinItem> PinnedApps { get; set; } = [];
}

/// <summary>
/// 桌面扫描得到的单个文件/快捷方式条目。
/// </summary>
public sealed class DesktopEntry
{
    public string FileName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public bool IsPublicDesktop { get; set; }
    public string FenceId { get; set; } = string.Empty;
}

/// <summary>
/// 配置文件的原子读写与版本平滑迁移。
/// </summary>
public static class ConfigStore
{
    /// <summary>
    /// 配置字典跨线程读写与序列化原子同步锁（彻底消除后台自学习输入法记忆写入与主线程落盘的竞态异常）。
    /// </summary>
    public static readonly object SyncRoot = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassDesk");

    public static string ConfigFilePath => Path.Combine(ConfigDirectory, "config.json");

    public static List<CategoryDef> DefaultCategories() =>
    [
        new CategoryDef { Id = "dev", Title = "AI与开发", Icon = "code", AccentHex = "#6CA8FF" },
        new CategoryDef { Id = "docs", Title = "策划文档", Icon = "doc", AccentHex = "#F5A76E" },
        new CategoryDef { Id = "games", Title = "游戏库", Icon = "game", AccentHex = "#B985FF" },
        new CategoryDef { Id = "tools", Title = "社交工具", Icon = "grid", AccentHex = "#4CC9B0" },
    ];

    public static GlassConfig LoadOrCreate(double workWidth, double workHeight)
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var json = File.ReadAllText(ConfigFilePath);
                var cfg = JsonSerializer.Deserialize<GlassConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    cfg.ItemAssignments ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    cfg.AppInputRules ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    cfg.AppLastInputMemory ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    cfg.HiddenItems ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    cfg.PinnedApps ??= [];

                    // 从 v1/v2 平滑升级到 v3（冰晶无黑框多标签版），保留用户归类与 Dock 固定应用
                    if (cfg.Version < 3 || cfg.Fences.Count == 0)
                    {
                        var upgraded = CreateDefault(workWidth, workHeight, "tabbed");
                        upgraded.ItemAssignments = cfg.ItemAssignments;
                        upgraded.HiddenItems = cfg.HiddenItems;
                        if (cfg.PinnedApps.Count > 0) upgraded.PinnedApps = cfg.PinnedApps;
                        upgraded.StartWithWindows = cfg.StartWithWindows;
                        Save(upgraded);
                        return upgraded;
                    }

                    if (cfg.Categories == null || cfg.Categories.Count == 0)
                        cfg.Categories = DefaultCategories();
                    Sanitize(cfg);
                    return cfg;
                }
            }
        }
        catch
        {
            // 损坏时重建默认配置
        }

        var created = CreateDefault(workWidth, workHeight, "tabbed");
        Save(created);
        return created;
    }

    /// <summary>
    /// 防御性数值归一化：即使配置文件被外部手动改坏或出现 NaN/Infinity/越界值，也能 100% 自愈不崩溃。
    /// </summary>
    public static void Sanitize(GlassConfig cfg)
    {
        static double SafeClamp(double v, double min, double max, double fallback)
            => double.IsNaN(v) || double.IsInfinity(v) ? fallback : Math.Clamp(v, min, max);

        cfg.ThemePreset = string.IsNullOrWhiteSpace(cfg.ThemePreset) ? "crystal" : cfg.ThemePreset.Trim();
        cfg.LayoutMode = string.IsNullOrWhiteSpace(cfg.LayoutMode) ? "tabbed" : cfg.LayoutMode.Trim();
        cfg.GlassOpacity = SafeClamp(cfg.GlassOpacity, 0.0, 0.72, 0.22);
        cfg.BorderGlow = SafeClamp(cfg.BorderGlow, 0.0, 0.95, 0.65);
        cfg.IconSize = SafeClamp(cfg.IconSize, 30.0, 52.0, 38.0);
        cfg.DockBottomMargin = SafeClamp(cfg.DockBottomMargin, 0.0, 48.0, 6.0);
        cfg.DockScale = SafeClamp(cfg.DockScale, 0.70, 1.65, 1.0);
        if (double.IsNaN(cfg.DockCustomWidth) || double.IsInfinity(cfg.DockCustomWidth) || cfg.DockCustomWidth < 0)
            cfg.DockCustomWidth = 0;
        else if (cfg.DockCustomWidth > 0 && cfg.DockCustomWidth < 240)
            cfg.DockCustomWidth = 240;
        else if (cfg.DockCustomWidth > 10000)
            cfg.DockCustomWidth = 10000;

        cfg.ClockLeft = SafeClamp(cfg.ClockLeft, -4000, 12000, 42);
        cfg.ClockTop = SafeClamp(cfg.ClockTop, -4000, 8000, 42);

        cfg.Categories ??= DefaultCategories();
        if (cfg.Categories.Count == 0) cfg.Categories = DefaultCategories();
        cfg.Fences ??= [];
        foreach (var f in cfg.Fences)
        {
            f.Width = SafeClamp(f.Width, 240, 2400, 458);
            f.Height = SafeClamp(f.Height, 120, 2400, 520);
            if (double.IsNaN(f.Left) || double.IsInfinity(f.Left)) f.Left = 40;
            if (double.IsNaN(f.Top) || double.IsInfinity(f.Top)) f.Top = 56;
            f.TabCategories ??= [];
        }
        cfg.ItemAssignments ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.HiddenItems ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cfg.AppInputRules ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.AppLastInputMemory ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.PinnedApps ??= [];
    }

    public static void Save(GlassConfig config)
    {
        string json;
        lock (SyncRoot)
        {
            Sanitize(config);
            json = JsonSerializer.Serialize(config, JsonOpts);
        }
        Directory.CreateDirectory(ConfigDirectory);
        var tmp = ConfigFilePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigFilePath, overwrite: true);
    }

    /// <summary>
    /// 按所选布局预设生成分区盒列表（tabbed 单盒多标签 / dual 双盒对称 / quad 四盒展开）。
    /// </summary>
    public static List<FenceConfig> BuildFencesForLayout(string layoutMode, double workWidth, double workHeight)
    {
        double sideMargin = 28;
        double topMargin = 54; // 避开右上角 FPS / 温度监控条
        double boxW = 458;     // 内部净宽充足，5 列 82px 图标卡严丝合缝绝不掉列

        return (layoutMode ?? "tabbed").ToLowerInvariant() switch
        {
            "dual" =>
            [
                new FenceConfig
                {
                    Id = "left_hub",
                    Title = "工作区",
                    Icon = "code",
                    Left = sideMargin,
                    Top = topMargin + 150, // 避开左上角极简大时钟
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.42), 420, 560),
                    AccentHex = "#6CA8FF",
                    TabCategories = ["dev", "docs"],
                    ActiveCategory = "dev",
                },
                new FenceConfig
                {
                    Id = "right_hub",
                    Title = "娱乐与工具",
                    Icon = "game",
                    Left = Math.Max(sideMargin + boxW + 80, workWidth - sideMargin - boxW),
                    Top = topMargin,
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.45), 440, 580),
                    AccentHex = "#B985FF",
                    TabCategories = ["games", "tools"],
                    ActiveCategory = "games",
                },
            ],
            "quad" =>
            [
                new FenceConfig
                {
                    Id = "dev",
                    Title = "AI与开发",
                    Icon = "code",
                    Left = sideMargin,
                    Top = topMargin,
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.34), 340, 466),
                    AccentHex = "#6CA8FF",
                    TabCategories = ["dev"],
                    ActiveCategory = "dev",
                },
                new FenceConfig
                {
                    Id = "docs",
                    Title = "策划文档",
                    Icon = "doc",
                    Left = sideMargin,
                    Top = topMargin + Math.Clamp(Math.Round(workHeight * 0.34), 340, 466) + 16,
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.34), 340, 466),
                    AccentHex = "#F5A76E",
                    TabCategories = ["docs"],
                    ActiveCategory = "docs",
                },
                new FenceConfig
                {
                    Id = "games",
                    Title = "游戏库",
                    Icon = "game",
                    Left = Math.Max(sideMargin + boxW + 80, workWidth - sideMargin - boxW),
                    Top = topMargin,
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.34), 340, 466),
                    AccentHex = "#B985FF",
                    TabCategories = ["games"],
                    ActiveCategory = "games",
                },
                new FenceConfig
                {
                    Id = "tools",
                    Title = "社交工具",
                    Icon = "grid",
                    Left = Math.Max(sideMargin + boxW + 80, workWidth - sideMargin - boxW),
                    Top = topMargin + Math.Clamp(Math.Round(workHeight * 0.34), 340, 466) + 16,
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.34), 340, 466),
                    AccentHex = "#4CC9B0",
                    TabCategories = ["tools"],
                    ActiveCategory = "tools",
                },
            ],
            _ => // 默认：tabbed 右侧单盒多标签收纳柜（左半与中央壁纸 100% 留白赏图！）
            [
                new FenceConfig
                {
                    Id = "main_hub",
                    Title = "桌面收纳",
                    Icon = "grid",
                    Left = Math.Max(sideMargin, workWidth - sideMargin - boxW),
                    Top = topMargin,
                    Width = boxW,
                    Height = Math.Clamp(Math.Round(workHeight * 0.42), 456, 548),
                    AccentHex = "#9F8BFF",
                    TabCategories = ["dev", "docs", "games", "tools"],
                    ActiveCategory = "dev",
                },
            ],
        };
    }

    public static GlassConfig CreateDefault(double workWidth, double workHeight, string layoutMode = "tabbed")
    {
        return new GlassConfig
        {
            Version = 3,
            ThemePreset = "crystal",
            LayoutMode = layoutMode,
            GlassOpacity = 0.22,
            BorderGlow = 0.65,
            IconSize = 38,
            HideShortcutArrows = true,
            AutoRollUpFences = false,
            ShowDesktopClock = true,
            ClockLeft = 42,
            ClockTop = 44,
            Categories = DefaultCategories(),
            Fences = BuildFencesForLayout(layoutMode, workWidth, workHeight),
            PinnedApps = DiscoverDefaultPins(),
        };
    }

    private static List<DockPinItem> DiscoverDefaultPins()
    {
        var pins = new List<DockPinItem>();
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string pubDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        (string Name, string[] Candidates)[] presets =
        [
            ("Antigravity", [Path.Combine(desktop, "Antigravity.lnk")]),
            ("Edge", [Path.Combine(pubDesktop, "Microsoft Edge.lnk"), @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"]),
            ("微信", [Path.Combine(pubDesktop, "微信.lnk"), Path.Combine(desktop, "微信.lnk")]),
            ("QQ", [Path.Combine(pubDesktop, "QQ.lnk"), Path.Combine(desktop, "QQ.lnk")]),
            ("VS Code", [Path.Combine(desktop, "Visual Studio Code.lnk")]),
            ("Steam", [Path.Combine(pubDesktop, "Steam.lnk"), Path.Combine(desktop, "Steam.lnk")]),
            ("WeGame", [Path.Combine(pubDesktop, "WeGame.lnk"), Path.Combine(desktop, "WeGame.lnk")]),
            ("文件资源管理器", [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")]),
        ];

        foreach (var (name, candidates) in presets)
        {
            var found = candidates.FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(found))
            {
                pins.Add(new DockPinItem { Name = name, Path = found });
            }
        }
        return pins;
    }
}

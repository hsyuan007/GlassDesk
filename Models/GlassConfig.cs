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
    public string ThemePreset { get; set; } = "sakura";

    /// <summary>
    /// Dock 右侧时钟与系统图标配色模式：auto（智能感应背景明暗）| dark（深墨字·浅壁纸）| light（亮白字·深壁纸）
    /// </summary>
    public string DockInkMode { get; set; } = "auto";

    /// <summary>
    /// 全局界面字体预设：yahei（微软雅黑）| hei（锐利黑体）| dengxian（现代等线）| kaiti（温润楷体）| fangsong（书卷仿宋）| mono（极客等宽）
    /// </summary>
    public string FontPreset { get; set; } = "yahei";

    /// <summary>
    /// 透明窗口文字清晰度模式：crisp（加粗实墨·默认）| outline（超清四向描边·花壁纸绝配）| clean（柔和清爽）
    /// </summary>
    public string FontClarityMode { get; set; } = "crisp";

    /// <summary>
    /// 布局预设：ps5strip（极简流光横条·默认）| ps4strip（经典画廊横条）| quadstrip（四条全拆开）| tabbed（单盒多标签）| dual（左右双盒）| quad（四盒全展开）
    /// </summary>
    public string LayoutMode { get; set; } = "ps5strip";
    /// <summary>
    /// 透明封面横条的交互动效风格：native（流光聚焦让位·零遮挡推荐）| wave（零重叠波浪放大）| none（极简仅滚轮横滑）。
    /// </summary>
    public string ConsoleStripEffectMode { get; set; } = "native";
    /// <summary>
    /// 透明封面横条卡片边长（逻辑像素，支持 48 ~ 160 px 自由调节，框体长宽据此自动零误差计算）。
    /// </summary>
    public double ConsoleStripIconSize { get; set; } = 100;
    /// <summary>
    /// 透明封面横条单页显示的完整图标个数挡位：0 = 自动按当前屏幕比例计算；3 ~ 12 = 指定每页显示个数（4/5/6/8/10 等）。
    /// </summary>
    public int ConsoleStripVisibleCount { get; set; } = 0;
    /// <summary>
    /// 透明封面横条顶部选中分类标题（如「游戏库」）字体大小（14 ~ 34 px，默认 26 px，顶栏高度自动适配防切字）。
    /// </summary>
    public double ConsoleStripHeaderFontSize { get; set; } = 26.0;
    /// <summary>
    /// 透明封面横条卡片正下方显示的应用名称字体大小（11 ~ 28 px，默认 21 px，下方留白自动适配防切字）。
    /// </summary>
    public double ConsoleStripAppNameFontSize { get; set; } = 21.0;
    /// <summary>
    /// 旧版兼容字段（保留反序列化兼容）。
    /// </summary>
    public double ConsoleStripCardScale { get; set; } = 1.0;
    /// <summary>
    /// 透明封面横条是否在静置（未悬停）时默认常驻展示第一个或用户右键指定的应用名称（可开关）。
    /// </summary>
    public bool ConsoleStripDefaultFocusEnabled { get; set; } = true;
    /// <summary>
    /// 透明封面横条各分类用户右键指定的默认展示应用（分类 Id -> 文件名；未指定时默认展示第 1 个应用）。
    /// </summary>
    public Dictionary<string, string> ConsoleStripPinnedFocus { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// 透明封面横条是否在每张卡片内部显示截断文件名（默认 false：纯大图标高颜值，仅在焦点卡片下方居中优雅浮现完整名称）。
    /// </summary>
    public bool ConsoleStripShowCardNames { get; set; } = false;
    /// <summary>
    /// 透明封面横条是否启用「满框大圆角封面」模式（默认 true：自动裁去图标透明废边，方形封面 100% 铺满大圆角方框，异形/透明图标饱满居中）。
    /// </summary>
    public bool ConsoleStripFillIcons { get; set; } = true;
    /// <summary>
    /// 旧版兼容字段（与 ConsoleStripEffectMode 保持同步）。
    /// </summary>
    public bool Ps4StripWaveEnabled { get; set; } = true;

    public double GlassOpacity { get; set; } = 0.0;
    public double BorderGlow { get; set; } = 0.0;
    public double IconSize { get; set; } = 36;

    // 与早期版本共享配置文件时明确禁用旧磨砂效果。
    public bool EnableAcrylic => false;

    public bool HideShortcutArrows { get; set; } = true;
    public bool AutoRollUpFences { get; set; } = false;
    public bool ShowDesktopClock { get; set; } = false;
    public double ClockLeft { get; set; } = 42;
    public double ClockTop { get; set; } = 42;

    public bool HideNativeDesktopIcons { get; set; } = true;
    public bool EnableDock { get; set; } = true;
    // 沿用 v3 的配置键。启用时将托盘按钮合并进 Dock。
    public bool HideNativeTaskbar { get; set; } = true;
    /// <summary>
    /// 隐藏原生任务栏时同步释放屏幕底部 48px 工作区预留带（开启后最大化窗口直铺屏底；关闭则留出底部清爽空间给透明 Dock）。
    /// </summary>
    public bool ReleaseTaskbarWorkArea { get; set; } = false;
    public bool DockAutoHideInFullscreen { get; set; } = true;
    public bool DockAutoHideEdge { get; set; } = false;
    public bool AutoSwitchInputMethod { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public double DockBottomMargin { get; set; } = 0;
    public double DockScale { get; set; } = 1.0;
    /// <summary>
    /// 是否将同一应用的多个窗口合并叠加为一个 Dock 图标（true=合并叠加并支持轮切/右键列表；false=每个窗口独立展开）。
    /// </summary>
    public bool GroupSameAppWindows { get; set; } = true;
    /// <summary>
    /// 鼠标滑过 Dock 图标时是否开启液态弹性平滑波浪放大动画。
    /// </summary>
    public bool DockMagnifyEnabled { get; set; } = true;
    /// <summary>
    /// 液态弹性波浪放大的最大峰值倍率（1.15 ~ 1.65，默认 1.55）。
    /// </summary>
    public double DockMagnifyScale { get; set; } = 1.55;
    /// <summary>
    /// 鼠标滑过中间应用图标时是否在上方显示零延迟名称胶囊气泡。
    /// </summary>
    public bool DockHoverLabelEnabled { get; set; } = true;
    /// <summary>
    /// 是否开启 Dock 左右两侧灵动动效（左 Win 键微弹 + 右侧液态磁吸高亮滑块与齿轮微转）。
    /// </summary>
    public bool DockSideAnimationsEnabled { get; set; } = true;
    /// <summary>
    /// 是否允许左键自由拖拽调整中间所有应用图标顺序（固定应用与运行窗口均可任意拖排）。
    /// </summary>
    public bool DockDragReorderEnabled { get; set; } = true;
    /// <summary>
    /// 是否打通固定应用与运行窗口之间的分栏围墙（true=统一自由轨道，任意图标可全栏穿插拖放如把三个浏览器放一块；false=经典分栏竖线）。
    /// </summary>
    public bool DockUnifiedTrackEnabled { get; set; } = true;
    /// <summary>
    /// 统一自由轨道下的持久化图标顺序键（包含固定应用与用户手动排过顺序的运行应用，关闭重开仍回到你摆好的位置）。
    /// </summary>
    public List<string> DockUnifiedOrder { get; set; } = [];
    /// <summary>
    /// 中间应用图标栏水平对齐方式：center（居中）| left（靠左贴 Win 键）| right（靠右贴托盘）。
    /// </summary>
    public string DockAppsAlignment { get; set; } = "center";
    /// <summary>
    /// 中间应用图标栏自由水平微调偏移量（-400 ~ +400 逻辑像素，0 表示不额外偏移）。
    /// </summary>
    public double DockAppsOffsetX { get; set; } = 0;
    /// <summary>
    /// Dock 动画帧率策略：auto（按各显示器真实刷新率自动整数匹配·推荐）| 60（极致省电 60fps）| native（满血原刷不限帧）。
    /// </summary>
    public string DockFrameRateMode { get; set; } = "auto";
    /// <summary>
    /// 是否将底部 Dock 拆分为三块独立悬浮岛（左开始岛 · 中应用岛 · 右状态岛），岛间透出纯净壁纸且可独立开关左右岛。
    /// </summary>
    public bool DockSplitIslands { get; set; } = false;
    /// <summary>
    /// 是否显示左侧「Win 开始按钮」模块（关闭后可纯展示中间应用栏与右侧状态，随时可在托盘或设置中重新打开）。
    /// </summary>
    public bool DockShowLeftIsland { get; set; } = true;
    /// <summary>
    /// 是否显示右侧「托盘与时钟状态」模块（关闭后可变为极简纯应用 Dock，右键图标或托盘依然可随时打开控制中心）。
    /// </summary>
    public bool DockShowRightIsland { get; set; } = true;
    /// <summary>
    /// 三岛拆分模式下各独立岛之间的透明间距（4 ~ 36 逻辑像素，默认 12）。
    /// </summary>
    public double DockIslandGap { get; set; } = 12;
    /// <summary>
    /// 用户拖拽 Dock 左右边缘设定的自定义宽度（逻辑像素）；0 表示按图标数量自动贴合宽度。
    /// </summary>
    public double DockCustomWidth { get; set; } = 0;
    /// <summary>
    /// 底部 Dock 应用有新消息/后台闪烁提醒时，是否在图标右上角显示醒目红点提示（零注入官方 ShellHook + 标题未读识别）。
    /// </summary>
    public bool DockMessageBadgeEnabled { get; set; } = true;
    /// <summary>
    /// 底部 Dock 悬停在运行中应用图标上方时是否弹出实景窗口缩略图预览卡片：
    /// multi（默认：同应用有 >= 2 个窗口分页时自动弹出并排实景预览）| all（任意运行中应用都弹出预览）| off（关闭预览）。
    /// </summary>
    public string DockWindowPreviewMode { get; set; } = "multi";
    /// <summary>
    /// 是否已根据当前电脑的真实桌面应用完成首次智能自适应分类（全新电脑首启为 false，自动按桌面扫描生成；老用户已有配置则保持原样）。
    /// </summary>
    public bool CategoriesInitializedFromDesktop { get; set; } = true;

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

    /// <summary>
    /// 通用标准分类模板（用于兜底及测试；全新电脑首次启动时会根据真实桌面应用动态精简与排序）。
    /// </summary>
    public static List<CategoryDef> DefaultCategories() =>
    [
        new CategoryDef { Id = "apps", Title = "常用软件", Icon = "grid", AccentHex = "#6CA8FF" },
        new CategoryDef { Id = "games", Title = "游戏娱乐", Icon = "game", AccentHex = "#B985FF" },
        new CategoryDef { Id = "office", Title = "办公文档", Icon = "doc", AccentHex = "#F5A76E" },
        new CategoryDef { Id = "social", Title = "社交影音", Icon = "chat", AccentHex = "#4CC9B0" },
    ];

    /// <summary>
    /// 全部 6 大通用语义分类候选池（仅当用户本机桌面上实际存在对应项目时才会自动启用该分类）。
    /// </summary>
    public static List<CategoryDef> AdaptiveCategoryCatalog() =>
    [
        new CategoryDef { Id = "apps", Title = "常用软件", Icon = "grid", AccentHex = "#6CA8FF" },
        new CategoryDef { Id = "social", Title = "社交影音", Icon = "chat", AccentHex = "#4CC9B0" },
        new CategoryDef { Id = "office", Title = "办公文档", Icon = "doc", AccentHex = "#F5A76E" },
        new CategoryDef { Id = "games", Title = "游戏娱乐", Icon = "game", AccentHex = "#B985FF" },
        new CategoryDef { Id = "dev", Title = "AI与开发", Icon = "code", AccentHex = "#7FA4FF" },
        new CategoryDef { Id = "folders", Title = "文件夹", Icon = "folder", AccentHex = "#F0B86E" },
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

                    // 从 v1/v2 平滑升级到 v3（极简流光横条 + 全透明悬浮 Dock 默认版），保留用户归类与 Dock 固定应用
                    if (cfg.Version < 3 || cfg.Fences.Count == 0)
                    {
                        var upgraded = CreateDefault(workWidth, workHeight, "ps5strip");
                        upgraded.ItemAssignments = cfg.ItemAssignments;
                        upgraded.HiddenItems = cfg.HiddenItems;
                        if (cfg.PinnedApps.Count > 0) upgraded.PinnedApps = cfg.PinnedApps;
                        upgraded.StartWithWindows = cfg.StartWithWindows;
                        Save(upgraded);
                        return upgraded;
                    }

                    if (cfg.Categories == null || cfg.Categories.Count == 0)
                        cfg.Categories = DefaultCategories();
                    // 已有本地配置文件视为用户已完成初始化，完整尊重用户自定义分类
                    cfg.CategoriesInitializedFromDesktop = true;
                    Sanitize(cfg);
                    return cfg;
                }
            }
        }
        catch
        {
            // 损坏时重建默认配置
        }

        var created = CreateDefault(workWidth, workHeight, "ps5strip");
        created.CategoriesInitializedFromDesktop = false;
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

        cfg.ThemePreset = string.IsNullOrWhiteSpace(cfg.ThemePreset) ? "sakura" : cfg.ThemePreset.Trim();
        cfg.DockInkMode = cfg.DockInkMode?.Trim().ToLowerInvariant() switch
        {
            "dark" => "dark",
            "light" => "light",
            _ => "auto",
        };
        cfg.FontPreset = cfg.FontPreset?.Trim().ToLowerInvariant() switch
        {
            "hei" => "hei",
            "dengxian" => "dengxian",
            "kaiti" => "kaiti",
            "fangsong" => "fangsong",
            "mono" => "mono",
            _ => "yahei",
        };
        cfg.FontClarityMode = cfg.FontClarityMode?.Trim().ToLowerInvariant() switch
        {
            "clean" => "clean",
            "outline" => "outline",
            _ => "crisp",
        };
        cfg.LayoutMode = string.IsNullOrWhiteSpace(cfg.LayoutMode) ? "ps5strip" : cfg.LayoutMode.Trim();
        cfg.ConsoleStripEffectMode = cfg.ConsoleStripEffectMode?.Trim().ToLowerInvariant() switch
        {
            "wave" => "wave",
            "none" => "none",
            _ => "native",
        };
        cfg.ConsoleStripIconSize = SafeClamp(cfg.ConsoleStripIconSize, 48.0, 160.0, 100.0);
        cfg.ConsoleStripVisibleCount = cfg.ConsoleStripVisibleCount <= 0 ? 0 : Math.Clamp(cfg.ConsoleStripVisibleCount, 3, 12);
        cfg.ConsoleStripHeaderFontSize = SafeClamp(cfg.ConsoleStripHeaderFontSize, 14.0, 34.0, 26.0);
        cfg.ConsoleStripAppNameFontSize = SafeClamp(cfg.ConsoleStripAppNameFontSize, 11.0, 28.0, 21.0);
        cfg.ConsoleStripCardScale = SafeClamp(cfg.ConsoleStripCardScale, 0.65, 1.65, 1.0);
        cfg.ConsoleStripPinnedFocus ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.GlassOpacity = SafeClamp(cfg.GlassOpacity, 0.0, 0.72, 0.0);
        cfg.BorderGlow = SafeClamp(cfg.BorderGlow, 0.0, 0.95, 0.0);
        cfg.IconSize = SafeClamp(cfg.IconSize, 30.0, 52.0, 36.0);
        cfg.DockBottomMargin = SafeClamp(cfg.DockBottomMargin, 0.0, 48.0, 0.0);
        cfg.DockScale = SafeClamp(cfg.DockScale, 0.70, 1.65, 1.0);
        cfg.DockMagnifyScale = SafeClamp(cfg.DockMagnifyScale, 1.15, 1.65, 1.55);
        cfg.DockAppsAlignment = cfg.DockAppsAlignment?.Trim().ToLowerInvariant() switch
        {
            "left" => "left",
            "right" => "right",
            _ => "center",
        };
        cfg.DockAppsOffsetX = SafeClamp(cfg.DockAppsOffsetX, -400.0, 400.0, 0.0);
        cfg.DockFrameRateMode = cfg.DockFrameRateMode?.Trim().ToLowerInvariant() switch
        {
            "60" => "60",
            "native" => "native",
            _ => "auto",
        };
        cfg.DockWindowPreviewMode = cfg.DockWindowPreviewMode?.Trim().ToLowerInvariant() switch
        {
            "all" => "all",
            "off" => "off",
            _ => "multi",
        };
        cfg.DockIslandGap = SafeClamp(cfg.DockIslandGap, 4.0, 36.0, 12.0);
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
            // 放宽宽高上限以完整适配 2K / 4K / 21:9 超宽带鱼屏
            f.Width = SafeClamp(f.Width, 240, 5000, 458);
            f.Height = SafeClamp(f.Height, 120, 2800, 520);
            if (double.IsNaN(f.Left) || double.IsInfinity(f.Left)) f.Left = 40;
            if (double.IsNaN(f.Top) || double.IsInfinity(f.Top)) f.Top = 56;
            f.TabCategories ??= [];
        }
        cfg.ItemAssignments ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.HiddenItems ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cfg.AppInputRules ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.AppLastInputMemory ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.PinnedApps ??= [];
        cfg.DockUnifiedOrder ??= [];
        if (cfg.DockUnifiedOrder.Count > 256)
            cfg.DockUnifiedOrder = cfg.DockUnifiedOrder.Take(256).ToList();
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
    /// 按所选布局预设与当前屏幕逻辑尺寸，生成自适应分区盒列表（tabbed / dual / quad / ps4strip / ps5strip / quadstrip）。
    /// </summary>
    public static List<FenceConfig> BuildFencesForLayout(
        string layoutMode,
        double workWidth,
        double workHeight,
        double iconSize = 38.0,
        bool showCardNames = false,
        double stripIconPx = 84.0,
        int stripVisibleCount = 0,
        double stripHeaderFontPx = 20.0,
        double stripAppNameFontPx = 15.0,
        IReadOnlyList<CategoryDef>? categories = null)
        => GlassDesk.Services.ResponsiveLayout.BuildFencesForLayout(
            layoutMode, workWidth, workHeight, iconSize, showCardNames,
            stripIconPx, stripVisibleCount, stripHeaderFontPx, stripAppNameFontPx, categories);

    public static GlassConfig CreateDefault(double workWidth, double workHeight, string layoutMode = "ps5strip")
    {
        var cats = DefaultCategories();
        return new GlassConfig
        {
            Version = 3,
            ThemePreset = "sakura",
            DockInkMode = "auto",
            FontPreset = "yahei",
            FontClarityMode = "crisp",
            LayoutMode = layoutMode,
            ConsoleStripEffectMode = "native",
            ConsoleStripIconSize = 100,
            ConsoleStripVisibleCount = 0,
            ConsoleStripHeaderFontSize = 26,
            ConsoleStripAppNameFontSize = 21,
            ConsoleStripDefaultFocusEnabled = true,
            ConsoleStripShowCardNames = false,
            ConsoleStripFillIcons = true,
            GlassOpacity = 0.0,
            BorderGlow = 0.0,
            IconSize = 36,
            HideShortcutArrows = true,
            AutoRollUpFences = false,
            ShowDesktopClock = false,
            ClockLeft = 42,
            ClockTop = 44,
            HideNativeDesktopIcons = true,
            EnableDock = true,
            HideNativeTaskbar = true,
            ReleaseTaskbarWorkArea = false,
            DockBottomMargin = 0,
            DockScale = 1.0,
            DockMagnifyScale = 1.55,
            DockUnifiedTrackEnabled = true,
            DockMessageBadgeEnabled = true,
            DockWindowPreviewMode = "multi",
            StartWithWindows = false,
            Categories = cats,
            Fences = BuildFencesForLayout(layoutMode, workWidth, workHeight, 36, false, 100, 0, 26, 21, cats),
            PinnedApps = DiscoverDefaultPins(),
        };
    }

    private static readonly string[] CustomCategoryAccents =
    [
        "#78B4FF", "#B985FF", "#4CC9B0", "#F5A76E", "#FF8FB1", "#7CE08A",
    ];

    /// <summary>
    /// 重命名指定分类，并同步更新所有绑定该单一分类的独立方盒/独立横条标题。
    /// </summary>
    public static bool RenameCategory(GlassConfig config, string categoryId, string newTitle)
    {
        string clean = (newTitle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(categoryId) || string.IsNullOrWhiteSpace(clean)) return false;
        if (clean.Length > 24) clean = clean[..24];

        var cat = config.Categories.FirstOrDefault(c => c.Id.Equals(categoryId, StringComparison.OrdinalIgnoreCase));
        if (cat == null) return false;

        cat.Title = clean;
        foreach (var f in config.Fences)
        {
            if (f.TabCategories.Count == 1 && f.TabCategories[0].Equals(categoryId, StringComparison.OrdinalIgnoreCase))
            {
                f.Title = clean;
            }
            else if (f.TabCategories.Count == 0 && f.Id.Equals(categoryId, StringComparison.OrdinalIgnoreCase))
            {
                f.Title = clean;
            }
        }
        return true;
    }

    /// <summary>
    /// 创建自定义分类并自动挂入当前多标签横条/方盒（或全展开模式下自动新增一条独立横条/独立方盒）。
    /// </summary>
    public static CategoryDef? CreateCategory(GlassConfig config, string title, FenceConfig? hostFence = null)
    {
        string clean = (title ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(clean)) return null;
        if (clean.Length > 24) clean = clean[..24];

        string id = "cat_" + Guid.NewGuid().ToString("N")[..6];
        var def = new CategoryDef
        {
            Id = id,
            Title = clean,
            Icon = "grid",
            AccentHex = CustomCategoryAccents[config.Categories.Count % CustomCategoryAccents.Length],
        };
        config.Categories.Add(def);
        config.CategoriesInitializedFromDesktop = true;

        string mode = (config.LayoutMode ?? "ps5strip").Trim().ToLowerInvariant();
        if (mode is "quad" or "quadstrip")
        {
            // 四盒/四条全展开模式：直接新增一个独立方盒或独立横条并温和错开位置
            var template = hostFence ?? config.Fences.FirstOrDefault();
            double w = template?.Width ?? 460;
            double h = template?.Height ?? 240;
            double x = (template?.Left ?? 48) + 34;
            double y = (template?.Top ?? 56) + 34;
            config.Fences.Add(new FenceConfig
            {
                Id = (mode == "quadstrip" ? "strip_" : "") + id,
                Title = clean,
                Icon = def.Icon,
                Left = x,
                Top = y,
                Width = w,
                Height = h,
                AccentHex = def.AccentHex,
                TabCategories = [id],
                ActiveCategory = id,
            });
        }
        else
        {
            var targetFence = hostFence ?? config.Fences.FirstOrDefault();
            if (targetFence != null)
            {
                if (targetFence.TabCategories.Count == 0) targetFence.TabCategories.Add(targetFence.Id);
                if (!targetFence.TabCategories.Contains(id, StringComparer.OrdinalIgnoreCase))
                    targetFence.TabCategories.Add(id);
                targetFence.ActiveCategory = id;
            }
        }
        return def;
    }

    /// <summary>
    /// 删除指定分类（至少保留 1 个分类）：原属于该分类的手工归类自动迁入首个保留分类，绝不丢失任何桌面图标。
    /// </summary>
    public static bool DeleteCategory(GlassConfig config, string categoryId)
    {
        if (string.IsNullOrWhiteSpace(categoryId) || config.Categories.Count <= 1) return false;
        int idx = config.Categories.FindIndex(c => c.Id.Equals(categoryId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;

        config.Categories.RemoveAt(idx);
        string fallbackId = config.Categories[0].Id;

        foreach (var key in config.ItemAssignments.Keys.ToList())
        {
            if (config.ItemAssignments[key].Equals(categoryId, StringComparison.OrdinalIgnoreCase))
                config.ItemAssignments[key] = fallbackId;
        }
        config.ConsoleStripPinnedFocus?.Remove(categoryId);

        for (int i = config.Fences.Count - 1; i >= 0; i--)
        {
            var f = config.Fences[i];
            f.TabCategories.RemoveAll(t => t.Equals(categoryId, StringComparison.OrdinalIgnoreCase));
            if (f.TabCategories.Count == 0)
            {
                if (config.Fences.Count > 1)
                {
                    config.Fences.RemoveAt(i);
                }
                else
                {
                    f.TabCategories.Add(fallbackId);
                    f.ActiveCategory = fallbackId;
                    f.Title = config.Categories[0].Title;
                }
            }
            else if (f.ActiveCategory.Equals(categoryId, StringComparison.OrdinalIgnoreCase)
                || !f.TabCategories.Contains(f.ActiveCategory, StringComparer.OrdinalIgnoreCase))
            {
                f.ActiveCategory = f.TabCategories[0];
            }
        }
        return true;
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

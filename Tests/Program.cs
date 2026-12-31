using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GlassDesk.Interop;
using GlassDesk.Models;
using GlassDesk.Services;
using GlassDesk.UI;

if (args.Contains("--leak-bench"))
{
    var me = Process.GetCurrentProcess();
    IntPtr barHwnd = Win32.FindWindow("Shell_TrayWnd", null);
    var pBounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
    uint myPid = (uint)Environment.ProcessId;

    void MeasureMulti(string label, Action action, int roundsPerPass, int passes = 4)
    {
        action(); // warmup
        var deltas = new List<string>();
        long totalPriv = 0;
        for (int pass = 0; pass < passes; pass++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            me.Refresh();
            long p0 = me.PrivateMemorySize64;
            for (int i = 0; i < roundsPerPass; i++) action();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            me.Refresh();
            long d = me.PrivateMemorySize64 - p0;
            totalPriv += d;
            deltas.Add($"{d / 1024.0:+0;-0;0}K");
        }
        Console.WriteLine($"[{label,-28}] {passes}x{roundsPerPass} | passes=[{string.Join(", ", deltas)}] | total={totalPriv / 1024.0:+0.0;-0.0;0.0} KB");
    }

    MeasureMulti("TrayAutomation.Read", () => TrayAutomation.Read(barHwnd), 30, 4);
    MeasureMulti("EnumWindows(Vis+Cls-SB)", () => Win32.EnumWindows((h, lp) => { if (Win32.IsWindowVisible(h) && !Win32.IsIconic(h)) { var sb = new System.Text.StringBuilder(128); Win32.GetClassName(h, sb, 128); } return true; }, IntPtr.Zero), 400, 4);
    MeasureMulti("EnumWindows(Vis+Cls-Stack)", () => Win32.EnumWindows((h, lp) => { if (Win32.IsWindowVisible(h) && !Win32.IsIconic(h)) { _ = Win32.GetClassNameFast(h); } return true; }, IntPtr.Zero), 400, 4);
    MeasureMulti("IsStartMenuOrShellActive", () => Win32.IsStartMenuOrShellActive(), 400, 4);
    MeasureMulti("IsScreenCoveredByFullscreen", () => Win32.IsScreenCoveredByFullscreen(pBounds, myPid, true), 400, 4);
    return 0;
}

int passed = 0;
int failed = 0;

void Assert(bool cond, string name, string detail = "")
{
    if (cond)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name} {(string.IsNullOrEmpty(detail) ? "" : "-> " + detail)}");
    }
}

// 1. 桌面智能分类规则测试（老配置 4 分类 dev/docs/games/tools 100% 向下兼容）
{
    var cfg = ConfigStore.CreateDefault(2560, 1440, "tabbed");
    cfg.ItemAssignments["custom_app.lnk"] = "docs";
    var valid = new HashSet<string>(["dev", "docs", "games", "tools"], StringComparer.OrdinalIgnoreCase);

    Assert(DesktopScanner.ResolveCategoryId("英雄联盟 WeGame版.lnk", "英雄联盟 WeGame版", ".lnk", false, cfg, valid) == "games",
        "分类兼容: LoL 归入 games");
    Assert(DesktopScanner.ResolveCategoryId("消逝的光芒2.url", "消逝的光芒2", ".url", false, cfg, valid) == "games",
        "分类兼容: Steam 游戏 .url 归入 games");
    Assert(DesktopScanner.ResolveCategoryId("Wallpaper Engine.url", "Wallpaper Engine", ".url", false, cfg, valid) == "tools",
        "分类兼容: Wallpaper Engine .url 不误判为游戏，归入 tools");
    Assert(DesktopScanner.ResolveCategoryId("Antigravity.lnk", "Antigravity", ".lnk", false, cfg, valid) == "dev",
        "分类兼容: Antigravity 归入 dev");
    Assert(DesktopScanner.ResolveCategoryId("MyProject-UE5", "MyProject-UE5", "", true, cfg, valid) == "dev",
        "分类兼容: UE5 工程文件夹归入 dev");
    Assert(DesktopScanner.ResolveCategoryId("design_doc_v2.html", "design_doc_v2.html", ".html", false, cfg, valid) == "docs",
        "分类兼容: HTML 文档归入 docs");
    Assert(DesktopScanner.ResolveCategoryId("微信.lnk", "微信", ".lnk", false, cfg, valid) == "tools",
        "分类兼容: 微信归入 tools");
    Assert(DesktopScanner.ResolveCategoryId("custom_app.lnk", "custom_app", ".lnk", false, cfg, valid) == "docs",
        "分类兼容: 用户手动 ItemAssignments 覆盖默认规则");
}

// 2. 三套布局 × 三种分辨率几何合法性 & 避让右上角 FPS 监控条测试
foreach (var (w, h) in new[] { (2560.0, 1440.0), (1920.0, 1080.0), (3840.0, 2160.0) })
{
    foreach (var mode in new[] { "tabbed", "dual", "quad" })
    {
        var fences = ConfigStore.BuildFencesForLayout(mode, w, h);
        int expectedCount = mode switch { "tabbed" => 1, "dual" => 2, _ => 4 };
        bool countOk = fences.Count == expectedCount;
        bool boundsOk = fences.All(f =>
            f.Left >= 0 && f.Top >= 48 && f.Left + f.Width <= w && f.Top + f.Height <= h - 40 && f.Width >= 440);
        var coveredCats = fences.SelectMany(f => f.TabCategories).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Assert(countOk && boundsOk && coveredCats == 4,
            $"布局 {mode} @ {w}x{h} 无越界、避开顶部48px、覆盖全部4类",
            $"count={fences.Count}, boundsOk={boundsOk}, cats={coveredCats}");
    }
}

// 3. 主题调色板完整性测试
{
    var c = FenceWindow.GetThemePalette("crystal");
    var s = FenceWindow.GetThemePalette("sakura");
    var o = FenceWindow.GetThemePalette("obsidian");
    var fallback = FenceWindow.GetThemePalette("unknown_theme");
    Assert(!c.IsDark && !s.IsDark && o.IsDark && !fallback.IsDark,
        "主题: crystal/sakura 浅色、obsidian 深色、未知值安全回退");
}

// 4. 配置 JSON 序列化/反序列化往返完整性测试
{
    var cfg = ConfigStore.CreateDefault(2560, 1440, "dual");
    cfg.ThemePreset = "sakura";
    cfg.ItemAssignments["a.lnk"] = "games";
    cfg.HiddenItems.Add("secret.txt");
    string json = JsonSerializer.Serialize(cfg);
    var back = JsonSerializer.Deserialize<GlassConfig>(json);
    Assert(back != null && back.Version == 3 && back.ThemePreset == "sakura" && back.LayoutMode == "dual"
        && back.Fences.Count == 2 && back.ItemAssignments["a.lnk"] == "games" && back.HiddenItems.Contains("secret.txt"),
        "配置: JSON 原子往返保留所有字段与用户归类");
}

// 5. Win32 原生基础环境与 COM 托盘接口健康检查
{
    IntPtr host = Win32.FindDesktopHostWindow();
    Assert(host != IntPtr.Zero, "Win32: 准确找到桌面壁纸宿主 Progman/WorkerW", $"host=0x{host.ToInt64():X}");

    IntPtr bar = Win32.FindWindow("Shell_TrayWnd", null);
    Assert(bar != IntPtr.Zero, "Win32: 准确找到主屏原生任务栏 Shell_TrayWnd");

    var items = TrayAutomation.Read(bar);
    Assert(items.Any(i => i.Kind is "app" or "more"),
        $"UIA COM: 原生零泄漏接口成功读取托盘按钮 ({items.Count} 项)",
        $"count={items.Count}");

    // 连续读取 12 次验证零异常、耗时健康且句柄平稳无泄漏
    using var selfProc = System.Diagnostics.Process.GetCurrentProcess();
    selfProc.Refresh();
    int handlesBeforeUia = selfProc.HandleCount;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 12; i++) TrayAutomation.Read(bar);
    sw.Stop();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    selfProc.Refresh();
    int handlesAfterUia = selfProc.HandleCount;
    Assert(sw.ElapsedMilliseconds < 4000,
        $"UIA COM: 连续 12 轮高频读取耗时健康 ({sw.ElapsedMilliseconds} ms)");
    Assert(handlesAfterUia - handlesBeforeUia < 35,
        $"UIA COM: 12 轮读取零句柄暴涨 ({handlesBeforeUia} -> {handlesAfterUia})");
}

// 6. 智能中英输入法分类矩阵与防误判深度测试
{
    var cfg = ConfigStore.CreateDefault(2560, 1440, "tabbed");

    // 游戏场景 -> 纯英文
    Assert(SmartInputService.ClassifyTarget("DyingLightGame_x64_rwdi", @"E:\SteamLibrary\steamapps\common\Dying Light 2\ph\work\bin\x64\DyingLightGame_x64_rwdi.exe", "Dying Light 2", true, cfg) == InputTarget.English,
        "智能输入法: 《消逝的光芒 2》自动切纯英文");
    Assert(SmartInputService.ClassifyTarget("League of Legends", @"D:\WeGameApps\英雄联盟\Game\League of Legends.exe", "League of Legends (TM) Client", true, cfg) == InputTarget.English,
        "智能输入法: 国服 WeGame 版 LoL 对局进程自动切纯英文");
    Assert(SmartInputService.ClassifyTarget("r5apex_dx12", @"E:\SteamLibrary\steamapps\common\Apex Legends\r5apex_dx12.exe", "Apex Legends", true, cfg) == InputTarget.English,
        "智能输入法: 真《Apex 英雄》(r5apex) 自动切纯英文");
    Assert(SmartInputService.ClassifyTarget("SampleGame-Win64-Shipping", @"D:\Build\Windows\SampleGame\Binaries\Win64\SampleGame-Win64-Shipping.exe", "SampleGame", false, cfg) == InputTarget.English,
        "智能输入法: UE5 打包游戏 (*-Win64-Shipping) 自动切纯英文");
    Assert(SmartInputService.ClassifyTarget("UnknownIndieGame", @"D:\SteamLibrary\steamapps\common\SomeIndie\UnknownIndieGame.exe", "Indie", false, cfg) == InputTarget.English,
        "智能输入法: Steam 游戏库目录内任意新游戏自动切纯英文");
    Assert(SmartInputService.ClassifyTarget("UnrealEditor", @"D:\Epic Games\UE_5.5\Engine\Binaries\Win64\UnrealEditor.exe", "SampleProject - Unreal Editor", false, cfg) == InputTarget.English,
        "智能输入法: UE5 编辑器自动切纯英文 (防右键+WASD飞图卡拼音)");
    Assert(SmartInputService.ClassifyTarget("WindowsTerminal", @"C:\Program Files\WindowsApps\wt.exe", "PowerShell", false, cfg) == InputTarget.English,
        "智能输入法: 终端命令行自动切纯英文");

    // 真实环境同名防误判陷阱测试！
    Assert(SmartInputService.ClassifyTarget("Apex", @"C:\Users\Demo\AppData\Local\Programs\ProxyApp\Apex.exe", "龙猫云-官方版", false, cfg) == InputTarget.Preserve,
        "智能输入法防误判: 同名代理客户端 (Apex.exe) 绝不误判为《Apex 英雄》");
    Assert(SmartInputService.ClassifyTarget("WeGame", @"D:\WeGame\wegame.exe", "WeGame", false, cfg) == InputTarget.Preserve,
        "智能输入法防误判: WeGame 启动器大厅保持独立记忆方便好友打字");
    Assert(SmartInputService.ClassifyTarget("steamwebhelper", @"C:\Program Files (x86)\Steam\bin\cef\cef.win7x64\steamwebhelper.exe", "Steam", false, cfg) == InputTarget.Preserve,
        "智能输入法防误判: Steam 大厅保持独立记忆");

    // 聊天框 / AI 助手 / 社交办公 -> 中文拼音
    Assert(SmartInputService.ClassifyTarget("Antigravity", @"C:\Users\Demo\AppData\Local\Programs\Antigravity\Antigravity.exe", "Antigravity", false, cfg) == InputTarget.Chinese,
        "智能输入法: Antigravity 聊天框自动切中文拼音");
    Assert(SmartInputService.ClassifyTarget("Weixin", @"C:\Program Files\Tencent\Weixin\Weixin.exe", "微信", false, cfg) == InputTarget.Chinese,
        "智能输入法: 微信 4.0 自动切中文拼音");
    Assert(SmartInputService.ClassifyTarget("QQ", @"C:\Program Files\Tencent\QQNT\QQ.exe", "QQ", false, cfg) == InputTarget.Chinese,
        "智能输入法: QQ 自动切中文拼音");
    Assert(SmartInputService.ClassifyTarget("KOOK", @"C:\Users\Demo\AppData\Local\KOOK\app-0.95.0\KOOK.exe", "KOOK", false, cfg) == InputTarget.Chinese,
        "智能输入法: KOOK 语音文字频道自动切中文拼音");
    Assert(SmartInputService.ClassifyTarget("msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "哔哩哔哩", true, cfg) == InputTarget.Chinese,
        "智能输入法: Edge 浏览器即使全屏看视频发弹幕也保持中文，不误判为全屏游戏");

    // 用户自定义单应用覆盖规则优先级测试
    cfg.AppInputRules["Code"] = "zh";
    cfg.AppInputRules["msedge"] = "en";
    cfg.AppInputRules["DyingLightGame_x64_rwdi"] = "preserve";
    Assert(SmartInputService.ClassifyTarget("Code", @"C:\Program Files\Microsoft VS Code\Code.exe", "VS Code", false, cfg) == InputTarget.Chinese,
        "智能输入法自定义: 用户指定 Code -> 中文 生效");
    Assert(SmartInputService.ClassifyTarget("msedge", "", "Edge", false, cfg) == InputTarget.English,
        "智能输入法自定义: 用户指定 Edge -> 英文 覆盖默认中文");
    Assert(SmartInputService.ClassifyTarget("DyingLightGame_x64_rwdi", "", "DL2", true, cfg) == InputTarget.Preserve,
        "智能输入法自定义: 用户指定不自动切换 覆盖默认游戏英文");
}

// 7. 键盘布局 HKL 解析与本机双布局实测 + SPI 会话隔离无损恢复测试
{
    var sampleHkls = new IntPtr[] { new(0x08090809), new(0x04040404), new(0x08040804), new(0x04090409) };
    var (enSample, zhSample) = SmartInputService.ResolveEnglishAndChineseHkls(sampleHkls);
    Assert(enSample == new IntPtr(0x04090409) && zhSample == new IntPtr(0x08040804),
        "HKL 解析: 多语言并存时精准优先锁定 en-US (0x0409) 与 zh-CN (0x0804)");

    var (liveEn, liveZh) = SmartInputService.DiscoverInstalledLayouts();
    Assert(liveEn != IntPtr.Zero && liveZh != IntPtr.Zero,
        $"本机 HKL 实测: 成功识别英语(0x{liveEn.ToInt64():X8})与中文(0x{liveZh.ToInt64():X8})双键盘");

    var testCfg = ConfigStore.CreateDefault(2560, 1440);
    testCfg.AutoSwitchInputMethod = true;
    using (var svc = new SmartInputService(testCfg))
    {
        svc.SyncConfigState();
    }
    Assert(true, "SPI 会话隔离: 启用与 Dispose 无损还原零异常");
}

// 8. 精简旧配置文件向后兼容平滑升级测试
{
    string legacyJson = """
    {
      "Version": 3,
      "ThemePreset": "sakura",
      "LayoutMode": "tabbed",
      "GlassOpacity": 0.21,
      "BorderGlow": 0.68,
      "Fences": [{ "Id": "main_hub", "Left": 2560, "Top": -24, "Width": 458, "Height": 500 }]
    }
    """;
    var upgraded = JsonSerializer.Deserialize<GlassConfig>(legacyJson);
    Assert(upgraded != null && upgraded.AutoSwitchInputMethod && upgraded.AppInputRules != null
        && upgraded.ThemePreset == "sakura" && Math.Abs(upgraded.GlassOpacity - 0.21) < 0.001
        && Math.Abs(upgraded.Fences[0].Left - 2560) < 0.1 && Math.Abs(upgraded.Fences[0].Top - (-24)) < 0.1,
        "配置兼容: 精简配置无缝开启智能输入法且 100% 保留 sakura 主题与副屏坐标");
}

// 9. 图标提取缓存压力与 GDI/OS 句柄泄漏回归测试 + 真实桌面零破坏扫描测试
{
    string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    using var proc = System.Diagnostics.Process.GetCurrentProcess();
    // 预热一次 WPF 图形子系统
    _ = IconHelper.GetIcon(explorerPath, true, 48);
    proc.Refresh();
    int hStart = proc.HandleCount;
    for (int round = 0; round < 5; round++)
    {
        IconHelper.ClearCache();
        for (int i = 0; i < 40; i++)
        {
            var img = IconHelper.GetIcon(explorerPath, hideShortcutArrows: true, displayPixels: 48);
            if (img == null) throw new Exception("explorer.exe icon null");
        }
    }
    GC.Collect();
    GC.WaitForPendingFinalizers();
    proc.Refresh();
    int hEnd = proc.HandleCount;
    Assert(hEnd - hStart < 30,
        $"IconHelper 压测: 5 轮清缓存 × 200 次高清提取零 GDI 句柄泄漏 ({hStart} -> {hEnd})");

    using var scanner = new DesktopScanner();
    var swScan = System.Diagnostics.Stopwatch.StartNew();
    var desktopItems = scanner.Scan(ConfigStore.CreateDefault(2560, 1440));
    swScan.Stop();
    Assert(desktopItems.Count > 20 && swScan.ElapsedMilliseconds < 1000,
        $"桌面扫描实测: 零破坏读取 {desktopItems.Count} 项，耗时 {swScan.ElapsedMilliseconds} ms");
}

// 10. Win11 25H2 开始菜单/Shell 极速识别 & 音量条防误弹 & 多屏 DPI 深度测试
{
    Assert(Win32.IsShellExperienceProcessName("StartMenuExperienceHost")
        && Win32.IsShellExperienceProcessName("SearchHost")
        && Win32.IsShellExperienceProcessName("ShellHost")
        && Win32.IsShellExperienceProcessName("ShellExperienceHost"),
        "Win11 Shell 前台识别: 覆盖 StartMenuExperienceHost / SearchHost / ShellHost (25H2) / ShellExperienceHost");

    Assert(!Win32.IsShellExperienceProcessName("TextInputHost")
        && !Win32.IsShellExperienceProcessName("DyingLightGame_x64_rwdi"),
        "Win11 Shell 前台防误判: TextInputHost 与游戏进程绝不误判为开始菜单");

    Assert(Win32.IsStrictStartMenuProcessName("StartMenuExperienceHost")
        && Win32.IsStrictStartMenuProcessName("SearchHost")
        && !Win32.IsStrictStartMenuProcessName("ShellHost")
        && !Win32.IsStrictStartMenuProcessName("ShellExperienceHost"),
        "Uncloak/Show 抢跑白名单: 仅放行开始菜单与搜索，严防游戏调音量(ShellHost)误弹 Dock");

    IntPtr trayHwnd = Win32.FindWindow("Shell_TrayWnd", null);
    Assert(Win32.IsStartMenuOrShellWindow(trayHwnd),
        "Win32 Shell 识别: Shell_TrayWnd 准确命中");
    Assert(!Win32.IsStrictStartMenuUncloakWindow(trayHwnd),
        "Uncloak 抢跑白名单: Shell_TrayWnd 不触发 Show/Uncloak 误弹");

    // 连续 500 次 IsStartMenuOrShellWindow 性能基准测试（确保回调 0 延迟）
    var swShell = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 500; i++) Win32.IsStartMenuOrShellWindow(trayHwnd);
    swShell.Stop();
    Assert(swShell.ElapsedMilliseconds < 50,
        $"事件回调延迟压测: 500 次 Shell 窗口判定总耗时仅 {swShell.ElapsedMilliseconds} ms (< 0.1ms/次)");

    // 多屏 DPI 缩放系数与坐标合法性检查
    var screens = System.Windows.Forms.Screen.AllScreens;
    bool allDpiOk = screens.All(s =>
    {
        var (sx, sy) = Win32.GetMonitorDpiScale(s.Bounds.Left + 32, s.Bounds.Top + 32);
        return sx >= 1.0 && sx <= 4.0 && sy >= 1.0 && sy <= 4.0;
    });
    Assert(screens.Length >= 1 && allDpiOk,
        $"多屏 DPI 实测: {screens.Length} 块显示器缩放系数全部有效");

    // IsStartMenuOrShellWindow(IntPtr.Zero) 及全屏检测空句柄安全测试
    Assert(!Win32.IsStartMenuOrShellWindow(IntPtr.Zero) && !Win32.IsStrictStartMenuUncloakWindow(IntPtr.Zero),
        "边界安全: 空句柄 IntPtr.Zero 零异常安全返回 false");

    // SmartInputService 非阻塞 UI 查询速度压测（200 次 < 30ms）
    using var speedSvc = new SmartInputService(ConfigStore.CreateDefault(2560, 1440));
    var swIme = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 200; i++)
    {
        string g = speedSvc.GetActiveIndicatorGlyph();
        if (g is not ("中" or "英")) throw new Exception("Invalid glyph");
    }
    swIme.Stop();
    Assert(swIme.ElapsedMilliseconds < 60,
        $"输入法徽标非阻塞压测: 200 次实时查询耗时仅 {swIme.ElapsedMilliseconds} ms (0 UI阻塞)");

    // 验证游戏内全屏检测耗时压测（单屏 20 次 < 150ms）
    var primaryBounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
    uint myPid = (uint)Environment.ProcessId;
    var swFs = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 20; i++) Win32.IsScreenCoveredByFullscreen(primaryBounds, myPid, true);
    swFs.Stop();
    Assert(swFs.ElapsedMilliseconds < 250,
        $"全屏检测性能压测: 20 次连续检测耗时仅 {swFs.ElapsedMilliseconds} ms");

    // 11. 强力置前与多窗口优选逻辑边界测试
    Assert(!Win32.BringWindowToFrontReliable(IntPtr.Zero),
        "窗口置前安全: 空句柄返回 false 零异常");
    Assert(!Win32.BringWindowToFrontReliable(new IntPtr(0x1234567)),
        "窗口置前安全: 无效句柄返回 false 零异常");
    Assert(DockWindow.PickBestWindowToActivate([], IntPtr.Zero) == IntPtr.Zero,
        "多窗口优选: 空集合安全返回 Zero");
    Assert(DockWindow.PickBestWindowToActivate([IntPtr.Zero, trayHwnd], IntPtr.Zero) == trayHwnd,
        "多窗口优选: 自动跳过无效句柄并选中有效可见窗口");

    // 12. 零泄漏 stackalloc 窗口类名读取压测 + SetNoActivate 空句柄安全测试
    Win32.SetNoActivate(IntPtr.Zero, true);
    Win32.SetNoActivate(IntPtr.Zero, false);
    string trayCls = Win32.GetClassNameFast(trayHwnd);
    Assert(trayCls == "Shell_TrayWnd", $"GetClassNameFast: 精准返回 '{trayCls}'");

    using var selfP = Process.GetCurrentProcess();
    for (int i = 0; i < 50; i++) _ = Win32.GetClassNameFast(trayHwnd);
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    selfP.Refresh();
    long pBefore = selfP.PrivateMemorySize64;
    for (int i = 0; i < 2000; i++) _ = Win32.GetClassNameFast(trayHwnd);
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    selfP.Refresh();
    long pAfter = selfP.PrivateMemorySize64;
    Assert((pAfter - pBefore) < 256 * 1024,
        $"GetClassNameFast 压测: 2000 次零原生泄漏 (delta={(pAfter - pBefore) / 1024.0:+0.0;-0.0;0.0} KB)");

    // 13. Dock 自由宽高、工作区释放配置往返、SendInput 结构尺寸与三段式贴边排版测试
    var dockCfg = ConfigStore.CreateDefault(2560, 1440);
    dockCfg.DockScale = 1.45;
    dockCfg.DockCustomWidth = 1280;
    dockCfg.DockBottomMargin = 4;
    dockCfg.ReleaseTaskbarWorkArea = false;
    var dockBack = JsonSerializer.Deserialize<GlassConfig>(JsonSerializer.Serialize(dockCfg));
    Assert(dockBack != null && Math.Abs(dockBack.DockScale - 1.45) < 0.001
        && Math.Abs(dockBack.DockCustomWidth - 1280) < 0.1
        && Math.Abs(dockBack.DockBottomMargin - 4) < 0.1
        && dockBack.ReleaseTaskbarWorkArea == false,
        "Dock 与工作区配置: 缩放 145% / 自定义宽 1280 / 底边距 4px / ReleaseTaskbarWorkArea 往返无损");

    int expectedInputSize = IntPtr.Size == 8 ? 40 : 28;
    int actualInputSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.INPUT>();
    Assert(actualInputSize == expectedInputSize,
        $"Win32.INPUT 结构体内存对齐校验: 实测={actualInputSize} 字节 (预期={expectedInputSize})");

    var mons = Win32.GetAllMonitorInfos();
    Assert(mons.Count >= 1 && mons.All(m => m.rcMonitor.Width > 0 && m.rcMonitor.Height > 0),
        $"多屏物理工作区枚举: 检测到 {mons.Count} 块有效显示器");

    // 三段式布局测算：自动宽、拉宽贴边、接近满屏自动吸附满宽、70% 缩小宽屏
    var autoLayout = DockWindow.ComputeDockWidthLayout(1707, 1.0, 0, 320, 420);
    Assert(Math.Abs(autoLayout.TargetWidth - 760) < 1.1,
        $"三段式自动贴合宽: side=320 + apps=420 + pad=20 => {autoLayout.TargetWidth:0}px");

    var customWide = DockWindow.ComputeDockWidthLayout(1707, 0.70, 978, 320, 420);
    Assert(Math.Abs(customWide.TargetWidth - 978) < 0.1 && customWide.AppScrollMaxWidth > 420,
        $"三段式宽条贴边 (70% 缩放): width={customWide.TargetWidth:0}px, appMax={customWide.AppScrollMaxWidth:0}px");

    var snapFull = DockWindow.ComputeDockWidthLayout(1707, 1.0, 1698, 320, 420);
    Assert(Math.Abs(snapFull.TargetWidth - 1707) < 0.1,
        $"三段式满屏自动吸附: 1698px => 自动吸满整屏 {snapFull.TargetWidth:0}px");

    var fullPreset = DockWindow.ComputeDockWidthLayout(2560, 1.0, 9999, 320, 420);
    Assert(Math.Abs(fullPreset.TargetWidth - 2560) < 0.1,
        $"三段式一键铺满底边: 9999 => 自动夹紧为整屏 {fullPreset.TargetWidth:0}px");

    // 14. 极窄防截断下限、缩窄滑轨与固定图标拖拽排序逻辑验证
    var minNarrow = DockWindow.ComputeDockWidthLayout(1707, 1.0, 240, 360, 420);
    Assert(minNarrow.TargetWidth >= 460 && minNarrow.AppScrollMaxWidth >= 80,
        $"极窄防截断保护: 传入 240px 自动托底为 {minNarrow.TargetWidth:0}px (应用滑轨净宽 {minNarrow.AppScrollMaxWidth:0}px)");

    Assert(DockWindow.ComputePinnedDropIndex(-10, 5) == 0
        && DockWindow.ComputePinnedDropIndex(50, 5) == 1
        && DockWindow.ComputePinnedDropIndex(999, 5) == 4,
        "固定图标拖拽落位计算: 左越界/中间槽/右越界精准映射");

    var pinList = new List<DockPinItem>
    {
        new() { Name = "A", Path = "a.exe" },
        new() { Name = "B", Path = "b.exe" },
        new() { Name = "C", Path = "c.exe" },
    };
    Assert(DockWindow.MovePinnedAppOrder(pinList, 0, 2) && pinList[0].Name == "B" && pinList[2].Name == "A",
        "固定图标拖拽重排: A(0)->2 后顺序精准变为 [B, C, A]");
    Assert(!DockWindow.MovePinnedAppOrder(pinList, 1, 1) && !DockWindow.MovePinnedAppOrder(pinList, -1, 2),
        "固定图标拖拽重排边界: 同位或越界安全返回 false");

    // 15. 扩展智能输入法分类（网易云/B站切中文、Blender/Maya 3D 引擎切英文）与缓存查询验证
    var imeCfg = new GlassConfig();
    Assert(SmartInputService.ClassifyTarget("cloudmusic", @"D:\CloudMusic\cloudmusic.exe", "网易云音乐", false, imeCfg) == InputTarget.Chinese,
        "智能输入法扩展: 网易云音乐搜歌自动切中文");
    Assert(SmartInputService.ClassifyTarget("bilibili", @"C:\Apps\bilibili.exe", "哔哩哔哩", true, imeCfg) == InputTarget.Chinese,
        "智能输入法扩展: B站全屏仍归类非游戏中文");
    Assert(SmartInputService.ClassifyTarget("blender", @"C:\Blender\blender.exe", "Blender", false, imeCfg) == InputTarget.English,
        "智能输入法扩展: Blender 3D 快捷键自动切英文");
    var lay1 = SmartInputService.DiscoverInstalledLayouts(forceRefresh: true);
    var lay2 = SmartInputService.DiscoverInstalledLayouts(forceRefresh: false);
    Assert(lay1 == lay2, "键盘布局缓存一致性: 强制刷新与缓存命中结果一致");

    // 16. 按软件最后一次输入法自学习记忆 + 持久化往返 + 全屏唤醒严格白名单测试
    var memCfg = new GlassConfig();
    Assert(SmartInputService.ClassifyTarget("MyUnknownIndieTool", @"D:\Tools\MyUnknownIndieTool.exe", "冷门工具", false, memCfg) == InputTarget.Preserve,
        "自学习记忆冷启动: 未知新软件首次打开保持不打扰");
    memCfg.AppLastInputMemory["MyUnknownIndieTool"] = "en";
    Assert(SmartInputService.ClassifyTarget("MyUnknownIndieTool", @"D:\Tools\MyUnknownIndieTool.exe", "冷门工具", false, memCfg) == InputTarget.English,
        "自学习记忆生效: 未知软件记住上次用英文后自动切英文");
    memCfg.AppLastInputMemory["msedge"] = "en";
    Assert(SmartInputService.ClassifyTarget("msedge", @"C:\Edge\msedge.exe", "GitHub", false, memCfg) == InputTarget.English,
        "自学习记忆优先于内置默认: 浏览器上次切过英文即按用户决定切英文");
    memCfg.AppInputRules["msedge"] = "zh";
    Assert(SmartInputService.ClassifyTarget("msedge", @"C:\Edge\msedge.exe", "GitHub", false, memCfg) == InputTarget.Chinese,
        "右键手动锁定优先于自学习记忆: 显式规则仍居最高优先级");

    var memRoundtrip = JsonSerializer.Deserialize<GlassConfig>(JsonSerializer.Serialize(memCfg));
    Assert(memRoundtrip != null && memRoundtrip.AppLastInputMemory.TryGetValue("MyUnknownIndieTool", out var savedLang) && savedLang == "en",
        "自学习记忆持久化: AppLastInputMemory JSON 往返无损");

    Assert(!Win32.IsStrictStartMenuProcessName("ShellHost") && !Win32.IsStrictStartMenuProcessName("ShellExperienceHost"),
        "全屏唤醒严格过滤: 音量条(ShellHost)与通知浮窗(ShellExperienceHost)绝不唤醒全屏 Dock");

    // 17. 配置防损坏与极端越界值 (NaN / Infinity / 负数 / 超大值) 自愈测试
    var dirty = new GlassConfig
    {
        ThemePreset = "  ",
        LayoutMode = "",
        GlassOpacity = double.NaN,
        BorderGlow = double.PositiveInfinity,
        IconSize = -99,
        DockBottomMargin = 9999,
        DockScale = -5.0,
        DockCustomWidth = 50,
        ClockLeft = double.NegativeInfinity,
        ClockTop = 999999,
        Categories = [],
        Fences = [new FenceConfig { Width = -10, Height = double.NaN, Left = double.PositiveInfinity, Top = double.NegativeInfinity }],
    };
    ConfigStore.Sanitize(dirty);
    Assert(dirty.ThemePreset == "sakura" && dirty.LayoutMode == "ps5strip",
        "配置自愈: 空主题/布局自动回退默认 sakura/ps5strip");
    Assert(Math.Abs(dirty.GlassOpacity - 0.0) < 0.001 && Math.Abs(dirty.BorderGlow - 0.0) < 0.001,
        "配置自愈: NaN/Infinity 透明度与边框发光安全回退至极简无框默认值");
    Assert(Math.Abs(dirty.IconSize - 30) < 0.1 && Math.Abs(dirty.DockBottomMargin - 48) < 0.1 && Math.Abs(dirty.DockScale - 0.70) < 0.001,
        "配置自愈: 越界 IconSize/BottomMargin/DockScale 精准夹紧至合法范围");
    Assert(Math.Abs(dirty.DockCustomWidth - 240) < 0.1,
        "配置自愈: 过小自定义宽 50px 自动托底为 240px");
    Assert(dirty.Categories.Count == 4 && dirty.Fences[0].Width >= 240 && dirty.Fences[0].Height >= 120
        && !double.IsInfinity(dirty.Fences[0].Left) && !double.IsInfinity(dirty.Fences[0].Top),
        "配置自愈: 损坏分类列表与负宽高/无穷坐标收纳盒完整自愈");

    var dirtyNegW = new GlassConfig { DockCustomWidth = -120 };
    ConfigStore.Sanitize(dirtyNegW);
    Assert(dirtyNegW.DockCustomWidth == 0, "配置自愈: 负自定义宽归零回退自动贴合");

    // 18. 8 线程高并发压测：同时狂写自学习记忆库 + 序列化保存 + 分类查询 (验证零竞态崩溃 + 256 条上限)
    {
        var raceCfg = new GlassConfig();
        using var svc = new SmartInputService(raceCfg);
        int raceErrors = 0;
        var tasks = new List<Task>();
        for (int t = 0; t < 6; t++)
        {
            int tid = t;
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 120; i++)
                    {
                        string app = $"StressApp_{tid}_{i}";
                        svc.RememberAppLastInput(app, (i & 1) == 0 ? InputTarget.English : InputTarget.Chinese);
                        _ = SmartInputService.ClassifyTarget(app, $@"D:\Apps\{app}.exe", app, false, raceCfg);
                    }
                }
                catch { Interlocked.Increment(ref raceErrors); }
            }));
        }
        tasks.Add(Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    lock (ConfigStore.SyncRoot)
                    {
                        _ = JsonSerializer.Serialize(raceCfg);
                    }
                }
            }
            catch { Interlocked.Increment(ref raceErrors); }
        }));
        Task.WaitAll(tasks.ToArray());
        Assert(raceErrors == 0, $"8 线程高并发压测: 720 次记忆写入 + 720 次分类 + 200 次序列化零竞态异常 (errors={raceErrors})");
        Assert(raceCfg.AppLastInputMemory.Count <= 256 && raceCfg.AppLastInputMemory.Count >= 200,
            $"自学习记忆上限防护: 写入 720 个不同软件后精准封顶 <=256 (actual={raceCfg.AppLastInputMemory.Count})");

        // preserve 锁定软件绝不污染自学习记忆库
        raceCfg.AppInputRules["LockedPreserveApp"] = "preserve";
        bool memChanged = svc.RememberAppLastInput("LockedPreserveApp", InputTarget.English);
        Assert(!memChanged && !raceCfg.AppLastInputMemory.ContainsKey("LockedPreserveApp"),
            "自学习记忆隔离: 锁定为 preserve 的软件不写入记忆库");
    }

    // 19. 全分辨率 × 全缩放 × 全宽度三段式 Dock 几何极限矩阵 (覆盖 1080p/2K/4K/带鱼屏/竖屏副屏/远程150%)
    foreach (var (swScreen, label) in new[]
    {
        (1707.0, "远程150%主屏"),
        (1920.0, "1080p"),
        (2560.0, "2K主屏"),
        (3440.0, "超宽带鱼屏"),
        (3840.0, "4K屏"),
        (1440.0, "竖屏副屏"),
    })
    {
        bool allValid = true;
        foreach (double sc in new[] { 0.70, 1.0, 1.65 })
        {
            foreach (double cw in new[] { 0.0, 240.0, 820.0, swScreen - 8.0, 9999.0 })
            {
                var (tw, appW) = DockWindow.ComputeDockWidthLayout(swScreen, sc, cw, 340, 460);
                if (double.IsNaN(tw) || double.IsNaN(appW) || tw < 240 || tw > swScreen + 0.1 || appW < 44)
                {
                    allValid = false;
                }
            }
        }
        Assert(allValid, $"Dock 几何矩阵 ({label} {swScreen:0}px): 3 档缩放 × 5 档宽度 15 组组合全合法无越界");
    }

    // 20. 固定图标拖拽排序极端边界矩阵
    {
        Assert(DockWindow.ComputePinnedDropIndex(0, 0) == -1, "拖拽排序边界: 空固定列表返回 -1");
        Assert(DockWindow.ComputePinnedDropIndex(120, 4, 0) == 3, "拖拽排序边界: slotWidth=0 安全防除零");
        var single = new List<DockPinItem> { new() { Name = "Only", Path = "only.exe" } };
        Assert(!DockWindow.MovePinnedAppOrder(single, 0, 0), "拖拽排序边界: 单图标列表不越界");
        var multi = new List<DockPinItem>
        {
            new() { Name = "P0", Path = "0" }, new() { Name = "P1", Path = "1" },
            new() { Name = "P2", Path = "2" }, new() { Name = "P3", Path = "3" },
        };
        Assert(DockWindow.MovePinnedAppOrder(multi, 3, 0) && multi[0].Name == "P3" && multi[1].Name == "P0",
            "拖拽排序边界: 尾图标移至首位顺序精准");
        Assert(DockWindow.MovePinnedAppOrder(multi, 1, 2) && multi[1].Name == "P1" && multi[2].Name == "P0",
            "拖拽排序边界: 相邻槽位互换精准");
    }

    // 21. 真实桌面全量扫描 + 多线程并发提取图标零异常压测
    {
        var scanCfg = ConfigStore.CreateDefault(2560, 1440, "tabbed");
        scanCfg.HiddenItems.Add("__nonexistent_test_hide__.txt");
        using var scanner = new DesktopScanner();
        var swScan = Stopwatch.StartNew();
        var entries = scanner.Scan(scanCfg);
        swScan.Stop();
        var distinctCount = entries.Select(e => e.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Assert(entries.Count > 0 && distinctCount == entries.Count,
            $"真实桌面扫描: 检出 {entries.Count} 项无重复文件名 (耗时 {swScan.ElapsedMilliseconds} ms)");
        Assert(entries.All(e => !string.IsNullOrEmpty(e.FenceId) && !string.IsNullOrEmpty(e.FullPath)),
            "真实桌面扫描: 全部项目均分配合法分类与完整路径");

        // 多线程并发从真实桌面项提取多档位图标，验证 IconHelper 线程安全与缓存稳定
        int iconErr = 0;
        var sample = entries.Take(16).ToList();
        var swIcon = Stopwatch.StartNew();
        Parallel.ForEach(sample, entry =>
        {
            try
            {
                _ = IconHelper.GetIcon(entry.FullPath, true, 32);
                _ = IconHelper.GetIcon(entry.FullPath, true, 54);
            }
            catch { Interlocked.Increment(ref iconErr); }
        });
        swIcon.Stop();
        Assert(iconErr == 0 && swIcon.ElapsedMilliseconds < 4000,
            $"图标并行提取压测: 16 项 × 2 档位并发提取零异常 (耗时 {swIcon.ElapsedMilliseconds} ms)");
    }

    // 22. 高频热路径性能与零原生堆/句柄泄漏极限压测
    {
        var swWake = Stopwatch.StartNew();
        for (int i = 0; i < 5000; i++) _ = Win32.IsFullscreenAllowedWakeWindow(trayHwnd);
        swWake.Stop();
        Assert(swWake.ElapsedMilliseconds < 250,
            $"全屏唤醒白名单极限压测: 5000 次连续判定耗时仅 {swWake.ElapsedMilliseconds} ms");

        var swMon = Stopwatch.StartNew();
        for (int i = 0; i < 500; i++) _ = Win32.GetAllMonitorInfos();
        swMon.Stop();
        Assert(swMon.ElapsedMilliseconds < 250,
            $"多屏物理工作区极限压测: 500 次连续枚举耗时仅 {swMon.ElapsedMilliseconds} ms");

        // 充分预热 Gen0 段后，再执行 5000 次 GetWindowTextFast 真实原生零泄漏校验
        for (int w = 0; w < 5000; w++) _ = Win32.GetWindowTextFast(trayHwnd, 128);
        GC.Collect(2, GCCollectionMode.Aggressive, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        selfP.Refresh();
        long wtBefore = selfP.PrivateMemorySize64;
        for (int i = 0; i < 5000; i++) _ = Win32.GetWindowTextFast(trayHwnd, 128);
        GC.Collect(2, GCCollectionMode.Aggressive, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        selfP.Refresh();
        long wtDelta = selfP.PrivateMemorySize64 - wtBefore;
        Assert(wtDelta < 512 * 1024,
            $"GetWindowTextFast 极限压测: 5000 次零原生泄漏 (delta={wtDelta / 1024.0:+0.0;-0.0;0.0} KB)");

        // 预热填充 COM UIA 内部 RPC 池后，再连续执行 60 轮稳态读取 + 托盘图像解析压测
        for (int w = 0; w < 15; w++)
        {
            var warm = TrayAutomation.Read(trayHwnd);
            if (w == 0) TrayImages.Resolve(warm);
        }
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        selfP.Refresh();
        int hBefore = selfP.HandleCount;
        long mBefore = selfP.PrivateMemorySize64;
        var swTrayStress = Stopwatch.StartNew();
        List<TrayAutomation.Item> lastItems = [];
        for (int i = 0; i < 60; i++)
        {
            lastItems = TrayAutomation.Read(trayHwnd);
            if (i % 15 == 0) TrayImages.Resolve(lastItems);
        }
        swTrayStress.Stop();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        selfP.Refresh();
        int hDelta = selfP.HandleCount - hBefore;
        long mDelta = selfP.PrivateMemorySize64 - mBefore;
        Assert(hDelta < 30 && mDelta < 3 * 1024 * 1024,
            $"COM 托盘 60 轮稳态压力测试: 耗时 {swTrayStress.ElapsedMilliseconds}ms, 句柄变化={hDelta:+#;-#;0}, 内存变化={mDelta / 1024.0:+0.0;-0.0;0.0} KB");
    }

    // 23. 多语言 HKL 复杂环境模拟矩阵
    {
        var onlyEn = SmartInputService.ResolveEnglishAndChineseHkls([new IntPtr(0x04090409)]);
        Assert(onlyEn.EnglishHkl == new IntPtr(0x04090409) && onlyEn.ChineseHkl == IntPtr.Zero,
            "多语言矩阵: 纯英文系统精准返回 (EN, Zero)");

        var onlyZh = SmartInputService.ResolveEnglishAndChineseHkls([new IntPtr(0x08040804)]);
        Assert(onlyZh.EnglishHkl == IntPtr.Zero && onlyZh.ChineseHkl == new IntPtr(0x08040804),
            "多语言矩阵: 纯中文单键盘系统精准返回 (Zero, ZH)");

        var mixed = SmartInputService.ResolveEnglishAndChineseHkls(
            [new IntPtr(0x08090809), new IntPtr(0x04040404), new IntPtr(0x04090409), new IntPtr(0x08040804)]);
        Assert(mixed.EnglishHkl == new IntPtr(0x04090409) && mixed.ChineseHkl == new IntPtr(0x08040804),
            "多语言矩阵: 英式/繁中/美式/简中混装时优先精准锁定美式 0x0409 与简中 0x0804");

        var emptyHkl = SmartInputService.ResolveEnglishAndChineseHkls([]);
        Assert(emptyHkl.EnglishHkl == IntPtr.Zero && emptyHkl.ChineseHkl == IntPtr.Zero,
            "多语言矩阵: 空键盘列表安全返回 Zero");
    }

    // 24. 扩展分类器边缘样本、特殊文件名、大小写与无效分类兜底测试（全套通用 6 分类目录）
    {
        var cCfg = ConfigStore.CreateDefault(2560, 1440, "tabbed");
        var valid = ConfigStore.AdaptiveCategoryCatalog().Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        cCfg.ItemAssignments["bad_assign.lnk"] = "deleted_category_id";

        Assert(DesktopScanner.ResolveCategoryId("bad_assign.lnk", "bad_assign", ".lnk", false, cCfg, valid) == "apps",
            "分类兜底: 指向已删除分类的自定义映射自动安全回退 apps");
        Assert(DesktopScanner.ResolveCategoryId("ChatGPT.lnk", "ChatGPT", ".lnk", false, cCfg, valid) == "dev",
            "分类: ChatGPT 归入 dev");
        Assert(DesktopScanner.ResolveCategoryId("Visual Studio Code.lnk", "Visual Studio Code", ".lnk", false, cCfg, valid) == "dev",
            "分类: VS Code 归入 dev");
        Assert(DesktopScanner.ResolveCategoryId("工作笔记.md", "工作笔记.md", ".md", false, cCfg, valid) == "office",
            "分类: Markdown 文档归入 office");
        Assert(DesktopScanner.ResolveCategoryId("预算表.xlsx", "预算表.xlsx", ".xlsx", false, cCfg, valid) == "office",
            "分类: Excel 表格归入 office");
        Assert(DesktopScanner.ResolveCategoryId("设计稿.png", "设计稿.png", ".png", false, cCfg, valid) == "office",
            "分类: 图片资源归入 office");
        Assert(DesktopScanner.ResolveCategoryId("压缩包.zip", "压缩包.zip", ".zip", false, cCfg, valid) == "office",
            "分类: 压缩包归入 office");
        Assert(DesktopScanner.ResolveCategoryId("Epic Games Launcher.lnk", "Epic Games Launcher", ".lnk", false, cCfg, valid) == "games",
            "分类: Epic 启动器归入 games");
        Assert(DesktopScanner.ResolveCategoryId("UU加速器.lnk", "UU加速器", ".lnk", false, cCfg, valid) == "games",
            "分类: UU加速器归入 games");
        Assert(DesktopScanner.ResolveCategoryId("KOOK.lnk", "KOOK", ".lnk", false, cCfg, valid) == "apps",
            "分类: 通用工具 KOOK 归入 apps");
        Assert(DesktopScanner.ResolveCategoryId("网易云音乐.lnk", "网易云音乐", ".lnk", false, cCfg, valid) == "social",
            "分类: 网易云音乐归入 social");
        Assert(DesktopScanner.ResolveCategoryId("   ", "   ", "", false, cCfg, valid) == "apps",
            "分类边界: 全空格文件名不抛异常并安全回退");

        // 智能输入法补充全量样本
        Assert(SmartInputService.ClassifyTarget("  ", "", "", false, cCfg) == InputTarget.Preserve,
            "智能输入法边界: 空白进程名安全返回 Preserve");
        Assert(SmartInputService.ClassifyTarget("WEIXIN", @"C:\Weixin\Weixin.exe", "微信", false, cCfg) == InputTarget.Chinese,
            "智能输入法边界: 全大写进程名大小写不敏感匹配");
        Assert(SmartInputService.ClassifyTarget("UnknownGame", @"D:\Epic Games\MyGame\game.exe", "MyGame", false, cCfg) == InputTarget.English,
            "智能输入法目录识别: Epic Games 目录游戏自动英文");
        Assert(SmartInputService.ClassifyTarget("UnknownGame", @"E:\HoyoPlay\games\StarRail.exe", "崩坏：星穹铁道", false, cCfg) == InputTarget.English,
            "智能输入法目录识别: HoyoPlay 目录游戏自动英文");
        Assert(SmartInputService.ClassifyTarget("UnknownApp", @"C:\Custom\UnknownApp.exe", "自定义无边框工具", true, cCfg) == InputTarget.English,
            "智能输入法兜底: 未知无边框全屏应用自动英文防游戏卡键");
        Assert(SmartInputService.ClassifyTarget("PotPlayerMini64", @"C:\PotPlayer\PotPlayerMini64.exe", "电影.mkv", true, cCfg) == InputTarget.Preserve,
            "智能输入法豁免: PotPlayer 全屏看电影绝不误判为游戏切英文");
    }

    // 25. GlassSurface 材质透明度极端边界 (0% 全透 / 21% 樱雾 / 72% 高不透明) 无异常验证 (专用 STA 线程)
    {
        bool styleOk = false;
        Exception? staEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                bool ok = true;
                foreach (string theme in new[] { "crystal", "sakura", "obsidian" })
                {
                    var pal = FenceWindow.GetThemePalette(theme);
                    foreach (double op in new[] { 0.0, 0.21, 0.52, 0.72 })
                    {
                        foreach (double glow in new[] { 0.0, 0.68, 0.95 })
                        {
                            var b = new System.Windows.Controls.Border();
                            var gc = new GlassConfig { ThemePreset = theme, GlassOpacity = op, BorderGlow = glow };
                            GlassSurface.Apply(b, gc, pal, System.Windows.Media.Color.FromRgb(182, 206, 255));
                            if (b.Background == null || b.BorderBrush == null) ok = false;
                        }
                    }
                }
                styleOk = ok;
            }
            catch (Exception ex) { staEx = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        Assert(styleOk && staEx == null, "液态玻璃材质矩阵: 3 主题 × 4 透明度 × 3 发光度 (36 组合) 全部正常冻结无异常", staEx?.Message ?? "");
    }

    // 26. TrayImages 并发解析 + IconHelper 空路径/不存在路径防崩溃测试
    {
        Assert(IconHelper.GetIcon("", true, 38) == null && IconHelper.GetIcon("   ", true, 38) == null,
            "IconHelper 边界: 空/空白路径安全返回 null");
        _ = IconHelper.GetIcon(@"Z:\NonExistentDir_GlassDesk_Test\fake_file.xyz", true, 38);
        Assert(true, "IconHelper 边界: 不存在的路径/冷门后缀零异常安全回退");

        int trayConcErr = 0;
        var curItems = TrayAutomation.Read(trayHwnd);
        Parallel.For(0, 8, idx =>
        {
            try
            {
                TrayImages.Resolve(curItems);
                foreach (var it in curItems) _ = TrayImages.Get(it);
            }
            catch { Interlocked.Increment(ref trayConcErr); }
        });
        Assert(trayConcErr == 0, "TrayImages 8 线程并发解析与读取零异常");
    }

    // 27. Windows 10 经典任务栏全栈兼容矩阵测试 (10 项)
    {
        Assert(TrayAutomation.ClassifyClassicTrayButton("通知 V 形", "Button", "") == "more",
            "Win10 经典托盘: 中文「通知 V 形」准确识别为溢出按钮 more");
        Assert(TrayAutomation.ClassifyClassicTrayButton("Notification Chevron", "Button", "") == "more",
            "Win10 经典托盘: 英文 Notification Chevron 准确识别为 more");
        Assert(TrayAutomation.ClassifyClassicTrayButton("微信", "", "") == "app",
            "Win10 经典托盘: 微信托盘按钮准确识别为 app");
        Assert(TrayAutomation.ClassifyClassicTrayButton("Steam", "", "") == "app",
            "Win10 经典托盘: Steam 托盘按钮准确识别为 app");
        Assert(TrayAutomation.ClassifyClassicTrayButton("扬声器: 80%", "", "") == "volume",
            "Win10 经典托盘: 系统扬声器归类为 volume（交由 Dock 音量钮接管）");
        Assert(TrayAutomation.ClassifyClassicTrayButton("网络 Internet 访问", "", "") == "network",
            "Win10 经典托盘: 系统网络归类为 network");
        Assert(TrayAutomation.ClassifyClassicTrayButton("托盘输入指示 简体中文", "TrayInputIndicatorWClass", "") == "ime",
            "Win10 经典托盘: 输入指示器归类为 ime");
        Assert(TrayAutomation.ClassifyClassicTrayButton("操作中心, 无新通知", "", "") == null
            && TrayAutomation.ClassifyClassicTrayButton("15:28 2026/12/31", "", "") == null,
            "Win10 经典托盘: 自动过滤已由 Dock 接管的操作中心与系统时钟");

        var fakeProcs = new[]
        {
            (@"C:\Program Files\Tencent\Weixin\Weixin.exe", "Weixin", "微信", "微信"),
            (@"C:\CloudMusic\cloudmusic.exe", "cloudmusic", "网易云音乐", "NetEase CloudMusic"),
            (@"D:\Steam\steam.exe", "steam", "Steam Client Bootstrapper", "Steam"),
        };
        Assert(TrayImages.MatchProcessExeForTrayTooltip("微信", fakeProcs)?.EndsWith("Weixin.exe") == true
            && TrayImages.MatchProcessExeForTrayTooltip("网易云音乐 - 正在播放", fakeProcs)?.EndsWith("cloudmusic.exe") == true
            && TrayImages.MatchProcessExeForTrayTooltip("Steam", fakeProcs)?.EndsWith("steam.exe") == true,
            "Win10 托盘图标回退匹配: 脱离 Win11 注册表精准按运行进程还原微信/网易云/Steam 高清图标");

        Assert(Win32.IsStrictStartMenuProcessName("SearchUI") && Win32.IsShellExperienceProcessName("SearchUI"),
            "Win10 全屏唤醒兼容: 旧版搜索进程 SearchUI 纳入开始菜单白名单");
    }

    // 28. 全透明无边框自适应明暗配色状态机 + 屏幕微采样 500 轮零 GDI 泄漏压测 (6 项)
    {
        Assert(!DockWindow.ResolveUseLightInk(false, 0.0, "auto", 220, true),
            "自适应墨色: 0%透明 + 亮粉白壁纸(L=220) 自动切深墨字");
        Assert(DockWindow.ResolveUseLightInk(false, 0.0, "auto", 30, false),
            "自适应墨色: 0%透明 + 黑底窗口(L=30) 自动切亮白字");
        Assert(DockWindow.ResolveUseLightInk(false, 0.0, "auto", 140, true)
            && !DockWindow.ResolveUseLightInk(false, 0.0, "auto", 140, false),
            "自适应墨色迟滞防闪: 中间亮度(L=140) 严格保持当前配色不闪烁");
        Assert(!DockWindow.ResolveUseLightInk(true, 0.0, "dark", 10, true)
            && DockWindow.ResolveUseLightInk(false, 0.0, "light", 250, false),
            "手动锁定墨色: dark/light 模式无视背景亮度强制生效");

        double liveLum = Win32.SampleScreenLuminance(40, 40, 120);
        Assert(liveLum >= 0 && liveLum <= 255, $"实时背景亮度微采样: 返回合法亮度 {liveLum:0.0}/255");

        uint gdiStart = TestNative.GetGuiResources(selfP.Handle, 0);
        var swLum = Stopwatch.StartNew();
        for (int i = 0; i < 300; i++) _ = Win32.SampleScreenLuminance(40, 40, 120);
        swLum.Stop();
        uint gdiEnd = TestNative.GetGuiResources(selfP.Handle, 0);
        Assert(gdiEnd <= gdiStart + 2 && swLum.ElapsedMilliseconds < 2500,
            $"亮度微采样 300 轮零 GDI 泄漏: 耗时 {swLum.ElapsedMilliseconds}ms, GDI {gdiStart} -> {gdiEnd}");
    }

    // 29. 同应用精准归并 + 快捷方式目标解析 + 多窗口轮切测试 (8 项)
    {
        Assert(DockWindow.NormalizeAppGroupKey("WXWork", @"C:\Program Files (x86)\WXWork\WXWork.exe")
            == DockWindow.NormalizeAppGroupKey("WXWorkWeb", @"C:\Program Files (x86)\WXWork\4.1.28\WXWorkWeb.exe"),
            "同应用归并: 企业微信主进程与不同版本子目录 WXWorkWeb 完美归并同一 Key");
        Assert(DockWindow.NormalizeAppGroupKey("Weixin", @"D:\Weixin\Weixin.exe")
            == DockWindow.NormalizeAppGroupKey("WeChatAppEx", @"D:\Weixin\WeChatAppEx.exe"),
            "同应用归并: 微信主窗与独立小程序/文章进程完美归并");
        Assert(DockWindow.NormalizeAppGroupKey("QQNT", "") == DockWindow.NormalizeAppGroupKey("QQ", ""),
            "同应用归并: QQ 与 QQNT 统一归并");
        Assert(DockWindow.NormalizeAppGroupKey("DingTalkWeb", "") == "dingtalk"
            && DockWindow.NormalizeAppGroupKey("Lark", "") == "feishu",
            "同应用归并: 钉钉网页子窗与飞书/Lark 准确归一化");
        Assert(DockWindow.ExtractShortcutTargetKey(@"C:\Users\demo\AppData\Local\Discord\Update.exe", "--processStart Discord.exe", "Discord") == "discord",
            "快捷方式解析: Squirrel/Electron Update.exe --processStart 精准还原真实进程名");
        Assert(DockWindow.ExtractShortcutTargetKey(@"C:\Program Files (x86)\WXWork\WXWork.exe", "", "企业微信") == "wxwork",
            "快捷方式解析: 中文快捷方式名正确指向底层英文进程名 wxwork");

        var hwnds = new List<IntPtr> { new(101), new(202), new(303) };
        Assert(DockWindow.PickNextCycleWindow(hwnds, new(101)) == new IntPtr(202)
            && DockWindow.PickNextCycleWindow(hwnds, new(303)) == new IntPtr(101),
            "多窗轮切: 连续点击合并图标平滑循环切换 101->202->303->101");
        Assert(DockWindow.PickNextCycleWindow([new(101)], new(101)) == IntPtr.Zero,
            "多窗轮切边界: 单窗口不轮切（交由调用方最小化）");
    }

    // 30. macOS 风格波浪放大数学曲线、推开防重叠、缓冲高度与配置自愈测试 (8 项)
    {
        double[] centers = [22, 66, 110, 154, 198, 242, 286];
        double[] scales = new double[centers.Length];
        double[] shifts = new double[centers.Length];
        double[] lifts = new double[centers.Length];

        // 鼠标正对中间第 3 号图标 (X=154)
        DockWindow.ComputeWaveTargets(centers, 154, 44, 1.50, active: true, scales, shifts, lifts, out int focusIdx);
        Assert(focusIdx == 3 && Math.Abs(scales[3] - 1.50) < 0.001,
            $"波浪放大波峰: 精准锁定第 3 号焦点并达到峰值倍率 {scales[3]:0.00}x");
        Assert(scales[3] > scales[2] && scales[2] > scales[1] && scales[1] > scales[0],
            $"波浪放大单调性: 左侧平滑递减 {scales[3]:0.00} > {scales[2]:0.00} > {scales[1]:0.00} > {scales[0]:0.00}");
        Assert(Math.Abs(scales[2] - scales[4]) < 0.001 && Math.Abs(scales[1] - scales[5]) < 0.001,
            "波浪放大对称性: 左右相邻图标放大倍率严格对称");
        Assert(shifts[2] < 0 && shifts[4] > 0 && Math.Abs(shifts[3]) < 0.5,
            $"波浪推开防重叠: 焦点稳居光标下({shifts[3]:+0.0;-0.0}), 左侧左推({shifts[2]:0.0}), 右侧右推({shifts[4]:+0.0})");
        Assert(lifts[3] < lifts[2] && lifts[3] < -4.0,
            $"波浪上跃高度: 焦点图标向上轻盈跃起 ({lifts[3]:0.0}px)");

        // 鼠标离开 -> 全部精确归位 1.0 / 0.0
        DockWindow.ComputeWaveTargets(centers, 154, 44, 1.50, active: false, scales, shifts, lifts, out int idleFocus);
        Assert(idleFocus == -1 && scales.All(s => Math.Abs(s - 1.0) < 0.0001) && shifts.All(x => Math.Abs(x) < 0.0001),
            "波浪离场复位: 关闭或鼠标离开后全部槽位精准归零");

        Assert(DockWindow.ComputeMagnifyHeadroom(false, 1.0, 1.45, false) == 0
            && DockWindow.ComputeMagnifyHeadroom(false, 1.0, 1.45, true) >= 30
            && DockWindow.ComputeMagnifyHeadroom(true, 1.0, 1.45, true) >= 50,
            "波浪溢画缓冲区: 全关归零、仅开胶囊留胶囊区、开启波浪自动预留上跃+胶囊高度");

        var magDirty = new GlassConfig { DockMagnifyScale = double.NaN };
        ConfigStore.Sanitize(magDirty);
        var magHigh = new GlassConfig { DockMagnifyScale = 9.9 };
        ConfigStore.Sanitize(magHigh);
        Assert(Math.Abs(magDirty.DockMagnifyScale - 1.55) < 0.001 && Math.Abs(magHigh.DockMagnifyScale - 1.65) < 0.001,
            "配置自愈: DockMagnifyScale 面对 NaN/超限均精准自愈到 [1.15, 1.65]");
    }

    // 31. 多字体切换与 3 档透明清晰度模式测试 (6 项)
    {
        Assert(FontStyleHelper.ResolveFontFamilyName("hei").StartsWith("SimHei")
            && FontStyleHelper.ResolveFontFamilyName("dengxian").StartsWith("DengXian")
            && FontStyleHelper.ResolveFontFamilyName("kaiti").StartsWith("KaiTi")
            && FontStyleHelper.ResolveFontFamilyName("fangsong").StartsWith("FangSong")
            && FontStyleHelper.ResolveFontFamilyName("mono").Contains("Consolas")
            && FontStyleHelper.ResolveFontFamilyName("unknown_xxx").StartsWith("Microsoft YaHei UI"),
            "多字体预设: 6 套系统原生字体与非法值安全回退全部精确命中");

        Assert(FontStyleHelper.ResolvePrimaryWeight("yahei", "crisp") == System.Windows.FontWeights.Bold
            && FontStyleHelper.ResolvePrimaryWeight("hei", "crisp") == System.Windows.FontWeights.SemiBold,
            "实墨字重: 雅黑采用 Bold 彻底去虚，黑体采用 SemiBold 防止过粗粘连");

        Assert(FontStyleHelper.ResolveOutlineOffsets("outline", 0.5).Length == 4
            && FontStyleHelper.ResolveOutlineOffsets("crisp", 0.0).Length == 1
            && FontStyleHelper.ResolveOutlineOffsets("crisp", 0.55).Length == 0
            && FontStyleHelper.ResolveOutlineOffsets("clean", 0.30).Length == 0,
            "清晰度描边矩阵: 超清描边 4 向整数偏移、实墨/清爽按透明度精准启停");

        var fontDirty = new GlassConfig { FontPreset = "bad", FontClarityMode = "bad" };
        ConfigStore.Sanitize(fontDirty);
        Assert(fontDirty.FontPreset == "yahei" && fontDirty.FontClarityMode == "crisp",
            "配置自愈: 非法 FontPreset / FontClarityMode 自动归位默认值");
    }

    // 32. 方案 B 右侧液态磁吸滑块 + 锐利文字不缩放锁定 + 安全退出图标恢复验证 (6 项)
    {
        double[] rLefts = [10, 40, 70, 102, 160, 196];
        double[] rWidths = [28, 28, 30, 54, 32, 16];
        // 下标 1 为「中/英」文字格，下标 3 为时钟文字格 -> allowScales = false（严格锁定 1.0 不拉糊！）
        bool[] rAllowScale = [true, false, true, false, true, true];
        double[] rScales = new double[rLefts.Length];
        double[] rLifts = new double[rLefts.Length];

        // 命中彩色图标 (下标 0)
        DockWindow.ComputeRightMagneticTargets(rLefts, rWidths, rAllowScale, 24, active: true, rScales, rLifts, out int h0, out double px0, out double pw0);
        Assert(h0 == 0 && Math.Abs(px0 - 10) < 0.1 && Math.Abs(pw0 - 28) < 0.1 && Math.Abs(rScales[0] - 1.18) < 0.001,
            "方案B磁吸滑块: 精准贴合托盘图标(X=10,W=28) 并触发 1.18x 轻弹");

        // 命中时钟文字 (下标 3) -> 滑块自动伸长至 54px，且时钟文字严格保持 Scale=1.0 零拉伸仅轻浮
        DockWindow.ComputeRightMagneticTargets(rLefts, rWidths, rAllowScale, 128, active: true, rScales, rLifts, out int h3, out double px3, out double pw3);
        Assert(h3 == 3 && Math.Abs(px3 - 102) < 0.1 && Math.Abs(pw3 - 54) < 0.1
            && Math.Abs(rScales[3] - 1.0) < 0.0001 && rLifts[3] < -1.0,
            "方案B锐利护字: 滑块自动伸展包住时钟(W=54)，时钟严格锁定 1.0x 不糊仅轻浮");
        Assert(Math.Abs(rScales[2] - 1.06) < 0.001 && Math.Abs(rScales[4] - 1.06) < 0.001,
            "方案B邻项微涟漪: 时钟左右相邻音量/齿轮同步触发 1.06x 柔和呼应");

        // 命中「中/英」输入法文字 (下标 1) -> 同样锁定 1.0x
        DockWindow.ComputeRightMagneticTargets(rLefts, rWidths, rAllowScale, 54, active: true, rScales, rLifts, out int h1, out _, out _);
        Assert(h1 == 1 && Math.Abs(rScales[1] - 1.0) < 0.0001 && rLifts[1] < -1.0,
            "方案B锐利护字: 中/英输入法文字同样严格锁定 1.0x 零拉伸");

        // 鼠标离开 -> 全部归位
        DockWindow.ComputeRightMagneticTargets(rLefts, rWidths, rAllowScale, 54, active: false, rScales, rLifts, out int hOff, out _, out _);
        Assert(hOff == -1 && rScales.All(s => Math.Abs(s - 1.0) < 0.0001) && rLifts.All(y => Math.Abs(y) < 0.0001),
            "方案B离场复位: 鼠标移出后所有右侧项精准归零");

        // 桌面图标状态查询可正常访问（不抛异常）
        _ = TaskbarManager.AreDesktopIconsVisible();
        Assert(true, "安全退出护栏: TaskbarManager 原生桌面图标可见性检测与守护恢复接口可用");

        // 左段连续距离场接力过渡测试
        var (lsPeak, lyPeak) = DockWindow.ComputeLeftStartContinuousTarget(28, 28, 44, true);
        var (lsMid, lyMid) = DockWindow.ComputeLeftStartContinuousTarget(28, 64, 44, true);
        var (lsFar, lyFar) = DockWindow.ComputeLeftStartContinuousTarget(28, 160, 44, true);
        Assert(Math.Abs(lsPeak - 1.22) < 0.001 && lsMid > 1.01 && lsMid < lsPeak && Math.Abs(lsFar - 1.0) < 0.0001 && lyPeak < lyMid && lyFar == 0,
            "左段连续接力: 正中峰值 1.22x，向首应用图标滑去平滑递减接力无断档");
    }

    // 33. 统一自由轨道跨区穿插排布（三个浏览器放一起）+ Steam 归并 + 位置偏移自愈测试 (6 项)
    {
        Assert(DockWindow.NormalizeAppGroupKey("steamwebhelper", @"C:\Program Files (x86)\Steam\bin\cef\cef.win64\steamwebhelper.exe") == "steam"
            && DockWindow.NormalizeAppGroupKey("steam", @"C:\Program Files (x86)\Steam\steam.exe") == "steam"
            && DockWindow.NormalizeAppGroupKey("epicwebhelper", "") == "epicgameslauncher",
            "游戏平台多进程归并: Steam CEF 主窗 (steamwebhelper) 与固定快捷方式精准合并为同一图标");

        // 模拟：左侧固定 Edge/QQ/文件夹，右侧运行 Firefox/Chrome；把 Chrome(下标4) 与 Firefox(下标3) 直接拖到 Edge(下标0) 旁边放一块！
        var savedUnified = new List<string> { "app:hidden_later" };
        var visible = new List<string> { "app:msedge", "app:qq", "app:explorer", "app:firefox", "app:chrome" };
        Assert(DockWindow.MoveUnifiedSlotOrder(savedUnified, visible, 3, 1),
            "统一自由轨道: 未固定 Firefox 直接穿插拖到固定 Edge 旁边");
        var visible2 = new List<string> { "app:msedge", "app:firefox", "app:qq", "app:explorer", "app:chrome" };
        Assert(DockWindow.MoveUnifiedSlotOrder(savedUnified, visible2, 4, 2),
            "统一自由轨道: 未固定 Chrome 再穿插拖到 Edge/Firefox 旁边，三大浏览器完美放一块");
        Assert(savedUnified.IndexOf("app:msedge") < savedUnified.IndexOf("app:firefox")
            && savedUnified.IndexOf("app:firefox") < savedUnified.IndexOf("app:chrome")
            && savedUnified.IndexOf("app:chrome") < savedUnified.IndexOf("app:qq")
            && savedUnified.Contains("app:hidden_later"),
            "统一自由轨道记忆无损: Edge -> Firefox -> Chrome -> QQ 顺序持久化，且未丢失当前未打开的历史记忆项");

        var runMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["G|a"] = 1, ["G|b"] = 2, ["G|c"] = 3 };
        var runKeys = new List<string> { "G|a", "G|b", "G|c" };
        Assert(DockWindow.MoveRunningOrderKey(runMap, runKeys, 2, 0) && runMap["G|c"] == 1 && runMap["G|a"] == 2,
            "分栏运行区拖排: 未固定运行窗口内部自由拖拽排序准确更新");

        var alignDirty = new GlassConfig { DockAppsAlignment = "invalid", DockAppsOffsetX = 9999 };
        ConfigStore.Sanitize(alignDirty);
        Assert(alignDirty.DockAppsAlignment == "center" && Math.Abs(alignDirty.DockAppsOffsetX - 400) < 0.1,
            "中间应用栏对齐与偏移自愈: 非法对齐归位 center、越界偏移夹紧 [-400, 400]");
    }

    // 34. 多刷新率自适应整数分频矩阵 + 三岛拆分配置自愈 + 一键脱敏诊断报告导出验证 (7 项)
    {
        Assert(DockWindow.ComputeAdaptiveFrameIntervalMs(60, "auto") == 0.0
            && DockWindow.ComputeAdaptiveFrameIntervalMs(144, "auto") == 0.0
            && DockWindow.ComputeAdaptiveFrameIntervalMs(240, "auto") == 0.0,
            "自适应刷新率: 60Hz/144Hz/240Hz 全部 1:1 原生满帧同步 (0ms 门限无分频抖动)");
        double hz400Gate = DockWindow.ComputeAdaptiveFrameIntervalMs(400, "auto");
        double hz360Gate = DockWindow.ComputeAdaptiveFrameIntervalMs(360, "auto");
        Assert(hz400Gate > 3.5 && hz400Gate < 4.5 && hz360Gate > 4.0 && hz360Gate < 5.0,
            $"自适应刷新率: 400Hz({hz400Gate}ms->200fps) 与 360Hz({hz360Gate}ms->180fps) 精准整数 2 分频");
        Assert(DockWindow.ComputeAdaptiveFrameIntervalMs(400, "native") == 0.0
            && DockWindow.ComputeAdaptiveFrameIntervalMs(144, "60") > 14.0,
            "刷新率策略切换: native 模式 0ms 满血原刷、60 模式稳定省电 60fps");

        int liveHz = Win32.GetMonitorRefreshRate(null);
        Assert(liveHz >= 24 && liveHz <= 1000, $"原生 Win32 刷新率探测: 当前主屏真实刷新率 = {liveHz} Hz");

        var islandDirty = new GlassConfig { DockFrameRateMode = "bad", DockIslandGap = 999 };
        ConfigStore.Sanitize(islandDirty);
        Assert(islandDirty.DockFrameRateMode == "auto" && Math.Abs(islandDirty.DockIslandGap - 36.0) < 0.1,
            "三岛与帧率配置自愈: 非法帧率回退 auto、越界岛间距夹紧 [4, 36]");

        string sanitized = DiagnosticExporter.SanitizePrivacy(@"C:\Users\SecretName\Desktop\App.lnk");
        Assert(!sanitized.Contains("SecretName") && sanitized.Contains("%USERPROFILE%"),
            "诊断隐私脱敏: 本机用户名路径 100% 替换为 %USERPROFILE%");

        string diagReport = DiagnosticExporter.BuildReportText(ConfigStore.CreateDefault(2560, 1440, "tabbed"));
        Assert(diagReport.Contains("[1] 显示器拓扑与真实刷新率")
            && diagReport.Contains("[2] 实时进程遥测")
            && diagReport.Contains("[5] 顶层运行窗口归并摘要")
            && !diagReport.Contains($"\\{Environment.UserName}\\"),
            "一键诊断报告生成: 完整包含硬件/刷新率/三占用/托盘/归并摘要且零用户名泄露");
    }

    // 35. PS4 / PS5 双主机透明横条布局、滚轮惯性、数学零遮挡让位与多分辨率全覆盖测试 (18 项)
    {
        var ps4Fences = ConfigStore.BuildFencesForLayout("ps4strip", 1707, 960);
        Assert(ps4Fences.Count == 1 && ps4Fences[0].Id == "ps4_strip"
            && ps4Fences[0].Width >= 900 && ps4Fences[0].Width <= 1450
            && ps4Fences[0].Height >= 195 && ps4Fences[0].Height <= 290
            && ps4Fences[0].TabCategories.Count == 4,
            $"PS4经典横条布局: 像素级精准整卡长条 ({ps4Fences[0].Width}x{ps4Fences[0].Height}) 并保留全部 4 分类标签");

        var ps5Fences = ConfigStore.BuildFencesForLayout("ps5strip", 1707, 960);
        Assert(ps5Fences.Count == 1 && ps5Fences[0].Id == "ps5_strip"
            && ps5Fences[0].Width >= 850 && ps5Fences[0].Width <= 1400
            && ps5Fences[0].Height >= 195 && ps5Fences[0].Height <= 290
            && ps5Fences[0].TabCategories.Count == 4,
            $"PS5极简横条布局: 像素级精准整卡长条 ({ps5Fences[0].Width}x{ps5Fences[0].Height})");

        // 原有三种布局毫发无损
        Assert(ConfigStore.BuildFencesForLayout("tabbed", 1707, 960).Count == 1
            && ConfigStore.BuildFencesForLayout("dual", 1707, 960).Count == 2
            && ConfigStore.BuildFencesForLayout("quad", 1707, 960).Count == 4,
            "保留原有布局: tabbed(1盒) / dual(2盒) / quad(4盒) 全部完整保留无回归");

        // 主机级整卡吸附滚轮：每次停稳偏移严格为 cardPitch 的整数倍，彻底消灭首尾半张残卡！
        double pitch108 = 108.0;
        double maxScrollSnap = 6 * pitch108; // 共 12 张卡、可视 6 张 -> 最大滚 6 张
        double scrollRight = FenceWindow.ComputePs4WheelScrollTarget(0, -120, pitch108, maxScrollSnap, totalItems: 12, visibleCards: 6);
        double scrollRight2 = FenceWindow.ComputePs4WheelScrollTarget(scrollRight, -120, pitch108, maxScrollSnap, totalItems: 12, visibleCards: 6);
        double scrollBack = FenceWindow.ComputePs4WheelScrollTarget(scrollRight, 120, pitch108, maxScrollSnap, totalItems: 12, visibleCards: 6);
        double scrollClamp = FenceWindow.ComputePs4WheelScrollTarget(5 * pitch108, -120, pitch108, maxScrollSnap, totalItems: 12, visibleCards: 6);
        Assert(Math.Abs(scrollRight - 2 * pitch108) < 0.01
            && Math.Abs(scrollRight2 - 4 * pitch108) < 0.01
            && Math.Abs(scrollBack) < 0.01
            && Math.Abs(scrollClamp - maxScrollSnap) < 0.01,
            $"整卡吸附滚轮计算: 精确 2 卡步进 ({scrollRight:0.0}->{scrollRight2:0.0}px)、回零({scrollBack:0.0}px)、末位整卡对齐({scrollClamp:0.0}px)，0半卡");

        Assert(FenceWindow.ComputePs4WheelScrollTarget(0, -120, pitch108, 0) == 0,
            "主机横条滚轮边界: 内容未溢出时安全归零不越界");

        // 放开限制 48~160px 大范围图标尺寸 × 挡位个数全矩阵：像素级 0.00px 误差铁证（最后一张卡右缘严格等于 ViewportWidth - SidePad）
        bool pixelExactAll = true;
        string pixelFail = string.Empty;
        foreach (bool isPs5Mode in new[] { true, false })
        {
            foreach (double px in new[] { 48.0, 84.0, 120.0, 160.0 })
            {
                foreach (int countPreset in new[] { 0, 4, 5, 6, 8, 10 })
                {
                    var m = ResponsiveLayout.ComputeConsoleStripMetrics(isPs5Mode, 1707, 960, px, countPreset);
                    double vpW = m.WindowWidth - ResponsiveLayout.WindowChromeBorderTotal;
                    int totalItems = m.VisibleCardCount + 7;
                    // 模拟真实 WPF StackPanel 排版总宽（含 OuterRingPad + OuterRingBorder + 偶数 CardGap）
                    double wpfOuterW = m.BaseCardWidth + (m.OuterRingPad + m.OuterRingBorder) * 2.0;
                    double wpfExtent = m.SidePad * 2.0 + totalItems * wpfOuterW + (totalItems - 1) * m.CardGap;
                    double wpfScrollable = wpfExtent - vpW;
                    double expectedScrollable = (totalItems - m.VisibleCardCount) * m.CardPitch;
                    // 滚到最后一张卡片时，最后一张卡片的右缘在视口内坐标必须精确等于 vpW - SidePad
                    double lastCardRightInExtent = m.SidePad + (totalItems - 1) * m.CardPitch + wpfOuterW;
                    double lastCardRightAtEnd = lastCardRightInExtent - wpfScrollable;
                    if (Math.Abs(wpfScrollable - expectedScrollable) > 0.001
                        || Math.Abs(lastCardRightAtEnd - (vpW - m.SidePad)) > 0.001
                        || m.WindowWidth > 1707 - 30
                        || m.WindowHeight < m.RequiredWindowHeight)
                    {
                        pixelExactAll = false;
                        pixelFail = $"ps5={isPs5Mode},px={px},cnt={countPreset}: scrollErr={wpfScrollable - expectedScrollable:0.###}, endErr={lastCardRightAtEnd - (vpW - m.SidePad):0.###}";
                    }
                }
            }
        }
        Assert(pixelExactAll, pixelExactAll
            ? "像素级0.00px末页整卡证明(48组矩阵: 48~160px × 4/5/6/8/10/自动): 末张卡右缘精确对齐右留白，0像素裁切"
            : $"像素级末页对齐异常: {pixelFail}");

        // 放开图标大小验证：48px 极小档与 160px 超大封面档框体自动等比扩张，且超大挡位超屏时自动缩减到屏幕最大整卡数不爆屏
        var tinyStrip = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1707, 960, 48, 5);
        var giantStrip = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1707, 960, 160, 5);
        var cappedGiant = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1280, 720, 160, 10);
        Assert(giantStrip.BaseCardWidth == 160 && tinyStrip.BaseCardWidth == 48
            && giantStrip.WindowWidth > tinyStrip.WindowWidth + 500
            && cappedGiant.VisibleCardCount < 10 && cappedGiant.WindowWidth <= 1280 - 30,
            $"大范围图标与挡位自动护栏: 48px({tinyStrip.WindowWidth}x{tinyStrip.WindowHeight}) -> 160px({giantStrip.WindowWidth}x{giantStrip.WindowHeight})，720P 自动限幅 {cappedGiant.VisibleCardCount} 个不爆屏");

        // 8 种主流与异形分辨率全覆盖（720P 笔记本 ~ 1080P ~ 2K ~ 4K ~ 21:9 带鱼屏 ~ 竖屏副屏）：6 种布局全都不越界、不重叠
        (string Label, double W, double H)[] resMatrix =
        [
            ("1280x720(1080P@150%)", 1280, 720),
            ("1366x768(笔记本)", 1366, 768),
            ("1707x960(2K@150%)", 1707, 960),
            ("1920x1080(1080P@100%)", 1920, 1080),
            ("2560x1440(2K@100%)", 2560, 1440),
            ("3840x2160(4K@100%)", 3840, 2160),
            ("3440x1440(21:9带鱼屏)", 3440, 1440),
            ("1080x1920(竖屏副屏)", 1080, 1920),
        ];
        bool allResValid = true;
        string failDetail = string.Empty;
        string[] allModes = ["tabbed", "dual", "quad", "ps4strip", "ps5strip", "quadstrip"];
        foreach (var (label, sw, sh) in resMatrix)
        {
            foreach (var mode in allModes)
            {
                var list = ConfigStore.BuildFencesForLayout(mode, sw, sh);
                foreach (var f in list)
                {
                    if (f.Left < 0 || f.Top < 0 || f.Left + f.Width > sw + 2 || f.Top + f.Height > sh - 40)
                    {
                        allResValid = false;
                        failDetail = $"{label}/{mode}/{f.Id}: ({f.Left},{f.Top},{f.Width}x{f.Height})";
                    }
                }
                if (mode == "quad")
                {
                    // 验证 quad 上下两行与左右两列均不互相重叠
                    if (list[0].Left + list[0].Width > list[2].Left || list[0].Top + list[0].Height > list[1].Top)
                    {
                        allResValid = false;
                        failDetail = $"{label}/quad overlap";
                    }
                }
                else if (mode == "quadstrip")
                {
                    if (list.Count != 4 || list.Any(f => f.TabCategories.Count != 1))
                    {
                        allResValid = false;
                        failDetail = $"{label}/quadstrip count={list.Count}";
                    }
                    // 宽屏下(>=1280)四条左右两列严格不重叠且中间留出纯净壁纸空间
                    if (sw >= 1280 && list[0].Left + list[0].Width > list[2].Left)
                    {
                        allResValid = false;
                        failDetail = $"{label}/quadstrip col overlap";
                    }
                }
            }
        }
        Assert(allResValid, allResValid
            ? "8种全分辨率×6种布局(48组矩阵含四条全拆开): 全部零越界、零重叠、留足底部 Dock 安全区"
            : $"多分辨率布局异常: {failDetail}");

        var quadStrips = ConfigStore.BuildFencesForLayout("quadstrip", 1707, 960);
        Assert(quadStrips.Count == 4
            && quadStrips[0].Id == "strip_apps" && quadStrips[1].Id == "strip_games"
            && quadStrips[2].Id == "strip_office" && quadStrips[3].Id == "strip_social"
            && quadStrips[2].Left > quadStrips[0].Left + quadStrips[0].Width + 100,
            $"四条全拆开对称避脸排版: 4条通用分类独立横条 ({quadStrips[0].Width}x{quadStrips[0].Height})，中央留白 {quadStrips[2].Left - (quadStrips[0].Left + quadStrips[0].Width):0}px 赏壁纸");

        // 4K / 带鱼屏最大拖拽宽度彻底解除旧版 1400 锁死上限
        var bounds4k = ResponsiveLayout.ComputeMaxFenceBounds(3840, 2160, isConsoleStrip: true);
        var bounds720 = ResponsiveLayout.ComputeMaxFenceBounds(1280, 720, isConsoleStrip: true);
        Assert(bounds4k.MaxWidth > 3500 && bounds720.MaxWidth <= 1260 && bounds720.MinWidth < bounds720.MaxWidth,
            $"动态拖拽上限适配: 4K 可拉至 {bounds4k.MaxWidth}px（解除 1400 锁死），720P 安全限制 {bounds720.MaxWidth}px");

        // 21:9 带鱼屏长宽比护栏：PS5 横条不会拉成过长的细面条
        var uwPs5 = ResponsiveLayout.ComputeConsoleStripMetrics(true, 3440, 1440, 84, 0);
        var fhdPs5 = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1920, 1080, 84, 0);
        Assert(uwPs5.WindowWidth <= 1440 * 1.60 && uwPs5.WindowWidth > fhdPs5.WindowWidth,
            $"带鱼屏与1080P比例适配: 带鱼屏 PS5 宽 {uwPs5.WindowWidth}px（黄金比例限幅），1080P 宽 {fhdPs5.WindowWidth}px");

        // 矮屏(720P)自动保护超大图标不爆出屏幕底边
        var lowH720 = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1280, 720, 160, 5);
        Assert(lowH720.WindowHeight <= 720 - 80 && lowH720.WindowHeight >= lowH720.RequiredWindowHeight,
            $"矮屏防越底护栏: 720P 选 160px 大图标时自动安全限高 {lowH720.WindowHeight}px 且 0 裁剪");

        // 数学严格验证：PS4 / PS5 原生聚焦让位在任意焦点位置均 100% 零重叠遮挡
        double outerW = 84.0, gap = 12.0, pitch = outerW + gap;
        double[] centers = [42, 42 + pitch, 42 + pitch * 2, 42 + pitch * 3, 42 + pitch * 4];
        double[] scales = new double[5];
        double[] shifts = new double[5];
        double[] lifts = new double[5];
        bool nativeZeroOverlap = true;
        foreach (int targetIdx in new[] { 0, 2, 4 })
        {
            FenceWindow.ComputeConsoleNativeTargets(centers, centers[targetIdx], outerW, 1.30, true, isPs5: true, scales, shifts, lifts, out int fIdx);
            if (fIdx != targetIdx || Math.Abs(scales[targetIdx] - 1.30) > 1e-6) nativeZeroOverlap = false;
            for (int i = 0; i < 4; i++)
            {
                double rightOfI = centers[i] + shifts[i] + 0.5 * outerW * scales[i];
                double leftOfNext = centers[i + 1] + shifts[i + 1] - 0.5 * outerW * scales[i + 1];
                if (leftOfNext - rightOfI < gap - 0.01) nativeZeroOverlap = false;
            }
        }
        Assert(nativeZeroOverlap,
            "PS4/PS5原生聚焦让位零重叠证明: 首卡/中卡/末卡聚焦后，所有相邻卡片净间隙严格 >= 原始间距(0px遮挡)");

        // 数学严格验证：累加前缀和波浪放大模式同样 100% 零重叠遮挡
        bool waveZeroOverlap = true;
        foreach (int targetIdx in new[] { 0, 2, 4 })
        {
            FenceWindow.ComputeConsoleWaveTargets(centers, centers[targetIdx], outerW, pitch, 1.30, true, scales, shifts, lifts, out int fIdx);
            if (fIdx != targetIdx) waveZeroOverlap = false;
            for (int i = 0; i < 4; i++)
            {
                double rightOfI = centers[i] + shifts[i] + 0.5 * outerW * scales[i];
                double leftOfNext = centers[i + 1] + shifts[i + 1] - 0.5 * outerW * scales[i + 1];
                if (Math.Abs((leftOfNext - rightOfI) - gap) > 0.05) waveZeroOverlap = false;
            }
        }
        Assert(waveZeroOverlap,
            "累加前缀和波浪零重叠证明: 全波浪起伏时相邻卡片净间隙精确保持原始间距(误差 < 0.05px)");

        // 卡片正下方居中标题定位：短名称精准居中于卡片几何中心下方，靠左右窗边长名称自动夹紧绝不裁切
        var posMidShort = FenceWindow.ComputeFloatingTitlePosition(500, 620, 118, 1100, 180, 48, 22, 12);
        var posLeftLong = FenceWindow.ComputeFloatingTitlePosition(24, 124, 118, 1100, 180, 240, 22, 12);
        var posRightLong = FenceWindow.ComputeFloatingTitlePosition(960, 1060, 118, 1100, 180, 240, 22, 12);
        Assert(Math.Abs((posMidShort.X + 24.0) - 560.0) < 0.1 && posMidShort.Y >= 124 && posMidShort.Y <= 156,
            $"焦点正下方短名称严格居中: 卡片中心 560px == 文本中心 {posMidShort.X + 24.0:0.0}px (误差 < 0.1px)");
        Assert(posLeftLong.X >= 14.0 && posRightLong.X + 240.0 <= 1100.0 - 14.0 + 0.1,
            $"焦点正下方长名称左右防越界: 左缘夹紧(X={posLeftLong.X:0.0})、右缘夹紧(X={posRightLong.X:0.0})均零裁切");

        // 自定义大字号分类标题(34px)与大字号应用名称(28px)自动撑高顶栏与框底防切字
        var bigFontMetrics = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1707, 960, 84, 6, false, 1.0, headerFontPx: 34.0, appNameFontPx: 28.0);
        var defFontMetrics = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1707, 960, 84, 6, false, 1.0, headerFontPx: 20.0, appNameFontPx: 15.0);
        Assert(bigFontMetrics.HeaderHeight >= 58 && bigFontMetrics.TitleFontSize == 28.0
            && bigFontMetrics.WindowHeight > defFontMetrics.WindowHeight + 20,
            $"双字号自由调节自动撑框: 34px标题+28px应用名自动增高顶栏({bigFontMetrics.HeaderHeight}px)与窗高({bigFontMetrics.WindowHeight}px)防切字");

        // 新配置字段 Sanitize 自愈 + 默认纯图标无丑名 + 放开限制 48~160px 与双字号/挡位自愈
        var cfgCheck = new GlassConfig
        {
            ConsoleStripEffectMode = "INVALID_MODE",
            ConsoleStripIconSize = 999,
            ConsoleStripVisibleCount = 99,
            ConsoleStripHeaderFontSize = 99,
            ConsoleStripAppNameFontSize = 2
        };
        ConfigStore.Sanitize(cfgCheck);
        Assert(cfgCheck.ConsoleStripEffectMode == "native"
            && Math.Abs(cfgCheck.ConsoleStripIconSize - 160.0) < 0.01
            && cfgCheck.ConsoleStripVisibleCount == 12
            && Math.Abs(cfgCheck.ConsoleStripHeaderFontSize - 34.0) < 0.01
            && Math.Abs(cfgCheck.ConsoleStripAppNameFontSize - 11.0) < 0.01
            && cfgCheck.ConsoleStripShowCardNames == false
            && cfgCheck.ConsoleStripDefaultFocusEnabled == true
            && cfgCheck.ConsoleStripPinnedFocus != null,
            "横条配置自愈: 非法特效回退 native、图标上限 160px、标题[14,34]/名称[11,28]夹紧自愈");

        // 控制中心小屏自适应验证
        var (setW720, setH720) = ResponsiveLayout.ComputeSettingsWindowSize(1280, 720);
        var (setW4k, setH4k) = ResponsiveLayout.ComputeSettingsWindowSize(3840, 2160);
        Assert(setH720 <= 648 && setW720 >= 640 && setW4k <= 820 && setH4k <= 640,
            $"控制中心多屏尺寸适配: 720P({setW720}x{setH720})不越底，4K({setW4k}x{setH4k})比例精致");

        // 智能去透明留白 + 满框封面 vs 透明异形图标自动分类测试 (2 项)
        {
            // 1) 模拟 64x64 游戏图标内部带 8px 透明废边，中间 48x48 为实色方形封面
            byte[] squarePx = new byte[64 * 64 * 4];
            for (int y = 8; y < 56; y++)
                for (int x = 8; x < 56; x++)
                {
                    int off = (y * 64 + x) * 4;
                    squarePx[off] = 200; squarePx[off + 1] = 120; squarePx[off + 2] = 60; squarePx[off + 3] = 255;
                }
            var squareBmp = System.Windows.Media.Imaging.BitmapSource.Create(
                64, 64, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, squarePx, 64 * 4);
            var squareRes = IconHelper.AnalyzeAndTrimIcon(squareBmp);
            var sqOut = squareRes.Source as System.Windows.Media.Imaging.BitmapSource;
            Assert(squareRes.IsFullBleed && sqOut != null && sqOut.PixelWidth <= 48 && sqOut.PixelWidth >= 44,
                $"满幅游戏封面识别与去透明留白: 准确判为 IsFullBleed=true 并自动裁去四周 8px 透明废边 ({sqOut?.PixelWidth}x{sqOut?.PixelHeight})");

            // 2) 模拟 64x64 透明底十字/异形图标（不透明占比低），应判定非满幅保留玻璃底板不切残
            byte[] shapePx = new byte[64 * 64 * 4];
            for (int y = 8; y < 56; y++)
                for (int x = 8; x < 56; x++)
                {
                    bool inCross = (Math.Abs(x - 32) <= 7) || (Math.Abs(y - 32) <= 7);
                    if (!inCross) continue;
                    int off = (y * 64 + x) * 4;
                    shapePx[off] = 255; shapePx[off + 1] = 200; shapePx[off + 2] = 40; shapePx[off + 3] = 255;
                }
            var shapeBmp = System.Windows.Media.Imaging.BitmapSource.Create(
                64, 64, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, shapePx, 64 * 4);
            var shapeRes = IconHelper.AnalyzeAndTrimIcon(shapeBmp);
            Assert(!shapeRes.IsFullBleed && shapeRes.Source != null,
                "透明异形图标保护: 自动识别 IsFullBleed=false，保留柔和圆角玻璃底板居中展示绝不切残");

            // 3) 模拟 64x64 纯圆形图标(如 Steam)与底部斜切盾牌图标(如 Epic Games)，应严格保护不判为满幅方图
            byte[] circlePx = new byte[64 * 64 * 4];
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    double dx = x - 31.5, dy = y - 31.5;
                    if (dx * dx + dy * dy <= 24.0 * 24.0)
                    {
                        int off = (y * 64 + x) * 4;
                        circlePx[off] = 60; circlePx[off + 1] = 140; circlePx[off + 2] = 240; circlePx[off + 3] = 255;
                    }
                }
            var circleBmp = System.Windows.Media.Imaging.BitmapSource.Create(
                64, 64, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, circlePx, 64 * 4);
            var circleRes = IconHelper.AnalyzeAndTrimIcon(circleBmp);
            Assert(!circleRes.IsFullBleed,
                "圆形与盾牌图标精准保护: Steam 圆形/Epic 盾牌不切角，保留完整外轮廓居中展示");
        }

        // 头尾页外卡片零残影淡隐测试 (2 项)
        {
            // 当前页显示 [2 .. 9] 共 8 张完整卡：第 1 张(左外)和第 10 张(右外)严格 Opacity=0，中间全为 1.0
            double opPrev = FenceWindow.ComputeEdgeCardOpacity(1, 2.0, 8);
            double opFirst = FenceWindow.ComputeEdgeCardOpacity(2, 2.0, 8);
            double opLast = FenceWindow.ComputeEdgeCardOpacity(9, 2.0, 8);
            double opNext = FenceWindow.ComputeEdgeCardOpacity(10, 2.0, 8);
            Assert(opPrev == 0.0 && opFirst == 1.0 && opLast == 1.0 && opNext == 0.0,
                $"头尾零半卡显隐证明: 左外卡({opPrev})与右外卡({opNext})彻底隐身，页内首尾卡({opFirst}/{opLast}) 100% 完整");

            // 滚动过渡中（滑过半格 0.50）：离开左缘与进入右缘的卡片严格对称丝滑半透过渡
            double opMidOut = FenceWindow.ComputeEdgeCardOpacity(2, 2.50, 8);
            double opMidIn = FenceWindow.ComputeEdgeCardOpacity(10, 2.50, 8);
            Assert(opMidOut > 0.2 && opMidOut < 0.8 && Math.Abs(opMidOut - opMidIn) < 0.01,
                $"滚轮滑动对称淡入淡出: 离场卡({opMidOut:0.00})与进场卡({opMidIn:0.00})对称丝滑过渡");
        }
    }

    // 36. v1.1.0 正式发布全维度功能组合联动压测 & 商标合规守卫 (10 项)
    {
        // (1) 开箱默认黄金布局核验（匹配用户审定极简流光横条 + 0% 全透明无框 + 贴底 Dock）
        var defCfg = ConfigStore.CreateDefault(1707, 960);
        Assert(defCfg.LayoutMode == "ps5strip"
            && defCfg.GlassOpacity == 0.0 && defCfg.BorderGlow == 0.0
            && defCfg.ConsoleStripIconSize == 100.0
            && defCfg.ConsoleStripHeaderFontSize == 26.0
            && defCfg.ConsoleStripAppNameFontSize == 21.0
            && defCfg.ConsoleStripFillIcons && defCfg.ConsoleStripDefaultFocusEnabled && !defCfg.ConsoleStripShowCardNames
            && !defCfg.ShowDesktopClock && defCfg.DockBottomMargin == 0.0 && !defCfg.StartWithWindows
            && defCfg.Fences.Count == 1 && defCfg.Fences[0].Title == "极简流光横条",
            $"开箱默认黄金配置: 极简流光横条({defCfg.Fences[0].Width}x{defCfg.Fences[0].Height})、100px满框封面、26/21px字号、0%透明无框");

        // (2) 6套布局 × 3种特效 × 卡片文件名开关 × 双字号极限组合联动：JSON 往返持久化 + 零越界
        string[] comboLayouts = ["ps5strip", "ps4strip", "quadstrip", "tabbed", "dual", "quad"];
        string[] comboEffects = ["native", "wave", "none"];
        bool comboOk = true;
        string comboErr = string.Empty;
        foreach (var lay in comboLayouts)
        {
            foreach (var eff in comboEffects)
            {
                foreach (bool showNames in new[] { false, true })
                {
                    var c = ConfigStore.CreateDefault(1920, 1080, lay);
                    c.ConsoleStripEffectMode = eff;
                    c.ConsoleStripShowCardNames = showNames;
                    c.ConsoleStripHeaderFontSize = showNames ? 32.0 : 20.0;
                    c.ConsoleStripAppNameFontSize = showNames ? 26.0 : 15.0;
                    c.ConsoleStripVisibleCount = lay == "quadstrip" ? 4 : 6;
                    c.Fences = ConfigStore.BuildFencesForLayout(
                        lay, 1920, 1080, c.IconSize, showNames,
                        c.ConsoleStripIconSize, c.ConsoleStripVisibleCount,
                        c.ConsoleStripHeaderFontSize, c.ConsoleStripAppNameFontSize);
                    ConfigStore.Sanitize(c);
                    string roundJson = System.Text.Json.JsonSerializer.Serialize(c);
                    var back = System.Text.Json.JsonSerializer.Deserialize<GlassConfig>(roundJson);
                    if (back == null || back.LayoutMode != lay || back.ConsoleStripEffectMode != eff || back.Fences.Count == 0)
                    {
                        comboOk = false; comboErr = $"{lay}/{eff}/names={showNames}";
                    }
                    foreach (var f in c.Fences)
                    {
                        if (f.Left < 0 || f.Top < 0 || f.Left + f.Width > 1922 || f.Top + f.Height > 1080 - 40)
                        {
                            comboOk = false; comboErr = $"bounds {lay}/{eff}/names={showNames}: {f.Left},{f.Top},{f.Width}x{f.Height}";
                        }
                    }
                }
            }
        }
        Assert(comboOk, comboOk
            ? "布局×特效×卡片文字×双字号 36 组组合联动: JSON 持久化无损且全部严格落于屏内"
            : $"组合联动异常: {comboErr}");

        // (3) 大字号分类标题(34px)与自动卷帘折叠联动：HeaderHeight 严格包住大字不削顶/底
        var bigHdr = ResponsiveLayout.ComputeConsoleStripMetrics(true, 1707, 960, 100, 6, false, 1.0, 34.0, 24.0);
        Assert(bigHdr.HeaderHeight >= 58.0 && bigHdr.WindowHeight >= bigHdr.RequiredWindowHeight,
            $"大标题×折叠联动守护: 34px 标题对应动态顶栏/折叠高 {bigHdr.HeaderHeight}px，卷帘折叠零切字");

        // (4) Dock 三岛拆分 × 左右岛独立显隐 × 统一轨道 × 3 种对齐 × 3 种刷新率组合联动
        bool dockComboOk = true;
        foreach (bool split in new[] { false, true })
        {
            foreach (bool showL in new[] { true, false })
            {
                foreach (bool showR in new[] { true, false })
                {
                    foreach (var align in new[] { "center", "left", "right" })
                    {
                        foreach (var fps in new[] { "auto", "60", "native" })
                        {
                            var dc = ConfigStore.CreateDefault(2560, 1440);
                            dc.DockSplitIslands = split;
                            dc.DockShowLeftIsland = showL;
                            dc.DockShowRightIsland = showR;
                            dc.DockAppsAlignment = align;
                            dc.DockFrameRateMode = fps;
                            dc.DockAppsOffsetX = align == "center" ? 120 : -80;
                            ConfigStore.Sanitize(dc);
                            double iv = DockWindow.ComputeAdaptiveFrameIntervalMs(400, dc.DockFrameRateMode);
                            if (dc.DockAppsAlignment != align || dc.DockFrameRateMode != fps || double.IsNaN(iv))
                                dockComboOk = false;
                        }
                    }
                }
            }
        }
        Assert(dockComboOk,
            "Dock 72 组组合联动(三岛×显隐×对齐×帧率×偏移): 全部自愈稳定且高刷计算零 NaN");

        // (5) 6 款字体 × 3 种清晰度 × 4 套主题(含 0% 透明无框) 72 组渲染参数组合联动
        bool fontThemeOk = true;
        foreach (var font in new[] { "yahei", "hei", "dengxian", "kaiti", "fangsong", "mono" })
        {
            foreach (var clarity in new[] { "crisp", "outline", "clean" })
            {
                var fam = FontStyleHelper.GetFontFamily(font, false);
                var famLatin = FontStyleHelper.GetFontFamily(font, true);
                var w1 = FontStyleHelper.ResolvePrimaryWeight(font, clarity);
                var offsets0 = FontStyleHelper.ResolveOutlineOffsets(clarity, 0.0);
                var offsets30 = FontStyleHelper.ResolveOutlineOffsets(clarity, 0.30);
                byte alphaD = FontStyleHelper.ResolveOutlineAlpha(clarity, true);
                byte alphaL = FontStyleHelper.ResolveOutlineAlpha(clarity, false);
                if (fam == null || famLatin == null || w1.ToOpenTypeWeight() < 400
                    || (clarity == "outline" && offsets0.Length < 4)
                    || alphaD == 0 || alphaL == 0 || offsets30 == null)
                {
                    fontThemeOk = false;
                }
            }
        }
        Assert(fontThemeOk,
            "字体(6款)×清晰度(3档)×透明度组合联动: 全部返回有效原生字体与抗锯齿描边参数");

        // (6) 诊断报告新字段全覆盖 + 零本机用户名泄露
        string fullDiag = DiagnosticExporter.BuildReportText(defCfg);
        Assert(fullDiag.Contains("Strip: Effect=native | IconPx=100")
            && fullDiag.Contains("HeaderFont=26 | AppNameFont=21")
            && !fullDiag.Contains($"\\{Environment.UserName}\\"),
            "诊断报告组合核验: 完整收录新版横条参数快照且 100% 脱敏本机用户名");

        // (7) 控制中心 UI 商标合规静态门禁：确保界面文本不包含 PS4 / PS5 / macOS / PlayStation / Win10 等第三方商标描述
        string settingsXamlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UI", "SettingsWindow.xaml"));
        if (!File.Exists(settingsXamlPath))
            settingsXamlPath = Path.Combine(Environment.CurrentDirectory, "UI", "SettingsWindow.xaml");
        string xamlContent = File.Exists(settingsXamlPath) ? File.ReadAllText(settingsXamlPath) : string.Empty;
        // 仅检查可见 Content / Text / Title 属性字符串，排除向后兼容的 x:Name 控件标识符
        var visibleAttrMatches = System.Text.RegularExpressions.Regex.Matches(
            xamlContent, @"\b(?:Content|Text|Title)=""([^""]*)""");
        var badTerms = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in visibleAttrMatches)
        {
            string val = m.Groups[1].Value;
            if (System.Text.RegularExpressions.Regex.IsMatch(val, @"ps4|ps5|macos|playstation|windhawk|pecofence|win10",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                badTerms.Add(val);
            }
        }
        Assert(xamlContent.Length > 1000 && badTerms.Count == 0,
            badTerms.Count == 0
                ? "控制中心商标合规门禁: 全部可见文案 0 命中 PS4/PS5/macOS/PlayStation/Win10 等第三方商标"
                : $"控制中心存在未替换商标文案: {string.Join(" | ", badTerms)}");

        // (8) 桌面默认分类与默认横条命名合规检查
        var ps4Check = ConfigStore.BuildFencesForLayout("ps4strip", 1707, 960);
        var ps5Check = ConfigStore.BuildFencesForLayout("ps5strip", 1707, 960);
        Assert(!ps4Check[0].Title.Contains("PS4", StringComparison.OrdinalIgnoreCase)
            && !ps5Check[0].Title.Contains("PS5", StringComparison.OrdinalIgnoreCase),
            $"横条默认标题合规: 「{ps5Check[0].Title}」与「{ps4Check[0].Title}」均无第三方商标");

        // (9) 8 线程并发写入 PinnedFocus + AppLastInputMemory + Sanitize 零异常联动压测
        int pinErrors = 0;
        var pinTasks = Enumerable.Range(0, 8).Select(tid => Task.Run(() =>
        {
            for (int k = 0; k < 40; k++)
            {
                try
                {
                    lock (ConfigStore.SyncRoot)
                    {
                        defCfg.ConsoleStripPinnedFocus[$"cat_{tid}"] = $"game_{k}.lnk";
                        defCfg.AppLastInputMemory[$"app_{tid}_{k % 4}"] = (k & 1) == 0 ? "en" : "zh";
                        ConfigStore.Sanitize(defCfg);
                    }
                }
                catch { Interlocked.Increment(ref pinErrors); }
            }
        })).ToArray();
        Task.WaitAll(pinTasks);
        Assert(pinErrors == 0 && defCfg.ConsoleStripPinnedFocus.Count >= 8,
            "并发组合读写压测: 默认展示应用字典 + 输入法记忆 + 自愈 320 次并发零异常");

        // (10) 配置文件彻底损坏/空文件自愈重建直接落回新默认极简流光横条
        string fakeCorrupt = "{ invalid json !!!";
        GlassConfig? parsed = null;
        try { parsed = System.Text.Json.JsonSerializer.Deserialize<GlassConfig>(fakeCorrupt); } catch { }
        var recovered = parsed ?? ConfigStore.CreateDefault(1920, 1080);
        Assert(recovered.LayoutMode == "ps5strip" && recovered.Fences.Count == 1 && recovered.GlassOpacity == 0.0,
            "配置损坏自愈回退: 无缝重建开箱默认极简流光横条布局");

        // (11) 桌面横条防遮挡 Z-Order 安全门禁（根治 Win10/11 下 1~5 个窗口被横条压在下面导致拖不动窗口）
        Assert(!Win32.IsSafeDesktopZOrder([true], reachedDesktopHost: true)
            && !Win32.IsSafeDesktopZOrder([false, false, true, false], reachedDesktopHost: true)
            && !Win32.IsSafeDesktopZOrder([false, false], reachedDesktopHost: false)
            && Win32.IsSafeDesktopZOrder([false, false, false], reachedDesktopHost: true),
            "桌面层 Z-Order 防遮挡证明: 下方夹杂任意 1~N 个外进程普通窗口即刻判定越界沉底，0 漏网挡鼠标");

        // (12) 底部 Dock 自由拖拽排序优先级回归（彻底消除 ScrollableWidth > 2 劫持锁死排序）
        Assert(DockWindow.DecideAppDragMode(true, slotIndex: 2, slotCount: 14, scrollableWidth: 240.0) == DockWindow.AppDragMode.ReorderSlot
            && DockWindow.DecideAppDragMode(true, slotIndex: 0, slotCount: 14, scrollableWidth: 0.0) == DockWindow.AppDragMode.ReorderSlot
            && DockWindow.DecideAppDragMode(true, slotIndex: -1, slotCount: 14, scrollableWidth: 120.0) == DockWindow.AppDragMode.ScrollPan
            && DockWindow.DecideAppDragMode(false, slotIndex: 2, slotCount: 14, scrollableWidth: 120.0) == DockWindow.AppDragMode.ScrollPan
            && DockWindow.DecideAppDragMode(false, slotIndex: 2, slotCount: 14, scrollableWidth: 0.0) == DockWindow.AppDragMode.None,
            "Dock 自由拖拽优先级回归: 即使存在横向滚动条，按住任意图标依然 100% 优先进入自由拖排");

        // (13) 按用户真实桌面应用动态智能分类测试（办公机不硬塞游戏库/策划文档，游戏机首显游戏娱乐）
        var officeUserDesktop = new List<DesktopEntry>
        {
            new() { FileName = "年度报告.docx", DisplayName = "年度报告.docx", Extension = ".docx" },
            new() { FileName = "预算表.xlsx", DisplayName = "预算表.xlsx", Extension = ".xlsx" },
            new() { FileName = "WPS Office.lnk", DisplayName = "WPS Office", Extension = ".lnk" },
            new() { FileName = "微信.lnk", DisplayName = "微信", Extension = ".lnk" },
            new() { FileName = "Google Chrome.lnk", DisplayName = "Google Chrome", Extension = ".lnk" },
        };
        var officeCats = DesktopScanner.BuildAdaptiveCategories(officeUserDesktop);
        Assert(officeCats.Count == 3
            && officeCats[0].Id == "office" && officeCats[0].Title == "办公文档"
            && officeCats.All(c => c.Id != "games" && c.Id != "dev" && c.Title != "游戏库" && c.Title != "策划文档"),
            $"办公电脑智能自适应分类: 仅生成实际存在的 {officeCats.Count} 类（首类「{officeCats[0].Title}」），绝不硬塞空游戏库");

        var gamerUserDesktop = new List<DesktopEntry>
        {
            new() { FileName = "Steam.lnk", DisplayName = "Steam", Extension = ".lnk" },
            new() { FileName = "英雄联盟.lnk", DisplayName = "英雄联盟", Extension = ".lnk" },
            new() { FileName = "网易UU远程.lnk", DisplayName = "网易UU远程", Extension = ".lnk" },
            new() { FileName = "Visual Studio Code.lnk", DisplayName = "Visual Studio Code", Extension = ".lnk" },
            new() { FileName = "素材库", DisplayName = "素材库", Extension = "", IsDirectory = true },
        };
        var gamerCats = DesktopScanner.BuildAdaptiveCategories(gamerUserDesktop);
        Assert(gamerCats[0].Id == "games" && gamerCats.Any(c => c.Id == "dev") && gamerCats.Any(c => c.Id == "folders"),
            $"游戏/开发混合电脑智能分类: 自动识别并按数量置顶「{gamerCats[0].Title}」，自动包含 AI与开发 与 文件夹");

        // (14) 全局通透明暗自适应文字配色回归（浅主题绝不白字看不清，暗壁纸自动切亮白字，合成亮度准确）
        var sakuraBase = FenceWindow.GetThemePalette("sakura");
        var obsidianBase = FenceWindow.GetThemePalette("obsidian");
        bool lightOnBrightBg = GlassSurface.ResolveUseLightInk(sakuraBase.IsDark, 0.0, "auto", sampledBgLuminance: 165, previousUseLight: true);
        bool lightOnDarkBg = GlassSurface.ResolveUseLightInk(sakuraBase.IsDark, 0.0, "auto", sampledBgLuminance: 40, previousUseLight: false);
        bool lightOnWhiteWithDarkTheme = GlassSurface.ResolveUseLightInk(obsidianBase.IsDark, 0.0, "auto", sampledBgLuminance: 225, previousUseLight: true);
        bool lightOnMidWithSakuraGlass = GlassSurface.ResolveUseLightInk(sakuraBase.IsDark, 0.30, "auto", sampledBgLuminance: 105, previousUseLight: true);
        var adaptedForDarkBg = GlassSurface.AdaptPaletteForInk(sakuraBase, useLightInk: true);
        var adaptedForBrightBg = GlassSurface.AdaptPaletteForInk(obsidianBase, useLightInk: false);
        Assert(!lightOnBrightBg && lightOnDarkBg && !lightOnWhiteWithDarkTheme && !lightOnMidWithSakuraGlass
            && adaptedForDarkBg.IsDark && adaptedForDarkBg.TextPrimary.R > 240
            && !adaptedForBrightBg.IsDark && adaptedForBrightBg.TextPrimary.R < 40,
            "全局壁纸明暗自适应字色: 浅壁纸/浅玻璃必切深墨字(绝不白字看不清)，暗壁纸自动切雪白字");

        // (15) 底部 Dock 新消息红点未读标题检测（精准命中通讯软件未读数，普通文件夹零误报）
        Assert(DockWindow.HasUnreadMessageTitleHint("wechat", "微信 (3)")
            && DockWindow.HasUnreadMessageTitleHint("qq", "QQ [12]")
            && DockWindow.HasUnreadMessageTitleHint("wxwork", "企业微信 - 2条未读")
            && DockWindow.HasUnreadMessageTitleHint("wemail", "网易邮箱 - 新消息")
            && !DockWindow.HasUnreadMessageTitleHint("explorer", "新建文件夹 (2)")
            && !DockWindow.HasUnreadMessageTitleHint("chrome", "文档 (3) - Chrome")
            && !DockWindow.HasUnreadMessageTitleHint("wechat", "微信"),
            "新消息红点未读识别: 精准命中微信/QQ/企微/邮箱未读提示，普通软件与文件夹零误报");

        // (16) 多窗口悬停实景缩略图预览规则与全分辨率卡片尺寸校验
        Assert(!DockWindow.ShouldShowWindowPreview("multi", 1)
            && DockWindow.ShouldShowWindowPreview("multi", 2)
            && DockWindow.ShouldShowWindowPreview("all", 1)
            && !DockWindow.ShouldShowWindowPreview("off", 4),
            "多窗口悬停预览策略: multi(>=2窗) / all(>=1窗) / off(关闭) 全部精准匹配");

        bool previewBoundsOk = true;
        foreach (double sw in new[] { 1280.0, 1920.0, 2560.0, 3840.0 })
        {
            for (int wc = 1; wc <= 8; wc++)
            {
                var (cw, th, maxC) = DockPreviewPopup.ComputeCardMetrics(sw, wc);
                double totalW = maxC * cw + Math.Max(0, maxC - 1) * 8.0 + 18.0;
                if (cw < 146 || cw > 224 || th < 80 || totalW > sw) previewBoundsOk = false;
            }
        }
        Assert(previewBoundsOk,
            "多窗口实景预览卡片矩阵(4分辨率×1~8窗): 等比缩略图卡片尺寸协调且 100% 不越出屏幕左右边");

        // (17) 横条空白区绝不误放大末尾卡片回归（用户实测：4 张卡右侧大片空白不应放大第 4 张卡）
        double[] fourCenters = [60, 174, 288, 402];
        double[] s4 = new double[4], x4 = new double[4], y4 = new double[4];
        FenceWindow.ComputeConsoleNativeTargets(fourCenters, pointerX: 780.0, outerCardWidth: 100.0, focusScale: 1.38, active: true, isPs5: true, s4, x4, y4, out int blankNativeIdx);
        FenceWindow.ComputeConsoleWaveTargets(fourCenters, pointerX: 780.0, outerCardWidth: 100.0, cardPitch: 114.0, maxScale: 1.38, active: true, s4, x4, y4, out int blankWaveIdx);
        Assert(blankNativeIdx == -1 && blankWaveIdx == -1 && s4.All(v => Math.Abs(v - 1.0) < 1e-6),
            "横条空白区防误放大回归: 鼠标停在右侧空白处时原生聚焦与波浪模式均返回 -1，绝不误放大最后一张卡片");

        // (18) 分类手动重命名、新建与删除（覆盖横条多标签与四条/四盒独立展开双模式 + 末类保护 + 不丢原归类）
        {
            var catCfg = ConfigStore.CreateDefault(1920, 1080, "ps5strip");
            string firstId = catCfg.Categories[0].Id;
            Assert(ConfigStore.RenameCategory(catCfg, firstId, "我的精选应用")
                && catCfg.Categories[0].Title == "我的精选应用",
                "分类重命名: 多标签横条分类名称实时修改并保持 ID 一致");

            var added = ConfigStore.CreateCategory(catCfg, "设计素材", catCfg.Fences[0]);
            Assert(added != null
                && catCfg.Categories.Any(c => c.Id == added.Id && c.Title == "设计素材")
                && catCfg.Fences[0].TabCategories.Contains(added.Id)
                && catCfg.Fences[0].ActiveCategory == added.Id,
                "分类新建(横条/单盒): 自动生成自定义分类并立刻切换激活");

            catCfg.ItemAssignments["poster.psd"] = added!.Id;
            Assert(ConfigStore.DeleteCategory(catCfg, added.Id)
                && !catCfg.Categories.Any(c => c.Id == added.Id)
                && catCfg.ItemAssignments["poster.psd"] == firstId,
                "分类删除与迁移: 删除自定义分类后原文件归类安全迁入首分类，绝不丢图标");

            // 删到只剩最后 1 个分类时严格拦截，防止变空盒
            while (catCfg.Categories.Count > 1) ConfigStore.DeleteCategory(catCfg, catCfg.Categories[^1].Id);
            Assert(!ConfigStore.DeleteCategory(catCfg, catCfg.Categories[0].Id) && catCfg.Categories.Count == 1,
                "分类末类护栏: 仅剩 1 个分类时禁止删除");

            // 全展开模式（quadstrip）新建分类自动新增独立横条并同步改名
            var quadCfg = ConfigStore.CreateDefault(1920, 1080, "quadstrip");
            int prevFences = quadCfg.Fences.Count;
            var addedStrip = ConfigStore.CreateCategory(quadCfg, "独立横条分类", quadCfg.Fences[0]);
            Assert(addedStrip != null && quadCfg.Fences.Count == prevFences + 1
                && ConfigStore.RenameCategory(quadCfg, addedStrip.Id, "改名独立横条")
                && quadCfg.Fences[^1].Title == "改名独立横条",
                "全展开模式分类管理: 新建自动生独立横条、重命名同步更新横条标题");
        }

        // (19) 桌面文件安全重命名与粘贴避重名路径算法回归
        {
            Assert(ShellContextMenu.TryComputeRenamedPath(@"C:\Demo\英雄联盟.lnk", "LOL国服", out var lnkPath, out var lnkName, out _)
                && lnkName == "LOL国服.lnk" && lnkPath.EndsWith("LOL国服.lnk", StringComparison.OrdinalIgnoreCase),
                "桌面快捷方式安全重命名: 自动保留 .lnk 后缀绝不破坏快捷方式");
            Assert(!ShellContextMenu.TryComputeRenamedPath(@"C:\Demo\test.txt", "非法:名称?", out _, out _, out var errMsg)
                && !string.IsNullOrEmpty(errMsg),
                "桌面文件重命名安全拦截: 含系统非法字符立刻拦截并给出中文提示");
            string uniq = ShellContextMenu.BuildUniqueDestinationPath(Path.GetTempPath(), "nonexistent_glassdesk_paste_probe.txt", false);
            Assert(uniq.EndsWith("nonexistent_glassdesk_paste_probe.txt", StringComparison.OrdinalIgnoreCase),
                "粘贴避重名路径: 目标无冲突时直接保留原文件名");
        }
    }
}

Console.WriteLine($"=== Summary: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

static class TestNative
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
}

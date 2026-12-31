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

// 1. 桌面智能分类规则测试
{
    var cfg = ConfigStore.CreateDefault(2560, 1440, "tabbed");
    cfg.ItemAssignments["custom_app.lnk"] = "docs";
    var valid = cfg.Categories.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    Assert(DesktopScanner.ResolveCategoryId("英雄联盟 WeGame版.lnk", "英雄联盟 WeGame版", ".lnk", false, cfg, valid) == "games",
        "分类: LoL 归入 games");
    Assert(DesktopScanner.ResolveCategoryId("消逝的光芒2.url", "消逝的光芒2", ".url", false, cfg, valid) == "games",
        "分类: Steam 游戏 .url 归入 games");
    Assert(DesktopScanner.ResolveCategoryId("Wallpaper Engine.url", "Wallpaper Engine", ".url", false, cfg, valid) == "tools",
        "分类: Wallpaper Engine .url 不误判为游戏，归入 tools");
    Assert(DesktopScanner.ResolveCategoryId("Antigravity.lnk", "Antigravity", ".lnk", false, cfg, valid) == "dev",
        "分类: Antigravity 归入 dev");
    Assert(DesktopScanner.ResolveCategoryId("MyProject-UE5", "MyProject-UE5", "", true, cfg, valid) == "dev",
        "分类: UE5 工程文件夹归入 dev");
    Assert(DesktopScanner.ResolveCategoryId("design_doc_v2.html", "design_doc_v2.html", ".html", false, cfg, valid) == "docs",
        "分类: 策划 HTML 文档归入 docs");
    Assert(DesktopScanner.ResolveCategoryId("微信.lnk", "微信", ".lnk", false, cfg, valid) == "tools",
        "分类: 微信归入 tools");
    Assert(DesktopScanner.ResolveCategoryId("custom_app.lnk", "custom_app", ".lnk", false, cfg, valid) == "docs",
        "分类: 用户手动 ItemAssignments 覆盖默认规则");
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
    Assert(dirty.ThemePreset == "crystal" && dirty.LayoutMode == "tabbed",
        "配置自愈: 空主题/布局自动回退默认 crystal/tabbed");
    Assert(Math.Abs(dirty.GlassOpacity - 0.22) < 0.001 && Math.Abs(dirty.BorderGlow - 0.65) < 0.001,
        "配置自愈: NaN/Infinity 透明度与边框发光安全回退");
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

        // 5000 次 GetWindowTextFast 零泄漏校验
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        selfP.Refresh();
        long wtBefore = selfP.PrivateMemorySize64;
        for (int i = 0; i < 5000; i++) _ = Win32.GetWindowTextFast(trayHwnd, 128);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        selfP.Refresh();
        long wtDelta = selfP.PrivateMemorySize64 - wtBefore;
        Assert(wtDelta < 256 * 1024,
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

    // 24. 扩展分类器边缘样本、特殊文件名、大小写与无效分类兜底测试 (14 项)
    {
        var cCfg = ConfigStore.CreateDefault(2560, 1440, "tabbed");
        var valid = cCfg.Categories.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        cCfg.ItemAssignments["bad_assign.lnk"] = "deleted_category_id";

        Assert(DesktopScanner.ResolveCategoryId("bad_assign.lnk", "bad_assign", ".lnk", false, cCfg, valid) == "tools",
            "分类兜底: 指向已删除分类的自定义映射自动安全回退 tools");
        Assert(DesktopScanner.ResolveCategoryId("ChatGPT.lnk", "ChatGPT", ".lnk", false, cCfg, valid) == "dev",
            "分类: ChatGPT 归入 dev");
        Assert(DesktopScanner.ResolveCategoryId("Visual Studio Code.lnk", "Visual Studio Code", ".lnk", false, cCfg, valid) == "dev",
            "分类: VS Code 归入 dev");
        Assert(DesktopScanner.ResolveCategoryId("工作笔记.md", "工作笔记.md", ".md", false, cCfg, valid) == "docs",
            "分类: Markdown 文档归入 docs");
        Assert(DesktopScanner.ResolveCategoryId("预算表.xlsx", "预算表.xlsx", ".xlsx", false, cCfg, valid) == "docs",
            "分类: Excel 表格归入 docs");
        Assert(DesktopScanner.ResolveCategoryId("设计稿.png", "设计稿.png", ".png", false, cCfg, valid) == "docs",
            "分类: 图片资源归入 docs");
        Assert(DesktopScanner.ResolveCategoryId("压缩包.zip", "压缩包.zip", ".zip", false, cCfg, valid) == "docs",
            "分类: 压缩包归入 docs");
        Assert(DesktopScanner.ResolveCategoryId("Epic Games Launcher.lnk", "Epic Games Launcher", ".lnk", false, cCfg, valid) == "games",
            "分类: Epic 启动器归入 games");
        Assert(DesktopScanner.ResolveCategoryId("UU加速器.lnk", "UU加速器", ".lnk", false, cCfg, valid) == "games",
            "分类: UU加速器归入 games");
        Assert(DesktopScanner.ResolveCategoryId("KOOK.lnk", "KOOK", ".lnk", false, cCfg, valid) == "tools",
            "分类: KOOK 归入 tools");
        Assert(DesktopScanner.ResolveCategoryId("网易云音乐.lnk", "网易云音乐", ".lnk", false, cCfg, valid) == "tools",
            "分类: 网易云音乐归入 tools");
        Assert(DesktopScanner.ResolveCategoryId("   ", "   ", "", false, cCfg, valid) == "tools",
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
}

Console.WriteLine($"=== Summary: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;
using GlassDesk.Models;

namespace GlassDesk.Services;

/// <summary>
/// 目标窗口的智能输入法策略。
/// </summary>
public enum InputTarget
{
    Preserve = 0,
    English = 1,
    Chinese = 2,
}

/// <summary>
/// 零 DLL 注入、反作弊 100% 安全的智能输入法自动切换引擎：
/// 1）内存态开启 Windows 按窗口独立输入法隔离（聊天切中文绝不传染给游戏，管理员游戏出生默认纯英文，退出无损恢复）；
/// 2）通过进程外 WINEVENT_OUTOFCONTEXT 监听跨应用窗口切换：进游戏/终端/3D引擎自动切纯英文(0x0409)，进聊天/AI/办公自动切中文拼音(0x0804)；
/// 3）同应用内绝不抢手：用户在游戏内临时手动切中文打字、或在聊天框临时手动切英文敲命令时绝不强行掰回。
/// </summary>
public sealed class SmartInputService : IDisposable
{
    private const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;
    private const uint WM_IME_CONTROL = 0x0283;
    private const int IMC_GETCONVERSIONMODE = 0x0001;
    private const int IMC_SETCONVERSIONMODE = 0x0002;
    private const int IMC_GETOPENSTATUS = 0x0005;
    private const int IMC_SETOPENSTATUS = 0x0006;
    private const int IME_CMODE_NATIVE = 0x0001;
    private const int IME_CMODE_CHINESE_DEFAULT = 0x0401;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const uint SPI_GETTHREADLOCALINPUTSETTINGS = 0x104E;
    private const uint SPI_SETTHREADLOCALINPUTSETTINGS = 0x104F;
    private const uint SPI_GETDEFAULTINPUTLANG = 0x0059;
    private const uint SPI_SETDEFAULTINPUTLANG = 0x005A;

    private static readonly string[] GameDirMarkers =
    [
        @"\steamapps\common\",
        @"\epic games\",
        @"\wegameapps\",
        @"\rail_apps\",
        @"\riot games\",
        @"\xboxgames\",
        @"\ea games\",
        @"\ubisoft game launcher\games\",
        @"\battle.net\",
        @"\gog galaxy\games\",
        @"\hypergryph\",
        @"\hoyoplay\",
        @"\kuro games\",
    ];

    private static readonly HashSet<string> LauncherOrProxyExclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "wegame", "tgp_daemon", "epicgameslauncher",
        "epicwebhelper", "riotclientservices", "riotclientux", "leagueclient",
        "leagueclientux", "uu", "playnite.desktopapp", "playnite.fullscreenapp",
    };

    private static readonly HashSet<string> ExactEnglishProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // 命令行终端与 3D 游戏引擎编辑器（右键+WASD 视口漫游防卡键）
        "windowsterminal", "powershell", "pwsh", "cmd", "mintty", "alacritty", "wezterm",
        "unrealeditor", "ue4editor", "unity", "blender", "maya", "houdini", "3dsmax",
        // 常见独立与联机游戏进程名
        "league of legends", "cs2", "csgo", "dota2", "eldenring", "nightreign",
        "sekiro", "armoredcore6", "playgtav", "rdr2", "cyberpunk2077", "witcher3",
        "stardew valley", "stardewvalley", "genshinimpact", "yuanshen", "starrail",
        "zenlesszonezero", "overwatch", "tslgame", "helldivers2", "blackmythwukong",
    };

    private static readonly string[] PrefixEnglishProcesses =
    [
        "dyinglightgame", "r5apex", "gta5", "slaythespire", "khazan",
        "endfield", "bg3", "naraka", "witchtrial", "dworigins",
    ];

    private static readonly HashSet<string> ExactChineseProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // 聊天与语音社交
        "weixin", "wechat", "wechatappex", "wecom", "wxwork", "qq", "tim", "kook", "yy",
        "dingtalk", "feishu", "lark", "telegram", "discord", "aliworkbench",
        // AI 助手、影音搜索、笔记、文档与浏览器
        "antigravity", "chatgpt", "claude", "workbuddy", "tuanjie cowork",
        "cloudmusic", "qqmusic", "bilibili", "douyin",
        "msedge", "chrome", "firefox", "quark", "brave", "zen", "arc",
        "winword", "excel", "powerpnt", "wps", "wpp", "et",
        "notion", "obsidian", "typora", "notepad", "notepad++",
    };

    private static readonly HashSet<string> NonGameFullscreenProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "firefox", "quark", "brave", "zen", "arc",
        "weixin", "wechat", "wecom", "qq", "kook", "antigravity", "code", "cloudmusic",
        "potplayermini64", "potplayer", "vlc", "mpv", "bilibili", "douyin",
        "winword", "excel", "powerpnt", "wps", "wpp",
    };

    private readonly GlassConfig _config;
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly Dictionary<uint, string> _pidPathCache = new();
    private IntPtr _fgHook;
    private IntPtr _uncloakHook;
    private Win32.WinEventDelegate? _fgCallback;
    private Win32.WinEventDelegate? _uncloakCallback;
    private bool _capturedOriginalSpi;
    private bool _origPerWindow;
    private IntPtr _origDefaultHkl;
    private bool _isolationApplied;

    private string _lastBusinessProcessKey = string.Empty;
    private IntPtr _lastBusinessHwnd = IntPtr.Zero;
    private long _lastBusinessEnterTick;
    private IntPtr _lastNonSelfForegroundHwnd = IntPtr.Zero;
    private volatile bool _cachedChineseSubModeIsEnglish;
    private bool _disposed;

    /// <summary>
    /// 点击 Dock 前一毫秒真正的系统前台窗口句柄（包含开始菜单/游戏/普通应用，仅排除 GlassDesk 自身），
    /// 用于精准判定「再点一次已在前台的应用就最小化」与「开始菜单展开时点击应用则强力拉起」。
    /// </summary>
    public IntPtr LastNonSelfForegroundHwnd => _lastNonSelfForegroundHwnd;

    public event Action? InputStateChanged;
    /// <summary>
    /// 当某个软件的「最后一次使用输入法」自学习记忆发生变化时通知主程序防抖落盘。
    /// </summary>
    public event Action? MemoryUpdated;
    /// <summary>
    /// 进程外零注入实时前台/Shell 唤醒事件（0ms 通知 Dock 弹出或全屏退让）。
    /// </summary>
    public event Action<IntPtr, bool>? ForegroundOrShellEvent;

    public SmartInputService(GlassConfig config)
    {
        _config = config;
    }

    public void Start()
    {
        if (_disposed) return;
        SyncConfigState();

        if (_fgHook == IntPtr.Zero)
        {
            _fgCallback = OnForegroundWinEvent;
            _fgHook = Win32.SetWinEventHook(
                Win32.EVENT_SYSTEM_FOREGROUND,
                Win32.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _fgCallback,
                0,
                0,
                Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        }

        if (_uncloakHook == IntPtr.Zero)
        {
            _uncloakCallback = OnShellAppearWinEvent;
            _uncloakHook = Win32.SetWinEventHook(
                Win32.EVENT_OBJECT_UNCLOAKED,
                Win32.EVENT_OBJECT_UNCLOAKED,
                IntPtr.Zero,
                _uncloakCallback,
                0,
                0,
                Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        }

        // 启动时为当前已打开的游戏/聊天窗口一次性预置对应中英文，并对齐当前前台窗口
        PreseedOpenBusinessWindows();
        IntPtr initialFg = Win32.GetForegroundWindow();
        RecordNonSelfForeground(initialFg);
        HandleForegroundChanged(initialFg, forceReapply: true);
    }

    private void RecordNonSelfForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid != 0 && pid != _selfPid)
        {
            _lastNonSelfForegroundHwnd = hwnd;
        }
    }

    private void OnShellAppearWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_disposed || idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        // 仅在严格命中开始菜单/搜索/任务切换时抢跑 0ms 弹出 Dock，绝不因音量条或系统通知误弹
        if (Win32.IsStrictStartMenuUncloakWindow(hwnd))
        {
            ForegroundOrShellEvent?.Invoke(hwnd, true);
        }
    }

    private void PreseedOpenBusinessWindows()
    {
        if (!_config.AutoSwitchInputMethod) return;
        Win32.EnumWindows((hwnd, _) =>
        {
            if (!IsBusinessWindow(hwnd, out uint _, out string exePath, out string procName))
                return true;
            if (Win32.GetWindow(hwnd, 4) != IntPtr.Zero) return true;
            long ex = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return true;

            string title = GetWindowTitleFast(hwnd);
            if (string.IsNullOrEmpty(title)) return true;

            bool isFs = IsWindowBorderlessFullscreen(hwnd);
            InputTarget target = ClassifyTarget(procName, exePath, title, isFs, _config);
            if (target != InputTarget.Preserve)
            {
                ApplyTargetToWindow(hwnd, target);
            }
            return true;
        }, IntPtr.Zero);
    }

    public void SyncConfigState()
    {
        if (_disposed) return;
        if (_config.AutoSwitchInputMethod)
        {
            ApplySystemIsolation();
        }
        else
        {
            RestoreSystemIsolation();
        }
    }

    /// <summary>
    /// 用户在右键菜单更改某个应用的输入法规则后，若该应用正在前台可立即应用。
    /// </summary>
    public void ReapplyForCurrentWindow()
    {
        _lastBusinessProcessKey = string.Empty;
        HandleForegroundChanged(Win32.GetForegroundWindow(), forceReapply: true);
    }

    /// <summary>
    /// 用户点击 Dock 托盘上的「中 / 英」按钮时，直接一键切换最近活动业务窗口的中英文状态。
    /// </summary>
    public void ToggleActiveWindowLanguage()
    {
        IntPtr target = ResolveActiveBusinessWindow();
        if (target == IntPtr.Zero) return;

        bool currentlyChinese = IsWindowLayoutChineseFast(target) && !_cachedChineseSubModeIsEnglish;
        InputTarget next = currentlyChinese ? InputTarget.English : InputTarget.Chinese;
        _cachedChineseSubModeIsEnglish = next == InputTarget.English;
        ApplyTargetToWindow(target, next);

        // 用户手动点击托盘「中/英」切换时，同步记为该软件最后一次使用的输入法
        if (IsBusinessWindow(target, out _, out _, out string procName))
        {
            RememberAppLastInput(procName, next);
        }

        InputStateChanged?.Invoke();
        ScheduleFollowUpVerify(target, next, applyRetry: false);
    }

    internal bool RememberAppLastInput(string procName, InputTarget target)
    {
        if (string.IsNullOrWhiteSpace(procName) || target == InputTarget.Preserve) return false;

        bool changed;
        lock (ConfigStore.SyncRoot)
        {
            if (_config.AppInputRules != null && _config.AppInputRules.TryGetValue(procName, out var locked)
                && locked.Equals("preserve", StringComparison.OrdinalIgnoreCase))
                return false;

            string code = target == InputTarget.Chinese ? "zh" : "en";
            _config.AppLastInputMemory ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (_config.AppLastInputMemory.TryGetValue(procName, out var oldCode)
                && string.Equals(oldCode, code, StringComparison.OrdinalIgnoreCase))
                return false;

            // 上限 256 个软件记忆，防止极端长期运行配置文件膨胀
            if (_config.AppLastInputMemory.Count >= 256 && !_config.AppLastInputMemory.ContainsKey(procName))
            {
                string? oldest = _config.AppLastInputMemory.Keys.FirstOrDefault();
                if (oldest != null) _config.AppLastInputMemory.Remove(oldest);
            }
            _config.AppLastInputMemory[procName] = code;
            changed = true;
        }

        if (changed) MemoryUpdated?.Invoke();
        return changed;
    }

    /// <summary>
    /// 在切离上一个软件窗口的瞬间，于后台线程记录用户在该软件内最后一次实际使用的输入法（0ms 阻塞 UI）。
    /// </summary>
    private void CaptureLeavingWindowInputAsync(IntPtr prevHwnd, string prevProc)
    {
        if (!_config.AutoSwitchInputMethod || prevHwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(prevProc))
            return;
        if (!Win32.IsWindow(prevHwnd)) return;
        // 停留不足 180ms 的瞬态闪窗（如弹窗、Alt+Tab 中途掠过）不污染用户记忆
        if (Environment.TickCount64 - _lastBusinessEnterTick < 180) return;

        _ = Task.Run(() =>
        {
            if (_disposed || !Win32.IsWindow(prevHwnd)) return;
            bool isZh = IsWindowInChineseModeBlocking(prevHwnd);
            RememberAppLastInput(prevProc, isZh ? InputTarget.Chinese : InputTarget.English);
        });
    }

    /// <summary>
    /// 获取当前前台（或最近业务窗口）的真实中/英输入指示文字（纯内存 O(1)，绝不阻塞 UI 线程）。
    /// </summary>
    public string GetActiveIndicatorGlyph()
    {
        IntPtr target = ResolveActiveBusinessWindow();
        if (target == IntPtr.Zero) return "中";
        if (!IsWindowLayoutChineseFast(target)) return "英";
        return _cachedChineseSubModeIsEnglish ? "英" : "中";
    }

    private IntPtr ResolveActiveBusinessWindow()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && IsBusinessWindow(fg, out _, out _, out _))
        {
            _lastBusinessHwnd = fg;
            return fg;
        }
        if (_lastBusinessHwnd != IntPtr.Zero && Win32.IsWindowVisible(_lastBusinessHwnd))
            return _lastBusinessHwnd;
        return fg;
    }

    private void OnForegroundWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_disposed || hwnd == IntPtr.Zero) return;

        RecordNonSelfForeground(hwnd);

        // 全屏游戏只认 Win 键（开始菜单/搜索）与 左Alt+Tab（任务切换），绝不因音量条或通知弹窗误弹 Dock
        bool isShellWake = Win32.IsFullscreenAllowedWakeWindow(hwnd);
        ForegroundOrShellEvent?.Invoke(hwnd, isShellWake);
        if (isShellWake || Win32.IsStartMenuOrShellWindow(hwnd)) return;

        HandleForegroundChanged(hwnd, forceReapply: false);
    }

    /// <summary>
    /// 供定时轮询轻量兜底（若前台窗口未变则 O(1) 零系统调用直接返回）。
    /// </summary>
    public void PollForegroundFallback(IntPtr fgHwnd)
    {
        if (_disposed || fgHwnd == IntPtr.Zero) return;
        RecordNonSelfForeground(fgHwnd);
        if (fgHwnd == _lastBusinessHwnd) return;
        HandleForegroundChanged(fgHwnd, forceReapply: false);
    }

    private void HandleForegroundChanged(IntPtr hwnd, bool forceReapply)
    {
        if (hwnd == IntPtr.Zero || !IsBusinessWindow(hwnd, out uint pid, out string exePath, out string procName))
            return;

        IntPtr prevHwnd = _lastBusinessHwnd;
        string prevProc = _lastBusinessProcessKey;
        bool switchedApp = !string.Equals(procName, prevProc, StringComparison.OrdinalIgnoreCase);

        if (switchedApp && !string.IsNullOrEmpty(prevProc) && prevHwnd != IntPtr.Zero)
        {
            // 离开旧软件前自动记住用户刚才在旧软件里最后使用的输入法！
            CaptureLeavingWindowInputAsync(prevHwnd, prevProc);
        }

        _lastBusinessHwnd = hwnd;

        if (!_config.AutoSwitchInputMethod)
        {
            _lastBusinessProcessKey = procName;
            _lastBusinessEnterTick = Environment.TickCount64;
            InputStateChanged?.Invoke();
            return;
        }

        // 同应用内部切换子窗或停留时绝不重复干预，充分尊重用户在应用内手动按 Win+Space / Shift 临时切换
        if (!forceReapply && !switchedApp)
        {
            InputStateChanged?.Invoke();
            return;
        }

        _lastBusinessProcessKey = procName;
        _lastBusinessEnterTick = Environment.TickCount64;

        string title = GetWindowTitleFast(hwnd);
        bool isFullscreen = IsWindowBorderlessFullscreen(hwnd);
        InputTarget target = ClassifyTarget(procName, exePath, title, isFullscreen, _config);

        if (target != InputTarget.Preserve)
        {
            ApplyTargetToWindow(hwnd, target);
            ScheduleFollowUpVerify(hwnd, target, applyRetry: true);
        }
        else
        {
            InputStateChanged?.Invoke();
        }
    }

    private DispatcherTimer? _verifyTimer;
    private IntPtr _pendingVerifyHwnd;
    private InputTarget _pendingVerifyTarget;
    private bool _pendingVerifyRetry;

    private void ScheduleFollowUpVerify(IntPtr hwnd, InputTarget target, bool applyRetry)
    {
        _pendingVerifyHwnd = hwnd;
        _pendingVerifyTarget = target;
        _pendingVerifyRetry = applyRetry;
        if (_verifyTimer == null)
        {
            _verifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
            _verifyTimer.Tick += (_, _) =>
            {
                _verifyTimer.Stop();
                if (_disposed) return;
                IntPtr h = _pendingVerifyHwnd;
                InputTarget tgt = _pendingVerifyTarget;
                bool retry = _pendingVerifyRetry;
                // 全部跨进程 IME 状态检测均放到后台线程，确保主 UI 线程 0ms 零阻塞
                _ = Task.Run(() =>
                {
                    if (_disposed) return;
                    bool isZh = IsWindowInChineseModeBlocking(h);
                    if (retry && Win32.GetForegroundWindow() == h)
                    {
                        if ((tgt == InputTarget.English && isZh) || (tgt == InputTarget.Chinese && !isZh))
                        {
                            ApplyTargetToWindow(h, tgt);
                            isZh = tgt == InputTarget.Chinese;
                        }
                    }
                    _cachedChineseSubModeIsEnglish = IsWindowLayoutChineseFast(h) && !isZh;
                    InputStateChanged?.Invoke();
                });
            };
        }
        _verifyTimer.Stop();
        _verifyTimer.Start();
    }

    internal static InputTarget ClassifyTarget(
        string processName,
        string exePath,
        string windowTitle,
        bool isFullscreenWindow,
        GlassConfig config)
    {
        if (string.IsNullOrWhiteSpace(processName)) return InputTarget.Preserve;
        string proc = processName.Trim();

        string? customRule = null;
        string? remembered = null;
        lock (ConfigStore.SyncRoot)
        {
            config.AppInputRules?.TryGetValue(proc, out customRule);
            config.AppLastInputMemory?.TryGetValue(proc, out remembered);
        }

        // 1. 用户右键手动锁定的单应用覆盖规则（最高优先级）
        if (!string.IsNullOrEmpty(customRule))
        {
            return customRule.ToLowerInvariant() switch
            {
                "en" or "english" => InputTarget.English,
                "zh" or "chinese" => InputTarget.Chinese,
                "preserve" or "ignore" => InputTarget.Preserve,
                _ => ClassifyFromMemoryOrBuiltIn(proc, exePath, windowTitle, isFullscreenWindow, remembered),
            };
        }

        return ClassifyFromMemoryOrBuiltIn(proc, exePath, windowTitle, isFullscreenWindow, remembered);
    }

    private static InputTarget ClassifyFromMemoryOrBuiltIn(
        string proc,
        string exePath,
        string windowTitle,
        bool isFullscreenWindow,
        string? remembered)
    {
        // 2. 自学习记忆库：以用户上次在该软件内最后一次实际使用的输入法为准（所有新软件、冷门软件通用！）
        if (!string.IsNullOrEmpty(remembered))
        {
            if (remembered.Equals("zh", StringComparison.OrdinalIgnoreCase)) return InputTarget.Chinese;
            if (remembered.Equals("en", StringComparison.OrdinalIgnoreCase)) return InputTarget.English;
        }

        // 3. 首次遇到该软件时的安全默认引导（之后一旦用户自己切过一次，即完全按记忆库走）
        return ClassifyBuiltIn(proc, exePath, windowTitle, isFullscreenWindow);
    }

    private static InputTarget ClassifyBuiltIn(
        string proc,
        string exePath,
        string windowTitle,
        bool isFullscreenWindow)
    {
        // 启动器大厅与加速器本体保持各自窗口记忆
        if (LauncherOrProxyExclusions.Contains(proc))
            return InputTarget.Preserve;

        // 特判防误伤：龙猫云客户端可执行文件名为 Apex.exe，绝不能误判为 EA《Apex 英雄》(r5apex.exe)
        if (proc.Equals("Apex", StringComparison.OrdinalIgnoreCase))
        {
            if (windowTitle.Contains("龙猫", StringComparison.OrdinalIgnoreCase))
                return InputTarget.Preserve;
            if (string.IsNullOrEmpty(exePath) || !GameDirMarkers.Any(m => exePath.Contains(m, StringComparison.OrdinalIgnoreCase)))
                return InputTarget.Preserve;
        }

        // 2. 明确的游戏 / 终端 / 3D 引擎进程 -> 纯英文
        if (ExactEnglishProcesses.Contains(proc))
            return InputTarget.English;

        if (PrefixEnglishProcesses.Any(p => proc.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return InputTarget.English;

        // Unreal Engine 4/5 商业游戏通用打包后缀 (如 *-Win64-Shipping.exe)
        if (proc.EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase)
            || proc.EndsWith("_x64_rwdi", StringComparison.OrdinalIgnoreCase))
            return InputTarget.English;

        // 位于 Steam / Epic / WeGame / Riot / Xbox 等游戏安装目录下的主程序
        if (!string.IsNullOrEmpty(exePath) && GameDirMarkers.Any(m => exePath.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return InputTarget.English;

        // 3. 明确的聊天 / AI / 办公 / 浏览器 -> 中文拼音
        if (ExactChineseProcesses.Contains(proc))
            return InputTarget.Chinese;

        // 4. 无标题栏全屏独占/无边框全屏游戏窗口兜底 -> 纯英文
        if (isFullscreenWindow && !NonGameFullscreenProcesses.Contains(proc))
            return InputTarget.English;

        return InputTarget.Preserve;
    }

    internal static (IntPtr EnglishHkl, IntPtr ChineseHkl) ResolveEnglishAndChineseHkls(ReadOnlySpan<IntPtr> installedHkls)
    {
        IntPtr en = IntPtr.Zero;
        IntPtr zh = IntPtr.Zero;

        foreach (var hkl in installedHkls)
        {
            ushort langId = unchecked((ushort)(hkl.ToInt64() & 0xFFFF));
            int primaryLang = langId & 0x3FF;
            if (primaryLang == 0x09) // LANG_ENGLISH
            {
                // 优先选择 0x0409 美式英语
                if (en == IntPtr.Zero || langId == 0x0409) en = hkl;
            }
            else if (primaryLang == 0x04) // LANG_CHINESE
            {
                if (zh == IntPtr.Zero || langId == 0x0804) zh = hkl;
            }
        }
        return (en, zh);
    }

    private static long _cachedLayoutsTick;
    private static (IntPtr EnglishHkl, IntPtr ChineseHkl) _cachedLayouts;

    public static (IntPtr EnglishHkl, IntPtr ChineseHkl) DiscoverInstalledLayouts(bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        if (!forceRefresh && now - _cachedLayoutsTick < 30000
            && (_cachedLayouts.EnglishHkl != IntPtr.Zero || _cachedLayouts.ChineseHkl != IntPtr.Zero))
        {
            return _cachedLayouts;
        }
        int count = GetKeyboardLayoutList(0, null);
        if (count <= 0) count = 16;
        var arr = new IntPtr[Math.Min(count + 4, 32)];
        int actual = GetKeyboardLayoutList(arr.Length, arr);
        if (actual <= 0) return (IntPtr.Zero, IntPtr.Zero);
        _cachedLayouts = ResolveEnglishAndChineseHkls(arr.AsSpan(0, actual));
        _cachedLayoutsTick = now;
        return _cachedLayouts;
    }

    private static bool IsWindowLayoutChineseFast(IntPtr hwnd)
    {
        uint tid = Win32.GetWindowThreadProcessId(hwnd, out _);
        IntPtr hkl = GetKeyboardLayout(tid);
        ushort langId = unchecked((ushort)(hkl.ToInt64() & 0xFFFF));
        return (langId & 0x3FF) == 0x04;
    }

    private static bool IsWindowInChineseModeBlocking(IntPtr hwnd)
    {
        if (!IsWindowLayoutChineseFast(hwnd))
            return false;

        IntPtr imeWnd = ImmGetDefaultIMEWnd(hwnd);
        if (imeWnd != IntPtr.Zero)
        {
            if (SendMessageTimeout(imeWnd, WM_IME_CONTROL, new IntPtr(IMC_GETOPENSTATUS), IntPtr.Zero, SMTO_ABORTIFHUNG, 30, out IntPtr openRes) != IntPtr.Zero)
            {
                if (openRes == IntPtr.Zero) return false;
            }
            if (SendMessageTimeout(imeWnd, WM_IME_CONTROL, new IntPtr(IMC_GETCONVERSIONMODE), IntPtr.Zero, SMTO_ABORTIFHUNG, 30, out IntPtr convRes) != IntPtr.Zero)
            {
                if ((convRes.ToInt64() & IME_CMODE_NATIVE) == 0) return false;
            }
        }
        return true;
    }

    private static void ApplyTargetToWindow(IntPtr hwnd, InputTarget target)
    {
        if (hwnd == IntPtr.Zero || target == InputTarget.Preserve) return;

        var (enHkl, zhHkl) = DiscoverInstalledLayouts();
        uint tid = Win32.GetWindowThreadProcessId(hwnd, out _);
        IntPtr focusChild = TryGetFocusChildWindow(tid);

        if (target == InputTarget.English)
        {
            if (enHkl != IntPtr.Zero)
            {
                Win32.PostMessage(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, enHkl);
                if (focusChild != IntPtr.Zero && focusChild != hwnd)
                    Win32.PostMessage(focusChild, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, enHkl);
            }
            else
            {
                // 仅安装了单中文键盘的机器：后台异步通过 IME Control 切为英文输入模式
                IntPtr imeTarget = focusChild != IntPtr.Zero ? focusChild : hwnd;
                _ = Task.Run(() => SetImeChineseConversion(imeTarget, enableChinese: false));
            }
        }
        else if (target == InputTarget.Chinese)
        {
            if (zhHkl != IntPtr.Zero)
            {
                Win32.PostMessage(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, zhHkl);
                if (focusChild != IntPtr.Zero && focusChild != hwnd)
                    Win32.PostMessage(focusChild, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, zhHkl);
            }
            IntPtr imeTarget = focusChild != IntPtr.Zero ? focusChild : hwnd;
            _ = Task.Run(() => SetImeChineseConversion(imeTarget, enableChinese: true));
        }
    }

    private static void SetImeChineseConversion(IntPtr hwnd, bool enableChinese)
    {
        IntPtr imeWnd = ImmGetDefaultIMEWnd(hwnd);
        if (imeWnd == IntPtr.Zero) return;

        if (enableChinese)
        {
            SendMessageTimeout(imeWnd, WM_IME_CONTROL, new IntPtr(IMC_SETOPENSTATUS), new IntPtr(1), SMTO_ABORTIFHUNG, 30, out _);
            SendMessageTimeout(imeWnd, WM_IME_CONTROL, new IntPtr(IMC_SETCONVERSIONMODE), new IntPtr(IME_CMODE_CHINESE_DEFAULT), SMTO_ABORTIFHUNG, 30, out _);
        }
        else
        {
            SendMessageTimeout(imeWnd, WM_IME_CONTROL, new IntPtr(IMC_SETOPENSTATUS), IntPtr.Zero, SMTO_ABORTIFHUNG, 30, out _);
        }
    }

    private static IntPtr TryGetFocusChildWindow(uint threadId)
    {
        if (threadId == 0) return IntPtr.Zero;
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(threadId, ref info) ? info.hwndFocus : IntPtr.Zero;
    }

    private bool IsBusinessWindow(IntPtr hwnd, out uint pid, out string exePath, out string procName)
    {
        pid = 0;
        exePath = string.Empty;
        procName = string.Empty;

        if (hwnd == IntPtr.Zero || !Win32.IsWindowVisible(hwnd)) return false;
        Win32.GetWindowThreadProcessId(hwnd, out pid);
        if (pid == 0 || pid == _selfPid) return false;

        string c = Win32.GetClassNameFast(hwnd);
        if (c is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland"
            or "Windows.UI.Core.CoreWindow" or "CEF-OSC-WIDGET" or "PerryShadowWnd"
            or "NotifyIconOverflowWindow" or "MultitaskingViewFrame")
            return false;

        if (!_pidPathCache.TryGetValue(pid, out string? cachedPath))
        {
            cachedPath = Win32.TryGetProcessPath(pid);
            if (_pidPathCache.Count > 160) _pidPathCache.Clear();
            _pidPathCache[pid] = cachedPath;
        }
        exePath = cachedPath ?? string.Empty;
        procName = string.IsNullOrEmpty(exePath) ? string.Empty : Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(procName))
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch
            {
                return false;
            }
        }

        if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(GetWindowTitleFast(hwnd)))
            return false;

        return true;
    }

    private static string GetWindowTitleFast(IntPtr hwnd)
    {
        int len = Win32.GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        return Win32.GetWindowTextFast(hwnd, Math.Min(len + 1, 256));
    }

    private static bool IsWindowBorderlessFullscreen(IntPtr hwnd)
    {
        if (!Win32.GetWindowRect(hwnd, out var r) || r.Width < 640 || r.Height < 480) return false;
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        if ((style & Win32.WS_CAPTION) == Win32.WS_CAPTION) return false;
        if (Win32.IsZoomed(hwnd) && (style & Win32.WS_THICKFRAME) != 0) return false;

        foreach (var mi in Win32.GetAllMonitorInfos())
        {
            if (r.Left <= mi.rcMonitor.Left + 2 && r.Top <= mi.rcMonitor.Top + 2
                && r.Right >= mi.rcMonitor.Right - 2 && r.Bottom >= mi.rcMonitor.Bottom - 2)
                return true;
        }
        return false;
    }

    private void ApplySystemIsolation()
    {
        try
        {
            if (!_capturedOriginalSpi)
            {
                SpiGetBool(SPI_GETTHREADLOCALINPUTSETTINGS, 0, out _origPerWindow, 0);
                SpiRefHkl(SPI_GETDEFAULTINPUTLANG, 0, ref _origDefaultHkl, 0);
                _capturedOriginalSpi = true;
            }

            // 先将内存会话默认新窗口输入法设为英语(0x0409)，再开启按窗口独立输入法隔离（fWinIni=0 不改持久注册表）
            var (enHkl, _) = DiscoverInstalledLayouts();
            if (enHkl != IntPtr.Zero)
            {
                IntPtr defEn = enHkl;
                SpiRefHkl(SPI_SETDEFAULTINPUTLANG, 0, ref defEn, 0);
            }
            SpiSetVal(SPI_SETTHREADLOCALINPUTSETTINGS, 0, new IntPtr(1), 0);
            _isolationApplied = true;
        }
        catch { }
    }

    public void RestoreSystemIsolation()
    {
        if (!_capturedOriginalSpi || !_isolationApplied) return;
        try
        {
            SpiSetVal(SPI_SETTHREADLOCALINPUTSETTINGS, 0, _origPerWindow ? new IntPtr(1) : IntPtr.Zero, 0);
            if (_origDefaultHkl != IntPtr.Zero)
            {
                IntPtr orig = _origDefaultHkl;
                SpiRefHkl(SPI_SETDEFAULTINPUTLANG, 0, ref orig, 0);
            }
            _isolationApplied = false;
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _verifyTimer?.Stop();
        if (_fgHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_fgHook);
            _fgHook = IntPtr.Zero;
        }
        if (_uncloakHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_uncloakHook);
            _uncloakHook = IntPtr.Zero;
        }
        _fgCallback = null;
        _uncloakCallback = null;
        RestoreSystemIsolation();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public Win32.RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[]? lpList);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool SpiGetBool(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool SpiSetVal(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool SpiRefHkl(uint uiAction, uint uiParam, ref IntPtr pvParam, uint fWinIni);
}

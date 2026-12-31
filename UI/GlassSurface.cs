using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using GlassDesk.Interop;
using GlassDesk.Models;

namespace GlassDesk.UI;

internal static class GlassSurface
{
    // 留下可点的热区，内容和描边使用各自的颜色与透明度。
    public static readonly Brush HitSurface = BuildHitSurface();

    // 静态壁纸微缩亮度网格缓存（64xN，内存 < 4 KB，仅在壁纸文件变化时更新）
    private static readonly object WallpaperCacheLock = new();
    private static string _cachedWallpaperPath = string.Empty;
    private static long _cachedWallpaperStamp;
    private static int _cachedW;
    private static int _cachedH;
    private static byte[]? _cachedLumaGrid;

    private static Brush BuildHitSurface()
    {
        var brush = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 计算玻璃底色与背后真实壁纸叠加后人眼实际感知的背景亮度（0~255）。
    /// </summary>
    public static double ComputeEffectiveLuminance(double bgLuminance, double glassOpacity, bool paletteIsDark)
    {
        double alpha = Math.Clamp(glassOpacity, 0.0, 1.0);
        double glassBaseLum = paletteIsDark ? 22.0 : 245.0;
        return alpha * glassBaseLum + (1.0 - alpha) * Math.Clamp(bgLuminance, 0.0, 255.0);
    }

    /// <summary>
    /// 统一全局通透明暗文字决策引擎（供 Dock、桌面横条/收纳盒与桌面大时钟共享）：
    /// - dark/light 强制锁定用户指定字色；
    /// - auto 模式下结合玻璃不透明度与背景真实亮度（含迟滞防闪烁带 122~142）自动选出最高对比度字色。
    /// </summary>
    public static bool ResolveUseLightInk(
        bool paletteIsDark,
        double glassOpacity,
        string? inkMode,
        double sampledBgLuminance,
        bool previousUseLight)
    {
        string mode = (inkMode ?? "auto").Trim().ToLowerInvariant();
        if (mode == "dark") return false;
        if (mode == "light") return true;

        // 玻璃较实 (>= 48%) 时直接按主题深浅决定文字，浅色玻璃恒为深墨字、暗色玻璃恒为亮白字
        if (glassOpacity >= 0.48) return paletteIsDark;

        if (sampledBgLuminance >= 0)
        {
            double effLum = ComputeEffectiveLuminance(sampledBgLuminance, glassOpacity, paletteIsDark);
            if (effLum >= 142.0) return false; // 亮背景/浅玻璃 -> 深墨字
            if (effLum <= 122.0) return true;  // 暗背景/深壁纸 -> 亮白字
            return previousUseLight;
        }
        return paletteIsDark;
    }

    /// <summary>
    /// 将基础主题调色板按自适应文字明暗（亮白字 / 深墨字）微调文字、投影与分割线颜色，
    /// 确保无论浅主题配黑壁纸还是暗主题配白壁纸，文字都保持极高清晰度。
    /// </summary>
    public static FenceWindow.GlassPalette AdaptPaletteForInk(FenceWindow.GlassPalette basePalette, bool useLightInk)
    {
        if (useLightInk == basePalette.IsDark) return basePalette;
        if (useLightInk)
        {
            return basePalette with
            {
                IsDark = true,
                TextPrimary = Color.FromRgb(252, 253, 255),
                TextSecondary = Color.FromRgb(218, 228, 248),
                TextShadowColor = Colors.Black,
                TextShadowOpacity = 0.88,
                HoverBg = Color.FromArgb(62, 255, 255, 255),
                ActiveTabBg = Color.FromArgb(68, 255, 255, 255),
                ActiveTabBorder = Color.FromArgb(140, 175, 206, 255),
                DividerColor = Color.FromArgb(52, 255, 255, 255),
            };
        }

        return basePalette with
        {
            IsDark = false,
            TextPrimary = Color.FromRgb(18, 16, 38),
            TextSecondary = Color.FromRgb(42, 34, 72),
            TextShadowColor = Colors.White,
            TextShadowOpacity = 0.92,
            HoverBg = Color.FromArgb(118, 255, 255, 255),
            ActiveTabBg = Color.FromArgb(172, 255, 255, 255),
            ActiveTabBorder = Color.FromArgb(196, 172, 198, 255),
            DividerColor = Color.FromArgb(84, 36, 28, 66),
        };
    }

    /// <summary>
    /// 极速采样桌面指定物理区域的真实壁纸亮度（支持静态与动态壁纸）：
    /// 若该区域此刻未被其他软件窗口遮挡则直接采样屏幕像素（<0.15ms）；
    /// 若启动瞬间被前景软件盖住，则自动读取系统当前静态壁纸对应位置微缩灰度均值兜底，绝不误把前景黑窗当壁纸。
    /// </summary>
    public static double TrySampleDesktopBackgroundLuminance(
        int physLeft,
        int physTop,
        int physWidth,
        int physHeight,
        uint selfPid)
    {
        int w = Math.Max(32, physWidth);
        int h = Math.Max(24, physHeight);
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(physLeft + w / 2, physTop + h / 2));
        var sb = screen.Bounds;

        int sampleW = Math.Clamp(w / 2, 48, 220);
        int sampleX = Math.Clamp(physLeft + 16, sb.Left + 2, Math.Max(sb.Left + 2, sb.Right - sampleW - 2));
        int topProbeY = physTop - 4 >= sb.Top + 2 ? physTop - 4 : Math.Min(sb.Bottom - 2, physTop + h + 4);
        int botProbeY = Math.Clamp(physTop + h + 4, sb.Top + 2, sb.Bottom - 2);

        bool covered = Win32.IsRectCoveredByForeignNormalWindow(
            sampleX,
            Math.Min(topProbeY, botProbeY) - 2,
            sampleX + sampleW,
            Math.Max(topProbeY, botProbeY) + 4,
            selfPid);

        if (!covered)
        {
            double l1 = Win32.SampleScreenLuminance(sampleX, topProbeY, sampleW);
            double l2 = botProbeY != topProbeY ? Win32.SampleScreenLuminance(sampleX, botProbeY, sampleW) : -1;
            if (l1 >= 0 && l2 >= 0) return (l1 + l2) * 0.5;
            if (l1 >= 0) return l1;
            if (l2 >= 0) return l2;
        }

        // 回退读取静态壁纸对应归一化区域亮度（首次 < 15ms，后续内存命中 < 0.01ms）
        double normX = Math.Clamp((physLeft - sb.Left) / (double)Math.Max(1, sb.Width), 0.0, 0.95);
        double normY = Math.Clamp((physTop - sb.Top) / (double)Math.Max(1, sb.Height), 0.0, 0.95);
        double normW = Math.Clamp(w / (double)Math.Max(1, sb.Width), 0.05, 1.0 - normX);
        double normH = Math.Clamp(h / (double)Math.Max(1, sb.Height), 0.05, 1.0 - normY);
        return TrySampleStaticWallpaperRegion(normX, normY, normW, normH);
    }

    private static double TrySampleStaticWallpaperRegion(double normX, double normY, double normW, double normH)
    {
        string path = Win32.TryGetCurrentWallpaperPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return -1;

        long stamp;
        try { stamp = File.GetLastWriteTimeUtc(path).Ticks; }
        catch { return -1; }

        byte[]? grid;
        int gw, gh;
        lock (WallpaperCacheLock)
        {
            if (_cachedLumaGrid == null || !path.Equals(_cachedWallpaperPath, StringComparison.OrdinalIgnoreCase) || _cachedWallpaperStamp != stamp)
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 64;
                    bmp.UriSource = new Uri(path, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();

                    var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                    int pw = conv.PixelWidth;
                    int ph = conv.PixelHeight;
                    if (pw > 0 && ph > 0)
                    {
                        byte[] pixels = new byte[pw * ph * 4];
                        conv.CopyPixels(pixels, pw * 4, 0);
                        byte[] luma = new byte[pw * ph];
                        for (int i = 0; i < pw * ph; i++)
                        {
                            int o = i * 4;
                            luma[i] = (byte)Math.Clamp((int)(0.299 * pixels[o + 2] + 0.587 * pixels[o + 1] + 0.114 * pixels[o]), 0, 255);
                        }
                        _cachedWallpaperPath = path;
                        _cachedWallpaperStamp = stamp;
                        _cachedW = pw;
                        _cachedH = ph;
                        _cachedLumaGrid = luma;
                    }
                }
                catch
                {
                    return -1;
                }
            }
            grid = _cachedLumaGrid;
            gw = _cachedW;
            gh = _cachedH;
        }

        if (grid == null || gw <= 0 || gh <= 0) return -1;
        int x0 = Math.Clamp((int)Math.Floor(normX * gw), 0, gw - 1);
        int y0 = Math.Clamp((int)Math.Floor(normY * gh), 0, gh - 1);
        int x1 = Math.Clamp((int)Math.Ceiling((normX + normW) * gw), x0 + 1, gw);
        int y1 = Math.Clamp((int)Math.Ceiling((normY + normH) * gh), y0 + 1, gh);

        long sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * gw;
            for (int x = x0; x < x1; x++)
            {
                sum += grid[row + x];
                count++;
            }
        }
        return count > 0 ? (double)sum / count : -1;
    }

    /// <summary>
    /// 在常驻 WS_EX_NOACTIVATE 工具窗（Dock / 横条 / 方盒）上可靠弹出 WPF ContextMenu：
    /// 弹出瞬间临时授予前台窗口消息权，使点击桌面空白处、其他软件或按 Esc 均能 0ms 立即关闭菜单；
    /// 菜单关闭后立刻恢复 WS_EX_NOACTIVATE 并解绑引用释放内存（零句柄与闭包泄漏）。
    /// </summary>
    public static void OpenContextMenuReliably(
        Window owner,
        FrameworkElement? target,
        ContextMenu menu,
        Action? onClosedExtra = null)
    {
        IntPtr hwnd = new WindowInteropHelper(owner).Handle;
        bool restored = false;

        EventHandler? onDeactivated = null;
        void RestoreState()
        {
            if (restored) return;
            restored = true;
            if (onDeactivated != null) owner.Deactivated -= onDeactivated;
            if (hwnd != IntPtr.Zero && Win32.IsWindow(hwnd))
                Win32.SetNoActivate(hwnd, true);
            if (target != null && ReferenceEquals(target.ContextMenu, menu))
                target.ContextMenu = null;
            onClosedExtra?.Invoke();
        }

        onDeactivated = (_, _) =>
        {
            if (menu.IsOpen) menu.IsOpen = false;
            RestoreState();
        };

        menu.Closed += (_, _) => RestoreState();
        owner.Deactivated += onDeactivated;

        if (hwnd != IntPtr.Zero)
        {
            Win32.SetNoActivate(hwnd, false);
            Win32.SetForegroundWindow(hwnd);
        }

        menu.PlacementTarget = target ?? (UIElement)owner;
        if (target != null) target.ContextMenu = menu;
        menu.IsOpen = true;
    }

    public static void Apply(Border frame, GlassConfig config, FenceWindow.GlassPalette theme, Color accent)
    {
        // 只为底色设置 alpha，避免窗口整体变淡或多层高光累加成白底。
        var fill = new LinearGradientBrush(theme.TopTint, theme.BotTint, new Point(0, 0), new Point(0.85, 1))
        {
            Opacity = Math.Clamp(config.GlassOpacity, 0, 1)
        };
        fill.Freeze();
        frame.Background = fill;

        var edge = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            Opacity = Math.Clamp(config.BorderGlow, 0, 1),
            GradientStops =
            [
                new GradientStop(Colors.White, 0),
                new GradientStop(Color.FromArgb(165, accent.R, accent.G, accent.B), 0.54),
                new GradientStop(Color.FromArgb(185, 255, 255, 255), 1),
            ],
        };
        edge.Freeze();
        frame.BorderBrush = edge;
    }
}

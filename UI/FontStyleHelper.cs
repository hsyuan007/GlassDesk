using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;

namespace GlassDesk.UI;

/// <summary>
/// 全局多字体与透明窗清晰度引擎（全部选用 Windows 10 / 11 原生内置字体，零外部依赖、零发虚）：
/// 支持 6 款风格鲜明字体 × 3 档清晰度模式（柔和清爽 / 加粗实墨 / 超清四向描边）。
/// </summary>
internal static class FontStyleHelper
{
    private static readonly ConcurrentDictionary<string, FontFamily> FamilyCache = new(StringComparer.OrdinalIgnoreCase);

    internal static string NormalizeFontPreset(string? preset) => (preset ?? "yahei").Trim().ToLowerInvariant() switch
    {
        "hei" => "hei",
        "dengxian" => "dengxian",
        "kaiti" => "kaiti",
        "fangsong" => "fangsong",
        "mono" => "mono",
        _ => "yahei",
    };

    internal static string NormalizeClarityMode(string? mode) => (mode ?? "crisp").Trim().ToLowerInvariant() switch
    {
        "clean" => "clean",
        "outline" => "outline",
        _ => "crisp",
    };

    /// <summary>
    /// 返回对应字体预设的 WPF FontFamily 名称栈（preferLatinDigits=true 用于时钟数字等需要饱满阿拉伯数字的场景）。
    /// </summary>
    internal static string ResolveFontFamilyName(string? preset, bool preferLatinDigits = false)
    {
        string key = NormalizeFontPreset(preset);
        return (key, preferLatinDigits) switch
        {
            ("hei", false) => "SimHei, Microsoft YaHei UI, Segoe UI",
            ("hei", true) => "SimHei, Segoe UI, Microsoft YaHei UI",

            ("dengxian", false) => "DengXian, Microsoft YaHei UI, Segoe UI",
            ("dengxian", true) => "DengXian, Segoe UI, Microsoft YaHei UI",

            ("kaiti", false) => "KaiTi, Microsoft YaHei UI, Segoe UI",
            ("kaiti", true) => "KaiTi, Segoe UI, Microsoft YaHei UI",

            ("fangsong", false) => "FangSong, Microsoft YaHei UI, Segoe UI",
            ("fangsong", true) => "FangSong, Segoe UI, Microsoft YaHei UI",

            ("mono", false) => "Cascadia Mono, Consolas, Microsoft YaHei UI",
            ("mono", true) => "Cascadia Mono, Consolas, Segoe UI",

            (_, true) => "Segoe UI, Microsoft YaHei UI",
            _ => "Microsoft YaHei UI, Segoe UI",
        };
    }

    internal static FontFamily GetFontFamily(string? preset, bool preferLatinDigits = false)
    {
        string name = ResolveFontFamilyName(preset, preferLatinDigits);
        return FamilyCache.GetOrAdd(name, static n => new FontFamily(n));
    }

    /// <summary>
    /// 根据清晰度模式决定主文字字重：
    /// 微软雅黑 / 楷体 / 仿宋在透明分层窗口灰阶抗锯齿下 Regular 笔画较细易发虚，
    /// crisp/outline 模式使用 Bold 实心字重可显著增强清晰度与对比度。
    /// </summary>
    internal static FontWeight ResolvePrimaryWeight(string? preset, string? clarityMode)
    {
        string mode = NormalizeClarityMode(clarityMode);
        string fp = NormalizeFontPreset(preset);
        if (mode is "crisp" or "outline")
        {
            // 黑体自身笔画已很粗实，使用 SemiBold 避免糊在一起；其余字体 Bold 扎实锋利
            return fp == "hei" ? FontWeights.SemiBold : FontWeights.Bold;
        }
        return fp is "kaiti" or "fangsong" ? FontWeights.Medium : FontWeights.SemiBold;
    }

    internal static FontWeight ResolveSecondaryWeight(string? preset, string? clarityMode)
    {
        string mode = NormalizeClarityMode(clarityMode);
        string fp = NormalizeFontPreset(preset);
        if (mode is "crisp" or "outline")
        {
            return fp == "hei" ? FontWeights.Medium : FontWeights.SemiBold;
        }
        return FontWeights.Normal;
    }

    /// <summary>
    /// 返回透明窗口上文字的整数像素护读偏移集合（零高斯模糊、零亚像素毛刺）：
    /// - outline：4 向 1px 护读高反差描边（复杂亮色/深色壁纸上字字如刀刻般清楚）；
    /// - crisp：低透明度背景时单向 (0,1) 克制微衬；
    /// - clean：极透明时仅极轻 (0,1) 微衬，实体底色时 0 衬底。
    /// </summary>
    internal static (int Dx, int Dy)[] ResolveOutlineOffsets(string? clarityMode, double glassOpacity)
    {
        string mode = NormalizeClarityMode(clarityMode);
        if (mode == "outline")
        {
            return [(-1, 0), (1, 0), (0, -1), (0, 1)];
        }
        if (mode == "crisp")
        {
            return glassOpacity < 0.42 ? [(0, 1)] : [];
        }
        return glassOpacity < 0.18 ? [(0, 1)] : [];
    }

    internal static byte ResolveOutlineAlpha(string? clarityMode, bool isDarkText)
    {
        string mode = NormalizeClarityMode(clarityMode);
        return mode switch
        {
            "outline" => (byte)(isDarkText ? 228 : 190),
            "crisp" => (byte)(isDarkText ? 165 : 132),
            _ => (byte)(isDarkText ? 115 : 96),
        };
    }
}

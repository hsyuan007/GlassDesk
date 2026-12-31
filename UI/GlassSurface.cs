using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassDesk.Models;

namespace GlassDesk.UI;

internal static class GlassSurface
{
    // 留下可点的热区，内容和描边使用各自的颜色与透明度。
    public static readonly Brush HitSurface = BuildHitSurface();

    private static Brush BuildHitSurface()
    {
        var brush = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255));
        brush.Freeze();
        return brush;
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

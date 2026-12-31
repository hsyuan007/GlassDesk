using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GlassDesk.Interop;

namespace GlassDesk.UI;

/// <summary>
/// 暗黑玻璃风格轻量单行输入弹窗（用于分类重命名、新建分类与桌面文件安全重命名，纯软件 0% GPU）。
/// </summary>
public sealed class InputPromptDialog : Window
{
    private readonly TextBox _inputBox;
    public string ResultText { get; private set; } = string.Empty;

    private InputPromptDialog(string title, string prompt, string defaultValue, string confirmText)
    {
        Title = title;
        Width = 372;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        Background = Frozen(Color.FromRgb(18, 22, 34));

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int round = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            int dark = 1;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        };

        var root = new Border
        {
            Padding = new Thickness(20, 18, 20, 18),
            BorderBrush = Frozen(Color.FromArgb(140, 122, 168, 238)),
            BorderThickness = new Thickness(1),
            Background = Frozen(Color.FromRgb(18, 22, 34)),
        };

        var stack = new StackPanel();

        var titleTb = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = Frozen(Color.FromRgb(242, 246, 255)),
            Margin = new Thickness(0, 0, 0, 6),
        };
        stack.Children.Add(titleTb);

        var promptTb = new TextBlock
        {
            Text = prompt,
            FontSize = 12,
            Foreground = Frozen(Color.FromRgb(152, 170, 204)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        };
        stack.Children.Add(promptTb);

        _inputBox = new TextBox
        {
            Text = defaultValue,
            Height = 34,
            Padding = new Thickness(10, 6, 10, 6),
            FontSize = 13.5,
            Foreground = Frozen(Color.FromRgb(245, 249, 255)),
            CaretBrush = Frozen(Color.FromRgb(138, 192, 255)),
            Background = Frozen(Color.FromRgb(28, 35, 54)),
            BorderBrush = Frozen(Color.FromRgb(94, 146, 230)),
            BorderThickness = new Thickness(1.2),
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 16),
        };
        stack.Children.Add(_inputBox);

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var cancelBtn = BuildButton("取消", primary: false);
        cancelBtn.Click += (_, _) => { DialogResult = false; Close(); };
        btnRow.Children.Add(cancelBtn);

        var okBtn = BuildButton(confirmText, primary: true);
        okBtn.Margin = new Thickness(8, 0, 0, 0);
        okBtn.Click += (_, _) => ConfirmAndClose();
        btnRow.Children.Add(okBtn);

        stack.Children.Add(btnRow);
        root.Child = stack;
        Content = root;

        Loaded += (_, _) =>
        {
            Activate();
            _inputBox.Focus();
            _inputBox.SelectAll();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; ConfirmAndClose(); }
            else if (e.Key == Key.Escape) { e.Handled = true; DialogResult = false; Close(); }
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not TextBox && e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };
    }

    private void ConfirmAndClose()
    {
        ResultText = (_inputBox.Text ?? string.Empty).Trim();
        DialogResult = true;
        Close();
    }

    private static Button BuildButton(string text, bool primary)
    {
        var bg = primary ? Frozen(Color.FromRgb(74, 128, 240)) : Frozen(Color.FromRgb(34, 42, 64));
        var bd = primary ? Frozen(Color.FromRgb(126, 174, 255)) : Frozen(Color.FromRgb(64, 80, 114));
        return new Button
        {
            Content = text,
            MinWidth = 74,
            Height = 31,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = Frozen(Color.FromRgb(245, 249, 255)),
            Background = bg,
            BorderBrush = bd,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static string? Show(string title, string prompt, string defaultValue = "", string confirmText = "确定")
    {
        var dlg = new InputPromptDialog(title, prompt, defaultValue, confirmText);
        return dlg.ShowDialog() == true ? dlg.ResultText : null;
    }
}

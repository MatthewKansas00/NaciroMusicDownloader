using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NaciroMusic.Gui;

/// <summary>
/// 「联系作者」窗口：展示作者的 QQ 加好友二维码名片。
/// 图片作为 WPF 资源编译进程序集（pack://application），单文件打包后也包含在内。
/// </summary>
public sealed class ContactDialog : Window
{
    // 作者 QQ 号（与二维码名片一致，同时作为文字兜底，防止二维码失效后无法联系）
    private const string AuthorQq = "2695369718";

    public ContactDialog(Window owner)
    {
        Title = "联系作者";
        Width = 320;
        SizeToContent = SizeToContent.Height;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Theme.Bg;
        FontFamily = Theme.Font;
        ShowInTaskbar = false;

        var image = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/contact.png")),
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true,
            MaxWidth = 268
        };

        var root = new StackPanel { Margin = new Thickness(26, 22, 26, 22) };
        var title = Theme.Label("联系作者", 16, Theme.Text, FontWeights.SemiBold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        root.Children.Add(title);

        var hint = Theme.Label("扫描二维码，添加作者为 QQ 好友", 12, Theme.Muted, align: TextAlignment.Center);
        hint.Margin = new Thickness(0, 8, 0, 14);
        root.Children.Add(hint);

        root.Children.Add(image);

        // 文字 QQ 号：二维码失效或不便扫码时可直接搜索添加
        var qq = Theme.Label($"QQ：{AuthorQq}", 13, Theme.Text, FontWeights.SemiBold, TextAlignment.Center);
        qq.HorizontalAlignment = HorizontalAlignment.Center;
        qq.Margin = new Thickness(0, 14, 0, 0);
        root.Children.Add(qq);

        var close = Theme.Btn("关闭", () => Close(), primary: true);
        close.HorizontalAlignment = HorizontalAlignment.Center;
        close.Margin = new Thickness(0, 16, 0, 0);
        root.Children.Add(close);

        Content = root;
    }
}

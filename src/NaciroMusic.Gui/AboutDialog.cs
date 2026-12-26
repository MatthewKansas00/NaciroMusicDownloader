using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>
/// 「关于…」窗口：点击左侧栏品牌区（Naciro音乐下载器 / Music Downloader）打开。
/// 展示版本号、开源地址与免责声明。
/// </summary>
public sealed class AboutDialog : Window
{
    // 开源仓库地址（发布 README 中一致）
    private const string RepoUrl = "https://github.com/MatthewKansas00/NaciroMusicDownloader";

    public AboutDialog(Window owner)
    {
        Title = "关于 Naciro音乐下载器";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Theme.Bg;
        FontFamily = Theme.Font;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(28, 24, 28, 22) };

        // 品牌区
        root.Children.Add(Theme.Label("Naciro音乐下载器", 20, Theme.Text, FontWeights.SemiBold));
        var subtitle = Theme.Label("Music Downloader", 12, Theme.Muted);
        subtitle.Margin = new Thickness(0, 4, 0, 0);
        root.Children.Add(subtitle);

        // 版本号（取自程序集版本）
        var version = Theme.Label($"版本 {VersionLabel()}", 12, Theme.Text);
        version.Margin = new Thickness(0, 16, 0, 0);
        root.Children.Add(version);

        // 开源地址
        var repoLabel = Theme.Label("开源地址", 12, Theme.Muted);
        repoLabel.Margin = new Thickness(0, 14, 0, 0);
        root.Children.Add(repoLabel);
        var repo = Theme.Label(RepoUrl, 12, Theme.Text);
        repo.Margin = new Thickness(0, 2, 0, 0);
        repo.TextTrimming = TextTrimming.CharacterEllipsis;
        root.Children.Add(repo);

        // 免责声明
        var disclaimer = Theme.Label(
            "本项目仅供学习研究和测试使用，不用于任何商业目的。\n" +
            "所下载的音乐版权归原版权方所有，请在下载后 24 小时内删除，\n" +
            "并支持正版音乐。\n" +
            "如权利人认为本项目侵犯其权益，请通过下方「联系作者」\n" +
            "提供的 QQ（2695369718）告知，我将及时处理。",
            11, Theme.Faint);
        disclaimer.Margin = new Thickness(0, 16, 0, 0);
        disclaimer.TextWrapping = TextWrapping.Wrap;
        disclaimer.LineHeight = 18;
        root.Children.Add(disclaimer);

        // 按钮
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        var contact = Theme.Btn("联系作者", () => new ContactDialog(this) { Owner = this }.ShowDialog());
        var close = Theme.Btn("关闭", () => Close(), primary: true);
        close.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(contact);
        buttons.Children.Add(close);
        root.Children.Add(buttons);

        Content = root;
    }

    /// <summary>
    /// 版本号取 <c>InformationalVersion</c>（可为任意字符串，如 "1.0"、"1.10"、"1.1000"），
    /// 读不到时回退到程序集版本。命名规则：主版本 + 连续递增的次版本号，大改动才升主版本。
    /// </summary>
    private static string VersionLabel()
    {
        try
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (!string.IsNullOrWhiteSpace(info?.InformationalVersion))
                return info.InformationalVersion.Split('+')[0]; // 去掉可能附带的 git 元数据
        }
        catch { }
        try
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v != null) return $"{v.Major}.{v.Minor}";
        }
        catch { }
        return "1.0";
    }
}

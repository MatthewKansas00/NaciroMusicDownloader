using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>
/// 自动更新弹窗（自绘风格，与登录窗 / 关于窗一致）。
/// 三态：询问是否更新 → 下载进度 → 就绪后「立即重启」。
/// 主按钮的行为用一个委托精确控制，避免文案与动作错位。
/// </summary>
public sealed class UpdateDialog : Window
{
    private readonly UpdateInfo _info;
    private readonly TextBlock _status;
    private readonly Button _primary;
    private readonly Button _secondary;

    private string _newExePath;
    private Action _primaryAction;

    public UpdateDialog(Window owner, UpdateInfo info)
    {
        _info = info;
        Title = "发现新版本";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Theme.Bg;
        FontFamily = Theme.Font;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(28, 24, 28, 22) };

        var title = Theme.Label("发现新版本", 16, Theme.Text, FontWeights.SemiBold);
        root.Children.Add(title);

        var body = Theme.Label(
            $"当前版本 {UpdateChecker.CurrentVersion}，最新版本 {_info.Version}。\n是否下载更新？",
            12, Theme.Text);
        body.Margin = new Thickness(0, 12, 0, 0);
        body.TextWrapping = TextWrapping.Wrap;
        body.LineHeight = 18;
        root.Children.Add(body);

        _status = Theme.Label("", 11, Theme.Muted);
        _status.Margin = new Thickness(0, 10, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(_status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };

        _primary = Theme.Btn("更新", () => _primaryAction?.Invoke(), primary: true);
        _secondary = Theme.Btn("稍后", () => Close());
        _secondary.Margin = new Thickness(8, 0, 0, 0);

        buttons.Children.Add(_primary);
        buttons.Children.Add(_secondary);
        root.Children.Add(buttons);

        Content = root;

        _primaryAction = BeginDownload;
    }

    private void BeginDownload()
    {
        _primaryAction = null; // 下载中禁用主按钮
        _primary.IsEnabled = false;
        _secondary.IsEnabled = false;
        _status.Foreground = Theme.Muted;
        _status.Text = "正在下载… 0%";

        Runtime.Run(
            () => UpdateChecker.DownloadAndExtract(_info, p =>
                Runtime.Post(() => _status.Text = $"正在下载… {(int)(p * 100)}%")),
            exe =>
            {
                _newExePath = exe;
                _status.Foreground = Theme.Ok;
                _status.Text = "下载完成，新版本已就绪。";
                _primary.Content = "立即重启";
                _primary.IsEnabled = true;
                _secondary.Content = "稍后重启";
                _secondary.IsEnabled = true;
                _primaryAction = RestartNow;
            },
            _ =>
            {
                UpdateChecker.Cleanup();
                _status.Foreground = Theme.Err;
                _status.Text = "下载失败，请稍后重试或到 Releases 页面手动下载。";
                _primary.Content = "重试";
                _primary.IsEnabled = true;
                _secondary.IsEnabled = true;
                _primaryAction = BeginDownload;
            });
    }

    private void RestartNow()
    {
        if (string.IsNullOrEmpty(_newExePath)) return;
        if (UpdateChecker.ReplaceSelfAndRestart(_newExePath))
        {
            UpdateChecker.Cleanup();
            Application.Current.Shutdown();
        }
        else
        {
            UpdateChecker.Cleanup();
            _status.Foreground = Theme.Err;
            _status.Text = "更新失败：当前程序目录没有写入权限，请到 Releases 页面手动下载。";
            _primary.Content = "关闭";
            _primary.IsEnabled = true;
            _secondary.Content = "关闭";
            _secondary.IsEnabled = true;
            _primaryAction = () => Close();
        }
    }
}

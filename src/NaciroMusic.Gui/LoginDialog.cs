using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>
/// 登录窗：QQ / 微信直接在窗口里显示二维码并轮询；
/// 网易云用后台无窗口 Edge 打开官方网页，把网页里的二维码截回来显示在窗口里（不切软件，避开 8821 风控）；
/// 浏览器登录与粘贴 Cookie 作为后路。最后都走 LoadClient。
/// </summary>
public sealed class LoginDialog : Window
{
    private readonly TextBlock _status;
    private readonly TextBlock _subtitle;
    private readonly Image _qrImage;
    private readonly Border _overlay;
    private readonly TextBlock _overlayText;
    private readonly Button _refresh;
    private readonly Button _browser;
    private readonly Button _saveCookie;
    private readonly Button _tabQq;
    private readonly Button _tabWx;
    private readonly Button _tabPlatformQq;
    private readonly Button _tabPlatformNe;
    private readonly StackPanel _modeTabs;
    private readonly TextBlock _cookieHint;
    private readonly TextBox _cookie;
    private readonly DispatcherTimer _timer;

    private IQrLoginSession _session;
    private NetEaseBrowserQrSession _webSession;
    private int _shownQrVersion = -1;
    private int _qrRequestId;
    private bool _polling;
    private bool _closed;
    private bool _busyBrowser;
    private bool _wxMode;
    private string _platform;

    public Action<IMusicClient> OnLoggedIn;

    public LoginDialog(Window owner, string platform = "qq")
    {
        _platform = platform == "netease" ? "netease" : "qq";
        Title = "登录 · Naciro音乐下载器";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Theme.Bg;
        FontFamily = Theme.Font;

        var root = new StackPanel { Margin = new Thickness(26, 22, 26, 22) };
        root.Children.Add(Theme.Label("登录 Naciro音乐下载器", 20, Theme.Text, FontWeights.SemiBold));
        _subtitle = Theme.Label("用手机 QQ 或微信扫描下面的二维码，扫码后凭证加密存在本机，\n之后就不用再扫了。", 12, Theme.Muted);
        _subtitle.Margin = new Thickness(0, 8, 0, 0);
        _subtitle.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(_subtitle);

        // 平台切换：QQ 音乐 / 网易云音乐
        var platformTabs = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0)
        };
        _tabPlatformQq = Theme.Btn("QQ 音乐", () => SwitchPlatform("qq"));
        _tabPlatformNe = Theme.Btn("网易云音乐", () => SwitchPlatform("netease"));
        _tabPlatformNe.Margin = new Thickness(6, 0, 0, 0);
        platformTabs.Children.Add(_tabPlatformQq);
        platformTabs.Children.Add(_tabPlatformNe);
        root.Children.Add(platformTabs);

        // 登录方式切换：QQ 扫码 / 微信扫码（都直接在窗口里出二维码）
        _modeTabs = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0)
        };
        _tabQq = Theme.Btn("QQ 扫码", () => SwitchMode(false));
        _tabWx = Theme.Btn("微信扫码", () => SwitchMode(true));
        _tabWx.Margin = new Thickness(6, 0, 0, 0);
        _modeTabs.Children.Add(_tabQq);
        _modeTabs.Children.Add(_tabWx);
        root.Children.Add(_modeTabs);
        UpdateTabs();

        // 二维码区：图片 + 过期/加载中的遮罩（点遮罩也能刷新）
        _qrImage = new Image
        {
            Width = 196, Height = 196,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_qrImage, BitmapScalingMode.NearestNeighbor);
        _overlayText = Theme.Label("正在获取二维码…", 12, Theme.Muted, align: TextAlignment.Center);
        _overlay = new Border
        {
            Background = Theme.Brush("#F2FFFFFF"),
            Child = _overlayText,
            Cursor = Cursors.Hand,
            Visibility = Visibility.Visible
        };
        _overlay.MouseLeftButtonDown += (_, _) => { if (!_busyBrowser) StartQr(); };
        var qrBox = new Grid { Width = 196, Height = 196 };
        qrBox.Children.Add(_qrImage);
        qrBox.Children.Add(_overlay);
        var qrFrame = new Border
        {
            Width = 200, Height = 200,
            BorderBrush = Theme.BorderMid, BorderThickness = new Thickness(1),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0),
            Child = qrBox
        };
        root.Children.Add(qrFrame);

        _status = Theme.Label("正在获取二维码…", 12, Theme.Muted, align: TextAlignment.Center);
        _status.Margin = new Thickness(0, 10, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(_status);

        var buttons = new DockPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            LastChildFill = false
        };
        var cancel = Theme.Btn("取消", Close);
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(cancel);
        _refresh = Theme.Btn("刷新二维码", StartQr, primary: true);
        _browser = Theme.Btn("浏览器登录", StartBrowser);
        _browser.Margin = new Thickness(8, 0, 0, 0);
        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal };
        leftButtons.Children.Add(_refresh);
        leftButtons.Children.Add(_browser);
        buttons.Children.Add(leftButtons);
        root.Children.Add(buttons);

        root.Children.Add(Theme.With(Theme.HLine(), b => b.Margin = new Thickness(0, 18, 0, 0)));
        _cookieHint = Theme.Label("或者粘贴 y.qq.com 的完整 Cookie（开发者工具 → Network → 任意请求 → Request Headers → Cookie）",
            12, Theme.Muted);
        _cookieHint.Margin = new Thickness(0, 14, 0, 6);
        _cookieHint.TextWrapping = TextWrapping.Wrap;
        _cookieHint.HorizontalAlignment = HorizontalAlignment.Left;
        root.Children.Add(_cookieHint);
        _cookie = new TextBox
        {
            Height = 54, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = Theme.Font, FontSize = 12, BorderBrush = Theme.BorderMid,
            Background = Theme.Bg, Foreground = Theme.Text, CaretBrush = Theme.Text,
            Padding = new Thickness(8, 6, 8, 6),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _saveCookie = Theme.Btn("保存 Cookie", SaveCookie);
        _saveCookie.VerticalAlignment = VerticalAlignment.Top;
        _saveCookie.Margin = new Thickness(8, 0, 0, 0);
        var cookieRow = new Grid();
        cookieRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cookieRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_cookie, 0);
        Grid.SetColumn(_saveCookie, 1);
        cookieRow.Children.Add(_cookie);
        cookieRow.Children.Add(_saveCookie);
        root.Children.Add(cookieRow);

        root.Opacity = 0;
        root.RenderTransform = new TranslateTransform(0, 8);
        Content = root;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _timer.Tick += (_, _) => Tick();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        ApplyPlatformUi();
        Loaded += (_, _) => { Motion.PopIn(root, 8, 130); StartQr(); };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _session?.Dispose();
            _session = null;
            _webSession?.Dispose();
            _webSession = null;
        };
    }

    // ------------------------------------------------------------------ 软件内扫码
    private IQrLoginSession CreateSession()
    {
        // 只有 QQ 平台会走到这里（网易云在 StartQr 里已提前 return，走 NetEaseBrowserQrSession 网页扫码）
        return _wxMode ? WxQrLoginSession.Create() : QrLoginSession.Create();
    }

    private void SwitchPlatform(string platform)
    {
        platform = platform == "netease" ? "netease" : "qq";
        if (_platform == platform) return;
        _platform = platform;
        ApplyPlatformUi();
        StartQr();
    }

    private void ApplyPlatformUi()
    {
        StyleTab(_tabPlatformQq, _platform == "qq");
        StyleTab(_tabPlatformNe, _platform == "netease");
        bool ne = _platform == "netease";
        _modeTabs.Visibility = ne ? Visibility.Collapsed : Visibility.Visible;
        _browser.Visibility = Visibility.Visible;
        _subtitle.Text = ne
            ? "二维码直接显示在下方（后台用本机浏览器打开网易云官方登录页，不需要切换窗口）。\n用网易云音乐 App 扫码登录，凭证加密存在本机。"
            : "用手机 QQ 或微信扫描下面的二维码，扫码后凭证加密存在本机，\n之后就不用再扫了。";
        _cookieHint.Text = ne
            ? "或者粘贴 music.163.com 的完整 Cookie（需包含 MUSIC_U，开发者工具 → Network → 任意请求 → Request Headers → Cookie）"
            : "或者粘贴 y.qq.com 的完整 Cookie（开发者工具 → Network → 任意请求 → Request Headers → Cookie）";
    }

    private void SwitchMode(bool wx)
    {
        if (_wxMode == wx) return;
        _wxMode = wx;
        UpdateTabs();
        StartQr();
    }

    private void UpdateTabs()
    {
        StyleTab(_tabQq, !_wxMode);
        StyleTab(_tabWx, _wxMode);
    }

    private static void StyleTab(Button button, bool active)
    {
        button.Background = active ? Theme.PrimaryBg : Theme.Bg;
        button.Foreground = active ? Theme.PrimaryFg : Theme.Text;
        button.BorderBrush = active ? Theme.PrimaryBg : Theme.BorderMid;
    }

    private void StartQr()
    {
        if (_closed) return;
        _busyBrowser = false;
        _timer.Stop();
        _session?.Dispose();
        _session = null;
        _webSession?.Dispose();
        _webSession = null;
        _shownQrVersion = -1;
        _polling = false;
        _refresh.IsEnabled = false;
        _browser.IsEnabled = true;
        _qrImage.Source = null;
        SetOverlay(true, "正在获取二维码…");
        _status.Foreground = Theme.Muted;
        _status.Text = "正在获取二维码…";
        var wx = _wxMode;
        var platform = _platform;
        var requestId = ++_qrRequestId;
        if (platform == "netease")
        {
            // 网易云：后台用无窗口 Edge 打开官方网页，二维码直接显示在窗口里（不切软件、避开 8821 风控）
            _status.Text = "正在打开网易云登录页…";
            Runtime.Run(() => NetEaseBrowserQrSession.Start(), session =>
            {
                if (_closed || platform != _platform || requestId != _qrRequestId) { session.Dispose(); return; }
                _webSession = session;
                _refresh.IsEnabled = true;
                ShowWebQr(session);
                _status.Foreground = Theme.Muted;
                _status.Text = session.Hint;
                _timer.Start();
            }, exc =>
            {
                if (_closed || platform != _platform || requestId != _qrRequestId) return;
                _refresh.IsEnabled = true;
                SetOverlay(true, "获取失败\n点击重试");
                _status.Foreground = Theme.Err;
                _status.Text = FriendlyError.Describe(exc);
            });
            return;
        }
        Runtime.Run(() => CreateSession(), session =>
        {
            if (_closed || wx != _wxMode || platform != _platform || requestId != _qrRequestId) { session.Dispose(); return; }
            _session = session;
            _refresh.IsEnabled = true;
            _qrImage.Source = ToImage(session.QrPng);
            SetOverlay(false, "");
            _status.Foreground = Theme.Muted;
            _status.Text = session.Hint;
            _timer.Start();
        }, exc =>
        {
            if (_closed || requestId != _qrRequestId) return;
            _refresh.IsEnabled = true;
            SetOverlay(true, "获取失败\n点击重试");
            _status.Foreground = Theme.Err;
            _status.Text = FriendlyError.Describe(exc);
        });
    }

    private void ShowWebQr(NetEaseBrowserQrSession session)
    {
        if (session == null || session.QrVersion == _shownQrVersion) return;
        _shownQrVersion = session.QrVersion;
        if (session.QrPng.Length > 0)
        {
            _qrImage.Source = ToImage(session.QrPng);
            SetOverlay(false, "");
        }
    }

    private void Tick()
    {
        if (_closed || _busyBrowser || _polling) return;
        if (_webSession != null)
        {
            _polling = true;
            var web = _webSession;
            Runtime.Run(() => web.Poll(), state =>
            {
                if (web != _webSession) return;
                _polling = false;
                ShowWebQr(web);
                ApplyState(state, web.Message);
            }, exc =>
            {
                if (web != _webSession) return;
                _polling = false;
                _timer.Stop();
                _status.Foreground = Theme.Err;
                _status.Text = FriendlyError.Describe(exc);
                SetOverlay(true, "点击重试");
            });
            return;
        }
        if (_session == null) return;
        _polling = true;
        var session = _session;
        Runtime.Run(() => session.Poll(), state =>
        {
            if (session != _session) return;
            _polling = false;
            ApplyState(state, session.Message);
        }, exc =>
        {
            if (session != _session) return;
            _polling = false;
            _timer.Stop();
            _status.Foreground = Theme.Err;
            _status.Text = FriendlyError.Describe(exc);
            SetOverlay(true, "点击重试");
        });
    }

    private void ApplyState(QrLoginState state, string message)
    {
        switch (state)
        {
            case QrLoginState.Waiting:
                _status.Foreground = Theme.Muted;
                _status.Text = string.IsNullOrEmpty(message) ? (_webSession?.Hint ?? _session?.Hint ?? "") : message;
                break;
            case QrLoginState.Scanned:
                _status.Foreground = Theme.Ok;
                _status.Text = "已扫描，请在手机上确认登录";
                SetOverlay(false, "");
                break;
            case QrLoginState.Expired:
                _timer.Stop();
                _status.Foreground = Theme.Muted;
                _status.Text = string.IsNullOrEmpty(message) ? "二维码已过期，请点击刷新" : message;
                SetOverlay(true, "二维码已过期\n点击刷新");
                break;
            case QrLoginState.Failed:
                _timer.Stop();
                _status.Foreground = Theme.Err;
                _status.Text = string.IsNullOrEmpty(message) ? "扫码登录失败，请点击刷新重试" : message;
                SetOverlay(true, "点击刷新");
                break;
            case QrLoginState.Success:
                _timer.Stop();
                _status.Foreground = Theme.Ok;
                _status.Text = "登录成功";
                SetOverlay(true, "登录成功");
                if (_webSession != null) SaveWebAndFinish(_webSession);
                else SaveQrAndFinish();
                break;
        }
    }

    private void SaveWebAndFinish(NetEaseBrowserQrSession session)
    {
        Runtime.Run(() =>
        {
            var path = session.Save();
            if (ReferenceEquals(session, _webSession)) _webSession = null;
            session.Dispose();
            return path;
        }, _ => Finish(), exc =>
        {
            if (_closed) return;
            StartQr();
            _status.Foreground = Theme.Err;
            _status.Text = $"登录了，但保存凭证失败：{FriendlyError.Describe(exc)}";
        });
    }

    private void SaveQrAndFinish()
    {
        var session = _session;
        Runtime.Run(() =>
        {
            var path = session.Save();
            session.Dispose();
            return path;
        }, _ => Finish(), exc =>
        {
            StartQr();
            _status.Foreground = Theme.Err;
            _status.Text = $"登录了，但保存凭证失败：{FriendlyError.Describe(exc)}";
        });
    }

    private void SetOverlay(bool show, string text)
    {
        _overlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _overlayText.Text = text;
        _overlayText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static BitmapImage ToImage(byte[] png)
    {
        var img = new BitmapImage();
        using (var ms = new MemoryStream(png))
        {
            img.BeginInit();
            img.StreamSource = ms;
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.EndInit();
        }
        img.Freeze();
        return img;
    }

    // ------------------------------------------------------------------ 浏览器扫码（后路）
    private void StartBrowser()
    {
        if (_busyBrowser) return;
        _busyBrowser = true;
        _qrRequestId++;
        _timer.Stop();
        _session?.Dispose();
        _session = null;
        _webSession?.Dispose();
        _webSession = null;
        _shownQrVersion = -1;
        _refresh.IsEnabled = false;
        _browser.IsEnabled = false;
        _status.Foreground = Theme.Muted;
        _status.Text = "正在启动浏览器…";
        var platform = _platform;
        Runtime.Run(
            () =>
            {
                Action<int> tick = sec => Runtime.Post(() =>
                {
                    if (!_busyBrowser || platform != _platform) return;
                    _status.Text = $"浏览器已打开（{sec}s）。在页面里完成登录，这边会自动接上。";
                });
                if (platform == "netease") NetEaseAuth.LoginWithBrowser(timeoutSec: 300, onTick: tick);
                else Auth.LoginWithBrowser(timeoutSec: 300, onTick: tick);
            },
            () => Finish(),
            exc =>
            {
                _busyBrowser = false;
                _refresh.IsEnabled = true;
                _browser.IsEnabled = true;
                _status.Foreground = Theme.Err;
                _status.Text = FriendlyError.Describe(exc);
            });
    }

    // ------------------------------------------------------------------ 粘贴 Cookie（后路）
    private void SaveCookie()
    {
        var raw = _cookie.Text.Trim();
        if (string.IsNullOrEmpty(raw)) { _status.Text = "还没粘东西"; _status.Foreground = Theme.Err; return; }
        var platform = _platform;
        Runtime.Run(() => platform == "netease"
                ? NetEaseAuth.LoginWithCookie(raw)
                : Auth.LoginWithCookie(raw),
            _ => Finish(),
            exc => { _status.Foreground = Theme.Err; _status.Text = FriendlyError.Describe(exc); });
    }

    private void Finish()
    {
        if (_closed) return;
        _timer.Stop();
        _status.Foreground = Theme.Ok;
        _status.Text = "登录成功";
        var platform = _platform;
        Runtime.Run<IMusicClient>(() => platform == "netease"
                ? (IMusicClient)NetEaseAuth.LoadClient()
                : Auth.LoadClient(),
            client =>
            {
                Close();
                OnLoggedIn?.Invoke(client);
            },
            exc =>
            {
                _status.Foreground = Theme.Err;
                _status.Text = $"登录了，但读取凭证失败：{FriendlyError.Describe(exc)}";
            });
    }
}

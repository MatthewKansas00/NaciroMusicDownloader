using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NaciroMusic.Gui.Tk;

namespace NaciroMusic.Gui;

/// <summary>
/// 左侧栏。坐标取自 layout.json 里 chrome 部分的实测值（设备像素）：
/// 品牌 27/32、导航项 11/121 起每隔 51~52 一格、账号区 0/866 起 96 高。
/// 之前这里是 WPF 的 Button/StackPanel 堆出来的，字号和间距都对不上；
/// 现在和页面一样走自绘画布。
/// </summary>
public sealed class SidebarView : UserControl
{
    private readonly TkCanvas _cv = new();
    private readonly (string key, string text)[] _items =
    {
        ("export", "我的歌单"),
        ("search", "搜索歌曲"),
        ("queue", "下载队列"),
    };

    // 原版 NavItem 的高度取决于标题行高：选中的那项换 F_BODY_B（行高 24），
    // 所以它是 50，其余 49；项之间 pady=(0, px(2)=2)。整列从 y=121 开始。
    private const int NavTop = 121, NavActiveH = 50, NavIdleH = 49, NavGap = 2;

    private string _active = "export";
    private string _hover;
    private bool _loggedIn;
    private string _uin = "";
    private string _platform = "qq";

    public event Action<string> Navigate;
    public event Action AccountClick;
    public event Action PlatformClick;
    public event Action AboutClick;

    private static Brush B(string hex) => Theme.Brush(hex);

    public SidebarView()
    {
        Content = _cv;
        _cv.Build = Build;
        _cv.Wheel = _ => { };
        Loaded += (_, _) => _cv.Refresh();
    }

    public void SetActive(string key)
    {
        _active = key;
        _cv.Refresh();
    }

    public void SetAccount(bool ok, string uin, string platform = "qq")
    {
        _loggedIn = ok;
        _uin = uin ?? "";
        if (!string.IsNullOrEmpty(platform)) _platform = platform;
        _cv.Refresh();
    }

    public void SetPlatform(string platform)
    {
        _platform = platform == "netease" ? "netease" : "qq";
        _cv.Refresh();
    }

    private void Build(TkScene g)
    {
        g.Fill(0, 0, 265, 962, B("#FBFBFB"));
        g.Fill(265, 0, 1, 962, B("#ECECEC"));

        g.Text(30, 48, "Naciro音乐下载器", Metrics.H1, B("#171717"));
        g.Text(30, 83, "Music Downloader", Metrics.Meta, B("#BDBDBD"));
        // 点击品牌区（标题 + 副标题）进入「关于…」界面
        g.Hit(0, 16, 265, 88, () => AboutClick?.Invoke(), null, Cursors.Hand);

        int y = NavTop;
        foreach (var (key, text) in _items)
        {
            bool active = key == _active;
            bool hover = key == _hover;
            int h = active ? NavActiveH : NavIdleH;
            g.Fill(11, y, 243, h, active ? B("#F0F0F0") : hover ? B("#F4F4F4") : B("#FBFBFB"));
            if (active) g.Fill(11, y, 2, h, B("#111111"));
            // 文字缩进：2px 选中条 + px(15)=19 的 Label padx + Label 自身 padx=1
            g.Text(34, y + h / 2, text, active ? Metrics.BodyB : Metrics.Body,
                active ? B("#171717") : B("#8C8C8C"));
            g.Hit(11, y, 243, h, () => Navigate?.Invoke(key),
                on => { _hover = on ? key : null; _cv.Refresh(); }, Cursors.Hand);
            y += h + NavGap;
        }

        // 平台切换条（账号区上方，y=826..866）：点一下在 QQ 音乐 / 网易云音乐之间切换
        bool ne = _platform == "netease";
        g.Fill(0, 826, 265, 40, B("#FBFBFB"));
        g.Fill(0, 826, 265, 1, B("#ECECEC"));
        g.Text(30, 846, $"平台：{(ne ? "网易云音乐" : "QQ 音乐")}", Metrics.MetaB, B("#171717"));
        g.Text(230, 846, "⇄", Metrics.Body, B("#8C8C8C"));
        g.Hit(0, 826, 265, 40, () => PlatformClick?.Invoke(), null, Cursors.Hand);

        // 账号区（贴底）：原版 0/866 起 265x96，上方 1px 分隔线
        g.Fill(0, 866, 265, 96, B("#FBFBFB"));
        g.Fill(0, 866, 265, 1, B("#ECECEC"));
        g.Oval(26, 913, 9, 9, B(_loggedIn ? "#1E7C51" : "#BDBDBD"));
        g.Text(49, 900, _loggedIn ? "已登录" : "未登录", Metrics.Body, B("#171717"));
        var sub = !_loggedIn
            ? "点此登录"
            : string.IsNullOrEmpty(_uin) ? "账号"
            : ne ? $"网易云 · {Theme.Clip(_uin, 14)}" : $"账号 {Theme.Clip(_uin, 18)}";
        g.Text(49, 930, sub, Metrics.Meta, B("#BDBDBD"));
        g.Text(230, 914, "›", Metrics.Body, B("#BDBDBD"));
        g.Hit(0, 866, 265, 96, () => AccountClick?.Invoke(), null, Cursors.Hand);
    }
}

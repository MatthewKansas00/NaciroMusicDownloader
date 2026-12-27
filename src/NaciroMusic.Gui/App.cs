using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

public sealed class App : Application, IAppHost
{
    public new static App Current => Application.Current as App;

    /// <summary>当前平台客户端：QQ 音乐或网易云音乐（都实现 IMusicClient）。</summary>
    public IMusicClient Client { get; set; }
    /// <summary>当前平台："qq" / "netease"。</summary>
    public string Platform { get; private set; } = "qq";
    public DownloadCenter Download { get; private set; }
    public MainWindow Window { get; private set; }
    public JsonObjectStub Prefs { get; } = new();

    public static string PlatformName(string platform) => platform == "netease" ? "网易云音乐" : "QQ 音乐";
    private static string NormalizePlatform(string platform) => platform == "netease" ? "netease" : "qq";

    [STAThread]
    private static void Main()
    {
        // 仅供自动化截图/远程桌面抓图用：软件渲染可被 GDI/PrintWindow 捕获。
        // 默认保持硬件加速，正常使用时屏幕外观完全一致。
        if (Environment.GetEnvironmentVariable("QQM_SOFTWARE_RENDER") == "1")
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.Resources.Add(typeof(System.Windows.Controls.Primitives.ScrollBar), Theme.ThinScrollBar());
        app.Run(new MainWindow());
    }

    public void Attach(MainWindow window)
    {
        Window = window;
        Download = new DownloadCenter(this);
        // 外观主题：读偏好 + 跟随系统（含监听系统深浅色变化实时切换）
        _theme = new ThemeManager(this);
        _theme.Initialize();
        Window.ApplyTheme();   // 窗口已建好，按主题上一次色
        // 挂着不关时定时看一眼：musickey 3 天过期，快到期就自动换新的，不用重新扫码
        _keepAlive = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _keepAlive.Tick += (_, _) => KeepAlive();
        _keepAlive.Start();
        Platform = NormalizePlatform(Jsonx.Str(Store.Load(), "platform"));
        Window.SetPlatform(Platform);
        Runtime.Run(() => LoadPlatformClient(Platform), c => ClientReady(c),
            exc =>
            {
                Client = null;
                Window.SetAccount(false, "", Platform);
                if (exc is not AuthError) Toast(FriendlyError.Describe(exc), "err");
            });

        CheckUpdate();
    }

    /// <summary>
    /// 启动后静默检查一次更新：从 GitHub Releases 拉最新版本比对，
    /// 有新版才弹窗询问；无网络 / 被墙 / 限流 / 无更新一律静默忽略。
    /// </summary>
    private void CheckUpdate()
    {
        Runtime.Run(() => UpdateChecker.CheckLatest(),
            info =>
            {
                if (info == null) return;
                var dialog = new UpdateDialog(Window, info);
                dialog.ShowDialog();
            },
            _ => { });
    }

    private DispatcherTimer _keepAlive;
    private ThemeManager _theme;

    /// <summary>外观主题管理器（设置窗口 / 系统跟随共用）。</summary>
    public ThemeManager AppTheme => _theme;

    private static IMusicClient LoadPlatformClient(string platform)
        => platform == "netease" ? (IMusicClient)NetEaseAuth.LoadClient() : Auth.LoadClient();

    /// <summary>30 分钟一次的保活：QQ 凭证快到期（不足 24 小时）就续期，顺带把 90 天的刷新窗口往后推。</summary>
    private void KeepAlive()
    {
        var client = Client as QQMusicClient;
        if (client == null) return;
        Runtime.Run(() =>
        {
            if (!SessionRefresh.NeedsRefresh(client.T.CookieSnapshot())) return false;
            return SessionRefresh.TryRefresh(client, out _);
        }, refreshed =>
        {
            if (!refreshed || !ReferenceEquals(Client, client)) return;
            try
            {
                System.IO.File.AppendAllText(Config.LogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 登录凭证已自动续期\n");
            }
            catch { }
        }, _ => { });
    }

    public void ClientReady(IMusicClient client, bool fresh = false)
    {
        if (client is QQMusicClient qq)
        {
            // 先让服务端确认凭证仍有效；已过期但刷新令牌还在时，自动续期一次再验。
            // musickey 过期后歌单照常读、只有下载取地址才被拒——不先探一次，界面会一直显示"已登录"却下不了 VIP 歌。
            Runtime.Run(() =>
            {
                if (Auth.SessionAlive(qq)) return true;
                if (SessionRefresh.TryRefresh(qq, out _) && Auth.SessionAlive(qq)) return true;
                return false;
            },
                alive =>
                {
                    if (!alive)
                    {
                        try { qq.Dispose(); } catch { }
                        HandleAuthError(fresh
                            ? "登录没有生效：服务端不认这份凭证，请改用「浏览器登录」或重新扫码"
                            : "登录已过期，请扫码重新登录");
                        return;
                    }
                    ApplyClient(qq, "登录成功");
                },
                _ => ApplyClient(qq, "登录成功"));
            return;
        }
        if (client is NetEaseClient ne)
        {
            Runtime.Run(() => NetEaseAuth.SessionAlive(ne), alive =>
            {
                if (!alive)
                {
                    try { ne.Dispose(); } catch { }
                    HandleAuthError(fresh
                        ? "登录没有生效：服务端不认这份凭证，请重新扫码登录"
                        : "登录已过期，请扫码重新登录");
                    return;
                }
                ApplyClient(ne, "登录成功");
            }, _ => ApplyClient(ne, "登录成功"));
            return;
        }
        if (client != null) ApplyClient(client, "登录成功");
    }

    private void ApplyClient(IMusicClient client, string toast)
    {
        Download.SetClient(client);   // 先停旧引擎（旧账号凭证），再释放旧客户端
        Client?.Dispose();
        Client = client;
        Platform = NormalizePlatform(client?.Platform ?? Platform);
        Store.Save(("platform", Platform));
        Window.SetPlatform(Platform);
        Window.SetAccount(client != null, client?.Uin ?? "", Platform);
        Window.OnClient(client);
        Toast(toast);
        // 登录/切换后异步预取昵称头像，写回本地缓存（下次启动直接读，不用联网）
        RefreshProfile(client);
    }

    /// <summary>登录成功后异步拉取昵称 / 头像 URL，写回账号库与 session 缓存。失败静默忽略。</summary>
    private void RefreshProfile(IMusicClient client)
    {
        if (client == null) return;
        var uin = client.Uin;
        var platform = client.Platform;
        Runtime.Run(() => client.UserInfo(), info =>
        {
            if (ReferenceEquals(Client, client) == false && Client != null) return;
            var nick = Jsonx.Str(info, "nick");
            var avatar = Jsonx.Str(info, "avatar");
            if (string.IsNullOrWhiteSpace(nick) && string.IsNullOrWhiteSpace(avatar)) return;
            if (platform == "netease")
                NetEaseAccounts.UpdateProfile(uin, nick, avatar);
            else
                Accounts.UpdateProfile(uin, nick, avatar);
            // 缓存写好后刷新侧栏与账号浮层，让头像昵称立即生效
            Window.SetAccount(client != null, uin, platform);
        }, _ => { });
    }

    /// <summary>侧栏平台切换：QQ 音乐 ↔ 网易云音乐。</summary>
    public void TogglePlatform() => SetPlatform(Platform == "qq" ? "netease" : "qq");

    public void SetPlatform(string platform)
    {
        platform = NormalizePlatform(platform);
        if (platform == Platform) return;
        Platform = platform;
        Store.Save(("platform", platform));
        Window.SetPlatform(platform);
        var hadLive = Download.HasLive;
        Runtime.Run(() => LoadPlatformClient(platform),
            client => ApplyClient(client, hadLive
                ? $"已切换到{PlatformName(platform)}，进行中的下载已停止"
                : $"已切换到{PlatformName(platform)}"),
            exc =>
            {
                Client?.Dispose();
                Client = null;
                Download.DropClient();
                Window.SetAccount(false, "", platform);
                Window.OnClient(null);
                if (exc is AuthError) OpenLogin();
                else Toast(FriendlyError.Describe(exc), "err");
            });
    }

    /// <summary>切到账号库里另一个已保存账号：写 session.bin → 重新加载客户端 → 各页刷新。</summary>
    public void SwitchAccount(string uin)
    {
        if (string.IsNullOrEmpty(uin)) return;
        var platform = Platform;
        var hadLive = Download.HasLive;
        Runtime.Run(() =>
        {
            if (platform == "netease")
            {
                if (!NetEaseAccounts.SwitchTo(uin)) throw new AuthError("这个账号的登录凭证找不到了，请重新扫码登录");
                return (IMusicClient)NetEaseAuth.LoadClient();
            }
            if (!Accounts.SwitchTo(uin)) throw new AuthError("这个账号的登录凭证找不到了，请重新扫码登录");
            return (IMusicClient)Auth.LoadClient();
        }, client => ApplyClient(client, hadLive ? $"已切换到账号 {uin}，进行中的下载已停止" : $"已切换到账号 {uin}"),
        exc => Toast(FriendlyError.Describe(exc), "err"));
    }

    /// <summary>
    /// 移除一个已保存账号。删的是当前账号时：清掉 session，自动切到剩下最近的那个；
    /// 一个都不剩就回到未登录状态。非当前账号只删库里的那份凭证。
    /// </summary>
    public void RemoveAccount(string uin)
    {
        if (string.IsNullOrEmpty(uin)) return;
        if (Platform == "netease")
        {
            var activeNe = NetEaseAccounts.ActiveUin;
            if (!string.Equals(uin, activeNe, StringComparison.Ordinal))
            {
                NetEaseAccounts.Remove(uin);
                Toast($"已移除账号 {uin}");
                return;
            }
            NetEaseAccounts.Remove(uin);
            NetEaseAuth.Clear();
            var nextNe = NetEaseAccounts.List().FirstOrDefault(a => !string.Equals(a.Uin, uin, StringComparison.Ordinal));
            if (nextNe != null) SwitchAccount(nextNe.Uin);
            else Logout();
            return;
        }
        var active = Accounts.ActiveUin;
        if (!string.Equals(uin, active, StringComparison.Ordinal))
        {
            Accounts.Remove(uin);
            Toast($"已移除账号 {uin}");
            return;
        }
        Accounts.Remove(uin);
        AuthStore.Clear();
        var next = Accounts.List().FirstOrDefault(a => !string.Equals(a.Uin, uin, StringComparison.Ordinal));
        if (next != null) Activate(next.Uin, $"已移除账号 {uin}，切换到账号 {next.Uin}");
        else Logout();
    }

    private void Activate(string uin, string toast)
    {
        bool hadLive = Download.HasLive;
        Runtime.Run(() =>
        {
            if (!Accounts.SwitchTo(uin)) throw new AuthError("这个账号的登录凭证找不到了，请重新扫码登录");
            return Auth.LoadClient();
        }, client => ApplyClient(client, hadLive ? $"{toast}，进行中的下载已停止" : toast),
        exc => Toast(FriendlyError.Describe(exc), "err"));
    }

    /// <summary>点侧栏底部账号区：没登录也没存过账号就直接开登录窗；否则开账号切换面板。</summary>
    public void AccountClick(FrameworkElement anchor)
    {
        if (Window.IsAccountMenuOpen) { Window.CloseAccountMenu(); return; }
        var accounts = Platform == "netease" ? NetEaseAccounts.List() : Accounts.List();
        if (accounts.Count == 0) { OpenLogin(); return; }
        Window.ShowAccountMenu(accounts, Client != null);
    }

    public void HandleAuthError(string message = "")
    {
        Client = null;
        Download.DropClient();
        Window.SetAccount(false, "", Platform);
        Window.OnClient(null);
        Toast(string.IsNullOrEmpty(message) ? "登录已过期，请重新登录" : message, "err");
    }

    public void Logout()
    {
        if (Platform == "netease")
        {
            var activeNe = NetEaseAccounts.ActiveUin;
            if (!string.IsNullOrEmpty(activeNe)) NetEaseAccounts.Remove(activeNe);
            NetEaseAuth.Clear();
        }
        else
        {
            var active = Accounts.ActiveUin;
            if (!string.IsNullOrEmpty(active)) Accounts.Remove(active); // 退出 = 删掉当前账号本机凭证
            AuthStore.Clear();
        }
        Client?.Dispose();
        Client = null;
        Download.DropClient();
        Window.SetAccount(false, "", Platform);
        Window.OnClient(null);
        Toast("已退出登录");
    }

    public void OpenLogin()
    {
        Window.CloseAccountMenu();
        var dialog = new LoginDialog(Window, Platform) { OnLoggedIn = c => ClientReady(c, true) };
        dialog.ShowDialog();
    }

    public void Toast(string text, string kind = "info")
    {
        Window?.ShowToast(text, kind);
    }
}

/// <summary>仅用于给页面传一个稳定的偏好入口；真正数据仍从 Store.Load() 读取。</summary>
public sealed class JsonObjectStub { }

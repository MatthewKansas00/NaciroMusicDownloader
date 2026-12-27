using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

public sealed class MainWindow : Window, IAppHost
{
    private readonly Grid _content = new();
    private readonly Grid _root = new();
    private readonly Canvas _overlay = new() { ClipToBounds = true };
    private WindowPopover _popover;
    private readonly Dictionary<string, UserControl> _pages = new(StringComparer.Ordinal);
    private readonly SidebarView _side = new();
    private readonly AccountMenu _accountMenu = new();
    private readonly Border _toast = new();
    private readonly TextBlock _toastText = Theme.Label("", 12, Brushes.White);
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.4) };
    private string _active = "";

    IMusicClient IAppHost.Client => App.Current.Client;

    private const int ClientW = 1450, ClientH = 962;

    public MainWindow()
    {
        Title = "Naciro音乐下载器";
        Width = 1160; Height = 770;
        MinWidth = 1000; MinHeight = 660;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Theme.Bg;
        FontFamily = Theme.Font;
        Icon = CreateIcon();

        _side.Navigate += ShowPage;
        _side.AccountClick += () => App.Current.AccountClick(_side);
        _side.PlatformClick += () => App.Current.TogglePlatform();
        _side.AboutClick += ShowAbout;
        _side.SettingsClick += ShowSettings;

        var root = _root;
        // 侧栏 265 设备像素 + 1px 分隔线 = 266px = 212.8 DIP；
        // 总客户区固定 1450x962 物理像素，右边页面区就正好是 1184。
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(266 / 1.25) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Grid.SetColumn(_side, 0);
        root.Children.Add(_side);

        var main = new Grid { Background = Theme.Bg };
        Grid.SetColumn(main, 1);
        main.Children.Add(_content);
        root.Children.Add(main);

        BuildToast(main);
        Content = root;

        // 账号切换浮层：贴左下角，在侧栏账号区上方弹出（Margin 9/8 = 设备像素 12/10）
        Grid.SetColumnSpan(_accountMenu, 2);
        _accountMenu.HorizontalAlignment = HorizontalAlignment.Left;
        _accountMenu.VerticalAlignment = VerticalAlignment.Bottom;
        _accountMenu.Margin = new Thickness(9, 0, 0, 10);
        root.Children.Add(_accountMenu);

        // 弹出面板层：盖在整窗最上面，Canvas 自身没底色不挡点击
        Grid.SetColumnSpan(_overlay, 2);
        root.Children.Add(_overlay);

        // 点浮层外面 / 按 Esc / 窗口尺寸变了都收起
        PreviewMouseDown += (_, e) =>
        {
            if (_popover != null && !Inside(e.OriginalSource as DependencyObject, _popover.Card))
            {
                var pt = e.GetPosition(root);
                var a = _popover.Anchor;
                bool inAnchor = pt.X >= a.Left && pt.X <= a.Right && pt.Y >= a.Top && pt.Y <= a.Bottom;
                if (!inAnchor) ClosePopover();
            }
            if (_accountMenu.Visibility != Visibility.Visible) return;
            if (e.OriginalSource is DependencyObject node && Inside(node, _accountMenu)) return;
            var p = e.GetPosition(_side);
            // 账号区贴底（侧栏高度 - 96 设备像素），点这里不关菜单交给侧栏自己处理
            double accTop = _side.ActualHeight - 96 / 1.25;
            if (p.X >= 0 && p.Y >= accTop && p.X * 1.25 < 266) return;
            CloseAccountMenu();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_popover != null) { ClosePopover(); e.Handled = true; }
            else CloseAccountMenu();
        };
        SizeChanged += (_, _) => { ClosePopover(); CloseAccountMenu(); };

        _toastTimer.Tick += (_, _) => _toast.Visibility = Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            ForceClientSize();
            ShowPage("export");
            App.Current.Attach(this);
        };
        Closing += (_, _) => App.Current.Download?.Shutdown();
    }

    private static ImageSource CreateIcon()
    {
        try
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
            if (File.Exists(path)) return new System.Windows.Media.Imaging.BitmapImage(new Uri(path));
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------ 客户区尺寸
    // 原版 Tk 窗口的客户区是 1450x962 设备像素（tools/layout/layout.json 实测），
    // 参照截图也是这个尺寸。WPF 的 Width/Height 含非客户区（边框 + 标题栏），
    // 所以先量出实际客户区，再按差值补回去，让客户区落在这个精确尺寸上。
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    // 深色标题栏：Win10 1903+ / Win11 通过 DWMWA_USE_IMMERSIVE_DARK_MODE 让系统自绘标题栏跟随深色。
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    /// <summary>按当前主题设置系统标题栏的深/浅色（旧系统不支持时静默忽略）。</summary>
    private void ApplyTitleBarTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = Theme.IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch { }
    }

    private void ForceClientSize()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var cr)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double haveW = cr.Right / dpi.DpiScaleX, haveH = cr.Bottom / dpi.DpiScaleY;
        double wantW = ClientW / dpi.DpiScaleX, wantH = ClientH / dpi.DpiScaleY;

        if (Math.Abs(haveW - wantW) >= 0.5 || Math.Abs(haveH - wantH) >= 0.5)
        {
            Width += wantW - haveW;
            Height += wantH - haveH;
        }
    }

    private void BuildToast(Grid main)
    {
        _toast.Background = Theme.ToastBg;
        _toast.CornerRadius = new CornerRadius(2);
        _toast.Padding = new Thickness(15, 9, 15, 9);
        _toast.HorizontalAlignment = HorizontalAlignment.Center;
        _toast.VerticalAlignment = VerticalAlignment.Bottom;
        _toast.Margin = new Thickness(0, 0, 0, 26);
        _toast.Visibility = Visibility.Collapsed;
        _toast.Child = _toastText;
        main.Children.Add(_toast);
    }

    public void ShowPage(string key)
    {
        ClosePopover();
        if (!_pages.TryGetValue(key, out var page))
        {
            page = key switch
            {
                "search" => new SearchView(),
                "queue" => new QueueView(),
                _ => new ExportView()
            };
            _pages[key] = page;
            _content.Children.Add(page);
            (page as IClientAware)?.OnClient(App.Current.Client);
        }
        foreach (var child in _content.Children.OfType<UserControl>())
            child.Visibility = ReferenceEquals(child, page) ? Visibility.Visible : Visibility.Collapsed;
        _active = key;
        _side.SetActive(key);
        (page as IPageAware)?.OnShow();
    }

    public void ShowToast(string text, string kind)
    {
        bool wasVisible = _toast.Visibility == Visibility.Visible;
        var brush = kind switch { "ok" => Theme.Ok, "err" => Theme.Err, "warn" => Theme.Warn, _ => Theme.ToastBg };
        _toast.Background = brush;
        _toastText.Text = Theme.Clip(text ?? "", 70);
        _toast.Visibility = Visibility.Visible;
        if (!wasVisible) Motion.PopIn(_toast, 6, 110);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void SetAccount(bool ok, string uin, string platform = "qq")
    {
        _side.SetAccount(ok, uin, platform);
    }

    public void SetPlatform(string platform) => _side.SetPlatform(platform);

    /// <summary>主题切换后刷新全界面：窗口底色、标题栏、侧栏、三个页面自绘区、账号浮层。</summary>
    public void ApplyTheme()
    {
        Background = Theme.Bg;
        ApplyTitleBarTheme();
        (_side as IThemeAware)?.OnThemeChanged();
        foreach (var page in _pages.Values.OfType<IThemeAware>())
            page.OnThemeChanged();
        // 账号浮层是构造时固化的底色，主题变了要重取；打开时才可见，Show 里会再取一次，
        // 这里兜底刷新一下它本身的外框色。
        _accountMenu.RefreshTheme();
    }

    private void ShowAbout()
    {
        new AboutDialog(this) { Owner = this }.ShowDialog();
    }

    private void ShowSettings()
    {
        new SettingsDialog(this) { Owner = this }.ShowDialog();
    }

    // ------------------------------------------------------------ 账号切换浮层
    public bool IsAccountMenuOpen => _accountMenu.Visibility == Visibility.Visible;

    public void ShowAccountMenu(IReadOnlyList<AccountInfo> accounts, bool loggedIn)
    {
        _accountMenu.SwitchTo = App.Current.SwitchAccount;
        _accountMenu.Remove = App.Current.RemoveAccount;
        _accountMenu.LoginOther = App.Current.OpenLogin;
        _accountMenu.Logout = App.Current.Logout;
        _accountMenu.Show(accounts, loggedIn);
        Motion.PopIn(_accountMenu, 6, 120);
    }

    public void CloseAccountMenu() => _accountMenu.Hide();

    // ------------------------------------------------------------ 弹出面板层
    public FrameworkElement Root => _root;

    public WindowPopover ShowPopover(FrameworkElement owner, Rect anchorDev, UIElement content,
        double widthDip, bool alignLeft, Thickness padding, Action onClosed = null)
    {
        ClosePopover();
        var pop = new WindowPopover(this, owner, anchorDev, content, widthDip, alignLeft, padding, onClosed);
        _popover = pop;
        _overlay.Children.Add(pop.Card);
        pop.Place();
        return pop;
    }

    internal void RemovePopover(WindowPopover pop)
    {
        _overlay.Children.Remove(pop.Card);
        if (ReferenceEquals(_popover, pop)) _popover = null;
    }

    public void ClosePopover() => _popover?.Close();

    private static bool Inside(DependencyObject node, DependencyObject container)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, container)) return true;
            node = node is Visual || node is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    public void OnClient(IMusicClient client)
    {
        foreach (var page in _pages.Values.OfType<IClientAware>()) page.OnClient(client);
    }

    void IAppHost.Toast(string text, string kind) => ShowToast(text, kind);
    void IAppHost.HandleAuthError(string message) => App.Current.HandleAuthError(message);
}

public interface IClientAware { void OnClient(IMusicClient client); }
public interface IPageAware { void OnShow(); }
public interface IThemeAware { void OnThemeChanged(); }

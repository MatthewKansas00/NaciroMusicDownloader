using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>
/// 点侧栏账号区弹出的账号切换面板。它是主窗口里的浮层（不是独立 Popup），
/// 坐标直接跟随窗口布局，不受 125% DPI 下 Popup 偏移问题的干扰。
/// </summary>
public sealed class AccountMenu : Border
{
    public Action<string> SwitchTo;
    public Action<string> Remove;
    public Action LoginOther;
    public Action Logout;

    public AccountMenu()
    {
        Width = 232;
        RefreshTheme();
        Padding = new Thickness(6);
        Visibility = Visibility.Collapsed;
        Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.14, Color = Colors.Black };
    }

    /// <summary>外框底色/边框随当前主题重取（构造时与主题切换后都会调用）。</summary>
    public void RefreshTheme()
    {
        Background = Theme.Bg;
        BorderBrush = Theme.BorderMid;
        BorderThickness = new Thickness(1);
    }

    public void Show(IReadOnlyList<AccountInfo> accounts, bool loggedIn)
    {
        RefreshTheme();
        Child = Build(accounts, loggedIn);
        Visibility = Visibility.Visible;
    }

    public void Hide()
    {
        Visibility = Visibility.Collapsed;
        Child = null;
    }

    private UIElement Build(IReadOnlyList<AccountInfo> accounts, bool loggedIn)
    {
        var root = new StackPanel();
        foreach (var acc in accounts) root.Children.Add(MakeRow(acc));
        root.Children.Add(new Border { Height = 1, Background = Theme.Border, Margin = new Thickness(4, 6, 4, 6) });
        root.Children.Add(MakeAction(loggedIn ? "＋ 登录其他账号…" : "＋ 重新扫码登录 / 添加账号…", () =>
        {
            Hide();
            LoginOther?.Invoke();
        }, Theme.Text));
        if (loggedIn)
            root.Children.Add(MakeAction("退出当前账号", () =>
            {
                Hide();
                Logout?.Invoke();
            }, Theme.Err));
        return root;
    }

    private UIElement MakeRow(AccountInfo acc)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 头像（圆形）；加载不到就画一个占位圆
        var avatarBorder = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Background = Theme.Border, ClipToBounds = true
        };
        if (!string.IsNullOrEmpty(acc.Avatar))
        {
            var cached = AvatarCache.Peek(acc.Avatar);
            if (cached != null)
            {
                avatarBorder.Child = new Image { Source = cached, Width = 24, Height = 24, Stretch = Stretch.UniformToFill };
            }
            else
            {
                AvatarCache.Fetch(acc.Avatar, img => avatarBorder.Child =
                    new Image { Source = img, Width = 24, Height = 24, Stretch = Stretch.UniformToFill });
            }
        }
        Grid.SetColumn(avatarBorder, 0);
        grid.Children.Add(avatarBorder);

        // 昵称（无昵称回退账号 ID）
        var label = Theme.Label(acc.Label, 12, Theme.Text, acc.Active ? FontWeights.SemiBold : FontWeights.Normal);
        label.Margin = new Thickness(10, 0, 0, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        FrameworkElement right;
        if (acc.Active)
        {
            right = Theme.Label("当前", 11, Theme.Muted);
            right.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            var x = Theme.Label("×", 14, Theme.Faint);
            x.Padding = new Thickness(8, 2, 2, 2);
            x.Cursor = Cursors.Hand;
            x.ToolTip = "移除这个账号（只删本机保存的凭证）";
            x.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                Hide();
                Remove?.Invoke(acc.Uin);
            };
            right = x;
        }
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var row = new Border
        {
            Height = 42,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(2),
            Background = Brushes.Transparent,
            Child = grid,
            Cursor = Cursors.Hand
        };
        row.MouseEnter += (_, _) => row.Background = Theme.Hover;
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled) return;      // 点的是行内 ×，已经在 × 自己的处理器里处理过了
            e.Handled = true;
            Hide();
            if (!acc.Active) SwitchTo?.Invoke(acc.Uin);
        };
        return row;
    }

    private UIElement MakeAction(string text, Action click, Brush fg)
    {
        var row = new Border
        {
            Height = 36,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(2),
            Background = Brushes.Transparent,
            Child = Theme.Label(text, 12, fg),
            Cursor = Cursors.Hand
        };
        row.MouseEnter += (_, _) => row.Background = Theme.Hover;
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            click();
        };
        return row;
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>
/// 「设置」窗口：目前只有「外观」三态切换（跟随系统 / 浅色 / 深色）。
/// 切换即时生效并写入 gui.json，下次启动记住。
/// </summary>
public sealed class SettingsDialog : Window
{
    private readonly RadioRow[] _rows = new RadioRow[3];

    public SettingsDialog(Window owner)
    {
        Width = 360;
        SizeToContent = SizeToContent.Height;
        MinHeight = 292;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = Theme.Bg;
        BorderBrush = Theme.BorderMid;
        BorderThickness = new Thickness(1);
        FontFamily = Theme.Font;
        ShowInTaskbar = false;

        var root = new StackPanel();

        // 自绘标题栏：标题 + 关闭按钮，整条可拖动
        var bar = new Grid { Height = 40, Margin = new Thickness(18, 0, 8, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };

        var title = Theme.Label("设置", 14, Theme.Text, FontWeights.SemiBold);
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 0);
        bar.Children.Add(title);

        var close = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
            Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand
        };
        var x = Theme.Label("✕", 13, Theme.Muted);
        x.HorizontalAlignment = HorizontalAlignment.Center;
        x.VerticalAlignment = VerticalAlignment.Center;
        close.Child = x;
        close.MouseEnter += (_, _) => close.Background = Theme.Hover;
        close.MouseLeave += (_, _) => close.Background = Brushes.Transparent;
        close.MouseLeftButtonDown += (_, e) => { e.Handled = true; Close(); };
        Grid.SetColumn(close, 1);
        bar.Children.Add(close);
        root.Children.Add(bar);

        var body = new StackPanel { Margin = new Thickness(18, 0, 18, 22) };

        var section = Theme.Label("外观", 12, Theme.Muted, FontWeights.SemiBold);
        section.Margin = new Thickness(0, 0, 0, 4);
        body.Children.Add(section);

        var current = App.Current.AppTheme?.Mode ?? Theme.ThemeMode.System;

        _rows[0] = AddRow(body, "跟随系统", "根据 Windows 系统主题自动切换", Theme.ThemeMode.System, current);
        _rows[1] = AddRow(body, "浅色", "始终使用浅色外观", Theme.ThemeMode.Light, current);
        _rows[2] = AddRow(body, "深色", "始终使用深色外观", Theme.ThemeMode.Dark, current);

        root.Children.Add(body);

        Content = root;
    }

    private RadioRow AddRow(StackPanel root, string label, string desc, Theme.ThemeMode mode, Theme.ThemeMode current)
    {
        var row = new RadioRow(label, desc, mode, mode == current, OnPick);
        row.Margin = new Thickness(0, 0, 0, 4);
        root.Children.Add(row);
        return row;
    }

    private void OnPick(Theme.ThemeMode mode)
    {
        App.Current.AppTheme?.Select(mode);
        // 刷新本窗口的选中态（跟随系统态此时可能解析成浅/深，但三态选项本身不变）
        foreach (var r in _rows) r.Checked = r.Mode == mode;
        // 主题已应用，本窗口自身配色也刷新（含每行的悬停底与文字颜色）
        Background = Theme.Bg;
        foreach (var r in _rows) r.OnThemeChanged();
    }
}

/// <summary>一行单选：小圆点 + 标题 + 描述，点击即选中。</summary>
public sealed class RadioRow : Grid
{
    private readonly TextBlock _title;
    private readonly TextBlock _sub;
    private readonly Border _hover;
    private readonly Border _dot;
    private readonly Theme.ThemeMode _mode;
    private readonly Action<Theme.ThemeMode> _onPick;
    private bool _checked;

    public Theme.ThemeMode Mode => _mode;

    public bool Checked
    {
        get => _checked;
        set { _checked = value; Paint(); }
    }

    public RadioRow(string label, string desc, Theme.ThemeMode mode, bool isChecked, Action<Theme.ThemeMode> onPick)
    {
        _mode = mode;
        _onPick = onPick;
        _checked = isChecked;

        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 悬停底：必须最先加入，垫在圆点和文字下面（WPF 后加入的渲染在上层，会盖住文字）。
        // 灰底要比圆点/文字四周多包一圈：左 8px（圆点 12px，留 4px 间距），右 12px，上下各 1px（内容上下 5px，留 4px）。
        _hover = new Border { CornerRadius = new CornerRadius(6), Margin = new Thickness(8, 1, 12, 1), Background = Theme.Hover };
        Grid.SetColumnSpan(_hover, 2);
        Children.Add(_hover);
        _hover.Visibility = Visibility.Collapsed;

        var dot = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0)
        };
        _dot = dot;
        Grid.SetColumn(dot, 0);
        Children.Add(dot);

        var stack = new StackPanel { Margin = new Thickness(0, 5, 0, 5) };
        _title = Theme.Label(label, 12, Theme.Text);
        _sub = Theme.Label(desc, 11, Theme.Muted);
        _sub.Margin = new Thickness(0, 3, 0, 0);
        stack.Children.Add(_title);
        stack.Children.Add(_sub);
        Grid.SetColumn(stack, 1);
        Children.Add(stack);

        Cursor = System.Windows.Input.Cursors.Hand;
        MouseLeftButtonDown += (_, e) => { e.Handled = true; _onPick?.Invoke(_mode); };

        MouseEnter += (_, _) => _hover.Visibility = Visibility.Visible;
        MouseLeave += (_, _) => _hover.Visibility = Visibility.Collapsed;

        Paint();
    }

    /// <summary>主题切换后刷新本行的悬停底、圆点、标题与描述文字颜色。</summary>
    public void OnThemeChanged()
    {
        _hover.Background = Theme.Hover;
        Paint();
    }

    private void Paint()
    {
        // 圆点：选中实心（无边框，避免深色下白圆外缘出现一圈灰/黑过渡环）+ 中心反色小点；未选中空心
        _dot.Background = _checked ? Theme.PrimaryBg : Brushes.Transparent;
        _dot.BorderBrush = _checked ? Brushes.Transparent : Theme.BorderMid;
        _dot.BorderThickness = new Thickness(_checked ? 0 : 1);
        _dot.Child = _checked
            ? new Border
            {
                Width = 4, Height = 4, CornerRadius = new CornerRadius(2),
                Background = Theme.PrimaryFg, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
            : null;
        _title.Foreground = Theme.Text;
        _sub.Foreground = Theme.Muted;
    }
}

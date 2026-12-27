using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using NaciroMusic.Gui.Tk;

namespace NaciroMusic.Gui;

/// <summary>
/// 贴着锚点（自绘按钮的矩形，单位是页面设备像素）弹出的白底细边面板。
/// 不是独立 Popup：它挂在主窗口最上层的 Canvas 里，坐标全用窗口 DIP，
/// 不受 125% DPI 下 Popup 偏移的影响，也能直接做入场动画。
/// </summary>
public sealed class WindowPopover
{
    private readonly MainWindow _host;
    private readonly Rect _anchor;
    private readonly Border _card;
    private readonly double _width;
    private readonly bool _alignLeft;
    private Action _onClosed;
    private bool _open;
    private const double Gap = 8;

    public Rect Anchor => _anchor;
    public Border Card => _card;
    public bool IsOpen => _open;

    internal WindowPopover(MainWindow host, FrameworkElement owner, Rect anchorDev, UIElement content,
        double widthDip, bool alignLeft, Thickness padding, Action onClosed)
    {
        _host = host;
        _alignLeft = alignLeft;
        _onClosed = onClosed;
        _width = widthDip;

        var p = owner.TranslatePoint(
            new Point(anchorDev.X / Metrics.Scale, anchorDev.Y / Metrics.Scale), host.Root);
        _anchor = new Rect(p.X, p.Y, anchorDev.Width / Metrics.Scale, anchorDev.Height / Metrics.Scale);

        _card = new Border
        {
            Width = widthDip,
            Background = Theme.Bg,
            BorderBrush = Theme.BorderMid,
            BorderThickness = new Thickness(1),
            Padding = padding,
            Child = content,
            RenderTransform = new TranslateTransform(),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.14, Color = Colors.Black }
        };
    }

    /// <summary>按锚点摆位（优先在按钮上方，上面放不下就翻到下方）。</summary>
    internal void Place()
    {
        _card.Measure(new Size(_width, double.PositiveInfinity));
        double w = _width;
        double h = _card.DesiredSize.Height;
        double rootW = _host.Root.ActualWidth;

        double x;
        if (_alignLeft)
        {
            x = _anchor.Left;
            x = Math.Max(Gap, Math.Min(x, rootW - Gap - w));
        }
        else
        {
            x = _anchor.Right - w;
            x = Math.Max(Gap, Math.Min(x, rootW - Gap - w));
        }
        double y = _anchor.Top - h - Gap;
        if (y < Gap) y = _anchor.Bottom + Gap;

        Canvas.SetLeft(_card, x);
        Canvas.SetTop(_card, y);
        _open = true;
        Motion.PopIn(_card, 6, 120);
    }

    public void Close()
    {
        if (!_open) return;
        _open = false;
        _host.RemovePopover(this);
        var cb = _onClosed;
        _onClosed = null;
        cb?.Invoke();
    }
}

/// <summary>小窗口的入场动画：120ms 淡入 + 向上/向下 6px 归位，足够快不拖沓。</summary>
public static class Motion
{
    public static void PopIn(UIElement el, double fromY = 6, int ms = 120)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(ms);
        if (el.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            el.RenderTransform = tt;
        }
        el.Opacity = 1;
        tt.Y = 0;
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        tt.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }
}

/// <summary>弹出面板里用的扁平按钮：白底 1px 细边 / 实心黑 / 纯文字，禁用与悬停配色跟原版 theme.Btn 一致。</summary>
public sealed class FlatButton : Border
{
    private readonly TextBlock _label;
    private readonly BtnKind _kind;
    private readonly Action _click;
    private bool _hover;
    private bool _enabled = true;
    private string _text;

    public FlatButton(string text, Action click, BtnKind kind = BtnKind.Ghost,
        double padX = 10, double padY = 4, double fontSize = 10 * 96.0 / 72.0)
    {
        _click = click;
        _kind = kind;
        _text = text ?? "";
        BorderThickness = new Thickness(kind == BtnKind.Quiet ? 0 : 1);
        BorderBrush = kind == BtnKind.Ghost ? Theme.BorderMid : Brushes.Transparent;
        Padding = new Thickness(padX, padY, padX, padY);
        _label = new TextBlock
        {
            Text = _text,
            FontFamily = Theme.Font,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center
        };
        Child = _label;
        Cursor = Cursors.Hand;
        MouseEnter += (_, _) => { _hover = true; Paint(); };
        MouseLeave += (_, _) => { _hover = false; Paint(); };
        MouseLeftButtonDown += (_, e) =>
        {
            if (!_enabled) return;
            e.Handled = true;
            _click?.Invoke();
        };
        Paint();
    }

    public string Text
    {
        get => _text;
        set { _text = value ?? ""; _label.Text = _text; }
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; Cursor = value ? Cursors.Hand : Cursors.Arrow; Paint(); }
    }

    private void Paint()
    {
        Brush bg;
        Brush fg;
        switch (_kind)
        {
            case BtnKind.Primary:
                bg = _enabled ? (_hover ? Theme.PrimaryHoverBg : Theme.PrimaryBg) : Theme.Brush("#ECECEC");
                fg = _enabled ? Theme.PrimaryFg : Theme.Muted;
                break;
            case BtnKind.Ghost:
                bg = _enabled && _hover ? Theme.Hover : Theme.Bg;
                fg = _enabled ? Theme.Text : Theme.Faint;
                break;
            default:
                bg = _enabled && _hover ? Theme.Hover : Brushes.Transparent;
                fg = _enabled ? (_hover ? Theme.Text : Theme.Muted) : Theme.Faint;
                break;
        }
        Background = bg;
        _label.Foreground = fg;
    }
}

/// <summary>弹出面板里的下拉框（导出格式）：白底 1px 边 + 悬停/选中浅灰，不套系统蓝。</summary>
public sealed class FlatCombo : Border
{
    private readonly TextBlock _text;
    private readonly Popup _pop;
    private readonly List<(string item, Border row)> _rows = new();
    private string _value;

    public FlatCombo(string[] items, string selected, Action<string> onPick, double width = 96)
    {
        _value = selected ?? "";
        Width = width;
        Height = 30;
        Background = Theme.Bg;
        BorderBrush = Theme.BorderMid;
        BorderThickness = new Thickness(1);
        Cursor = Cursors.Hand;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _text = new TextBlock
        {
            Text = _value,
            FontFamily = Theme.Font,
            FontSize = 10 * 96.0 / 72.0,
            Foreground = Theme.Text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0)
        };
        var arrow = new TextBlock
        {
            Text = "▾",
            FontFamily = Theme.Font,
            FontSize = 11,
            Foreground = Theme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0)
        };
        Grid.SetColumn(arrow, 1);
        grid.Children.Add(_text);
        grid.Children.Add(arrow);
        Child = grid;

        var list = new StackPanel();
        foreach (var item in items)
        {
            var it = item;
            var row = new Border
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                Background = it == _value ? Theme.Pick : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = it,
                    FontFamily = Theme.Font,
                    FontSize = 10 * 96.0 / 72.0,
                    Foreground = Theme.Text,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            row.MouseEnter += (_, _) => row.Background = it == _value ? Theme.Pick : Theme.Hover;
            row.MouseLeave += (_, _) => row.Background = it == _value ? Theme.Pick : Brushes.Transparent;
            row.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                Select(it);
                _pop.IsOpen = false;
            };
            _rows.Add((it, row));
            list.Children.Add(row);
        }

        _pop = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = new Border
            {
                Width = width,
                Background = Theme.Bg,
                BorderBrush = Theme.BorderMid,
                BorderThickness = new Thickness(1),
                Child = list
            }
        };
        MouseLeftButtonDown += (_, e) => { e.Handled = true; _pop.IsOpen = !_pop.IsOpen; };
    }

    private void Select(string item)
    {
        _value = item;
        _text.Text = item;
        foreach (var (it, row) in _rows)
            row.Background = it == _value ? Theme.Pick : Brushes.Transparent;
    }
}

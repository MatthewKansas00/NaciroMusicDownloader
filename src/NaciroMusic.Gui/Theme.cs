using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using NaciroMusic.Core;
using NaciroMusic.Downloader;

namespace NaciroMusic.Gui;

public static class Theme
{
    // ---------------------------------------------------------------- 主题
    /// <summary>外观模式：跟随系统 / 强制浅色 / 强制深色。</summary>
    public enum ThemeMode { System, Light, Dark }

    private static ThemeMode _mode = ThemeMode.System;
    private static bool _dark;
    public static event Action Changed;

    /// <summary>当前实际是否深色（System 模式时按 Windows 应用主题解析）。</summary>
    public static bool IsDark => _dark;

    /// <summary>当前外观模式。</summary>
    public static ThemeMode Mode => _mode;

    /// <summary>解析后的当前实际主题（深/浅），供需要判断逻辑用。</summary>
    public static bool ResolveSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    /// <summary>设置外观模式并应用到全界面。</summary>
    public static void Apply(ThemeMode mode, bool systemDark = false)
    {
        _mode = mode;
        _dark = mode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => systemDark
        };
        Changed?.Invoke();
    }

    /// <summary>浅色 hex → 深色 hex 映射。浅色界面里所有散落的硬编码色，深色下对应到这套值。</summary>
    private static readonly Dictionary<string, string> DarkMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // 背景 / 侧栏
        ["#FFFFFF"] = "#1E1E1E",
        ["#FBFBFB"] = "#252525",
        ["#F7F7F7"] = "#2A2A2A",
        // 悬停 / 选中
        ["#F4F4F4"] = "#2F2F2F",
        ["#F0F0F0"] = "#333333",
        // 边框 / 分隔线
        ["#ECECEC"] = "#333333",
        ["#DFDFDF"] = "#3D3D3D",
        ["#C6C6C6"] = "#4A4A4A",
        ["#D2D2D2"] = "#3F3F3F",
        ["#A6A6A6"] = "#5A5A5A",
        ["#B8B8B8"] = "#6A6A6A",
        // 文字
        ["#171717"] = "#E6E6E6",
        ["#8C8C8C"] = "#9A9A9A",
        ["#BDBDBD"] = "#6E6E6E",
        // 强调深色（选中条 / 勾选块 / 选中竖条）：深色下翻成浅灰，在深背景上仍可见。
        // 注意：Primary 按钮不走这个映射，用 PrimaryBg/PrimaryFg 单独反色。
        ["#111111"] = "#E0E0E0",
        ["#000000"] = "#E0E0E0",
        // 状态色
        ["#1E7C51"] = "#2EA06B",
        ["#C0392B"] = "#E0524D",
        ["#A56A00"] = "#C98A2B",
    };

    /// <summary>把浅色 hex 解析为当前主题对应的画刷（深色下自动映射到深色值）。</summary>
    public static SolidColorBrush Brush(string hex)
    {
        if (_dark && !string.IsNullOrEmpty(hex) && DarkMap.TryGetValue(hex, out var dark))
            hex = dark;
        return (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
    }

    /// <summary>按原始 hex 直接生成画刷，不做主题映射（用于 Primary 按钮这类需要精确反色的地方）。</summary>
    private static SolidColorBrush Raw(string hex)
        => (SolidColorBrush)new BrushConverter().ConvertFromString(hex);

    public static Brush Bg => Brush("#FFFFFF");
    public static Brush Side => Brush("#FBFBFB");
    public static Brush Border => Brush("#ECECEC");
    public static Brush BorderMid => Brush("#DFDFDF");
    /// <summary>单选/复选框的空心描边：比 BorderMid 更深（浅色）/更亮（深色），避免与悬停底糊在一起。</summary>
    public static Brush Ring => Brush("#B8B8B8");
    public static Brush Text => Brush("#171717");
    public static Brush Muted => Brush("#8C8C8C");
    public static Brush Faint => Brush("#BDBDBD");
    public static Brush Hover => Brush("#F4F4F4");
    public static Brush Pick => Brush("#F0F0F0");
    public static Brush Ink => Brush("#111111");
    public static Brush Ok => Brush("#1E7C51");
    public static Brush Err => Brush("#C0392B");
    public static Brush Warn => Brush("#A56A00");

    /// <summary>主按钮（Primary）底色：浅色黑底，深色白底（反色）。</summary>
    public static Brush PrimaryBg => Raw(_dark ? "#FFFFFF" : "#111111");
    /// <summary>主按钮（Primary）悬停底色：浅色更深黑，深色略暗白。</summary>
    public static Brush PrimaryHoverBg => Raw(_dark ? "#EBEBEB" : "#000000");
    /// <summary>主按钮（Primary）文字：浅色白字，深色黑字。</summary>
    public static Brush PrimaryFg => Raw(_dark ? "#111111" : "#FFFFFF");
    /// <summary>Toast 提示底色：浅色深黑，深色用深灰（配白字）。</summary>
    public static Brush ToastBg => Raw(_dark ? "#3A3A3A" : "#111111");

    public static readonly FontFamily Font = new("Microsoft YaHei UI");

    public static T With<T>(T control, Action<T> setup) where T : DependencyObject
    {
        setup(control);
        return control;
    }

    /// <summary>打开虚拟化并复用容器：附加属性不能写在对象初始化器里，单独设。</summary>
    public static T Virtualized<T>(T control) where T : DependencyObject
    {
        VirtualizingPanel.SetIsVirtualizing(control, true);
        VirtualizingPanel.SetVirtualizationMode(control, VirtualizationMode.Recycling);
        return control;
    }

    public static TextBlock Label(string text, double size = 12, Brush fg = null,
        FontWeight weight = default, TextAlignment align = TextAlignment.Left) => new()
    {
        Text = text, FontFamily = Font, FontSize = size,
        Foreground = fg ?? Text, FontWeight = weight == default ? FontWeights.Normal : weight,
        TextAlignment = align, VerticalAlignment = VerticalAlignment.Center
    };

    public static Button Btn(string text, Action click, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            FontFamily = Font,
            FontSize = 12,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0),
            Background = primary ? PrimaryBg : Bg,
            Foreground = primary ? PrimaryFg : Text,
            BorderBrush = primary ? PrimaryBg : BorderMid,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        if (click != null) Hook(button, click);
        return button;
    }

    public static void Hook(Button button, Action click) => button.Click += (_, _) =>
    {
        try { click(); }
        catch (Exception e) { App.Current?.Toast(FriendlyError.Describe(e), "err"); }
    };

    public static string Clip(string text, int units)
        => string.IsNullOrEmpty(text) ? "" :
           DisplayWidth.Of(text) <= units ? text : DisplayWidth.Trim(text, units);

    public static string FitPath(string path, int units)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (DisplayWidth.Of(path) <= units) return path;
        var marker = "…";
        var head = DisplayWidth.Trim(path, Math.Max(6, units / 2));
        var tail = DisplayWidth.Trim(path[^Math.Min(path.Length, units / 2)..], Math.Max(6, units / 2));
        return head + marker + tail;
    }

    public static Border HLine() => new()
    {
        Height = 1, Background = Border, VerticalAlignment = VerticalAlignment.Top
    };

    public static Thickness Pad(double l = 0, double t = 0, double r = 0, double b = 0) => new(l, t, r, b);

    /// <summary>
    /// 表格行的选中态：原版是浅灰底 + 深色字，WPF 默认是刺眼的蓝底白字。
    /// 这里把选中/悬停都换成浅灰，并把单元格也压成透明，避免蓝色透出来。
    /// </summary>
    public static Style FlatRowStyle()
    {
        var style = new Style(typeof(DataGridRow));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Bg));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Text));

        var sel = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        sel.Setters.Add(new Setter(Control.BackgroundProperty, Pick));
        sel.Setters.Add(new Setter(Control.ForegroundProperty, Text));
        style.Triggers.Add(sel);

        var hov = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hov.Setters.Add(new Setter(Control.BackgroundProperty, Hover));
        style.Triggers.Add(hov);
        return style;
    }

    /// <summary>单元格样式：去掉选中时的蓝色边框与高亮，只留文字。</summary>
    public static Style FlatCellStyle()
    {
        var style = new Style(typeof(DataGridCell));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Text));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 0, 8, 0)));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));

        var sel = new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true };
        sel.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        sel.Setters.Add(new Setter(Control.ForegroundProperty, Text));
        sel.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Triggers.Add(sel);

        var focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focus.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        focus.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Triggers.Add(focus);
        return style;
    }

    /// <summary>
    /// 细滚动条。WPF 默认那条带宽 17、两头还各带一个箭头按钮，在原版里是
    /// 一条 9px 的浅灰细条（无箭头、圆角滑块），所以整体换掉模板。
    /// 模板用 XAML 字符串写，因为 Track 的若干属性是 internal DP，代码里碰不到。
    /// </summary>
    private const string ScrollBarXaml = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="ScrollBar">
          <Grid Background="Transparent">
            <Track x:Name="PART_Track"
                   Orientation="{TemplateBinding Orientation}"
                   IsDirectionReversed="True"
                   Margin="2,4,2,4">
              <Track.Thumb>
                <Thumb MinWidth="26" MinHeight="26">
                  <Thumb.Template>
                    <ControlTemplate TargetType="Thumb">
                      <Border x:Name="Bar" Background="#C9C9C9" CornerRadius="3" Margin="1"/>
                    </ControlTemplate>
                  </Thumb.Template>
                </Thumb>
              </Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
        """;

    public static Style ThinScrollBar()
    {
        var template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(ScrollBarXaml);
        var style = new Style(typeof(ScrollBar));
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, 9.0));
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, double.NaN));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));

        var horizontal = new Trigger { Property = ScrollBar.OrientationProperty, Value = Orientation.Horizontal };
        horizontal.Setters.Add(new Setter(FrameworkElement.WidthProperty, double.NaN));
        horizontal.Setters.Add(new Setter(FrameworkElement.HeightProperty, 9.0));
        style.Triggers.Add(horizontal);
        return style;
    }
}

/// <summary>TextBox + 独立水印层：水印永远不落进 Text 里，切歌单清空后不会留下灰字。</summary>
public sealed class WatermarkTextBox : Grid
{
    private readonly TextBox _box = new()
    {
        Background = Theme.Bg, BorderBrush = Theme.BorderMid, BorderThickness = new Thickness(1),
        Foreground = Theme.Text, CaretBrush = Theme.Text,
        FontFamily = Theme.Font, FontSize = 12, Padding = new Thickness(8, 5, 8, 5),
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _watermark;

    public TextBox Box => _box;
    public string Text { get => _box.Text; set { _box.Text = value; Sync(); } }
    public bool Error
    {
        set => _box.BorderBrush = value ? Theme.Err : Theme.BorderMid;
    }

    public WatermarkTextBox(string placeholder, Action onTextChanged = null, Action onSubmit = null)
    {
        _watermark = Theme.Label(placeholder, 12, Theme.Faint);
        _watermark.Margin = new Thickness(9, 0, 0, 0);
        _watermark.IsHitTestVisible = false;
        Children.Add(_box);
        Children.Add(_watermark);
        _box.TextChanged += (_, _) =>
        {
            Sync();
            onTextChanged?.Invoke();
        };
        if (onSubmit != null)
            _box.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Return) onSubmit(); };
        Sync();
    }

    public new void Focus() => _box.Focus();
    public void ClearText() { _box.Clear(); Sync(); }

    private void Sync() => _watermark.Visibility = string.IsNullOrEmpty(_box.Text)
        ? Visibility.Visible : Visibility.Collapsed;
}

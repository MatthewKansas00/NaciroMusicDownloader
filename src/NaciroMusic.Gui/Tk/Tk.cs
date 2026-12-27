using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NaciroMusic.Gui.Tk;

public enum A { Left, Center, Right }

/// <summary>
/// 一个字体。行高/基线取自原版 Tk 的真机度量（GDI TEXTMETRIC），
/// 字宽按「每个字形四舍五入到整像素」累加——这正是 GDI 的做法，
/// 校准脚本 tools/Measure 里对过：216 条样本只有 1 条差 1px。
/// </summary>
public sealed class Fnt
{
    public readonly double Pt;
    public readonly int Linespace;
    public readonly int Ascent;
    public readonly bool Bold;
    /// <summary>GDI 的 lfHeight：字符高度（像素）。10pt@125% = 17，9pt = 15。</summary>
    public readonly int EmPx;
    /// <summary>垂直微调：GDI 的 TextOut 以单元格顶为原点，和 Tk 的锚点算法差几个像素。</summary>
    public int YNudge;
    public readonly Typeface Typeface;
    private readonly Typeface _fallback;
    private readonly GlyphTypeface _gt;
    private readonly Dictionary<string, int> _cache = new();
    private readonly double _em;

    public Fnt(double pt, bool bold, int linespace, int ascent)
    {
        Pt = pt;
        Linespace = linespace;
        Ascent = ascent;
        Bold = bold;
        EmPx = (int)Math.Round(pt * 120.0 / 72.0, MidpointRounding.AwayFromZero);
        _em = pt * 5.0 / 3.0;                     // pt -> device px at 120dpi
        Typeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal,
            bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        Typeface.TryGetGlyphTypeface(out _gt);
        _fallback = new Typeface(new FontFamily("Segoe UI Symbol, Microsoft YaHei UI, Segoe UI Emoji"),
            FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
    }

    /// <summary>雅黑 UI 里是否每个字符都有字形；缺字时不能直接拼 GlyphRun（会抛 ArgumentException 导致整窗崩溃）。</summary>
    public bool HasAllGlyphs(string text)
    {
        if (_gt == null) return false;
        foreach (var ch in text)
            if (!_gt.CharacterToGlyphMap.ContainsKey(ch)) return false;
        return true;
    }

    /// <summary>缺字兜底：走 WPF 的字体回退（Segoe UI Symbol 等）画整段文字。</summary>
    public void FallbackText(DrawingContext dc, string text, double x, double baseline, Brush brush)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            _fallback, EmDip, brush, (float)Metrics.Scale);
        dc.DrawText(ft, new Point(x, baseline - ft.Baseline));
    }

    public double EmDip => _em / Metrics.Scale;

    /// <summary>
    /// 宽度 = 逐字四舍五入后累加。这正是 GDI 的做法（每个字的步进是整数 ABC 宽度），
    /// 和原版 font.measure() 对过 216 条样本，只有 1 条差 1px。
    /// </summary>
    public int Measure(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (_cache.TryGetValue(text, out var hit)) return hit;
        int w = 0;
        foreach (var ch in text)
            w += (int)Math.Round(Advance(ch), MidpointRounding.AwayFromZero);
        if (_cache.Count > 8000) _cache.Clear();
        _cache[text] = w;
        return w;
    }

    public double Advance(char ch) =>
        _gt != null && _gt.CharacterToGlyphMap.TryGetValue(ch, out var g)
            ? _gt.AdvanceWidths[g] * _em
            : _em / 2;

    public GlyphRun Run(string text, double baselineX, double baselineY)
    {
        var glyphs = new List<ushort>();
        var adv = new List<double>();
        foreach (var ch in text)
        {
            if (_gt == null || !_gt.CharacterToGlyphMap.TryGetValue(ch, out var g)) continue;
            glyphs.Add(g);
            adv.Add(Math.Round(Advance(ch), MidpointRounding.AwayFromZero) / Metrics.Scale);
        }
        if (glyphs.Count == 0) return null;
        return new GlyphRun(_gt, 0, false, EmDip, (float)Metrics.Scale, glyphs,
            new Point(baselineX, baselineY), adv, null, null, null, null, null, null);
    }
}

public static class Metrics
{
    public const double Scale = 1.25;            // device px per DIP (125% DPI)
    public const int DesignW = 1184;             // 设计基准的页面区宽度（1450 - 侧栏 266）
    public const int DesignH = 962;              // 设计基准的客户区高度

    public static int Px(double design) => (int)Math.Round(design * Scale, MidpointRounding.AwayFromZero);
    public static double Dip(int devicePx) => devicePx / Scale;
    public static double Dip(double devicePx) => devicePx / Scale;

    // YNudge：GDI 的 TextOut 以「字符单元格顶」为原点，Tk 的 canvas/label 按行高居中，
    // 两者差几个像素。这几个数字是拿原版截图逐像素对齐搜出来的（tools/compare.py）。
    public static readonly Fnt Title = new(18, true, 40, 32) { YNudge = 7 };
    public static readonly Fnt H1 = new(12, true, 27, 21) { YNudge = 4 };
    public static readonly Fnt Body = new(10, false, 23, 18) { YNudge = 4 };
    public static readonly Fnt BodyB = new(10, true, 24, 18) { YNudge = 4 };
    public static readonly Fnt Meta = new(9, false, 20, 16) { YNudge = 4 };
    public static readonly Fnt MetaB = new(9, true, 19, 15) { YNudge = 3 };
}

public sealed class Hit
{
    public int X, Y, W, H;
    public Action Click;
    public Action<bool> Hover;
    public Cursor Cursor;
    /// <summary>按住拖动回调：参数是鼠标当前的设备像素坐标（x, y）。非空时按下会进入拖动而非触发 Click。</summary>
    public Action<double, double> Drag;
    /// <summary>拖动结束（松开鼠标或失去捕获）时回调，用于清掉拖动起始状态。</summary>
    public Action DragEnd;
    public bool Inside(double x, double y) => x >= X && x < X + W && y >= Y && y < Y + H;
}

/// <summary>一帧的绘制指令 + 命中区。页面每次重画都重新生成，坐标一律用设备像素。</summary>
public sealed class TkScene
{
    public enum K { Fill, Text, Oval, Ring, Check, Line, Image, Tri }

    public struct Op
    {
        public K Kind;
        public int X, Y, W, H;
        public Brush B, B2;
        public string S;
        public Fnt F;
        public A Anchor;
        public double Thick;
        public bool Flag;
        public ImageSource Img;
    }

    private readonly List<Op> _ops = new();
    public IReadOnlyList<Op> Ops => _ops;
    private readonly List<Hit> _hits = new();
    public IReadOnlyList<Hit> Hits => _hits;

    public void Clear() { _ops.Clear(); _hits.Clear(); }

    /// <summary>把另一个场景（子页面）整体平移后并入，坐标偏移由外壳决定。</summary>
    public void Merge(TkScene other, int dx, int dy)
    {
        foreach (var op in other._ops)
        {
            var copy = op;
            copy.X += dx; copy.Y += dy;
            _ops.Add(copy);
        }
        foreach (var hit in other._hits)
            _hits.Add(new Hit
            {
                X = hit.X + dx, Y = hit.Y + dy, W = hit.W, H = hit.H,
                Click = hit.Click, Hover = hit.Hover, Cursor = hit.Cursor, Drag = hit.Drag, DragEnd = hit.DragEnd
            });
    }

    public void Fill(int x, int y, int w, int h, Brush b)
    {
        if (w <= 0 || h <= 0) return;
        _ops.Add(new Op { Kind = K.Fill, X = x, Y = y, W = w, H = h, B = b });
    }

    public void Line(int x, int y, int w, int h, Brush b) => Fill(x, y, w, h, b);

    public void Text(int x, int yCenter, string text, Fnt font, Brush b, A anchor = A.Left)
    {
        if (string.IsNullOrEmpty(text)) return;
        int w = font.Measure(text);
        if (anchor == A.Right) x -= w;
        else if (anchor == A.Center) x -= w / 2;
        _ops.Add(new Op { Kind = K.Text, X = x, Y = yCenter, S = text, F = font, B = b, W = w });
    }

    public void Oval(int x, int y, int w, int h, Brush fill)
        => _ops.Add(new Op { Kind = K.Oval, X = x, Y = y, W = w, H = h, B = fill });

    /// <summary>画一张图（头像等）。圆形裁剪由调用方保证 w==h 且配合 Clip。</summary>
    public void Image(int x, int y, int w, int h, ImageSource img)
    {
        if (img == null || w <= 0 || h <= 0) return;
        _ops.Add(new Op { Kind = K.Image, X = x, Y = y, W = w, H = h, Img = img });
    }

    public void Ring(int x, int y, int w, int h, Brush ring, double thick = 1)
        => _ops.Add(new Op { Kind = K.Ring, X = x, Y = y, W = w, H = h, B = ring, Thick = thick });

    /// <summary>实心三角形（尖朝右），用于「开始/继续」图标。</summary>
    public void Tri(int x, int y, int w, int h, Brush b)
    {
        if (w <= 0 || h <= 0) return;
        _ops.Add(new Op { Kind = K.Tri, X = x, Y = y, W = w, H = h, B = b });
    }

    /// <summary>原版 theme.paint_check：未选是 1px 方框，选中是实心方块 + 白色圆头折线。</summary>
    public void Check(int x, int y, int size, bool on, Brush ink, Brush box)
    {
        _ops.Add(new Op
        {
            Kind = K.Check, X = x, Y = y, W = size, H = size,
            // 对勾颜色跟实心块反色：浅色下块是黑、对勾白；深色下块翻浅灰、对勾黑。
            B = on ? ink : Brushes.Transparent, B2 = on ? Theme.PrimaryFg : box, Flag = on
        });
    }

    public void Hit(int x, int y, int w, int h, Action click = null, Action<bool> hover = null,
        Cursor cursor = null, Action<double, double> drag = null, Action dragEnd = null)
    {
        _hits.Add(new Hit { X = x, Y = y, W = w, H = h, Click = click, Hover = hover, Cursor = cursor, Drag = drag, DragEnd = dragEnd });
    }

    public Hit At(double x, double y)
    {
        for (int i = _hits.Count - 1; i >= 0; i--)
            if (_hits[i].Inside(x, y)) return _hits[i];
        return null;
    }

    /// <summary>调试用：把这一帧的绘制指令导出成文本（设 QQM_DUMP_SCENE 环境变量指向文件即可）。</summary>
    public string Dump()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var op in _ops)
        {
            sb.Append(op.Kind)
              .Append("  x=").Append(op.X).Append(" y=").Append(op.Y)
              .Append(" w=").Append(op.W).Append(" h=").Append(op.H);
            if (op.F != null) sb.Append(" pt=").Append(op.F.Pt);
            if (!string.IsNullOrEmpty(op.S)) sb.Append(" \"").Append(op.S).Append('"');
            else if (op.B != null && op.Kind != K.Fill) sb.Append(' ').Append(op.B);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public void Paint(DrawingContext dc)
    {
        foreach (var op in _ops)
        {
            switch (op.Kind)
            {
                case K.Fill:
                    dc.DrawRectangle(op.B, null, new Rect(Metrics.Dip(op.X), Metrics.Dip(op.Y),
                        Metrics.Dip(op.W), Metrics.Dip(op.H)));
                    break;
                case K.Text:
                {
                    // 行高一半可能是 x.5（Body 是 23/2=11.5）。Tk 对 .5 是向上进位，
                    // 而 Math.Round 默认「银行家舍入」会往偶数走，结果差 1 像素。
                    int top = (int)Math.Floor(op.Y - op.F.Linespace / 2.0 + 0.5);
                    double baseline = Metrics.Dip(top + op.F.Ascent);
                    if (!op.F.HasAllGlyphs(op.S))
                    {
                        op.F.FallbackText(dc, op.S, Metrics.Dip(op.X), baseline, op.B);
                        break;
                    }
                    var run = op.F.Run(op.S, Metrics.Dip(op.X), baseline);
                    if (run != null) dc.DrawGlyphRun(op.B, run);
                    break;
                }
                case K.Oval:
                    dc.DrawEllipse(op.B, null,
                        new Point(Metrics.Dip(op.X) + Metrics.Dip(op.W) / 2,
                                  Metrics.Dip(op.Y) + Metrics.Dip(op.H) / 2),
                        Metrics.Dip(op.W) / 2, Metrics.Dip(op.H) / 2);
                    break;
                case K.Ring:
                {
                    var pen = new Pen(op.B, op.Thick * Metrics.Scale / Metrics.Scale);
                    pen.Thickness = op.Thick;
                    dc.DrawEllipse(null, pen,
                        new Point(Metrics.Dip(op.X + op.W / 2.0), Metrics.Dip(op.Y + op.H / 2.0)),
                        Metrics.Dip(op.W / 2.0) - 0.5, Metrics.Dip(op.H / 2.0) - 0.5);
                    break;
                }
                case K.Check:
                {
                    double x = Metrics.Dip(op.X), y = Metrics.Dip(op.Y), s = Metrics.Dip(op.W);
                    if (op.Flag)
                    {
                        dc.DrawRectangle(op.B, null, new Rect(x, y, s, s));
                        var pen = new Pen(op.B2, Math.Max(1, (int)Math.Round(op.W / 8.0)) * Metrics.Dip(1));
                        pen.StartLineCap = PenLineCap.Round;
                        pen.EndLineCap = PenLineCap.Round;
                        pen.LineJoin = PenLineJoin.Round;
                        var geo = new StreamGeometry();
                        using (var ctx = geo.Open())
                        {
                            ctx.BeginFigure(new Point(x + 0.26 * s, y + 0.53 * s), false, false);
                            ctx.LineTo(new Point(x + 0.44 * s, y + 0.71 * s), true, true);
                            ctx.LineTo(new Point(x + 0.76 * s, y + 0.30 * s), true, true);
                        }
                        geo.Freeze();
                        dc.DrawGeometry(null, pen, geo);
                    }
                    else
                    {
                        // Tk 的 canvas 没有抗锯齿，1px 描边会落在整像素上；WPF 的 Pen 在
                        // 半像素偏移下会糊成两行灰。这里用四条 1px 矩形画，边界才是硬的。
                        double u = Metrics.Dip(1);
                        dc.DrawRectangle(op.B2, null, new Rect(x, y, s, u));
                        dc.DrawRectangle(op.B2, null, new Rect(x, y + s - u, s, u));
                        dc.DrawRectangle(op.B2, null, new Rect(x, y, u, s));
                        dc.DrawRectangle(op.B2, null, new Rect(x + s - u, y, u, s));
                    }
                    break;
                }
                case K.Image:
                {
                    // 圆形裁剪头像：推 Clip 画到圆角为一半的矩形，画完还原。
                    double x = Metrics.Dip(op.X), y = Metrics.Dip(op.Y);
                    double w = Metrics.Dip(op.W), h = Metrics.Dip(op.H);
                    dc.PushClip(new EllipseGeometry(new Point(x + w / 2, y + h / 2), w / 2, h / 2));
                    dc.DrawImage(op.Img, new Rect(x, y, w, h));
                    dc.Pop();
                    break;
                }
                case K.Tri:
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(new Point(Metrics.Dip(op.X), Metrics.Dip(op.Y)), true, true);
                        ctx.LineTo(new Point(Metrics.Dip(op.X + op.W), Metrics.Dip(op.Y + op.H / 2.0)), true, true);
                        ctx.LineTo(new Point(Metrics.Dip(op.X), Metrics.Dip(op.Y + op.H)), true, true);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(op.B, null, geo);
                    break;
                }
            }
        }
    }
}

/// <summary>自绘画布：OnRender 画指令表，鼠标按命中区派发。</summary>
public sealed class TkCanvas : Canvas
{
    private readonly TkScene _scene = new();
    private Hit _hover;
    private Hit _drag;                 // 正在拖动中的命中区（其 Drag 回调非空）
    public Action<TkScene> Build;
    public Action<int> Wheel;                 // 参数是行数（正数向下）
    public Action<double, double> DoubleClick; // 设备像素坐标（原版用 <Double-Button-1> 入队）
    public TkScene Scene => _scene;

    public TkCanvas()
    {
        Background = Brushes.White;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
    }

    public void Refresh()
    {
        _scene.Clear();
        Build?.Invoke(_scene);
        Background = Theme.Bg;   // 跟随主题，画布底色兜底也切到当前主题
        InvalidateVisual();
        var dump = Environment.GetEnvironmentVariable("QQM_DUMP_SCENE");
        if (!string.IsNullOrEmpty(dump))
        {
            try { System.IO.File.WriteAllText(dump, _scene.Dump()); } catch { }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
        _scene.Paint(dc);
    }

    private Point Pos(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        return new Point(p.X * Metrics.Scale, p.Y * Metrics.Scale);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = Pos(e);
        if (_drag != null)
        {
            _drag.Drag?.Invoke(p.X, p.Y);
            base.OnMouseMove(e);
            return;
        }
        var hit = _scene.At(p.X, p.Y);
        if (!ReferenceEquals(hit, _hover))
        {
            _hover?.Hover?.Invoke(false);
            _hover = hit;
            hit?.Hover?.Invoke(true);
        }
        Cursor = hit?.Cursor ?? Cursors.Arrow;
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover?.Hover?.Invoke(false);
        _hover = null;
        base.OnMouseLeave(e);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = Pos(e);
        if (e.ClickCount == 2)
        {
            // 原版用 <Double-Button-1> 把结果直接入队。Panel 没有 OnMouseDoubleClick 可重写，
            // 只能在这里按 ClickCount 分辨。
            DoubleClick?.Invoke(p.X, p.Y);
            e.Handled = true;
        }
        else
        {
            var hit = _scene.At(p.X, p.Y);
            if (hit?.Drag != null)
            {
                // 带拖动回调的命中区（滚动条等）：进入拖动，捕获鼠标直到松开。
                _drag = hit;
                CaptureMouse();
                hit.Drag(p.X, p.Y);
            }
            else
            {
                hit?.Click?.Invoke();
            }
        }
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag != null)
        {
            var d = _drag;
            _drag = null;
            d.DragEnd?.Invoke();
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag != null)
        {
            var d = _drag;
            _drag = null;
            d.DragEnd?.Invoke();
        }
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Wheel?.Invoke(e.Delta > 0 ? -3 : 3);
        e.Handled = true;
    }

    /// <summary>
    /// 在画布上叠一个原生 TextBox（只为了输入法/选区/光标），
    /// 边框与内缩由画布自己画，TextBox 本身无边框、字号按 Tk 的磅值换算。
    /// </summary>
    public TextBox Overlay(double xDev, double yDev, double wDev, double hDev, Fnt font,
        Brush fg, Action changed = null, Action submit = null)
    {
        var box = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = fg,
            CaretBrush = fg,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = font.Pt * 96.0 / 72.0,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = false
        };
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Display);
        Canvas.SetLeft(box, Metrics.Dip(xDev));
        Canvas.SetTop(box, Metrics.Dip(yDev));
        box.Width = Metrics.Dip(wDev);
        box.Height = Metrics.Dip(hDev);
        if (changed != null) box.TextChanged += (_, _) => changed();
        if (submit != null)
        {
            // 两条坑叠在一起：
            //  1) 单行 TextBox 会自己吞掉 Enter，KeyDown 收不到 → 必须用 PreviewKeyDown；
            //  2) 中文输入法开着时所有键都以 Key.ImeProcessed 送进来，真键在 ImeProcessedKey。
            box.PreviewKeyDown += (_, e) =>
            {
                var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
                if (key != Key.Return) return;
                e.Handled = true;
                submit();
            };
        }
        Children.Add(box);
        return box;
    }
}

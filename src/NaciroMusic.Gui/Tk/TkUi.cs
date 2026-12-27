using System;
using System.Windows.Media;

namespace NaciroMusic.Gui.Tk;

/// <summary>原版 theme.Btn 的三种调子。</summary>
public enum BtnKind
{
    /// <summary>细边框 + 白底。</summary>
    Ghost,
    /// <summary>实心黑底白字。</summary>
    Primary,
    /// <summary>纯文字，没有边框。</summary>
    Quiet
}

/// <summary>
/// 原版那几个手绘控件的自绘版本。
/// 位置/尺寸一律由调用方从 tools/layout/layout.json 与参照截图上量出来传进来，
/// 这里只负责「按 Tk 的规则上色」——包括禁用态、悬停态的颜色。
/// </summary>
public static class TkUi
{
    // 这些原来是静态 readonly Brush，在类加载时就固化了颜色，深色切换不会跟着变。
    // 改成动态属性，每次取色都按当前主题解析，自绘控件 Refresh 后即换色。
    public static Brush Line => Theme.Brush("#DFDFDF");
    public static Brush LineFocus => Theme.Brush("#C6C6C6");
    public static Brush HoverBg => Theme.Brush("#F4F4F4");
    public static Brush PickBg => Theme.Brush("#F0F0F0");
    public static Brush Text => Theme.Brush("#171717");
    public static Brush Muted => Theme.Brush("#8C8C8C");
    public static Brush Faint => Theme.Brush("#BDBDBD");
    public static Brush Ink => Theme.Brush("#111111");
    public static Brush Disabled => Theme.Brush("#ECECEC");
    public static Brush Ok => Theme.Brush("#1E7C51");
    public static Brush Err => Theme.Brush("#C0392B");
    public static Brush Warn => Theme.Brush("#A56A00");

    /// <summary>1px 细边框（四条线，和原版 highlightthickness=1 一样只在框内侧占 1px）。</summary>
    public static void Box(TkScene g, int x, int y, int w, int h, Brush line)
    {
        g.Line(x, y, w, 1, line);
        g.Line(x, y + h - 1, w, 1, line);
        g.Line(x, y, 1, h, line);
        g.Line(x + w - 1, y, 1, h, line);
    }

    /// <summary>
    /// 画一个按钮。<paramref name="textY"/> 是文字行高中心——这是量出来的，
    /// 因为 Tk 里 Label 在 Frame 内是居中排的，行高是奇数时会比框中心偏 1 像素。
    /// </summary>
    public static void Btn(TkScene g, BtnKind kind, int x, int y, int w, int h, string text,
        int textY, bool enabled, bool hover, Fnt font, Action click, Action<bool> hovered = null)
    {
        // null = 不填充底色（Ghost/Quiet 的默认态，直接透出背景）。
        Brush bg = null;
        Brush fg = Text;
        Brush border = null;

        switch (kind)
        {
            case BtnKind.Ghost:
                fg = enabled ? Text : Faint;
                border = Line;
                if (enabled && hover) bg = HoverBg;
                break;
            case BtnKind.Primary:
                bg = enabled ? Theme.PrimaryBg : Disabled;
                fg = enabled ? Theme.PrimaryFg : Muted;
                break;
            case BtnKind.Quiet:
                fg = enabled ? Muted : Faint;
                if (enabled && hover) { bg = HoverBg; fg = Text; }
                break;
        }

        if (bg != null) g.Fill(x, y, w, h, bg);
        if (border != null) Box(g, x, y, w, h, border);
        g.Text(x + w / 2, textY, text, font, fg, A.Center);
        if (click != null)
            g.Hit(x, y, w, h, enabled ? click : null, hovered, enabled ? System.Windows.Input.Cursors.Hand : null);
    }

    /// <summary>按像素硬裁：Treeview 的单元格是直接截断，不补省略号。</summary>
    public static string Cut(string text, Fnt font, int maxw)
    {
        if (string.IsNullOrEmpty(text) || font.Measure(text) <= maxw) return text ?? "";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.Measure(text[..mid]) <= maxw) lo = mid;
            else hi = mid - 1;
        }
        return text[..lo];
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NaciroMusic.Core;
using NaciroMusic.Downloader;
using NaciroMusic.Gui.Tk;

namespace NaciroMusic.Gui;

/// <summary>
/// 「搜索歌曲」页，按原版 download_page.py 的坐标手绘。
/// 数字来自 tools/layout/layout.json（真机量出来的控件几何）+ 参照截图上的字形位置，
/// 单位一律是设备像素；绘制时由 TkScene 再换成 DIP。
/// </summary>
public sealed class SearchView : UserControl, IClientAware, IPageAware, IThemeAware
{
    private readonly TkCanvas _cv = new();
    private IMusicClient _client;
    private List<Candidate> _cands = new();
    private bool _searching;
    private string _sel;                       // 选中的 mid
    private string _hoverRow;
    private string _hoverKey;                  // 滚动条等非行元素的悬停状态（"vbar"）
    private int _scroll;
    // 滚动条拖动状态：按下瞬间记下起点，之后按鼠标位移 1:1 相对拖动（与歌单页一致）。
    private bool _barDragging;
    private int _barDragScroll0;
    private double _barDragY0;
    private string _count = "";
    private string _hint = "搜一首歌";
    private bool _hintOn = true;
    private TextBox _query;

    // ---- 头部
    private const int HLineY = 125;
    private const int PageRight = 35;
    // ---- 搜索框
    private const int FieldX = PageRight, FieldY = 148, FieldH = 45;
    private const int EntryX = 48, EntryY = 158, EntryH = 25;
    private const int SearchY = 148, SearchW = 72, SearchH = 45;
    // ---- 结果条
    private const int AddY = 212, AddW = 98, AddH = 39;
    // ---- 表格
    private const int TreeX = 30, TreeY = 261;
    private const int TreeRight = 27, TreeBottom = 12;
    private const int HeadH = 42, RowH = 41;
    private const int BarW = 8, BarGap = 2;     // 6px 滚动条 + pack padx=(2,0)

    /// <summary>
    /// 五列的文字锚点，直接从参照截图上量（ttk 实际分给每列的宽度和 px() 换算差 1~2px，
    /// 按宽度累加会把后三列推偏）。X/Right 是相对表格左边缘的坐标，W 是这一列能放多宽。
    /// 出滚动条时整表左移 BarW+BarGap，「歌曲」列自己吃掉这 10px；窗口变宽时多出来的宽度也全给「歌曲」列。
    /// </summary>
    private static (string Key, string Title, int X, int W, A Anchor)[] ColsFor(int contentW)
    {
        const int left = 10, artistW = 187, albumW = 180, durW = 72, markW = 127;
        int nameW = Math.Max(120, contentW - 636);           // 636 = 10 + 10 + 187 + 10 + 180 + 10 + 72 + 20 + 127
        int artistX = left + nameW + 10;
        int albumX = artistX + artistW + 10;
        int durRight = albumX + albumW + 10 + durW;
        int markX = durRight + 20;
        return new[]
        {
            ("name", "歌曲", left, nameW, A.Left),
            ("artist", "歌手", artistX, artistW, A.Left),
            ("album", "专辑", albumX, albumW, A.Left),
            ("dur", "时长", durRight, durW, A.Right),
            ("mark", "备注", markX, Math.Min(markW, Math.Max(20, contentW - 10 - markX)), A.Left),
        };
    }

    // 表格四边留白（参照截图：x=30..W-27，y=261..H-12）
    private static int FieldWFor(int W) => W - PageRight - SearchW - 12 - PageRight; // 设计宽度下 1030
    private static int SearchXFor(int W) => W - PageRight - SearchW;                 // 设计宽度下 1077
    private static int TreeWidthFor(int W) => W - TreeX - TreeRight;                 // 设计宽度下 1127
    private static int TreeHeightFor(int H) => H - TreeY - TreeBottom;               // 设计高度下 689

    public SearchView()
    {
        Content = _cv;
        _cv.Build = Build;
        _cv.Wheel = OnWheel;
        _cv.DoubleClick = OnDoubleClick;
        _cv.SizeChanged += (_, _) => _cv.Refresh();
        Loaded += (_, _) => { EnsureEditor(); _cv.Refresh(); };
    }

    private int _gen;                          // 账号切换后 +1，旧的搜索回调直接丢弃

    public void OnClient(IMusicClient client)
    {
        _client = client;
        _gen++;
        _searching = false;          // 旧账号的在途搜索作废，别把「搜索中」锁死
        // 换了账号：上一个账号的搜索结果不能留在屏幕上
        _cands = new List<Candidate>();
        _sel = null;
        _hoverRow = null;
        _hoverKey = null;
        _scroll = 0;
        _count = "";
        _hint = "搜一首歌";
        _hintOn = true;
        if (_query != null) _query.Text = "";
        _cv.Refresh();
    }
    public void OnShow() => _cv.Refresh();

    public void OnThemeChanged() => _cv.Refresh();

    // ---------------------------------------------------------------- 数据
    private void DoSearch()
    {
        var query = (_query?.Text ?? "").Trim();
        if (_client == null) { App.Current.Toast("先登录才能搜索", "warn"); return; }
        if (string.IsNullOrEmpty(query)) { App.Current.Toast("输入歌名再搜", "warn"); return; }
        if (_searching) return;

        _searching = true;
        _hint = "搜索中…";
        _hintOn = true;
        _cv.Refresh();

        var client = _client;
        var gen = _gen;
        Runtime.Run(() => Search.Find(client, query, 30),
            cands =>
            {
                if (gen != _gen) return;
                _searching = false;
                Fill(cands, query);
            },
            exc =>
            {
                if (gen != _gen) return;
                _searching = false;
                _hint = "搜索失败";
                _hintOn = true;
                _cv.Refresh();
                if (exc is AuthError) App.Current.HandleAuthError(FriendlyError.Describe(exc));
                else App.Current.Toast(FriendlyError.Describe(exc), "err");
            });
    }

    private void Fill(List<Candidate> cands, string query)
    {
        _cands = cands ?? new List<Candidate>();
        _sel = null;
        _hoverKey = null;
        _scroll = 0;
        if (_cands.Count == 0)
        {
            _count = "没有结果";
            _hint = $"没搜到「{Theme.Clip(query, 14)}」\n换个写法试试，或者去掉括号里的版本名";
            _hintOn = true;
        }
        else
        {
            _count = $"{_cands.Count} 条";
            _hintOn = false;
        }
        _cv.Refresh();
    }

    private void AddSelected()
    {
        if (string.IsNullOrEmpty(_sel)) return;
        var picked = _cands.Where(c => c.Mid == _sel).ToList();
        if (picked.Count == 0) return;
        if (App.Current.Download.Enqueue(picked) == 0) return;
        var names = picked[0].Title;
        App.Current.Toast($"已加入下载队列：{Theme.Clip(names, 26)}", "ok");
        _sel = null;
        _cv.Refresh();
    }

    // ---------------------------------------------------------------- 绘制
    private void Build(TkScene g)
    {
        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        g.Fill(0, 0, W, H, Theme.Bg);

        // 这一页的标题比「我的歌单」高 3px：原版头部少套了一层 frame（layout.json: y=27 vs 30）
        g.Text(38, 50, "搜索歌曲", Metrics.Title, TkUi.Text);
        g.Text(38, 92, "双击结果加入「下载队列」 · 保存目录在那边改", Metrics.Meta, TkUi.Muted);
        g.Line(0, HLineY, W, 1, Theme.Border);

        BuildSearchRow(g, W);
        BuildResultBar(g, W);
        BuildTable(g, W, H);
    }

    private void BuildSearchRow(TkScene g, int W)
    {
        int fieldW = FieldWFor(W);
        int searchX = SearchXFor(W);
        if (_query != null)
        {
            // 浮动输入框的几何跟着搜索框宽度走（窗口变化时重新贴合）
            Canvas.SetLeft(_query, Metrics.Dip(EntryX));
            Canvas.SetTop(_query, Metrics.Dip(EntryY));
            _query.Width = Metrics.Dip(Math.Max(80, fieldW - 26));
            _query.Height = Metrics.Dip(EntryH);
        }
        bool focused = _query != null && _query.IsFocused;
        TkUi.Box(g, FieldX, FieldY, fieldW, FieldH, focused ? TkUi.LineFocus : TkUi.Line);
        if (string.IsNullOrEmpty(_query?.Text))
            g.Text(EntryX + 1, 170, "输入歌名或「歌名 歌手」", Metrics.Body, TkUi.Faint);
        TkUi.Btn(g, BtnKind.Primary, searchX, SearchY, SearchW, SearchH, _searching ? "搜索中" : "搜索",
            170, !_searching, false, Metrics.Body, DoSearch);
    }

    private void BuildResultBar(TkScene g, int W)
    {
        g.Text(38, 231, "搜索结果", Metrics.MetaB, TkUi.Muted);
        if (!string.IsNullOrEmpty(_count)) g.Text(113, 231, _count, Metrics.Meta, TkUi.Faint);
        TkUi.Btn(g, BtnKind.Ghost, W - 35 - AddW, AddY, AddW, AddH, "加入队列", 231, _sel != null, false,
            Metrics.Body, AddSelected);
    }

    private void BuildTable(TkScene g, int W, int H)
    {
        int treeW = Math.Max(1, TreeWidthFor(W));
        int rowsH = Math.Max(1, TreeHeightFor(H) - HeadH);   // 首帧 ActualHeight 还没量出来时为 0，防除零
        int totalRows = _cands.Count * RowH;
        _scroll = Math.Clamp(_scroll, 0, Math.Max(0, totalRows - rowsH));
        bool needBar = _cands.Count > 0 && totalRows > rowsH;
        int cw = treeW - (needBar ? BarW + BarGap : 0);
        var cols = ColsFor(cw);

        // 表头：ttk 的 padding=(px(8), px(9)) = (10,11)，行高 20 + 上下 11 = 42
        foreach (var cur in cols)
            g.Text(TreeX + cur.X, 282, cur.Title, Metrics.Meta, TkUi.Muted, cur.Anchor);

        int rowsY = TreeY + HeadH;
        int first = Math.Max(0, _scroll / RowH);
        int last = Math.Min(_cands.Count, first + rowsH / RowH + 2);
        for (int i = first; i < last; i++)
        {
            var c = _cands[i];
            int y = rowsY + i * RowH - _scroll;
            if (y + RowH < rowsY || y > rowsY + rowsH) continue;
            bool picked = c.Mid == _sel;
            if (picked) g.Fill(TreeX, y, cw, RowH, TkUi.PickBg);
            var fg = c.Vip || c.PaidAlbum ? TkUi.Warn : TkUi.Text;
            int ty = y + 20;
            foreach (var cur in cols)
            {
                var text = cur.Key switch
                {
                    "name" => c.Name,
                    "artist" => c.Artist,
                    "album" => c.Album,
                    "dur" => c.Duration,
                    _ => MarkText(c)
                } ?? "";
                g.Text(TreeX + cur.X, ty, TkUi.Cut(text, Metrics.Body, cur.W), Metrics.Body, fg, cur.Anchor);
            }
            string mid = c.Mid;
            g.Hit(TreeX, y, cw, RowH,
                () => { _sel = _sel == mid ? null : mid; _cv.Refresh(); },
                on => { _hoverRow = on ? mid : null; _cv.Refresh(); },
                Cursors.Hand);
        }

        if (_hintOn && !string.IsNullOrEmpty(_hint))
        {
            var lines = _hint.Split('\n');
            // 表框中心在 859.5，取整后往右落 1px 才能让字形压在参照的同一列上
            int cx = TreeX + treeW / 2 + 1;
            // 原版 place(rely=0.42) 的锚点落在表格框上：261 + 689*0.42 = 550
            int cy = TreeY + (int)(TreeHeightFor(H) * 0.42);
            int top = cy - (lines.Length - 1) * 10;
            for (int i = 0; i < lines.Length; i++)
                g.Text(cx, top + i * 20, lines[i], Metrics.Meta, TkUi.Faint, A.Center);
        }

        if (needBar)
        {
            int bx = TreeX + treeW - BarW;
            int total = _cands.Count * RowH;
            int maxScroll = Math.Max(1, total - rowsH);
            int thumbH = Math.Max(24, rowsH * rowsH / total);
            int thumbY = rowsY + (int)((rowsH - thumbH) * (_scroll / (double)maxScroll));

            // 与歌单页一致：悬停时轨道和滑块一起加粗 2px（向左扩、保持贴右），颜色各深一档。
            bool barHover = _hoverKey == "vbar";
            int bw = barHover ? BarW + 2 : BarW;
            int bxx = bx - (bw - BarW);
            g.Fill(bxx, rowsY, bw, rowsH, Theme.Brush(barHover ? "#ECECEC" : "#F7F7F7"));
            g.Fill(bxx, thumbY, bw, thumbH, Theme.Brush(barHover ? "#B8B8B8" : "#D2D2D2"));

            // 按住拖动：按下时记下起点并按鼠标位移 1:1 相对拖动；按在滑轨空白处则先让滑块中心跳到鼠标位置。
            g.Hit(bxx - 2, rowsY, bw + 4, rowsH, null,
                on => SetHover("vbar", on), null, (mx, my) =>
            {
                if (!_barDragging)
                {
                    _barDragging = true;
                    _barDragY0 = my;
                    bool onThumb = my >= thumbY && my < thumbY + thumbH;
                    _barDragScroll0 = onThumb
                        ? _scroll
                        : (int)Math.Round(Math.Clamp((my - rowsY - thumbH / 2.0) * (total - rowsH) / Math.Max(1, rowsH - thumbH), 0, total - rowsH));
                }
                double moved = (my - _barDragY0) * (total - rowsH) / Math.Max(1, rowsH - thumbH);
                _scroll = (int)Math.Round(Math.Clamp(_barDragScroll0 + moved, 0, total - rowsH));
                _cv.Refresh();
            },
                () => _barDragging = false);
        }
        _ = H;
    }

    private void SetHover(string key, bool on)
    {
        if (on) _hoverKey = key;
        else if (_hoverKey == key) _hoverKey = null;
        _cv.Refresh();
    }

    /// <summary>备注列：付费 / VIP / 非原版，最多三小段。</summary>
    private static string MarkText(Candidate c)
    {
        var parts = new List<string>();
        if (c.PaidAlbum) parts.Add("付费");
        else if (c.Vip) parts.Add("VIP");
        if (c.Tags().Contains("非原版")) parts.Add("非原版");
        return string.Join(" · ", parts);
    }

    // ---------------------------------------------------------------- 交互
    private void EnsureEditor()
    {
        if (_query != null) return;
        _query = _cv.Overlay(EntryX, EntryY, 1004, EntryH, Metrics.Body, TkUi.Text,
            () => _cv.Refresh(), DoSearch);
        // 焦点进出都要重画：原版的边框会从 #DFDFDF 变到 #C6C6C6
        _query.GotFocus += (_, _) => _cv.Refresh();
        _query.LostFocus += (_, _) => _cv.Refresh();
        _cv.Refresh();
    }

    private void OnWheel(int units)
    {
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        int rowsH = TreeHeightFor(H) - HeadH;
        int total = _cands.Count * RowH;
        _scroll = Math.Clamp(_scroll + units * 23, 0, Math.Max(0, total - rowsH));
        _cv.Refresh();
    }

    private void OnDoubleClick(double x, double y)
    {
        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        if (x * Metrics.Scale < TreeX || x * Metrics.Scale > TreeX + TreeWidthFor(W)) return;
        int rowsY = TreeY + HeadH;
        if (y * Metrics.Scale < rowsY) return;
        int index = (int)((y * Metrics.Scale - rowsY + _scroll) / RowH);
        if (index < 0 || index >= _cands.Count) return;
        _sel = _cands[index].Mid;
        AddSelected();
    }
}

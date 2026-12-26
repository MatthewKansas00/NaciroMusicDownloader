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
public sealed class SearchView : UserControl, IClientAware, IPageAware
{
    private readonly TkCanvas _cv = new();
    private IMusicClient _client;
    private List<Candidate> _cands = new();
    private bool _searching;
    private string _sel;                       // 选中的 mid
    private string _hoverRow;
    private int _scroll;
    private string _count = "";
    private string _hint = "搜一首歌";
    private bool _hintOn = true;
    private TextBox _query;

    // ---- 头部
    private const int HLineY = 125;
    // ---- 搜索框
    private const int FieldX = 35, FieldY = 148, FieldW = 1030, FieldH = 45;
    private const int EntryX = 48, EntryY = 158, EntryW = 1004, EntryH = 25;
    private const int SearchX = 1077, SearchY = 148, SearchW = 72, SearchH = 45;
    // ---- 结果条
    private const int AddX = 1051, AddY = 212, AddW = 98, AddH = 39;
    // ---- 表格
    private const int TreeX = 30, TreeY = 261, TreeW = 1127, TreeH = 689;
    private const int HeadH = 42, RowH = 41;
    private const int BarW = 8, BarGap = 2;     // 6px 滚动条 + pack padx=(2,0)

    /// <summary>
    /// 五列的文字锚点，直接从参照截图上量（ttk 实际分给每列的宽度和 px() 换算差 1~2px，
    /// 按宽度累加会把后三列推偏）。X/Right 是页面内坐标，W 是这一列能放多宽。
    /// 出滚动条时整表左移 BarW+BarGap，「歌曲」列自己吃掉这 10px。
    /// </summary>
    private static readonly (string Key, string Title, int X, int Right, int W, A Anchor)[] Cols =
    {
        ("name", "歌曲", 40, 0, 481, A.Left),
        ("artist", "歌手", 541, 0, 187, A.Left),
        ("album", "专辑", 738, 0, 180, A.Left),
        ("dur", "时长", 0, 1000, 72, A.Right),
        ("mark", "备注", 1020, 0, 127, A.Left),
    };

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
        _scroll = 0;
        _count = "";
        _hint = "搜一首歌";
        _hintOn = true;
        if (_query != null) _query.Text = "";
        _cv.Refresh();
    }
    public void OnShow() => _cv.Refresh();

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
        g.Fill(0, 0, W, H, Brushes.White);

        // 这一页的标题比「我的歌单」高 3px：原版头部少套了一层 frame（layout.json: y=27 vs 30）
        g.Text(38, 50, "搜索歌曲", Metrics.Title, TkUi.Text);
        g.Text(38, 92, "双击结果加入「下载队列」 · 保存目录在那边改", Metrics.Meta, TkUi.Muted);
        g.Line(0, HLineY, W, 1, Theme.Border);

        BuildSearchRow(g);
        BuildResultBar(g);
        BuildTable(g, H);
    }

    private void BuildSearchRow(TkScene g)
    {
        bool focused = _query != null && _query.IsFocused;
        TkUi.Box(g, FieldX, FieldY, FieldW, FieldH, focused ? TkUi.LineFocus : TkUi.Line);
        if (string.IsNullOrEmpty(_query?.Text))
            g.Text(EntryX + 1, 170, "输入歌名或「歌名 歌手」", Metrics.Body, TkUi.Faint);
        TkUi.Btn(g, BtnKind.Primary, SearchX, SearchY, SearchW, SearchH, _searching ? "搜索中" : "搜索",
            170, !_searching, false, Metrics.Body, DoSearch);
    }

    private void BuildResultBar(TkScene g)
    {
        g.Text(38, 231, "搜索结果", Metrics.MetaB, TkUi.Muted);
        if (!string.IsNullOrEmpty(_count)) g.Text(113, 231, _count, Metrics.Meta, TkUi.Faint);
        TkUi.Btn(g, BtnKind.Ghost, AddX, AddY, AddW, AddH, "加入队列", 231, _sel != null, false,
            Metrics.Body, AddSelected);
    }

    private void BuildTable(TkScene g, int H)
    {
        int rowsH = TreeH - HeadH;
        bool needBar = _cands.Count * RowH > rowsH;
        int cw = TreeW - (needBar ? BarW + BarGap : 0);
        int shift = needBar ? -(BarW + BarGap) : 0;

        // 表头：ttk 的 padding=(px(8), px(9)) = (10,11)，行高 20 + 上下 11 = 42
        foreach (var cur in Cols)
        {
            int tx = (cur.Anchor == A.Right ? cur.Right : cur.X) + (cur.Key == "name" ? 0 : shift);
            g.Text(tx, 282, cur.Title, Metrics.Meta, TkUi.Muted, cur.Anchor);
        }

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
            foreach (var cur in Cols)
            {
                var text = cur.Key switch
                {
                    "name" => c.Name,
                    "artist" => c.Artist,
                    "album" => c.Album,
                    "dur" => c.Duration,
                    _ => MarkText(c)
                } ?? "";
                int tx = (cur.Anchor == A.Right ? cur.Right : cur.X) + (cur.Key == "name" ? 0 : shift);
                g.Text(tx, ty, TkUi.Cut(text, Metrics.Body, cur.W), Metrics.Body, fg, cur.Anchor);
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
            int cx = TreeX + TreeW / 2 + 1;
            // 原版 place(rely=0.42) 的锚点落在表格框上：261 + 689*0.42 = 550
            int cy = 550;
            int top = cy - (lines.Length - 1) * 10;
            for (int i = 0; i < lines.Length; i++)
                g.Text(cx, top + i * 20, lines[i], Metrics.Meta, TkUi.Faint, A.Center);
        }

        if (needBar)
        {
            int bx = TreeX + TreeW - BarW;
            int total = _cands.Count * RowH;
            int thumbH = Math.Max(24, rowsH * rowsH / total);
            int thumbY = rowsY + (int)((rowsH - thumbH) * (_scroll / (double)Math.Max(1, total - rowsH)));
            g.Fill(bx, rowsY, BarW, rowsH, Theme.Brush("#F7F7F7"));
            g.Fill(bx, thumbY, BarW, thumbH, Theme.Brush("#D2D2D2"));
        }
        _ = H;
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
        _query = _cv.Overlay(EntryX, EntryY, EntryW, EntryH, Metrics.Body, TkUi.Text,
            () => _cv.Refresh(), DoSearch);
        // 焦点进出都要重画：原版的边框会从 #DFDFDF 变到 #C6C6C6
        _query.GotFocus += (_, _) => _cv.Refresh();
        _query.LostFocus += (_, _) => _cv.Refresh();
        _cv.Refresh();
    }

    private void OnWheel(int units)
    {
        int rowsH = TreeH - HeadH;
        int total = _cands.Count * RowH;
        _scroll = Math.Clamp(_scroll + units * 23, 0, Math.Max(0, total - rowsH));
        _cv.Refresh();
    }

    private void OnDoubleClick(double x, double y)
    {
        if (x * Metrics.Scale < TreeX || x * Metrics.Scale > TreeX + TreeW) return;
        if (y * Metrics.Scale < TreeY + HeadH) return;
        int index = (int)((y * Metrics.Scale - TreeY - HeadH + _scroll) / RowH);
        if (index < 0 || index >= _cands.Count) return;
        _sel = _cands[index].Mid;
        AddSelected();
    }
}

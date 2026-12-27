using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NaciroMusic.Core;
using NaciroMusic.Core.Export;
using NaciroMusic.Gui.Tk;

namespace NaciroMusic.Gui;

/// <summary>
/// 「我的歌单」页，按原版 export_page.py 的坐标手绘。
/// 所有几何数字都来自 tools/layout/layout.json 和参照截图，单位是设备像素，
/// 绘制时再除以 1.25 换成 WPF 的 DIP——这样 1px 线正好落在一个物理像素上。
/// 功能与原版逐条一致：Ctrl 多选歌单、快速选中（回车/红框报错/说明浮层）、
/// 导出歌单与下载选中歌曲各自的设置浮层（格式/目录/打开文件夹）。
/// </summary>
public sealed class ExportView : UserControl, IClientAware, IPageAware, IThemeAware
{
    private readonly TkCanvas _cv = new();
    private IMusicClient _client;
    private List<Playlist> _all = new();
    private List<Playlist> _shown = new();
    private readonly List<string> _picked = new();          // 选中的歌单 id，保持点击顺序
    private string _primary;                                // 右侧正在显示的
    private string _current;                                // 表格里正在显示的（track 所属）
    private readonly Dictionary<string, List<Track>> _tracks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _checks = new(StringComparer.Ordinal);
    private int _gen;                                       // 账号切换后 +1，旧账号的在途请求作废
    private int _seq;                                       // 切歌单时 +1，旧歌单的曲目请求作废
    private string _filter = "";
    private int _listScroll, _rowScroll;
    private string _hoverKey;
    // 曲目表滚动条拖动状态：按下瞬间记下起点，之后按鼠标位移 1:1 相对拖动，
    // 滑块不会被「吸」到鼠标中心，也不会因为指数逼近在停顿/快速起手时显得卡顿。
    private bool _barDragging;
    private int _barDragScroll0;
    private double _barDragY0;
    private int _lastRowClickSt;
    private string _lastRowClickId;

    private bool _listBusy;
    private bool _forceTracks;                              // 本次刷新要求曲目也绕过 6 小时缓存重新拉取
    private string _listHint = "";
    private string _trackHint = "左侧选一个歌单";
    private bool _trackHintOn = true;
    private string _plMeta = "";

    // ---- 快速选中
    private bool _quickError;
    private string _quickHint = "";

    // ---- 偏好 / 导出设置
    private readonly string[] _fmtList;
    private string _fmt;
    private string _exportDir;
    private bool _exportBusy;

    private TextBox _filterBox, _quickBox;

    // ---- 打开中的设置浮层
    private WindowPopover _exportPop, _downloadPop, _helpPop;
    private TextBlock _expPath, _expHint;
    private FlatButton _expGo;
    private TextBlock _dlCount, _dlPath;
    private FlatButton _dlGo;

    // ---- 几何常量
    private const int PaneW = 335, CheckW = 52, RowH = 42, HeadH = 40, BoxSz = 16;
    private const int ToolCheckSz = 17;
    private const int ColNumW = 58, ColArtistW = 210, ColDurW = 75, ColTagW = 90;
    private const int TableRight = 27, TableBottom = 13;
    private const int ListRowH = 77;
    private const int WheelStep = 23;               // 原版 yscrollincrement = px(18) = 23

    /// <summary>歌单栏宽度：窗口变宽时按设计比例（335/1184）一起变宽，但不小于设计宽度。</summary>
    private static int PaneWidthFor(int W) => Math.Max(PaneW, (int)Math.Round(PaneW * W / (double)Metrics.DesignW));

    private static readonly List<Track> EmptyTracks = new();
    private static readonly HashSet<string> EmptyChecks = new();

    private static Brush B(string hex) => Theme.Brush(hex);

    public ExportView()
    {
        Content = _cv;
        _cv.Build = Build;
        _cv.Wheel = OnWheel;
        _cv.SizeChanged += (_, _) => _cv.Refresh();
        Loaded += (_, _) => { EnsureEditors(); _cv.Refresh(); };

        var formats = Formats.Available();
        _fmtList = formats.Length > 0 ? formats : new[] { "csv" };
        var want = (Jsonx.Str(Store.Load(), "format") ?? "").ToLowerInvariant();
        _fmt = _fmtList.Contains(want) ? want : _fmtList[0];
        _exportDir = Store.Preferred("export_dir", "export");
    }

    public void OnClient(IMusicClient client)
    {
        ClosePopovers();
        _client = client;
        _gen++;
        _seq++;
        _all = new List<Playlist>();
        _shown = new List<Playlist>();
        _picked.Clear();
        _tracks.Clear();
        _checks.Clear();
        _primary = null;
        _current = null;
        _filter = "";
        _listScroll = 0;
        _rowScroll = 0;
        _hoverKey = null;
        _listBusy = false;
        _forceTracks = false;
        _listHint = client == null ? "还没登录\n点左下角账号扫码登录" : "";
        _plMeta = "";
        _trackHint = "左侧选一个歌单";
        _trackHintOn = true;
        _quickError = false;
        _quickHint = "";
        if (_filterBox != null) _filterBox.Text = "";
        if (_quickBox != null) _quickBox.Text = "";
        UpdateActions();
        if (client != null) RefreshPlaylists(false);
    }

    public void OnShow()
    {
        if (_client == null && _all.Count == 0) _listHint = "还没登录\n点左下角账号扫码登录";
        _cv.Refresh();
    }

    public void OnThemeChanged() => _cv.Refresh();

    // ---------------------------------------------------------------- 数据
    private List<Track> ShownTracks =>
        _current != null && _tracks.TryGetValue(_current, out var t) ? t : EmptyTracks;

    private HashSet<string> ShownChecks =>
        _current != null && _checks.TryGetValue(_current, out var s) ? s : EmptyChecks;

    private HashSet<string> GetChecks(string pid)
    {
        if (!_checks.TryGetValue(pid, out var set))
            _checks[pid] = set = new HashSet<string>(StringComparer.Ordinal);
        return set;
    }

    private int CheckedCount()
    {
        var set = ShownChecks;
        if (set.Count == 0) return 0;
        int n = 0;
        foreach (var t in ShownTracks)
            if (set.Contains(t.Index.ToString())) n++;
        return n;
    }

    private List<Track> CheckedTracks()
    {
        var set = ShownChecks;
        if (set.Count == 0) return new List<Track>();
        return ShownTracks.Where(t => set.Contains(t.Index.ToString())).ToList();
    }

    private bool CanExport() => _picked.Count > 0 && _client != null;
    private bool CanDownload() => _client != null && CheckedCount() > 0;

    private void RefreshPlaylists(bool force)
    {
        if (_client == null) { App.Current.Toast("先登录才能读取云端歌单", "warn"); return; }
        var client = _client;
        var gen = _gen;
        var prevPrimary = _primary;
        _listBusy = true;
        _listHint = "载入中…";
        _cv.Refresh();
        Runtime.Run(() => client.Playlists(force), list =>
        {
            if (gen != _gen) return;
            _listBusy = false;
            _all = list ?? new List<Playlist>();
            _tracks.Clear();
            _checks.Clear();
            _current = null;
            _picked.Clear();
            _primary = null;
            _seq++;
            _trackHint = "左侧选一个歌单";
            _trackHintOn = true;
            _plMeta = "";
            _quickError = false;
            _quickHint = "";
            _forceTracks = force;
            ResetQuick();
            ApplyFilterCore();
            if (_all.Count == 0)
            {
                _forceTracks = false;
                _listHint = "这个账号下没有歌单";
                UpdateActions();
            }
            else
            {
                // 刷新后尽量停在原来选中的歌单上，找不到再回到第一个
                var keep = string.IsNullOrEmpty(prevPrimary) ? null : _all.FirstOrDefault(p => p.Id == prevPrimary);
                PickPlaylist(keep ?? _all[0], additive: false);
            }
        }, exc =>
        {
            if (gen != _gen) return;
            _listBusy = false;
            _listHint = "读取失败";
            _cv.Refresh();
            if (exc is AuthError) App.Current.HandleAuthError(FriendlyError.Describe(exc));
            else App.Current.Toast(FriendlyError.Describe(exc), "err");
        });
    }

    private void ApplyFilter()
    {
        _filter = _filterBox?.Text ?? "";
        if (_all.Count == 0) { _cv.Refresh(); return; }
        ApplyFilterCore();
        _cv.Refresh();
    }

    private void ApplyFilterCore()
    {
        var key = (_filter ?? "").Trim().ToLowerInvariant();
        _shown = string.IsNullOrEmpty(key)
            ? _all.ToList()
            : _all.Where(p => (p.Name ?? "").ToLowerInvariant().Contains(key)
                              || (p.Creator ?? "").ToLowerInvariant().Contains(key)).ToList();
        _listScroll = 0;
        if (_listBusy) return;
        if (_all.Count > 0)
            _listHint = _shown.Count == 0 ? "没有匹配的歌单" : "";
    }

    private void PickPlaylist(Playlist pl, bool additive)
    {
        if (additive && _picked.Contains(pl.Id))
        {
            _picked.Remove(pl.Id);
            if (_primary == pl.Id)
                _primary = _picked.Count > 0 ? _picked[^1] : null;
            ShowPrimary();
            return;
        }
        if (additive) _picked.Add(pl.Id);
        else
        {
            _picked.Clear();
            _picked.Add(pl.Id);
        }
        _primary = pl.Id;
        ShowPrimary();
    }

    private void ShowPrimary()
    {
        var pid = _primary;
        if (string.IsNullOrEmpty(pid))
        {
            _plMeta = "";
            ClearTable();
            _trackHint = "左侧选一个歌单";
            _trackHintOn = true;
            UpdateActions();
            return;
        }
        var pl = _all.FirstOrDefault(p => p.Id == pid);
        if (pl == null) return;
        if (_tracks.TryGetValue(pid, out var cached))
        {
            _forceTracks = false;
            FillTracks(pid, cached);
            return;
        }
        _plMeta = "载入中…";
        ClearTable();
        _trackHint = "载入歌曲…";
        _trackHintOn = true;
        UpdateActions();
        LoadTracks(pl);
    }

    private void LoadTracks(Playlist pl)
    {
        var client = _client;
        if (client == null) return;
        // 点「刷新」时连同曲目一起绕过本地缓存重新拉（否则 6 小时内的曲目缓存会让新收藏的歌不出现）
        var refresh = _forceTracks;
        _forceTracks = false;
        var gen = _gen;
        var token = ++_seq;
        Runtime.Run(() => client.Tracks(pl, refresh), tracks =>
        {
            if (gen != _gen || token != _seq || _primary != pl.Id) return;
            _tracks[pl.Id] = tracks ?? new List<Track>();
            if (_primary == pl.Id) FillTracks(pl.Id, _tracks[pl.Id]);
        }, exc =>
        {
            if (gen != _gen || token != _seq || _primary != pl.Id) return;
            _plMeta = "";
            _trackHint = "读取失败";
            _trackHintOn = true;
            _cv.Refresh();
            if (exc is AuthError) App.Current.HandleAuthError(FriendlyError.Describe(exc));
            else App.Current.Toast(FriendlyError.Describe(exc), "err");
        });
    }

    private void ClearTable()
    {
        _current = null;
        _rowScroll = 0;
        _lastRowClickId = null;
        ResetQuick();
    }

    private void FillTracks(string pid, List<Track> tracks)
    {
        _current = pid;
        _rowScroll = 0;
        _lastRowClickId = null;
        _plMeta = $"{tracks.Count} 首";
        if (tracks.Count == 0)
        {
            _trackHint = "这个歌单是空的";
            _trackHintOn = true;
        }
        else
        {
            _trackHint = "";
            _trackHintOn = false;
        }
        ResetQuick();
        UpdateActions();
    }

    private void ToggleRow(string iid)
    {
        if (_current == null) return;
        int now = Environment.TickCount;
        // 连点两下（双击习惯）只算一次，否则勾上又立刻取消，看着像没反应
        if (iid == _lastRowClickId && unchecked((uint)(now - _lastRowClickSt)) < 300) return;
        _lastRowClickId = iid;
        _lastRowClickSt = now;
        var set = GetChecks(_current);
        if (!set.Remove(iid)) set.Add(iid);
        UpdateActions();
    }

    private void ToggleCheckAll()
    {
        if (_current == null) return;
        var tracks = ShownTracks;
        if (tracks.Count == 0) return;
        var set = GetChecks(_current);
        bool all = tracks.All(t => set.Contains(t.Index.ToString()));
        set.Clear();
        if (!all)
            foreach (var t in tracks) set.Add(t.Index.ToString());
        UpdateActions();
    }

    // ---------------------------------------------------------------- 快捷选中
    private string QuickText => (_quickBox?.Text ?? "").Trim();

    private void OnQuickChanged()
    {
        _quickError = false;
        var text = QuickText;
        if (text.Length == 0)
        {
            _quickHint = "";
        }
        else
        {
            try
            {
                var spans = QuickSelect.Parse(text, ShownTracks.Count);
                _quickHint = $"将选中 {QuickSelect.Count(spans)} 首";
            }
            catch (QuickError)
            {
                _quickHint = "";
            }
        }
        _cv.Refresh();
    }

    private void ApplyQuick()
    {
        int total = ShownTracks.Count;
        var text = QuickText;
        if (total == 0) { App.Current.Toast("先选一个歌单", "warn"); return; }
        if (text.Length == 0) { QuickFailed("先输入序号，比如 10-20,50-100", "warn"); return; }
        List<(int lo, int hi)> spans;
        try { spans = QuickSelect.Parse(text, total); }
        catch (QuickError e) { QuickFailed($"语法错误：{e.Message}", "err"); return; }
        _quickError = false;
        var set = GetChecks(_current);
        set.Clear();
        foreach (var i in QuickSelect.Expand(spans)) set.Add(i.ToString());
        int got = CheckedCount();
        _quickHint = $"已选中 {got} 首";
        App.Current.Toast($"已选中 {got} 首（{QuickSelect.Describe(spans)}）", "ok");
        UpdateActions();
    }

    private void QuickFailed(string message, string kind)
    {
        _quickError = true;
        _quickHint = "";
        App.Current.Toast(message, kind);
        _quickBox?.Focus();
        _cv.Refresh();
    }

    private void ResetQuick()
    {
        _quickError = false;
        _quickHint = "";
        if (_quickBox != null && _quickBox.Text.Length > 0) _quickBox.Text = "";
    }

    // ---------------------------------------------------------------- 绘制
    private void Build(TkScene g)
    {
        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        g.Fill(0, 0, W, H, B("#FFFFFF"));

        int paneW = PaneWidthFor(W);

        BuildHeader(g, W);
        g.Line(0, 99, W, 1, B("#ECECEC"));

        int bodyBottom = H - 77;
        BuildList(g, bodyBottom, paneW);
        g.Line(paneW, 100, 1, bodyBottom - 100, B("#ECECEC"));
        BuildRight(g, W, bodyBottom, paneW);

        g.Line(0, H - 1, W, 1, B("#ECECEC"));
        BuildFooter(g, W, H, H - 77);
        LayoutEditors(W);
    }

    /// <summary>浮动输入框的几何跟随自适应布局（歌单栏变宽、右侧内容整体右移时重新贴合）。</summary>
    private void LayoutEditors(int W)
    {
        int paneW = PaneWidthFor(W);
        int rx = paneW + 34;
        if (_filterBox != null)
        {
            Canvas.SetLeft(_filterBox, Metrics.Dip(48));
            Canvas.SetTop(_filterBox, Metrics.Dip(168));
            _filterBox.Width = Metrics.Dip(Math.Max(60, paneW - 81));
            _filterBox.Height = Metrics.Dip(25);
        }
        if (_quickBox != null)
        {
            Canvas.SetLeft(_quickBox, Metrics.Dip(rx + 203));
            Canvas.SetTop(_quickBox, Metrics.Dip(172));
            _quickBox.Width = Metrics.Dip(182);
            _quickBox.Height = Metrics.Dip(22);
        }
    }

    private void BuildHeader(TkScene g, int W)
    {
        g.Text(38, 53, "我的歌单", Metrics.Title, B("#171717"));
        const int bw = 74, bh = 47;
        int bx = W - 35 - bw;
        bool on = !_listBusy;
        if (on && _hoverKey == "refresh") g.Fill(bx, 32, bw, bh, TkUi.HoverBg);
        TkUi.Box(g, bx, 32, bw, bh, TkUi.Line);
        g.Text(bx + bw / 2, 32 + bh / 2, "刷新", Metrics.Body,
            on ? TkUi.Text : TkUi.Faint, A.Center);
        if (on)
            g.Hit(bx, 32, bw, bh, () => RefreshPlaylists(true),
                h => SetHover("refresh", h), Cursors.Hand);
    }

    private void BuildList(TkScene g, int bottom, int paneW)
    {
        g.Text(38, 132, "歌单", Metrics.MetaB, B("#8C8C8C"));
        g.Text(paneW - 20, 132, $"{_shown.Count} 个", Metrics.Meta, B("#BDBDBD"), A.Right);

        // 搜索歌单：1px 边框 + 内缩 13/10（原版 Field 的 highlightthickness=1）
        int fx = 35, fy = 158, fw = Math.Max(120, paneW - 35 - 20), fh = 45;
        bool filterFocused = _filterBox != null && _filterBox.IsFocused;
        TkUi.Box(g, fx, fy, fw, fh, filterFocused ? TkUi.LineFocus : TkUi.Line);
        if (string.IsNullOrEmpty(_filter) && !filterFocused)
            g.Text(fx + 14, fy + fh / 2, "搜索歌单", Metrics.Body, B("#BDBDBD"));

        int lx = 32, ly = 213, lw = Math.Max(80, paneW - 42), lh = Math.Max(0, bottom - ly);
        g.Fill(lx, ly, lw, lh, B("#FFFFFF"));
        int rows = _shown.Count;
        for (int i = 0; i < rows; i++)
        {
            int y = ly + i * ListRowH - _listScroll;
            if (y + ListRowH < ly || y > bottom) continue;
            var pl = _shown[i];
            bool selected = _picked.Contains(pl.Id);
            bool primary = pl.Id == _primary;
            string hk = "pl:" + pl.Id;
            var bg = selected ? B("#F0F0F0") : (_hoverKey == hk ? B("#F4F4F4") : B("#FFFFFF"));
            g.Fill(lx, y, lw, ListRowH, bg);
            if (selected) g.Fill(lx, y, 2, ListRowH, B("#111111"));
            int textMax = Math.Max(40, lw - 40);
            var name = ClipTo(pl.Name ?? "", primary ? Metrics.BodyB : Metrics.Body, textMax);
            var meta = $"{pl.TrackCount} 首";
            if (!string.IsNullOrEmpty(pl.Creator)) meta += $" · {pl.Creator}";
            if (pl.Special) meta += " · 系统歌单";
            meta = ClipTo(meta, Metrics.Meta, textMax);
            g.Text(lx + 20, y + 24, name, primary ? Metrics.BodyB : Metrics.Body, B("#171717"));
            g.Text(lx + 20, y + 56, meta, Metrics.Meta, B("#BDBDBD"));
            var plRef = pl;
            int hy = Math.Max(y, ly), hb = Math.Min(y + ListRowH, bottom);
            if (hb > hy)
                g.Hit(lx, hy, lw, hb - hy,
                    () => PickPlaylist(plRef, (Keyboard.Modifiers & ModifierKeys.Control) != 0),
                    on => SetHover(hk, on), Cursors.Hand);
        }

        // 歌单栏原版那条 ttk 滚动条在两张参照截图里都没出现（Scroll._sync_bar 从没被
        // 喂过分数值），照原样不画；滚轮依旧能滚。

        if (!string.IsNullOrEmpty(_listHint))
            DrawHint(g, _listHint, (paneW + 1) / 2, 100 + (bottom - 100) * 35 / 100, Metrics.Meta, TkUi.Faint);
    }

    private void BuildRight(TkScene g, int W, int bottom, int paneW)
    {
        int rx = paneW + 34;                                  // 右侧内容起点（设计 369）
        var pl = _primary != null ? _all.FirstOrDefault(p => p.Id == _primary) : null;
        g.Text(rx, 136, pl != null ? Theme.Clip(pl.Name, 26) : "未选择歌单", Metrics.H1, B("#171717"));
        if (pl != null && !string.IsNullOrEmpty(_plMeta))
            g.Text(W - 35 - 3, 136, _plMeta, Metrics.Meta, B("#BDBDBD"), A.Right);

        // ---- 工具条：全选 / 快速选中 / 选中 / 问号
        int ty = 165;
        int rowCount = ShownTracks.Count;
        int nCk = CheckedCount();
        bool allChecked = rowCount > 0 && nCk == rowCount;
        bool checkHover = _hoverKey == "checkall";
        g.Check(rx + 18, 175, ToolCheckSz, allChecked, B("#111111"), B("#A6A6A6"));
        g.Hit(rx + 16, 172, 73, 26, ToggleCheckAll, on => SetHover("checkall", on), Cursors.Hand);
        g.Text(rx + 47, ty + 18, "全选", Metrics.Meta, checkHover ? TkUi.Text : B("#8C8C8C"));

        g.Text(rx + 117, ty + 18, "快速选中", Metrics.Meta, B("#8C8C8C"));

        int qx = rx + 190, qy = ty, qw = 208, qh = 36;
        bool quickFocused = _quickBox != null && _quickBox.IsFocused;
        var qline = _quickError ? TkUi.Err : (quickFocused ? TkUi.LineFocus : TkUi.Line);
        TkUi.Box(g, qx, qy, qw, qh, qline);
        if (string.IsNullOrEmpty(_quickBox?.Text) && !quickFocused)
            g.Text(qx + 14, qy + qh / 2, "10-20,50-100", Metrics.Meta, B("#BDBDBD"));

        int quickBtnX = rx + 405;
        bool quickHover = _hoverKey == "quick";
        if (quickHover) g.Fill(quickBtnX, ty, 58, 37, TkUi.HoverBg);
        g.Text(quickBtnX + 29, ty + 18, "选中", Metrics.Body, quickHover ? TkUi.Text : B("#8C8C8C"), A.Center);
        g.Hit(quickBtnX, ty, 58, 37, ApplyQuick, on => SetHover("quick", on), Cursors.Hand);

        bool dotHover = _hoverKey == "dot";
        g.Ring(rx + 469, 174, 20, 20, dotHover ? TkUi.Text : B("#A6A6A6"));
        g.Text(rx + 479, 184, "?", Metrics.MetaB, dotHover ? TkUi.Text : B("#8C8C8C"), A.Center);
        g.Hit(rx + 468, 173, 21, 21, ToggleQuickHelp, on => SetHover("dot", on), Cursors.Hand);

        if (!string.IsNullOrEmpty(_quickHint))
            g.Text(rx + 501, ty + 18, _quickHint, Metrics.Meta, B("#8C8C8C"));

        // ---- 表格
        int tx = paneW + 31, tw = W - tx - TableRight, ty0 = 204;
        int tableH = bottom - TableBottom - ty0;
        var cols = Columns(tw - 16);
        DrawHead(g, tx, ty0, tw, cols);
        g.Line(tx, ty0 + HeadH, tw, 1, B("#ECECEC"));

        int rowsY = ty0 + HeadH + 1, rowsH = Math.Max(0, tableH - HeadH - 1);
        int cw = tw - 16;
        var tracks = ShownTracks;
        var checks = ShownChecks;
        int first = Math.Max(0, _rowScroll / RowH);
        int last = Math.Min(tracks.Count, first + rowsH / RowH + 2);
        for (int i = first; i < last; i++)
        {
            var t = tracks[i];
            string iid = t.Index.ToString();
            int y = rowsY + i * RowH - _rowScroll;
            if (y + RowH < rowsY || y > rowsY + rowsH) continue;
            string hk = "row:" + iid;
            g.Fill(tx, y, cw, RowH, _hoverKey == hk ? B("#F4F4F4") : B("#FFFFFF"));
            bool chk = checks.Contains(iid);
            g.Check(tx + 21, y + 14, BoxSz, chk, B("#111111"), B("#A6A6A6"));
            foreach (var (key, title, cx, cwid, anchor, font) in cols)
            {
                string text = key switch
                {
                    "idx" => t.Index.ToString(),
                    "name" => t.Name ?? "",
                    "artist" => t.Artist ?? "",
                    "dur" => t.Duration ?? "",
                    _ => t.Vip ? "VIP" : ""
                };
                var fg = key == "tag" && t.Vip ? B("#A56A00") : B("#171717");
                int avail = Math.Max(8, cwid - 22);
                if (font.Measure(text) > avail) text = ClipTo(text, font, avail);
                int textX = anchor switch
                {
                    A.Right => tx + cx + cwid - 11,
                    A.Center => tx + cx + cwid / 2,
                    _ => tx + cx + 11
                };
                if (key == "name") textX--;      // 「歌曲」列实测比别的列靠左 1px
                g.Text(textX, y + RowH / 2, text, font, fg, anchor);
            }
            string idRef = iid;
            int hy = Math.Max(y, rowsY), hb = Math.Min(y + RowH, rowsY + rowsH);
            if (hb > hy)
                g.Hit(tx, hy, cw, hb - hy, () => ToggleRow(idRef),
                    on => SetHover(hk, on), Cursors.Hand);
        }

        if (_trackHintOn && !string.IsNullOrEmpty(_trackHint))
            DrawHint(g, _trackHint, 762, 485, Metrics.Meta, TkUi.Faint);

        int total = tracks.Count * RowH;
        _rowScroll = Math.Clamp(_rowScroll, 0, Math.Max(0, total - rowsH));
        if (rowsH > 0 && total > rowsH && tracks.Count > 0)
        {
            // 实测：12px 宽、从 y=246 到 870，滑块最短 39（ttk clam 的最小长度）
            int barX = tx + tw - 13, barY = rowsY + 1, barH = rowsH - 2;
            int maxScroll = total - rowsH;                       // _rowScroll ∈ [0, maxScroll]
            int thumbH = Math.Max(39, (int)((long)barH * rowsH / total));
            int trackH = barH - thumbH;                          // 滑块可移动的行程
            int thumbY = barY + (int)(trackH * (_rowScroll / (double)maxScroll));

            // 悬停时轨道与滑块一起加粗 2px（向左扩、保持贴右边缘），颜色也各深一档，更有质感。
            bool barHover = _hoverKey == "vbar";
            int bw = barHover ? 14 : 12;
            int bx = barX - (bw - 12);
            g.Fill(bx, barY, bw, barH, B(barHover ? "#ECECEC" : "#F7F7F7"));
            g.Fill(bx, thumbY, bw, thumbH, B(barHover ? "#B8B8B8" : "#D2D2D2"));

            // 按住拖动：按下时记下起点并按鼠标位移 1:1 相对拖动；按在滑轨空白处则先让滑块中心跳到鼠标位置。
            g.Hit(bx - 2, barY, bw + 4, barH, null,
                on => SetHover("vbar", on), null, (mx, my) =>
            {
                if (!_barDragging)
                {
                    _barDragging = true;
                    _barDragY0 = my;
                    bool onThumb = my >= thumbY && my < thumbY + thumbH;
                    // 按在滑块上：从当前位置起跟手；按在空白轨道：先把滑块中心对齐到鼠标位置。
                    _barDragScroll0 = onThumb
                        ? _rowScroll
                        : (int)Math.Round(Math.Clamp((my - thumbH / 2.0) * maxScroll / Math.Max(1, trackH), 0, maxScroll));
                }
                double moved = (my - _barDragY0) * maxScroll / Math.Max(1, trackH);
                _rowScroll = (int)Math.Round(Math.Clamp(_barDragScroll0 + moved, 0, maxScroll));
                _cv.Refresh();
            },
                () => _barDragging = false);
        }
    }

    private (string key, string title, int x, int w, A anchor, Fnt font)[] Columns(int tableW)
    {
        int fixedW = ColNumW + ColArtistW + ColDurW + ColTagW;
        int stretch = Math.Max(Metrics.Px(80), tableW - CheckW - fixedW);
        return new[]
        {
            ("idx", "序号", CheckW, ColNumW, A.Center, Metrics.Meta),
            ("name", "歌曲", CheckW + ColNumW, stretch, A.Left, Metrics.Body),
            ("artist", "歌手", CheckW + ColNumW + stretch, ColArtistW, A.Left, Metrics.Body),
            ("dur", "时长", CheckW + ColNumW + stretch + ColArtistW, ColDurW, A.Right, Metrics.Meta),
            ("tag", "标记", CheckW + ColNumW + stretch + ColArtistW + ColDurW, ColTagW, A.Center, Metrics.Meta),
        };
    }

    private void DrawHead(TkScene g, int tx, int ty0, int tw, (string key, string title, int x, int w, A anchor, Fnt font)[] cols)
    {
        foreach (var (key, title, cx, cwid, anchor, _) in cols)
        {
            int textX = anchor switch
            {
                A.Right => tx + cx + cwid - 11,
                A.Center => tx + cx + cwid / 2,
                _ => tx + cx + 11
            };
            if (key == "name") textX--;
            g.Text(textX, ty0 + HeadH / 2, title, Metrics.Meta, B("#8C8C8C"), anchor);
        }
    }

    private void BuildFooter(TkScene g, int W, int H, int top)
    {
        // 歌单栏的滚动画布在 y=884 处被裁掉，最后一行的下半截要盖住——
        // 原版是页脚那几个 frame 本来就不透明，这里显式铺一次白底。
        g.Fill(0, top, W, H - top, B("#FFFFFF"));

        var summary = SelectionSummary();
        if (!string.IsNullOrEmpty(summary))
            g.Text(38, top + 37, summary, Metrics.Meta, B("#BDBDBD"));

        const int ew = 116, eh = 45;
        int ex = W - 35 - ew;
        bool expOn = CanExport() && !_exportBusy;
        bool expHover = expOn && _hoverKey == "export";
        g.Fill(ex, top + 15, ew, eh,
            expOn ? (expHover ? Theme.PrimaryHoverBg : Theme.PrimaryBg) : B("#ECECEC"));
        g.Text(ex + ew / 2, top + 15 + eh / 2, "导出歌单", Metrics.Body,
            expOn ? Theme.PrimaryFg : TkUi.Muted, A.Center);
        if (expOn)
            g.Hit(ex, top + 15, ew, eh, ToggleExport, on => SetHover("export", on), Cursors.Hand);

        const int dw = 148, dh = 47;
        int dx = ex - 12 - dw;
        bool dlOn = CanDownload();
        bool dlHover = dlOn && _hoverKey == "download";
        if (dlHover) g.Fill(dx, top + 14, dw, dh, TkUi.HoverBg);
        TkUi.Box(g, dx, top + 14, dw, dh, TkUi.Line);
        g.Text(dx + dw / 2, top + 14 + dh / 2, "下载选中歌曲", Metrics.Body,
            dlOn ? TkUi.Text : TkUi.Faint, A.Center);
        if (dlOn)
            g.Hit(dx, top + 14, dw, dh, ToggleDownload, on => SetHover("download", on), Cursors.Hand);
    }

    /// <summary>底栏左侧的选择统计：共 N 首 · N 个歌单 · 已勾选 N 首（跟原版 _update_actions 同一套口径）。</summary>
    private string SelectionSummary()
    {
        int nPl = _picked.Count;
        int total = 0;
        if (nPl == 1) total = _all.FirstOrDefault(p => p.Id == _picked[0])?.TrackCount ?? 0;
        else if (nPl > 1) total = _all.Where(p => _picked.Contains(p.Id)).Sum(p => p.TrackCount);
        var bits = new List<string>();
        if (total > 0) bits.Add($"共 {total} 首");
        if (nPl > 1) bits.Add($"{nPl} 个歌单");
        int nCk = CheckedCount();
        if (nCk > 0) bits.Add($"已勾选 {nCk} 首");
        return string.Join(" · ", bits);
    }

    private string ExportLabel() => _picked.Count > 1 ? $"导出 {_picked.Count} 个歌单" : "导出这个歌单";

    private string ExportHint()
    {
        int total = 0;
        if (_picked.Count == 1) total = _all.FirstOrDefault(p => p.Id == _picked[0])?.TrackCount ?? 0;
        else if (_picked.Count > 1) total = _all.Where(p => _picked.Contains(p.Id)).Sum(p => p.TrackCount);
        return total > 0 ? $"整单导出 · {total} 首" : "整单导出";
    }

    private static void DrawHint(TkScene g, string text, int cx, int cy, Fnt font, Brush brush)
    {
        var lines = text.Split('\n');
        int top = cy - (lines.Length - 1) * 10;
        for (int i = 0; i < lines.Length; i++)
            g.Text(cx, top + i * 20, lines[i], font, brush, A.Center);
    }

    private void SetHover(string key, bool on)
    {
        if (on) _hoverKey = key;
        else if (_hoverKey == key) _hoverKey = null;
        _cv.Refresh();
    }

    // ---------------------------------------------------------------- 状态同步
    private void UpdateActions()
    {
        SyncExportPopover();
        SyncDownloadPopover();
        _cv.Refresh();
    }

    private void SyncExportPopover()
    {
        if (_exportPop == null || !_exportPop.IsOpen) return;
        if (_expPath != null) _expPath.Text = Theme.FitPath(_exportDir, 40);
        if (_expHint != null) _expHint.Text = ExportHint();
        if (_expGo != null)
        {
            _expGo.Text = _exportBusy ? "导出中…" : ExportLabel();
            _expGo.Enabled = !_exportBusy && CanExport();
        }
    }

    private void SyncDownloadPopover()
    {
        if (_downloadPop == null || !_downloadPop.IsOpen) return;
        var dl = App.Current?.Download;
        if (_dlCount != null) _dlCount.Text = $"{CheckedCount()} 首";
        if (_dlPath != null && dl != null) _dlPath.Text = Theme.FitPath(dl.OutDir, 40);
        if (_dlGo != null) _dlGo.Enabled = CanDownload();
    }

    private void ClosePopovers()
    {
        _exportPop?.Close();
        _downloadPop?.Close();
        _helpPop?.Close();
        _exportPop = null;
        _downloadPop = null;
        _helpPop = null;
        _expPath = null;
        _expHint = null;
        _expGo = null;
        _dlCount = null;
        _dlPath = null;
        _dlGo = null;
        _exportBusy = false;
    }

    // ---------------------------------------------------------------- 交互
    private void OnWheel(int units)
    {
        // units：滚轮向上为负（原版 yview_scroll(-3)），正值向下滚
        var p = Mouse.GetPosition(_cv);
        double x = p.X * Metrics.Scale, y = p.Y * Metrics.Scale;
        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        int bottom = H - 77;
        int paneW = PaneWidthFor(W);

        // 歌单列表（原版 Scroll 的 canvas：x 32..325, y 213..884；宽度随歌单栏一起变）
        if (x >= 32 && x <= paneW - 10 && y >= 213 && y <= bottom)
        {
            int total = _shown.Count * ListRowH;
            int view = Math.Max(0, bottom - 213);
            _listScroll = Math.Clamp(_listScroll + units * WheelStep, 0, Math.Max(0, total - view));
            _cv.Refresh();
            return;
        }
        // 曲目表体（原版 CheckList 的 canvas）
        int tx = paneW + 31, tw = W - tx - TableRight;
        int rowsY = 204 + HeadH + 1;
        int rowsH = (bottom - TableBottom - 204) - HeadH - 1;
        if (x >= tx && x <= tx + tw - 16 && y >= rowsY && y <= rowsY + rowsH)
        {
            int total = ShownTracks.Count * RowH;
            _rowScroll = Math.Clamp(_rowScroll + units * WheelStep, 0, Math.Max(0, total - rowsH));
            _cv.Refresh();
        }
    }

    // ---- 刷新 / 导出 / 下载
    private void ToggleExport()
    {
        if (_exportPop != null && _exportPop.IsOpen) { _exportPop.Close(); return; }
        if (_client == null) { App.Current.Toast("先登录再导出", "warn"); return; }
        OpenExportPopover();
    }

    private void ToggleDownload()
    {
        if (_downloadPop != null && _downloadPop.IsOpen) { _downloadPop.Close(); return; }
        if (_client == null) { App.Current.Toast("先登录", "warn"); return; }
        if (CheckedCount() == 0) { App.Current.Toast("先勾选要下载的歌", "warn"); return; }
        OpenDownloadPopover();
    }

    private void OpenExportPopover()
    {
        var box = new StackPanel();
        box.Children.Add(Theme.Label("导出设置", 16, Theme.Text, FontWeights.SemiBold));

        var grid = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var fmtLbl = Theme.Label("格式", 12, Theme.Muted);
        fmtLbl.VerticalAlignment = VerticalAlignment.Center;
        fmtLbl.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(fmtLbl);
        var combo = new FlatCombo(_fmtList, _fmt, OnFmtPicked) { HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetColumn(combo, 1);
        grid.Children.Add(combo);

        var pathLbl = Theme.Label("保存到", 12, Theme.Muted);
        pathLbl.VerticalAlignment = VerticalAlignment.Top;
        pathLbl.Margin = new Thickness(0, 14, 10, 0);
        Grid.SetRow(pathLbl, 1);
        grid.Children.Add(pathLbl);
        _expPath = Theme.Label(Theme.FitPath(_exportDir, 40), 12, Theme.Text);
        _expPath.TextWrapping = TextWrapping.Wrap;
        _expPath.VerticalAlignment = VerticalAlignment.Top;
        _expPath.Margin = new Thickness(0, 14, 0, 0);
        Grid.SetRow(_expPath, 1);
        Grid.SetColumn(_expPath, 1);
        grid.Children.Add(_expPath);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new FlatButton("更改…", ChooseExportDir, BtnKind.Ghost, 10, 4));
        var open = new FlatButton("打开文件夹", OpenExportDir, BtnKind.Ghost, 10, 4) { Margin = new Thickness(6, 0, 0, 0) };
        row.Children.Add(open);
        Grid.SetRow(row, 2);
        Grid.SetColumn(row, 1);
        grid.Children.Add(row);
        box.Children.Add(grid);

        box.Children.Add(new Border { Height = 1, Background = Theme.Border, Margin = new Thickness(0, 16, 0, 0) });

        var foot = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        _expHint = Theme.Label(ExportHint(), 12, Theme.Faint);
        foot.Children.Add(_expHint);
        _expGo = new FlatButton(ExportLabel(), RunExport, BtnKind.Primary, 16, 7)
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Enabled = CanExport()
        };
        foot.Children.Add(_expGo);
        box.Children.Add(foot);

        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        var anchor = new Rect(W - 35 - 116, H - 77 + 15, 116, 45);
        _exportPop = App.Current.Window.ShowPopover(this, anchor, box, 396, false,
            new Thickness(20, 16, 20, 16), () =>
            {
                _exportPop = null;
                _expPath = null;
                _expHint = null;
                _expGo = null;
            });
    }

    private void OpenDownloadPopover()
    {
        var box = new StackPanel();
        box.Children.Add(Theme.Label("下载设置", 16, Theme.Text, FontWeights.SemiBold));

        var grid = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        grid.Children.Add(Theme.With(Theme.Label("已勾选", 12, Theme.Muted), tb =>
        {
            tb.VerticalAlignment = VerticalAlignment.Center;
            tb.Margin = new Thickness(0, 0, 10, 0);
        }));
        _dlCount = Theme.Label($"{CheckedCount()} 首", 12, Theme.Text);
        Grid.SetColumn(_dlCount, 1);
        grid.Children.Add(_dlCount);

        var pathLbl = Theme.Label("保存到", 12, Theme.Muted);
        pathLbl.VerticalAlignment = VerticalAlignment.Top;
        pathLbl.Margin = new Thickness(0, 14, 10, 0);
        Grid.SetRow(pathLbl, 1);
        grid.Children.Add(pathLbl);
        var dl = App.Current?.Download;
        _dlPath = Theme.Label(dl != null ? Theme.FitPath(dl.OutDir, 40) : "", 12, Theme.Text);
        _dlPath.TextWrapping = TextWrapping.Wrap;
        _dlPath.VerticalAlignment = VerticalAlignment.Top;
        _dlPath.Margin = new Thickness(0, 14, 0, 0);
        Grid.SetRow(_dlPath, 1);
        Grid.SetColumn(_dlPath, 1);
        grid.Children.Add(_dlPath);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new FlatButton("更改…", ChooseDownloadDir, BtnKind.Ghost, 10, 4));
        var open = new FlatButton("打开文件夹", OpenDownloadDir, BtnKind.Ghost, 10, 4) { Margin = new Thickness(6, 0, 0, 0) };
        row.Children.Add(open);
        Grid.SetRow(row, 2);
        Grid.SetColumn(row, 1);
        grid.Children.Add(row);
        box.Children.Add(grid);

        box.Children.Add(new Border { Height = 1, Background = Theme.Border, Margin = new Thickness(0, 16, 0, 0) });

        var foot = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        foot.Children.Add(Theme.Label("按勾选顺序入队 · 自动选可用音质", 12, Theme.Faint));
        _dlGo = new FlatButton("开始下载", RunDownload, BtnKind.Primary, 16, 7)
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Enabled = CanDownload()
        };
        foot.Children.Add(_dlGo);
        box.Children.Add(foot);

        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        var anchor = new Rect(W - 35 - 116 - 12 - 148, H - 77 + 14, 148, 47);
        _downloadPop = App.Current.Window.ShowPopover(this, anchor, box, 396, false,
            new Thickness(20, 20, 20, 20), () =>
            {
                _downloadPop = null;
                _dlCount = null;
                _dlPath = null;
                _dlGo = null;
            });
    }

    private void ToggleQuickHelp()
    {
        if (_helpPop != null && _helpPop.IsOpen) { _helpPop.Close(); return; }

        var box = new StackPanel();
        box.Children.Add(Theme.Label("快速选中怎么用", 16, Theme.Text, FontWeights.SemiBold));
        var desc = Theme.Label("按「序号」一次勾上多首歌，用数字、- 和 , 写。", 12, Theme.Muted);
        desc.TextWrapping = TextWrapping.Wrap;
        desc.Margin = new Thickness(0, 4, 0, 0);
        box.Children.Add(desc);

        var demoText = new StackPanel();
        demoText.Children.Add(Theme.Label("10-20,50-100,40-60", 10 * 96.0 / 72.0, Theme.Text));
        var demoSub = Theme.Label("选中 10-20 和 40-100（重叠的会合并）", 12, Theme.Muted);
        demoSub.TextWrapping = TextWrapping.Wrap;
        demoSub.Margin = new Thickness(0, 2, 0, 0);
        demoText.Children.Add(demoSub);
        var demo = new Border
        {
            Background = Theme.Hover,
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(12, 7, 12, 7),
            Child = demoText
        };
        box.Children.Add(demo);

        var rulesHead = Theme.Label("规则", 12, Theme.Muted, FontWeights.SemiBold);
        rulesHead.Margin = new Thickness(0, 10, 0, 2);
        box.Children.Add(rulesHead);
        foreach (var rule in new[]
                 {
                     "只能用数字、- 和 , 三种半角字符",
                     "用单个逗号分段，逗号前后不能有空格",
                     "10-20 含两端；写 20-10 算错",
                     "序号从 1 开始，不能超过歌单总数"
                 })
        {
            var line = Theme.Label("· " + rule, 12, Theme.Muted);
            line.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(line);
        }
        var foot = Theme.Label("会替换当前勾选。\n回车或点「选中」生效；格式不对会报语法错误。", 12, Theme.Faint);
        foot.TextWrapping = TextWrapping.Wrap;
        foot.Margin = new Thickness(0, 9, 0, 0);
        box.Children.Add(foot);

        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int rx = PaneWidthFor(W) + 34;
        _helpPop = App.Current.Window.ShowPopover(this, new Rect(rx + 468, 173, 21, 21), box, 330, true,
            new Thickness(16, 14, 16, 14), () => { _helpPop = null; });
    }

    private void OnFmtPicked(string fmt)
    {
        _fmt = fmt;
        Store.Save(("format", _fmt));
    }

    private void ChooseExportDir()
    {
        var chosen = Runtime.PickFolder(_exportDir, "选择导出目录");
        if (string.IsNullOrEmpty(chosen)) return;
        var (path, problem) = Store.UsableDir(chosen, "export");
        if (!string.IsNullOrEmpty(problem)) { App.Current.Toast(problem, "err"); return; }
        _exportDir = path;
        Store.Save(("export_dir", path));
        App.Current.Toast($"导出到 {path}");
        if (_expPath != null) _expPath.Text = Theme.FitPath(_exportDir, 40);
        SyncExportPopover();
    }

    private void OpenExportDir()
    {
        if (!Runtime.OpenFolder(_exportDir))
            App.Current.Toast("打不开这个文件夹，换个位置试试", "err");
    }

    private void ChooseDownloadDir()
    {
        var dl = App.Current?.Download;
        if (dl == null) return;
        if (dl.PickDir() != null) SyncDownloadPopover();
    }

    private void OpenDownloadDir()
    {
        var dl = App.Current?.Download;
        if (dl == null || !dl.OpenDir())
            App.Current.Toast("打不开这个文件夹，换个位置试试", "err");
    }

    private void RunExport()
    {
        if (!CanExport()) { App.Current.Toast("先选一个歌单", "warn"); return; }
        var picked = _all.Where(p => _picked.Contains(p.Id)).ToList();
        if (picked.Count == 0) return;
        var fmt = _fmt;
        var outDir = _exportDir;
        var cached = new Dictionary<string, List<Track>>(_tracks, StringComparer.Ordinal);
        var client = _client;
        var pop = _exportPop;
        _exportBusy = true;
        UpdateActions();

        Runtime.Run(() =>
        {
            var items = new List<(Playlist pl, List<Track> tracks)>();
            foreach (var pl in picked)
            {
                if (!cached.TryGetValue(pl.Id, out var tracks))
                    tracks = client.Tracks(pl);
                items.Add((pl, tracks));
            }
            return Formats.WriteMany(items, new[] { fmt }, outDir);
        }, paths =>
        {
            _exportBusy = false;
            UpdateActions();
            pop?.Close();
            var names = string.Join("、", paths.Take(3).Select(Path.GetFileName));
            var more = paths.Count <= 3 ? "" : $" 等 {paths.Count} 个文件";
            App.Current.Toast($"已导出 {names}{more}", "ok");
        }, exc =>
        {
            _exportBusy = false;
            UpdateActions();
            if (exc is AuthError) App.Current.HandleAuthError(FriendlyError.Describe(exc));
            else App.Current.Toast(FriendlyError.Describe(exc), "err");
        });
    }

    private void RunDownload()
    {
        if (_client == null) { App.Current.Toast("先登录", "warn"); return; }
        var tracks = CheckedTracks();
        if (tracks.Count == 0) { App.Current.Toast("先勾选要下载的歌", "warn"); return; }
        var (queued, _) = App.Current.Download.EnqueueTracks(tracks);
        _downloadPop?.Close();
        if (queued > 0)
            App.Current.Toast($"已加入下载队列 · {queued} 首（进度见「下载队列」）", "ok");
    }

    // ---------------------------------------------------------------- 输入框
    private void EnsureEditors()
    {
        if (_filterBox != null) return;
        _filterBox = _cv.Overlay(48, 168, 254, 25, Metrics.Body, TkUi.Text,
            () => ApplyFilter());
        _filterBox.GotFocus += (_, _) => _cv.Refresh();
        _filterBox.LostFocus += (_, _) => _cv.Refresh();

        _quickBox = _cv.Overlay(572, 172, 182, 22, Metrics.Meta, TkUi.Text,
            () => OnQuickChanged(), ApplyQuick);
        _quickBox.GotFocus += (_, _) => _cv.Refresh();
        _quickBox.LostFocus += (_, _) => _cv.Refresh();
        _quickBox.TextChanged += (_, _) => _cv.Refresh();   // 占位符要随空/非空切换
        _cv.Refresh();
    }

    private static string ClipTo(string text, Fnt font, int maxw)
    {
        if (font.Measure(text) <= maxw) return text;
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.Measure(text[..mid] + "…") <= maxw) lo = mid;
            else hi = mid - 1;
        }
        return lo > 0 ? text[..lo].TrimEnd() + "…" : "";
    }
}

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
/// 「下载队列」页，按原版 queue_page.py 手绘。
/// 一行一首歌：标题 + 右侧状态 + 一条 4px（px(3)）进度线，鼠标移上去右端出现 ×。
/// </summary>
public sealed class QueueView : UserControl, IClientAware, IPageAware
{
    private readonly TkCanvas _cv = new();
    private readonly HashSet<int> _autoScroll = new();
    private bool _subscribed;
    private int _scroll;
    private string _hover;       // 悬停行的 key，用任务的 id 表示
    private int _lastCount = -1;
    private string _dirText = "";

    // ---- 头部：标题/目录行/hline 与「搜索歌曲」页同名同位
    private const int HLineY = 125;
    private const int DirX = 958, DirY = 45, DirW = 88, DirH = 47;      // 更改…
    private const int OpenX = 1051, OpenY = 47, OpenW = 98, OpenH = 43;  // 打开目录
    // ---- 统计条
    private const int StatsX = 38, StatsY = 160;
    private const int CleanRight = 1137, CleanY = 160;                   // 清理已完成（纯文字，右对齐）
    // ---- 列表
    private const int ListX = 0, ListY = 185, ListW = 1174, ListH = 765;
    private const int RowPadL = 35, RowPadR = 30;                        // px(28) / px(24)
    private const int RowH = 47;                                         // 11 + 23 + 9 + 4
    private const int BarH = 4, BarOffY = 43;
    private const int ScrollStep = 23;                                    // px(18)：原版 yscrollincrement=px(18)，每格滚 3 个单位

    public QueueView()
    {
        Content = _cv;
        _cv.Build = Build;
        _cv.Wheel = OnWheel;
        _cv.SizeChanged += (_, _) => _cv.Refresh();
        Loaded += (_, _) => { Subscribe(); RefreshDir(); _cv.Refresh(); };
    }

    /// <summary>换账号后旧引擎被停掉，队列已空：复位滚动/悬停并重画。</summary>
    public void OnClient(IMusicClient client)
    {
        _lastCount = -1;
        _hover = null;
        _scroll = 0;
        _autoScroll.Clear();
        _cv.Refresh();
    }

    public void OnShow()
    {
        Subscribe();
        RefreshDir();
        _lastCount = -1;
        _cv.Refresh();
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        App.Current.Download.OnTaskEvent = (_, _) =>
        {
            if (!IsLoaded) return;
            // 原版新任务入队时会把列表滚到底（看最新一行）
            int n = App.Current.Download.Tasks.Count;
            if (n > _lastCount) _scroll = Math.Max(0, n * RowH - ListH);
            _lastCount = n;
            _cv.Refresh();
        };
    }

    private void RefreshDir()
    {
        var text = App.Current.Download.DirText();
        if (text != _dirText) _dirText = text;
    }

    // ---------------------------------------------------------------- 绘制
    private void Build(TkScene g)
    {
        int W = (int)Math.Round(ActualWidth * Metrics.Scale);
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        g.Fill(0, 0, W, H, Brushes.White);

        g.Text(38, 50, "下载队列", Metrics.Title, TkUi.Text);
        g.Text(38, 92, $"下载到  {App.Current.Download.DirText()}", Metrics.Meta, TkUi.Muted);
        g.Line(0, HLineY, W, 1, Theme.Border);

        TkUi.Btn(g, BtnKind.Ghost, DirX, DirY, DirW, DirH, "更改…", 68, true, false,
            Metrics.Body, ChooseDir);
        TkUi.Btn(g, BtnKind.Ghost, OpenX, OpenY, OpenW, OpenH, "打开目录", 68, true, false,
            Metrics.Body, OpenDir);

        var tasks = App.Current.Download.Tasks;
        if (tasks.Count != _lastCount) { _lastCount = tasks.Count; }

        BuildStats(g, tasks);
        BuildList(g, tasks);

        if (tasks.Count == 0)
        {
            g.Text(W / 2, 375, "队列是空的", Metrics.Meta, TkUi.Faint, A.Center);
            g.Text(W / 2, 395, "去「搜索歌曲」搜一首，或在「我的歌单」里勾几首批量下载",
                Metrics.Meta, TkUi.Faint, A.Center);
        }
    }

    private void BuildStats(TkScene g, List<DownloadTask> tasks)
    {
        string text = "";
        bool canClean = false;
        if (tasks.Count > 0)
        {
            var done = tasks.Count(t => t.State == TaskState.DONE);
            var failed = tasks.Count(t => t.State == TaskState.FAILED);
            var live = tasks.Count(t => !t.State.Terminal());
            var parts = new List<string> { $"{tasks.Count} 首" };
            if (live > 0) parts.Add($"进行中 {live}");
            if (done > 0) parts.Add($"完成 {done}");
            if (failed > 0) parts.Add($"失败 {failed}");
            text = string.Join(" · ", parts);
            canClean = live < tasks.Count;
        }
        if (!string.IsNullOrEmpty(text)) g.Text(StatsX, StatsY, text, Metrics.Meta, TkUi.Faint);

        // 纯文字按钮：draw 出文字宽度，悬停时连底色一起换
        var fnt = Metrics.Body;
        int tw = fnt.Measure("清理已完成");
        int bx = CleanRight - tw - 10, bw = tw + 20, bh = 31, by = CleanY - 12;
        bool hover = _hover == "__clean";
        if (canClean && hover) g.Fill(bx, by, bw, bh, TkUi.HoverBg);
        g.Text(CleanRight, CleanY, "清理已完成", fnt, hover ? TkUi.Text : (canClean ? TkUi.Muted : TkUi.Faint),
            A.Right);
        if (canClean)
            g.Hit(bx, by, bw, bh, CleanFinished, on => { _hover = on ? "__clean" : null; _cv.Refresh(); },
                Cursors.Hand);
    }

    private void BuildList(TkScene g, List<DownloadTask> tasks)
    {
        g.Fill(ListX, ListY, ListW, ListH, Brushes.White);
        int viewH = ListH;
        int total = tasks.Count * RowH;
        if (total > viewH) _scroll = Math.Clamp(_scroll, 0, total - viewH);

        for (int i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            int y = ListY + i * RowH - _scroll;
            if (y + RowH < ListY || y > ListY + viewH) continue;
            DrawRow(g, task, y);
        }
    }

    private void DrawRow(TkScene g, DownloadTask task, int y)
    {
        string key = Key(task);
        bool hover = key == _hover;
        var (text, color) = Status(task);

        int titleX = RowPadL;
        int stateRight = ListW - RowPadR;
        int stateLeft = stateRight - Metrics.Meta.Measure(text);

        // 悬停时右侧出现 ×：原版是后 pack 的 side=right，所以排在后边状态文字的左边
        if (hover)
        {
            var xf = Metrics.Body;
            int xw = xf.Measure("×");
            int xr = stateLeft - 8;                       // padx=(px(8), px(6))
            g.Text(xr, y + 22, "×", xf, TkUi.Faint, A.Right);
            g.Hit(xr - xw - 10, y + 11, xw + 18, 23, () => DropTask(task), null, Cursors.Hand);
        }

        g.Text(titleX, y + 22, Theme.Clip(task.Song.Title, 46), Metrics.Body, TkUi.Text);
        g.Text(stateRight, y + 20, text, Metrics.Meta, color, A.Right);
        g.Fill(RowPadL, y + BarOffY, (int)((ListW - RowPadL - RowPadR) * Frac(task)), BarH, color);

        g.Hit(ListX, y, ListW, RowH, null,
            on => { _hover = on ? key : null; _cv.Refresh(); }, null);
    }

    /// <summary>引擎的报错是给人看的长句，一行放不下，这里换成等价短句。</summary>
    private static readonly (string Key, string Short)[] ShortMessages =
    {
        ("试听", "仅试听片段"), ("取地址失败", "取不到播放地址"),
        ("无可用播放地址", "没有可用音源"), ("需要会员", "需要会员"),
        ("已取消", "已取消"), ("此前已下载", "此前已下载")
    };

    private static string ShortMessage(string text)
    {
        text = (text ?? "").Trim();
        foreach (var (key, shortText) in ShortMessages)
            if (text.Contains(key)) return shortText;
        return Theme.Clip(text, 18);
    }

    private static readonly Dictionary<TaskState, string> StateText = new()
    {
        [TaskState.PENDING] = "排队中",
        [TaskState.RESOLVING] = "取地址",
        [TaskState.QUEUED] = "待下载",
        [TaskState.DOWNLOADING] = "下载中",
        [TaskState.TAGGING] = "写标签",
        [TaskState.DONE] = "完成",
        [TaskState.FAILED] = "失败",
        [TaskState.SKIPPED] = "已存在",
        [TaskState.CANCELLED] = "已取消",
    };

    private static (string Text, Brush Color) Status(DownloadTask task)
    {
        var state = task.State;
        var color = state switch
        {
            TaskState.DONE => TkUi.Ok,
            TaskState.FAILED => TkUi.Err,
            TaskState.CANCELLED or TaskState.SKIPPED => TkUi.Faint,
            _ => TkUi.Ink
        };

        string text;
        if (state == TaskState.DOWNLOADING)
        {
            text = $"{(int)(task.Fraction * 100)}%";
            var speed = Store.HumanSpeed(task.Speed);
            if (!string.IsNullOrEmpty(speed)) text += $" · {speed}";
        }
        else if (state == TaskState.DONE)
        {
            text = $"完成 · {Store.HumanSize(task.Size)}";
            if (!string.IsNullOrEmpty(task.Quality)) text = $"{task.Quality} · " + text;
            return (text, color);
        }
        else if (state == TaskState.FAILED)
        {
            text = ShortMessage(task.Message);
            if (string.IsNullOrEmpty(text)) text = "失败";
            return (text, color);
        }
        else if (state == TaskState.SKIPPED) text = "此前已下载";
        else text = StateText.TryGetValue(state, out var label) ? label : "";

        if (!string.IsNullOrEmpty(task.Quality)) text = $"{task.Quality} · {text}";
        return (text, color);
    }

    private static double Frac(DownloadTask task)
    {
        if (task.State == TaskState.DONE) return 1;
        return Math.Max(0, Math.Min(task.Fraction, 1));
    }

    private static string Key(DownloadTask task) => task.Index + "#" + task.Song.Mid;

    // ---------------------------------------------------------------- 交互
    private void OnWheel(int units)
    {
        int total = App.Current.Download.Tasks.Count * RowH;
        _scroll = Math.Clamp(_scroll + units * ScrollStep, 0, Math.Max(0, total - ListH));
        _cv.Refresh();
    }

    private void OpenDir()
    {
        if (!App.Current.Download.OpenDir()) App.Current.Toast("打不开这个文件夹，换个位置试试", "err");
    }

    private void ChooseDir()
    {
        if (App.Current.Download.PickDir() != null) { RefreshDir(); _cv.Refresh(); }
    }

    private void CleanFinished()
    {
        App.Current.Download.CleanFinished();
        _scroll = 0;
        _cv.Refresh();
    }

    /// <summary>× ：没下完就取消，下完了就从列表里移除。</summary>
    private void DropTask(DownloadTask task)
    {
        if (task.State.Terminal())
        {
            App.Current.Download.Forget(task);
            _hover = null;
            _cv.Refresh();
        }
        else
        {
            App.Current.Download.Cancel(task);
            App.Current.Toast("已取消", "warn");
        }
    }
}

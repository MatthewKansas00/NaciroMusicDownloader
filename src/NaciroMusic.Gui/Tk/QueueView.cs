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
/// 一行一首歌：暂停/开始按钮 + 标题 + 右侧状态 + 一条 4px（px(3)）进度线；
/// 按钮列顶端另有「暂停全部 / 开始全部」的同款按钮。
/// </summary>
public sealed class QueueView : UserControl, IClientAware, IPageAware, IThemeAware
{
    private readonly TkCanvas _cv = new();
    private readonly HashSet<int> _autoScroll = new();
    private bool _subscribed;
    private int _scroll;
    private string _hover;       // 悬停行的 key，用任务的 id 表示
    private int _lastCount = -1;
    private string _dirText = "";

    // ---- 头部：标题/目录行/hline 与「搜索歌曲」页同名同位
    private const int HLineY = 125, PageRight = 35;
    private const int DirW = 88, DirH = 47, DirGap = 5;                 // 更改…（贴「打开目录」左侧）
    private const int OpenW = 98, OpenH = 43;
    // ---- 统计条
    private const int StatsX = 64, StatsY = 160, CleanGap = 47;          // 清理已完成（纯文字，右对齐）
    // ---- 列表
    private const int ListX = 0, ListY = 185, ListBottom = 12;
    private const int RowPadL = 35, RowPadR = 30;                        // px(28) / px(24)
    private const int ToggleCx = RowPadL + 7;                            // 暂停/开始按钮的中心 x（行与列头共用）
    private const int TitleX = RowPadL + 26;                             // 歌名左缘（让出按钮列）
    private const int ToggleHit = 32;                                    // 按钮点击热区（够大才好点）
    private const int RowH = 47;                                         // 11 + 23 + 9 + 4
    private const int BarH = 4, BarOffY = 43;
    private const int ScrollStep = 23;                                    // px(18)：原版 yscrollincrement=px(18)，每格滚 3 个单位

    private static int ViewHFor(int H) => Math.Max(0, H - ListY - ListBottom);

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

    public void OnThemeChanged() => _cv.Refresh();

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        App.Current.Download.OnTaskEvent = (_, _) =>
        {
            if (!IsLoaded) return;
            // 原版新任务入队时会把列表滚到底（看最新一行）
            int n = App.Current.Download.Tasks.Count;
            int viewH = ViewHFor((int)Math.Round(ActualHeight * Metrics.Scale));
            if (n > _lastCount) _scroll = Math.Max(0, n * RowH - viewH);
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
        g.Fill(0, 0, W, H, Theme.Bg);

        g.Text(38, 50, "下载队列", Metrics.Title, TkUi.Text);
        g.Text(38, 92, $"下载到  {App.Current.Download.DirText()}", Metrics.Meta, TkUi.Muted);
        g.Line(0, HLineY, W, 1, Theme.Border);

        // 头部右侧按钮跟随窗口右缘：打开目录贴右（W-35），更改…在它左边留 5px
        int openX = W - PageRight - OpenW;
        int dirX = openX - DirGap - DirW;
        TkUi.Btn(g, BtnKind.Ghost, dirX, 45, DirW, DirH, "更改…", 68, true, false,
            Metrics.Body, ChooseDir);
        TkUi.Btn(g, BtnKind.Ghost, openX, 47, OpenW, OpenH, "打开目录", 68, true, false,
            Metrics.Body, OpenDir);

        var tasks = App.Current.Download.Tasks;
        if (tasks.Count != _lastCount) { _lastCount = tasks.Count; }

        BuildStats(g, W, tasks);
        BuildList(g, W, ViewHFor(H), tasks);

        if (tasks.Count == 0)
        {
            g.Text(W / 2, 375, "队列是空的", Metrics.Meta, TkUi.Faint, A.Center);
            g.Text(W / 2, 395, "去「搜索歌曲」搜一首，或在「我的歌单」里勾几首批量下载",
                Metrics.Meta, TkUi.Faint, A.Center);
        }
    }

    private void BuildStats(TkScene g, int W, List<DownloadTask> tasks)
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

        // 按钮列顶端：暂停全部 / 开始全部（与行内按钮同款、同 x 对齐）
        bool anyActive = tasks.Any(t => !t.State.Terminal() && t.State != TaskState.PAUSED);
        bool anyPaused = tasks.Any(t => t.State == TaskState.PAUSED);
        if (anyActive || anyPaused)
        {
            bool allHover = _hover == "__allbtn";
            if (allHover) g.Fill(ToggleCx - 13, StatsY - 13, 26, 26, TkUi.HoverBg);
            DrawToggleIcon(g, ToggleCx, StatsY, anyActive, allHover ? TkUi.Text : TkUi.Muted);
            g.Hit(ToggleCx - ToggleHit / 2, StatsY - ToggleHit / 2, ToggleHit, ToggleHit, () =>
            {
                if (anyActive) App.Current.Download.PauseAll();
                else App.Current.Download.ResumeAll();
                _cv.Refresh();
            }, on => { _hover = on ? "__allbtn" : null; _cv.Refresh(); }, Cursors.Hand);
        }

        // 纯文字按钮：draw 出文字宽度，悬停时连底色一起换；贴窗口右缘
        var fnt = Metrics.Body;
        int tw = fnt.Measure("清理已完成");
        int cleanRight = W - CleanGap, cleanY = StatsY;
        int bx = cleanRight - tw - 10, bw = tw + 20, bh = 31, by = cleanY - 12;
        bool hover = _hover == "__clean";
        if (canClean && hover) g.Fill(bx, by, bw, bh, TkUi.HoverBg);
        g.Text(cleanRight, cleanY, "清理已完成", fnt, hover ? TkUi.Text : (canClean ? TkUi.Muted : TkUi.Faint),
            A.Right);
        if (canClean)
            g.Hit(bx, by, bw, bh, CleanFinished, on => { _hover = on ? "__clean" : null; _cv.Refresh(); },
                Cursors.Hand);
    }

    private void BuildList(TkScene g, int W, int viewH, List<DownloadTask> tasks)
    {
        g.Fill(ListX, ListY, W, viewH, Theme.Bg);
        int total = tasks.Count * RowH;
        if (total > viewH) _scroll = Math.Clamp(_scroll, 0, total - viewH);

        for (int i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            int y = ListY + i * RowH - _scroll;
            if (y + RowH < ListY || y > ListY + viewH) continue;
            DrawRow(g, W, task, y);
        }
    }

    private void DrawRow(TkScene g, int listW, DownloadTask task, int y)
    {
        string key = Key(task);
        var (text, color) = Status(task);

        int titleX = TitleX;
        int stateRight = listW - RowPadR;
        int stateLeft = stateRight - Metrics.Meta.Measure(text);

        // 行首：暂停（双竖线）/ 开始（三角形）按钮。终态行没有可暂停/开始的东西，不画按钮。
        bool toggleable = task.State is TaskState.PENDING or TaskState.RESOLVING
            or TaskState.QUEUED or TaskState.DOWNLOADING or TaskState.PAUSED;
        if (toggleable)
        {
            bool paused = task.State == TaskState.PAUSED;
            bool hov = _hover == ToggleKey(key);
            int cy = y + 22;
            if (hov) g.Fill(ToggleCx - 13, cy - 13, 26, 26, TkUi.HoverBg);
            DrawToggleIcon(g, ToggleCx, cy, !paused, hov ? TkUi.Text : TkUi.Muted);
            var target = task;
            g.Hit(ToggleCx - ToggleHit / 2, cy - ToggleHit / 2, ToggleHit, ToggleHit,
                () => ToggleTask(target),
                on => { _hover = on ? ToggleKey(key) : null; _cv.Refresh(); },
                Cursors.Hand);
        }

        int titleMax = Math.Max(80, stateLeft - 12 - titleX);
        g.Text(titleX, y + 22, ClipPixels(task.Song.Title, Metrics.Body, titleMax), Metrics.Body, TkUi.Text);
        g.Text(stateRight, y + 20, text, Metrics.Meta, color, A.Right);
        g.Fill(RowPadL, y + BarOffY, (int)((listW - RowPadL - RowPadR) * Frac(task)), BarH, color);
    }

    private static string ToggleKey(string rowKey) => "tog:" + rowKey;

    /// <summary>暂停图标 = 双竖线；开始图标 = 朝右实心三角形。</summary>
    private static void DrawToggleIcon(TkScene g, int cx, int cy, bool showPause, Brush ink)
    {
        if (showPause)
        {
            g.Fill(cx - 7, cy - 7, 4, 14, ink);
            g.Fill(cx + 3, cy - 7, 4, 14, ink);
        }
        else
        {
            g.Tri(cx - 5, cy - 7, 11, 14, ink);
        }
    }

    private static string ClipPixels(string text, Fnt font, int maxw)
    {
        if (string.IsNullOrEmpty(text) || font.Measure(text) <= maxw) return text ?? "";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.Measure(text[..mid] + "…") <= maxw) lo = mid;
            else hi = mid - 1;
        }
        return lo > 0 ? text[..lo].TrimEnd() + "…" : "";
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
        [TaskState.RESOLVING] = "正在获取音源",
        [TaskState.QUEUED] = "待下载",
        [TaskState.DOWNLOADING] = "下载中",
        [TaskState.TAGGING] = "正在写入信息",
        [TaskState.PAUSED] = "已暂停",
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
            TaskState.PAUSED => TkUi.Muted,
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
        int H = (int)Math.Round(ActualHeight * Metrics.Scale);
        _scroll = Math.Clamp(_scroll + units * ScrollStep, 0, Math.Max(0, total - ViewHFor(H)));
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

    /// <summary>行首按钮：已暂停就恢复（重新取地址 + 从 .part 续传），否则暂停当前任务。</summary>
    private void ToggleTask(DownloadTask task)
    {
        if (task.State == TaskState.PAUSED) App.Current.Download.Resume(task);
        else App.Current.Download.Pause(task);
        _cv.Refresh();
    }
}

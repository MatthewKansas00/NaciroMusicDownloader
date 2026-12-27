using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using NaciroMusic.Core;

namespace NaciroMusic.Downloader;

public enum TaskState
{
    PENDING, RESOLVING, QUEUED, DOWNLOADING, TAGGING, PAUSED, DONE, FAILED, SKIPPED, CANCELLED
}

public static class TaskStateText
{
    public static string Label(this TaskState s) => s switch
    {
        TaskState.PENDING => "待处理",
        TaskState.RESOLVING => "正在获取音源",
        TaskState.QUEUED => "排队",
        TaskState.DOWNLOADING => "下载中",
        TaskState.TAGGING => "正在写入信息",
        TaskState.PAUSED => "已暂停",
        TaskState.DONE => "完成",
        TaskState.FAILED => "失败",
        TaskState.SKIPPED => "已存在",
        TaskState.CANCELLED => "已取消",
        _ => ""
    };

    public static bool Terminal(this TaskState s) => s is TaskState.DONE or TaskState.FAILED
        or TaskState.SKIPPED or TaskState.CANCELLED;
}

public sealed class DownloadTask
{
    private CancellationTokenSource _cts = new();
    public Candidate Song { get; }
    public int Index { get; }
    public TaskState State { get; set; } = TaskState.PENDING;
    public string Message { get; set; } = "";
    public string Dest { get; set; } = "";
    public string Quality { get; set; } = "";
    public long Size { get; set; }
    public long Total { get; set; }
    public double Speed { get; set; }
    public CancellationTokenSource Cancel => _cts;
    /// <summary>用户按了暂停：取消当前网络操作但保留 .part，恢复时从这里续传。</summary>
    public volatile bool Paused;
    /// <summary>每次「暂停→恢复」递增；解析结果/下载队列里的旧条目据此作废，避免恢复后重复下载。</summary>
    public volatile int Generation;
    public double Fraction => Total <= 0 ? 0 : Math.Min(Size / (double)Total, 1.0);

    public DownloadTask(Candidate song, int index) { Song = song; Index = index; }

    /// <summary>暂停：置位标记并取消当前请求（.part 文件保留，续传靠 HTTP Range 接着下）。</summary>
    public void Suspend()
    {
        Paused = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>恢复：清掉暂停标记、换一个新的取消令牌并递增代次，由引擎重新入队。</summary>
    public void Unsuspend()
    {
        Paused = false;
        Generation++;
        _cts = new CancellationTokenSource();
    }
}

internal sealed record ResolvedItem(DownloadTask Task, Resolved Resolved, int Gen);

/// <summary>
/// 取地址线程 → 有界队列(并发×3) → N 个下载线程 → 写标签。
/// 有界队列让"取一批马上下"，不会提前取几百个过期地址。
/// </summary>
public sealed class DownloadEngine : IDisposable
{
    private readonly object _lock = new();
    private readonly IMusicClient _client;
    private readonly BlockingCollection<DownloadTask> _toResolve = new();
    private readonly BlockingCollection<ResolvedItem> _toDownload;
    private readonly List<Thread> _threads = new();
    private readonly Dictionary<string, string> _index;
    private readonly CancellationTokenSource _stop = new();
    private int _counter;
    private bool _running;

    public string Root { get; set; }
    public string Style { get; }
    public string Quality { get; }
    public int Concurrency { get; }
    public bool Overwrite { get; }
    public bool WriteTags { get; }
    public Action<string, DownloadTask> OnEvent { get; }
    public List<DownloadTask> Tasks { get; } = new();
    public bool Alive => _running && !_stop.IsCancellationRequested;

    public DownloadEngine(IMusicClient client, string root, string style = "title-artist",
        string quality = null, int concurrency = 2, bool overwrite = false,
        bool writeTags = true, Action<string, DownloadTask> onEvent = null)
    {
        _client = client;
        Root = root;
        Style = style;
        Quality = quality;
        Concurrency = Math.Clamp(concurrency, 1, 6);
        Overwrite = overwrite;
        WriteTags = writeTags;
        OnEvent = onEvent;
        _toDownload = new BlockingCollection<ResolvedItem>(Concurrency * 3);
        _index = LoadIndex();
    }

    private static Dictionary<string, string> LoadIndex()
    {
        try
        {
            if (File.Exists(Config.DownloadedIndex))
            {
                var node = JsonNode.Parse(File.ReadAllText(Config.DownloadedIndex));
                if (node is JsonObject obj)
                    return obj.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "", StringComparer.Ordinal);
            }
        }
        catch { }
        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private void SaveIndex()
    {
        try
        {
            Directory.CreateDirectory(Config.AppDir);
            var obj = new JsonObject();
            foreach (var kv in _index) obj[kv.Key] = kv.Value;
            File.WriteAllText(Config.DownloadedIndex, Jsonx.Stringify(obj, indent: true));
        }
        catch { }
    }

    public List<DownloadTask> Add(IEnumerable<Candidate> songs)
    {
        var added = new List<DownloadTask>();
        foreach (var song in songs)
        {
            DownloadTask task;
            lock (_lock)
            {
                task = new DownloadTask(song, ++_counter);
                Tasks.Add(task);
            }
            added.Add(task);
            Emit("added", task);
        }
        return added;
    }

    public List<DownloadTask> Enqueue(IEnumerable<Candidate> songs)
    {
        var tasks = Add(songs);
        foreach (var t in tasks) _toResolve.Add(t);
        return tasks;
    }

    public void Cancel(DownloadTask task) => task.Cancel.Cancel();

    /// <summary>暂停单个任务：运行中的中止当前请求（保留 .part 断点），排队中的直接挂起；写标签阶段太快，忽略暂停。</summary>
    public void Pause(DownloadTask task)
    {
        if (task == null || task.Paused || task.State.Terminal() || task.State == TaskState.TAGGING) return;
        task.Suspend();
        Set(task, TaskState.PAUSED, "已暂停");
    }

    /// <summary>恢复单个已暂停的任务：重新进解析队列（播放地址会重新取），下载从 .part 续传。</summary>
    public void Resume(DownloadTask task)
    {
        if (task == null || !task.Paused) return;
        task.Unsuspend();
        if (!_running || _stop.IsCancellationRequested) return;
        task.Message = "";
        Set(task, TaskState.PENDING);
        try { _toResolve.Add(task); } catch (InvalidOperationException) { }
    }

    public void PauseAll()
    {
        List<DownloadTask> snapshot;
        lock (_lock) snapshot = Tasks.Where(t => !t.State.Terminal() && !t.Paused && t.State != TaskState.TAGGING).ToList();
        foreach (var t in snapshot) Pause(t);
    }

    public void ResumeAll()
    {
        List<DownloadTask> snapshot;
        lock (_lock) snapshot = Tasks.Where(t => t.Paused).ToList();
        foreach (var t in snapshot) Resume(t);
    }

    public void CancelAll()
    {
        lock (_lock)
            foreach (var t in Tasks)
                if (!t.State.Terminal()) SafeCancel(t);
    }

    private static void SafeCancel(DownloadTask t)
    {
        try { t.Cancel.Cancel(); } catch (ObjectDisposedException) { }
    }

    public int Pending
    {
        get { lock (_lock) return Tasks.Count(t => !t.State.Terminal()); }
    }

    public Dictionary<string, int> Stats()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        lock (_lock)
            foreach (var t in Tasks)
            {
                var key = t.State.Label();
                result[key] = result.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        result["总数"] = Tasks.Count;
        return result;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        Directory.CreateDirectory(Root);
        _threads.Add(new Thread(ResolverLoop) { Name = "resolver", IsBackground = true });
        for (var i = 0; i < Concurrency; i++)
            _threads.Add(new Thread(WorkerLoop) { Name = $"dl-{i}", IsBackground = true });
        foreach (var t in _threads) t.Start();
    }

    public void Stop(double timeoutSec = 5)
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        CancelAll();
        foreach (var t in _threads)
            try { t.Join(TimeSpan.FromSeconds(timeoutSec)); } catch { }
        _running = false;
        SaveIndex();
    }

    public void Wait()
    {
        while (Pending > 0 && !_stop.IsCancellationRequested) Thread.Sleep(200);
    }

    private void Emit(string kind, DownloadTask task)
    {
        try { OnEvent?.Invoke(kind, task); } catch { }
    }

    private void Set(DownloadTask task, TaskState state, string message = "")
    {
        task.State = state;
        if (!string.IsNullOrEmpty(message)) task.Message = message;
        Emit("state", task);
    }

    private void ResolverLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            if (!_toResolve.TryTake(out var first, 200)) continue;
            if (first.Paused) { Set(first, TaskState.PAUSED, "已暂停"); continue; }
            if (first.Cancel.IsCancellationRequested) { Set(first, TaskState.CANCELLED, "已取消"); continue; }
            var batch = new List<DownloadTask> { first };
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(150);
            while (batch.Count < 10 && DateTimeOffset.UtcNow < deadline)
            {
                if (!_toResolve.TryTake(out var next)) break;
                if (next.Paused) { Set(next, TaskState.PAUSED, "已暂停"); continue; }
                if (next.Cancel.IsCancellationRequested) { Set(next, TaskState.CANCELLED, "已取消"); continue; }
                batch.Add(next);
            }
            ResolveBatch(batch);
        }
    }

    /// <summary>出错/取消时：暂停中的任务记成「已暂停」，其余才记成失败。</summary>
    private void FailOrPause(DownloadTask t, string message)
    {
        if (t.Paused) Set(t, TaskState.PAUSED, "已暂停");
        else Set(t, TaskState.FAILED, message);
    }

    private void ResolveBatch(List<DownloadTask> batch)
    {
        var active = new List<DownloadTask>();
        foreach (var t in batch)
        {
            if (t.Paused) { Set(t, TaskState.PAUSED, "已暂停"); continue; }
            if (t.Cancel.IsCancellationRequested) { Set(t, TaskState.CANCELLED, "已取消"); continue; }
            active.Add(t);
        }
        batch = active;
        if (batch.Count == 0) return;

        var gens = batch.ToDictionary(t => t, t => t.Generation);
        foreach (var t in batch) Set(t, TaskState.RESOLVING);
        var mids = batch.Select(t => t.Song.Mid).ToList();
        var media = batch.ToDictionary(t => t.Song.Mid, t => t.Song.MediaMid ?? "", StringComparer.Ordinal);
        var sizes = batch.ToDictionary(t => t.Song.Mid,
            t => new Dictionary<string, int>(t.Song.Sizes, StringComparer.Ordinal), StringComparer.Ordinal);
        Dictionary<string, Resolved> ok;
        Dictionary<string, string> failed;
        try
        {
            if (_client is NetEaseClient ne)
            {
                (ok, failed) = NetEaseVKey.Resolve(ne, mids, Quality, sizes: sizes);
            }
            else
            {
                (ok, failed) = VKey.Resolve((QQMusicClient)_client, mids, Quality, mediaMids: media, sizes: sizes);
            }
        }
        catch (AuthError exc)
        {
            foreach (var t in batch) FailOrPause(t, exc.Message);
            _stop.Cancel();
            return;
        }
        catch (Exception exc) when (exc is NaciroError or ArgumentException)
        {
            foreach (var t in batch) FailOrPause(t, $"取地址失败：{exc.Message}");
            return;
        }

        foreach (var t in batch)
        {
            // 解析期间被暂停后又恢复了：这一轮作废，交给恢复时重新入队的那一轮
            if (t.Generation != gens[t]) continue;
            if (t.Paused) { Set(t, TaskState.PAUSED, "已暂停"); continue; }
            if (!ok.TryGetValue(t.Song.Mid, out var res))
            {
                Set(t, TaskState.FAILED, failed.TryGetValue(t.Song.Mid, out var reason) ? reason : "无可用播放地址");
                SaveIndex();
                continue;
            }
            t.Quality = res.Quality.Label;
            int gen = t.Generation;
            bool queued = false;
            while (!_stop.IsCancellationRequested && !t.Paused && t.Generation == gen)
            {
                if (_toDownload.TryAdd(new ResolvedItem(t, res, gen), 200)) { queued = true; break; }
            }
            if (_stop.IsCancellationRequested) Set(t, TaskState.CANCELLED, "已停止");
            else if (!queued && t.Paused && t.Generation == gen) Set(t, TaskState.PAUSED, "已暂停");
        }
    }

    private void WorkerLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            if (!_toDownload.TryTake(out var item, 200)) continue;
            if (item.Gen != item.Task.Generation) continue;   // 过期条目（暂停后已恢复过）
            if (item.Task.Paused) { Set(item.Task, TaskState.PAUSED, "已暂停"); continue; }
            if (item.Task.Cancel.IsCancellationRequested)
            {
                Set(item.Task, TaskState.CANCELLED, "已取消");
                continue;
            }
            try { Process(item.Task, item.Resolved); }
            catch (Exception exc)
            {
                FailOrPause(item.Task, $"内部错误：{exc.GetType().Name}: {exc.Message}");
            }
        }
    }

    private void Process(DownloadTask task, Resolved res)
    {
        if (task.Paused) { Set(task, TaskState.PAUSED, "已暂停"); return; }
        var song = task.Song;
        var dest = Naming.BuildPath(Root, song, Style, task.Index, res.Quality.Label, res.Quality.Ext);
        if (!Overwrite) dest = Naming.UniquePath(dest);
        task.Dest = dest;

        if (!Overwrite && _index.TryGetValue(song.Mid, out var prev) && !string.IsNullOrEmpty(prev)
            && File.Exists(prev) && new FileInfo(prev).Length > 0)
        {
            task.Dest = prev;
            task.Total = task.Size = new FileInfo(prev).Length;
            Set(task, TaskState.SKIPPED, "此前已下载");
            return;
        }

        var headSize = res.SizeHint > 0 ? res.SizeHint : VKey.ProbeSize(_client.Http, res.Url);
        if (VKey.LooksLikePreview(headSize, song.DurationS))
        {
            FailOrPause(task, "只拿到试听片段（会员/付费限制），已拒绝保存");
            return;
        }
        Set(task, TaskState.DOWNLOADING);
        var cts = task.Cancel;
        int gen = task.Generation;
        var result = Fetch.Download(_client.Http, res.Url, dest, cancel: cts.Token,
            onProgress: p =>
            {
                if (task.Generation != gen || task.Paused) return;   // 已暂停/已恢复：旧请求的进度不要再刷
                task.Size = p.Written;
                task.Total = p.Total > 0 ? p.Total : headSize;
                task.Speed = p.Speed;
                Emit("progress", task);
            });
        // 下载途中被暂停后又恢复了：旧请求用旧令牌，结果作废，别去动新一轮的状态
        if (!ReferenceEquals(task.Cancel, cts)) return;
        if (!result.Ok)
        {
            task.Message = result.Error;
            task.Speed = 0;
            if (task.Paused) Set(task, TaskState.PAUSED, "已暂停");
            else Set(task, result.Error == "已取消" ? TaskState.CANCELLED : TaskState.FAILED);
            return;
        }
        // 取消来得太晚、文件已经下完：暂停作废，直接收尾
        if (task.Paused) task.Paused = false;
        task.Size = result.Written;
        task.Total = result.Total > 0 ? result.Total : result.Written;
        task.Speed = 0;

        if (VKey.LooksLikePreview(result.Written, song.DurationS))
        {
            try { if (File.Exists(result.Path)) File.Delete(result.Path); } catch { }
            Set(task, TaskState.FAILED, "只拿到试听片段（会员/付费限制）");
            return;
        }

        if (WriteTags)
        {
            Set(task, TaskState.TAGGING);
            var cover = !string.IsNullOrEmpty(song.CoverUrl)
                ? Tags.FetchCoverUrl(song.CoverUrl)
                : (!string.IsNullOrEmpty(song.AlbumMid) ? Tags.FetchCover(song.AlbumMid) : Array.Empty<byte>());
            var warn = Tags.Write(result.Path, song.Name, song.Singers, song.Album, task.Index, cover);
            if (!string.IsNullOrEmpty(warn)) task.Message = warn;
        }
        _index[song.Mid] = result.Path;
        SaveIndex();
        Set(task, TaskState.DONE, string.IsNullOrEmpty(task.Message) ? "完成" : task.Message);
    }

    public bool Remove(DownloadTask task)
    {
        if (!task.State.Terminal()) return false;
        lock (_lock) return Tasks.Remove(task);
    }

    public void RemoveFinished()
    {
        lock (_lock) Tasks.RemoveAll(t => t.State.Terminal());
    }

    public void Dispose()
    {
        Stop();
        _toResolve.Dispose();
        _toDownload.Dispose();
        _stop.Dispose();
    }
}

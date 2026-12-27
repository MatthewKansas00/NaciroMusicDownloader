using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using NaciroMusic.Core;
using NaciroMusic.Downloader;

namespace NaciroMusic.Gui;

public interface IAppHost
{
    IMusicClient Client { get; }
    void Toast(string text, string kind = "info");
    void HandleAuthError(string message = "");
}

/// <summary>下载中心在窗口层：页面只订阅事件，切页/关页不中断下载。</summary>
public sealed class DownloadCenter
{
    private readonly IAppHost _app;
    private readonly ConcurrentQueue<(string kind, DownloadTask task)> _events = new();
    private readonly DispatcherTimer _timer;
    private IMusicClient _client;

    public DownloadEngine Engine { get; private set; }
    public string OutDir { get; private set; }
    public Action<string, DownloadTask> OnTaskEvent;

    public DownloadCenter(IAppHost app)
    {
        _app = app;
        OutDir = Store.Preferred("out_dir", "download");
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _timer.Tick += (_, _) => Drain();
        _timer.Start();
    }

    public string DirText() => Theme.FitPath(OutDir, 52);
    public bool OpenDir() => Runtime.OpenFolder(OutDir);

    public string PickDir()
    {
        var chosen = Runtime.PickFolder(OutDir, "选择下载目录");
        if (chosen == null) return null;
        var (path, problem) = Store.UsableDir(chosen, "download");
        if (!string.IsNullOrEmpty(problem)) { _app.Toast(problem, "err"); return null; }
        OutDir = path;
        if (Engine != null) Engine.Root = path;
        Store.Save(("out_dir", path));
        _app.Toast($"下载到 {path}");
        return path;
    }

    public void SetClient(IMusicClient client)
    {
        // 换账号 / 重新登录：旧引擎绑定的是旧凭证，停掉（队列随之清空）
        if (!ReferenceEquals(_client, client)) StopEngine();
        _client = client;
    }

    public void DropClient()
    {
        StopEngine();
        _client = null;
    }

    public List<DownloadTask> Tasks => Engine?.Tasks?.ToList() ?? new List<DownloadTask>();
    public bool HasLive => Tasks.Any(t => !t.State.Terminal());

    private void EnsureEngine()
    {
        if (_client == null) { _app.Toast("先登录", "warn"); return; }
        if (Engine != null) return;
        Directory.CreateDirectory(OutDir);
        Engine = new DownloadEngine(_client, OutDir, concurrency: 2, onEvent: (kind, task) =>
            _events.Enqueue((kind, task)));
        Engine.Start();
    }

    public int Enqueue(IEnumerable<Candidate> cands)
    {
        var list = cands.ToList();
        if (list.Count == 0) return 0;
        EnsureEngine();
        if (Engine == null) return 0;
        Engine.Enqueue(list);
        return list.Count;
    }

    public (int queued, int skipped) EnqueueTracks(IEnumerable<Track> tracks)
    {
        EnsureEngine();
        if (Engine == null) return (0, 0);
        var cands = tracks.Where(t => !string.IsNullOrEmpty(t.Mid)).Select(Bridge.CandidateFromTrack).ToList();
        if (cands.Count > 0) Engine.Enqueue(cands);
        return (cands.Count, 0);
    }

    public void Cancel(DownloadTask task) => Engine?.Cancel(task);
    public void Forget(DownloadTask task) => Engine?.Remove(task);
    public void CleanFinished() => Engine?.RemoveFinished();
    public void Pause(DownloadTask task) => Engine?.Pause(task);
    public void Resume(DownloadTask task) => Engine?.Resume(task);
    public void PauseAll() => Engine?.PauseAll();
    public void ResumeAll() => Engine?.ResumeAll();

    private void Drain()
    {
        try
        {
            var authDead = false;
            while (_events.TryDequeue(out var item))
            {
                OnTaskEvent?.Invoke(item.kind, item.task);
                if (item.task.State == TaskState.FAILED && LooksLikeAuth(item.task.Message)) authDead = true;
            }
            if (authDead)
            {
                StopEngine();
                _app.HandleAuthError();
            }
            else if (Engine != null && !Engine.Alive) StopEngine();
        }
        catch (Exception e) { Runtime.LogException(e.ToString()); }
    }

    private static bool LooksLikeAuth(string message)
    {
        var text = message ?? "";
        return text.Contains("登录") || text.Contains("凭证") || text.Contains("cookie") || text.Contains("Cookie");
    }

    private void StopEngine()
    {
        if (Engine == null) return;
        try { Engine.Stop(2); } catch { }
        Engine.Dispose();
        Engine = null;
        // 旧引擎（旧账号凭证）失败事件还在队列里的话，会误触发新一轮的「登录失效」判定
        while (_events.TryDequeue(out _)) { }
    }

    public void Shutdown()
    {
        _timer.Stop();
        StopEngine();
    }
}

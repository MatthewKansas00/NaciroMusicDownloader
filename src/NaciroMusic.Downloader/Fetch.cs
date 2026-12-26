using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace NaciroMusic.Downloader;

public sealed record FetchResult(bool Ok, string Path, long Written, long Total, double Elapsed,
    bool Resumed, string Error)
{
    public double Speed => Elapsed > 0 ? Written / Elapsed : 0;
}

public sealed record DownloadProgress(long Written, long Total, double Speed, string Stage = "下载中");

public static class Fetch
{
    public const int Chunk = 64 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(120);
    private static readonly Regex RangeTotal = new(@"/(\d+)", RegexOptions.Compiled);

    public static string PartPath(string dest) => dest + ".part";

    private static long ContentRangeTotal(string header)
    {
        if (string.IsNullOrEmpty(header)) return 0;
        var m = RangeTotal.Match(header);
        return m.Success && long.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    public static FetchResult Download(HttpClient session, string url, string dest,
        double timeoutSec = 25, CancellationToken cancel = default,
        Action<DownloadProgress> onProgress = null, int attempts = 2)
    {
        var directory = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var tmp = PartPath(dest);
        var lastError = "";
        for (var attempt = 0; attempt < Math.Max(attempts, 1); attempt++)
        {
            if (cancel.IsCancellationRequested) return new FetchResult(false, dest, 0, 0, 0, false, "已取消");
            var res = Once(session, url, dest, tmp, timeoutSec, cancel, onProgress);
            if (res.Ok) return res;
            lastError = res.Error;
            if (res.Error == "已取消") return res;
            if (attempt + 1 < attempts) Thread.Sleep((int)(1200 * (attempt + 1)));
        }
        return new FetchResult(false, dest, 0, 0, 0, false, lastError);
    }

    private static FetchResult Once(HttpClient session, string url, string dest, string tmp,
        double timeoutSec, CancellationToken cancel, Action<DownloadProgress> onProgress)
    {
        long resumeFrom = 0;
        try { if (File.Exists(tmp)) resumeFrom = new FileInfo(tmp).Length; } catch { }
        var started = DateTimeOffset.UtcNow;
        long written = resumeFrom, total = 0;
        var resumed = false;

        HttpResponseMessage resp;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (resumeFrom > 0) req.Headers.Range = new RangeHeaderValue(resumeFrom, null);
            resp = session.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return new FetchResult(false, dest, written, total, 0, false, "已取消");
        }
        catch (Exception exc)
        {
            return new FetchResult(false, dest, written, total, 0, false, $"连接失败：{exc.GetType().Name}");
        }

        using (resp)
        {
            try
            {
                if ((int)resp.StatusCode == 416)
                {
                    var size = File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
                    if (size > 0)
                    {
                        File.Move(tmp, dest, true);
                        return new FetchResult(true, dest, size, size, 0, true, "");
                    }
                    return new FetchResult(false, dest, 0, 0, 0, false, "HTTP 416 且无本地缓存");
                }
                if ((int)resp.StatusCode == 403)
                    return new FetchResult(false, dest, written, total, 0, false, "地址已过期（403），需要重新取地址");
                if ((int)resp.StatusCode >= 400)
                    return new FetchResult(false, dest, written, total, 0, false, $"HTTP {(int)resp.StatusCode}");

                if ((int)resp.StatusCode == 206)
                {
                    var cr = resp.Content.Headers.TryGetValues("Content-Range", out var vals) ? vals.FirstOrDefault() : "";
                    total = ContentRangeTotal(cr ?? "");
                    resumed = resumeFrom > 0;
                }
                else
                {
                    total = resp.Content.Headers.ContentLength ?? 0;
                    resumeFrom = 0; written = 0; resumed = false;
                }

                using var stream = resp.Content.ReadAsStream();
                using var file = new FileStream(tmp, resumeFrom > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.Read, Chunk, true);
                var buffer = new byte[Chunk];
                var lastEmit = DateTimeOffset.MinValue;
                while (true)
                {
                    if (cancel.IsCancellationRequested)
                        return new FetchResult(false, dest, written, total, 0, resumed, "已取消");
                    int read;
                    try { read = stream.Read(buffer, 0, buffer.Length); }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                    {
                        return new FetchResult(false, dest, written, total, 0, resumed, "已取消");
                    }
                    if (read == 0) break;
                    file.Write(buffer, 0, read);
                    written += read;
                    var now = DateTimeOffset.UtcNow;
                    if (onProgress != null && now - lastEmit >= ProgressInterval)
                    {
                        lastEmit = now;
                        var elapsed = Math.Max((now - started).TotalSeconds, 1e-6);
                        onProgress(new DownloadProgress(written, total, (written - resumeFrom) / elapsed));
                    }
                }
                file.Flush(true);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return new FetchResult(false, dest, written, total, 0, resumed, "已取消");
            }
            catch (Exception exc)
            {
                return new FetchResult(false, dest, written, total, 0, resumed, $"传输中断：{exc.GetType().Name}");
            }
        }

        if (total > 0 && written < total)
            return new FetchResult(false, dest, written, total, 0, resumed, $"数据不完整（{written}/{total} 字节）");
        if (written <= 0)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return new FetchResult(false, dest, 0, total, 0, false, "服务器返回空内容（0 字节）");
        }
        try { File.Move(tmp, dest, true); }
        catch (Exception exc) { return new FetchResult(false, dest, written, total, 0, resumed, $"改名失败：{exc.Message}"); }
        return new FetchResult(true, dest, written, total > 0 ? total : written,
            (DateTimeOffset.UtcNow - started).TotalSeconds, resumed, "");
    }
}

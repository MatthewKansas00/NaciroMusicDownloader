using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NaciroMusic.Core;

namespace NaciroMusic.Downloader;

public sealed record Quality(string Key, string Prefix, string Ext, string Label, int Kbps)
{
    public override string ToString() => Label;
}

/// <summary>地址有时会过期，Resolved 只在"马上下"的窗口内有效。</summary>
public sealed record Resolved(string Mid, string Url, Quality Quality, string Filename, long SizeHint = 0);

public static class VKey
{
    public const string Module = "vkey.GetVkeyServer";
    public const string Method = "CgiGetVkey";

    public static readonly Quality[] Qualities =
    {
        new("hires", "RS01", ".flac", "Hi-Res", 2000),
        new("flac", "F000", ".flac", "无损", 900),
        new("320", "M800", ".mp3", "320k", 320),
        new("128", "M500", ".mp3", "128k", 128),
        new("m4a", "C400", ".m4a", "m4a", 128)
    };

    public static readonly Dictionary<string, Quality> ByKey = Qualities.ToDictionary(q => q.Key, StringComparer.Ordinal);
    public static readonly Dictionary<string, Quality> ByPrefix = Qualities.ToDictionary(q => q.Prefix, StringComparer.Ordinal);

    private static readonly string[] FallbackSips =
    {
        "https://isure.stream.qqmusic.qq.com/", "http://ws.stream.qqmusic.qq.com/",
        "https://dl.stream.qqmusic.qq.com/"
    };

    private static readonly Regex FilenameMid = new(@"^[A-Z]\d{3}([^./]+)\.", RegexOptions.Compiled);
    private static readonly Regex QualityPrefix = new(@"^([A-Z]\d{3})", RegexOptions.Compiled);
    private static readonly Regex ContentRangeTotal = new(@"/(\d+)", RegexOptions.Compiled);

    private static readonly Dictionary<int, string> ReasonCodes = new()
    {
        [104009] = "登录已过期，请重新登录",
        [104003] = "账号无权获取该曲目（需要会员或购买）",
        [1000] = "登录已过期，请重新登录",
        [2000] = "登录已过期，请重新登录",
        [-1] = "服务端拒绝了请求"
    };

    public static string DeviceGuid()
    {
        var path = Config.GuidFile;
        try
        {
            if (File.Exists(path))
            {
                var g = File.ReadAllText(path).Trim();
                if (g.Length >= 8 && g.All(char.IsDigit)) return g;
            }
        }
        catch { }
        var value = new string(Enumerable.Range(0, 10).Select(_ => (char)('0' + Random.Shared.Next(10))).ToArray());
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, value); } catch { }
        return value;
    }

    private static Dictionary<string, object> RequestParam(QQMusicClient client, IEnumerable<string> mids,
        string guid, IEnumerable<string> filenames = null)
    {
        var list = mids.ToList();
        var param = new Dictionary<string, object>
        {
            ["guid"] = guid,
            ["songmid"] = list,
            ["songtype"] = Enumerable.Repeat(0, list.Count).ToArray(),
            ["uin"] = client.Uin,
            ["loginflag"] = 1,
            ["platform"] = "20"
        };
        if (filenames != null) param["filename"] = filenames.ToList();
        return param;
    }

    private static JsonObject Request(QQMusicClient client, IEnumerable<string> mids, string guid,
        IEnumerable<string> filenames = null)
    {
        var node = client.T.Call(Module, Method, RequestParam(client, mids, guid, filenames));
        return node["data"] as JsonObject ?? new JsonObject();
    }

    private static string BuildUrl(string purl, string sip)
    {
        if (string.IsNullOrEmpty(purl)) return "";
        if (purl.StartsWith("http://") || purl.StartsWith("https://")) return purl;
        var baseUrl = string.IsNullOrEmpty(sip) ? FallbackSips[0] : sip.TrimEnd('/') + "/";
        return baseUrl + purl.TrimStart('/');
    }

    /// <summary>一次"不带 filename"的请求，从应答文件名里反解真正的 media_mid。</summary>
    public static Dictionary<string, string> DiscoverMedia(QQMusicClient client, IEnumerable<string> mids, string guid)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var list = mids.ToList();
        if (list.Count == 0) return result;
        var data = Request(client, list, guid);
        foreach (var item in Jsonx.Objects(data["midurlinfo"]))
        {
            var mid = Jsonx.Str(item, "songmid");
            var match = FilenameMid.Match(Jsonx.Str(item, "filename"));
            if (!string.IsNullOrEmpty(mid) && match.Success) result[mid] = match.Groups[1].Value;
        }
        return result;
    }

    private static bool ProbeUrl(HttpClient session, string url, double timeoutSec = 15)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            using var resp = session.SendAsync(req, cts.Token).GetAwaiter().GetResult();
            return (int)resp.StatusCode < 400;
        }
        catch { return false; }
    }

    private static Quality QualityOf(string filename)
    {
        var match = QualityPrefix.Match(filename ?? "");
        return match.Success && ByPrefix.TryGetValue(match.Groups[1].Value, out var q) ? q : null;
    }

    /// <summary>
    /// 服务端把这份请求当成未登录处理：retcode=104009、msg 带 "invalidq"，或 retcode=1000/2000 且没有 login_key。
    /// 注意：正常的网页取地址应答里 uin / login_key 本来就常常是空的（会员账号也一样），
    /// 不能拿"这两个为空"判断未登录——否则非会员下载会员曲目会被误报成"登录已过期"。
    /// </summary>
    private static bool IsLoggedOut(JsonObject data)
    {
        if (data == null) return false;
        var code = Jsonx.Int(data, "retcode");
        var msg = Jsonx.Str(data, "msg", "errMsg", "message");
        if (code == 104009 || msg.Contains("invalidq", StringComparison.OrdinalIgnoreCase)) return true;
        return (code == 1000 || code == 2000) && string.IsNullOrEmpty(Jsonx.Str(data, "login_key"));
    }

    /// <summary>把 mid 列表换成播放地址。返回 (成功表, mid → 失败原因)。</summary>
    public static (Dictionary<string, Resolved> ok, Dictionary<string, string> failed) Resolve(
        QQMusicClient client, IEnumerable<string> mids, string wanted = null, string guid = null,
        int batch = 10, Dictionary<string, string> mediaMids = null,
        Dictionary<string, Dictionary<string, int>> sizes = null, bool verify = true)
    {
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in mids ?? Array.Empty<string>())
            if (!string.IsNullOrEmpty(m) && seen.Add(m)) unique.Add(m);
        var ok = new Dictionary<string, Resolved>(StringComparer.Ordinal);
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (unique.Count == 0) return (ok, failed);
        guid ??= DeviceGuid();

        Quality[] chain;
        if (!string.IsNullOrEmpty(wanted))
        {
            if (!ByKey.TryGetValue(wanted, out var q))
                throw new ArgumentException($"未知音质 {wanted}，可选：{string.Join(", ", ByKey.Keys)}");
            chain = new[] { q };
        }
        else chain = Qualities;

        var media = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mediaMids != null)
            foreach (var kv in mediaMids)
                if (!string.IsNullOrEmpty(kv.Value)) media[kv.Key] = kv.Value;
        sizes ??= new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        // 没带 media_mid 的先补一批：拿 songmid 拼文件名十有八九是 404
        var unknown = unique.Where(m => !media.ContainsKey(m)).ToList();
        for (var i = 0; i < unknown.Count; i += batch)
        {
            try
            {
                foreach (var kv in DiscoverMedia(client, unknown.Skip(i).Take(batch), guid)) media[kv.Key] = kv.Value;
            }
            catch (NetworkError) { }
        }

        var remaining = new List<string>(unique);
        var session = client.T.Client;
        var sawLoggedOut = false;   // 只要有一批应答显示服务端把请求当未登录，未拿到的曲目就按"登录过期"报
        foreach (var quality in chain)
        {
            if (remaining.Count == 0) break;
            var nextRemaining = new List<string>();
            var todo = new List<string>();
            foreach (var m in remaining)
            {
                var known = sizes.TryGetValue(m, out var s) ? s : null;
                if (known != null && known.Count > 0 && !known.ContainsKey(quality.Key)) nextRemaining.Add(m);
                else todo.Add(m);
            }
            for (var i = 0; i < todo.Count; i += batch)
            {
                var chunk = todo.Skip(i).Take(batch).ToList();
                var filenames = chunk.Select(m => $"{quality.Prefix}{(media.TryGetValue(m, out var mm) ? mm : m)}{quality.Ext}").ToList();
                JsonObject data;
                try { data = Request(client, chunk, guid, filenames); }
                catch (NetworkError exc)
                {
                    foreach (var m in chunk) failed[m] = $"取地址失败：{exc.Message}";
                    nextRemaining.AddRange(chunk);
                    continue;
                }

                var infos = Jsonx.Objects(data["midurlinfo"]).ToDictionary(x => Jsonx.Str(x, "songmid"), StringComparer.Ordinal);
                var sips = Jsonx.Strings(data["sip"]);
                var sip = sips.FirstOrDefault() ?? "";
                if (IsLoggedOut(data)) sawLoggedOut = true;

                foreach (var mid in chunk)
                {
                    infos.TryGetValue(mid, out var info);
                    var purl = info == null ? "" : Jsonx.Str(info, "purl");
                    if (string.IsNullOrEmpty(purl)) { nextRemaining.Add(mid); continue; }
                    var filename = info == null ? "" : Jsonx.Str(info, "filename");
                    var actual = QualityOf(filename) ?? quality;
                    var url = BuildUrl(purl, sip);
                    if (string.IsNullOrEmpty(url)) { nextRemaining.Add(mid); continue; }
                    var sizeHint = sizes.TryGetValue(mid, out var sz) && sz.TryGetValue(actual.Key, out var n) ? n : 0;
                    if (verify && (wanted != null || (sz == null || sz.Count == 0)))
                    {
                        if (!ProbeUrl(session, url)) { nextRemaining.Add(mid); continue; }
                    }
                    ok[mid] = new Resolved(mid, url, actual, filename, sizeHint);
                }
            }
            remaining = nextRemaining;
        }

        // 还有没拿到的曲目、且应答里看不出未登录：再用用户信息接口确认一次是不是凭证真的失效了。
        // 凭证失效时 result=104003 与"账号不是会员"长得一样，不能直接按会员问题报；
        // 账号正常但没会员时，这里应报"账号无权获取该曲目（需要会员或购买）"。
        if (remaining.Count > 0 && !sawLoggedOut)
        {
            try { if (!Auth.SessionAlive(client)) sawLoggedOut = true; } catch { }
        }

        foreach (var mid in remaining)
            if (!failed.ContainsKey(mid))
                failed[mid] = sawLoggedOut
                    ? "登录已过期，请重新登录"
                    : ReasonFromFailure(client, guid, mid, media.TryGetValue(mid, out var mm) ? mm : "");
        return (ok, failed);
    }

    private static string ReasonFromFailure(QQMusicClient client, string guid, string mid, string mediaMid)
    {
        try
        {
            var last = Qualities[^1];
            var fileMid = string.IsNullOrEmpty(mediaMid) ? mid : mediaMid;
            var data = Request(client, new[] { mid }, guid,
                new[] { last.Prefix + fileMid + last.Ext });
            var infos = Jsonx.Objects(data["midurlinfo"]).ToList();
            if (IsLoggedOut(data)) return "登录已过期，请重新登录";
            if (infos.Count == 0) return "无可用地址（可能需要会员，或该曲目已下架）";
            var result = Jsonx.Int(infos[0], "result");
            if (ReasonCodes.TryGetValue(result, out var reason)) return reason;
            if (string.IsNullOrEmpty(Jsonx.Str(infos[0], "purl")))
                return "无可用地址（会员/数字专辑限制，或地区限制）";
            return $"无可用地址（result={result}）";
        }
        catch { return "无可用地址（网络或接口异常）"; }
    }

    /// <summary>先 HEAD，拿不到再 Range 探 1 字节；4xx 返回 0，别把 64 字节错误 JSON 当文件大小。</summary>
    public static long ProbeSize(HttpClient session, string url, double timeoutSec = 15)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            using var resp = session.SendAsync(req, cts.Token).GetAwaiter().GetResult();
            if ((int)resp.StatusCode < 400 && resp.Content.Headers.ContentLength is { } n && n > 0) return n;
        }
        catch { }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            using var resp = session.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            if ((int)resp.StatusCode >= 400) return 0;
            if (resp.Content.Headers.TryGetValues("Content-Range", out var values))
            {
                var match = ContentRangeTotal.Match(values.FirstOrDefault() ?? "");
                if (match.Success && long.TryParse(match.Groups[1].Value, out var total)) return total;
            }
            return resp.Content.Headers.ContentLength ?? 0;
        }
        catch { return 0; }
    }

    /// <summary>30 秒试听判定：按整首时长折算每秒字节数，低于 6000 B/s 且时长 ≥45s 才算试听。</summary>
    public static bool LooksLikePreview(long size, int durationSec)
    {
        if (size <= 0 || durationSec < 45) return false;
        return size / (double)durationSec < 6000;
    }
}

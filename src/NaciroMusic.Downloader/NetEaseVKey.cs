using System.Net.Http;
using System.Text.Json.Nodes;
using NaciroMusic.Core;

namespace NaciroMusic.Downloader;

/// <summary>
/// 网易云取播放地址：/api/song/enhance/player/url/v1，等级从高到低降档。
/// 返回的 freeTrialInfo 非空代表只给了试听片段（需要会员/购买），直接按无权限报；
/// 实际音质按应答里的 type/level/br 判定（例如未登录请求 lossless 可能被降成 320k mp3）。
/// </summary>
public static class NetEaseVKey
{
    private static readonly (Quality Q, string Level, string Encode)[] Chain =
    {
        (VKey.Qualities[0], "hires", "flac"),
        (VKey.Qualities[1], "lossless", "flac"),
        (VKey.Qualities[2], "exhigh", "mp3"),
        (VKey.Qualities[3], "standard", "mp3")
    };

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

    private static Quality QualityOf(JsonObject item, Quality requested)
    {
        var type = Jsonx.Str(item, "type").ToLowerInvariant();
        var level = Jsonx.Str(item, "level").ToLowerInvariant();
        var br = Jsonx.Long(item, "br");
        if (type == "flac" || level is "lossless" or "hires" or "sky")
            return level == "hires" || br >= 1000000 ? VKey.Qualities[0] : VKey.Qualities[1];
        if (type == "mp3" || type == "m4a" || type == "aac")
            return br >= 256000 || level == "exhigh" ? VKey.Qualities[2] : VKey.Qualities[3];
        return requested;
    }

    private static bool HasTrial(JsonObject item)
        => item["freeTrialInfo"] is JsonObject trial && trial.Count > 0;

    /// <summary>
    /// 网易云接口返回的播放地址是 http://m7.music.126.net/... 这种明文地址，
    /// 现在 CDN 对 HTTP（80 端口）一律回 403（空包、Connection: close），同一路径换成 https 才正常下载。
    /// 对 *.126.net 的 http 地址统一升级为 https；其它地址原样返回。
    /// </summary>
    internal static string HttpsUrl(string url)
    {
        const string prefix = "http://";
        if (string.IsNullOrEmpty(url) || !url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return url;
        var rest = url.Substring(prefix.Length);
        var slash = rest.IndexOf('/');
        var host = (slash >= 0 ? rest.Substring(0, slash) : rest).ToLowerInvariant();
        if (host == "126.net" || host.EndsWith(".126.net", StringComparison.Ordinal))
            return "https://" + rest;
        return url;
    }

    public static (Dictionary<string, Resolved> ok, Dictionary<string, string> failed) Resolve(
        NetEaseClient client, IEnumerable<string> ids, string wanted = null,
        Dictionary<string, Dictionary<string, int>> sizes = null, bool verify = true)
    {
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in ids ?? Array.Empty<string>())
            if (!string.IsNullOrEmpty(s) && seen.Add(s)) unique.Add(s);
        var ok = new Dictionary<string, Resolved>(StringComparer.Ordinal);
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (unique.Count == 0) return (ok, failed);

        var start = 0;
        if (!string.IsNullOrEmpty(wanted))
        {
            start = Array.FindIndex(Chain, x => x.Q.Key == wanted);
            if (start < 0)
                throw new ArgumentException($"未知音质 {wanted}，可选：{string.Join(", ", Chain.Select(x => x.Q.Key))}");
        }

        var previewSeen = false;
        var noCopyright = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in unique)
        {
            if (!long.TryParse(key, out var id))
            {
                failed[key] = "无效的网易云歌曲 id";
                continue;
            }
            string reason = "";
            for (var i = start; i < Chain.Length; i++)
            {
                var (quality, level, encode) = Chain[i];
                JsonObject item;
                try { item = client.PlayUrl(id, level, encode); }
                catch (NaciroError exc)
                {
                    reason = $"取地址失败：{exc.Message}";
                    continue;
                }
                var url = HttpsUrl(Jsonx.Str(item, "url"));
                var code = Jsonx.Int(item, "code");
                if (HasTrial(item))
                {
                    previewSeen = true;
                    reason = "账号无权获取该曲目（需要会员或购买）";
                    break;   // 降档也只会拿到试听，不再重试
                }
                if (string.IsNullOrEmpty(url))
                {
                    if (code == 404) { reason = "无可用地址（该曲目已下架或无版权）"; noCopyright.Add(key); }
                    else if (string.IsNullOrEmpty(reason)) reason = $"无可用地址（code={code}）";
                    continue;
                }
                var actual = QualityOf(item, quality);
                var size = Jsonx.Long(item, "size");
                // 网易返回的地址自带 size，绝大多数情况直接可用；只有没给 size 时才 HEAD 验证。
                //（实测个别 CDN 节点对 HEAD 会回 403，无条件 HEAD 会把好地址误降档。）
                if (verify && size <= 0 && !ProbeUrl(client.Http, url)) { reason = "地址验证失败（可能需要重新取地址）"; continue; }
                ok[key] = new Resolved(key, url, actual, $"{key}{actual.Ext}", size);
                reason = "";
                break;
            }
            if (!ok.ContainsKey(key))
                failed[key] = string.IsNullOrEmpty(reason) ? "无可用播放地址" : reason;
        }

        if (previewSeen)
        {
            var alive = true;
            try { alive = NetEaseAuth.SessionAlive(client); } catch { }
            foreach (var key in failed.Keys.ToList())
                if (!noCopyright.Contains(key))
                    failed[key] = alive ? "账号无权获取该曲目（需要会员或购买）" : "登录已过期，请重新登录";
        }
        return (ok, failed);
    }
}

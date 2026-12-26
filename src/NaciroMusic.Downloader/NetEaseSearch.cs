using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NaciroMusic.Core;

namespace NaciroMusic.Downloader;

/// <summary>网易云搜索：cloudsearch/pc 的返回映射成与 QQ 相同的 Candidate，复用打分与排序。</summary>
public static class NetEaseSearch
{
    private static readonly Regex BracketRe = new(@"[\(（\[【〔].*?[\)）\]】〕]", RegexOptions.Compiled);

    public static List<Candidate> Find(NetEaseClient client, string query, int limit = 20, bool relax = false)
    {
        query = (query ?? "").Trim();
        if (string.IsNullOrEmpty(query)) return new List<Candidate>();
        var rawList = client.SearchRaw(query, Math.Clamp(limit, 1, 30));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<Candidate>();
        var order = 0;
        foreach (var raw in rawList)
        {
            var c = Parse(raw, order++);
            if (c != null && seen.Add(c.Mid)) output.Add(Search.Score(c, query));
        }
        if (output.Count < 3 && relax)
        {
            var simplified = BracketRe.Replace(query, " ").Trim();
            if (simplified != query && simplified.Length > 0)
            {
                try
                {
                    var more = client.SearchRaw(simplified, 30);
                    order = 0;
                    foreach (var raw in more)
                    {
                        var c = Parse(raw, order++);
                        if (c != null && seen.Add(c.Mid)) output.Add(Search.Score(c, simplified));
                    }
                }
                catch (NaciroError) { }
            }
        }
        return output.OrderByDescending(c => c.Score).ThenBy(c => c.Order).ThenBy(c => c.DurationS).ToList();
    }

    private static Candidate Parse(JsonObject raw, int order)
    {
        var id = Jsonx.Long(raw, "id", "songId");
        if (id <= 0) return null;
        var singers = new List<string>();
        foreach (var s in Jsonx.Objects(raw["ar"] ?? raw["artists"]))
        {
            var name = Jsonx.Str(s, "name");
            if (!string.IsNullOrEmpty(name)) singers.Add(name);
        }
        var album = (raw["al"] ?? raw["album"]) as JsonObject ?? new JsonObject();
        var fee = Jsonx.Int(raw, "fee");
        var durationMs = Jsonx.Long(raw, "dt", "duration");
        return new Candidate
        {
            Mid = id.ToString(),
            Name = Jsonx.Str(raw, "name", "title"),
            Singers = singers,
            Album = Jsonx.Str(album, "name"),
            AlbumMid = "",
            MediaMid = "",
            DurationS = (int)(durationMs / 1000),
            SongId = id,
            PayPlay = fee == 1 || fee == 4 ? 1 : 0,
            PayDown = 0,
            PriceTrack = fee == 4 ? 1 : 0,
            MsgId = 0,
            TrySize = 0,
            Sizes = new Dictionary<string, int>(StringComparer.Ordinal),
            Order = order,
            CoverUrl = Jsonx.Str(album, "picUrl", "coverUrl")
        };
    }
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NaciroMusic.Core;

namespace NaciroMusic.Downloader;

/// <summary>搜索候选。字段全部来自搜索接口；打分原因保留下来供界面解释。</summary>
public sealed class Candidate
{
    public string Mid { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Singers { get; set; } = new();
    public string Album { get; set; } = "";
    public string AlbumMid { get; set; } = "";
    public string MediaMid { get; set; } = "";
    public int DurationS { get; set; }
    public long SongId { get; set; }
    public int PayPlay { get; set; }
    public int PayDown { get; set; }
    public int PriceTrack { get; set; }
    public int MsgId { get; set; } = 13;   // 诊断字段，实测与可播性无关
    public int TrySize { get; set; }
    public Dictionary<string, int> Sizes { get; set; } = new(StringComparer.Ordinal);
    public int Order { get; set; } = 99;
    public int Score { get; set; }
    public List<string> Reasons { get; set; } = new();
    /// <summary>网易云专辑封面完整 URL（QQ 音乐走 AlbumMid 拼接，留空）。</summary>
    public string CoverUrl { get; set; } = "";

    public string Artist => string.Join(" / ", Singers) is { Length: > 0 } a ? a : "未知歌手";
    public string Title => $"{Name} - {Artist}";
    public string Duration => $"{Math.Max(DurationS, 0) / 60}:{Math.Max(DurationS, 0) % 60:00}";
    public bool Vip => PayPlay != 0 || PayDown != 0;
    /// <summary>只表示"该曲目存在试听文件"，不是"当前账号只能试听"。</summary>
    public bool PreviewOnly => TrySize > 0;
    public bool PaidAlbum => PriceTrack > 0;

    public (string key, int size) BestSize()
    {
        foreach (var key in new[] { "hires", "flac", "320", "128", "m4a" })
            if (Sizes.TryGetValue(key, out var n) && n > 0) return (key, n);
        return ("", 0);
    }

    public List<string> Tags()
    {
        var tags = new List<string>();
        if (PaidAlbum) tags.Add("需购买");
        else if (Vip) tags.Add("VIP");
        if (Search.NoiseWords.Any(w => Name.ToLowerInvariant().Contains(w))) tags.Add("非原版");
        return tags;
    }

    public JsonObject ToJson() => new()
    {
        ["mid"] = Mid, ["name"] = Name,
        ["singers"] = new JsonArray(Singers.Select(x => (JsonNode)x).ToArray()),
        ["album"] = Album, ["album_mid"] = AlbumMid, ["media_mid"] = MediaMid,
        ["duration_s"] = DurationS, ["song_id"] = SongId,
        ["pay_play"] = PayPlay, ["pay_down"] = PayDown, ["price_track"] = PriceTrack,
        ["msgid"] = MsgId, ["try_size"] = TrySize, ["cover_url"] = CoverUrl,
        ["sizes"] = new JsonObject(Sizes.ToDictionary(kv => kv.Key, kv => (JsonNode)kv.Value))
    };
}

public static class Search
{
    public const string Module = "music.search.SearchCgiService";
    public const string Method = "DoSearchForQQMusicDesktop";

    public static readonly string[] NoiseWords =
    {
        "live", "现场", "演唱会", "翻唱", "cover", "伴奏", "instrumental", "karaoke",
        "dj", "remix", "混音", "纯音乐", "钢琴版", "吉他版", "加速版", "降速版",
        "慢速", "片段", "铃声", "demo", "试听", "和声版", "消音",
        "女声", "男声", "童声", "致敬", "翻自", "改编", "重制", "复刻"
    };

    public static readonly string[] AlbumNoise =
    {
        "翻唱", "cover", "合集", "精选", "电台", "早教", "儿歌", "课程", "伴听",
        "胎教", "助眠", "白噪音", "纯音乐", "伴奏", "演奏", "铃声", "彩铃",
        "dj", "remix", "现场", "演唱会", "demo", "童声", "合唱"
    };

    private static readonly Dictionary<string, string> SizeKeys = new(StringComparer.Ordinal)
    {
        ["hires"] = "size_hires", ["flac"] = "size_flac", ["320"] = "size_320mp3",
        ["128"] = "size_128mp3", ["m4a"] = "size_96aac"
    };

    private static readonly Regex BracketRe = new(@"[\(（\[【〔].*?[\)）\]】〕]", RegexOptions.Compiled);
    private static readonly Regex PunctRe = new(@"[\s·・\-—_/\\_,，.。!！?？'""“”‘’]+", RegexOptions.Compiled);

    private static string Norm(string text)
    {
        var s = (text ?? "").Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
        s = BracketRe.Replace(s, " ");
        return PunctRe.Replace(s, "");
    }

    private static Candidate ParseCandidate(JsonObject raw, int order)
    {
        var mid = Jsonx.Str(raw, "mid", "songmid", "songMid");
        if (string.IsNullOrEmpty(mid)) return null;
        var singers = Jsonx.Objects(raw["singer"])
            .Select(s => Jsonx.Str(s, "name")).Where(n => !string.IsNullOrEmpty(n)).ToList();
        var album = raw["album"] as JsonObject ?? new JsonObject();
        var pay = raw["pay"] as JsonObject ?? new JsonObject();
        var action = raw["action"] as JsonObject ?? new JsonObject();
        var file = raw["file"] as JsonObject ?? new JsonObject();
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in SizeKeys)
        {
            var n = Jsonx.Int(file, kv.Value);
            if (n > 0) sizes[kv.Key] = n;
        }
        return new Candidate
        {
            Mid = mid,
            Name = Jsonx.Str(raw, "title", "name", "songname"),
            Singers = singers,
            Album = Jsonx.Str(album, "name"),
            AlbumMid = Jsonx.Str(album, "mid"),
            MediaMid = Jsonx.Str(file, "media_mid"),
            DurationS = Jsonx.Int(raw, "interval", "duration"),
            SongId = Jsonx.Long(raw, "id", "songid"),
            PayPlay = Jsonx.Int(pay, "pay_play", "payplay"),
            PayDown = Jsonx.Int(pay, "pay_down", "paydownload"),
            PriceTrack = Jsonx.Int(pay, "price_track"),
            MsgId = Jsonx.Int(action, "msgid"),
            TrySize = Jsonx.Int(file, "size_try"),
            Sizes = sizes,
            Order = order
        };
    }

    public static Candidate Score(Candidate c, string query)
    {
        var nq = Norm(query);
        var nt = Norm(c.Name);
        var full = c.Name.ToLowerInvariant();
        int s = 0;
        var why = new List<string>();

        if (nq.Length > 0 && nt == nq)
        {
            s += 100; why.Add("标题完全一致+100");
            if (!BracketRe.IsMatch(c.Name)) { s += 12; why.Add("纯标题无后缀+12"); }
        }
        else if (nq.Length > 0 && nt.StartsWith(nq, StringComparison.Ordinal)) { s += 60; why.Add("标题前缀一致+60"); }
        else if (nq.Length > 0 && nq.Length > 0 && nt.Contains(nq)) { s += 40; why.Add("标题包含+40"); }
        else if (nq.Length > 0 && nt.Length > 0 && nq.Contains(nt)) { s += 25; why.Add("标题是查询的一部分+25"); }

        var hits = c.Singers.Where(a => Norm(a).Length > 0 && nq.Contains(Norm(a))).ToList();
        if (hits.Count > 0)
        {
            var bonus = 25 * Math.Min(hits.Count, 2);
            s += bonus; why.Add($"歌手命中({hits[0]})+{bonus}");
        }
        var noise = NoiseWords.FirstOrDefault(w => full.Contains(w));
        if (noise != null) { s -= 30; why.Add($"疑似非原版({noise})-30"); }
        var albumNoise = AlbumNoise.FirstOrDefault(w => (c.Album ?? "").ToLowerInvariant().Contains(w));
        if (albumNoise != null) { s -= 35; why.Add($"专辑含「{albumNoise}」-35"); }
        if (c.PayPlay == 0 && c.PayDown == 0) why.Add("免费可播");
        c.Score = s;
        c.Reasons = why;
        return c;
    }

    private static void CrossCheck(List<Candidate> cands)
    {
        if (cands.Count < 2) return;
        var singers = new HashSet<string>(cands.SelectMany(c => c.Singers).Where(n => n.Length >= 2), StringComparer.Ordinal);
        foreach (var c in cands)
        {
            if (string.IsNullOrEmpty(c.Album)) continue;
            var others = singers.Where(n => c.Album.Contains(n) && !c.Singers.Contains(n)).ToList();
            if (others.Count > 0) { c.Score -= 30; c.Reasons.Add($"专辑提及他人({others[0]})-30"); }
        }
    }

    /// <summary>按当前平台客户端分发搜索（QQ 音乐 / 网易云音乐）。</summary>
    public static List<Candidate> Find(IMusicClient client, string query, int limit = 20, bool relax = false)
    {
        if (client is NetEaseClient ne) return NetEaseSearch.Find(ne, query, limit, relax);
        if (client is QQMusicClient qq) return Find(qq, query, limit, relax);
        throw new ArgumentException("未知平台客户端");
    }

    public static List<Candidate> Find(QQMusicClient client, string query, int limit = 20, bool relax = false)
    {
        query = (query ?? "").Trim();
        if (string.IsNullOrEmpty(query)) return new List<Candidate>();
        var rawList = RawSearch(client, query, Math.Clamp(limit, 1, 30));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<Candidate>();
        for (var i = 0; i < rawList.Count; i++)
        {
            var c = ParseCandidate(rawList[i], i);
            if (c != null && seen.Add(c.Mid)) output.Add(Score(c, query));
        }
        if (output.Count < 3 && relax)
        {
            var simplified = BracketRe.Replace(query, " ").Trim();
            if (simplified != query && simplified.Length > 0)
            {
                var more = RawSearch(client, simplified, 30);
                for (var i = 0; i < more.Count; i++)
                {
                    var c = ParseCandidate(more[i], i);
                    if (c != null && seen.Add(c.Mid)) output.Add(Score(c, simplified));
                }
            }
        }
        CrossCheck(output);
        return output.OrderByDescending(c => c.Score).ThenBy(c => c.PreviewOnly)
            .ThenBy(c => c.Order).ThenBy(c => c.DurationS).ToList();
    }

    private static List<JsonObject> RawSearch(QQMusicClient client, string query, int n)
    {
        var node = client.T.Call(Module, Method, new Dictionary<string, object>
        {
            ["num_per_page"] = n, ["page_num"] = 1, ["query"] = query,
            ["search_type"] = 0, ["grp"] = 1
        });
        var code = Jsonx.Int(node, "code");
        var data = node["data"] as JsonObject ?? new JsonObject();
        if (code != 0 && data.Count == 0) throw new ApiError(Module, Method, code, node);
        var songs = Jsonx.Objects(((data["body"] as JsonObject)?["song"] as JsonObject)?["list"]).ToList();
        // 未登录时搜索不报错，只是稳定返回空列表：必须显式区分"没搜到"和"没登录"
        if (songs.Count == 0 && code == 0 && LooksLoggedOut(client))
            throw new AuthError("搜索接口要求登录态：当前凭证无效或已过期，请先登录");
        return songs;
    }

    private static bool LooksLoggedOut(QQMusicClient client)
    {
        // 搜索没结果时用同一条登录探针（GetLoginUserInfo）区分"没搜到"和"没登录"。
        // 以前拿 vkey + 占位设备号 1234567890 去探，vkey 对该设备号一律回 104009，
        // 结果只要搜索没结果就误报"登录态无效"。
        try { return !Auth.SessionAlive(client); }
        catch { return false; }
    }
}

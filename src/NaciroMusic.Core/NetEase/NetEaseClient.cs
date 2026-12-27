using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>网易云音乐字段解析：把网页接口返回的 song/playlist 收敛成领域模型。</summary>
public static class NetEaseParsers
{
    public static Playlist ParsePlaylist(JsonObject raw)
    {
        var creator = raw["creator"] as JsonObject;
        var special = Jsonx.Int(raw, "specialType", "special_type");
        var isFav = special == 5;
        return new Playlist
        {
            Id = Jsonx.Str(raw, "id", "playlistId"),
            Name = Jsonx.Str(raw, "name", "title"),
            TrackCount = Jsonx.Int(raw, "trackCount", "track_count"),
            Creator = creator != null ? Jsonx.Str(creator, "nickname", "name") : Jsonx.Str(raw, "creatorName"),
            Cover = Jsonx.Str(raw, "coverImgUrl", "coverUrl"),
            DirId = 0,
            IsFavorite = isFav,
            Special = isFav,
            UpdatedAt = Jsonx.Str(raw, "updateTime", "update_time")
        };
    }

    public static Track ParseTrack(JsonObject raw, int index)
    {
        var singers = new List<string>();
        var ar = raw["ar"] ?? raw["artists"];
        foreach (var s in Jsonx.Objects(ar))
        {
            var name = Jsonx.Str(s, "name");
            if (!string.IsNullOrEmpty(name)) singers.Add(name);
        }
        var album = (raw["al"] ?? raw["album"]) as JsonObject ?? new JsonObject();
        var id = Jsonx.Long(raw, "id", "songId");
        var fee = Jsonx.Int(raw, "fee");
        var duration = Jsonx.Long(raw, "dt", "duration");
        var mid = id > 0 ? id.ToString() : Jsonx.Str(raw, "mid");
        return new Track
        {
            Index = index,
            Name = Jsonx.Str(raw, "name", "title"),
            Singers = singers,
            Album = Jsonx.Str(album, "name"),
            DurationMs = duration,
            Mid = mid,
            SongId = id,
            MediaMid = "",
            Sizes = new Dictionary<string, int>(StringComparer.Ordinal),
            Vip = fee == 1 || fee == 4,
            Available = true,
            LocalPath = "",
            Url = id > 0 ? $"https://music.163.com/song?id={id}" : "",
            CoverUrl = Jsonx.Str(album, "picUrl", "coverUrl")
        };
    }
}

/// <summary>
/// 网易云音乐客户端：走 music.163.com 的网页 /api 明文接口（不需要 weapi 加密）。
/// 登录态靠 cookie 里的 MUSIC_U；不登录也能搜索、取免费歌的播放地址。
/// </summary>
public sealed class NetEaseClient : IMusicClient
{
    public const string PlatformKey = "netease";
    public const string ApiRoot = "https://music.163.com";

    private readonly DiskCache _cache;
    private readonly HttpClient _http;
    private readonly string _cookieHeader;
    private readonly string _csrf;

    public string Platform => PlatformKey;
    public string Uin { get; }
    public HttpClient Http => _http;
    public bool UseCache { get; }
    public Dictionary<string, string> Cookies { get; }

    public NetEaseClient(Dictionary<string, string> cookies, string uid,
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
    {
        Cookies = new Dictionary<string, string>(cookies ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        Uin = (uid ?? "").Trim();
        UseCache = true;
        _cache = new DiskCache();
        _csrf = Cookies.TryGetValue("__csrf", out var csrf) ? csrf : "";

        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeout ?? Config.DefaultTimeout) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Config.UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://music.163.com");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        var parts = new List<string>();
        foreach (var kv in Cookies)
            if (kv.Key.Length > 0) parts.Add($"{kv.Key}={kv.Value}");
        if (!Cookies.ContainsKey("os")) parts.Add("os=pc");
        if (!Cookies.ContainsKey("appver")) parts.Add("appver=2.9.7");
        _cookieHeader = string.Join("; ", parts);
    }

    public static NetEaseClient FromCookies(Dictionary<string, string> cookies, string uid = "",
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
        => new(cookies, uid, rps, burst, timeout, retries);

    public static NetEaseClient FromSession(JsonObject session,
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
        => new(AuthStore.CookiesOf(session), Jsonx.Str(session, "uin"), rps, burst, timeout, retries);

    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------ HTTP
    public JsonObject PostForm(string urlOrPath, Dictionary<string, string> form = null)
        => Send(HttpMethod.Post, urlOrPath, form ?? new Dictionary<string, string>());

    public JsonObject GetJson(string urlOrPath, Dictionary<string, string> query = null)
        => Send(HttpMethod.Get, urlOrPath, query);

    private JsonObject Send(HttpMethod method, string urlOrPath, Dictionary<string, string> form)
    {
        var url = urlOrPath.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? urlOrPath : ApiRoot + urlOrPath;
        var fields = new Dictionary<string, string>(form ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(_csrf) && !fields.ContainsKey("csrf_token")) fields["csrf_token"] = _csrf;
        try
        {
            using var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
            if (method == HttpMethod.Post)
                req.Content = new FormUrlEncodedContent(fields);
            else if (fields.Count > 0)
            {
                var qs = string.Join("&", fields.Select(kv =>
                    $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? "")}"));
                url += (url.Contains('?') ? "&" : "?") + qs;
                req.RequestUri = new Uri(url);
            }
            using var resp = _http.SendAsync(req).GetAwaiter().GetResult();
            var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                throw new NetworkError($"网易云接口 HTTP {(int)resp.StatusCode}");
            var obj = Jsonx.Parse(text);
            if (obj.Count == 0 && !text.Contains('{'))
                throw new NetworkError("网易云接口返回了无法解析的内容");
            return obj;
        }
        catch (NetworkError) { throw; }
        catch (Exception exc)
        {
            throw new NetworkError($"网易云接口连接失败：{exc.Message}", exc);
        }
    }

    // ------------------------------------------------------------ 用户
    public JsonObject AccountInfo()
    {
        var node = GetJson("/api/w/nuser/account/get");
        var profile = node["profile"] as JsonObject;
        var account = node["account"] as JsonObject;
        var uid = profile != null ? Jsonx.Long(profile, "userId") : 0;
        if (uid <= 0 && account != null) uid = Jsonx.Long(account, "id");
        return new JsonObject
        {
            ["code"] = Jsonx.Int(node, "code"),
            ["user_id"] = uid > 0 ? uid.ToString() : "",
            ["nick"] = profile != null ? Jsonx.Str(profile, "nickname") : "",
            ["avatar"] = profile != null ? Jsonx.Str(profile, "avatarUrl") : "",
            ["vip_type"] = profile != null ? Jsonx.Int(profile, "vipType") : 0
        };
    }

    public JsonObject UserInfo()
    {
        try
        {
            var info = AccountInfo();
            return new JsonObject
            {
                ["nick"] = Jsonx.Str(info, "nick"),
                ["avatar"] = Jsonx.Str(info, "avatar"),
                ["user_id"] = Jsonx.Str(info, "user_id"),
                ["vip_type"] = Jsonx.Int(info, "vip_type")
            };
        }
        catch (NaciroError) { return new JsonObject(); }
    }

    // ------------------------------------------------------------ 歌单
    private static void CheckAuthCode(JsonObject node, string action)
    {
        var code = Jsonx.Int(node, "code");
        if (code == 301 || code == -2 || code == 400 || code == 401)
            throw new AuthError($"网易云{action}要求登录态：当前凭证无效或已过期，请先登录");
    }

    public List<Playlist> Playlists(bool refresh = false)
    {
        if (string.IsNullOrEmpty(Uin)) throw new AuthError("还没有登录网易云音乐");
        var key = $"netease:playlists:{Uin}";
        if (UseCache && !refresh && _cache.Get(key, Config.CacheTtlPlaylists) is JsonArray cached)
            return Jsonx.Objects(cached).Select(Playlist.FromJson).ToList();

        var found = new Dictionary<string, Playlist>(StringComparer.Ordinal);
        int offset = 0, limit = 100, guard = 0;
        while (guard++ < 50)
        {
            var node = PostForm("/api/user/playlist", new Dictionary<string, string>
            {
                ["uid"] = Uin,
                ["limit"] = limit.ToString(),
                ["offset"] = offset.ToString(),
                ["includeVideo"] = "true"
            });
            var code = Jsonx.Int(node, "code");
            if (code != 200 && code != 0) throw new ApiError("netease.UserPlaylist", "user/playlist", code, node);
            var items = Jsonx.Objects(node["playlist"]).ToList();
            foreach (var raw in items)
            {
                var pl = NetEaseParsers.ParsePlaylist(raw);
                if (string.IsNullOrEmpty(pl.Id)) continue;
                if (!found.ContainsKey(pl.Id)) found[pl.Id] = pl;
            }
            if (items.Count == 0) break;
            offset += items.Count;
            if (items.Count < limit)
            {
                if (!Jsonx.Bool(node, "more")) break;
                limit = items.Count;   // 服务端把页压小：按实际值继续翻
            }
        }

        var result = found.Values.ToList();
        if (UseCache)
        {
            var arr = new JsonArray();
            foreach (var pl in result) arr.Add(pl.ToJson());
            _cache.Set(key, arr);
        }
        return result;
    }

    private string TrackKey(Playlist pl) => $"netease:tracks:{Uin}:{pl.Id}:v2";

    private List<Track> CachedTracks(Playlist pl)
    {
        if (!UseCache) return null;
        return _cache.Get(TrackKey(pl), Config.CacheTtlTracks) is JsonArray arr
            ? Jsonx.Objects(arr).Select(Track.FromJson).ToList() : null;
    }

    private void StoreTracks(Playlist pl, List<Track> tracks)
    {
        if (!UseCache) return;
        var arr = new JsonArray();
        foreach (var t in tracks) arr.Add(t.ToJson());
        _cache.Set(TrackKey(pl), arr);
    }

    public List<Track> Tracks(Playlist playlist, bool refresh = false, int page = 0)
    {
        var hit = refresh ? null : CachedTracks(playlist);
        if (hit != null) return hit;

        var node = PostForm("/api/v6/playlist/detail", new Dictionary<string, string>
        {
            ["id"] = playlist.Id,
            ["n"] = "1000",
            ["s"] = "8"
        });
        var code = Jsonx.Int(node, "code");
        if (code == 404) throw new NotFound("歌单不存在或已被删除");
        if (code != 200 && code != 0) throw new ApiError("netease.PlaylistDetail", "v6/playlist/detail", code, node);
        var detail = node["playlist"] as JsonObject ?? new JsonObject();
        if (playlist.TrackCount == 0) playlist.TrackCount = Jsonx.Int(detail, "trackCount");

        var rawTracks = Jsonx.Objects(detail["tracks"]).ToList();
        var ids = new List<long>();
        var have = new HashSet<long>();
        foreach (var raw in rawTracks)
        {
            var id = Jsonx.Long(raw, "id");
            if (id > 0 && have.Add(id)) ids.Add(id);
        }
        var allIds = Jsonx.Objects(detail["trackIds"]).Select(x => Jsonx.Long(x, "id")).Where(id => id > 0).ToList();
        var missing = allIds.Where(id => !have.Contains(id)).ToList();
        if (missing.Count > 0)
        {
            // 歌单曲目超过 1000 首时，v6 只回前 1000 个 tracks；剩下的按 trackIds 用 song/detail 分批补齐。
            // song/detail 单次请求的 id 数量有硬上限（约 200，实测 300 起开始截断、500 只回前 201），
            // 必须按 200 一档切分，否则会静默丢歌（1419 首的歌单只能补出 201，列表停在 1201）。
            foreach (var chunk in Chunks(missing, 200))
            {
                try
                {
                    var idsJson = "[" + string.Join(",", chunk) + "]";
                    var c = "[" + string.Join(",", chunk.Select(id => $"{{\"id\":{id}}}")) + "]";
                    var res = PostForm("/api/song/detail", new Dictionary<string, string> { ["ids"] = idsJson, ["c"] = c });
                    foreach (var raw in Jsonx.Objects(res["songs"]).ToList()) rawTracks.Add(raw);
                }
                catch (NaciroError) { /* 补齐失败就保留已拿到的曲目 */ }
            }
        }

        var tracks = rawTracks.Select((raw, i) => NetEaseParsers.ParseTrack(raw, i + 1))
            .Where(t => !string.IsNullOrEmpty(t.Mid)).ToList();
        StoreTracks(playlist, tracks);
        return tracks;
    }

    private static IEnumerable<List<T>> Chunks<T>(List<T> list, int size)
    {
        for (var i = 0; i < list.Count; i += size) yield return list.GetRange(i, Math.Min(size, list.Count - i));
    }

    // ------------------------------------------------------------ 搜索
    public List<JsonObject> SearchRaw(string query, int limit)
    {
        var node = PostForm("/api/cloudsearch/pc", new Dictionary<string, string>
        {
            ["s"] = query ?? "",
            ["type"] = "1",
            ["limit"] = Math.Clamp(limit, 1, 50).ToString(),
            ["offset"] = "0"
        });
        var code = Jsonx.Int(node, "code");
        if (code != 200 && code != 0) throw new ApiError("netease.Search", "cloudsearch/pc", code, node);
        var result = node["result"] as JsonObject ?? new JsonObject();
        var songs = Jsonx.Objects(result["songs"]).ToList();
        CheckAuthCode(node, "搜索");
        return songs;
    }

    // ------------------------------------------------------------ 播放地址
    /// <summary>按音质取播放地址；返回网易云 data 数组中的一个元素（无地址时 url 为空）。</summary>
    public JsonObject PlayUrl(long id, string level, string encodeType)
    {
        var node = PostForm("/api/song/enhance/player/url/v1", new Dictionary<string, string>
        {
            ["ids"] = $"[{id}]",
            ["level"] = level,
            ["encodeType"] = encodeType
        });
        var list = Jsonx.Objects(node["data"]).ToList();
        return list.Count > 0 ? list[0] : new JsonObject { ["id"] = id, ["code"] = Jsonx.Int(node, "code") };
    }
}

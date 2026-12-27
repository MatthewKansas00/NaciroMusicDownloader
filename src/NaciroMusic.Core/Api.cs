using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NaciroMusic.Core;

public static class ApiModules
{
    public const string UserPlaylists = "music.musicasset.PlaylistBaseRead";
    public const string GetPlaylistByUin = "GetPlaylistByUin";
    public const string Favorite = "music.musicasset.PlaylistDetailRead";
    public const string GetPlaylistDetail = "GetPlaylistDetail";
    public const string DissDetail = "music.srfDissInfo.DissInfo";
    public const string CgiGetDiss = "CgiGetDiss";
    public const string LegacyCreatedDiss = "https://c.y.qq.com/rsc/fcgi-bin/fcg_user_created_diss";
    public const int FavoriteDirId = 201;

    public static readonly Dictionary<string, string> SizeFields = new(StringComparer.Ordinal)
    {
        ["hires"] = "size_hires", ["flac"] = "size_flac", ["320"] = "size_320mp3",
        ["128"] = "size_128mp3", ["m4a"] = "size_96aac"
    };
}

public static class ApiParsers
{
    public static Playlist ParsePlaylist(JsonObject raw)
    {
        var dirId = Jsonx.Int(raw, "dirId", "dirid", "dir_id");
        var creatorNode = Jsonx.Get(raw, "creatorNick", "nick", "hostname", "creator", "nickname");
        var creatorName = creatorNode is JsonObject co
            ? Jsonx.Str(co, "nick", "name")
            : Jsonx.Str(raw, "creatorNick", "nick", "hostname", "creator", "nickname");
        return new Playlist
        {
            Id = Jsonx.Str(raw, "tid", "dissid", "dirId", "dirid", "id"),
            DirId = dirId,
            Name = Jsonx.Str(raw, "dirName", "title", "name", "dissname", "dirname"),
            TrackCount = Jsonx.Int(raw, "songNum", "songnum", "song_cnt", "songCount", "num", "total"),
            Creator = creatorName,
            Cover = Jsonx.Str(raw, "picUrl", "cover", "logo", "pic"),
            IsFavorite = dirId == ApiModules.FavoriteDirId,
            Special = dirId == ApiModules.FavoriteDirId,
            UpdatedAt = Jsonx.Str(raw, "updateTime", "modify_time", "updatetime")
        };
    }

    public static Track ParseTrack(JsonObject raw, int index)
    {
        var singers = new List<string>();
        foreach (var s in Jsonx.Objects(raw["singer"]))
        {
            var name = Jsonx.Str(s, "name");
            if (!string.IsNullOrEmpty(name)) singers.Add(name);
        }
        var file = raw["file"] as JsonObject ?? new JsonObject();
        var pay = raw["pay"] as JsonObject ?? new JsonObject();
        var album = raw["album"] as JsonObject;
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in ApiModules.SizeFields)
        {
            var n = Jsonx.Int(file, kv.Value);
            if (n > 0) sizes[kv.Key] = n;
        }
        var mid = Jsonx.Str(raw, "mid", "songmid", "songMid");
        var trySize = Jsonx.Int(file, "size_try");
        return new Track
        {
            Index = index,
            Name = Jsonx.Str(raw, "name", "title", "songname"),
            Singers = singers,
            Album = album == null ? Jsonx.Str(raw, "album") : Jsonx.Str(album, "name"),
            DurationMs = Jsonx.Int(raw, "interval", "duration") * 1000L,
            Mid = mid,
            SongId = Jsonx.Long(raw, "id", "songid", "songId"),
            MediaMid = Jsonx.Str(file, "media_mid"),
            Sizes = sizes,
            Vip = Jsonx.Int(pay, "pay_play") != 0 || Jsonx.Int(pay, "pay_month") != 0,
            Available = trySize == 0,
            Url = string.IsNullOrEmpty(mid) ? "" : $"https://y.qq.com/n/ryqq/songDetail/{mid}"
        };
    }

    public static Dictionary<string, string> ParseCookieString(string raw)
    {
        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (raw ?? "").Replace("\n", ";").Split(';'))
        {
            var s = part.Trim();
            var pos = s.IndexOf('=');
            if (pos <= 0) continue;
            var key = s[..pos].Trim();
            if (key.Length > 0) jar[key] = s[(pos + 1)..].Trim();
        }
        return jar;
    }

    public static string CookieUin(Dictionary<string, string> jar)
    {
        foreach (var key in new[] { "uin", "wxuin", "qqmusic_uin", "p_uin" })
        {
            if (!jar.TryGetValue(key, out var value)) continue;
            var s = value.Trim().TrimStart('o').TrimStart('0');
            if (s.Length >= 5 && s.All(char.IsDigit)) return s;
        }
        return "";
    }
}

/// <summary>把 musicu.fcg 的原始 JSON 收敛成领域模型。上层不碰模块名和字段名。</summary>
public sealed class QQMusicClient : IMusicClient
{
    private static readonly Regex NormalizeNameRe = new(@"[\s\-_·.,()\[\]【】]+", RegexOptions.Compiled);
    private static readonly HashSet<string> AudioExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".ogg", ".wav", ".aac", ".ape", ".wma", ".qmcflac", ".qmc0", ".qmc3"
    };

    private readonly DiskCache _cache;

    public Transport T { get; }
    public string Uin { get; }
    public string Platform => "qq";
    public HttpClient Http => T.Client;
    public bool UseCache { get; }
    /// <summary>最近一次 CgiGetDiss 应答里的 login_uin（不可靠，仅供提示）。</summary>
    public string LastLoginUin { get; private set; } = "0";

    public QQMusicClient(Transport transport, string uin = null, bool useCache = true, DiskCache cache = null)
    {
        T = transport;
        Uin = (uin ?? transport.Uin ?? "").TrimStart('0');
        if (string.IsNullOrEmpty(Uin)) Uin = "0";
        UseCache = useCache;
        _cache = cache ?? new DiskCache();
    }

    public static QQMusicClient FromCookies(Dictionary<string, string> cookies,
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
    {
        var jar = cookies ?? new Dictionary<string, string>();
        var uin = ApiParsers.CookieUin(jar);
        if (string.IsNullOrEmpty(uin)) throw new AuthError("cookie 里找不到 uin，无法确定账号");
        if (!jar.ContainsKey("qm_keyst") && !jar.ContainsKey("qqmusic_key"))
            throw new AuthError("cookie 里缺少 qm_keyst / qqmusic_key，登录态不完整");
        return new QQMusicClient(new Transport(jar, uin, rps, burst, timeout, retries), uin);
    }

    public static QQMusicClient FromCookies(string raw,
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
        => FromCookies(ApiParsers.ParseCookieString(raw), rps, burst, timeout, retries);

    public static QQMusicClient FromSession(JsonObject session,
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
        => FromCookies(AuthStore.CookiesOf(session), rps, burst, timeout, retries);

    public void Dispose() => T.Dispose();

    private static JsonObject Data(JsonObject node, string module, string method)
    {
        var code = Jsonx.Int(node, "code");
        var data = node["data"] as JsonObject ?? new JsonObject();
        if (code != 0 && data.Count == 0) throw new ApiError(module, method, code, node);
        return data;
    }

    private static Dictionary<string, object> TrackParam(Playlist pl, int begin, int page) => new()
    {
        ["disstid"] = pl.Id,
        // 原版 dirid 非 0 时是整数、为 0 时是空串；传数字字符串会被服务端判为 param error (-100008)
        ["dirid"] = pl.DirId == 0 ? (object)"" : pl.DirId,
        ["tag"] = 1,
        ["song_begin"] = begin,
        ["song_num"] = page,
        ["userinfo"] = 1,
        ["version"] = 8,
        ["sort"] = 2,
        ["onlysonglist"] = 0
    };

    public List<Playlist> Playlists(bool refresh = false)
    {
        var key = $"playlists:{Uin}";
        if (UseCache && !refresh && _cache.Get(key, Config.CacheTtlPlaylists) is JsonArray cached)
            return Jsonx.Objects(cached).Select(Playlist.FromJson).ToList();

        var page = Config.PlaylistPage;
        var found = new Dictionary<string, Playlist>(StringComparer.Ordinal);
        int sin = 0, total = 0, pages = 0;
        while (true)
        {
            var data = Data(T.Call(ApiModules.UserPlaylists, ApiModules.GetPlaylistByUin,
                new Dictionary<string, object> { ["uin"] = Uin, ["sin"] = sin, ["size"] = page }),
                ApiModules.UserPlaylists, ApiModules.GetPlaylistByUin);
            var rawItems = Jsonx.Objects(data["v_playlist"] ?? data["playlist"] ?? data["v_list"] ?? data["list"]).ToList();
            foreach (var raw in rawItems)
            {
                var pl = ApiParsers.ParsePlaylist(raw);
                if (!string.IsNullOrEmpty(pl.Name) || !string.IsNullOrEmpty(pl.Id))
                    found.TryAdd(string.IsNullOrEmpty(pl.Id) ? pl.Name : pl.Id, pl);
            }
            if (Jsonx.Int(data, "total") != 0) total = Jsonx.Int(data, "total");
            var got = rawItems.Count;
            sin += got;
            pages++;
            var finished = data["bFinish"] is JsonValue &&
                (Jsonx.Bool(data, "bFinish") || Jsonx.Str(data, "bFinish") == "1");
            if (got == 0 || finished || (total > 0 && sin >= total) || pages >= 50) break;
            if (got < page) page = got;   // 服务端把页压到 50：按实际值继续翻
        }

        if (!found.Values.Any(p => p.DirId == ApiModules.FavoriteDirId))
        {
            var fav = FetchFavorite();
            if (fav != null) found.TryAdd(string.IsNullOrEmpty(fav.Id) ? "favorite" : fav.Id, fav);
        }
        if (total > 0 && found.Count < total) ExtendFromLegacy(found, total);

        var result = found.Values.ToList();
        if (UseCache)
        {
            var arr = new JsonArray();
            foreach (var pl in result) arr.Add(pl.ToJson());
            _cache.Set(key, arr);
        }
        return result;
    }

    private Playlist FetchFavorite()
    {
        try
        {
            var node = T.Call(ApiModules.Favorite, ApiModules.GetPlaylistDetail,
                new Dictionary<string, object>
                {
                    ["uin"] = Uin, ["dirid"] = ApiModules.FavoriteDirId.ToString(), ["sin"] = 0, ["size"] = 1
                });
            var data = Data(node, ApiModules.Favorite, ApiModules.GetPlaylistDetail);
            if ((data["dirinfo"] ?? data["dirInfo"] ?? data["playlist"]) is JsonObject info)
            {
                var pl = ApiParsers.ParsePlaylist(info);
                pl.IsFavorite = pl.Special = true;
                if (pl.DirId == 0) pl.DirId = ApiModules.FavoriteDirId;
                if (string.IsNullOrEmpty(pl.Name)) pl.Name = "我喜欢";
                return pl;
            }
        }
        catch { }
        return null;
    }

    private int ExtendFromLegacy(Dictionary<string, Playlist> found, int target)
    {
        var added = 0;
        int sin = 0, guard = 0;
        const int page = 30;
        while (found.Count < target && guard++ < 40)
        {
            JsonObject d;
            try
            {
                d = T.GetJson(ApiModules.LegacyCreatedDiss, new Dictionary<string, object>
                {
                    ["hostuin"] = Uin, ["sin"] = sin, ["size"] = page,
                    ["format"] = "json", ["outCharset"] = "utf-8"
                });
            }
            catch (NetworkError) { break; }
            var list = Jsonx.Objects((d["data"] as JsonObject)?["disslist"]).ToList();
            foreach (var raw in list)
            {
                var tid = Jsonx.Str(raw, "tid", "dissid");
                if (string.IsNullOrEmpty(tid) || tid == "0" || found.ContainsKey(tid)) continue;
                found[tid] = new Playlist
                {
                    Id = tid,
                    Name = Jsonx.Str(raw, "diss_name", "dissname"),
                    TrackCount = Jsonx.Int(raw, "song_cnt", "songnum"),
                    Cover = Jsonx.Str(raw, "diss_cover"),
                    DirId = Jsonx.Int(raw, "dirid")
                };
                added++;
            }
            sin += list.Count;
            if (list.Count == 0) break;
        }
        return added;
    }

    private (int got, int total) Absorb(Playlist pl, JsonObject data, List<Track> bucket)
    {
        if (data.ContainsKey("login_uin"))
            LastLoginUin = Transport.NormUin(Jsonx.Str(data, "login_uin"));
        var dirinfo = data["dirinfo"] as JsonObject ?? new JsonObject();
        var total = Jsonx.Int(data, "total_song_num", "total");
        if (total == 0) total = Jsonx.Int(dirinfo, "songnum");
        if (pl.TrackCount == 0 && total > 0) pl.TrackCount = total;
        var songs = Jsonx.Objects(data["songlist"]).ToList();
        foreach (var raw in songs) bucket.Add(ApiParsers.ParseTrack(raw, bucket.Count + 1));
        return (songs.Count, total);
    }

    private string TrackKey(Playlist pl) => $"tracks:{Uin}:{pl.Id}:{pl.DirId}:v2";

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
        if (page <= 0) page = Config.PageSize;
        var hit = refresh ? null : CachedTracks(playlist);
        if (hit != null) return hit;
        var bucket = new List<Track>();
        int begin = 0, total = 0, pages = 0;
        while (pages < 200)
        {
            var data = Data(T.Call(ApiModules.DissDetail, ApiModules.CgiGetDiss, TrackParam(playlist, begin, page)),
                ApiModules.DissDetail, ApiModules.CgiGetDiss);
            pages++;
            var (got, t) = Absorb(playlist, data, bucket);
            total = t;
            begin += got;
            pages++;
            if (got == 0 || (total > 0 && begin >= total)) break;
            if (got < page) page = got;
        }
        StoreTracks(playlist, bucket);
        return bucket;
    }

    public Dictionary<string, List<Track>> TracksMany(IEnumerable<Playlist> playlists, bool refresh = false,
        int page = 0, int batchSize = 8)
    {
        if (page <= 0) page = Config.PageSize;
        var output = new Dictionary<string, List<Track>>(StringComparer.Ordinal);
        var pending = new List<Playlist>();
        foreach (var pl in playlists)
        {
            var hit = refresh ? null : CachedTracks(pl);
            var key = string.IsNullOrEmpty(pl.Id) ? pl.Name : pl.Id;
            if (hit != null) output[key] = hit;
            else pending.Add(pl);
        }
        while (pending.Count > 0)
        {
            var chunk = pending.Take(batchSize).ToList();
            pending = pending.Skip(batchSize).ToList();
            var nodes = T.CallMany(chunk.Select(pl =>
                (ApiModules.DissDetail, ApiModules.CgiGetDiss, TrackParam(pl, 0, page))).ToArray());
            for (var i = 0; i < chunk.Count; i++)
            {
                var pl = chunk[i];
                var key = string.IsNullOrEmpty(pl.Id) ? pl.Name : pl.Id;
                var bucket = new List<Track>();
                int got, total;
                try
                {
                    var data = Data(nodes[i], ApiModules.DissDetail, ApiModules.CgiGetDiss);
                    (got, total) = Absorb(pl, data, bucket);
                }
                catch (ApiError) { output[key] = new List<Track>(); continue; }
                var begin = got;
                while (got > 0 && got >= page && (total == 0 || begin < total))
                {
                    try
                    {
                        var next = Data(T.Call(ApiModules.DissDetail, ApiModules.CgiGetDiss, TrackParam(pl, begin, page)),
                            ApiModules.DissDetail, ApiModules.CgiGetDiss);
                        (got, _) = Absorb(pl, next, bucket);
                        begin += got;
                    }
                    catch (ApiError) { break; }
                }
                StoreTracks(pl, bucket);
                output[key] = bucket;
            }
        }
        return output;
    }

    public Playlist Resolve(object selector, List<Playlist> playlists = null)
    {
        var pls = playlists ?? Playlists();
        if (pls.Count == 0) throw new NotFound("账号下没有任何歌单");
        var sel = (selector?.ToString() ?? "").Trim();
        if (sel.Length > 0 && sel.All(char.IsDigit))
        {
            var n = int.Parse(sel);
            if (n >= 1 && n <= pls.Count) return pls[n - 1];
            var idHit = pls.FirstOrDefault(p => p.Id == sel);
            if (idHit != null) return idHit;
        }
        var exact = pls.Where(p => p.Name == sel).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) throw new NotFound($"'{sel}' 精确匹配到 {exact.Count} 个歌单，请用序号或 id 指定");
        var low = sel.ToLowerInvariant();
        var fuzzy = pls.Where(p => p.Name.ToLowerInvariant().Contains(low)).ToList();
        if (fuzzy.Count == 1) return fuzzy[0];
        if (fuzzy.Count == 0)
            throw new NotFound($"没找到 '{sel}'。可用歌单: {string.Join("、", pls.Take(8).Select(p => p.Name))} …");
        throw new NotFound($"'{sel}' 匹配到 {fuzzy.Count} 个歌单，请更具体: " +
                           string.Join("、", fuzzy.Take(6).Select(p => p.Name)));
    }

    public JsonObject UserInfo()
    {
        try
        {
            var node = T.Call("music.UserInfo.userInfoServer", "GetLoginUserInfo",
                new Dictionary<string, object> { ["uin"] = Uin });
            var data = node["data"] as JsonObject ?? new JsonObject();
            var info = data["info"] as JsonObject ?? new JsonObject();
            // 头像字段是 logo（实测 GetLoginUserInfo 返回 info.logo），保留若干历史别名兜底。
            var avatar = Jsonx.Str(info, "logo", "headurl", "head_img", "headimg", "headUrl", "avatar", "head");
            return new JsonObject
            {
                ["nick"] = Jsonx.Str(info, "nick"),
                ["avatar"] = avatar,
                ["err"] = Jsonx.Str(data, "errMsg")
            };
        }
        catch (ApiError) { return new JsonObject(); }
        catch (NetworkError) { return new JsonObject(); }
    }

    public JsonObject WhoAmI()
    {
        var info = new JsonObject { ["uin"] = Uin, ["ok"] = false };
        List<Playlist> pls;
        try { pls = Playlists(true); }
        catch (ApiError e) { info["error"] = e.Message; info["inner_code"] = e.InnerCode; return info; }
        info["playlist_total"] = pls.Count;
        var probe = pls.FirstOrDefault(p => p.TrackCount > 0) ?? pls.FirstOrDefault();
        if (probe == null) { info["error"] = "账号下没有任何歌单，无法确认登录态"; return info; }
        JsonObject node;
        try { node = T.Call(ApiModules.DissDetail, ApiModules.CgiGetDiss, TrackParam(probe, 0, 1)); }
        catch (ApiError e) { info["error"] = e.Message; info["inner_code"] = e.InnerCode; return info; }
        var data = node["data"] as JsonObject ?? new JsonObject();
        var loginUin = Transport.NormUin(Jsonx.Str(data, "login_uin"));
        info["login_uin"] = loginUin;
        if (string.IsNullOrEmpty(loginUin) || loginUin == "0")
        {
            var me = UserInfo();
            if (!string.IsNullOrEmpty(Jsonx.Str(me, "nick")))
            {
                info["ok"] = true; info["login_uin"] = Uin;
                info["nick"] = Jsonx.Str(me, "nick"); info["verified_by"] = "userinfo";
                return info;
            }
            info["error"] = "服务端认为当前是未登录状态，凭证无效或已过期";
            return info;
        }
        if (loginUin != Uin)
        {
            info["error"] = $"登录态属于 uin={loginUin}，与本地记录的 {Uin} 不一致";
            return info;
        }
        info["ok"] = true;
        return info;
    }

    public int EnrichLocalPaths(IEnumerable<Track> tracks, IEnumerable<string> musicDirs)
    {
        var index = BuildLocalIndex(musicDirs);
        if (index.Count == 0) return 0;
        var hit = 0;
        foreach (var tr in tracks)
        {
            if (!string.IsNullOrEmpty(tr.LocalPath)) continue;
            foreach (var candidate in new[] { $"{tr.Artist} - {tr.Name}", $"{tr.Name} - {tr.Artist}", tr.Name })
                if (index.TryGetValue(NormName(candidate), out var path))
                {
                    tr.LocalPath = path; hit++; break;
                }
        }
        return hit;
    }

    private static string NormName(string name)
        => NormalizeNameRe.Replace(Path.GetFileNameWithoutExtension(name ?? "").ToLowerInvariant(), "");

    private static Dictionary<string, string> BuildLocalIndex(IEnumerable<string> dirs)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var root in dirs ?? Array.Empty<string>())
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (!AudioExt.Contains(Path.GetExtension(file))) continue;
                    index.TryAdd(NormName(Path.GetFileName(file)), file);
                }
            }
            catch { }
        }
        return index;
    }
}

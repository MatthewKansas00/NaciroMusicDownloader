using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 登录态自动续期。
///
/// QQ 音乐的 musickey（qm_keyst / qqmusic_key）只签发 3 天（应答里的 keyExpiresIn=259200）。
/// 过期后歌单、搜索照样能用，只有取播放地址才被当成未登录，表现成「有 VIP 也下不了」。
/// 但账号的刷新令牌还在时，可以把快过期的 musickey 换成新的：
///   QQ 账号：POST https://u6.y.qq.com/cgi-bin/musics.fcg?sign=zzc_sign(body)
///            {"req1":{"module":"QQConnectLogin.LoginServer","method":"QQLogin",
///                     "param":{expired_in, musicid, musickey, openid, access_token, refresh_token, refresh_key}}}
///   微信账号：POST https://u.y.qq.com/cgi-bin/musics.fcg?sign=... 的
///            music.login.LoginServer/Login（loginMode=2）。
/// 每次续期拿到的新 musickey 又是 3 天，同时 access_token 的到期时间顺延到 90 天后，
/// 所以在到期前反复续期即可一直不用重新扫码；只有刷新令牌本身也失效（约 90 天以上没用过）才要重新登录。
///
/// 接口地址、参数与 zzc_sign 签名算法与开源实现（QQMusicApi、lx-music-api-server）对齐。
/// </summary>
public static class SessionRefresh
{
    /// <summary>musickey 默认有效期（秒）：3 天。应答里有 keyExpiresIn 时以应答为准。</summary>
    public const int DefaultKeyTtl = 259200;
    /// <summary>距到期不足这么多久就提前续期（24 小时）。</summary>
    public const int RefreshMarginSec = 24 * 3600;
    /// <summary>expired_in 传 90 天，和开源实现一致。</summary>
    private const int ExpiredInSec = 90 * 24 * 3600;

    private const string QqRefreshUrl = "https://u6.y.qq.com/cgi-bin/musics.fcg";
    private const string WxRefreshUrl = "https://u.y.qq.com/cgi-bin/musics.fcg";

    // cookie 别名：前三组对应「浏览器收割的 psrf_*」和「扫码/接口直存的原始字段名」两种格式
    private static readonly string[] OpenIdKeys = { "psrf_qqopenid", "openid", "wxopenid" };
    private static readonly string[] AccessTokenKeys = { "psrf_qqaccess_token", "access_token", "wxaccess_token" };
    private static readonly string[] RefreshTokenKeys = { "psrf_qqrefresh_token", "refresh_token", "wxrefresh_token" };
    private static readonly string[] UnionIdKeys = { "psrf_qqunionid", "unionid", "wxunionid" };
    private static readonly string[] RefreshKeyKeys = { "refresh_key" };

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    { Timeout = TimeSpan.FromSeconds(Config.DefaultTimeout) };

    // ------------------------------------------------------------------ 判断
    /// <summary>当前 musickey：qm_keyst 优先，其次 qqmusic_key。</summary>
    public static string KeyOf(Dictionary<string, string> jar) => First(jar, "qm_keyst", "qqmusic_key");

    public static long KeyCreatedAt(Dictionary<string, string> jar)
        => ReadLong(jar, "psrf_musickey_createtime", "musickeyCreateTime", "musickey_create_time");

    public static long KeyTtl(Dictionary<string, string> jar)
    {
        var ttl = ReadLong(jar, "keyExpiresIn", "key_expires_in");
        return ttl > 0 ? ttl : DefaultKeyTtl;
    }

    /// <summary>凭证是否已过期或快到到期（按本地记录的签发时间 + 有效期判断，不发网络请求）。</summary>
    public static bool NeedsRefresh(Dictionary<string, string> jar)
    {
        if (jar == null || jar.Count == 0) return false;
        if (string.IsNullOrEmpty(KeyOf(jar))) return false;
        var created = KeyCreatedAt(jar);
        if (created <= 0)
            // 不知道签发时间（例如手动粘贴的 cookie）：只有带刷新令牌时才值得试一次
            return !string.IsNullOrEmpty(First(jar, RefreshTokenKeys)) || !string.IsNullOrEmpty(First(jar, AccessTokenKeys));
        var ttl = KeyTtl(jar);
        var margin = Math.Min(RefreshMarginSec, ttl / 3);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return now >= created + ttl - margin;
    }

    // ------------------------------------------------------------------ 续期入口
    /// <summary>
    /// 给当前客户端续期一次：成功后把新 cookie 写进内存里的 Transport，并写回 session.bin 与账号库。
    /// 失败返回 false 并给出原因（不影响继续使用旧凭证，直到真正过期）。
    /// </summary>
    public static bool TryRefresh(QQMusicClient client, out string error)
    {
        error = "";
        if (client == null) { error = "还没有登录"; return false; }
        var jar = client.T.CookieSnapshot();
        var fresh = RequestRefresh(jar, client.Uin, out error);
        if (fresh == null) return false;
        client.T.UpdateCookies(fresh);

        // 写盘前确认 session.bin 仍属于同一账号：切号瞬间别把新账号的凭证覆盖成旧账号的
        try
        {
            var current = AuthStore.Load();
            var curUin = current == null ? "" : Jsonx.Str(current, "uin");
            if (string.Equals(curUin, client.Uin, StringComparison.Ordinal))
            {
                var source = Jsonx.Str(current, "source");
                AuthStore.Save(fresh, curUin, string.IsNullOrEmpty(source) ? "refresh" : source);
            }
        }
        catch { /* 写盘失败不影响本次内存里的新凭证 */ }
        return true;
    }

    /// <summary>发一次续期请求，成功返回合并后的新 cookie 字典（不落盘）。</summary>
    private static Dictionary<string, string> RequestRefresh(Dictionary<string, string> jar, string uin, out string error)
    {
        error = "";
        var key = KeyOf(jar);
        if (string.IsNullOrEmpty(key)) { error = "本地没有 musickey"; return null; }
        if (string.IsNullOrEmpty(uin)) uin = ApiParsers.CookieUin(jar);
        if (string.IsNullOrEmpty(uin) || !uin.All(char.IsDigit)) { error = "uin 无效，无法续期"; return null; }

        var kind = KindOf(jar, key);
        JsonObject payload;
        string url;
        if (kind == "qq")
        {
            var param = new JsonObject
            {
                ["expired_in"] = ExpiredInSec,
                ["musicid"] = long.Parse(uin, CultureInfo.InvariantCulture),
                ["musickey"] = key
            };
            AddIf(param, "openid", First(jar, OpenIdKeys));
            AddIf(param, "access_token", First(jar, AccessTokenKeys));
            AddIf(param, "refresh_token", First(jar, RefreshTokenKeys));
            AddIf(param, "refresh_key", First(jar, RefreshKeyKeys));
            payload = new JsonObject
            {
                ["req1"] = new JsonObject
                {
                    ["module"] = "QQConnectLogin.LoginServer",
                    ["method"] = "QQLogin",
                    ["param"] = param
                }
            };
            url = QqRefreshUrl;
        }
        else if (kind == "wx")
        {
            var param = new JsonObject
            {
                ["code"] = "",
                ["openid"] = First(jar, OpenIdKeys),
                ["refresh_token"] = First(jar, RefreshTokenKeys),
                ["str_musicid"] = uin,
                ["musickey"] = key,
                ["unionid"] = First(jar, UnionIdKeys),
                ["refresh_key"] = First(jar, RefreshKeyKeys),
                ["loginMode"] = 2
            };
            payload = new JsonObject
            {
                ["comm"] = new JsonObject
                {
                    ["fPersonality"] = "0", ["tmeLoginType"] = "1", ["tmeLoginMethod"] = "1",
                    ["qq"] = "", ["authst"] = "", ["ct"] = "11", ["cv"] = "12080008",
                    ["v"] = "12080008", ["tmeAppID"] = "qqmusic"
                },
                ["req1"] = new JsonObject
                {
                    ["module"] = "music.login.LoginServer", ["method"] = "Login", ["param"] = param
                }
            };
            url = WxRefreshUrl;
        }
        else
        {
            var param = new JsonObject
            {
                ["openid"] = First(jar, OpenIdKeys),
                ["access_token"] = First(jar, AccessTokenKeys),
                ["refresh_token"] = First(jar, RefreshTokenKeys),
                ["expired_in"] = 0,
                ["str_musicid"] = uin,
                ["musicid"] = long.Parse(uin, CultureInfo.InvariantCulture),
                ["musickey"] = key,
                ["unionid"] = First(jar, UnionIdKeys),
                ["refresh_key"] = First(jar, RefreshKeyKeys),
                ["loginMode"] = 2
            };
            var loginType = First(jar, "tmeLoginType");
            payload = new JsonObject
            {
                ["comm"] = new JsonObject
                {
                    ["ct"] = "11", ["cv"] = "12080008", ["v"] = "12080008",
                    ["tmeAppID"] = "qqmusic", ["tmeLoginType"] = string.IsNullOrEmpty(loginType) ? "0" : loginType
                },
                ["req1"] = new JsonObject
                {
                    ["module"] = "music.login.LoginServer", ["method"] = "Login", ["param"] = param
                }
            };
            url = WxRefreshUrl;
        }

        // 签名算的就是实际发出去的这串 JSON，所以用紧凑输出（Jsonx.Stringify 默认无空格）
        var body = Jsonx.Stringify(payload);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url + "?sign=" + ZzcSign(body));
            req.Headers.TryAddWithoutValidation("User-Agent", Config.UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
            var cookie = string.Join("; ", jar.Where(kv => !string.IsNullOrWhiteSpace(kv.Key)).Select(kv => $"{kv.Key}={kv.Value}"));
            if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Content = new StringContent(body, new UTF8Encoding(false), "application/json");
            using var resp = Http.SendAsync(req).GetAwaiter().GetResult();
            var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if ((int)resp.StatusCode != 200)
            {
                error = $"续期失败（HTTP {(int)resp.StatusCode}）";
                return null;
            }
            var parsed = Jsonx.Parse(text);
            var req1 = parsed["req1"] as JsonObject ?? parsed["req_1"] as JsonObject ?? new JsonObject();
            var data = req1["data"] as JsonObject ?? new JsonObject();
            var newKey = Jsonx.Str(data, "musickey", "music_key", "qm_keyst");
            if (Jsonx.Int(req1, "code") != 0 || string.IsNullOrEmpty(newKey))
            {
                var code = Jsonx.Int(req1, "code");
                var msg = (Jsonx.Str(req1, "msg", "message") + " " + Jsonx.Str(data, "errMsg")).Trim();
                error = $"续期被拒（code {code}）{msg}".Trim();
                return null;
            }
            return Merge(jar, data, newKey);
        }
        catch (Exception exc)
        {
            error = $"续期失败：{exc.Message}";
            return null;
        }
    }

    /// <summary>把续期应答合并回 cookie 字典：新 musickey、签发时间 / 有效期、顺延后的令牌与到期时间。</summary>
    private static Dictionary<string, string> Merge(Dictionary<string, string> jar, JsonObject data, string newKey)
    {
        var fresh = new Dictionary<string, string>(jar, StringComparer.Ordinal);
        fresh["qm_keyst"] = newKey;
        fresh["qqmusic_key"] = newKey;

        var created = Jsonx.Long(data, "musickeyCreateTime", "musickey_create_time");
        if (created <= 0) created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SetAliased(fresh, new[] { "psrf_musickey_createtime", "musickeyCreateTime", "musickey_create_time" },
            created.ToString(CultureInfo.InvariantCulture));

        var ttl = Jsonx.Long(data, "keyExpiresIn", "key_expires_in");
        SetAliased(fresh, new[] { "keyExpiresIn", "key_expires_in" },
            (ttl > 0 ? ttl : DefaultKeyTtl).ToString(CultureInfo.InvariantCulture));

        var expiredAt = Jsonx.Long(data, "expired_at", "expiredAt");
        if (expiredAt > 0)
            SetAliased(fresh, new[] { "psrf_access_token_expiresAt", "expired_at" },
                expiredAt.ToString(CultureInfo.InvariantCulture));

        SetAliased(fresh, OpenIdKeys, Jsonx.Str(data, "openid"));
        SetAliased(fresh, AccessTokenKeys, Jsonx.Str(data, "access_token", "accessToken"));
        SetAliased(fresh, RefreshTokenKeys, Jsonx.Str(data, "refresh_token", "refreshToken"));
        SetAliased(fresh, RefreshKeyKeys, Jsonx.Str(data, "refresh_key", "refreshKey"));
        SetAliased(fresh, UnionIdKeys, Jsonx.Str(data, "unionid", "unionId"));

        var musicid = Jsonx.Str(data, "musicid", "str_musicid");
        var norm = musicid.Trim().TrimStart('o').TrimStart('0');
        if (norm.Length >= 5 && norm.All(char.IsDigit)) fresh["uin"] = norm;
        return fresh;
    }

    // ------------------------------------------------------------------ 小工具
    private static string KindOf(Dictionary<string, string> jar, string key)
    {
        // 微信 key 以 W_X 开头，QQ key 以 Q_H_L 开头；都没有时看 tmeLoginType（2=QQ，1=微信）。
        // 注意不要用 cookie 里的 login_type：那是 y.qq.com 的枚举（1=QQ、2=微信），含义正好反着。
        if (key.StartsWith("W_X", StringComparison.Ordinal)) return "wx";
        if (key.StartsWith("Q_H_L", StringComparison.Ordinal)) return "qq";
        var tme = First(jar, "tmeLoginType");
        if (tme == "1") return "wx";
        if (tme == "2") return "qq";
        return "other";
    }

    private static void AddIf(JsonObject obj, string key, string value)
    {
        if (!string.IsNullOrEmpty(value)) obj[key] = value;
    }

    private static string First(Dictionary<string, string> jar, params string[] keys)
    {
        if (jar == null) return "";
        foreach (var k in keys)
            if (jar.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    private static long ReadLong(Dictionary<string, string> jar, params string[] keys)
    {
        var s = First(jar, keys);
        if (s.Length > 0 && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        return 0;
    }

    /// <summary>写语义字段：jar 里已存在的别名都更新；一个都没有时写到首个（规范 psrf_* 名）。</summary>
    private static void SetAliased(Dictionary<string, string> jar, string[] aliases, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var wrote = false;
        foreach (var k in aliases)
        {
            if (!jar.ContainsKey(k)) continue;
            jar[k] = value;
            wrote = true;
        }
        if (!wrote) jar[aliases[0]] = value;
    }

    // ------------------------------------------------------------------ zzc_sign
    private static readonly byte[] SignObfuscate =
        { 212, 45, 80, 68, 195, 163, 163, 203, 157, 220, 254, 91, 204, 79, 104, 6 };
    private const string SignB64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=";

    /// <summary>musics.fcg 的 sign 参数（zzb 签名）：MD5 → 头尾各取 8 位 → 字节异或 → 截断 base64 → 去掉 \ / +。</summary>
    internal static string ZzcSign(string paramsText)
    {
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(paramsText))).ToUpperInvariant();
        var head = string.Concat(new[] { 21, 4, 9, 26, 16, 20, 27, 30 }.Select(p => hash[p]));
        var tail = string.Concat(new[] { 18, 11, 3, 2, 1, 7, 6, 25 }.Select(p => hash[p]));
        var bytes = new byte[16];
        for (var i = 0; i < 16; i++)
            bytes[i] = (byte)(Convert.ToInt32(hash.Substring(i * 2, 2), 16) ^ SignObfuscate[i]);
        var mid = new StringBuilder();
        for (var i = 0; i < bytes.Length; i += 3)
        {
            var a = bytes[i];
            if (i < bytes.Length - 2)
            {
                var b = bytes[i + 1];
                var c = bytes[i + 2];
                mid.Append(SignB64[a >> 2]).Append(SignB64[((a & 3) << 4) | (b >> 4)])
                   .Append(SignB64[((b & 15) << 2) | (c >> 6)]).Append(SignB64[c & 63]);
            }
            else
            {
                mid.Append(SignB64[a >> 2]).Append(SignB64[(a & 3) << 4]);
            }
        }
        return ("zzb" + head + mid + tail).ToLowerInvariant().Replace("\\", "").Replace("/", "").Replace("+", "");
    }
}

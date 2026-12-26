using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NaciroMusic.Core;

public enum QrLoginState { Waiting, Scanned, Expired, Success, Failed }

/// <summary>
/// QQ 音乐网页扫码登录（不经过浏览器）：
/// 1) <c>ptqrshow</c> 拿二维码 PNG + qrsig；
/// 2) <c>ptqrlogin</c> 用 hash33(qrsig) 轮询扫码状态；
/// 3) 成功后跟随跳转收集 QQ 网页 cookie（uin/skey/p_skey…）；
/// 4) <c>graph.qq.com/oauth2.0/authorize</c> 换 code；
/// 5) <c>musicu.fcg</c> 的 <c>QQConnectLogin.LoginServer/QQLogin</c> 用 code 换 musickey，
///    并别名成 qqmusic_key / qm_keyst。
/// 这几步都是 QQ 互联网页登录的公开接口，协议可能变；失败时仍可退回浏览器登录或粘贴 Cookie。
/// 返回的 cookie 字典就是最终会话（与浏览器登录收割的格式一致，可直接喂给 <see cref="AuthStore"/>）。
/// </summary>
public sealed class QrLoginSession : IQrLoginSession
{
    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";

    private const string QrShowUrl = "https://ssl.ptlogin2.qq.com/ptqrshow";
    private const string QrCheckUrl = "https://ssl.ptlogin2.qq.com/ptqrlogin";
    private const string XLoginUrl = "https://xui.ptlogin2.qq.com/cgi-bin/xlogin";
    private const string OAuthUrl = "https://graph.qq.com/oauth2.0/authorize";
    private const string OAuthRedirect = "https://y.qq.com/portal/wx_redirect.html?login_type=1&surl=https://y.qq.com/";
    private const string LoginJump = "https://graph.qq.com/oauth2.0/login_jump";

    private static readonly string[] QQLoginEndpoints =
    {
        "https://u.y.qq.com/cgi-bin/musicu.fcg",
        "https://szu.y.qq.com/cgi-bin/musicu.fcg",
        "https://shu.y.qq.com/cgi-bin/musicu.fcg"
    };

    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _jar = new(StringComparer.Ordinal);
    private string _qrsig = "";
    private string _loginSig = "";

    /// <summary>二维码 PNG 原始字节（111×111 灰度图）。</summary>
    public byte[] QrPng { get; private set; } = Array.Empty<byte>();

    public QrLoginState State { get; private set; } = QrLoginState.Waiting;
    public string Message { get; private set; } = "";
    public string Hint => "请用手机 QQ 扫描二维码";

    private QrLoginSession()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,       // 手动跟跳转，逐跳收 Set-Cookie
            UseCookies = false,              // cookie 自己管：跨域平铺，和浏览器登录收割的口径一致
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>拿一张新二维码。失败抛 <see cref="AuthError"/>。</summary>
    public static QrLoginSession Create()
    {
        var session = new QrLoginSession();
        try { session.OpenQr(); return session; }
        catch (AuthError) { session.Dispose(); throw; }
        catch (Exception exc)
        {
            session.Dispose();
            throw new AuthError($"获取登录二维码失败：{exc.Message}", exc);
        }
    }

    private void OpenQr()
    {
        // 真浏览器先开登录框页拿 pt_login_sig；拿不到也继续（不是必需）
        try
        {
            var q = new Dictionary<string, string>
            {
                ["appid"] = "716027609", ["daid"] = "383", ["style"] = "33",
                ["login_text"] = "授权并登录", ["hide_title_bar"] = "1", ["hide_border"] = "1",
                ["target"] = "self", ["s_url"] = LoginJump, ["pt_3rd_aid"] = "100497308"
            };
            using var _ = Send(HttpMethod.Get, XLoginUrl + "?" + Query(q), referer: null);
        }
        catch { /* 忽略：后面的 ptqrshow 不依赖它 */ }

        var rand = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1e12)
            .ToString("F17", CultureInfo.InvariantCulture);
        var p = new Dictionary<string, string>
        {
            ["appid"] = "716027609", ["e"] = "2", ["l"] = "M", ["s"] = "3", ["d"] = "72", ["v"] = "4",
            ["t"] = rand, ["daid"] = "383", ["pt_3rd_aid"] = "100497308"
        };
        using var resp = Send(HttpMethod.Get, QrShowUrl + "?" + Query(p), referer: "https://y.qq.com/");
        var bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if ((int)resp.StatusCode != 200 || bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != (byte)'P')
            throw new AuthError($"获取登录二维码失败（HTTP {(int)resp.StatusCode}）");
        var sig = Get("qrsig");
        if (string.IsNullOrEmpty(sig)) throw new AuthError("获取登录二维码失败：响应里没有 qrsig");
        QrPng = bytes;
        _qrsig = sig;
        _loginSig = Get("pt_login_sig");
    }

    /// <summary>轮询一次。扫码成功时会在这一个调用里完成换取 musickey 的全部步骤。</summary>
    public QrLoginState Poll()
    {
        if (State is QrLoginState.Success or QrLoginState.Expired or QrLoginState.Failed) return State;
        var p = new Dictionary<string, string>
        {
            ["u1"] = LoginJump,
            ["ptqrtoken"] = Hash33(_qrsig).ToString(CultureInfo.InvariantCulture),
            ["ptredirect"] = "100", ["h"] = "1", ["t"] = "1", ["g"] = "1", ["from_ui"] = "1",
            ["ptlang"] = "2052",
            ["action"] = "0-0-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["js_ver"] = "21072115", ["js_type"] = "1", ["login_sig"] = _loginSig,
            ["pt_uistyle"] = "40", ["aid"] = "716027609", ["daid"] = "383",
            ["pt_3rd_aid"] = "100497308", ["has_onekey"] = "1", ["pttype"] = "1",
            ["service"] = "ptqrlogin", ["nodirect"] = "0"
        };
        string text;
        try
        {
            using var resp = Send(HttpMethod.Get, QrCheckUrl + "?" + Query(p), referer: "https://xui.ptlogin2.qq.com/");
            if ((int)resp.StatusCode == 403)
                throw new AuthError("扫码状态查询被拒绝（HTTP 403，当前网络环境可能无法使用 QQ 扫码）");
            if ((int)resp.StatusCode != 200)
                throw new AuthError($"扫码状态查询失败（HTTP {(int)resp.StatusCode}）");
            text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        catch (AuthError) { throw; }
        catch (Exception exc) { throw new AuthError($"扫码状态查询失败：{exc.Message}", exc); }

        // ptuiCB('66','0','','0','二维码未失效。','')  → 取引号里的字段
        var fields = Regex.Matches(text, "'([^']*)'").Select(m => m.Groups[1].Value).ToList();
        var code = fields.Count > 0 ? fields[0] : "";
        var url = fields.Count > 2 ? fields[2] : "";
        var msg = fields.Count > 4 ? fields[4] : "";
        switch (code)
        {
            case "66":
                State = QrLoginState.Waiting;
                Message = "请用手机 QQ 扫描二维码";
                return State;
            case "67":
                State = QrLoginState.Scanned;
                Message = "已扫描，请在手机上确认登录";
                return State;
            case "65":
                State = QrLoginState.Expired;
                Message = "二维码已过期，请点击刷新";
                return State;
            case "0":
                Complete(url);
                State = QrLoginState.Success;
                Message = string.IsNullOrEmpty(msg) ? "登录成功" : msg;
                return State;
            default:
                State = QrLoginState.Failed;
                Message = string.IsNullOrEmpty(msg) ? $"扫码登录失败（{code}）" : msg;
                return State;
        }
    }

    /// <summary>扫码成功后的三步：收齐网页 cookie → OAuth 换 code → QQLogin 换 musickey。</summary>
    private void Complete(string redirectUrl)
    {
        // 1) 跟随 ptqrlogin 给的重定向链（最多 8 跳），逐跳收 Set-Cookie
        var current = redirectUrl;
        for (var i = 0; i < 8 && !string.IsNullOrEmpty(current); i++)
        {
            using var resp = Send(HttpMethod.Get, current, referer: "https://y.qq.com/");
            var next = LocationOf(resp, current);
            if (string.IsNullOrEmpty(next)) break;
            current = next;
        }

        // 2) graph.qq.com OAuth authorize（表单 POST，手动看 Location 里的 code）
        var gtkSource = First("p_skey", "skey", "qqmusic_key", "p_lskey", "lskey", "qm_keyst");
        var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("response_type", "code"),
            new KeyValuePair<string, string>("client_id", "100497308"),
            new KeyValuePair<string, string>("redirect_uri", OAuthRedirect),
            new KeyValuePair<string, string>("scope", "all"),
            new KeyValuePair<string, string>("state", "state"),
            new KeyValuePair<string, string>("switch", ""),
            new KeyValuePair<string, string>("from_ptlogin", "1"),
            new KeyValuePair<string, string>("src", "1"),
            new KeyValuePair<string, string>("update_auth", "1"),
            new KeyValuePair<string, string>("openapi", "80901010_1030"),
            new KeyValuePair<string, string>("g_tk", Gtk(gtkSource).ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("auth_time", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("ui", "DFEC5395-9E69-4D3E-96A6-300BB770874D")
        });
        string location;
        using (var resp = Send(HttpMethod.Post, OAuthUrl, referer: "https://xui.ptlogin2.qq.com/", content: form))
            location = LocationOf(resp, OAuthUrl) ?? "";

        var code = "";
        var m = Regex.Match(location, "[?&]code=([^&#]+)");
        if (!m.Success) m = Regex.Match(location, "code%3D([^&%]+)", RegexOptions.IgnoreCase);
        if (m.Success) code = Uri.UnescapeDataString(m.Groups[1].Value);
        if (string.IsNullOrEmpty(code))
        {
            // 已经直接拿到网页登录态的话（部分账号授权页会直接种 qm_keyst）就不用再换
            if (!string.IsNullOrEmpty(Get("qm_keyst")) && !string.IsNullOrEmpty(Get("uin"))) { Normalize(); return; }
            throw new AuthError("扫码成功，但换取 QQ 音乐授权码失败，请改用浏览器登录或粘贴 Cookie");
        }

        // 3) musicu.fcg 的 QQConnectLogin.LoginServer/QQLogin 用 code 换 musickey
        var payload = Jsonx.Stringify(new JsonObject
        {
            ["comm"] = new JsonObject { ["g_tk"] = 5381, ["platform"] = "yqq", ["ct"] = 24, ["cv"] = 0 },
            ["req"] = new JsonObject
            {
                ["module"] = "QQConnectLogin.LoginServer",
                ["method"] = "QQLogin",
                ["param"] = new JsonObject { ["code"] = code }
            }
        });
        var lastErr = "";
        foreach (var endpoint in QQLoginEndpoints)
        {
            try
            {
                using var resp = Send(HttpMethod.Post, endpoint, referer: OAuthRedirect, origin: "https://y.qq.com",
                    content: new StringContent(payload, Encoding.UTF8, "application/x-www-form-urlencoded"),
                    accept: "*/*", fillOnly: true);
                var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if ((int)resp.StatusCode != 200)
                {
                    lastErr = $"QQLogin HTTP {(int)resp.StatusCode}";
                    continue;
                }
                var parsed = Jsonx.Parse(text);
                var req = parsed["req"] as JsonObject;
                if (Jsonx.Int(parsed, "code") != 0 || (req != null && Jsonx.Int(req, "code") != 0))
                {
                    var why = req != null ? Jsonx.Str(req, "message", "msg") : "";
                    lastErr = $"QQLogin {Jsonx.Int(parsed, "code")}/{Jsonx.Int(req ?? new JsonObject(), "code")} {why}".Trim();
                    continue;
                }
                ApplyLoginData(req?["data"] as JsonObject ?? new JsonObject());
                Normalize();
                return;
            }
            catch (Exception exc)
            {
                lastErr = exc.Message;
            }
        }
        throw new AuthError($"扫码成功，但换取 QQ 音乐凭证失败：{lastErr}");
    }

    private void ApplyLoginData(JsonObject data)
    {
        var musicId = Jsonx.Str(data, "musicid", "musicId", "userid", "user_id", "uin");
        var musicKey = Jsonx.Str(data, "musickey", "music_key", "qqmusic_key", "qm_keyst", "strMusicKey");
        var refreshKey = Jsonx.Str(data, "refresh_key", "refreshKey");
        var refreshToken = Jsonx.Str(data, "refresh_token", "refreshToken");
        var openId = Jsonx.Str(data, "openid", "openId", "wxopenid", "strOpenid");
        var unionId = Jsonx.Str(data, "unionid", "unionId", "wxunionid", "strUnionid");
        var accessToken = Jsonx.Str(data, "access_token", "accessToken", "wxaccess_token");
        var encUin = Jsonx.Str(data, "encrypt_uin", "encryptUin", "encuin", "euin", "str_encrypt_uin");

        if (!string.IsNullOrEmpty(musicId)) Set("musicid", musicId);
        if (!string.IsNullOrEmpty(musicKey))
        {
            Set("musickey", musicKey);
            Set("qqmusic_key", musicKey);
            Set("qm_keyst", musicKey);
        }
        if (!string.IsNullOrEmpty(refreshKey)) Set("refresh_key", refreshKey);
        if (!string.IsNullOrEmpty(refreshToken)) Set("refresh_token", refreshToken);
        if (!string.IsNullOrEmpty(openId)) { Set("openid", openId); Set("wxopenid", openId); }
        if (!string.IsNullOrEmpty(unionId)) { Set("unionid", unionId); Set("wxunionid", unionId); }
        if (!string.IsNullOrEmpty(accessToken)) Set("wxaccess_token", accessToken);
        if (!string.IsNullOrEmpty(encUin)) { Set("encrypt_uin", encUin); Set("euin", encUin); }

        // 记下 musickey 的签发时间 / 有效期 / 令牌到期时间：有了它们才能判断何时该自动续期（见 SessionRefresh）
        var createTime = Jsonx.Long(data, "musickeyCreateTime", "musickey_create_time");
        if (createTime > 0)
        {
            var text = createTime.ToString(CultureInfo.InvariantCulture);
            Set("psrf_musickey_createtime", text);
            Set("musickeyCreateTime", text);
        }
        var ttl = Jsonx.Long(data, "keyExpiresIn", "key_expires_in");
        if (ttl > 0) Set("keyExpiresIn", ttl.ToString(CultureInfo.InvariantCulture));
        var expiredAt = Jsonx.Long(data, "expired_at", "expiredAt");
        if (expiredAt > 0)
        {
            var text = expiredAt.ToString(CultureInfo.InvariantCulture);
            Set("psrf_access_token_expiresAt", text);
            Set("expired_at", text);
        }
    }

    /// <summary>与浏览器登录收割出来的 cookie 集合对齐：补齐 uin / qqmusic_key / qm_keyst。</summary>
    private void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Get("uin")))
            Set("uin", First("ptui_loginuin", "luin", "pt2gguin", "superuin", "p_uin", "musicid", "userid", "wxuin"));
        var digits = ApiParsers.CookieUin(_jar);
        if (!string.IsNullOrEmpty(digits)) _jar["uin"] = digits;

        if (string.IsNullOrWhiteSpace(Get("qqmusic_key")))
            Set("qqmusic_key", First("p_skey", "skey", "musickey"));
        if (string.IsNullOrWhiteSpace(Get("qm_keyst")))
            Set("qm_keyst", Get("qqmusic_key"));
        if (string.IsNullOrWhiteSpace(Get("tmeLoginType"))) Set("tmeLoginType", "2");
        if (string.IsNullOrWhiteSpace(Get("login_type"))) Set("login_type", "1");
    }

    /// <summary>把这次扫码拿到的会话写入 session.bin（与浏览器登录同一格式、同一文件）。</summary>
    public string Save()
    {
        var uin = ApiParsers.CookieUin(Cookies);
        if (string.IsNullOrEmpty(uin)) throw new AuthError("登录成功但取不到 uin");
        return AuthStore.Save(Cookies, uin, "qr");
    }

    public Dictionary<string, string> Cookies => new(_jar, StringComparer.Ordinal);

    // ------------------------------------------------------------------ HTTP / cookie
    private void Set(string key, string value)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(Get(key))) return;
        _jar[key] = value ?? "";
    }

    private string Get(string key) => _jar.TryGetValue(key, out var v) ? v ?? "" : "";

    private string First(params string[] keys)
    {
        foreach (var k in keys)
        {
            var v = Get(k).Trim();
            if (v.Length > 0) return v;
        }
        return "";
    }

    private string CookieHeader() => string.Join("; ", _jar
        .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
        .Select(kv => $"{kv.Key}={kv.Value}"));

    private HttpResponseMessage Send(HttpMethod method, string url, string referer,
        HttpContent content = null, string origin = null, string accept = null, bool fillOnly = false)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", Ua);
        if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
        if (!string.IsNullOrEmpty(origin)) req.Headers.TryAddWithoutValidation("Origin", origin);
        req.Headers.TryAddWithoutValidation("Accept", accept ?? "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        var cookie = CookieHeader();
        if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (content != null) req.Content = content;
        var resp = _http.SendAsync(req).GetAwaiter().GetResult();
        Absorb(resp, fillOnly);
        return resp;
    }

    private void Absorb(HttpResponseMessage resp, bool fillOnly)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var values)) return;
        foreach (var raw in values)
        {
            var first = raw.Split(';', 2)[0];
            var pos = first.IndexOf('=');
            if (pos <= 0) continue;
            var key = first[..pos].Trim();
            var value = first[(pos + 1)..].Trim();
            if (key.Length == 0) continue;
            if (fillOnly && !string.IsNullOrEmpty(Get(key))) continue;
            Set(key, value);
        }
    }

    private static string LocationOf(HttpResponseMessage resp, string baseUrl)
    {
        var loc = resp.Headers.TryGetValues("Location", out var vals) ? vals.FirstOrDefault() : null;
        if (string.IsNullOrEmpty(loc)) return null;
        return Uri.TryCreate(new Uri(baseUrl), loc, out var abs) ? abs.ToString() : loc;
    }

    private static string Query(Dictionary<string, string> pairs) => string.Join("&",
        pairs.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? "")}"));

    /// <summary>ptlogin 的 hash33：h = h*33 + c，取低 31 位（写成 h*32 会 403）。</summary>
    internal static int Hash33(string s)
    {
        uint h = 0;
        foreach (var ch in s) h = h * 33 + ch;
        return (int)(h & 0x7fffffff);
    }

    /// <summary>QQ 音乐 g_tk：seed 5381，h += (h &lt;&lt; 5) + c，取低 31 位。</summary>
    internal static int Gtk(string key)
    {
        if (string.IsNullOrEmpty(key)) return 5381;
        uint h = 5381;
        foreach (var ch in key) h += (h << 5) + ch;
        return (int)(h & 0x7fffffff);
    }

    public void Dispose() => _http.Dispose();
}

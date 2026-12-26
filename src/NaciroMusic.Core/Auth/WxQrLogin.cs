using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NaciroMusic.Core;

/// <summary>软件内扫码登录会话的公共接口：QQ 扫码与微信扫码都实现它。</summary>
public interface IQrLoginSession : IDisposable
{
    byte[] QrPng { get; }
    QrLoginState State { get; }
    string Message { get; }
    /// <summary>等待扫码时的提示语（“请用手机 QQ 扫描二维码” / “请用微信扫描二维码”）。</summary>
    string Hint { get; }
    QrLoginState Poll();
    string Save();
}

/// <summary>
/// QQ 音乐网页微信扫码登录（不经过浏览器）：
/// 1) <c>open.weixin.qq.com/connect/qrconnect</c> 拿 uuid，再取二维码图片；
/// 2) 长轮询 <c>lp.open.weixin.qq.com/connect/l/qrconnect</c>：408 等待、404 已扫、405 确认并带 wx_code、402 过期；
/// 3) 用 wx_code 调 <c>music.login.LoginServer/Login</c>（tmeLoginType=1，带 strAppid）换 musickey 与刷新令牌；
/// 4) 组装成与浏览器登录一致的 cookie 集合（含 psrf_* 别名，便于自动续期）。
/// </summary>
public sealed class WxQrLoginSession : IQrLoginSession
{
    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";

    private const string AppId = "wx48db31d50e334801";
    private const string QrConnectUrl = "https://open.weixin.qq.com/connect/qrconnect";
    private const string QrImagePrefix = "https://open.weixin.qq.com/connect/qrcode/";
    private const string PollUrl = "https://lp.open.weixin.qq.com/connect/l/qrconnect";
    private const string RedirectUri = "https://y.qq.com/portal/wx_redirect.html?login_type=2&surl=https://y.qq.com/";
    private const string Href = "https://y.qq.com/mediastyle/music_v17/src/css/popup_wechat.css#wechat_redirect";

    private static readonly string[] Endpoints =
    {
        "https://u.y.qq.com/cgi-bin/musicu.fcg",
        "https://szu.y.qq.com/cgi-bin/musicu.fcg",
        "https://shu.y.qq.com/cgi-bin/musicu.fcg"
    };

    private static readonly Regex UuidAttrRe = new("uuid=(.+?)\"", RegexOptions.Compiled);
    private static readonly Regex UuidQueryRe = new(@"[?&]uuid=([^&#""]+)", RegexOptions.Compiled);
    private static readonly Regex StatusRe = new(@"window\.wx_errcode=(\d+);window\.wx_code='([^']*)'", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private string _uuid = "";
    private bool _disposed;

    public byte[] QrPng { get; private set; } = Array.Empty<byte>();
    public QrLoginState State { get; private set; } = QrLoginState.Waiting;
    public string Message { get; private set; } = "";
    public string Hint => "请用微信扫描二维码";

    private WxQrLoginSession()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        // 状态查询是长轮询，服务端可能挂 30 秒左右才回，超时放宽
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    /// <summary>拿一张新的微信登录二维码。失败抛 <see cref="AuthError"/>。</summary>
    public static WxQrLoginSession Create()
    {
        var session = new WxQrLoginSession();
        try { session.OpenQr(); return session; }
        catch (AuthError) { session.Dispose(); throw; }
        catch (Exception exc)
        {
            session.Dispose();
            throw new AuthError($"获取微信登录二维码失败：{exc.Message}", exc);
        }
    }

    private void OpenQr()
    {
        var q = new Dictionary<string, string>
        {
            ["appid"] = AppId,
            ["redirect_uri"] = RedirectUri,
            ["response_type"] = "code",
            ["scope"] = "snsapi_login",
            ["state"] = "STATE",
            ["href"] = Href
        };
        var url = QrConnectUrl + "?" + Query(q);
        var body = "";
        for (var i = 0; i < 5; i++)
        {
            using var resp = Send(HttpMethod.Get, url, referer: "https://y.qq.com/",
                accept: "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            var code = (int)resp.StatusCode;
            var loc = LocationOf(resp, url);
            if (code is 301 or 302 or 303 or 307 or 308 && !string.IsNullOrEmpty(loc))
            {
                var mq = UuidQueryRe.Match(loc);
                if (mq.Success)
                {
                    _uuid = Uri.UnescapeDataString(mq.Groups[1].Value);
                    break;
                }
                url = loc;
                continue;
            }
            body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            break;
        }
        if (string.IsNullOrEmpty(_uuid))
        {
            var m = UuidAttrRe.Match(body);
            if (m.Success) _uuid = m.Groups[1].Value.Trim();
        }
        if (string.IsNullOrEmpty(_uuid)) throw new AuthError("获取微信登录二维码失败：响应里没有 uuid");

        using var img = Send(HttpMethod.Get, QrImagePrefix + Uri.EscapeDataString(_uuid),
            referer: "https://open.weixin.qq.com/connect/qrconnect", accept: "image/*");
        var bytes = img.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        var isJpeg = bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;
        var isPng = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == (byte)'P';
        if ((int)img.StatusCode != 200 || bytes.Length < 100 || (!isJpeg && !isPng))
            throw new AuthError($"获取微信登录二维码失败（HTTP {(int)img.StatusCode}）");
        QrPng = bytes;
    }

    /// <summary>轮询一次（长轮询，可能等几十秒）。扫码确认时在这一个调用里完成换取凭证。</summary>
    public QrLoginState Poll()
    {
        if (State is QrLoginState.Success or QrLoginState.Expired or QrLoginState.Failed) return State;
        var p = new Dictionary<string, string>
        {
            ["uuid"] = _uuid,
            ["_"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        };
        string text;
        try
        {
            using var resp = Send(HttpMethod.Get, PollUrl + "?" + Query(p),
                referer: "https://open.weixin.qq.com/", accept: "*/*");
            if ((int)resp.StatusCode != 200)
            {
                State = QrLoginState.Failed;
                Message = $"扫码状态查询失败（HTTP {(int)resp.StatusCode}）";
                return State;
            }
            text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        catch (Exception) when (_disposed)
        {
            return State;
        }
        catch (Exception)
        {
            // 长轮询超时或网络抖动：当作仍在等待，下一轮继续问
            State = QrLoginState.Waiting;
            Message = Hint;
            return State;
        }

        var m = StatusRe.Match(text);
        if (!m.Success)
        {
            State = QrLoginState.Waiting;
            Message = Hint;
            return State;
        }
        var errcode = m.Groups[1].Value;
        var wxCode = m.Groups[2].Value;
        switch (errcode)
        {
            case "408":
                State = QrLoginState.Waiting;
                Message = Hint;
                break;
            case "404":
                State = QrLoginState.Scanned;
                Message = "已扫描，请在手机上确认登录";
                break;
            case "405":
                if (string.IsNullOrEmpty(wxCode))
                    throw new AuthError("微信已确认登录，但没有返回授权码，请刷新二维码重试");
                Exchange(wxCode);
                State = QrLoginState.Success;
                Message = "登录成功";
                break;
            case "402":
                State = QrLoginState.Expired;
                Message = "二维码已过期，请点击刷新";
                break;
            default:
                State = QrLoginState.Failed;
                Message = $"微信扫码登录失败（{errcode}）";
                break;
        }
        return State;
    }

    /// <summary>用微信授权码换 QQ 音乐凭证。</summary>
    private void Exchange(string wxCode)
    {
        var payload = Jsonx.Stringify(new JsonObject
        {
            ["comm"] = new JsonObject
            {
                ["g_tk"] = 5381, ["platform"] = "yqq", ["ct"] = 24, ["cv"] = 0, ["tmeLoginType"] = 1
            },
            ["req"] = new JsonObject
            {
                ["module"] = "music.login.LoginServer",
                ["method"] = "Login",
                ["param"] = new JsonObject { ["code"] = wxCode, ["strAppid"] = AppId }
            }
        });
        var lastErr = "";
        foreach (var endpoint in Endpoints)
        {
            try
            {
                using var resp = Send(HttpMethod.Post, endpoint, referer: "https://y.qq.com/", origin: "https://y.qq.com",
                    content: new StringContent(payload, Encoding.UTF8, "application/x-www-form-urlencoded"),
                    accept: "*/*");
                var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if ((int)resp.StatusCode != 200)
                {
                    lastErr = $"HTTP {(int)resp.StatusCode}";
                    continue;
                }
                var parsed = Jsonx.Parse(text);
                var req = parsed["req"] as JsonObject ?? parsed["req_1"] as JsonObject ?? parsed["req1"] as JsonObject;
                var data = req != null ? req["data"] as JsonObject : null;
                if (Jsonx.Int(parsed, "code") != 0 || req == null || Jsonx.Int(req, "code") != 0 || data == null)
                {
                    var why = req != null ? Jsonx.Str(req, "message", "msg") : "";
                    var code = Jsonx.Int(req ?? new JsonObject(), "code");
                    lastErr = $"微信登录换取凭证被拒（{Jsonx.Int(parsed, "code")}/{code} {why}）".Trim();
                    continue;
                }
                ApplyLoginData(data);
                Normalize();
                return;
            }
            catch (Exception exc)
            {
                lastErr = exc.Message;
            }
        }
        throw new AuthError(string.IsNullOrEmpty(lastErr)
            ? "微信登录换取 QQ 音乐凭证失败，请刷新二维码重试"
            : lastErr);
    }

    private void ApplyLoginData(JsonObject data)
    {
        var musicKey = Jsonx.Str(data, "musickey", "music_key", "qqmusic_key", "qm_keyst");
        if (string.IsNullOrEmpty(musicKey)) throw new AuthError("微信登录没有返回 musickey");

        var musicId = Jsonx.Str(data, "musicid", "str_musicid", "musicId", "userid");
        var digits = musicId.Trim().TrimStart('o').TrimStart('0');
        if (digits.Length >= 5 && digits.All(char.IsDigit))
        {
            _cookies["uin"] = digits;
            _cookies["musicid"] = digits;
        }
        else if (!string.IsNullOrEmpty(musicId)) _cookies["musicid"] = musicId;

        _cookies["musickey"] = musicKey;
        _cookies["qm_keyst"] = musicKey;
        _cookies["qqmusic_key"] = musicKey;
        // tmeLoginType=1 表示微信账号（SessionRefresh 据此走微信续期分支）；
        // login_type 是 y.qq.com 的枚举，2=微信（与 tmeLoginType 含义相反）
        _cookies["tmeLoginType"] = "1";
        _cookies["login_type"] = "2";

        SetAll(new[] { "openid", "wxopenid", "psrf_qqopenid" }, Jsonx.Str(data, "openid", "openId"));
        SetAll(new[] { "unionid", "wxunionid", "psrf_qqunionid" }, Jsonx.Str(data, "unionid", "unionId"));
        SetAll(new[] { "access_token", "wxaccess_token", "psrf_qqaccess_token" }, Jsonx.Str(data, "access_token", "accessToken"));
        SetAll(new[] { "refresh_token", "wxrefresh_token", "psrf_qqrefresh_token" }, Jsonx.Str(data, "refresh_token", "refreshToken"));
        var refreshKey = Jsonx.Str(data, "refresh_key", "refreshKey");
        if (!string.IsNullOrEmpty(refreshKey)) _cookies["refresh_key"] = refreshKey;
        var encUin = Jsonx.Str(data, "encryptUin", "encrypt_uin", "euin");
        if (!string.IsNullOrEmpty(encUin)) { _cookies["encrypt_uin"] = encUin; _cookies["euin"] = encUin; }

        // 签发时间 / 有效期 / 令牌到期时间：供 SessionRefresh 判断何时自动续期
        var created = Jsonx.Long(data, "musickeyCreateTime", "musickey_create_time");
        if (created <= 0) created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var createdText = created.ToString(CultureInfo.InvariantCulture);
        _cookies["psrf_musickey_createtime"] = createdText;
        _cookies["musickeyCreateTime"] = createdText;
        var ttl = Jsonx.Long(data, "keyExpiresIn", "key_expires_in");
        _cookies["keyExpiresIn"] = (ttl > 0 ? ttl : SessionRefresh.DefaultKeyTtl).ToString(CultureInfo.InvariantCulture);
        var expiredAt = Jsonx.Long(data, "expired_at", "expiredAt");
        if (expiredAt > 0)
        {
            var expText = expiredAt.ToString(CultureInfo.InvariantCulture);
            _cookies["psrf_access_token_expiresAt"] = expText;
            _cookies["expired_at"] = expText;
        }
    }

    private void SetAll(string[] keys, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        foreach (var k in keys) _cookies[k] = value;
    }

    private void Normalize()
    {
        var uin = ApiParsers.CookieUin(_cookies);
        if (!string.IsNullOrEmpty(uin)) _cookies["uin"] = uin;
        if (string.IsNullOrEmpty(Get("qqmusic_key"))) _cookies["qqmusic_key"] = Get("qm_keyst");
        if (string.IsNullOrEmpty(Get("qm_keyst"))) _cookies["qm_keyst"] = Get("qqmusic_key");
    }

    /// <summary>把这次微信扫码拿到的会话写入 session.bin（与 QQ 扫码 / 浏览器登录同一格式、同一文件）。</summary>
    public string Save()
    {
        var uin = ApiParsers.CookieUin(Cookies);
        if (string.IsNullOrEmpty(uin)) throw new AuthError("登录成功但取不到 uin");
        return AuthStore.Save(Cookies, uin, "wxqr");
    }

    public Dictionary<string, string> Cookies => new(_cookies, StringComparer.Ordinal);

    private string Get(string key) => _cookies.TryGetValue(key, out var v) ? v ?? "" : "";

    private HttpResponseMessage Send(HttpMethod method, string url, string referer,
        HttpContent content = null, string origin = null, string accept = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", Ua);
        if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
        if (!string.IsNullOrEmpty(origin)) req.Headers.TryAddWithoutValidation("Origin", origin);
        req.Headers.TryAddWithoutValidation("Accept", accept ?? "*/*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        if (content != null) req.Content = content;
        return _http.SendAsync(req).GetAwaiter().GetResult();
    }

    private static string LocationOf(HttpResponseMessage resp, string baseUrl)
    {
        var loc = resp.Headers.TryGetValues("Location", out var vals) ? vals.FirstOrDefault() : null;
        if (string.IsNullOrEmpty(loc)) return null;
        return Uri.TryCreate(new Uri(baseUrl), loc, out var abs) ? abs.ToString() : loc;
    }

    private static string Query(Dictionary<string, string> pairs) => string.Join("&",
        pairs.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? "")}"));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}

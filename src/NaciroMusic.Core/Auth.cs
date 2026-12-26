using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>认证入口：扫码 / 粘贴 Cookie / 读缓存凭证。</summary>
public static class Auth
{
    public static JsonObject LoginWithCookie(string raw, string source = "cookie")
    {
        var jar = ApiParsers.ParseCookieString(raw ?? "");
        if (jar.Count == 0) throw new AuthError("cookie 为空");
        var uin = ApiParsers.CookieUin(jar);
        if (string.IsNullOrEmpty(uin)) throw new AuthError("cookie 里没有 uin，可能没包含登录账号字段");
        if (!jar.ContainsKey("qm_keyst") && !jar.ContainsKey("qqmusic_key"))
            throw new AuthError("cookie 里没有 qm_keyst / qqmusic_key，登录态不完整");
        var path = AuthStore.Save(jar, uin, source);
        return new JsonObject { ["uin"] = uin, ["cookies"] = jar.Count, ["file"] = path };
    }

    public static JsonObject LoginWithBrowser(string prefer = null, int timeoutSec = 300, Action<int> onTick = null)
    {
        var reused = BrowserLogin.ExistingLogin(prefer);
        var jar = reused ?? BrowserLogin.QrLogin(prefer, timeoutSec, onTick);
        var uin = ApiParsers.CookieUin(jar);
        if (string.IsNullOrEmpty(uin)) throw new AuthError("登录成功但取不到账号信息，请重新扫码登录或改用粘贴完整 Cookie");
        var path = AuthStore.Save(jar, uin, "browser");
        return new JsonObject
        {
            ["uin"] = uin, ["cookies"] = jar.Count, ["file"] = path, ["reused"] = reused != null
        };
    }

    public static QQMusicClient LoadClient(double? rps = null)
    {
        var session = AuthStore.Load();
        if (session?["cookies"] is JsonObject)
        {
            var client = QQMusicClient.FromSession(session, rps: rps);
            // musickey 只签发 3 天：快到期时趁刷新令牌还有效，自动换一张新的
            try
            {
                if (SessionRefresh.NeedsRefresh(client.T.CookieSnapshot()))
                    SessionRefresh.TryRefresh(client, out _);
            }
            catch { /* 续期失败不影响本次使用旧凭证 */ }
            return client;
        }
        throw new AuthError("还没有登录凭证，请先扫码登录");
    }

    /// <summary>
    /// 让服务端确认这份凭证还有效。QQ 音乐的 musickey 只签发 3 天，
    /// 过期后歌单接口照常回数据、只有取播放地址时才被拒，不主动探一次界面会一直显示"已登录"却下不了 VIP 歌。
    /// 用 GetLoginUserInfo：未登录时返回 code 1000/104400/104401，正常时 code 0。
    /// （别拿 vkey 当探针：vkey 对占位的设备号 1234567890 一律回 104009 invalidq，会把好凭证误判成过期。）
    /// 网络异常时保守返回 true（别因为断网把用户踢下线）。
    /// </summary>
    public static bool SessionAlive(QQMusicClient client)
    {
        if (client == null) return false;
        JsonObject node;
        try
        {
            node = client.T.Call("music.UserInfo.userInfoServer", "GetLoginUserInfo", new Dictionary<string, object>());
        }
        catch (ApiError exc) when (IsExpiredCode(exc.InnerCode)) { return false; }
        catch { return true; }
        var code = Jsonx.Int(node, "code");
        if (IsExpiredCode(code)) return false;
        var data = node["data"] as JsonObject;
        if (data != null && IsExpiredCode(Jsonx.Int(data, "code"))) return false;
        if (code != 0 && (data == null || data.Count == 0)) return false;
        return true;
    }

    private static bool IsExpiredCode(int code) => code == 1000 || code == 104400 || code == 104401;

    public static JsonObject Status()
    {
        var session = AuthStore.Load();
        if (session == null) return new JsonObject { ["logged_in"] = false, ["hint"] = "尚未登录，请扫码登录" };
        var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Jsonx.Long(session, "saved_at");
        return new JsonObject
        {
            ["logged_in"] = true,
            ["uin"] = Jsonx.Str(session, "uin"),
            ["source"] = Jsonx.Str(session, "source"),
            ["saved_at"] = Jsonx.Long(session, "saved_at"),
            ["age_hours"] = Math.Round(age / 3600.0, 1),
            ["cookie_count"] = (session["cookies"] as JsonObject)?.Count ?? 0,
            ["file"] = Config.SessionFile
        };
    }
}

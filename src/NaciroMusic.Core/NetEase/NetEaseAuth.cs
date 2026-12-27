using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 网易云音乐登录态：cookie 集合 + uid 存 %APPDATA%\qqmusic-tool\netease\session.bin，
/// 格式复用 QQ 的 AuthStore.Encode（QQM1 + DPAPI / QQM0 + base64），单独放 netease 目录避免与 QQ 账号混淆。
/// </summary>
public static class NetEaseAuth
{
    public static string Dir => Config.NetEaseDir;

    public static string Save(Dictionary<string, string> cookies, string uid, string source = "netease_qr", string nickname = "", string avatar = "")
    {
        Directory.CreateDirectory(Config.NetEaseDir);
        var payload = new JsonObject
        {
            ["version"] = 1,
            ["cookies"] = CookiesJson(cookies),
            ["uin"] = uid ?? "",
            ["nickname"] = nickname ?? "",
            ["avatar"] = avatar ?? "",
            ["source"] = source,
            ["saved_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        var blob = AuthStore.Encode(payload);
        WriteAtomic(Config.NetEaseSessionFile, blob);
        NetEaseAccounts.Remember(uid, blob);
        return Config.NetEaseSessionFile;
    }

    public static JsonObject Load()
    {
        var path = Config.NetEaseSessionFile;
        if (!File.Exists(path)) return null;
        try { return AuthStore.Decode(File.ReadAllBytes(path)); }
        catch { return null; }
    }

    public static bool Clear()
    {
        if (!File.Exists(Config.NetEaseSessionFile)) return false;
        try { File.Delete(Config.NetEaseSessionFile); return true; } catch { return false; }
    }

    public static NetEaseClient LoadClient(double? rps = null)
    {
        var session = Load();
        if (session == null || session["cookies"] is not JsonObject)
            throw new AuthError("还没有登录网易云音乐，请先扫码登录");
        var cookies = AuthStore.CookiesOf(session);
        if (!cookies.ContainsKey("MUSIC_U"))
            throw new AuthError("网易云登录凭证不完整（缺少 MUSIC_U），请重新扫码登录");
        return NetEaseClient.FromSession(session, rps: rps);
    }

    public static JsonObject LoginWithCookie(string raw)
    {
        var jar = ApiParsers.ParseCookieString(raw ?? "");
        if (jar.Count == 0) throw new AuthError("cookie 为空");
        if (!jar.ContainsKey("MUSIC_U") && !jar.ContainsKey("MUSIC_U_M"))
            throw new AuthError("cookie 里没有 MUSIC_U，请粘贴网易云 music.163.com 的完整 Cookie");
        using var client = NetEaseClient.FromCookies(jar, "");
        JsonObject info;
        try { info = client.AccountInfo(); }
        catch (NaciroError exc) { throw new AuthError($"Cookie 校验失败：{exc.Message}"); }
        var uid = Jsonx.Str(info, "user_id");
        if (string.IsNullOrEmpty(uid)) throw new AuthError("Cookie 无效或已过期，没有取到网易云账号信息");
        var nick = Jsonx.Str(info, "nick");
        var avatar = Jsonx.Str(info, "avatar");
        if (jar.ContainsKey("MUSIC_U_M") && !jar.ContainsKey("MUSIC_U")) jar["MUSIC_U"] = jar["MUSIC_U_M"];
        var file = Save(jar, uid, "cookie", nick, avatar);
        return new JsonObject { ["uin"] = uid, ["nick"] = nick, ["cookies"] = jar.Count, ["file"] = file };
    }

    /// <summary>
    /// 浏览器登录：扫码接口被风控（8821）时的可靠路径。
    /// 拉起独立 profile 的 Edge/Chrome 打开 music.163.com，用户在里面登录后抓 163.com cookie 并保存。
    /// </summary>
    public static JsonObject LoginWithBrowser(string prefer = null, int timeoutSec = 300, Action<int> onTick = null)
    {
        var reused = BrowserLogin.NetEaseExistingLogin();
        var jar = reused ?? BrowserLogin.NetEaseLogin(prefer, timeoutSec, onTick);
        using var client = NetEaseClient.FromCookies(jar, "");
        JsonObject info;
        try { info = client.AccountInfo(); }
        catch (NaciroError exc) { throw new AuthError($"浏览器登录校验失败：{exc.Message}"); }
        var uid = Jsonx.Str(info, "user_id");
        if (string.IsNullOrEmpty(uid)) throw new AuthError("浏览器里还没有完成网易云登录，请重试");
        var nick = Jsonx.Str(info, "nick");
        var avatar = Jsonx.Str(info, "avatar");
        if (jar.ContainsKey("MUSIC_U_M") && !jar.ContainsKey("MUSIC_U")) jar["MUSIC_U"] = jar["MUSIC_U_M"];
        var file = Save(jar, uid, "browser", nick, avatar);
        return new JsonObject { ["uin"] = uid, ["nick"] = nick, ["cookies"] = jar.Count, ["file"] = file, ["reused"] = reused != null };
    }

    /// <summary>用账号信息接口确认网易云凭证仍有效；网络异常保守返回 true。</summary>
    public static bool SessionAlive(NetEaseClient client)
    {
        if (client == null) return false;
        try
        {
            var info = client.AccountInfo();
            return !string.IsNullOrEmpty(Jsonx.Str(info, "user_id"));
        }
        catch { return true; }
    }

    public static JsonObject Status()
    {
        var session = Load();
        if (session == null) return new JsonObject { ["logged_in"] = false };
        var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Jsonx.Long(session, "saved_at");
        return new JsonObject
        {
            ["logged_in"] = true,
            ["uin"] = Jsonx.Str(session, "uin"),
            ["nickname"] = Jsonx.Str(session, "nickname"),
            ["source"] = Jsonx.Str(session, "source"),
            ["saved_at"] = Jsonx.Long(session, "saved_at"),
            ["age_hours"] = Math.Round(age / 3600.0, 1),
            ["file"] = Config.NetEaseSessionFile
        };
    }

    private static JsonObject CookiesJson(Dictionary<string, string> cookies)
    {
        var obj = new JsonObject();
        if (cookies != null) foreach (var kv in cookies) obj[kv.Key] = kv.Value;
        return obj;
    }

    internal static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, true);
    }
}

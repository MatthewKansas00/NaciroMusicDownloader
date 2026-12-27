using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>已保存的一个登录账号（QQ 的凭证存在 accounts/&lt;uin&gt;.bin，网易云的存 netease/accounts/&lt;uid&gt;.bin）。</summary>
public sealed record AccountInfo(string Uin, string Source, long SavedAt, bool Active, string Platform = "qq",
    string Nick = "", string Avatar = "")
{
    /// <summary>显示名：优先昵称，没有昵称回退到「账号 UIN」。头像与昵称登录时预取并缓存。</summary>
    public string Label => string.IsNullOrWhiteSpace(Nick)
        ? (Platform == "netease" ? $"网易云账号 {Uin}" : $"账号 {Uin}")
        : Nick;
}

/// <summary>
/// 多账号凭证库：每个账号一个 %APPDATA%\qqmusic-tool\accounts\&lt;uin&gt;.bin，
/// 文件格式与 session.bin 完全相同（QQM1 + DPAPI / QQM0 + base64），可以互相拷贝。
/// session.bin 仍然是「当前账号」的镜像 —— CLI 与 Python 版照旧只认它，不用改任何东西。
/// </summary>
public static class Accounts
{
    private static readonly object Gate = new();

    public static string Dir => Path.Combine(Config.AppDir, "accounts");

    private static string FileFor(string uin) => Path.Combine(Dir, Safe(uin) + ".bin");

    /// <summary>只允许字母数字和 - _；其余（路径分隔符等）一律视为非法，防止目录穿越。</summary>
    private static string Safe(string uin)
    {
        var s = (uin ?? "").Trim();
        if (s.Length == 0) return "";
        foreach (var ch in s)
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')) return "";
        return s;
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, true);
    }

    /// <summary>当前生效账号（session.bin 里的 uin）；未登录返回空串。</summary>
    public static string ActiveUin
    {
        get
        {
            try
            {
                var session = AuthStore.Load();
                return session == null ? "" : Jsonx.Str(session, "uin");
            }
            catch { return ""; }
        }
    }

    /// <summary>
    /// 把 session.bin 里当前的凭证同步进账号库（兼容 Python 版 / 旧版直接写 session.bin 的登录）。
    /// 返回 session 的 uin；没有或损坏返回空串。
    /// </summary>
    public static string SyncFromSession()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(Config.SessionFile)) return "";
                var blob = File.ReadAllBytes(Config.SessionFile);
                var uin = Jsonx.Str(AuthStore.Decode(blob), "uin");
                if (string.IsNullOrEmpty(Safe(uin))) return "";
                Directory.CreateDirectory(Dir);
                var path = FileFor(uin);
                // session.bin 可能被 Python 版刷新过（换了新 cookie），账号库那份要跟着更新
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(blob))
                    WriteAtomic(path, blob);
                return uin;
            }
            catch { return ""; }
        }
    }

    /// <summary>列出所有已保存账号：当前账号排第一，其余按保存时间从新到旧。</summary>
    public static List<AccountInfo> List()
    {
        lock (Gate)
        {
            var active = SyncFromSession();
            var raw = new List<AccountInfo>();
            try
            {
                if (Directory.Exists(Dir))
                {
                    foreach (var path in Directory.EnumerateFiles(Dir, "*.bin"))
                    {
                        try
                        {
                            var session = AuthStore.Decode(File.ReadAllBytes(path));
                            var uin = Jsonx.Str(session, "uin");
                            if (string.IsNullOrEmpty(Safe(uin))) continue;
                            raw.Add(new AccountInfo(uin, Jsonx.Str(session, "source"),
                                Jsonx.Long(session, "saved_at"), string.Equals(uin, active, StringComparison.Ordinal),
                                "qq", Jsonx.Str(session, "nick"), Jsonx.Str(session, "avatar")));
                        }
                        catch { /* 损坏的凭证跳过，不影响其它账号 */ }
                    }
                }
            }
            catch { }
            return raw
                .GroupBy(a => a.Uin, StringComparer.Ordinal)
                .Select(g =>
                {
                    var latest = g.OrderByDescending(a => a.SavedAt).First();
                    return latest with { Active = g.Any(x => x.Active) };
                })
                .OrderByDescending(a => a.Active)
                .ThenByDescending(a => a.SavedAt)
                .ToList();
        }
    }

    /// <summary>登录成功后登记到账号库（AuthStore.Save 调用）。写失败不抛，session.bin 已经写好了。</summary>
    internal static void Remember(string uin, byte[] blob)
    {
        if (blob == null || blob.Length == 0 || string.IsNullOrEmpty(Safe(uin))) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                WriteAtomic(FileFor(uin), blob);
            }
            catch { }
        }
    }

    /// <summary>
    /// 把昵称 / 头像 URL 写回本地账号库缓存（登录后异步预取）。同时同步 session.bin（若是当前账号）。
    /// 下次启动 List() 就能直接读出，无需再联网。写失败静默忽略。
    /// </summary>
    public static void UpdateProfile(string uin, string nick, string avatar)
    {
        if (string.IsNullOrEmpty(Safe(uin))) return;
        lock (Gate)
        {
            try
            {
                var path = FileFor(uin);
                if (!File.Exists(path)) return;
                var session = AuthStore.Decode(File.ReadAllBytes(path));
                session["nick"] = nick ?? "";
                session["avatar"] = avatar ?? "";
                var blob = AuthStore.Encode(session);
                WriteAtomic(path, blob);
                // 当前账号的 session.bin 同步一份，保持镜像关系
                if (string.Equals(uin, ActiveUin, StringComparison.Ordinal) && File.Exists(Config.SessionFile))
                    WriteAtomic(Config.SessionFile, blob);
            }
            catch { }
        }
    }

    /// <summary>
    /// 切换当前账号：把账号库里的凭证写成 session.bin（之后 Auth.LoadClient 就加载它）。
    /// 找不到或凭证损坏返回 false，且不动现有 session.bin。
    /// </summary>
    public static bool SwitchTo(string uin)
    {
        if (string.IsNullOrEmpty(Safe(uin))) return false;
        lock (Gate)
        {
            try
            {
                var path = FileFor(uin);
                if (!File.Exists(path)) return false;
                var blob = File.ReadAllBytes(path);
                AuthStore.Decode(blob);   // 先确认能解开，损坏的别写进 session.bin
                Config.EnsureDirs();
                WriteAtomic(Config.SessionFile, blob);
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>只从账号库删掉某个账号，不动 session.bin（调用方决定要不要重新加载/切换）。</summary>
    public static bool Remove(string uin)
    {
        if (string.IsNullOrEmpty(Safe(uin))) return false;
        lock (Gate)
        {
            try
            {
                var path = FileFor(uin);
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>清空所有已保存账号以及当前 session.bin（CLI 的 logout 用）。</summary>
    public static int ClearAll()
    {
        lock (Gate)
        {
            int n = 0;
            try
            {
                if (Directory.Exists(Dir))
                {
                    foreach (var path in Directory.EnumerateFiles(Dir, "*.bin"))
                    {
                        try { File.Delete(path); n++; } catch { }
                    }
                }
            }
            catch { }
            AuthStore.Clear();
            return n;
        }
    }
}

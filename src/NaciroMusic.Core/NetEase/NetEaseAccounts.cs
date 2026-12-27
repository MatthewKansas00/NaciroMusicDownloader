using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 网易云多账号凭证库：netease/accounts/&lt;uid&gt;.bin，格式与 netease/session.bin 相同。
/// 与 QQ 的 accounts 目录分开，uid 与 QQ uin 重名也不会互相覆盖。
/// </summary>
public static class NetEaseAccounts
{
    private static readonly object Gate = new();

    public static string Dir => Config.NetEaseAccountsDir;

    private static string Safe(string uid)
    {
        var s = (uid ?? "").Trim();
        if (s.Length == 0) return "";
        foreach (var ch in s)
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')) return "";
        return s;
    }

    private static string FileFor(string uid) => Path.Combine(Dir, Safe(uid) + ".bin");

    public static string ActiveUin
    {
        get
        {
            try
            {
                var session = NetEaseAuth.Load();
                return session == null ? "" : Jsonx.Str(session, "uin");
            }
            catch { return ""; }
        }
    }

    public static string SyncFromSession()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(Config.NetEaseSessionFile)) return "";
                var blob = File.ReadAllBytes(Config.NetEaseSessionFile);
                var uid = Jsonx.Str(AuthStore.Decode(blob), "uin");
                if (string.IsNullOrEmpty(Safe(uid))) return "";
                Directory.CreateDirectory(Dir);
                var path = FileFor(uid);
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(blob))
                    NetEaseAuth.WriteAtomic(path, blob);
                return uid;
            }
            catch { return ""; }
        }
    }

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
                            var uid = Jsonx.Str(session, "uin");
                            if (string.IsNullOrEmpty(Safe(uid))) continue;
                            raw.Add(new AccountInfo(uid, Jsonx.Str(session, "source"),
                                Jsonx.Long(session, "saved_at"), string.Equals(uid, active, StringComparison.Ordinal),
                                "netease", Jsonx.Str(session, "nickname"), Jsonx.Str(session, "avatar")));
                        }
                        catch { }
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

    internal static void Remember(string uid, byte[] blob)
    {
        if (blob == null || blob.Length == 0 || string.IsNullOrEmpty(Safe(uid))) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                NetEaseAuth.WriteAtomic(FileFor(uid), blob);
            }
            catch { }
        }
    }

    /// <summary>把昵称 / 头像 URL 写回本地账号库缓存（登录后异步预取），并同步 session.bin。</summary>
    public static void UpdateProfile(string uid, string nick, string avatar)
    {
        if (string.IsNullOrEmpty(Safe(uid))) return;
        lock (Gate)
        {
            try
            {
                var path = FileFor(uid);
                if (!File.Exists(path)) return;
                var session = AuthStore.Decode(File.ReadAllBytes(path));
                session["nickname"] = nick ?? "";
                session["avatar"] = avatar ?? "";
                var blob = AuthStore.Encode(session);
                NetEaseAuth.WriteAtomic(path, blob);
                if (string.Equals(uid, ActiveUin, StringComparison.Ordinal) && File.Exists(Config.NetEaseSessionFile))
                    NetEaseAuth.WriteAtomic(Config.NetEaseSessionFile, blob);
            }
            catch { }
        }
    }

    public static bool SwitchTo(string uid)
    {
        if (string.IsNullOrEmpty(Safe(uid))) return false;
        lock (Gate)
        {
            try
            {
                var path = FileFor(uid);
                if (!File.Exists(path)) return false;
                var blob = File.ReadAllBytes(path);
                AuthStore.Decode(blob);
                Directory.CreateDirectory(Config.NetEaseDir);
                NetEaseAuth.WriteAtomic(Config.NetEaseSessionFile, blob);
                return true;
            }
            catch { return false; }
        }
    }

    public static bool Remove(string uid)
    {
        if (string.IsNullOrEmpty(Safe(uid))) return false;
        lock (Gate)
        {
            try
            {
                var path = FileFor(uid);
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch { return false; }
        }
    }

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
            NetEaseAuth.Clear();
            return n;
        }
    }
}

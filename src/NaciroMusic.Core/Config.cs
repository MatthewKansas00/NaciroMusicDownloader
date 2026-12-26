using System.Globalization;

namespace NaciroMusic.Core;

/// <summary>路径与默认参数。QQM_HOME 可整体覆盖数据目录。</summary>
public static class Config
{
    public const string AppName = "qqmusic-tool";

    public static readonly string AppDir = ResolveAppDir();
    public static string SessionFile => Path.Combine(AppDir, "session.bin");
    public static string NetEaseDir => Path.Combine(AppDir, "netease");
    public static string NetEaseSessionFile => Path.Combine(NetEaseDir, "session.bin");
    public static string NetEaseAccountsDir => Path.Combine(NetEaseDir, "accounts");
    public static string CacheDir => Path.Combine(AppDir, "cache");
    public static string BrowserProfile => Path.Combine(AppDir, "browser");
    public static string LogFile => Path.Combine(AppDir, "debug.log");
    public static string GuidFile => Path.Combine(AppDir, "guid.txt");
    public static string DownloadedIndex => Path.Combine(AppDir, "downloaded.json");
    public static string GuiPrefs => Path.Combine(AppDir, "gui.json");
    public static string DlPrefs => Path.Combine(AppDir, "dl-ui.json");

    public static double DefaultRps => Env("QQM_RPS", 4.0);
    public static int DefaultBurst => (int)Env("QQM_BURST", 8);
    public static double DefaultTimeout => Env("QQM_TIMEOUT", 20.0);
    public static int DefaultRetries => (int)Env("QQM_RETRIES", 3);
    public static int PageSize => (int)Env("QQM_PAGE", 200);
    public static int PlaylistPage => (int)Env("QQM_PLAYLIST_PAGE", 100);
    public const int CacheTtlPlaylists = 5 * 60;
    public const int CacheTtlTracks = 6 * 60 * 60;

    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    public static string DefaultDownloadDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music", "QQ音乐下载");
    public static string DefaultExportDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music", "QQ音乐歌单导出");

    private static string ResolveAppDir()
    {
        var home = Environment.GetEnvironmentVariable("QQM_HOME");
        if (!string.IsNullOrWhiteSpace(home)) return Path.GetFullPath(home);
        if (OperatingSystem.IsWindows())
        {
            var appdata = Environment.GetEnvironmentVariable("APPDATA");
            if (!string.IsNullOrWhiteSpace(appdata)) return Path.Combine(appdata, AppName);
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppName);
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "." + AppName);
    }

    private static double Env(string key, double fallback)
    {
        var raw = Environment.GetEnvironmentVariable(key);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : fallback;
    }

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(AppDir);
        Directory.CreateDirectory(CacheDir);
    }
}

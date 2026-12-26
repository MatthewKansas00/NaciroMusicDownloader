using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>GUI 自己的偏好（gui.json）与目录校验，和控制台版的 dl-ui.json 互不干扰。</summary>
public static class Store
{
    private static readonly Regex Illegal = new(@"[<>""|?*\x00-\x1f]", RegexOptions.Compiled);
    private static readonly Regex Urlish = new(@"(https?://|www\.|share_source|vd_source|\.com/|\.cn/|&[a-z_]+=)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static JsonObject Load()
    {
        try
        {
            if (File.Exists(Config.GuiPrefs) && JsonNode.Parse(File.ReadAllText(Config.GuiPrefs)) is JsonObject obj)
                return obj;
        }
        catch { }
        return new JsonObject();
    }

    public static void Save(params (string key, object value)[] patches)
    {
        var data = Load();
        foreach (var (key, value) in patches)
            if (value != null) data[key] = JsonValue.Create(value.ToString());
        try
        {
            Directory.CreateDirectory(Config.AppDir);
            File.WriteAllText(Config.GuiPrefs, Jsonx.Stringify(data, true));
        }
        catch { }
    }

    public static string Default(string kind) => kind == "download" ? Config.DefaultDownloadDir : Config.DefaultExportDir;

    public static string IsBad(string raw)
    {
        var text = (raw ?? "").Trim().Trim('"').Trim('\'');
        if (string.IsNullOrEmpty(text)) return "路径是空的";
        if (Illegal.IsMatch(text))
        {
            var found = new string(text.Where(c => Illegal.IsMatch(c.ToString())).Distinct().OrderBy(c => c).ToArray());
            return $"含 Windows 不允许的字符：{found}";
        }
        if (Urlish.IsMatch(text)) return "这看着像一条网址，不是文件夹路径";
        return "";
    }

    public static string ResolvePath(string raw)
    {
        var text = (raw ?? "").Trim().Trim('"').Trim('\'');
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        foreach (var env in Regex.Matches(text, @"%([^%]+)%"))
        {
            var name = ((Match)env).Groups[1].Value;
            text = text.Replace(((Match)env).Value, Environment.GetEnvironmentVariable(name) ?? "");
        }
        try { return Path.GetFullPath(text); } catch { return text; }
    }

    public static (string path, string error) UsableDir(string raw, string kind = "download")
    {
        var problem = IsBad(raw);
        if (!string.IsNullOrEmpty(problem)) return ("", problem);
        var path = ResolvePath(raw);
        var drive = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(drive) && !Directory.Exists(drive)) return ("", $"{drive} 盘不存在");
        try { Directory.CreateDirectory(path); }
        catch (Exception e) { return ("", $"建不了这个目录：{e.Message}"); }
        return (path, "");
    }

    public static string Ensure(string path)
    {
        if (!string.IsNullOrEmpty(path))
            try { Directory.CreateDirectory(path); } catch { }
        return path;
    }

    public static string Preferred(string key, string kind)
    {
        var value = Jsonx.Str(Load(), key);
        if (string.IsNullOrEmpty(value)) return Ensure(Default(kind));
        var (path, problem) = UsableDir(value, kind);
        return string.IsNullOrEmpty(problem) ? path : Ensure(Default(kind));
    }

    public static string HumanSize(double bytes)
    {
        var n = bytes;
        foreach (var unit in new[] { "B", "KB", "MB", "GB" })
        {
            if (n < 1024 || unit == "GB") return unit == "B" ? $"{n:0} {unit}" : $"{n:0.0} {unit}";
            n /= 1024;
        }
        return $"{n:0.0} GB";
    }

    public static string HumanSpeed(double bps)
    {
        if (bps <= 0) return "";
        if (bps < 1024) return $"{bps:0} B/s";
        if (bps < 1024 * 1024) return $"{bps / 1024:0} KB/s";
        return $"{bps / 1048576:0.0} MB/s";
    }
}

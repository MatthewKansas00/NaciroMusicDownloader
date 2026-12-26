using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NaciroMusic.Downloader;

/// <summary>按显示宽度算长度：中日韩字符占两列，和 Tk/C# 界面里的视觉宽度一致。</summary>
public static class DisplayWidth
{
    public static int Of(string text)
    {
        var width = 0;
        foreach (var rune in text.EnumerateRunes())
            width += IsWide(rune) ? 2 : 1;
        return width;
    }

    public static string Trim(string text, int limit)
    {
        if (Of(text) <= limit) return text;
        var sb = new StringBuilder();
        var width = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var w = IsWide(rune) ? 2 : 1;
            if (width + w > limit) break;
            sb.Append(rune.ToString());
            width += w;
        }
        return sb.ToString().Trim();
    }

    private static bool IsWide(Rune rune)
    {
        var c = rune.Value;
        return c switch
        {
            >= 0x1100 and <= 0x115F => true,
            >= 0x2E80 and <= 0xA4CF => true,
            >= 0xAC00 and <= 0xD7A3 => true,
            >= 0xF900 and <= 0xFAFF => true,
            >= 0xFE10 and <= 0xFE19 => true,
            >= 0xFE30 and <= 0xFE6F => true,
            >= 0xFF00 and <= 0xFF60 => true,
            >= 0xFFE0 and <= 0xFFE6 => true,
            >= 0x20000 and <= 0x3FFFD => true,
            _ => false
        };
    }
}

public static class Naming
{
    private static readonly Regex Illegal = new(@"[\\/:*?""<>|\x00-\x1f]", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public static readonly Dictionary<string, string> Styles = new(StringComparer.Ordinal)
    {
        ["title-artist"] = "歌名 - 歌手",
        ["title-artist-quality"] = "歌名 - 歌手 [音质]",
        ["index-title-artist"] = "序号. 歌名 - 歌手",
        ["artist/歌名"] = "歌手文件夹/歌名",
        ["artist"] = "歌手文件夹/歌名"
    };

    public static string Clean(string text, int limit = 80)
    {
        var s = Illegal.Replace(text ?? "", "_");
        s = Whitespace.Replace(s, " ").Trim().Trim('.', ' ');
        if (string.IsNullOrEmpty(s)) return "未命名";
        if (DisplayWidth.Of(s) <= limit) return s;
        var trimmed = DisplayWidth.Trim(s, limit);
        return string.IsNullOrEmpty(trimmed) ? "未命名" : trimmed;
    }

    public static string BuildPath(string root, Candidate song, string style = "title-artist",
        int? index = null, string qualityLabel = "", string ext = ".mp3", int totalLimit = 200)
    {
        var name = Clean(song.Name, 70);
        var artist = Clean(song.Artist, 40);
        string folder = root;
        string stem;
        if (style == "index-title-artist" && index != null)
        {
            stem = $"{index.Value:00}. {name} - {artist}";
        }
        else if (style == "title-artist-quality")
        {
            stem = string.IsNullOrEmpty(qualityLabel) ? $"{name} - {artist}" : $"{name} - {artist} [{qualityLabel}]";
        }
        else if (style is "artist" or "artist/歌名")
        {
            folder = Path.Combine(root, artist);
            stem = name;
        }
        else stem = $"{name} - {artist}";

        stem = Clean(stem, 100);
        var target = Path.Combine(folder, stem + ext);
        for (var guard = 0; guard < 10 && DisplayWidth.Of(target) > totalLimit; guard++)
        {
            if (DisplayWidth.Of(name) <= 12) break;
            name = name[..^2];
            stem = Clean(style is "artist" or "artist/歌名" ? name : $"{name} - {artist}", 100);
            target = Path.Combine(folder, stem + ext);
        }
        return target;
    }

    /// <summary>同名追加 (2)(3)，不覆盖用户改过标签的旧文件。</summary>
    public static string UniquePath(string target, bool overwrite = false)
    {
        if (overwrite || !File.Exists(target)) return target;
        var stem = Path.GetFileNameWithoutExtension(target);
        var suffix = Path.GetExtension(target);
        var dir = Path.GetDirectoryName(target);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){suffix}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem} ({Environment.ProcessId % 100000}){suffix}");
    }
}

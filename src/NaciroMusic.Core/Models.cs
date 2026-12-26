using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

public static class Models
{
    public static string FormatDuration(long ms)
    {
        if (ms <= 0) return "00:00";
        var total = ms / 1000;
        return $"{total / 60:00}:{total % 60:00}";
    }
}

public class Track
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public List<string> Singers { get; set; } = new();
    public string Album { get; set; } = "";
    public long DurationMs { get; set; }
    public string Mid { get; set; } = "";
    public long SongId { get; set; }
    public string MediaMid { get; set; } = "";
    public Dictionary<string, int> Sizes { get; set; } = new(StringComparer.Ordinal);
    public bool Vip { get; set; }
    // 语义与 Python 一致：available=false 只表示"存在 30 秒试听文件"，不表示账号只能试听。
    public bool Available { get; set; } = true;
    public string LocalPath { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>封面图完整 URL（网易云用；QQ 音乐走 album_mid 拼接，留空）。</summary>
    public string CoverUrl { get; set; } = "";

    public string Artist => string.Join(" / ", Singers);
    public string Duration => Models.FormatDuration(DurationMs);
    public int DurationSec => (int)(DurationMs / 1000);

    public JsonObject ToJson()
    {
        var sizes = new JsonObject();
        foreach (var kv in Sizes) sizes[kv.Key] = kv.Value;
        var singers = new JsonArray();
        foreach (var s in Singers) singers.Add(s);
        return new JsonObject
        {
            ["index"] = Index, ["name"] = Name, ["singers"] = singers, ["album"] = Album,
            ["duration_ms"] = DurationMs, ["mid"] = Mid, ["song_id"] = SongId,
            ["media_mid"] = MediaMid, ["sizes"] = sizes, ["vip"] = Vip,
            ["available"] = Available, ["local_path"] = LocalPath, ["url"] = Url,
            ["cover_url"] = CoverUrl, ["artist"] = Artist, ["duration"] = Duration
        };
    }

    public static Track FromJson(JsonObject d)
    {
        var t = new Track
        {
            Index = Jsonx.Int(d, "index"),
            Name = Jsonx.Str(d, "name"),
            Album = Jsonx.Str(d, "album"),
            DurationMs = Jsonx.Long(d, "duration_ms"),
            Mid = Jsonx.Str(d, "mid"),
            SongId = Jsonx.Long(d, "song_id"),
            MediaMid = Jsonx.Str(d, "media_mid"),
            Vip = Jsonx.Bool(d, "vip"),
            Available = d.TryGetPropertyValue("available", out _) ? Jsonx.Bool(d, "available") : true,
            LocalPath = Jsonx.Str(d, "local_path"),
            Url = Jsonx.Str(d, "url"),
            CoverUrl = Jsonx.Str(d, "cover_url")
        };
        foreach (var s in Jsonx.Strings(d, "singers")) t.Singers.Add(s);
        if (d["sizes"] is JsonObject sizes)
            foreach (var kv in sizes) t.Sizes[kv.Key] = Jsonx.Int(new JsonObject { ["v"] = Jsonx.Clone(kv.Value) }, "v");
        return t;
    }

    public override string ToString() => $"{Index}. {Name} - {Artist}";
}

public class Playlist
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int TrackCount { get; set; }
    public string Creator { get; set; } = "";
    public string Cover { get; set; } = "";
    public int DirId { get; set; }
    public bool IsFavorite { get; set; }
    public bool Special { get; set; }
    public string UpdatedAt { get; set; } = "";

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["name"] = Name, ["track_count"] = TrackCount, ["creator"] = Creator,
        ["cover"] = Cover, ["dir_id"] = DirId, ["is_favorite"] = IsFavorite,
        ["special"] = Special, ["updated_at"] = UpdatedAt
    };

    public static Playlist FromJson(JsonObject d) => new()
    {
        Id = Jsonx.Str(d, "id"),
        Name = Jsonx.Str(d, "name"),
        TrackCount = Jsonx.Int(d, "track_count"),
        Creator = Jsonx.Str(d, "creator"),
        Cover = Jsonx.Str(d, "cover"),
        DirId = Jsonx.Int(d, "dir_id"),
        IsFavorite = Jsonx.Bool(d, "is_favorite"),
        Special = Jsonx.Bool(d, "special"),
        UpdatedAt = Jsonx.Str(d, "updated_at")
    };

    public override string ToString()
    {
        var flag = Special ? " [系统]" : "";
        return $"{Name}  ({TrackCount} 首, id={Id}){flag}";
    }
}

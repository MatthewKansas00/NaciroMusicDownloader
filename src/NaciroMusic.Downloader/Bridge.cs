using NaciroMusic.Core;

namespace NaciroMusic.Downloader;

/// <summary>歌单 Track → 下载器 Candidate：两条输入路径共用同一条下载流水线。</summary>
public static class Bridge
{
    public static Candidate CandidateFromTrack(Track track) => new()
    {
        Mid = track.Mid,
        Name = track.Name,
        Singers = new List<string>(track.Singers),
        Album = track.Album,
        AlbumMid = track.MediaMid,
        MediaMid = track.MediaMid,
        DurationS = Math.Max(0, (int)(track.DurationMs / 1000)),
        SongId = track.SongId,
        PayPlay = track.Vip ? 1 : 0,
        PayDown = 0,
        MsgId = 0,
        // size_try 是"存在试听文件"的曲目属性，不能拿来拦会员的付费曲
        TrySize = 0,
        Sizes = new Dictionary<string, int>(track.Sizes, StringComparer.Ordinal),
        CoverUrl = track.CoverUrl ?? ""
    };
}

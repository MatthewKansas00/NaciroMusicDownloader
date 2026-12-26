using System.Net.Http;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 音乐平台客户端的公共接口。QQ 音乐与网易云音乐各自实现，
/// 上层的歌单页、搜索页、下载引擎与账号逻辑只依赖这个接口。
/// 平台专属的登录/续期/取地址仍由各自的实现类处理。
/// </summary>
public interface IMusicClient : IDisposable
{
    /// <summary>平台标识："qq" 或 "netease"。</summary>
    string Platform { get; }
    /// <summary>QQ 音乐为 uin，网易云为 uid；未知时为空串。</summary>
    string Uin { get; }
    /// <summary>下载音频用的 HttpClient（带该平台的 UA/Cookie）。</summary>
    HttpClient Http { get; }
    List<Playlist> Playlists(bool refresh = false);
    List<Track> Tracks(Playlist playlist, bool refresh = false, int page = 0);
    JsonObject UserInfo();
}

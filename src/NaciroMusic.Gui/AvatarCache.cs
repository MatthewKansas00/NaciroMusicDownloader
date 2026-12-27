using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace NaciroMusic.Gui;

/// <summary>
/// 头像下载 + 内存缓存。按 URL 去重，同一张头像只下一次；下载完成后回调让调用方刷新界面。
/// 失败静默（头像加载不出来就回退到无头像的昵称显示），不抛异常。
/// </summary>
public static class AvatarCache
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };
    private static readonly Dictionary<string, BitmapImage> Cache = new(StringComparer.Ordinal);

    /// <summary>同步取已缓存头像；未缓存返回 null。</summary>
    public static BitmapImage Peek(string url)
        => !string.IsNullOrEmpty(url) && Cache.TryGetValue(url, out var img) ? img : null;

    /// <summary>异步下载头像，完成后回调（回到 UI 线程）。已缓存则直接回调。</summary>
    public static void Fetch(string url, Action<BitmapImage> onLoaded)
    {
        if (string.IsNullOrEmpty(url)) return;
        if (Cache.TryGetValue(url, out var hit))
        {
            Runtime.Post(() => onLoaded?.Invoke(hit));
            return;
        }
        Runtime.Run(() =>
        {
            try
            {
                var bytes = Http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                var img = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    img.BeginInit();
                    img.StreamSource = ms;
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.DecodePixelWidth = 96;   // 头像小图，限制解码尺寸省内存
                    img.EndInit();
                }
                img.Freeze();
                return img;
            }
            catch { return null; }
        }, img =>
        {
            if (img == null) return;
            Cache[url] = img;
            onLoaded?.Invoke(img);
        }, _ => { });
    }
}

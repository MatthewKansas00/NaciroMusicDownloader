using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 自动更新：从 GitHub Releases 拉取最新版本，与当前程序版本比对，下载并替换自身。
/// 纯后端逻辑，不依赖 WPF；GUI 层只负责弹窗与用户交互。
/// </summary>
public static class UpdateChecker
{
    // 开源仓库（与 README / 关于窗口一致）
    public const string RepoOwner = "MatthewKansas00";
    public const string RepoName = "NaciroMusicDownloader";

    // GitHub Releases latest API（免鉴权，未认证限流 60 次/小时，低频检查足够）
    public const string LatestApi = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    // 发布包内 exe 的固定文件名（与打包产物一致）
    public const string ExeName = "Naciro Music Downloader.exe";

    // 更新临时目录：%APPDATA%\qqmusic-tool\_update
    private static string UpdateDir => Path.Combine(Config.AppDir, "_update");

    /// <summary>当前程序版本号（读 InformationalVersion，如 "1.0" / "1.10" / "1.1000"）。</summary>
    public static string CurrentVersion => VersionOf(typeof(UpdateChecker).Assembly);

    /// <summary>
    /// 静默查询一次最新 Release。成功返回可用的更新信息，否则返回 null（无更新 / 网络失败 / 被墙 / 限流）。
    /// </summary>
    public static UpdateInfo CheckLatest()
    {
        try
        {
            using var client = NewClient();
            var json = client.GetStringAsync(LatestApi).GetAwaiter().GetResult();
            var node = JsonNode.Parse(json) as JsonObject;
            if (node == null) return null;

            // draft / prerelease 不纳入自动更新
            if (node["draft"] is JsonValue dv && dv.TryGetValue<bool>(out var draft) && draft) return null;
            if (node["prerelease"] is JsonValue pv && pv.TryGetValue<bool>(out var pre) && pre) return null;

            var tag = (node["tag_name"] as JsonValue)?.ToString();
            if (string.IsNullOrWhiteSpace(tag)) return null;

            // 从 assets 里找 zip 附件（名字含 win-x64）
            string zipUrl = null;
            long zipSize = 0;
            if (node["assets"] is JsonArray assets)
            {
                foreach (var a in assets)
                {
                    if (a is not JsonObject ao) continue;
                    var name = (ao["name"] as JsonValue)?.ToString() ?? "";
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var url = (ao["browser_download_url"] as JsonValue)?.ToString();
                    if (string.IsNullOrEmpty(url)) continue;
                    if (zipUrl == null || name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                    {
                        zipUrl = url;
                        if (ao["size"] is JsonValue sv && sv.TryGetValue<long>(out var sz)) zipSize = sz;
                    }
                }
            }
            if (zipUrl == null) return null; // 没有 zip 附件就无法自动更新

            var version = StripV(tag);
            if (!IsNewer(version, CurrentVersion)) return null;

            return new UpdateInfo(version, zipUrl, zipSize);
        }
        catch
        {
            return null; // 无网络 / 被墙 / 限流 / 解析失败 → 静默忽略
        }
    }

    /// <summary>下载 zip 到更新临时目录并解压，返回解压出的新 exe 路径；失败抛异常（由调用方处理）。</summary>
    public static string DownloadAndExtract(UpdateInfo info, Action<double> onProgress = null)
    {
        try { Directory.Delete(UpdateDir, recursive: true); } catch { }
        Directory.CreateDirectory(UpdateDir);

        var zipPath = Path.Combine(UpdateDir, "update.zip");
        using (var client = NewClient())
        using (var resp = client.GetAsync(info.ZipUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
        {
            resp.EnsureSuccessStatusCode();
            using var stream = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            var total = info.Size > 0 ? info.Size : resp.Content.Headers.ContentLength ?? 0;
            using var fs = File.Create(zipPath);
            var buffer = new byte[81920];
            long read = 0;
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                fs.Write(buffer, 0, n);
                read += n;
                if (total > 0) onProgress?.Invoke(Math.Min(1.0, (double)read / total));
            }
        }

        ZipFile.ExtractToDirectory(zipPath, UpdateDir, overwriteFiles: true);
        var exe = Directory.EnumerateFiles(UpdateDir, ExeName, SearchOption.AllDirectories).FirstOrDefault();
        if (exe == null)
        {
            // 兼容 zip 内可能没有顶层目录、或文件名大小写差异
            exe = Directory.EnumerateFiles(UpdateDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault();
        }
        if (exe == null) throw new IOException("下载包里没有找到可执行文件");
        return exe;
    }

    /// <summary>
    /// 替换当前运行的 exe 为新版本。Windows 下运行中的 exe 无法直接覆盖：
    /// 先把旧 exe 改名（.old），再把新 exe 复制到原位置，最后启动新 exe 并请求当前进程退出。
    /// 返回是否成功（exe 目录无写权限时返回 false，由调用方提示原因）。
    /// </summary>
    public static bool ReplaceSelfAndRestart(string newExePath)
    {
        var current = Environment.ProcessPath;
        if (string.IsNullOrEmpty(current) || !File.Exists(current)) return false;
        if (!File.Exists(newExePath)) return false;

        var dir = Path.GetDirectoryName(current)!;
        var oldBackup = current + ".old";

        try
        {
            // 1) 旧 exe 改名（若上次残留 .old 则先删）
            try { File.Delete(oldBackup); } catch { }
            File.Move(current, oldBackup);

            // 2) 新 exe 复制到原位置
            File.Copy(newExePath, current, overwrite: true);

            // 3) 启动新版本
            Process.Start(new ProcessStartInfo(current) { UseShellExecute = true });

            // 4) 退出当前进程（由 GUI 层在合适时机调用 Environment.Exit）
            return true;
        }
        catch
        {
            // 失败时尽量还原旧 exe
            try { if (File.Exists(oldBackup) && !File.Exists(current)) File.Move(oldBackup, current); } catch { }
            return false;
        }
    }

    /// <summary>删除更新临时目录（下载的 zip / 解压产物），成功替换或放弃更新后调用。</summary>
    public static void Cleanup()
    {
        try { Directory.Delete(UpdateDir, recursive: true); } catch { }
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>去掉 tag 的 "v" 前缀，如 "v1.1" → "1.1"。</summary>
    private static string StripV(string tag)
    {
        tag = tag.Trim();
        if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag[1..];
        return tag;
    }

    /// <summary>
    /// 版本比较：主版本 + 连续递增的次版本号（如 1.0 → 1.9 → 1.10 → 1.1000）。
    /// 按 "." 分段，每段转数字逐段比较；缺失的段按 0 处理。返回 a > b。
    /// </summary>
    private static bool IsNewer(string candidate, string current)
    {
        var a = SplitVersion(candidate);
        var b = SplitVersion(current);
        var len = Math.Max(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var av = i < a.Length ? a[i] : 0;
            var bv = i < b.Length ? b[i] : 0;
            if (av != bv) return av > bv;
        }
        return false; // 相等不算新版本
    }

    private static int[] SplitVersion(string v)
    {
        if (string.IsNullOrWhiteSpace(v)) return Array.Empty<int>();
        var parts = v.Split('.');
        var nums = new List<int>(parts.Length);
        foreach (var p in parts)
        {
            var digits = new string(p.Where(char.IsDigit).ToArray());
            nums.Add(digits.Length == 0 ? 0 : int.Parse(digits));
        }
        return nums.ToArray();
    }

    private static string VersionOf(Assembly asm)
    {
        try
        {
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (!string.IsNullOrWhiteSpace(info?.InformationalVersion))
                return StripV(info.InformationalVersion.Split('+')[0]);
        }
        catch { }
        try
        {
            var v = asm.GetName().Version;
            if (v != null) return $"{v.Major}.{v.Minor}";
        }
        catch { }
        return "1.0";
    }

    private static HttpClient NewClient()
    {
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Config.UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}

/// <summary>一次可用的更新信息。</summary>
public sealed record UpdateInfo(string Version, string ZipUrl, long Size);

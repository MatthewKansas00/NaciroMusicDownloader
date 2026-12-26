using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace NaciroMusic.Core;

/// <summary>
/// 不实现 QQ 登录协议：拉起独立配置目录的 Edge/Chrome 让用户扫码，再用 CDP 抓 .qq.com cookie。
/// </summary>
public static class BrowserLogin
{
    private const string LoginUrl = "https://y.qq.com/";

    /// <summary>从系统拿一个真正随机的空闲高位端口（TcpListener 绑定 0 由内核分配）。</summary>
    private static int PickPort()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
        catch { return 0; }
    }

    private static readonly Dictionary<string, string[]> Candidates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["edge"] = new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        },
        ["chrome"] = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe"
        },
        // 常见国产 Chromium 内核浏览器：exe 名 + 常见安装路径（找不到时还会走注册表 App Paths / Uninstall）
        ["360se"] = new[]
        {
            @"C:\Program Files (x86)\360\360se6\Application\360se.exe",
            @"C:\Program Files\360\360se6\Application\360se.exe",
            @"C:\Users\Public\Desktop\360se.exe"
        },
        ["360chrome"] = new[]
        {
            @"C:\Program Files (x86)\360\360Chrome\Chrome\Application\360chrome.exe",
            @"C:\Program Files\360\360Chrome\Chrome\Application\360chrome.exe"
        },
        ["qqbrowser"] = new[]
        {
            @"C:\Program Files (x86)\Tencent\QQBrowser\QQBrowser.exe",
            @"C:\Program Files\Tencent\QQBrowser\QQBrowser.exe"
        },
        ["sogou"] = new[]
        {
            @"C:\Program Files (x86)\SogouExplorer\SogouExplorer.exe",
            @"C:\Program Files\SogouExplorer\SogouExplorer.exe"
        },
        ["liebao"] = new[]
        {
            @"C:\Program Files (x86)\liebao\liebao.exe",
            @"C:\Program Files\liebao\liebao.exe"
        },
        ["opera"] = new[]
        {
            @"C:\Program Files\Opera\opera.exe",
            @"C:\Program Files (x86)\Opera\opera.exe"
        },
        ["brave"] = new[]
        {
            @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe",
            @"C:\Program Files (x86)\BraveSoftware\Brave-Browser\Application\brave.exe"
        }
    };

    // 每种浏览器的 exe 名（用于 PATH / 注册表 App Paths / Uninstall 扫描）
    private static readonly (string kind, string exeName, string[] matchWords)[] KnownBrowsers =
    {
        ("edge", "msedge.exe", new[] { "Edge" }),
        ("chrome", "chrome.exe", new[] { "Chrome" }),
        ("360se", "360se.exe", new[] { "360安全", "360SE" }),
        ("360chrome", "360chrome.exe", new[] { "360极速", "360Chrome" }),
        ("qqbrowser", "QQBrowser.exe", new[] { "QQ浏览器", "QQBrowser" }),
        ("sogou", "SogouExplorer.exe", new[] { "搜狗", "Sogou" }),
        ("liebao", "liebao.exe", new[] { "猎豹", "liebao" }),
        ("opera", "opera.exe", new[] { "Opera" }),
        ("brave", "brave.exe", new[] { "Brave" })
    };

    private static readonly HttpClient Probe = new() { Timeout = TimeSpan.FromSeconds(2) };

    [SupportedOSPlatform("windows")]
    public static (string kind, string path) FindBrowser(string prefer = null)
    {
        // 优先级：显式偏好 > 系统默认浏览器 > Edge > Chrome > 其它国产 Chromium 浏览器
        // （国产浏览器绝大多数是 Chromium 内核，同样支持 --headless / CDP）

        // 1) 显式偏好（如果给的是已知浏览器种类）
        if (!string.IsNullOrEmpty(prefer) && Candidates.ContainsKey(prefer))
        {
            var p = Locate(prefer);
            if (!string.IsNullOrEmpty(p)) return (prefer, p);
        }

        // 2) 系统默认浏览器（读 http/https 关联的 ProgId -> open command）
        var def = DefaultBrowser();
        if (def.HasValue && File.Exists(def.Value.path) && IsUsable(def.Value.path))
            return (def.Value.kind, def.Value.path);

        // 3) Edge -> Chrome -> 其它国产浏览器，逐个查找
        var order = new List<string> { "edge", "chrome" };
        order.AddRange(KnownBrowsers.Select(b => b.kind).Where(k => k != "edge" && k != "chrome"));
        foreach (var kind in order)
        {
            var p = Locate(kind);
            if (!string.IsNullOrEmpty(p)) return (kind, p);
        }

        throw new AuthError("没找到可用的浏览器（Edge/Chrome/360/QQ/搜狗/猎豹等）。请改用扫码登录或粘贴 Cookie");
    }

    /// <summary>定位某一种浏览器：固定路径 -> PATH -> 注册表。</summary>
    [SupportedOSPlatform("windows")]
    private static string Locate(string kind)
    {
        if (!Candidates.TryGetValue(kind, out var _)) return null;
        foreach (var path in CandidatePaths(kind))
            if (File.Exists(path)) return path;
        var exeName = KnownBrowsers.First(b => b.kind == kind).exeName;
        var found = Which(Path.GetFileNameWithoutExtension(exeName));
        if (!string.IsNullOrEmpty(found)) return found;
        return FromRegistry(kind);
    }

    /// <summary>从注册表读取系统默认浏览器（http/https 关联的 ProgId -> open command 里的 exe）。</summary>
    [SupportedOSPlatform("windows")]
    private static (string kind, string path)? DefaultBrowser()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string progId = null;
        foreach (var scheme in new[] { "http", "https" })
        {
            try
            {
                using var uc = Registry.CurrentUser.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoice");
                progId = uc?.GetValue("ProgId") as string;
            }
            catch { }
            if (!string.IsNullOrEmpty(progId)) break;
        }
        if (string.IsNullOrEmpty(progId)) return null;

        var exe = ResolveProgIdExe(progId);
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return null;

        // 归类：按 exe 名识别是哪种浏览器（用于拿到 kind）
        var name = Path.GetFileNameWithoutExtension(exe);
        var kind = name.ToLowerInvariant() switch
        {
            "msedge" => "edge",
            "chrome" => "chrome",
            "360se" => "360se",
            "360chrome" => "360chrome",
            "qqbrowser" => "qqbrowser",
            "sogouexplorer" => "sogou",
            "liebao" => "liebao",
            "opera" => "opera",
            "brave" => "brave",
            _ => "default"
        };
        return (kind, exe);
    }

    /// <summary>从 Classes\<progId>\shell\open\command 里解析出 exe 路径（处理引号与参数）。</summary>
    [SupportedOSPlatform("windows")]
    private static string ResolveProgIdExe(string progId)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var cmd = baseKey.OpenSubKey($@"SOFTWARE\Classes\{progId}\shell\open\command");
                    var raw = cmd?.GetValue(null) as string;
                    if (string.IsNullOrEmpty(raw)) continue;
                    var exe = ExtractExeFromCommand(raw);
                    if (!string.IsNullOrEmpty(exe)) return exe;
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>从 "C:\path\a b.exe" --arg %1 这类 command 字符串里取出 exe 路径。</summary>
    private static string ExtractExeFromCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0) return null;
        int start = 0, end;
        if (command[0] == '"')
        {
            end = command.IndexOf('"', 1);
            if (end < 0) return null;
            start = 1;
        }
        else
        {
            end = command.IndexOf(' ', 1);
            if (end < 0) end = command.Length;
        }
        var path = command.Substring(start, end - start).Trim();
        return path.Length > 0 && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    /// <summary>Firefox 等非 Chromium 内核浏览器无法用 CDP/--headless 驱动，直接排除。</summary>
    private static bool IsUsable(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Equals("firefox", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Equals("iexplore", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>可能的安装路径：标准 Program Files 位置 + per-user 安装位置。</summary>
    private static IEnumerable<string> CandidatePaths(string kind)
    {
        foreach (var p in Candidates[kind]) yield return p;
        // per-user 安装位置（Edge / Chrome 常见，其它浏览器一般装 Program Files）
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) yield break;
        if (string.Equals(kind, "edge", StringComparison.OrdinalIgnoreCase))
            yield return Path.Combine(local, "Microsoft", "Edge", "Application", "msedge.exe");
        else if (string.Equals(kind, "chrome", StringComparison.OrdinalIgnoreCase))
            yield return Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe");
    }

    /// <summary>从注册表 App Paths / Uninstall 读取浏览器实际安装路径。</summary>
    [SupportedOSPlatform("windows")]
    private static string FromRegistry(string kind)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var info = KnownBrowsers.FirstOrDefault(b => b.kind == kind);
        var exeName = info.exeName ?? (kind == "edge" ? "msedge.exe" : "chrome.exe");
        try
        {
            using var appPaths = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            var p = appPaths?.GetValue(null) as string;
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
        }
        catch { }
        try
        {
            // 64 位系统下 32 位程序看的是 WOW6432Node
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    try
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                        using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                        if (uninstall == null) continue;
                        foreach (var sub in uninstall.GetSubKeyNames())
                        {
                            using var key = uninstall.OpenSubKey(sub);
                            if (key == null) continue;
                            var display = key.GetValue("DisplayName") as string;
                            if (string.IsNullOrEmpty(display)) continue;
                            bool match = info.matchWords.Any(w =>
                                display.Contains(w, StringComparison.OrdinalIgnoreCase));
                            if (!match) continue;
                            var install = key.GetValue("InstallLocation") as string;
                            if (string.IsNullOrEmpty(install)) continue;
                            var exe = Path.Combine(install, "Application", exeName);
                            if (File.Exists(exe)) return exe;
                            exe = Path.Combine(install, exeName);
                            if (File.Exists(exe)) return exe;
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        return null;
    }

    private static string Which(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in new[] { ".exe", ".cmd", "" })
            {
                var candidate = Path.Combine(dir.Trim('"'), name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool PortOpen(int port)
    {
        try { return Probe.GetAsync($"http://127.0.0.1:{port}/json/version").GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK; }
        catch { return false; }
    }

    private static List<JsonObject> Targets(int port)
    {
        try
        {
            var text = Probe.GetStringAsync($"http://127.0.0.1:{port}/json/list").GetAwaiter().GetResult();
            return Jsonx.Objects(JsonNode.Parse(text)).ToList();
        }
        catch { return new List<JsonObject>(); }
    }

    private static List<JsonObject> CookiesViaCdp(int port)
    {
        var targets = Targets(port).Where(t => Jsonx.Str(t, "type") == "page").ToList();
        if (targets.Count == 0) return new List<JsonObject>();
        var preferred = targets.FirstOrDefault(t => Jsonx.Str(t, "url").Contains("qq.com")) ?? targets[0];
        var wsUrl = Jsonx.Str(preferred, "webSocketDebuggerUrl");
        if (string.IsNullOrEmpty(wsUrl)) return new List<JsonObject>();

        var merged = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "http://127.0.0.1");
        try { ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None).GetAwaiter().GetResult(); }
        catch { return new List<JsonObject>(); }

        try
        {
            var commands = new[]
            {
                new JsonObject { ["id"] = 1, ["method"] = "Storage.getCookies", ["params"] = new JsonObject() },
                new JsonObject { ["id"] = 2, ["method"] = "Network.getCookies", ["params"] = new JsonObject() }
            };
            foreach (var cmd in commands)
                Send(ws, Jsonx.Stringify(cmd));

            var pending = new HashSet<int> { 1, 2 };
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (pending.Count > 0 && DateTime.UtcNow < deadline)
            {
                var text = Receive(ws, deadline);
                if (string.IsNullOrEmpty(text)) break;
                var msg = Jsonx.Parse(text);
                var id = Jsonx.Int(msg, "id");
                if (!pending.Contains(id)) continue;
                pending.Remove(id);
                foreach (var c in Jsonx.Objects((msg["result"] as JsonObject)?["cookies"]))
                {
                    var key = Jsonx.Str(c, "domain") + "\u0000" + Jsonx.Str(c, "name");
                    merged[key] = c;
                }
            }
        }
        finally
        {
            try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).GetAwaiter().GetResult(); } catch { }
        }
        return merged.Values.ToList();
    }

    private static void Send(ClientWebSocket ws, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static string Receive(ClientWebSocket ws, DateTime deadline)
    {
        try
        {
            var remain = deadline - DateTime.UtcNow;
            if (remain <= TimeSpan.Zero) return "";
            using var cts = new CancellationTokenSource(remain);
            var buffer = new byte[128 * 1024];
            var sb = new StringBuilder();
            WebSocketReceiveResult result;
            do
            {
                result = ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).GetAwaiter().GetResult();
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            } while (!result.EndOfMessage);
            return sb.ToString();
        }
        catch { return ""; }
    }

    private static Dictionary<string, string> Harvest(int port, string domainSuffix)
    {
        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in CookiesViaCdp(port))
        {
            var domain = Jsonx.Str(c, "domain").TrimStart('.');
            var name = Jsonx.Str(c, "name");
            var value = Jsonx.Str(c, "value");
            if (domain.EndsWith(domainSuffix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(name)
                && (!string.IsNullOrEmpty(value) || !jar.ContainsKey(name)))
                jar[name] = value;
        }
        return jar;
    }

    private static bool HasLogin(Dictionary<string, string> jar)
        => jar.ContainsKey("qm_keyst") || jar.ContainsKey("qqmusic_key");

    private static bool HasNetEaseLogin(Dictionary<string, string> jar)
        => jar.ContainsKey("MUSIC_U") || jar.ContainsKey("MUSIC_U_M");

    // 端口改为系统随机分配后，无法再「扫固定端口找上一次残留的浏览器登录态」。
    // 登录态一律走 AuthStore（DPAPI 加密的 session.bin / netease/session.bin），
    // 这里保留方法签名（供 Auth/NetEaseAuth 调用链复用），但始终返回 null，直接走正常登录流程。
    public static Dictionary<string, string> ExistingLogin(string prefer = null) => null;

    public static Dictionary<string, string> NetEaseExistingLogin() => null;

    public static Dictionary<string, string> QrLogin(string prefer = null, int timeoutSec = 300,
        Action<int> onTick = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new AuthError("浏览器登录目前只实现了 Windows 路径，请改用扫码登录或粘贴 Cookie");
        return Login(Config.BrowserProfile, LoginUrl, prefer, "qq.com", HasLogin, timeoutSec, onTick);
    }

    /// <summary>
    /// 网易云扫码登录常被服务端风控拒绝（8821，要求切换登录方式）：
    /// 拉起独立配置目录的 Edge/Chrome 打开 music.163.com 让用户在真实浏览器里登录，再用 CDP 抓 163.com cookie。
    /// </summary>
    public static Dictionary<string, string> NetEaseLogin(string prefer = null, int timeoutSec = 300,
        Action<int> onTick = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new AuthError("浏览器登录目前只实现了 Windows 路径，请改用扫码登录或粘贴 Cookie");
        var profile = Path.Combine(Config.BrowserProfile, "netease");
        return Login(profile, "https://music.163.com/", prefer, "163.com", HasNetEaseLogin, timeoutSec, onTick);
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, string> Login(string profileDir, string loginUrl, string prefer,
        string domainSuffix, Func<Dictionary<string, string>, bool> hasLogin, int timeoutSec, Action<int> onTick)
    {
        Config.EnsureDirs();
        var (_, exe) = FindBrowser(prefer);
        Directory.CreateDirectory(profileDir);
        var port = PickPort();
        if (port == 0) throw new AuthError("没有可用的调试端口，请关闭其它带调试端口的浏览器后重试");

        var args = new[]
        {
            exe, $"--remote-debugging-port={port}", "--remote-allow-origins=*",
            $"--user-data-dir={profileDir}", "--no-first-run",
            "--no-default-browser-check", "--disable-extensions", "--disable-features=Translate", loginUrl
        };
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args.Skip(1)) start.ArgumentList.Add(arg);

        // Process.Start 本身也可能抛异常（找不到 exe、被安全软件拦截等），此时也要清理掉已建的 profile。
        Process proc = null;
        var begun = DateTime.UtcNow;
        try
        {
            proc = Process.Start(start);
            if (proc == null) throw new AuthError("浏览器启动失败");

            var ready = false;
            for (var i = 0; i < 80; i++)
            {
                if (PortOpen(port)) { ready = true; break; }
                if (proc.HasExited) throw new AuthError("浏览器启动失败（可能已有相同用户目录的实例在运行）");
                Thread.Sleep(250);
            }
            if (!ready) throw new AuthError("浏览器调试端口没起来");

            while ((DateTime.UtcNow - begun).TotalSeconds < timeoutSec)
            {
                var jar = Harvest(port, domainSuffix);
                if (hasLogin(jar)) return jar;
                onTick?.Invoke((int)(DateTime.UtcNow - begun).TotalSeconds);
                Thread.Sleep(2000);
            }
            throw new AuthError($"等待扫码超时（{timeoutSec}s），请重试或在浏览器里完成登录后再跑一次");
        }
        finally
        {
            try { proc?.Kill(true); } catch { }
            try { proc?.WaitForExit(2000); } catch { }
            // 独立的浏览器 profile 里会落下一份明文 Chromium cookie 库（等于登录凭证多留了一份未加密副本）。
            // 登录完成后尽力删除，凭证只保留在 DPAPI 加密的 session.bin 里；删不掉（文件被短暂锁）时重试几次。
            TryDeleteProfile(profileDir);
        }
    }

    /// <summary>尽力删除浏览器临时 profile：文件锁可能让首次删除失败，重试 1–2 次后再放弃。</summary>
    private static void TryDeleteProfile(string profileDir)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(profileDir)) Directory.Delete(profileDir, recursive: true);
                return;
            }
            catch { Thread.Sleep(300); }
        }
    }
}

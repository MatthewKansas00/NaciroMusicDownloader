using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 网易云网页扫码登录（软件内显示二维码，不需要切窗口）：
/// 后台拉起一个无窗口的 Edge/Chrome（--headless=new）打开 music.163.com，用 CDP 点开登录弹窗，
/// 把页面里真实渲染出来的二维码用 CDP 区域截图取回来显示；页面自己在浏览器环境里轮询，
/// 软件只要从浏览器里读 cookie，出现 MUSIC_U 就登录成功。
/// 直连 unikey/qrcode 接口会被网易云风控拦截（8821），走真实浏览器页面可避开。
/// </summary>
public sealed class NetEaseBrowserQrSession : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private readonly Process _proc;
    private readonly ClientWebSocket _ws;
    private readonly string _profileDir;
    private readonly int _timeoutSec;

    // CDP 消息接收：独立后台线程持续读，命令只在队列上等超时；
    // 绝不对 ReceiveAsync 使用取消令牌——.NET 里取消接收会把整个 WebSocket 置为 Aborted。
    private readonly object _sync = new();
    private readonly Queue<string> _inbox = new();
    private Exception _closed;

    private DateTime _startedAt = DateTime.UtcNow;
    private DateTime _lastRefresh = DateTime.UtcNow;
    private DateTime _lastClick = DateTime.MinValue;
    private int _cmdId;
    private int _refreshCount;
    private bool _disposed;
    private Dictionary<string, string> _cookies;

    /// <summary>当前二维码 PNG（CDP 截图裁剪，约 300x300）。</summary>
    public byte[] QrPng { get; private set; } = Array.Empty<byte>();

    /// <summary>二维码图片每次变化（刷新）时递增。</summary>
    public int QrVersion { get; private set; }

    public string Hint { get; private set; } = "请用网易云音乐 App 扫描二维码登录";
    public string Message { get; private set; } = "";

    private NetEaseBrowserQrSession(Process proc, ClientWebSocket ws, string profileDir, int timeoutSec)
    {
        _proc = proc;
        _ws = ws;
        _profileDir = profileDir;
        _timeoutSec = Math.Max(60, timeoutSec);
        var reader = new Thread(ReadLoop) { IsBackground = true, Name = "naciro-cdp-reader" };
        reader.Start();
    }

    // ------------------------------------------------------------------ 启动
    [SupportedOSPlatform("windows")]
    public static NetEaseBrowserQrSession Start(string prefer = null, int timeoutSec = 180)
    {
        Config.EnsureDirs();
        string kind, exe;
        try { (kind, exe) = BrowserLogin.FindBrowser(prefer); }
        catch (AuthError)
        {
            throw new AuthError("没找到可用的浏览器，无法在软件内显示网易云网页二维码，请改用「浏览器登录」或粘贴 Cookie");
        }

        var profile = Path.Combine(Path.GetTempPath(), "naciro-neqr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var port = FreePort();
        var ua = NormalUserAgent(exe, kind);

        Process proc = null;
        ClientWebSocket ws = null;
        try
        {
            // 优先用 --headless=new；旧版/精简版浏览器可能不支持，进程会立刻退出，改用旧式 --headless 再试一次
            proc = Launch(exe, port, profile, ua, "--headless=new");
            var code0 = 0;
            var exitedFast = proc.HasExited;
            if (exitedFast) { try { code0 = proc.ExitCode; } catch { } }
            if (exitedFast)
            {
                try { proc.Kill(true); } catch { }
                try { proc.Dispose(); } catch { }
                proc = Launch(exe, port, profile, ua, "--headless");
            }

            var ready = false;
            for (var i = 0; i < 80; i++)
            {
                if (proc.HasExited)
                {
                    int code = 0;
                    try { code = proc.ExitCode; } catch { }
                    var why = code != 0 ? $"（退出码 {code}）" : "（进程被提前终止）";
                    throw new AuthError(
                        $"后台无窗口浏览器被阻止运行{why}，常见原因是安全软件（360、火绒、杀毒等）拦截了无窗口浏览器。"
                        + "请改用「浏览器登录」（会弹出可见的浏览器窗口，一般不会被拦），或「粘贴 Cookie」完成登录。");
                }
                try
                {
                    var text = Http.GetStringAsync($"http://127.0.0.1:{port}/json/version").GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(text)) { ready = true; break; }
                }
                catch { }
                Thread.Sleep(250);
            }
            if (!ready) throw new AuthError("后台浏览器初始化超时，请重试或改用「浏览器登录」");

            var wsUrl = WaitForPageTarget(port);
            if (string.IsNullOrEmpty(wsUrl)) throw new AuthError("没有找到网易云登录页，请重试");

            ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", "http://127.0.0.1");
            ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None).GetAwaiter().GetResult();

            var session = new NetEaseBrowserQrSession(proc, ws, profile, timeoutSec);
            session.Open();
            return session;
        }
        catch
        {
            try { ws?.Dispose(); } catch { }
            try { if (proc != null && !proc.HasExited) proc.Kill(true); } catch { }
            try { if (Directory.Exists(profile)) Directory.Delete(profile, true); } catch { }
            throw;
        }
    }

    private static Process Launch(string exe, int port, string profile, string ua, string headlessMode)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[]
        {
            headlessMode, "--no-first-run", "--no-default-browser-check", "--disable-extensions",
            "--disable-features=Translate", "--mute-audio",
            "--disable-background-networking", "--disable-component-update", "--disable-sync",
            "--disable-default-apps", "--no-service-autorun",
            $"--remote-debugging-port={port}", "--remote-allow-origins=*",
            $"--user-data-dir={profile}", "--window-size=1100,860",
            $"--user-agent={ua}", "https://music.163.com/"
        })
            psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new AuthError("后台浏览器启动失败，请重试或改用「浏览器登录」");
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string WaitForPageTarget(int port)
    {
        string fallback = null;
        for (var i = 0; i < 60; i++)
        {
            try
            {
                var text = Http.GetStringAsync($"http://127.0.0.1:{port}/json/list").GetAwaiter().GetResult();
                if (JsonNode.Parse(text) is JsonArray arr)
                {
                    foreach (var t in arr)
                    {
                        if (t is not JsonObject target) continue;
                        if (Jsonx.Str(target, "type") != "page") continue;
                        var ws = Jsonx.Str(target, "webSocketDebuggerUrl");
                        if (string.IsNullOrEmpty(ws)) continue;
                        if (Jsonx.Str(target, "url").Contains("music.163.com", StringComparison.OrdinalIgnoreCase)) return ws;
                        fallback ??= ws;
                    }
                }
            }
            catch { }
            Thread.Sleep(250);
        }
        return fallback;
    }

    private static string NormalUserAgent(string exe, string kind)
    {
        var major = 130;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            if (v.ProductMajorPart > 0) major = v.ProductMajorPart;
            else if (v.FileMajorPart > 0) major = v.FileMajorPart;
        }
        catch { }
        var ua = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36";
        if (string.Equals(kind, "edge", StringComparison.OrdinalIgnoreCase)) ua += $" Edg/{major}.0.0.0";
        return ua;
    }

    // ------------------------------------------------------------------ 打开网页登录弹窗并取二维码
    private void Open()
    {
        Cmd("Page.enable", new JsonObject());
        Cmd("Runtime.enable", new JsonObject());

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(25, Math.Min(60, _timeoutSec / 2)));
        byte[] png = null;
        while (DateTime.UtcNow < deadline)
        {
            var st = ReadPageState();
            if (st != null)
            {
                if (st["canvas"]?.GetValue<bool>() ?? false)
                {
                    png = CaptureQr();
                    if (png != null) break;
                }
                else if (st["login"]?.GetValue<bool>() ?? false)
                {
                    // 弹窗没开或刚被关掉：点击登录入口（4 秒内不重复点）
                    if ((DateTime.UtcNow - _lastClick).TotalSeconds > 4) ClickLogin();
                }
            }
            Thread.Sleep(400);
        }
        if (png == null || png.Length == 0)
            throw new AuthError("网易云网页登录框没有出现二维码，请重试或改用「浏览器登录」");
        SetQr(png);
        _startedAt = DateTime.UtcNow;
        _lastRefresh = DateTime.UtcNow;
    }

    private void ClickLogin()
    {
        _lastClick = DateTime.UtcNow;
        Eval("(() => { const a = document.querySelector('a[data-action=login]'); if (a) a.click(); return '1'; })()");
    }

    private byte[] CaptureQr()
    {
        var rectRaw = Eval(@"(() => {
  const c = document.querySelector('.mrc-modal canvas');
  if (!c) return '';
  const r = c.getBoundingClientRect();
  if (r.width < 40 || r.height < 40) return '';
  return JSON.stringify({ x: r.x + window.scrollX, y: r.y + window.scrollY, w: r.width, h: r.height });
})()");
        if (string.IsNullOrEmpty(rectRaw)) return null;
        JsonObject rect;
        try { rect = JsonNode.Parse(rectRaw) as JsonObject; } catch { return null; }
        if (rect == null) return null;
        var x = Num(rect["x"]);
        var y = Num(rect["y"]);
        var w = Num(rect["w"]);
        var h = Num(rect["h"]);
        if (w < 40 || h < 40) return null;
        const double pad = 2;
        var clip = new JsonObject
        {
            ["x"] = Math.Max(0, x - pad), ["y"] = Math.Max(0, y - pad),
            ["width"] = w + pad * 2, ["height"] = h + pad * 2, ["scale"] = 2
        };
        var res = Cmd("Page.captureScreenshot",
            new JsonObject { ["format"] = "png", ["clip"] = clip, ["captureBeyondViewport"] = false }, 12000);
        var data = res?["data"]?.GetValue<string>();
        if (string.IsNullOrEmpty(data)) return null;
        try { return Convert.FromBase64String(data); } catch { return null; }
    }

    private JsonObject ReadPageState()
    {
        var raw = Eval(@"(() => {
  const vis = e => !!(e && (e.offsetWidth || e.offsetHeight || e.getClientRects().length));
  const c = document.querySelector('.mrc-modal canvas');
  const m = document.querySelector('.mrc-modal-container');
  const a = document.querySelector('a[data-action=login]');
  return JSON.stringify({
    login: !!a,
    canvas: !!c && vis(c),
    modal: !!m && vis(m),
    text: m ? (m.innerText || '').replace(/\s+/g, ' ').slice(0, 300) : ''
  });
})()");
        if (string.IsNullOrEmpty(raw)) return null;
        try { return JsonNode.Parse(raw) as JsonObject; } catch { return null; }
    }

    private void SetQr(byte[] png)
    {
        if (png == null || png.Length == 0) return;
        if (QrPng.Length > 0 && QrPng.AsSpan().SequenceEqual(png)) return;
        QrPng = png;
        QrVersion++;
    }

    // ------------------------------------------------------------------ 轮询
    /// <summary>
    /// 查浏览器 cookie 与页面扫码状态。登录成功后 ToCookies 里就是完整 163.com cookie。
    /// </summary>
    public QrLoginState Poll()
    {
        if (_disposed) return QrLoginState.Failed;
        if ((DateTime.UtcNow - _startedAt).TotalSeconds > _timeoutSec)
        {
            Message = "二维码已过期，请点击刷新";
            return QrLoginState.Failed;
        }
        try
        {
            if (TryCollectLogin(out var jar))
            {
                _cookies = jar;
                Message = "登录成功";
                return QrLoginState.Success;
            }

            var st = ReadPageState();
            if (st == null) return QrLoginState.Waiting;

            if (!(st["canvas"]?.GetValue<bool>() ?? false))
            {
                if (st["login"]?.GetValue<bool>() ?? false)
                {
                    if ((DateTime.UtcNow - _lastClick).TotalSeconds > 4) ClickLogin();
                }
                return QrLoginState.Waiting;
            }

            var text = st["text"]?.GetValue<string>() ?? "";
            if (text.Contains("失效") || text.Contains("过期"))
            {
                return TryRefreshQr() ? QrLoginState.Waiting : QrLoginState.Failed;
            }

            var png = CaptureQr();
            if (png != null) SetQr(png);

            if (text.Contains("扫描成功") || text.Contains("扫码成功") || text.Contains("请在手机")
                || text.Contains("确认登录") || text.Contains("已扫描"))
            {
                Message = "已扫描，请在手机上确认登录";
                return QrLoginState.Scanned;
            }
            Message = "";
            return QrLoginState.Waiting;
        }
        catch (Exception exc)
        {
            Message = _closed != null || exc is WebSocketException || exc is InvalidOperationException
                ? "后台浏览器登录会话已断开，请点击刷新重试"
                : "浏览器登录会话异常：" + exc.Message;
            return QrLoginState.Failed;
        }
    }

    private bool TryRefreshQr()
    {
        if (_refreshCount >= 4)
        {
            Message = "二维码已过期，请点击刷新";
            return false;
        }
        if ((DateTime.UtcNow - _lastRefresh).TotalSeconds < 4) return true;
        _refreshCount++;
        _lastRefresh = DateTime.UtcNow;
        try
        {
            Cmd("Page.reload", new JsonObject { ["ignoreCache"] = true }, 5000);
            Thread.Sleep(1200);
            for (var i = 0; i < 25; i++)
            {
                var st = ReadPageState();
                if (st != null)
                {
                    if (st["canvas"]?.GetValue<bool>() ?? false)
                    {
                        var png = CaptureQr();
                        if (png != null)
                        {
                            SetQr(png);
                            Message = "";
                            return true;
                        }
                    }
                    else if (st["login"]?.GetValue<bool>() ?? false)
                    {
                        ClickLogin();
                    }
                }
                Thread.Sleep(400);
            }
        }
        catch { }
        return true;
    }

    private bool TryCollectLogin(out Dictionary<string, string> jar)
    {
        jar = null;
        var res = Cmd("Network.getAllCookies", new JsonObject(), 8000);
        if (res?["cookies"] is not JsonArray arr) return false;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in arr)
        {
            if (c is not JsonObject cookie) continue;
            var domain = (Jsonx.Str(cookie, "domain") ?? "").TrimStart('.');
            if (!domain.EndsWith("163.com", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Jsonx.Str(cookie, "name");
            if (string.IsNullOrEmpty(name)) continue;
            map[name] = Jsonx.Str(cookie, "value") ?? "";
        }
        var hasKey = (map.TryGetValue("MUSIC_U", out var mu) && !string.IsNullOrEmpty(mu))
                     || (map.TryGetValue("MUSIC_U_M", out var mum) && !string.IsNullOrEmpty(mum));
        if (!hasKey) return false;
        jar = map;
        return true;
    }

    // ------------------------------------------------------------------ 保存凭证
    /// <summary>用拿到的 cookie 调账号接口校验并写入 netease/session.bin，返回写入的文件路径。</summary>
    public string Save()
    {
        if (_cookies == null || _cookies.Count == 0) throw new AuthError("还没有拿到网易云登录凭证");
        using var client = NetEaseClient.FromCookies(_cookies, "");
        JsonObject info;
        try { info = client.AccountInfo(); }
        catch (NaciroError exc) { throw new AuthError($"网易云登录校验失败：{exc.Message}"); }
        var uid = Jsonx.Str(info, "user_id");
        if (string.IsNullOrEmpty(uid)) throw new AuthError("网易云还没有完成登录，请重新扫码");
        var nick = Jsonx.Str(info, "nick");
        if (_cookies.ContainsKey("MUSIC_U_M") && !_cookies.ContainsKey("MUSIC_U"))
            _cookies["MUSIC_U"] = _cookies["MUSIC_U_M"];
        return NetEaseAuth.Save(_cookies, uid, "webqr", nick);
    }

    // ------------------------------------------------------------------ CDP
    private void ReadLoop()
    {
        var buffer = new byte[256 * 1024];
        try
        {
            while (true)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = _ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None)
                        .GetAwaiter().GetResult();
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        MarkClosed(new WebSocketException("后台浏览器连接已关闭"));
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.ToArray());
                lock (_sync)
                {
                    _inbox.Enqueue(text);
                    Monitor.PulseAll(_sync);
                }
            }
        }
        catch (Exception exc)
        {
            MarkClosed(exc);
        }
    }

    private void MarkClosed(Exception reason)
    {
        lock (_sync)
        {
            _closed ??= reason;
            Monitor.PulseAll(_sync);
        }
    }

    private void SendRaw(string text)
    {
        if (_ws.State != WebSocketState.Open)
            throw new WebSocketException("后台浏览器连接已断开");
        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception exc)
        {
            MarkClosed(exc);
            throw;
        }
    }

    private JsonObject Cmd(string method, JsonObject @params, int timeoutMs = 8000)
    {
        var id = Interlocked.Increment(ref _cmdId);
        var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = @params ?? new JsonObject() };
        SendRaw(msg.ToJsonString());
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var text = Receive(deadline);
            if (text == null) break;
            JsonNode node;
            try { node = JsonNode.Parse(text); } catch { continue; }
            if (node is not JsonObject reply || Jsonx.Int(reply, "id") != id) continue;
            return reply["result"] as JsonObject;
        }
        return null;
    }

    private string Eval(string expression, int timeoutMs = 6000)
    {
        var res = Cmd("Runtime.evaluate", new JsonObject
        {
            ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true
        }, timeoutMs);
        if (res == null || res["exceptionDetails"] != null) return "";
        return res["result"]?["value"]?.ToString() ?? "";
    }

    private string Receive(DateTime deadline)
    {
        lock (_sync)
        {
            while (true)
            {
                if (_inbox.Count > 0) return _inbox.Dequeue();
                if (_closed != null) return null;
                var remain = deadline - DateTime.UtcNow;
                if (remain <= TimeSpan.Zero) return null;
                var ms = (int)Math.Ceiling(remain.TotalMilliseconds);
                if (ms <= 0 || !Monitor.Wait(_sync, ms)) return null;
            }
        }
    }

    private static double Num(JsonNode node)
    {
        if (node == null) return 0;
        return double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value : 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _ws?.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(300); } catch { }
        try { _ws?.Dispose(); } catch { }
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(true); } catch { }
        try { _proc?.Dispose(); } catch { }
        try { if (!string.IsNullOrEmpty(_profileDir) && Directory.Exists(_profileDir)) Directory.Delete(_profileDir, true); } catch { }
    }
}

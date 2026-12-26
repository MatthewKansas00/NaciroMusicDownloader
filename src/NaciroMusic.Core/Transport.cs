using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

public sealed class RateLimiter
{
    private readonly object _lock = new();
    private readonly double _rps;
    private readonly int _burst;
    private double _tokens;
    private DateTimeOffset _last;

    public RateLimiter(double rps = 4.0, int burst = 8)
    {
        _rps = Math.Max(rps, 0.1);
        _burst = Math.Max(burst, 1);
        _tokens = _burst;
        _last = DateTimeOffset.UtcNow;
    }

    public void Acquire()
    {
        lock (_lock)
        {
            while (true)
            {
                var now = DateTimeOffset.UtcNow;
                _tokens = Math.Min(_burst, _tokens + (now - _last).TotalSeconds * _rps);
                _last = now;
                if (_tokens >= 1) { _tokens -= 1; return; }
                Thread.Sleep(TimeSpan.FromSeconds(Math.Min((1 - _tokens) / _rps, 1.0)));
            }
        }
    }
}

/// <summary>一个长连接 HttpClient + 令牌桶 + 重试 + 多请求合并。</summary>
public sealed class Transport : IDisposable
{
    public const string Endpoint = "https://u.y.qq.com/cgi-bin/musicu.fcg";

    // 注册 GBK(936) 等代码页，否则 GetJson 里对非 UTF-8 响应的 GBK 兜底在 .NET (Core) 下会抛
    // NotSupportedException 被吞掉、静默退回 UTF-8，等于 GBK 兜底从未生效。注册一次即可，线程安全。
    static Transport()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 16,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    });

    private static readonly JsonObject BaseComm = new()
    {
        ["cv"] = 4747474, ["ct"] = 24, ["format"] = "json",
        ["inCharset"] = "utf-8", ["outCharset"] = "utf-8", ["notice"] = 0,
        ["platform"] = "yqq.json", ["needNewCode"] = 1,
        ["g_tk_new_20200303"] = 5381, ["g_tk"] = 5381
    };

    private readonly Dictionary<string, string> _cookies;
    private volatile string _cookieHeader;
    private readonly Random _rng = new();

    public string Uin { get; }
    public double Timeout { get; }
    public int Retries { get; }
    public RateLimiter Limiter { get; }
    public HttpClient Client => SharedClient;

    public Transport(Dictionary<string, string> cookies = null, string uin = "0",
        double? rps = null, int? burst = null, double? timeout = null, int? retries = null)
    {
        _cookies = cookies == null ? new(StringComparer.Ordinal) : new Dictionary<string, string>(cookies, StringComparer.Ordinal);
        _cookieHeader = HeaderOf(_cookies);
        Uin = NormUin(uin);
        if (string.IsNullOrEmpty(Uin)) Uin = "0";
        Timeout = timeout ?? Config.DefaultTimeout;
        Retries = Math.Max(retries ?? Config.DefaultRetries, 0);
        Limiter = new RateLimiter(rps ?? Config.DefaultRps, burst ?? Config.DefaultBurst);
    }

    private static string HeaderOf(Dictionary<string, string> jar)
        => string.Join("; ", jar.Where(kv => !string.IsNullOrEmpty(kv.Key)).Select(kv => $"{kv.Key}={kv.Value}"));

    /// <summary>当前 cookie 的快照（续期判断、保存用）。</summary>
    public Dictionary<string, string> CookieSnapshot()
    {
        lock (_cookies) return new Dictionary<string, string>(_cookies, StringComparer.Ordinal);
    }

    /// <summary>登录态续期后原地换掉内存里的 cookie，已建好的连接池可继续使用，无需重建客户端。</summary>
    public void UpdateCookies(Dictionary<string, string> cookies)
    {
        if (cookies == null) return;
        lock (_cookies)
        {
            foreach (var kv in cookies)
                if (!string.IsNullOrEmpty(kv.Key)) _cookies[kv.Key] = kv.Value ?? "";
            _cookieHeader = HeaderOf(_cookies);
        }
    }

    public static string NormUin(object uin)
    {
        var s = (uin?.ToString() ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith('o')) s = s[1..];
        s = s.TrimStart('0');
        return s.All(char.IsDigit) ? s : "";
    }

    private HttpRequestMessage Request(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", Config.UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (!string.IsNullOrEmpty(_cookieHeader))
            req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        return req;
    }

    private async Task Backoff(int attempt)
    {
        var ms = Math.Min(400 * Math.Pow(2, attempt) + _rng.NextDouble() * 200, 4000);
        await Task.Delay((int)ms);
    }

    private JsonObject Payload(IReadOnlyList<(string module, string method, Dictionary<string, object> param)> calls)
    {
        var comm = (JsonObject)Jsonx.Clone(BaseComm);
        comm["uin"] = Uin;
        var body = new JsonObject { ["comm"] = comm };
        for (var i = 0; i < calls.Count; i++)
        {
            var (module, method, param) = calls[i];
            var p = new JsonObject();
            if (param != null)
                foreach (var kv in param) p[kv.Key] = ToNode(kv.Value);
            body[$"req_{i + 1}"] = new JsonObject
            {
                ["module"] = module, ["method"] = method, ["param"] = p
            };
        }
        return body;
    }

    private static JsonNode ToNode(object v) => v switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        IEnumerable<string> list => new JsonArray(list.Select(x => (JsonNode)JsonValue.Create(x)).ToArray()),
        IEnumerable<int> list => new JsonArray(list.Select(x => (JsonNode)JsonValue.Create(x)).ToArray()),
        IEnumerable<Dictionary<string, object>> list => new JsonArray(list.Select(x =>
        {
            var o = new JsonObject();
            foreach (var kv in x) o[kv.Key] = ToNode(kv.Value);
            return (JsonNode)o;
        }).ToArray()),
        _ => JsonValue.Create(v.ToString())
    };

    public List<JsonObject> CallMany(IReadOnlyList<(string module, string method, Dictionary<string, object> param)> calls)
    {
        if (calls.Count == 0) return new List<JsonObject>();
        var payload = Payload(calls);
        var json = Jsonx.Stringify(payload);
        Limiter.Acquire();
        JsonObject data = null;
        for (var attempt = 0; attempt <= Retries; attempt++)
        {
            try
            {
                using var req = Request(HttpMethod.Post, Endpoint);
                req.Content = new StringContent(json, new UTF8Encoding(false), "application/json");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Timeout));
                using var resp = SharedClient.SendAsync(req, cts.Token).GetAwaiter().GetResult();
                if ((int)resp.StatusCode >= 500) throw new NetworkError($"HTTP {(int)resp.StatusCode}");
                var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                resp.EnsureSuccessStatusCode();
                data = Jsonx.Parse(text);
                break;
            }
            catch (Exception exc) when (exc is HttpRequestException or TaskCanceledException or JsonException or NetworkError)
            {
                if (attempt >= Retries) throw new NetworkError($"请求失败: {exc.Message}", exc);
                Backoff(attempt).GetAwaiter().GetResult();
            }
        }

        var outer = Jsonx.Int(data, "code");
        var results = new List<JsonObject>();
        for (var i = 0; i < calls.Count; i++)
        {
            var (module, method, _) = calls[i];
            var node = data.TryGetPropertyValue($"req_{i + 1}", out var n) && n is JsonObject o ? o : new JsonObject();
            if (outer != 0 && node.Count == 0) throw new ApiError(module, method, outer, data);
            results.Add(node);
        }
        return results;
    }

    public JsonObject Call(string module, string method, Dictionary<string, object> param = null)
        => CallMany(new[] { (module, method, param ?? new Dictionary<string, object>()) })[0];

    public JsonObject GetJson(string url, Dictionary<string, object> query)
    {
        Limiter.Acquire();
        if (query != null && query.Count > 0)
            url += (url.Contains('?') ? "&" : "?") + string.Join("&", query.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value?.ToString() ?? "")}"));
        for (var attempt = 0; attempt <= Retries; attempt++)
        {
            try
            {
                using var req = Request(HttpMethod.Get, url);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Timeout));
                using var resp = SharedClient.SendAsync(req, cts.Token).GetAwaiter().GetResult();
                resp.EnsureSuccessStatusCode();
                var bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                string text;
                try { text = new UTF8Encoding(false, false).GetString(bytes); }
                catch (DecoderFallbackException)
                {
                    try { text = Encoding.GetEncoding(936).GetString(bytes); }
                    catch { text = Encoding.UTF8.GetString(bytes); }
                }
                return Jsonx.Parse(text);
            }
            catch (Exception exc) when (exc is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (attempt >= Retries) throw new NetworkError($"请求失败: {exc.Message}", exc);
                Backoff(attempt).GetAwaiter().GetResult();
            }
        }
        throw new NetworkError("请求失败");
    }

    public void Dispose() { /* HttpClient 为进程级单例，不在此释放 */ }
}

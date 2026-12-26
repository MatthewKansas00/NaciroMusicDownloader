using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>磁盘缓存：key 做 SHA1 前 24 位命名，带 TTL，与 Python 版同目录同格式。</summary>
public sealed class DiskCache
{
    private readonly string _root;

    public DiskCache(string root = null)
    {
        _root = string.IsNullOrEmpty(root) ? Config.CacheDir : root;
        Directory.CreateDirectory(_root);
    }

    private string PathFor(string key)
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        return System.IO.Path.Combine(_root, hash + ".json");
    }

    public JsonNode Get(string key, double ttl)
    {
        var path = PathFor(key);
        try
        {
            if (!File.Exists(path)) return null;
            if (ttl >= 0 && (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds > ttl) return null;
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            return node?["v"]?.DeepClone();
        }
        catch { return null; }
    }

    public void Set(string key, JsonNode value)
    {
        var path = PathFor(key);
        var tmp = System.IO.Path.ChangeExtension(path, ".tmp");
        try
        {
            var payload = new JsonObject { ["k"] = key, ["v"] = value?.DeepClone() };
            File.WriteAllText(tmp, Jsonx.Stringify(payload), new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
        catch { /* 缓存失败不影响主流程 */ }
    }

    public void Drop(string key)
    {
        try { File.Delete(PathFor(key)); } catch { }
    }

    public int Clear()
    {
        var n = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
            {
                try { File.Delete(file); n++; } catch { }
            }
        }
        catch { }
        return n;
    }
}

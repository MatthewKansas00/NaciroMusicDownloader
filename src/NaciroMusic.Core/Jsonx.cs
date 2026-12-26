using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>JSON 小工具：把 Python 里随意的 dict/get 习惯收敛成一组显式规则。</summary>
public static class Jsonx
{
    public static JsonObject Obj(object value)
    {
        if (value is JsonObject o) return o;
        if (value is JsonElement e && e.ValueKind == JsonValueKind.Object)
            return JsonObject.Parse(e.GetRawText())!.AsObject();
        return new JsonObject();
    }

    public static JsonArray Arr(object value)
    {
        if (value is JsonArray a) return a;
        return new JsonArray();
    }

    public static JsonNode Clone(JsonNode node) => node?.DeepClone();

    public static JsonNode Get(JsonObject obj, params string[] keys)
    {
        if (obj == null) return null;
        foreach (var key in keys)
        {
            if (!obj.TryGetPropertyValue(key, out var v)) continue;
            if (v == null) continue;
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s == "") continue;
            return v;
        }
        return null;
    }

    public static string Str(JsonObject obj, params string[] keys)
    {
        var v = Get(obj, keys);
        if (v == null) return "";
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s)) return s;
            return v.ToJsonString().Trim('"');
        }
        return v.ToJsonString();
    }

    public static int Int(JsonObject obj, params string[] keys)
    {
        var v = Get(obj, keys);
        if (v == null) return 0;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (jv.TryGetValue<long>(out var l)) return (int)l;
            if (jv.TryGetValue<double>(out var d)) return (int)d;
            if (jv.TryGetValue<string>(out var s) && int.TryParse(s, out var si)) return si;
        }
        return 0;
    }

    public static long Long(JsonObject obj, params string[] keys)
    {
        var v = Get(obj, keys);
        if (v == null) return 0;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<long>(out var l)) return l;
            if (jv.TryGetValue<string>(out var s) && long.TryParse(s, out var sl)) return sl;
        }
        return 0;
    }

    public static bool Bool(JsonObject obj, params string[] keys)
    {
        var v = Get(obj, keys);
        if (v == null) return false;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (jv.TryGetValue<int>(out var i)) return i != 0;
            if (jv.TryGetValue<string>(out var s)) return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public static JsonObject Parse(string text)
    {
        try { return JsonNode.Parse(text)?.AsObject() ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    /// <summary>取字符串数组：必须按 JSON 解码，不能用 ToJsonString 拼（那会把中文变成 \uXXXX）。</summary>
    public static List<string> Strings(JsonObject obj, params string[] keys)
    {
        var node = Get(obj, keys);
        if (node is not JsonArray arr) return new List<string>();
        var result = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonValue jv && jv.TryGetValue<string>(out var s)) result.Add(s);
            else if (item != null) result.Add(Jsonx.Str(new JsonObject { ["v"] = item }, "v"));
        }
        return result;
    }

    public static string Stringify(JsonNode node, bool indent = false)
    {
        var opts = new JsonSerializerOptions { WriteIndented = indent };
        return node == null ? "" : node.ToJsonString(opts);
    }

    public static byte[] Utf8(JsonNode node, bool indent = false) => new UTF8Encoding(false).GetBytes(Stringify(node, indent));

    public static IEnumerable<JsonObject> Objects(JsonNode node)
    {
        if (node is not JsonArray arr) yield break;
        foreach (var item in arr)
            if (item is JsonObject o) yield return o;
    }

    public static string[] Strings(JsonNode node)
    {
        if (node is not JsonArray arr) return Array.Empty<string>();
        return arr.Select(x => x is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? s : x?.ToJsonString() ?? "").ToArray();
    }
}

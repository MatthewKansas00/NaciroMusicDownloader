using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

/// <summary>
/// 登录态持久化。格式与 Python 版一致：b"QQM1" + DPAPI 密文(JSON)；非 Windows 为 QQM0 + base64。
/// 这样 C# 可以直接复用用户此前扫码保存的凭证。
///
/// 关于 QQM0：它只是「base64(明文 JSON)」而不是加密，仅用于兼容旧版 Python 工具在非 Windows 平台
/// 落盘的历史凭证格式（读取时向下兼容）。Windows 上始终用 QQM1（DPAPI，绑定当前用户/机器），
/// 本程序在 Windows 上只会写 QQM1，不会生成新的 QQM0。
/// </summary>
public static class AuthStore
{
    private const uint CryptProtectUiForbidden = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public uint cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, out string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] Dpapi(byte[] data, bool protect)
    {
        var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = (uint)data.Length, pbData = pinned.AddrOfPinnedObject() };
            bool ok;
            DataBlob output;
            if (protect)
                ok = CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            else
                ok = CryptUnprotectData(ref input, out _, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DPAPI 调用失败");
            try
            {
                var bytes = new byte[output.cbData];
                Marshal.Copy(output.pbData, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { if (output.pbData != IntPtr.Zero) LocalFree(output.pbData); }
        }
        finally { pinned.Free(); }
    }

    public static byte[] Encode(JsonObject payload)
    {
        var raw = new UTF8Encoding(false).GetBytes(Jsonx.Stringify(payload));
        if (OperatingSystem.IsWindows())
        {
            var tag = Encoding.ASCII.GetBytes("QQM1");
            return tag.Concat(Dpapi(raw, true)).ToArray();
        }
        return Encoding.ASCII.GetBytes("QQM0").Concat(Convert.FromBase64String(Convert.ToBase64String(raw))).ToArray();
    }

    public static JsonObject Decode(byte[] blob)
    {
        if (blob == null || blob.Length < 4) throw new FormatException("无法识别的凭证文件格式");
        var tag = Encoding.ASCII.GetString(blob, 0, 4);
        var body = blob[4..];
        byte[] raw;
        if (tag == "QQM1") raw = Dpapi(body, false);
        else if (tag == "QQM0") raw = Convert.FromBase64String(Encoding.ASCII.GetString(body));
        else throw new FormatException("无法识别的凭证文件格式");
        return Jsonx.Parse(new UTF8Encoding(false).GetString(raw));
    }

    public static string Save(Dictionary<string, string> cookies, string uin, string source = "browser")
    {
        Config.EnsureDirs();
        var payload = new JsonObject
        {
            ["version"] = 1,
            ["cookies"] = CookiesJson(cookies),
            ["uin"] = uin ?? "",
            ["source"] = source,
            ["saved_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        var blob = Encode(payload);
        File.WriteAllBytes(Config.SessionFile, blob);
        Accounts.Remember(uin, blob);   // 同时存一份进多账号库
        return Config.SessionFile;
    }

    public static JsonObject Load()
    {
        var path = Config.SessionFile;
        if (!File.Exists(path)) return null;
        try { return Decode(File.ReadAllBytes(path)); }
        catch { return null; }
    }

    public static bool Clear()
    {
        if (!File.Exists(Config.SessionFile)) return false;
        try { File.Delete(Config.SessionFile); return true; } catch { return false; }
    }

    public static Dictionary<string, string> CookiesOf(JsonObject session)
    {
        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        if (session?["cookies"] is JsonObject obj)
            foreach (var kv in obj)
                if (kv.Value is JsonValue) jar[kv.Key] = Jsonx.Str(new JsonObject { ["v"] = Jsonx.Clone(kv.Value) }, "v");
        return jar;
    }

    private static JsonObject CookiesJson(Dictionary<string, string> cookies)
    {
        var obj = new JsonObject();
        if (cookies != null) foreach (var kv in cookies) obj[kv.Key] = kv.Value;
        return obj;
    }
}

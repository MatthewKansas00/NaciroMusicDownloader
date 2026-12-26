using System.Text.Json.Nodes;

namespace NaciroMusic.Core;

public class NaciroError : Exception
{
    public virtual string Code => "error";
    public NaciroError(string message) : base(message) { }
    public NaciroError(string message, Exception inner) : base(message, inner) { }
}

public class AuthError : NaciroError
{
    public override string Code => "auth_required";
    public AuthError(string message) : base(message) { }
    public AuthError(string message, Exception inner) : base(message, inner) { }
}

public class ApiError : NaciroError
{
    public string Module { get; }
    public string Method { get; }
    public int InnerCode { get; }
    public JsonNode Payload { get; }

    public ApiError(string module, string method, int innerCode, JsonNode payload = null)
        : base($"{module}.{method} -> code={innerCode}")
    {
        Module = module; Method = method; InnerCode = innerCode; Payload = payload;
    }
}

public class NotFound : NaciroError
{
    public override string Code => "not_found";
    public NotFound(string message) : base(message) { }
}

public class NetworkError : NaciroError
{
    public override string Code => "network";
    public NetworkError(string message) : base(message) { }
    public NetworkError(string message, Exception inner) : base(message, inner) { }
}

public static class FriendlyError
{
    public static string Describe(Exception exc)
    {
        var text = string.IsNullOrWhiteSpace(exc.Message) ? exc.GetType().Name : exc.Message.Trim();
        return exc switch
        {
            AuthError => $"登录态有问题：{text}",
            NetworkError => $"网络不通：{text}",
            NotFound => text,
            NaciroError => text,
            IOException => $"文件操作失败：{text}",
            _ => text
        };
    }
}

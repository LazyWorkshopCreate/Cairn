using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cairn.Server.Sync;

/// <summary>
/// 同步清单的 ETag 必须对「规范化后的完整响应体」计算，不能由 TreeVersion /
/// MetadataVersion 拼出来：兄弟重排、组授权变化、生成元数据完成都不会改变这些计数。
/// 这里先序列化、再对同一份字节计算哈希并作为响应体返回，保证 ETag 与响应严格一致。
/// </summary>
internal static class SyncPayload
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string SerializeJson(object payload) => JsonSerializer.Serialize(payload, Options);

    public static (string Json, string ETag) Serialize(object payload)
    {
        var json = JsonSerializer.Serialize(payload, Options);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))
            .ToLowerInvariant();
        return (json, $"\"{hash}\"");
    }

    public static (string Json, string ETag) SerializePrefixed(object payload, string prefix, int hexLength = 32)
    {
        var json = JsonSerializer.Serialize(payload, Options);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))
            .ToLowerInvariant();
        return (json, $"\"{prefix}{hash[..hexLength]}\"");
    }

    public static bool NotModified(HttpRequest request, string etag)
    {
        foreach (var value in request.Headers.IfNoneMatch)
        {
            if (!string.IsNullOrEmpty(value)
                && (string.Equals(value, etag, StringComparison.Ordinal) || value == "*")) return true;
        }
        return false;
    }
}

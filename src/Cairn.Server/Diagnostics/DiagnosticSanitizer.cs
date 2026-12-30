using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

namespace Cairn.Server.Diagnostics;

public static partial class DiagnosticSanitizer
{
    private const string Redacted = "[REDACTED]";

    private static readonly string[] AllowedHeaders =
    [
        "Content-Type",
        "Accept",
        "User-Agent",
        "If-Match",
        "If-None-Match",
        "Origin",
        "X-Client-Channel",
        "X-Client-Version",
        "X-Cli-Command",
        "X-Request-Id",
        "Content-Length"
    ];

    private static readonly string[] SensitiveTokens =
    [
        "password", "pairingcode", "passwd", "secret", "token", "apikey", "authorization",
        "cookie", "webhook", "otp", "code", "pepper", "aes", "credential",
        "privatekey", "signing", "passphrase", "sessionid", "ticket", "prompt",
        "phone", "mobile", "email", "captcha", "nonce", "verifier",
        "vaultsession", "clientstate", "exchangecode", "codeverifier", "codechallenge", "pagetoken"
    ];

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"(?i)(?:\b)(h|k|key|handle|pairing_code|access_token|refresh_token|id_token|token|client_secret|secret|password|code|state|client_state|clientState|exchange_code|exchangeCode|code_challenge|codeChallenge|page_token|pageToken|nonce|code_verifier|codeVerifier|ticket|sig|signature)=([^&\s""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(?i)/v1/viewer/html-preview-assets/[^\s""'?#]+", RegexOptions.CultureInvariant)]
    private static partial Regex ViewerAssetPathRegex();

    [GeneratedRegex(@"(?i)/v1/viewer/html-preview-tickets/[^\s""'?#]+", RegexOptions.CultureInvariant)]
    private static partial Regex ViewerTicketPathRegex();

    [GeneratedRegex(@"(?i)/v1/viewer/html-preview/[^\s""'?#]+", RegexOptions.CultureInvariant)]
    private static partial Regex ViewerDeliveryPathRegex();

    [GeneratedRegex(@"(?i)(""access_?code""|""code_?hash"")\s*:\s*""[^""]*""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonShareSecretRegex();

    private const string RedactedPath = "[REDACTED]";

    public static bool SuppressRequestDetails(HttpRequest request) =>
        request.Path.StartsWithSegments("/v1/vault") ||
        request.Path.StartsWithSegments("/v1/auth/pairing-codes")
        || request.Path.StartsWithSegments("/v1/auth/oidc")
        || request.Path.StartsWithSegments("/v1/auth/external-settings")
        || request.Path.StartsWithSegments("/v1/auth/device-login")
        || request.Path.StartsWithSegments("/connect/token")
        || request.Path.StartsWithSegments("/v1/auth/refresh")
        || request.Path.StartsWithSegments("/pair-web")
        || HttpMethods.IsPost(request.Method) && IsShareCollectionPath(request.Path)
        || HttpMethods.IsPatch(request.Method) && IsShareEditPath(request.Path)
        || HttpMethods.IsPost(request.Method) && (request.Path.StartsWithSegments("/share")
            || request.Path.StartsWithSegments("/p"));

    private static bool IsShareCollectionPath(PathString path)
    {
        var value = path.Value;
        return value is not null
            && value.StartsWith("/v1/workspaces/", StringComparison.OrdinalIgnoreCase)
            && value.EndsWith("/shares", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShareEditPath(PathString path)
    {
        var value = path.Value;
        return value is not null
            && (value.StartsWith("/v1/shares/", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("/v1/workspaces/", StringComparison.OrdinalIgnoreCase)
                    && value.Contains("/shares/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Reports a safe route description: the endpoint route template when routing already ran, or a
    /// capability-token-free path otherwise. This is the only path value written to logs and
    /// diagnostics, so one-time viewer tickets and asset tokens never reach persisted records.
    /// </summary>
    public static string DescribeRoute(HttpContext context)
    {
        if (context.GetEndpoint() is RouteEndpoint endpoint
            && !string.IsNullOrWhiteSpace(endpoint.RoutePattern.RawText))
            return "/" + endpoint.RoutePattern.RawText.TrimStart('/');
        return RedactPath(context.Request.Path.Value);
    }

    public static string RedactPath(string? rawPath)
    {
        var redacted = RedactViewerTokens(rawPath ?? string.Empty);
        return redacted.Length > 512 ? redacted[..512] : redacted;
    }

    private static string RedactViewerTokens(string value)
    {
        if (value.Length == 0
            || !value.Contains("html-preview", StringComparison.OrdinalIgnoreCase)) return value;
        var redacted = ViewerAssetPathRegex().Replace(value, $"/v1/viewer/html-preview-assets/{RedactedPath}");
        redacted = ViewerTicketPathRegex().Replace(redacted, $"/v1/viewer/html-preview-tickets/{RedactedPath}");
        redacted = ViewerDeliveryPathRegex().Replace(redacted, $"/v1/viewer/html-preview/{RedactedPath}");
        return redacted;
    }

    public static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var compact = new string(key.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (compact is "h" or "k" or "q" or "query" or "keyword" or "searchterm" or "target" or "fieldvalue" or "state" or "handle" or "devicehandle") return true;
        foreach (var token in SensitiveTokens)
        {
            if (compact.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static string SanitizeHeadersJson(IHeaderDictionary headers)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in AllowedHeaders)
        {
            if (headers.TryGetValue(name, out var values) && values.Count > 0)
            {
                var joined = SanitizePlainText(string.Join(", ", values.ToArray()), 512);
                if (!string.IsNullOrEmpty(joined))
                    dict[name] = joined;
            }
        }
        return JsonSerializer.Serialize(dict, JsonSerializerOptions.Web);
    }

    public static string? SanitizeQueryString(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return null;
        var trimmed = rawQuery.StartsWith('?') ? rawQuery[1..] : rawQuery;
        if (trimmed.Length == 0) return null;
        var parsed = QueryHelpers.ParseQuery(trimmed);
        var parts = new List<string>(parsed.Count);
        foreach (var (key, values) in parsed)
        {
            if (IsSensitiveKey(key))
            {
                parts.Add($"{key}={Redacted}");
            }
            else
            {
                foreach (var val in values)
                    parts.Add($"{key}={SanitizePlainText(val ?? string.Empty, 256)}");
            }
        }
        return TruncateUtf8("?" + string.Join("&", parts), 1000);
    }

    public static string? SanitizeBody(string? rawBody, string? contentType, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return null;
        var trimmed = rawBody.Trim();
        if (trimmed.Length == 0) return null;

        var isJson = (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false)
            || trimmed.StartsWith('{')
            || trimmed.StartsWith('[');
        if (isJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 });
                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms))
                {
                    WriteSanitizedElement(writer, doc.RootElement);
                }
                var sanitizedJson = Encoding.UTF8.GetString(ms.ToArray());
                return TruncateUtf8(sanitizedJson, maxBytes);
            }
            catch (JsonException)
            {
                // Fall through to text sanitizer when payload is malformed JSON (itself useful for diagnostics!).
            }
        }

        if (contentType?.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        {
            var form = QueryHelpers.ParseQuery(trimmed);
            var pairs = new List<string>(form.Count);
            foreach (var (k, vals) in form)
            {
                pairs.Add(IsSensitiveKey(k)
                    ? $"{k}={Redacted}"
                    : $"{k}={SanitizePlainText(string.Join(",", vals.ToArray()), 256)}");
            }
            return TruncateUtf8(string.Join("&", pairs), maxBytes);
        }

        return SanitizePlainText(trimmed, maxBytes);
    }

    public static string? SanitizePlainText(string? raw, int maxBytes)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var clean = BearerRegex().Replace(raw, $"Bearer {Redacted}");
        clean = QuerySecretRegex().Replace(clean, m => $"{m.Groups[1].Value}={Redacted}");
        // Malformed JSON bodies fall through to text sanitization; redact share secrets there too.
        clean = JsonShareSecretRegex().Replace(clean, m => $"{m.Groups[1].Value}: \"{Redacted}\"");
        // Exception messages can embed the request URL, including one-time viewer capability tokens.
        clean = RedactViewerTokens(clean);
        return TruncateUtf8(clean, maxBytes);
    }

    public static (string? ErrorCode, string? ErrorMessage) ExtractErrorFields(string? sanitizedBody)
    {
        if (string.IsNullOrWhiteSpace(sanitizedBody)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(sanitizedBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, null);
            string? code = null;
            string? message = null;
            if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                code = errProp.GetString();
            else if (doc.RootElement.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String)
                code = codeProp.GetString();
            if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                message = msgProp.GetString();
            else if (doc.RootElement.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                message = titleProp.GetString();
            return (TruncateChars(code, 100), TruncateChars(message, 1000));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public static string? ExtractClientRequestId(HttpRequest request, string? rawBody)
    {
        if (request.Headers.TryGetValue("X-Request-Id", out var headerVal) && !string.IsNullOrWhiteSpace(headerVal))
            return TruncateChars(headerVal.ToString().Trim(), 100);
        if (!string.IsNullOrWhiteSpace(rawBody) && rawBody.Contains("clientRequestId", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("clientRequestId", out var idProp)
                    && idProp.ValueKind == JsonValueKind.String)
                {
                    return TruncateChars(idProp.GetString(), 100);
                }
            }
            catch (JsonException)
            {
                // Ignore malformed JSON
            }
        }
        return null;
    }

    public static string DetectSourceChannel(HttpContext context)
    {
        var explicitChannel = context.Request.Headers["X-Client-Channel"].ToString().Trim().ToLowerInvariant();
        if (explicitChannel is "cli" or "desktop" or "mcp" or "web")
            return explicitChannel;
        var ua = context.Request.Headers.UserAgent.ToString();
        if (ua.StartsWith("cairn-cli", StringComparison.OrdinalIgnoreCase))
            return "cli";
        if (context.User.HasClaim("auth_method", "mcp")
            || context.Request.Path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase))
            return "mcp";
        var clientId = context.User.FindFirst("client_id")?.Value;
        if (string.Equals(clientId, "cairn-cli", StringComparison.OrdinalIgnoreCase))
            return "cli";
        if (string.Equals(clientId, "cairn-desktop", StringComparison.OrdinalIgnoreCase))
            return "desktop";
        if (context.User.HasClaim("auth_method", "device"))
            return "cli";
        return context.User.Identity?.IsAuthenticated == true ? "web" : "anonymous";
    }

    public static string? TruncateChars(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= maxLength ? value : value[..maxLength];

    public static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;
        const string suffix = "...[truncated]";
        var budget = Math.Max(16, maxBytes - Encoding.UTF8.GetByteCount(suffix));
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (used + len > budget) break;
            sb.Append(rune);
            used += len;
        }
        sb.Append(suffix);
        return sb.ToString();
    }

    private static void WriteSanitizedElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    if (IsSensitiveKey(prop.Name))
                    {
                        writer.WriteStringValue(Redacted);
                    }
                    else
                    {
                        WriteSanitizedElement(writer, prop.Value);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteSanitizedElement(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var str = element.GetString() ?? string.Empty;
                writer.WriteStringValue(SanitizePlainText(str, 2048) ?? string.Empty);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

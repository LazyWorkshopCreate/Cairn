using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cairn.Server.Sites;

public sealed record SiteCspPolicy(
    bool AllowWasm = false,
    bool AllowWorkers = false,
    bool AllowSelfFrames = false,
    string[]? ScriptOrigins = null,
    string[]? ConnectOrigins = null)
{
    public const int MaxOriginsPerList = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> TwoLabelPublicSuffixPrefixes = new(StringComparer.Ordinal)
    {
        "com", "net", "org", "gov", "edu", "ac", "co", "ne", "or", "go", "mil"
    };

    public static SiteCspPolicy Default { get; } = new(false, false, false, [], []);

    public SiteCspPolicy NormalizedArrays() => this with
    {
        ScriptOrigins = ScriptOrigins ?? [],
        ConnectOrigins = ConnectOrigins ?? []
    };

    public bool IsDefault() =>
        !AllowWasm
        && !AllowWorkers
        && !AllowSelfFrames
        && (ScriptOrigins is null || ScriptOrigins.Length == 0)
        && (ConnectOrigins is null || ConnectOrigins.Length == 0);

    public static SiteCspPolicy Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            var parsed = JsonSerializer.Deserialize<SiteCspPolicy>(json, JsonOptions);
            return parsed is null ? Default : parsed.NormalizedArrays();
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public static string? Serialize(SiteCspPolicy policy)
    {
        var clean = policy.NormalizedArrays();
        return clean.IsDefault() ? null : JsonSerializer.Serialize(clean, JsonOptions);
    }

    public static bool TryValidateAndNormalize(
        SiteCspPolicy? input,
        IEnumerable<string?> forbiddenHosts,
        out SiteCspPolicy normalized,
        out string? errorCode,
        out string? field)
    {
        normalized = Default;
        field = null;
        if (input is null)
        {
            errorCode = null;
            return true;
        }

        var forbidden = forbiddenHosts
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h!.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (!TryNormalizeOrigins(input.ScriptOrigins, forbidden, out var scripts, out errorCode))
        {
            field = "scriptOrigins";
            return false;
        }
        if (!TryNormalizeOrigins(input.ConnectOrigins, forbidden, out var connects, out errorCode))
        {
            field = "connectOrigins";
            return false;
        }

        normalized = new SiteCspPolicy(
            input.AllowWasm,
            input.AllowWorkers,
            input.AllowSelfFrames,
            scripts,
            connects);
        errorCode = null;
        return true;
    }

    public static string BuildSubdomainHeader(Site site, IEnumerable<string>? forbiddenHosts = null, bool verified = true)
    {
        var policy = !verified
            ? Default
            : Parse(site.CspPolicyJson);
        var forbidden = forbiddenHosts?.ToArray() ?? [];
        var scriptOrigins = (policy.ScriptOrigins ?? []).Where(origin => TryValidateSingleOrigin(origin, forbidden, out _, out _));
        var connectOrigins = (policy.ConnectOrigins ?? []).Where(origin => TryValidateSingleOrigin(origin, forbidden, out _, out _)).ToArray();

        var scriptSrc = new StringBuilder("'self' 'unsafe-inline'");
        if (policy.AllowWasm) scriptSrc.Append(" 'wasm-unsafe-eval'");
        foreach (var origin in scriptOrigins)
            scriptSrc.Append(' ').Append(origin);

        string connectSrc;
        if (policy.AllowWasm || connectOrigins.Length > 0)
        {
            var sb = new StringBuilder("'self'");
            foreach (var origin in connectOrigins)
                sb.Append(' ').Append(origin);
            connectSrc = sb.ToString();
        }
        else
        {
            connectSrc = "'none'";
        }

        var workerSrc = policy.AllowWorkers ? "'self' blob:" : "'none'";
        var frameSrc = policy.AllowSelfFrames ? "'self'" : "'none'";

        return $"default-src 'none'; script-src {scriptSrc}; style-src 'self' 'unsafe-inline'; " +
               $"img-src 'self' data: blob:; media-src 'self' data: blob:; font-src 'self' data:; " +
               $"connect-src {connectSrc}; worker-src {workerSrc}; frame-src {frameSrc}; " +
               $"object-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors {frameSrc}";
    }

    public static string BuildLegacyApexHeader(string siteRoot) => BuildLegacyApexHeader(siteRoot, "'none'");

    internal static string BuildLegacyApexHeader(string siteRoot, string frameAncestor) =>
        "sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; default-src 'none'; " +
        $"script-src 'unsafe-inline' {siteRoot}; style-src 'unsafe-inline' {siteRoot}; " +
        $"img-src {siteRoot} data:; media-src {siteRoot} data: blob:; " +
        "connect-src 'none'; worker-src 'none'; frame-src 'none'; " +
        $"object-src 'none'; font-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors {frameAncestor}";

    private static bool TryNormalizeOrigins(
        string[]? rawOrigins,
        string[] forbiddenHosts,
        out string[] normalized,
        out string? errorCode)
    {
        normalized = [];
        if (rawOrigins is null || rawOrigins.Length == 0)
        {
            errorCode = null;
            return true;
        }

        var result = new List<string>(rawOrigins.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawOrigins)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var candidate = raw.Trim();
            if (!TryValidateSingleOrigin(candidate, forbiddenHosts, out var cleanOrigin, out errorCode))
                return false;

            if (seen.Add(cleanOrigin))
            {
                if (result.Count >= MaxOriginsPerList)
                {
                    errorCode = "csp_too_many_origins";
                    return false;
                }
                result.Add(cleanOrigin);
            }
        }

        normalized = result.ToArray();
        errorCode = null;
        return true;
    }

    private static bool TryValidateSingleOrigin(
        string raw,
        string[] forbiddenHosts,
        out string cleanOrigin,
        out string? errorCode)
    {
        cleanOrigin = string.Empty;
        if (!raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "csp_invalid_origin";
            return false;
        }

        var rest = raw[8..];
        if (rest.EndsWith('/')) rest = rest[..^1];
        if (rest.Length == 0 || rest.IndexOfAny(['/', '?', '#', '@', ':', ';', ' ']) >= 0
            || rest.Any(char.IsWhiteSpace) || rest.Any(char.IsControl))
        {
            errorCode = "csp_invalid_origin";
            return false;
        }

        var isWildcard = rest.StartsWith("*.", StringComparison.Ordinal);
        var host = (isWildcard ? rest[2..] : rest).ToLowerInvariant();
        if (host.Length == 0 || host.Contains('*') || Uri.CheckHostName(host) != UriHostNameType.Dns
            || IPAddress.TryParse(host, out _))
        {
            errorCode = "csp_invalid_origin";
            return false;
        }

        if (!isWildcard && host == "localhost")
        {
            errorCode = "csp_forbidden_origin";
            return false;
        }

        var labels = host.Split('.');
        if (labels.Length < 2 || labels.Any(l => !SiteSubdomainValidator.IsSingleDnsLabel(l)))
        {
            errorCode = "csp_invalid_origin";
            return false;
        }

        if (isWildcard && labels.Length == 2 && labels[1].Length == 2 && TwoLabelPublicSuffixPrefixes.Contains(labels[0]))
        {
            errorCode = "csp_invalid_origin";
            return false;
        }

        if (host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal)
            || host.EndsWith(".arpa", StringComparison.Ordinal))
        {
            errorCode = "csp_forbidden_origin";
            return false;
        }
        if (host is "localhost")
        {
            errorCode = "csp_forbidden_origin";
            return false;
        }

        foreach (var forbidden in forbiddenHosts)
        {
            if (host == forbidden
                || host.EndsWith("." + forbidden, StringComparison.Ordinal)
                || (isWildcard && forbidden.EndsWith("." + host, StringComparison.Ordinal)))
            {
                errorCode = "csp_forbidden_origin";
                return false;
            }
        }

        cleanOrigin = isWildcard ? $"https://*.{host}" : $"https://{host}";
        errorCode = null;
        return true;
    }
}

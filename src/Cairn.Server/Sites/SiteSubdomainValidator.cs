using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Cairn.Server.Sites;

public static partial class SiteSubdomainValidator
{
    public const int MinLength = 3;
    public const int MaxLength = 63;
    public static readonly TimeSpan CooldownDuration = TimeSpan.FromDays(30);

    private static readonly FrozenSet<string> ReservedSubdomains = new[]
    {
        "www", "api", "app", "admin", "root", "mail", "smtp", "imap", "pop", "ftp", "ssh", "vpn",
        "dns", "ns1", "ns2", "mx", "cdn", "static", "assets", "img", "media", "files", "download",
        "downloads", "auth", "login", "oauth", "sso", "connect", "mcp", "work", "sites", "site",
        "viewer", "support", "help", "status", "docs", "doc", "wiki", "kb", "blog", "portal",
        "console", "dashboard", "manage", "system", "internal", "test", "dev", "staging", "uat",
        "prod", "preview", "share", "public", "private", "local", "localhost", "null", "undefined",
        "default", "wildcard", "acme", "cert", "ssl", "tls", "gitlab",
        "git", "ci", "cd", "bot", "bots", "agent", "agents", "integrations"
    }.ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{1,61}[a-z0-9])$", RegexOptions.CultureInvariant)]
    private static partial Regex CustomSubdomainRegex();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SingleDnsLabelRegex();

    [GeneratedRegex(@"^s-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyHexSiteLabelRegex();

    public static bool IsSingleDnsLabel(string? label) =>
        !string.IsNullOrEmpty(label) && label.Length <= MaxLength && SingleDnsLabelRegex().IsMatch(label);

    public static bool NormalizeAndValidate(string? raw, out string? normalized, out string? errorCode)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            errorCode = "subdomain_invalid_format";
            return false;
        }

        var candidate = raw.Trim().ToLowerInvariant();
        if (candidate.Length is < MinLength or > MaxLength || !CustomSubdomainRegex().IsMatch(candidate))
        {
            errorCode = "subdomain_invalid_format";
            return false;
        }

        if (candidate.StartsWith("xn--", StringComparison.Ordinal)
            || (candidate.Length >= 4 && candidate[2] == '-' && candidate[3] == '-')
            || Guid.TryParseExact(candidate, "D", out _)
            || Guid.TryParseExact(candidate, "N", out _)
            || LegacyHexSiteLabelRegex().IsMatch(candidate)
            || ReservedSubdomains.Contains(candidate))
        {
            errorCode = "subdomain_reserved";
            return false;
        }

        normalized = candidate;
        errorCode = null;
        return true;
    }
}

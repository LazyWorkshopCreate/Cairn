
namespace Cairn.Server.Sites;

public sealed class SiteHostPolicy(IConfiguration configuration)
{
    public Uri? BaseUrl { get; } = Cairn.Server.Identity.CanonicalOriginResolver.ReadOrigin(configuration, "Sites:BaseUrl")
        is { } origin ? new Uri(origin) : null;
    private readonly string? managementHost = Cairn.Server.Identity.McpAuthConstants.ConfiguredOrigin(configuration)
        is { } managementOrigin ? new Uri(managementOrigin).IdnHost.TrimEnd('.') : null;

    public bool WildcardEnabled => BaseUrl is not null && configuration.GetValue<bool>("Sites:WildcardEnabled");

    public bool Matches(HttpRequest request) => MatchesApex(request);

    public bool MatchesApex(HttpRequest request) => BaseUrl is not null
        && string.Equals(request.Host.Host.TrimEnd('.'), BaseUrl.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
        && PortMatches(request.Host.Port, BaseUrl);

    public bool TryMatchSubdomain(HttpRequest request, out string label)
    {
        label = string.Empty;
        if (BaseUrl is null || !PortMatches(request.Host.Port, BaseUrl)) return false;
        var host = request.Host.Host.TrimEnd('.');
        return !host.Equals(managementHost, StringComparison.OrdinalIgnoreCase) && TryGetWildcardLabel(host, out label);
    }

    private bool TryGetWildcardLabel(string host, out string label)
    {
        label = string.Empty;
        if (!WildcardEnabled || BaseUrl is null) return false;
        var suffix = "." + BaseUrl.IdnHost.TrimEnd('.');
        if (host.Length <= suffix.Length || !host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        var candidate = host[..^suffix.Length].ToLowerInvariant();
        if (candidate.Contains('.') || !SiteSubdomainValidator.IsSingleDnsLabel(candidate))
            return false;

        label = candidate;
        return true;
    }

    public bool MatchesAnySiteHost(HttpRequest request)
    {
        if (BaseUrl is null) return false;
        var apex = BaseUrl.IdnHost.TrimEnd('.');
        var host = request.Host.Host.TrimEnd('.');
        if (host.Equals(managementHost, StringComparison.OrdinalIgnoreCase)) return false;
        return host.Equals(apex, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + apex, StringComparison.OrdinalIgnoreCase);
    }

    internal void ValidateConfiguration()
    {
        if (BaseUrl is null || managementHost is null) return;
        if (managementHost.Equals(BaseUrl.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Sites and management origins must use distinct hostnames.");
        if (TryGetWildcardLabel(managementHost, out _))
            throw new InvalidOperationException("The management hostname overlaps a wildcard Sites hostname. Disable Sites wildcard mode or choose a different management hostname.");
    }

    public Uri BuildSubdomainBaseUri(string label)
    {
        if (BaseUrl is null) throw new InvalidOperationException("Sites:BaseUrl is not configured.");
        return new UriBuilder(BaseUrl)
        {
            Host = $"{label}.{BaseUrl.Host}",
            Path = "/",
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
    }

    public Uri BuildDefaultSiteUri(Guid siteId)
    {
        if (BaseUrl is null) throw new InvalidOperationException("Sites:BaseUrl is not configured.");
        return WildcardEnabled
            ? BuildSubdomainBaseUri(siteId.ToString("D"))
            : new Uri(BaseUrl, $"s/{siteId:D}/");
    }

    public Uri BuildCanonicalSiteUri(Site site)
    {
        if (WildcardEnabled
            && site.IsPublic
            && !site.PublicLinksOnly
            && !string.IsNullOrWhiteSpace(site.CustomSubdomain))
        {
            return BuildSubdomainBaseUri(site.CustomSubdomain!);
        }
        return BuildDefaultSiteUri(site.Id);
    }

    internal string SitePath(Site site, bool canonical = true) => BaseUrl is null ? $"/s/{site.Id:D}/"
        : (canonical ? BuildCanonicalSiteUri(site) : BuildDefaultSiteUri(site.Id)).AbsoluteUri;

    internal static IReadOnlyList<string> GetForbiddenExternalCspHosts(IConfiguration configuration) =>
        new[] { configuration["CAIRN_PUBLIC_BASE_URL"], configuration["Sites:BaseUrl"], configuration["Viewer:Origin"] }
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri.Host : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool PortMatches(int? requestPort, Uri baseUrl)
    {
        if (baseUrl.IsDefaultPort)
            return !requestPort.HasValue || requestPort.Value == baseUrl.Port;
        return requestPort.HasValue && requestPort.Value == baseUrl.Port;
    }


}

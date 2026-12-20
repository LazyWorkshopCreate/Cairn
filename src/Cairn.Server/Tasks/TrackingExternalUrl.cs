using Cairn.Server.Projects;
using Microsoft.AspNetCore.WebUtilities;

namespace Cairn.Server.Tasks;

public static class TrackingExternalUrl
{
    private static readonly HashSet<string> CredentialKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "access_token", "id_token", "refresh_token", "secret", "client_secret",
        "password", "pwd", "key", "api_key", "apikey", "sig", "signature", "sas", "sv", "se", "sp", "sr"
    };

    public static Uri ParseHttps(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value != value.Trim()
            || value.Contains('\\') || value.Any(char.IsControl)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host) || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw Invalid(field);

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '%') continue;
            if (!Uri.IsHexEncoding(value, i)) throw Invalid(field);
            i += 2;
        }
        if (Uri.UnescapeDataString(value).Any(char.IsControl)) throw Invalid(field);
        if (uri.UserInfo.Length > 0 || value[8..].Split('/', '?', '#')[0].Contains('@'))
            throw new TrackingException(422, "credential_in_url", field);

        CheckParameters(uri.Query.TrimStart('?'), field);
        var fragment = uri.Fragment.TrimStart('#');
        CheckFragment(fragment, field);
        // Some build consoles decode a hash route before reading its query parameters.
        var decodedFragment = Uri.UnescapeDataString(fragment);
        if (fragment != decodedFragment) CheckFragment(decodedFragment, field);
        return uri;
    }

    private static void CheckFragment(string fragment, string field)
    {
        var queryStart = fragment.IndexOf('?');
        if (queryStart >= 0) CheckParameters(fragment[(queryStart + 1)..], field);
        // OAuth-style fragments can contain a parameter list without a leading question mark.
        var prefix = queryStart >= 0 ? fragment[..queryStart] : fragment;
        if (prefix.Contains('=')) CheckParameters(prefix, field);
    }

    private static void CheckParameters(string value, string field)
    {
        foreach (var parameter in value.Split(['&', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = parameter.IndexOf('=');
            var key = Uri.UnescapeDataString(equals < 0 ? parameter : parameter[..equals]);
            if (CredentialKeys.Contains(key) || key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("x-oss-", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("x-goog-", StringComparison.OrdinalIgnoreCase))
                throw new TrackingException(422, "credential_in_url", field);
        }
    }

    internal static string Repository(string raw, string field)
    {
        var candidate = NormalizeRepositoryCandidate(raw, field);
        var uri = ParseHttps(candidate, field);
        if (uri.Query.Length != 0 || uri.Fragment.Length != 0) throw Invalid(field);
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        if (path.Length <= 1 || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal))
            throw Invalid(field);
        return uri.GetLeftPart(UriPartial.Authority) + path;
    }

    private static string NormalizeRepositoryCandidate(string raw, string field)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 2048 || raw != raw.Trim()
            || raw.Contains('\\') || raw.Any(char.IsControl))
            throw Invalid(field);

        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return raw;

        if (raw.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var sshUri)
                || !sshUri.Scheme.Equals("ssh", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(sshUri.Host))
                throw Invalid(field);

            var authority = raw[6..].Split('/', '?', '#')[0];
            var at = authority.IndexOf('@');
            if (at >= 0)
            {
                var user = authority[..at];
                if (!user.Equals("git", StringComparison.Ordinal) || authority[(at + 1)..].Contains('@'))
                    throw new TrackingException(422, "credential_in_url", field);
            }
            else if (sshUri.UserInfo.Length > 0 && !sshUri.UserInfo.Equals("git", StringComparison.Ordinal))
            {
                throw new TrackingException(422, "credential_in_url", field);
            }

            if (sshUri.Query.Length != 0 || sshUri.Fragment.Length != 0) throw Invalid(field);
            var pathStart = raw.IndexOf('/', 6);
            if (pathStart < 0) throw Invalid(field);
            var rawPath = raw[pathStart..];
            ValidateSshRepoPath(rawPath, requireLeadingSlash: true, field);
            return $"https://{sshUri.Host}{rawPath}";
        }

        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            var at = raw.IndexOf('@');
            if (at > 0)
            {
                var user = raw[..at];
                var colon = raw.IndexOf(':', at + 1);
                if (colon > at + 1)
                {
                    if (!user.Equals("git", StringComparison.Ordinal))
                        throw new TrackingException(422, "credential_in_url", field);

                    var host = raw[(at + 1)..colon];
                    if (host.Length == 0 || host.Contains('/') || host.Contains('?') || host.Contains('#')
                        || host.Contains('@') || host.Contains('%') || host.Any(char.IsWhiteSpace)
                        || Uri.CheckHostName(host) != UriHostNameType.Dns)
                        throw Invalid(field);

                    var repoPath = raw[(colon + 1)..];
                    ValidateSshRepoPath(repoPath, requireLeadingSlash: false, field);
                    return $"https://{host}/{repoPath}";
                }
            }
        }

        return raw;
    }

    private static void ValidateSshRepoPath(string repoPath, bool requireLeadingSlash, string field)
    {
        if (repoPath.Length == 0 || repoPath.Contains('?') || repoPath.Contains('#')
            || repoPath.Contains('@') || repoPath.Any(char.IsWhiteSpace))
            throw Invalid(field);

        if (requireLeadingSlash)
        {
            if (!repoPath.StartsWith('/')) throw Invalid(field);
            repoPath = repoPath[1..];
        }
        else if (repoPath.StartsWith('/'))
        {
            throw Invalid(field);
        }

        var trimmed = repoPath.EndsWith('/') ? repoPath[..^1] : repoPath;
        if (trimmed.Length == 0) throw Invalid(field);
        var segments = trimmed.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
            throw Invalid(field);
    }

    internal static string Permalink(string raw, string repository, string commit, string field)
    {
        var link = ParseHttps(raw, field);
        var repo = new Uri(repository);
        if (!link.GetLeftPart(UriPartial.Authority).Equals(repo.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase)) throw Invalid(field);
        var repoPath = repo.AbsolutePath;
        if (!link.AbsolutePath.StartsWith(repoPath + "/", StringComparison.Ordinal)
            && link.AbsolutePath != repoPath) throw Invalid(field);

        var parts = link.AbsolutePath[repoPath.Length..].Trim('/').Split('/');
        var pinnedPath = parts switch
        {
            ["blob" or "tree" or "commit" or "commits" or "src" or "raw" or "+", var sha, ..] when sha == commit => true,
            ["-", "blob" or "tree" or "commit" or "raw", var sha, ..] when sha == commit => true,
            ["src", "commit", var sha, ..] when sha == commit => true,
            _ => false
        };
        // Azure Repos identifies immutable revisions with version=GC<sha> on the repository URL.
        if (!pinnedPath && !(link.AbsolutePath == repoPath
            && QueryHelpers.ParseQuery(link.Query).TryGetValue("version", out var revision)
            && revision.Count == 1 && revision[0] == "GC" + commit)) throw Invalid(field);
        return link.AbsoluteUri;
    }

    private static TrackingException Invalid(string field) => new(422, "unsupported_link_locator", field);
}

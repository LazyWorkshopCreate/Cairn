using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Cairn.Server.Identity;

internal sealed partial class GitHubExternalAuthAdapter(
    IHttpClientFactory clients,
    ExternalAuthOutboundOptions outbound) : IExternalAuthAdapter
{
    internal const string Issuer = ExternalAuthConstants.GitHubAuthority;
    internal const string DefaultAuthorizeEndpoint = "https://github.com/login/oauth/authorize";
    internal const string DefaultTokenEndpoint = "https://github.com/login/oauth/access_token";
    internal const string DefaultApiOrigin = "https://api.github.com";

    private const string UserAgentHeader = "Cairn-Server";
    private const string ApiAcceptHeader = "application/vnd.github+json";
    private const string ApiVersionHeader = "2022-11-28";
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxEmailPages = 3;

    private string AuthorizeEndpoint { get; init; } = DefaultAuthorizeEndpoint;
    private string TokenEndpoint { get; init; } = DefaultTokenEndpoint;
    private string ApiOrigin { get; init; } = DefaultApiOrigin;

    internal static GitHubExternalAuthAdapter CreateForTesting(
        IHttpClientFactory clients,
        ExternalAuthOutboundOptions outbound,
        string authorizeEndpoint,
        string tokenEndpoint,
        string apiOrigin) => new(clients, outbound)
        {
            AuthorizeEndpoint = authorizeEndpoint,
            TokenEndpoint = tokenEndpoint,
            ApiOrigin = apiOrigin.TrimEnd('/')
        };

    [GeneratedRegex("<([^>]+)>;\\s*rel=\"next\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextLinkRegex();

    public Task<string> BuildAuthorizeUrlAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        string state,
        string nonce,
        string codeVerifier,
        CancellationToken ct)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = provider.ClientId,
            ["redirect_uri"] = redirectUri,
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)))
        };

        var scope = ResolveScope(provider);
        if (!string.IsNullOrWhiteSpace(scope))
            parameters["scope"] = scope;

        if (provider.GitHubSelectAccount)
            parameters["prompt"] = "select_account";

        return Task.FromResult(QueryHelpers.AddQueryString(AuthorizeEndpoint, parameters));
    }

    public async Task<ExternalOwnerIdentity?> ExchangeAndVerifyAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        ExternalCallbackInput callback,
        string nonce,
        string codeVerifier,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(provider.ClientSecret))
            return null;

        var accessToken = await ExchangeCodeAsync(provider, redirectUri, callback.Code, codeVerifier, ct);
        if (string.IsNullOrEmpty(accessToken))
            return null;

        try
        {
            return await FetchIdentityAsync(accessToken, ct);
        }
        finally
        {
            // Never retain GitHub access/refresh tokens beyond identity verification.
            accessToken = null;
        }
    }

    public async Task<ExternalProviderTestResult> TestConfigurationAsync(
        ResolvedExternalProvider provider,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var checks = new List<ExternalAuthCheck>();
        var warnings = new List<string>();

        if (provider.SecretStatus != SecretStatus.Ok || string.IsNullOrEmpty(provider.ClientSecret))
        {
            checks.Add(new("client_secret", false,
                provider.SecretStatus == SecretStatus.NeedsReentry
                    ? "当前密钥无法解密，请重新录入 ClientSecret。"
                    : "GitHub 登录需要配置 ClientSecret。"));
            stopwatch.Stop();
            return new(false, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }
        checks.Add(new("client_secret", true, "已保存可解密的 ClientSecret。"));

        var metaUri = new Uri(ApiOrigin + "/meta");
        using var client = CreateClient(metaUri);
        using var request = CreateApiRequest(metaUri, accessToken: null);
        try
        {
            using var response = await client.SendAsync(request, ct);
            var ok = response.IsSuccessStatusCode;
            checks.Add(new("github_api", ok, ok ? "GitHub API 出站连通性正常。" : $"GitHub API 返回状态 {(int)response.StatusCode}。"));
            warnings.Add("GitHub 无法在未经用户授权的情况下验证 ClientSecret 是否正确，请通过一次绑定或登录完成端到端校验。");
            stopwatch.Stop();
            return new(ok, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception error) when (error is HttpRequestException || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            checks.Add(new("github_api", false, "无法连接 GitHub API（请检查网络或 CAIRN_AUTH_OUTBOUND_PROXY）。"));
            stopwatch.Stop();
            return new(false, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }
    }

    private static string? ResolveScope(ResolvedExternalProvider provider)
    {
        if (provider.GitHubAppType == ExternalAuthConstants.GitHubAppTypeApp)
            return null;
        return !string.IsNullOrWhiteSpace(provider.Scopes)
            ? provider.Scopes.Trim()
            : ExternalAuthConstants.DefaultGitHubClassicScopes;
    }

    private async Task<string?> ExchangeCodeAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        string code,
        string codeVerifier,
        CancellationToken ct)
    {
        var tokenUri = new Uri(TokenEndpoint);
        using var client = CreateClient(tokenUri);
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd(UserAgentHeader);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = provider.ClientId,
            ["client_secret"] = provider.ClientSecret!,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier
        });

        using var response = await SendAsync(client, request, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new OidcProviderUnavailable();

        using var doc = await ReadBoundedJsonAsync(response, JsonValueKind.Object, ct);
        var root = doc.RootElement;
        // GitHub returns HTTP 200 with {"error": "..."} on bad verification code / credentials.
        if (ReadString(root, "error") is { Length: > 0 })
            return null;

        var accessToken = ReadString(root, "access_token");
        // Deliberately ignore any refresh_token returned by expiring GitHub App user tokens.
        return string.IsNullOrWhiteSpace(accessToken) ? null : accessToken;
    }

    private async Task<ExternalOwnerIdentity?> FetchIdentityAsync(string accessToken, CancellationToken ct)
    {
        var userUri = new Uri(ApiOrigin + "/user");
        using var client = CreateClient(userUri);
        using var userRequest = CreateApiRequest(userUri, accessToken);
        using var userResponse = await SendAsync(client, userRequest, ct);
        if (userResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;
        if (!userResponse.IsSuccessStatusCode)
            throw new OidcProviderUnavailable();

        using var userDoc = await ReadBoundedJsonAsync(userResponse, JsonValueKind.Object, ct);
        var user = userDoc.RootElement;
        var type = ReadString(user, "type");
        if (!string.Equals(type, "User", StringComparison.Ordinal))
            return null;
        if (!user.TryGetProperty("id", out var idProp)
            || idProp.ValueKind != JsonValueKind.Number
            || !idProp.TryGetInt64(out var numericId)
            || numericId <= 0)
            return null;

        var subject = numericId.ToString(CultureInfo.InvariantCulture);
        var login = ReadString(user, "login");
        var displayName = ReadString(user, "name") ?? login;

        var (email, emailVerified) = await FetchPrimaryVerifiedEmailAsync(client, accessToken, ct);
        return new ExternalOwnerIdentity(Issuer, subject, email, emailVerified, null, login, displayName);
    }

    private async Task<(string? Email, bool Verified)> FetchPrimaryVerifiedEmailAsync(
        HttpClient client,
        string accessToken,
        CancellationToken ct)
    {
        var expectedOrigin = new Uri(ApiOrigin).GetLeftPart(UriPartial.Authority);
        Uri? nextUri = new(ApiOrigin + "/user/emails?per_page=100");
        var pages = 0;

        while (nextUri is not null && pages < MaxEmailPages)
        {
            pages++;
            using var request = CreateApiRequest(nextUri, accessToken);
            using var response = await SendAsync(client, request, ct);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                return (null, false);
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new OidcProviderUnavailable();
            if (!response.IsSuccessStatusCode)
                throw new OidcProviderUnavailable();

            using var doc = await ReadBoundedJsonAsync(response, JsonValueKind.Array, ct);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var primary = item.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True;
                var verified = item.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
                if (primary && verified && ReadString(item, "email") is { Length: > 0 and <= 320 } email)
                    return (email, true);
            }

            nextUri = ReadNextPageUri(response.Headers, expectedOrigin);
        }

        return (null, false);
    }

    private static Uri? ReadNextPageUri(HttpResponseHeaders headers, string expectedOrigin)
    {
        if (!headers.TryGetValues("Link", out var values))
            return null;
        foreach (var header in values)
        {
            var match = NextLinkRegex().Match(header);
            if (!match.Success) continue;
            var candidate = match.Groups[1].Value.Trim();
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && string.Equals(uri.GetLeftPart(UriPartial.Authority), expectedOrigin, StringComparison.OrdinalIgnoreCase)
                && (uri.Scheme == "https" || expectedOrigin.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                    || expectedOrigin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)))
                return uri;
            // Reject any rel="next" URL outside the expected GitHub API origin.
            return null;
        }
        return null;
    }

    private HttpClient CreateClient(Uri uri) =>
        ExternalAuthHttpClient.CreateClient(clients, uri, outbound, allowLoopback: IsLoopbackUri(ApiOrigin));

    private static bool IsLoopbackUri(string rawUri) =>
        Uri.TryCreate(rawUri, UriKind.Absolute, out var uri)
        && Hosting.RequestTransport.IsLoopbackHost(uri.IdnHost);

    private static HttpRequestMessage CreateApiRequest(Uri uri, string? accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd(UserAgentHeader);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ApiAcceptHeader));
        request.Headers.Add("X-GitHub-Api-Version", ApiVersionHeader);
        if (!string.IsNullOrEmpty(accessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await client.SendAsync(request, ct); }
        catch (HttpRequestException) { throw new OidcProviderUnavailable(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new OidcProviderUnavailable(); }
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(
        HttpResponseMessage response,
        JsonValueKind expectedKind,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new OidcProviderUnavailable();
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        try
        {
            var document = await JsonDocument.ParseAsync(buffer, cancellationToken: ct);
            if (document.RootElement.ValueKind == expectedKind)
                return document;
            document.Dispose();
            throw new OidcProviderUnavailable();
        }
        catch (JsonException)
        {
            throw new OidcProviderUnavailable();
        }
    }

    private static string? ReadString(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

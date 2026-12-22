using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Cairn.Server.Identity;

internal sealed class OidcExternalAuthAdapter(
    IHttpClientFactory clients,
    ExternalAuthOutboundOptions outbound,
    TimeProvider clock) : IExternalAuthAdapter
{
    private static readonly JsonWebTokenHandler Tokens = new() { MaximumTokenSizeInBytes = 32 * 1024 };
    private static readonly string[] SigningAlgorithms =
    [
        "RS256", "RS384", "RS512",
        "PS256", "PS384", "PS512",
        "ES256", "ES384", "ES512"
    ];
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<CacheKey, CachedDiscovery> discoveryCache = new();
    private readonly ConcurrentDictionary<CacheKey, CachedJwks> jwksCache = new();
    private readonly ConcurrentDictionary<CacheKey, SemaphoreSlim> keyLocks = new();

    private long jwksGeneration;

    private readonly record struct CacheKey(Guid? Id, int Version, string Authority);
    private sealed record CachedDiscovery(ProviderMetadata Metadata, DateTimeOffset ExpiresAt);
    private sealed record CachedJwks(IList<SecurityKey> Keys, HashSet<string> Kids, DateTimeOffset ExpiresAt, long Generation);
    private sealed record ProviderMetadata(
        string Issuer,
        Uri AuthorizationEndpoint,
        Uri TokenEndpoint,
        Uri JwksUri,
        bool UseBasicAuthentication);

    internal void Evict(Guid? id, int version, string authority)
    {
        var key = new CacheKey(id, version, authority);
        discoveryCache.TryRemove(key, out _);
        jwksCache.TryRemove(key, out _);
    }

    internal void EvictAll()
    {
        discoveryCache.Clear();
        jwksCache.Clear();
    }

    public async Task<string> BuildAuthorizeUrlAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        string state,
        string nonce,
        string codeVerifier,
        CancellationToken ct)
    {
        var metadata = await GetDiscoveryAsync(provider, forceRefresh: false, ct);
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = provider.ClientId,
            ["scope"] = string.IsNullOrWhiteSpace(provider.Scopes)
                ? (provider.Kind == ExternalAuthConstants.KindGoogle
                    ? ExternalAuthConstants.DefaultGoogleScopes
                    : ExternalAuthConstants.DefaultOidcScopes)
                : provider.Scopes,
            ["redirect_uri"] = redirectUri,
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)))
        };
        if (provider.Kind == ExternalAuthConstants.KindGoogle && provider.GoogleSelectAccount)
            parameters["prompt"] = "select_account";

        if (QueryHelpers.ParseQuery(metadata.AuthorizationEndpoint.Query).Keys.Any(parameters.ContainsKey))
            throw new OidcProviderUnavailable();
        return QueryHelpers.AddQueryString(metadata.AuthorizationEndpoint.AbsoluteUri, parameters);
    }

    public async Task<ExternalOwnerIdentity?> ExchangeAndVerifyAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        ExternalCallbackInput callback,
        string nonce,
        string codeVerifier,
        CancellationToken ct)
    {
        var metadata = await GetDiscoveryAsync(provider, forceRefresh: false, ct);
        if (callback.ResponseIssuer is not null && !string.Equals(callback.ResponseIssuer, metadata.Issuer, StringComparison.Ordinal))
            return null;

        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = provider.ClientId,
            ["redirect_uri"] = redirectUri,
            ["code"] = callback.Code,
            ["code_verifier"] = codeVerifier
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint);
        if (provider.ClientSecret is { Length: > 0 } secret)
        {
            if (metadata.UseBasicAuthentication)
            {
                var credentials = $"{WebUtility.UrlEncode(provider.ClientId)}:{WebUtility.UrlEncode(secret)}";
                request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
                parameters.Remove("client_id");
            }
            else
            {
                parameters["client_secret"] = secret;
            }
        }
        request.Content = new FormUrlEncodedContent(parameters);

        using var tokenClient = CreateClient(provider.Authority, metadata.TokenEndpoint);
        using var response = await SendAsync(tokenClient, request, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;
        using var tokenResponse = await ReadJsonAsync(response, ct);
        if (ReadString(tokenResponse.RootElement, "id_token") is not { Length: > 0 and <= 32768 } token)
            return null;

        var tokenKid = ReadTokenKid(token);
        var jwksRefreshed = false;
        var jwks = await GetJwksAsync(provider, metadata.JwksUri, forceRefresh: false, staleGeneration: null, ct);
        if (ShouldCache(provider.Authority) && tokenKid is not null && !jwks.Kids.Contains(tokenKid))
        {
            jwksRefreshed = true;
            jwks = await GetJwksAsync(provider, metadata.JwksUri, forceRefresh: true, staleGeneration: jwks.Generation, ct);
        }

        var result = await ValidateIdTokenAsync(token, metadata.Issuer, provider.ClientId, jwks.Keys);
        if (!result.IsValid
            && !jwksRefreshed
            && result.Exception is SecurityTokenSignatureKeyNotFoundException
            && ShouldCache(provider.Authority))
        {
            jwksRefreshed = true;
            jwks = await GetJwksAsync(provider, metadata.JwksUri, forceRefresh: true, staleGeneration: jwks.Generation, ct);
            result = await ValidateIdTokenAsync(token, metadata.Issuer, provider.ClientId, jwks.Keys);
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken id
            || !string.Equals(id.Issuer, metadata.Issuer, StringComparison.Ordinal))
            return null;

        // Read the signed JSON directly to preserve claim types, including single-element arrays.
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(id.EncodedPayload));
        var claims = payload.RootElement;
        if (ReadString(claims, "nonce") is not { } actualNonce || !OidcTransactionCookie.MatchesSecret(nonce, actualNonce)
            || ReadString(claims, "sub") is not { Length: > 0 and <= 255 } subject || string.IsNullOrWhiteSpace(subject)
            || (claims.TryGetProperty("azp", out _) || id.Audiences.Skip(1).Any())
                && !string.Equals(ReadString(claims, "azp"), provider.ClientId, StringComparison.Ordinal))
            return null;

        var verified = claims.TryGetProperty("email_verified", out var claim)
            && (claim.ValueKind == JsonValueKind.True || claim.ValueKind == JsonValueKind.String && claim.GetString() == "true");
        var email = ReadString(claims, "email");
        var hostedDomain = ReadString(claims, "hd");
        var displayName = ReadString(claims, "name");
        return new ExternalOwnerIdentity(id.Issuer, subject, email, verified, hostedDomain, null, displayName);
    }

    public async Task<ExternalProviderTestResult> TestConfigurationAsync(
        ResolvedExternalProvider provider,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var checks = new List<ExternalAuthCheck>();
        var warnings = new List<string>();

        if (provider.Kind == ExternalAuthConstants.KindGoogle && provider.SecretStatus != SecretStatus.Ok)
        {
            checks.Add(new("client_secret", false, "Google 登录需要已保存且可解密的 ClientSecret。"));
            stopwatch.Stop();
            return new(false, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }
        if (provider.SecretStatus == SecretStatus.NeedsReentry)
        {
            checks.Add(new("client_secret", false, "当前密钥无法解密，请重新录入 ClientSecret。"));
            stopwatch.Stop();
            return new(false, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }

        try
        {
            var metadata = await GetDiscoveryAsync(provider, forceRefresh: true, ct);
            checks.Add(new("discovery", true, "发现文档拉取成功，且 issuer 与配置一致。"));
            var jwks = await GetJwksAsync(provider, metadata.JwksUri, forceRefresh: true, staleGeneration: null, ct);
            checks.Add(new("jwks", true, $"成功获取 {jwks.Keys.Count} 把受支持的签名公钥。"));
            checks.Add(new("auth_method", true, metadata.UseBasicAuthentication ? "令牌端点认证方式：client_secret_basic" : "令牌端点认证方式：client_secret_post / none"));
            if (provider.SecretStatus == SecretStatus.Ok)
                warnings.Add("发现文档与公钥验证通过，但 ClientSecret 仍需通过一次完整登录或绑定流程端到端验证。");
            stopwatch.Stop();
            return new(true, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }
        catch (OidcProviderUnavailable)
        {
            checks.Add(new("discovery", false, "无法获取有效的 OIDC 发现文档或签名公钥（请检查地址、TLS、出站代理或 issuer 精确匹配）。"));
            stopwatch.Stop();
            return new(false, provider.Kind, checks, warnings, stopwatch.ElapsedMilliseconds);
        }
    }

    private async Task<TokenValidationResult> ValidateIdTokenAsync(
        string token,
        string issuer,
        string clientId,
        IList<SecurityKey> keys) =>
        await Tokens.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidAlgorithms = SigningAlgorithms,
            IssuerSigningKeys = keys,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidIssuer = issuer,
            ValidateIssuer = true,
            ValidAudience = clientId,
            ValidateAudience = true,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        });

    private async Task<ProviderMetadata> GetDiscoveryAsync(
        ResolvedExternalProvider provider,
        bool forceRefresh,
        CancellationToken ct)
    {
        var cacheable = ShouldCache(provider.Authority);
        var key = new CacheKey(provider.Id, provider.Version, provider.Authority);
        var now = clock.GetUtcNow();

        if (cacheable && !forceRefresh && discoveryCache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
            return cached.Metadata;

        if (!cacheable)
            return await FetchDiscoveryAsync(provider, ct);

        var gate = keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            now = clock.GetUtcNow();
            if (!forceRefresh && discoveryCache.TryGetValue(key, out cached) && cached.ExpiresAt > now)
                return cached.Metadata;
            var fetched = await FetchDiscoveryAsync(provider, ct);
            discoveryCache[key] = new(fetched, now + CacheTtl);
            return fetched;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ProviderMetadata> FetchDiscoveryAsync(ResolvedExternalProvider provider, CancellationToken ct)
    {
        var discoveryUri = new Uri(provider.Authority.TrimEnd('/') + "/.well-known/openid-configuration");
        using var client = CreateClient(provider.Authority, discoveryUri);
        using var request = new HttpRequestMessage(HttpMethod.Get, discoveryUri);
        using var response = await SendAsync(client, request, ct);
        using var document = await ReadJsonAsync(response, ct);
        var root = document.RootElement;
        var issuer = ReadString(root, "issuer");
        if (!string.Equals(issuer, provider.Authority, StringComparison.Ordinal))
            throw new OidcProviderUnavailable();

        var useBasic = false;
        if (!string.IsNullOrEmpty(provider.ClientSecret))
        {
            var methods = ReadStrings(root, "token_endpoint_auth_methods_supported");
            if (!methods.Contains("client_secret_post", StringComparer.Ordinal))
            {
                if (methods.Length != 0 && !methods.Contains("client_secret_basic", StringComparer.Ordinal))
                    throw new OidcProviderUnavailable();
                useBasic = true;
            }
        }
        return new ProviderMetadata(
            issuer!,
            Endpoint(provider.Authority, root, "authorization_endpoint"),
            Endpoint(provider.Authority, root, "token_endpoint"),
            Endpoint(provider.Authority, root, "jwks_uri"),
            useBasic);
    }

    private async Task<CachedJwks> GetJwksAsync(
        ResolvedExternalProvider provider,
        Uri jwksUri,
        bool forceRefresh,
        long? staleGeneration,
        CancellationToken ct)
    {
        var cacheable = ShouldCache(provider.Authority);
        var key = new CacheKey(provider.Id, provider.Version, provider.Authority);
        var now = clock.GetUtcNow();

        if (cacheable && !forceRefresh && jwksCache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
            return cached;

        if (!cacheable)
            return await FetchJwksAsync(provider.Authority, jwksUri, now, ct);

        var gate = keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            now = clock.GetUtcNow();
            if (jwksCache.TryGetValue(key, out cached) && cached.ExpiresAt > now)
            {
                if (!forceRefresh || (staleGeneration is { } gen && cached.Generation != gen))
                    return cached;
            }
            var fetched = await FetchJwksAsync(provider.Authority, jwksUri, now, ct);
            jwksCache[key] = fetched;
            return fetched;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<CachedJwks> FetchJwksAsync(string authority, Uri jwksUri, DateTimeOffset now, CancellationToken ct)
    {
        using var client = CreateClient(authority, jwksUri);
        using var request = new HttpRequestMessage(HttpMethod.Get, jwksUri);
        using var response = await SendAsync(client, request, ct);
        using var jwks = await ReadJsonAsync(response, ct);
        var keys = ReadSigningKeys(jwks.RootElement);
        var kids = keys.Select(k => k.KeyId).Where(kid => !string.IsNullOrEmpty(kid)).ToHashSet(StringComparer.Ordinal);
        return new CachedJwks(keys, kids, now + CacheTtl, Interlocked.Increment(ref jwksGeneration));
    }

    private HttpClient CreateClient(string authority, Uri uri) =>
        ExternalAuthHttpClient.CreateClient(clients, uri, outbound, allowLoopback: IsLoopbackAuthority(authority));

    private static bool IsLoopbackAuthority(string authority) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri)
        && Hosting.RequestTransport.IsLoopbackHost(uri.IdnHost);

    private static bool ShouldCache(string authority) =>
        authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string? ReadTokenKid(string token)
    {
        try
        {
            if (Tokens.CanReadToken(token))
            {
                var jwt = Tokens.ReadJsonWebToken(token);
                return string.IsNullOrEmpty(jwt.Kid) ? null : jwt.Kid;
            }
        }
        catch (Exception error) when (error is ArgumentException or SecurityTokenException) { }
        return null;
    }

    private static Uri Endpoint(string authority, JsonElement metadata, string name)
    {
        if (ReadString(metadata, name) is not { Length: > 0 and <= 2048 } value
            || !PersonalOidcOptions.TryEndpoint(value, allowQuery: true, out var endpoint)
            || (endpoint.Scheme != "https" && !authority.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            throw new OidcProviderUnavailable();
        }
        if (!IsLoopbackAuthority(authority) && ExternalAuthHttpClient.IsOutboundLoopbackHost(endpoint.IdnHost))
            throw new OidcProviderUnavailable();
        return endpoint;
    }

    private static IList<SecurityKey> ReadSigningKeys(JsonElement root)
    {
        try
        {
            var keys = new JsonWebKeySet(root.GetRawText()).Keys.Where(key =>
                key.Kty is "RSA" or "EC" && key.Use is null or "" or "sig"
                && (key.KeyOps.Count == 0 || key.KeyOps.Contains("verify", StringComparer.Ordinal))
                && (string.IsNullOrEmpty(key.Alg) || SigningAlgorithms.Contains(key.Alg, StringComparer.Ordinal)))
                .Cast<SecurityKey>().ToArray();
            return keys.Length > 0 ? keys : throw new OidcProviderUnavailable();
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new OidcProviderUnavailable();
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await client.SendAsync(request, ct); }
        catch (HttpRequestException) { throw new OidcProviderUnavailable(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new OidcProviderUnavailable(); }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) throw new OidcProviderUnavailable();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            throw new OidcProviderUnavailable();
        }
        catch (JsonException) { throw new OidcProviderUnavailable(); }
    }

    private static string? ReadString(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string[] ReadStrings(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];
}

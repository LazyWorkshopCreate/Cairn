using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Cairn.Server.Identity;

public interface IPersonalAuthStrategy
{
    Task<string> AuthorizeAsync(string redirectUri, string state, string nonce, string verifier, CancellationToken ct);
    Task<OidcOwnerIdentity?> VerifyAsync(string redirectUri, string code, string nonce, string verifier,
        string? responseIssuer, CancellationToken ct);
}

public sealed class OidcOwnerIdentity(string issuer, string subject, string? email, bool emailVerified)
{
    public string Issuer { get; } = issuer;
    public string Subject { get; } = subject;
    public string? Email { get; } = email;
    public bool EmailVerified { get; } = emailVerified;
}

internal sealed class OidcProviderUnavailable : Exception;

internal sealed class PersonalOidcService(PersonalAuthOptions auth, IHttpClientFactory clients) : IPersonalAuthStrategy
{
    internal const string ClientName = "PersonalOidc";
    private static readonly JsonWebTokenHandler Tokens = new() { MaximumTokenSizeInBytes = 32 * 1024 };
    private static readonly string[] SigningAlgorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512",
        "ES256", "ES384", "ES512"];

    private PersonalOidcOptions Options => auth.Oidc!;

    public async Task<string> AuthorizeAsync(string redirectUri, string state, string nonce, string verifier, CancellationToken ct)
    {
        using var client = clients.CreateClient(ClientName);
        var provider = await DiscoverAsync(client, ct);
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = Options.ClientId, ["scope"] = Options.Scopes,
            ["redirect_uri"] = redirectUri, ["state"] = state, ["nonce"] = nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        if (QueryHelpers.ParseQuery(provider.AuthorizationEndpoint.Query).Keys.Any(parameters.ContainsKey))
            throw new OidcProviderUnavailable();
        return QueryHelpers.AddQueryString(provider.AuthorizationEndpoint.AbsoluteUri, parameters);
    }

    public async Task<OidcOwnerIdentity?> VerifyAsync(string redirectUri, string code, string nonce, string verifier,
        string? responseIssuer, CancellationToken ct)
    {
        using var client = clients.CreateClient(ClientName);
        var provider = await DiscoverAsync(client, ct);
        if (responseIssuer is not null && !string.Equals(responseIssuer, provider.Issuer, StringComparison.Ordinal))
            return null;
        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = Options.ClientId,
            ["redirect_uri"] = redirectUri, ["code"] = code, ["code_verifier"] = verifier
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, provider.TokenEndpoint);
        if (Options.ClientSecret is { } secret)
        {
            if (provider.UseBasicAuthentication)
            {
                var credentials = $"{WebUtility.UrlEncode(Options.ClientId)}:{WebUtility.UrlEncode(secret)}";
                request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
                parameters.Remove("client_id");
            }
            else parameters["client_secret"] = secret;
        }
        request.Content = new FormUrlEncodedContent(parameters);
        using var response = await SendAsync(client, request, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;
        using var tokenResponse = await ReadJsonAsync(response, ct);
        if (ReadString(tokenResponse.RootElement, "id_token") is not { Length: > 0 and <= 32768 } token)
            return null;

        using var jwksRequest = new HttpRequestMessage(HttpMethod.Get, provider.JwksUri);
        using var jwksResponse = await SendAsync(client, jwksRequest, ct);
        using var jwks = await ReadJsonAsync(jwksResponse, ct);
        var keys = ReadSigningKeys(jwks.RootElement);
        var result = await Tokens.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidAlgorithms = SigningAlgorithms,
            IssuerSigningKeys = keys, ValidateIssuerSigningKey = true, RequireSignedTokens = true,
            ValidIssuer = provider.Issuer, ValidateIssuer = true,
            ValidAudience = Options.ClientId, ValidateAudience = true, IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireExpirationTime = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromMinutes(1)
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken id
            || !string.Equals(id.Issuer, provider.Issuer, StringComparison.Ordinal))
            return null;

        // Read the signed JSON directly to preserve claim types, including single-element arrays.
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(id.EncodedPayload));
        var claims = payload.RootElement;
        if (ReadString(claims, "nonce") is not { } actualNonce || !OidcTransactionCookie.MatchesSecret(nonce, actualNonce)
            || ReadString(claims, "sub") is not { Length: > 0 and <= 255 } subject || string.IsNullOrWhiteSpace(subject)
            || (claims.TryGetProperty("azp", out _) || id.Audiences.Skip(1).Any())
                && !string.Equals(ReadString(claims, "azp"), Options.ClientId, StringComparison.Ordinal))
            return null;
        var verified = claims.TryGetProperty("email_verified", out var claim)
            && (claim.ValueKind == JsonValueKind.True || claim.ValueKind == JsonValueKind.String && claim.GetString() == "true");
        return new(id.Issuer, subject, ReadString(claims, "email"), verified);
    }

    private async Task<Provider> DiscoverAsync(HttpClient client, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Options.Authority.TrimEnd('/') + "/.well-known/openid-configuration");
        using var response = await SendAsync(client, request, ct);
        using var document = await ReadJsonAsync(response, ct);
        var root = document.RootElement;
        var issuer = ReadString(root, "issuer");
        if (!string.Equals(issuer, Options.Authority, StringComparison.Ordinal))
            throw new OidcProviderUnavailable();
        var useBasic = false;
        if (Options.ClientSecret is not null)
        {
            var methods = ReadStrings(root, "token_endpoint_auth_methods_supported");
            if (!methods.Contains("client_secret_post", StringComparer.Ordinal))
            {
                if (methods.Length != 0 && !methods.Contains("client_secret_basic", StringComparer.Ordinal))
                    throw new OidcProviderUnavailable();
                useBasic = true;
            }
        }
        return new(issuer!, Endpoint(root, "authorization_endpoint"), Endpoint(root, "token_endpoint"),
            Endpoint(root, "jwks_uri"), useBasic);
    }

    private Uri Endpoint(JsonElement metadata, string name) =>
        ReadString(metadata, name) is { Length: > 0 and <= 2048 } value
        && PersonalOidcOptions.TryEndpoint(value, allowQuery: true, out var endpoint)
        && (endpoint.Scheme == "https" || Options.Authority.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ? endpoint : throw new OidcProviderUnavailable();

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
        catch (Exception error) when (error is ArgumentException or JsonException) { throw new OidcProviderUnavailable(); }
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

    private sealed record Provider(string Issuer, Uri AuthorizationEndpoint, Uri TokenEndpoint, Uri JwksUri,
        bool UseBasicAuthentication);
}

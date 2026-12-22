using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Cairn.Server.Tests.Infrastructure;

internal sealed class LoopbackOidcProvider : IAsyncDisposable
{
    internal const string ClientId = "cairn-test-client";
    private readonly WebApplication app;
    private readonly RSA rsa = RSA.Create(2048);
    private readonly RSA wrongKey = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, Grant> grants = new();
    private readonly ConcurrentBag<string> credentials = [];
    private int discoveries;
    private int redemptions;

    internal string Issuer { get; }
    internal string? ClientSecret { get; set; }
    internal bool RequireBasicAuthentication { get; set; }
    internal Profile Next { get; set; } = new();
    internal int Discoveries => Volatile.Read(ref discoveries);
    internal int Redemptions => Volatile.Read(ref redemptions);
    internal IEnumerable<string> Credentials => credentials;

    internal sealed record Profile(string Subject = "cairn-owner", string Email = "owner@example.test",
        object? Verified = null, string? Fault = null, bool MultipleAudiences = false, string? AuthorizedParty = null);
    private sealed record Grant(string Challenge, string Nonce, string RedirectUri, Profile Profile);

    private LoopbackOidcProvider(WebApplication app, string issuer)
    {
        this.app = app;
        Issuer = issuer;
        var origin = Issuer.TrimEnd('/');
        var endpoints = app.MapGroup(new Uri(origin).AbsolutePath.TrimEnd('/'));
        var key = rsa.ExportParameters(false);
        endpoints.MapGet("/.well-known/openid-configuration", () =>
        {
            Interlocked.Increment(ref discoveries);
            return Results.Json(new
            {
                issuer = Issuer, authorization_endpoint = origin + "/authorize",
                token_endpoint = Next.Fault == "insecure_metadata" ? "http://idp.example.test/token" : origin + "/token",
                jwks_uri = origin + "/jwks",
                token_endpoint_auth_methods_supported = RequireBasicAuthentication
                    ? new[] { "client_secret_basic" } : new[] { "client_secret_post", "none" }
            });
        });
        endpoints.MapGet("/jwks", () => Results.Json(new
        {
            keys = new[] { new { kty = "RSA", kid = "test-rsa", use = "sig", alg = "RS256",
                n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent) } }
        }));
        endpoints.MapGet("/authorize", Authorize);
        endpoints.MapPost("/token", RedeemAsync);
    }

    internal static async Task<LoopbackOidcProvider> StartAsync(CancellationToken ct, string issuerPath = "")
    {
        var port = SharedPostgresFixture.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var provider = new LoopbackOidcProvider(app, $"http://localhost:{port}{issuerPath}");
        try
        {
            await app.StartAsync(ct);
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    private IResult Authorize(HttpRequest request)
    {
        var query = request.Query;
        if (query["client_id"] != ClientId || query["response_type"] != "code" || query["code_challenge_method"] != "S256"
            || !query["scope"].ToString().Split(' ').Contains("openid")
            || query["code_challenge"].ToString().Length != 43
            || !Uri.TryCreate(query["redirect_uri"].ToString(), UriKind.Absolute, out var callback)
            || callback.IdnHost is not ("127.0.0.1" or "localhost" or "cairn.example.test")
            || !(callback.AbsolutePath == "/v1/auth/oidc/callback"
                || (callback.AbsolutePath.StartsWith("/v1/auth/oidc/providers/", StringComparison.Ordinal)
                    && callback.AbsolutePath.EndsWith("/callback", StringComparison.Ordinal))))
            return Results.BadRequest();

        if (request.GetTypedHeaders().Accept.Any(value => value.MediaType.Value == "text/html")
            && !query.ContainsKey("account"))
        {
            var owner = WebUtility.HtmlEncode(QueryHelpers.AddQueryString(request.Path + request.QueryString, "account", "owner"));
            var second = WebUtility.HtmlEncode(QueryHelpers.AddQueryString(request.Path + request.QueryString, "account", "second"));
            return Results.Content($"""
                <!doctype html><html lang="en"><title>OIDC test provider</title>
                <a href="{owner}">Authorize owner</a><a href="{second}">Authorize second account</a></html>
                """, "text/html");
        }
        var code = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var nonce = query["nonce"].ToString();
        var state = query["state"].ToString();
        var profile = query["account"] == "second" ? new Profile("second-browser-account") : Next;
        credentials.Add(code);
        credentials.Add(nonce);
        credentials.Add(state);
        var challenge = profile.Fault == "pkce"
            ? Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)) : query["code_challenge"].ToString();
        grants[code] = new(challenge, nonce, callback.AbsoluteUri, profile);
        return Results.Redirect(QueryHelpers.AddQueryString(callback.AbsoluteUri, new Dictionary<string, string?>
        {
            ["code"] = code, ["state"] = state, ["iss"] = Issuer
        }));
    }

    private async Task<IResult> RedeemAsync(HttpRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref redemptions);
        var form = await request.ReadFormAsync(ct);
        var verifier = form["code_verifier"].ToString();
        credentials.Add(verifier);
        if (form["grant_type"] != "authorization_code" || !ValidClient(request, form)
            || !grants.TryRemove(form["code"].ToString(), out var grant) || form["redirect_uri"] != grant.RedirectUri
            || verifier.Length != 43
            || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != grant.Challenge)
            return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
        var profile = grant.Profile;
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = profile.Subject, ["email"] = profile.Email,
            ["nonce"] = profile.Fault == "nonce" ? "wrong-nonce" : grant.Nonce
        };
        if (profile.Fault != "email_missing") claims["email_verified"] = profile.Verified ?? true;
        if (profile.AuthorizedParty is not null) claims["azp"] = profile.AuthorizedParty;
        var signingKey = new RsaSecurityKey(profile.Fault == "signature" ? wrongKey : rsa) { KeyId = "test-rsa" };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = profile.Fault == "issuer" ? Issuer + "/different" : Issuer,
            Audience = profile.Fault == "audience" ? ClientId + "/" : ClientId,
            NotBefore = now.AddMinutes(-5),
            Expires = profile.Fault == "expiry" ? now.AddMinutes(-2) : now.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
        };
        if (profile.MultipleAudiences) descriptor.Audiences.Add("another-client");
        var token = new JsonWebTokenHandler().CreateToken(descriptor);
        credentials.Add(token);
        return Results.Json(new { id_token = token, token_type = "Bearer" });
    }

    private bool ValidClient(HttpRequest request, IFormCollection form)
    {
        if (!RequireBasicAuthentication)
            return form["client_id"] == ClientId && (ClientSecret is null || form["client_secret"] == ClientSecret);
        var credentials = WebUtility.UrlEncode(ClientId) + ":" + WebUtility.UrlEncode(ClientSecret);
        var authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials));
        return request.Headers.Authorization == authorization
            && !form.ContainsKey("client_id") && !form.ContainsKey("client_secret");
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        rsa.Dispose();
        wrongKey.Dispose();
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Cairn.Server.Tests.Infrastructure;

internal sealed class LoopbackGitHubProvider : IAsyncDisposable
{
    internal const string ClientId = "gh-test-client-id";
    internal const string ClientSecret = "gh-test-client-secret";

    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, Grant> grants = new();
    private int emailRequests;

    internal string BaseUrl { get; }
    internal string AuthorizeEndpoint => BaseUrl + "/login/oauth/authorize";
    internal string TokenEndpoint => BaseUrl + "/login/oauth/access_token";
    internal string ApiOrigin => BaseUrl;
    internal int EmailRequests => Volatile.Read(ref emailRequests);

    internal string? TokenHttp200Error { get; set; }
    internal bool EmitRefreshToken { get; set; }
    internal string UserType { get; set; } = "User";
    internal long UserId { get; set; } = 123456789;
    internal string UserLogin { get; set; } = "octocat";
    internal string? UserName { get; set; } = "The Octocat";
    internal int EmailsStatusCode { get; set; } = 200;
    internal bool PaginateEmails { get; set; }
    internal string? ExternalNextLinkOrigin { get; set; }
    internal int TotalEmailPages { get; set; } = 1;
    internal string PrimaryVerifiedEmail { get; set; } = "octocat@example.test";
    internal string? LastUserAgent { get; private set; }
    internal string? LastApiVersion { get; private set; }
    internal string? LastApiAccept { get; private set; }
    internal string? LastTokenAccept { get; private set; }

    private sealed record Grant(string CodeChallenge, string RedirectUri);

    private LoopbackGitHubProvider(WebApplication app, string baseUrl)
    {
        this.app = app;
        BaseUrl = baseUrl;

        app.MapGet("/login/oauth/authorize", (HttpRequest request) =>
        {
            var query = request.Query;
            var code = Base64UrlEncoderHelper.Encode(RandomNumberGenerator.GetBytes(24));
            grants[code] = new(query["code_challenge"].ToString(), query["redirect_uri"].ToString());
            return Results.Redirect(QueryHelpers.AddQueryString(query["redirect_uri"].ToString(), new Dictionary<string, string?>
            {
                ["code"] = code,
                ["state"] = query["state"].ToString()
            }));
        });

        app.MapPost("/login/oauth/access_token", async (HttpRequest request, CancellationToken ct) =>
        {
            LastTokenAccept = request.Headers.Accept.ToString();
            var form = await request.ReadFormAsync(ct);
            if (!string.IsNullOrEmpty(TokenHttp200Error))
                return Results.Json(new { error = TokenHttp200Error, error_description = "secret-detail-never-leak" });

            var code = form["code"].ToString();
            var verifier = form["code_verifier"].ToString();
            if (form["client_id"] != ClientId || form["client_secret"] != ClientSecret
                || !grants.TryRemove(code, out var grant)
                || form["redirect_uri"] != grant.RedirectUri
                || Base64UrlEncoderHelper.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != grant.CodeChallenge)
            {
                return Results.Json(new { error = "bad_verification_code" });
            }

            if (EmitRefreshToken)
            {
                return Results.Json(new
                {
                    access_token = "ghu_test_access_token_never_persist",
                    refresh_token = "ghr_test_refresh_token_never_persist",
                    token_type = "bearer"
                });
            }
            return Results.Json(new { access_token = "gho_test_access_token_never_persist", token_type = "bearer" });
        });

        app.MapGet("/user", (HttpRequest request) =>
        {
            RecordApiHeaders(request);
            if (string.IsNullOrWhiteSpace(LastUserAgent) || string.IsNullOrWhiteSpace(LastApiVersion))
                return Results.StatusCode(403);
            return Results.Json(new
            {
                type = UserType,
                id = UserId,
                login = UserLogin,
                name = UserName,
                email = (string?)null
            });
        });

        app.MapGet("/user/emails", (HttpRequest request, HttpResponse response) =>
        {
            Interlocked.Increment(ref emailRequests);
            RecordApiHeaders(request);
            if (EmailsStatusCode != 200)
                return Results.StatusCode(EmailsStatusCode);

            var page = int.TryParse(request.Query["page"], out var parsed) && parsed > 0 ? parsed : 1;
            if (PaginateEmails && page == 1)
            {
                var nextOrigin = ExternalNextLinkOrigin ?? BaseUrl;
                response.Headers["Link"] = $"<{nextOrigin}/user/emails?per_page=100&page=2>; rel=\"next\"";
                return Results.Json(new[]
                {
                    new { email = "secondary@example.test", primary = false, verified = true }
                });
            }
            if (TotalEmailPages > 2 && page < TotalEmailPages)
            {
                response.Headers["Link"] = $"<{BaseUrl}/user/emails?per_page=100&page={page + 1}>; rel=\"next\"";
                return Results.Json(new[]
                {
                    new { email = $"page{page}@example.test", primary = false, verified = true }
                });
            }

            return Results.Json(new[]
            {
                new { email = "unverified@example.test", primary = false, verified = false },
                new { email = PrimaryVerifiedEmail, primary = true, verified = true }
            });
        });

        app.MapGet("/meta", (HttpRequest request) =>
        {
            RecordApiHeaders(request);
            return Results.Json(new { verifiable_password_authentication = false });
        });
    }

    internal string SeedGrant(string codeChallenge, string redirectUri)
    {
        var code = Base64UrlEncoderHelper.Encode(RandomNumberGenerator.GetBytes(24));
        grants[code] = new(codeChallenge, redirectUri);
        return code;
    }

    internal static async Task<LoopbackGitHubProvider> StartAsync(CancellationToken ct)
    {
        var port = SharedPostgresFixture.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var provider = new LoopbackGitHubProvider(app, $"http://127.0.0.1:{port}");
        await app.StartAsync(ct);
        return provider;
    }

    private void RecordApiHeaders(HttpRequest request)
    {
        LastUserAgent = request.Headers.UserAgent.ToString();
        LastApiVersion = request.Headers["X-GitHub-Api-Version"].ToString();
        LastApiAccept = request.Headers.Accept.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }

    private static class Base64UrlEncoderHelper
    {
        public static string Encode(byte[] bytes) =>
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(bytes);
    }
}

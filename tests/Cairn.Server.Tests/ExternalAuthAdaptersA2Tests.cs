using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Identity;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Tests;

public sealed class ExternalAuthAdaptersA2Tests(SharedPostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GoogleAdapterCachesHttpsDiscoveryRotatesKidAndEnforcesDomainRules()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var rsa1 = RSA.Create(2048);
        using var rsa2 = RSA.Create(2048);
        var activeKid = "kid-1";
        var activeRsa = rsa1;
        var currentEmail = "owner@gmail.com";
        var currentVerified = true;
        string? currentHd = null;
        var discoveries = 0;
        var jwksCalls = 0;
        var serveBothKeys = false;

        var handler = new DelegateHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/.well-known/openid-configuration")
            {
                discoveries++;
                return JsonResponse(new
                {
                    issuer = ExternalAuthConstants.GoogleAuthority,
                    authorization_endpoint = "https://accounts.google.com/o/oauth2/v2/auth",
                    token_endpoint = "https://oauth2.googleapis.com/token",
                    jwks_uri = "https://www.googleapis.com/oauth2/v3/certs",
                    token_endpoint_auth_methods_supported = new[] { "client_secret_post" }
                });
            }
            if (path == "/oauth2/v3/certs")
            {
                jwksCalls++;
                var k1 = rsa1.ExportParameters(false);
                var k2 = rsa2.ExportParameters(false);
                var keys = serveBothKeys
                    ? new object[]
                    {
                        new { kty = "RSA", kid = "kid-1", use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(k1.Modulus), e = Base64UrlEncoder.Encode(k1.Exponent) },
                        new { kty = "RSA", kid = "kid-2", use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(k2.Modulus), e = Base64UrlEncoder.Encode(k2.Exponent) }
                    }
                    : new object[]
                    {
                        new { kty = "RSA", kid = activeKid, use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(activeRsa.ExportParameters(false).Modulus), e = Base64UrlEncoder.Encode(activeRsa.ExportParameters(false).Exponent) }
                    };
                return JsonResponse(new { keys });
            }
            if (path == "/token")
            {
                var now = clock.GetUtcNow().UtcDateTime;
                var claims = new Dictionary<string, object>
                {
                    ["sub"] = "google-sub-001",
                    ["nonce"] = "nonce-123",
                    ["email"] = currentEmail,
                    ["email_verified"] = currentVerified
                };
                if (currentHd is not null) claims["hd"] = currentHd;
                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = ExternalAuthConstants.GoogleAuthority,
                    Audience = "google-cid",
                    NotBefore = now.AddMinutes(-1),
                    Expires = now.AddMinutes(5),
                    Claims = claims,
                    SigningCredentials = new SigningCredentials(new RsaSecurityKey(activeRsa) { KeyId = activeKid }, SecurityAlgorithms.RsaSha256)
                });
                return JsonResponse(new { id_token = token });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new OidcExternalAuthAdapter(
            new FixedFactory(handler),
            new ExternalAuthOutboundOptions(null, false, false),
            clock);
        var provider = MakeGoogleProvider(selectAccount: true, allowedEmail: "owner@company.example");

        // Authorize URL carries prompt=select_account
        var authUrl = await adapter.BuildAuthorizeUrlAsync(provider, "https://cairn.example.test/v1/auth/oidc/providers/google/callback", "s", "n", "v", Ct);
        Assert.Contains("prompt=select_account", authUrl);
        Assert.Equal(1, discoveries);

        // Second authorize within 15 min uses cache
        await adapter.BuildAuthorizeUrlAsync(provider, "https://cairn.example.test/v1/auth/oidc/providers/google/callback", "s", "n", "v", Ct);
        Assert.Equal(1, discoveries);

        // Verify with kid-1
        var id1 = await adapter.ExchangeAndVerifyAsync(provider, "https://cairn.example.test/v1/auth/oidc/providers/google/callback", new("c1", null), "nonce-123", "v", Ct);
        Assert.NotNull(id1);
        Assert.Equal(1, jwksCalls);

        // Verify again with same kid-1 uses cached JWKS
        var id2 = await adapter.ExchangeAndVerifyAsync(provider, "https://cairn.example.test/v1/auth/oidc/providers/google/callback", new("c2", null), "nonce-123", "v", Ct);
        Assert.NotNull(id2);
        Assert.Equal(1, jwksCalls);

        // Rotate to kid-2 -> unknown kid triggers a single forced JWKS refresh
        activeKid = "kid-2";
        activeRsa = rsa2;
        serveBothKeys = true;
        var id3 = await adapter.ExchangeAndVerifyAsync(provider, "https://cairn.example.test/v1/auth/oidc/providers/google/callback", new("c3", null), "nonce-123", "v", Ct);
        Assert.NotNull(id3);
        Assert.Equal(2, jwksCalls);

        // Advance past 15 min -> discovery cache expires
        clock.Advance(TimeSpan.FromMinutes(16));
        await adapter.BuildAuthorizeUrlAsync(provider, "https://cairn.example.test/v1/auth/oidc/providers/google/callback", "s", "n", "v", Ct);
        Assert.Equal(2, discoveries);

        // Google email-only first bind rules
        var nonGmailId = new ExternalOwnerIdentity(ExternalAuthConstants.GoogleAuthority, "sub-1", "owner@company.example", true, null, null, null);
        Assert.False(ExternalAuthIdentityMatcher.MatchesPreauthorization(provider, nonGmailId));

        var matchingHdId = new ExternalOwnerIdentity(ExternalAuthConstants.GoogleAuthority, "sub-1", "owner@company.example", true, "company.example", null, null);
        var hdProvider = provider with { AllowedGoogleHostedDomain = "company.example" };
        Assert.True(ExternalAuthIdentityMatcher.MatchesPreauthorization(hdProvider, matchingHdId));
        var wrongHdId = new ExternalOwnerIdentity(ExternalAuthConstants.GoogleAuthority, "sub-1", "owner@company.example", true, "evil.example", null, null);
        Assert.False(ExternalAuthIdentityMatcher.MatchesPreauthorization(hdProvider, wrongHdId));

        var gmailProvider = provider with { AllowedOwnerEmail = "owner@gmail.com" };
        var gmailId = new ExternalOwnerIdentity(ExternalAuthConstants.GoogleAuthority, "sub-2", "owner@gmail.com", true, null, null, null);
        Assert.True(ExternalAuthIdentityMatcher.MatchesPreauthorization(gmailProvider, gmailId));

        // Existing bound repeat login only checks (Issuer, Subject), even if email changed and email_verified=false
        var bound = new OwnerExternalIdentity { Issuer = ExternalAuthConstants.GoogleAuthority, Subject = "sub-2" };
        var changedEmail = new ExternalOwnerIdentity(ExternalAuthConstants.GoogleAuthority, "sub-2", "changed@other.example", false, null, null, null);
        Assert.True(ExternalAuthIdentityMatcher.MatchesBoundIdentity(bound, changedEmail));
    }

    [Fact]
    public async Task GitHubAdapterSupportsDualModesHttp200ErrorsPaginationAndStatusSemantics()
    {
        await using var gh = await LoopbackGitHubProvider.StartAsync(Ct);
        var outbound = new ExternalAuthOutboundOptions(null, false, false);
        var adapter = GitHubExternalAuthAdapter.CreateForTesting(
            new LoopbackFactory(), outbound, gh.AuthorizeEndpoint, gh.TokenEndpoint, gh.ApiOrigin);
        var redirectUri = "https://cairn.example.test/v1/auth/oidc/providers/github/callback";

        // Classic OAuth App includes default scopes; GitHub App omits scope by default
        var classic = MakeGitHubProvider(ExternalAuthConstants.GitHubAppTypeClassic, selectAccount: true);
        var classicUrl = await adapter.BuildAuthorizeUrlAsync(classic, redirectUri, "st", "unused", "ver", Ct);
        Assert.Contains("scope=read%3Auser%20user%3Aemail", classicUrl);
        Assert.Contains("prompt=select_account", classicUrl);

        var ghApp = MakeGitHubProvider(ExternalAuthConstants.GitHubAppTypeApp, selectAccount: false);
        var ghAppUrl = await adapter.BuildAuthorizeUrlAsync(ghApp, redirectUri, "st", "unused", "ver", Ct);
        Assert.DoesNotContain("scope=", ghAppUrl);
        Assert.DoesNotContain("prompt=", ghAppUrl);

        // Normal exchange with pagination (primary verified email on page 2) + refresh_token ignored
        gh.PaginateEmails = true;
        gh.EmitRefreshToken = true;
        var verifier = PairingCodes.NewSecret();
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code1 = gh.SeedGrant(challenge, redirectUri);
        var id = await adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new(code1, null), "unused", verifier, Ct);
        Assert.NotNull(id);
        Assert.Equal(ExternalAuthConstants.GitHubAuthority, id.Issuer);
        Assert.Equal("123456789", id.Subject);
        Assert.Equal("octocat", id.ExternalLogin);
        Assert.Equal("octocat@example.test", id.Email);
        Assert.True(id.EmailVerified);
        Assert.Contains("application/json", gh.LastTokenAccept);
        Assert.Equal("Cairn-Server", gh.LastUserAgent);
        Assert.Equal("2022-11-28", gh.LastApiVersion);
        Assert.Contains("application/vnd.github+json", gh.LastApiAccept);
        Assert.Equal(2, gh.EmailRequests);

        // External origin Link rel="next" must be rejected (stops after page 1)
        gh.ExternalNextLinkOrigin = "https://evil.example.test";
        var codeExt = gh.SeedGrant(challenge, redirectUri);
        var idExt = await adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new(codeExt, null), "unused", verifier, Ct);
        Assert.NotNull(idExt);
        Assert.Null(idExt.Email);
        Assert.False(idExt.EmailVerified);
        gh.ExternalNextLinkOrigin = null;

        // Pagination caps at 3 pages
        gh.PaginateEmails = false;
        gh.TotalEmailPages = 5;
        var beforeCalls = gh.EmailRequests;
        var codeCap = gh.SeedGrant(challenge, redirectUri);
        var idCap = await adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new(codeCap, null), "unused", verifier, Ct);
        Assert.NotNull(idCap);
        Assert.Equal(3, gh.EmailRequests - beforeCalls);
        gh.TotalEmailPages = 1;

        // HTTP 200 JSON {"error": "..."} intercepted -> null
        gh.TokenHttp200Error = "bad_verification_code";
        Assert.Null(await adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new("any", null), "unused", verifier, Ct));
        gh.TokenHttp200Error = null;

        // Org/Bot user rejected
        gh.UserType = "Organization";
        var codeOrg = gh.SeedGrant(challenge, redirectUri);
        Assert.Null(await adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new(codeOrg, null), "unused", verifier, Ct));
        gh.UserType = "User";

        // 403 on /user/emails degrades gracefully
        gh.EmailsStatusCode = 403;
        var code403 = gh.SeedGrant(challenge, redirectUri);
        var id403 = await adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new(code403, null), "unused", verifier, Ct);
        Assert.NotNull(id403);
        Assert.Null(id403.Email);
        Assert.False(id403.EmailVerified);

        // 500 on /user/emails throws OidcProviderUnavailable
        gh.EmailsStatusCode = 500;
        var code500 = gh.SeedGrant(challenge, redirectUri);
        await Assert.ThrowsAsync<OidcProviderUnavailable>(() =>
            adapter.ExchangeAndVerifyAsync(ghApp, redirectUri, new(code500, null), "unused", verifier, Ct));
        gh.EmailsStatusCode = 200;

        // TestConfigurationAsync warns about client_secret
        var test = await adapter.TestConfigurationAsync(ghApp, Ct);
        Assert.True(test.Ok);
        Assert.NotEmpty(test.Warnings);
    }

    [Fact]
    public async Task ParallelTransactionCookiesStayIsolatedAndV1CannotBeUsedOnMultiProvider()
    {
        var dir = Directory.CreateTempSubdirectory("cairn-a2-tx-");
        try
        {
            var dp = DataProtectionProvider.Create(dir, o => o.SetApplicationName("Cairn.Server"));
            var config = new ConfigurationBuilder().Build();
            var origins = new CanonicalOriginResolver(new HttpContextAccessor(), config);
            var sites = new Cairn.Server.Sites.SiteHostPolicy(config);
            var cookies = new BrowserCookiePolicy(config, origins, sites);
            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var auth = PersonalAuthOptions.Read(config);
            var txCookie = new OidcTransactionCookie(dp, cookies, clock, auth);

            var p1 = MakeGoogleProvider(true, "a@gmail.com") with { Slug = "oidc-a", Kind = "oidc", Authority = "https://a.example.test", ClientId = "cid-a" };
            var p2 = MakeGoogleProvider(true, "b@gmail.com") with { Slug = "oidc-b", Kind = "oidc", Authority = "https://b.example.test", ClientId = "cid-b" };
            var redirectA = "https://cairn.example.test/v1/auth/oidc/providers/oidc-a/callback";
            var redirectB = "https://cairn.example.test/v1/auth/oidc/providers/oidc-b/callback";

            // (a) Simultaneous first starts with empty cookie jars both succeed in parallel (no shared epoch overwrite).
            var httpA = new DefaultHttpContext();
            var txA = txCookie.Create(p1, redirectA, "/a", OidcTransaction.PurposeLogin);
            txCookie.Write(httpA, p1, txA);
            var setCookieA = httpA.Response.Headers.SetCookie.Single()!;
            Assert.Equal("/v1/auth", SetCookieHeaderValue.Parse(setCookieA).Path.Value);
            var cookieHeaderA = ExtractCookiePairs(httpA).Single(c => c.Name.StartsWith(OidcTransactionCookie.CookiePrefix, StringComparison.Ordinal));

            var httpB = new DefaultHttpContext();
            var txB = txCookie.Create(p2, redirectB, "/b", OidcTransaction.PurposeBind, bindSessionId: Guid.NewGuid(), bindAuthVersion: 1);
            txCookie.Write(httpB, p2, txB);
            var setCookieB = httpB.Response.Headers.SetCookie.Single()!;
            Assert.Equal("/v1/auth", SetCookieHeaderValue.Parse(setCookieB).Path.Value);
            var cookieHeaderB = ExtractCookiePairs(httpB).Single(c => c.Name.StartsWith(OidcTransactionCookie.CookiePrefix, StringComparison.Ordinal));

            Assert.NotEqual(cookieHeaderA.Name, cookieHeaderB.Name);
            Assert.StartsWith(OidcTransactionCookie.CookiePrefix, cookieHeaderA.Name);
            Assert.StartsWith(OidcTransactionCookie.CookiePrefix, cookieHeaderB.Name);

            var req = new DefaultHttpContext().Request;
            req.Headers.Cookie = $"{cookieHeaderA.Name}={cookieHeaderA.Value}; {cookieHeaderB.Name}={cookieHeaderB.Value}";
            Assert.Equal("/a", txCookie.Read(req, p1, txA.State, redirectA, allowLegacyV1Fallback: false)?.ReturnTo);
            Assert.Equal(OidcTransaction.PurposeBind, txCookie.Read(req, p2, txB.State, redirectB, allowLegacyV1Fallback: false)?.Purpose);
            // Cross-provider tampering rejected
            Assert.Null(txCookie.Read(req, p2, txA.State, redirectA, allowLegacyV1Fallback: false));

            // (b) Delayed pre-logout start response arriving after logout is rejected under frozen clock,
            // while a fresh post-logout start succeeds.
            var delayedHttp = new DefaultHttpContext();
            var delayedTx = txCookie.Create(p1, redirectA, "/delayed", OidcTransaction.PurposeLogin);
            txCookie.Write(delayedHttp, p1, delayedTx);
            var delayedCookie = ExtractCookiePairs(delayedHttp).Single(c => c.Name.StartsWith(OidcTransactionCookie.CookiePrefix, StringComparison.Ordinal));

            var logoutHttp = new DefaultHttpContext();
            logoutHttp.Request.Headers.Cookie = $"{cookieHeaderA.Name}={cookieHeaderA.Value}";
            txCookie.DeleteAll(logoutHttp);
            var logoutCookies = ExtractCookiePairs(logoutHttp);
            var watermark = logoutCookies.Single(c => c.Name == OidcTransactionCookie.LoggedOutCookieName);
            Assert.Contains(logoutHttp.Response.Headers.SetCookie, h => h!.StartsWith($"{cookieHeaderA.Name}=;", StringComparison.Ordinal));

            var delayedCbReq = new DefaultHttpContext().Request;
            delayedCbReq.Headers.Cookie = $"{watermark.Name}={watermark.Value}; {delayedCookie.Name}={delayedCookie.Value}";
            Assert.Null(txCookie.Read(delayedCbReq, p1, delayedTx.State, redirectA, allowLegacyV1Fallback: false));

            var postLogoutHttp = new DefaultHttpContext();
            postLogoutHttp.Request.Headers.Cookie = $"{watermark.Name}={watermark.Value}";
            var postLogoutTx = txCookie.Create(p1, redirectA, "/fresh", OidcTransaction.PurposeLogin);
            txCookie.Write(postLogoutHttp, p1, postLogoutTx);
            var postLogoutCookie = ExtractCookiePairs(postLogoutHttp).Single(c => c.Name.StartsWith(OidcTransactionCookie.CookiePrefix, StringComparison.Ordinal));
            var postLogoutCbReq = new DefaultHttpContext().Request;
            postLogoutCbReq.Headers.Cookie = $"{watermark.Name}={watermark.Value}; {postLogoutCookie.Name}={postLogoutCookie.Value}";
            Assert.Equal("/fresh", txCookie.Read(postLogoutCbReq, p1, postLogoutTx.State, redirectA, allowLegacyV1Fallback: false)?.ReturnTo);

            // Legacy v1 cookie MUST be rejected on multi-provider routes
            var v1Protector = dp.CreateProtector("Cairn.Server.OidcTx", nameof(PersonalAuthMode.PersonalLocal), "-");
            var v1Tx = txCookie.Create(p1, redirectA, "/a", OidcTransaction.PurposeLogin, legacyCookie: true);
            var v1Req = new DefaultHttpContext().Request;
            v1Req.Headers.Cookie = $"{OidcTransactionCookie.Name}={v1Protector.Protect(JsonSerializer.Serialize(v1Tx))}";
            Assert.Null(txCookie.Read(v1Req, p1, v1Tx.State, redirectA, allowLegacyV1Fallback: false));
            await Task.CompletedTask;
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task OAuthWebSessionCanRefresh()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a2-oauth-refresh-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            using (var policyReq = live.Request(HttpMethod.Put, "/v1/auth/external-settings/policy"))
            {
                policyReq.Content = System.Net.Http.Json.JsonContent.Create(new { allowLocalLoopbackWithoutLogin = true });
                using var policyResp = await live.Client.SendAsync(policyReq, Ct);
                Assert.Equal(HttpStatusCode.OK, policyResp.StatusCode);
            }
            string refreshCredential;
            await using (var db = database.CreateContext())
            {
                var owner = await db.Owners.SingleAsync(Ct);
                var secret = PairingCodes.NewSecret();
                var session = new WebSession
                {
                    UserId = owner.Id,
                    AuthVersion = owner.AuthVersion,
                    CreatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(6),
                    RefreshExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                    LoginMethod = "oauth",
                    AuthIssuer = ExternalAuthConstants.GitHubAuthority,
                    AuthProviderSlug = "github",
                    AuthProviderDisplayName = "GitHub",
                    RefreshTokenHash = PairingCodes.Hash(secret)
                };
                db.WebSessions.Add(session);
                await db.SaveChangesAsync(Ct);
                refreshCredential = $"{session.Id:N}.{secret}";
            }

            using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { BaseAddress = live.Client.BaseAddress };
            using var csrfReq = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/csrf");
            csrfReq.Headers.Add("Sec-Fetch-Site", "same-origin");
            using var csrfResp = await browser.SendAsync(csrfReq, Ct);
            var csrf = (await LiveCairn.ReadJsonAsync(csrfResp, HttpStatusCode.OK)).GetProperty("csrfToken").GetString()!;

            using var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/refresh");
            refreshReq.Headers.Add("Sec-Fetch-Site", "same-origin");
            refreshReq.Headers.Add("Origin", live.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            refreshReq.Headers.Add("X-CSRF-TOKEN", csrf);
            refreshReq.Headers.Add("Cookie", $"cairn_refresh={refreshCredential}");
            using var refreshResp = await browser.SendAsync(refreshReq, Ct);
            Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ProviderEditedOrDisabledInFlightRejectsLoginCallback()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a2-inflight-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            using (var policyReq = live.Request(HttpMethod.Put, "/v1/auth/external-settings/policy"))
            {
                policyReq.Content = System.Net.Http.Json.JsonContent.Create(new { allowLocalLoopbackWithoutLogin = true });
                using var policyResp = await live.Client.SendAsync(policyReq, Ct);
                Assert.Equal(HttpStatusCode.OK, policyResp.StatusCode);
            }

            using var createReq = live.Request(HttpMethod.Post, "/v1/auth/external-settings/providers");
            createReq.Content = System.Net.Http.Json.JsonContent.Create(new
            {
                kind = "oidc",
                slug = "inflight-idp",
                displayName = "Inflight IdP",
                authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId,
                scopes = "openid profile email",
                allowedOwnerSubject = "cairn-owner",
                enabled = true
            });
            using var createResp = await live.Client.SendAsync(createReq, Ct);
            var created = await LiveCairn.ReadJsonAsync(createResp, HttpStatusCode.Created);
            var providerId = created.GetProperty("id").GetGuid();

            using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { BaseAddress = live.Client.BaseAddress };
            using var loginResp = await browser.GetAsync("/v1/auth/oidc/providers/inflight-idp/login", Ct);
            Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
            using var idpResp = await browser.GetAsync(loginResp.Headers.Location, Ct);
            Assert.Equal(HttpStatusCode.Redirect, idpResp.StatusCode);
            var callbackUri = idpResp.Headers.Location!;

            // Disable and bump version while login callback is in flight.
            using var updateReq = live.Request(HttpMethod.Put, $"/v1/auth/external-settings/providers/{providerId}");
            updateReq.Content = System.Net.Http.Json.JsonContent.Create(new
            {
                version = 1,
                displayName = "Inflight IdP",
                clientId = LoopbackOidcProvider.ClientId,
                allowedOwnerSubject = "different-owner",
                enabled = false
            });
            using var updateResp = await live.Client.SendAsync(updateReq, Ct);
            Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

            using var cbResp = await browser.GetAsync(callbackUri, Ct);
            Assert.Equal(HttpStatusCode.Redirect, cbResp.StatusCode);
            Assert.StartsWith("/?oidc_error=provider_disabled", cbResp.Headers.Location?.OriginalString);
            await using var db = database.CreateContext();
            Assert.Equal(0, await db.OwnerExternalIdentities.CountAsync(Ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static List<(string Name, string Value)> ExtractCookiePairs(HttpContext context) =>
        context.Response.Headers.SetCookie
            .Where(h => !string.IsNullOrEmpty(h))
            .Select(h => SetCookieHeaderValue.Parse(h!))
            .Select(p => (p.Name.ToString(), p.Value.ToString()))
            .ToList();

    [Fact]
    public async Task PublicDiscoveryReturningLoopbackEndpointIsRejectedAndGoogleIssuerEnforcesHdRule()
    {
        // R2-B1: public HTTPS discovery returning any outbound loopback endpoint must be rejected.
        var badDiscoveryCases = new[]
        {
            JsonSerializer.Serialize(new
            {
                issuer = "https://idp.example.test",
                authorization_endpoint = "https://idp.example.test/auth",
                token_endpoint = "https://127.0.0.1:8443/token",
                jwks_uri = "https://idp.example.test/jwks"
            }),
            JsonSerializer.Serialize(new
            {
                issuer = "https://idp.example.test",
                authorization_endpoint = "https://127.0.0.2/auth",
                token_endpoint = "https://idp.example.test/token",
                jwks_uri = "https://idp.example.test/jwks"
            }),
            JsonSerializer.Serialize(new
            {
                issuer = "https://idp.example.test",
                authorization_endpoint = "https://idp.example.test/auth",
                token_endpoint = "https://[::ffff:127.0.0.2]/token",
                jwks_uri = "https://idp.example.test/jwks"
            })
        };
        var provider = MakeGoogleProvider(true, "owner@company.example") with
        {
            Kind = ExternalAuthConstants.KindOidc,
            Slug = "custom-idp",
            Authority = "https://idp.example.test",
            NormalizedIssuer = "https://idp.example.test"
        };
        foreach (var badDiscovery in badDiscoveryCases)
        {
            var factory = new FixedFactory(new DelegateHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(badDiscovery, Encoding.UTF8, "application/json")
                }));
            var adapter = new OidcExternalAuthAdapter(
                factory,
                new ExternalAuthOutboundOptions(null, false, false),
                TimeProvider.System);
            await Assert.ThrowsAsync<OidcProviderUnavailable>(() =>
                adapter.BuildAuthorizeUrlAsync(provider, "https://cairn.example.test/cb", "s", "n", new string('v', 43), Ct));
        }

        // A-M1: email-only first bind against Google issuer enforces Gmail/hd rule even if Kind == "oidc".
        var nonGmailIdentity = new ExternalOwnerIdentity(
            ExternalAuthConstants.GoogleAuthority, "sub-1", "owner@company.example", true, null, null, "Owner");
        Assert.False(ExternalAuthIdentityMatcher.MatchesPreauthorization(provider, nonGmailIdentity));
    }

    private static ResolvedExternalProvider MakeGoogleProvider(bool selectAccount, string allowedEmail) => new(
        Id: Guid.NewGuid(),
        Slug: "google",
        Kind: ExternalAuthConstants.KindGoogle,
        GitHubAppType: null,
        DisplayName: "Google",
        Enabled: true,
        HostManaged: false,
        Authority: ExternalAuthConstants.GoogleAuthority,
        NormalizedIssuer: ExternalAuthConstants.GoogleAuthority,
        ClientId: "google-cid",
        SecretStatus: SecretStatus.Ok,
        ClientSecret: "google-secret",
        Scopes: ExternalAuthConstants.DefaultGoogleScopes,
        AllowedOwnerSubject: null,
        AllowedOwnerEmail: allowedEmail,
        AllowedGoogleHostedDomain: null,
        GoogleSelectAccount: selectAccount,
        GitHubSelectAccount: false,
        DisplayOrder: 10,
        Version: 1,
        IsBound: false,
        Binding: null);

    private static ResolvedExternalProvider MakeGitHubProvider(string appType, bool selectAccount) => new(
        Id: Guid.NewGuid(),
        Slug: "github",
        Kind: ExternalAuthConstants.KindGitHub,
        GitHubAppType: appType,
        DisplayName: "GitHub",
        Enabled: true,
        HostManaged: false,
        Authority: ExternalAuthConstants.GitHubAuthority,
        NormalizedIssuer: ExternalAuthConstants.GitHubAuthority,
        ClientId: LoopbackGitHubProvider.ClientId,
        SecretStatus: SecretStatus.Ok,
        ClientSecret: LoopbackGitHubProvider.ClientSecret,
        Scopes: "",
        AllowedOwnerSubject: "123456789",
        AllowedOwnerEmail: null,
        AllowedGoogleHostedDomain: null,
        GoogleSelectAccount: false,
        GitHubSelectAccount: selectAccount,
        DisplayOrder: 20,
        Version: 1,
        IsBound: false,
        Binding: null);

    private static HttpResponseMessage JsonResponse(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset current = initial;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current += delta;
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(responder(request));
    }

    private sealed class FixedFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class LoopbackFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        }, disposeHandler: true);
    }
}

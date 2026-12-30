using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Tests;

public sealed class S7PersonalOidcTests(SharedPostgresFixture postgres, ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Login = "/v1/auth/oidc/login";
    private const string Callback = "/v1/auth/oidc/callback";

    [Theory]
    [InlineData("Authority", "", "Auth:Oidc:Authority")]
    [InlineData("Authority", "https://idp.example.test?secret=x", "Auth:Oidc:Authority")]
    [InlineData("Authority", "https://idp.example.test#", "Auth:Oidc:Authority")]
    [InlineData("Authority", "https://user@idp.example.test", "Auth:Oidc:Authority")]
    [InlineData("Authority", "http://192.168.1.4", "Auth:Oidc:Authority")]
    [InlineData("Authority", "http://127.1", "Auth:Oidc:Authority")]
    [InlineData("Authority", "http://idp.example.test", "Auth:Oidc:Authority")]
    [InlineData("Authority", " https://idp.example.test", "Auth:Oidc:Authority")]
    [InlineData("Authority", "https://idp.example.test\t", "Auth:Oidc:Authority")]
    [InlineData("Authority", "https://idp.example.test\n", "Auth:Oidc:Authority")]
    [InlineData("ClientId", " ", "Auth:Oidc:ClientId")]
    [InlineData("OwnerSubject", " ", "requires OwnerSubject or OwnerEmail")]
    [InlineData("Scopes", "email profile", "Auth:Oidc:Scopes")]
    public Task InvalidConfigurationFailsBeforeOpeningStorage(string setting, string value, string message) =>
        AssertStartupFailureAsync(start =>
        {
            Configure(start, "http://127.0.0.1", "cairn-owner");
            start.Environment["Auth__Oidc__" + setting] = value;
        }, message);

    [Theory]
    [InlineData("2")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("personaloidc")]
    public Task InvalidEnvironmentModeOverridesConfiguredPersonalLocal(string mode) =>
        AssertStartupFailureAsync(start =>
        {
            start.Environment["CAIRN_AUTH_MODE"] = mode;
            start.Environment["Auth__Mode"] = "PersonalLocal";
        }, "Auth:Mode must be PersonalLocal or PersonalOidc.");

    private static async Task AssertStartupFailureAsync(Action<ProcessStartInfo> configure, string message)
    {
        var directory = Directory.CreateTempSubdirectory("cairn-s7-options-");
        var data = Path.Combine(directory.FullName, "unused");
        try
        {
            var start = LiveCairn.CreateStart("Host=127.0.0.1;Port=1", data,
                SharedPostgresFixture.FreePort(), "PersonalOidc");
            configure(start);
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync(Ct);
            try { await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct); }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains(message, await error);
            Assert.False(Directory.Exists(data));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubjectLoginBindsOwnerAndSupportsRefreshRepeatAndLogout(bool basicClient)
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct, basicClient ? "/issuer/" : "");
        idp.ClientSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) + " +:";
        idp.RequireBasicAuthentication = basicClient;
        if (basicClient) idp.Next = new(MultipleAudiences: true, AuthorizedParty: LoopbackOidcProvider.ClientId);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-subject-");
        try
        {
            await using var live = await StartAsync(database, directory, idp, "cairn-owner");
            var config = await live.JsonAsync(HttpMethod.Get, "/v1/auth/config", HttpStatusCode.OK);
            Assert.Equal("PersonalOidc", config.GetProperty("mode").GetString());
            Assert.True(config.GetProperty("oidcEnabled").GetBoolean());
            Assert.Equal(Login, config.GetProperty("oidcLoginUrl").GetString());
            Assert.False(config.GetProperty("loopbackBootstrap").GetBoolean());
            Assert.False(config.GetRawText().Contains(idp.ClientSecret, StringComparison.Ordinal));

            using (var rejected = await BootstrapAsync(live.Client))
                Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            using (var callback = await SignInAsync(live.Client, "/knowledge?view=详情"))
            {
                Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
                Assert.Equal("/knowledge?view=%E8%AF%A6%E6%83%85", callback.Headers.Location?.OriginalString);
                Assert.True(HasCookie(callback, "cairn_session"));
                Assert.True(HasCookie(callback, "cairn_refresh"));
                Assert.True(HasCookie(callback, "cairn_csrf"));
            }
            await AssertBindingAsync(database, idp.Issuer, "cairn-owner", 1);

            using (var intent = await BrowserPostAsync(live.Client, "/v1/vault/setup-intents"))
                Assert.Equal(HttpStatusCode.OK, intent.StatusCode);
            await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
            using (var refresh = await BrowserPostAsync(live.Client, "/v1/auth/refresh"))
            {
                Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
                Assert.True(HasCookie(refresh, "cairn_refresh"));
            }

            using (var logout = await BrowserPostAsync(live.Client, "/v1/auth/logout"))
            {
                Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
                Assert.True(HasCookie(logout, "cairn_session", deleted: true));
                Assert.True(HasCookie(logout, "cairn_refresh", deleted: true));
                Assert.True(HasCookie(logout, "cairn_csrf", deleted: true));
            }
            using (var workspaces = await live.Client.GetAsync("/v1/workspaces", Ct))
                Assert.Equal(HttpStatusCode.Unauthorized, workspaces.StatusCode);
            using (var refresh = await BrowserPostAsync(live.Client, "/v1/auth/refresh"))
                Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

            foreach (var destination in new[] { "//external.example.test", "/v1/workspaces", "/share/abc", "/s/123" })
            {
                using var callback = await SignInAsync(live.Client, destination);
                Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
                Assert.Equal("/", callback.Headers.Location?.OriginalString);
            }
            await AssertBindingAsync(database, idp.Issuer, "cairn-owner", 5);
            Assert.False(await live.StopAndCheckOutputAsync(idp.Credentials.Append(idp.ClientSecret)));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("azp_wrong")]
    [InlineData("azp_missing")]
    [InlineData("expiry")]
    [InlineData("nonce")]
    [InlineData("signature")]
    [InlineData("pkce")]
    [InlineData("email_false")]
    [InlineData("email_missing")]
    [InlineData("email_number")]
    [InlineData("email_array")]
    [InlineData("email_wrong")]
    public async Task RejectedIdentityNeverBindsOwnerOrIssuesSession(string fault)
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-refused-");
        try
        {
            idp.Next = fault switch
            {
                "subject" => new(Subject: "wrong-subject"),
                "email_false" => new(Verified: false),
                "email_missing" => new(Fault: "email_missing"),
                "email_number" => new(Verified: 1),
                "email_array" => new(Verified: new[] { true }),
                "email_wrong" => new(Email: "second@example.test"),
                "azp_wrong" => new(MultipleAudiences: true, AuthorizedParty: "wrong-client"),
                "azp_missing" => new(MultipleAudiences: true),
                _ => new(Fault: fault)
            };
            await using var live = await StartAsync(database, directory, idp, "cairn-owner", "owner@example.test");
            using var callback = await SignInAsync(live.Client);
            Assert.Equal(HttpStatusCode.Forbidden, callback.StatusCode);
            Assert.False(HasCookie(callback, "cairn_session"));
            await AssertBindingAsync(database, null, null, 0);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentEmailFirstBindsHaveOneWinnerAndLaterLoginsUseTheLockedIdentity(bool verifiedAsString)
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-lock-");
        try
        {
            await using var live = await StartAsync(database, directory, idp, email: " Owner@Example.Test ");
            using var secondBrowser = Browser(live);
            object verified = verifiedAsString ? "true" : true;
            idp.Next = new("first-subject", " owner@example.test ", verified);
            var first = await AuthorizeAsync(live.Client);
            idp.Next = new("second-subject", Verified: verified);
            var second = await AuthorizeAsync(secondBrowser);
            var callbacks = await Task.WhenAll(CallbackAsync(live.Client, first), CallbackAsync(secondBrowser, second));
            using var firstResponse = callbacks[0];
            using var secondResponse = callbacks[1];
            var firstWon = firstResponse.StatusCode == HttpStatusCode.Redirect;
            Assert.Equal(firstWon ? HttpStatusCode.Forbidden : HttpStatusCode.Redirect, secondResponse.StatusCode);
            Assert.Equal(firstWon ? HttpStatusCode.Redirect : HttpStatusCode.Forbidden, firstResponse.StatusCode);
            var subject = firstWon ? "first-subject" : "second-subject";
            await AssertBindingAsync(database, idp.Issuer, subject, 1);

            idp.Next = new(subject, Email: "new-email@example.test", Verified: false);
            using (var repeat = await SignInAsync(live.Client))
                Assert.Equal(HttpStatusCode.Redirect, repeat.StatusCode);
            idp.Next = new(firstWon ? "second-subject" : "first-subject");
            using (var denied = await SignInAsync(secondBrowser))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            await AssertBindingAsync(database, idp.Issuer, subject, 2);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CallbackClearsTransactionAndNeverReflectsProviderErrorsOrRedeemsInvalidState()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-callback-");
        try
        {
            await using var live = await StartAsync(database, directory, idp, "cairn-owner");
            using (var error = await CallbackAsync(live.Client, new Uri(Callback + "?error=external&error_description=do-not-reflect", UriKind.Relative)))
            {
                Assert.Equal(HttpStatusCode.Redirect, error.StatusCode);
                Assert.Equal("/?oidc_error=provider_error", error.Headers.Location?.OriginalString);
            }
            using (var missing = await CallbackAsync(live.Client, new Uri(Callback, UriKind.Relative)))
                Assert.Equal("/?oidc_error=invalid_callback", missing.Headers.Location?.OriginalString);
            var callback = await AuthorizeAsync(live.Client);
            using (var denied = await CallbackAsync(live.Client, new Uri(QueryHelpers.AddQueryString(callback.AbsoluteUri, "state", "duplicate"))))
                Assert.Equal("/?oidc_error=invalid_callback", denied.Headers.Location?.OriginalString);
            using (var replay = await CallbackAsync(live.Client, callback))
                Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
            Assert.Equal(0, idp.Redemptions);
            idp.Next = new(Fault: "insecure_metadata");
            using (var login = await live.Client.GetAsync(Login, Ct))
                Assert.Equal("/?oidc_error=provider_unavailable", login.Headers.Location?.OriginalString);
            await AssertBindingAsync(database, null, null, 0);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PublicHttpsLoginHandsOffFromDirectLoopbackWithoutIssuingATransactionThere()
    {
        const string canonical = "https://cairn.example.test";
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-proxy-");
        try
        {
            await using var live = await StartAsync(database, directory, idp, "cairn-owner", recover: true, configure: start =>
            {
                start.Environment["CAIRN_PUBLIC_BASE_URL"] = canonical;
                start.Environment["CAIRN_KNOWN_PROXIES"] = "127.0.0.1";
                start.Environment["CAIRN_BIND_HOST"] = "::";
                start.Environment["CAIRN_ALLOW_LAN_HTTP"] = "false";
            });
            // Requests from 127.0.0.1 are proxy traffic even without forwarding headers.
            using var direct = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new UriBuilder(live.Client.BaseAddress!) { Host = "::1" }.Uri };
            await AssertCanonicalHandoffAsync(direct, canonical);
            using var untrustedConfig = await ForwardAsync(live.Client, "/v1/auth/config", host: "untrusted.example.test");
            var untrusted = await LiveCairn.ReadJsonAsync(untrustedConfig, HttpStatusCode.OK);
            Assert.Equal(JsonValueKind.Null, untrusted.GetProperty("oidcLoginUrl").ValueKind);
            using var untrustedLogin = await ForwardAsync(live.Client, Login, host: "untrusted.example.test");
            Assert.Equal(HttpStatusCode.Forbidden, untrustedLogin.StatusCode);
            Assert.False(HasCookie(untrustedLogin, "cairn_oidc_tx"));
            Assert.Equal(0, idp.Discoveries);

            using var proxyConfig = await ForwardAsync(live.Client, "/v1/auth/config");
            var config = await LiveCairn.ReadJsonAsync(proxyConfig, HttpStatusCode.OK);
            Assert.Equal(Login, config.GetProperty("oidcLoginUrl").GetString());
            Assert.False(config.GetProperty("loopbackBootstrap").GetBoolean());
            using var denied = await ForwardAsync(live.Client, "/v1/auth/bootstrap");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.False(HasCookie(denied, "cairn_session"));

            using var login = await ForwardAsync(live.Client, Login + "?returnTo=%2Ftasks");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var tx = AssertSecureHostOnlyCookie(login, "cairn_oidc_tx");
            using var authorize = await live.Client.GetAsync(login.Headers.Location, Ct);
            Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
            var callbackUri = authorize.Headers.Location!;
            Assert.Equal(canonical + Callback, callbackUri.GetLeftPart(UriPartial.Path));
            using var callback = await ForwardAsync(live.Client, callbackUri.PathAndQuery, tx);
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.Equal("/tasks", callback.Headers.Location?.OriginalString);
            var session = AssertSecureHostOnlyCookie(callback, "cairn_session");
            AssertSecureHostOnlyCookie(callback, "cairn_refresh");
            AssertSecureHostOnlyCookie(callback, "cairn_csrf");
            using var authorized = await ForwardAsync(live.Client, "/v1/workspaces", session);
            Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
            await AssertBindingAsync(database, idp.Issuer, "cairn-owner", 1);

            using var recovery = await BootstrapAsync(direct);
            Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
            Assert.True(HasCookie(recovery, "cairn_session"));
            await using var db = database.CreateContext();
            Assert.Equal(1, await db.WebSessions.CountAsync(row => row.LoginMethod == "loopback", Ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LocalAliasHandsOffLoginAndRejectsCallbacksOutsideTheCanonicalOrigin()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-alias-");
        try
        {
            string canonical = "";
            await using var live = await StartAsync(database, directory, idp, "cairn-owner", recover: true, configure: start =>
            {
                canonical = "http://localhost:" + start.Environment["CAIRN_PORT"];
                start.Environment["CAIRN_PUBLIC_BASE_URL"] = canonical;
            });
            await AssertCanonicalHandoffAsync(live.Client, canonical);
            Assert.Equal(0, idp.Discoveries);
            using var canonicalBrowser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { BaseAddress = new Uri(canonical) };
            using var login = await canonicalBrowser.GetAsync(Login + "?returnTo=%2Ftasks", Ct);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var tx = SetCookieHeaderValue.Parse(login.Headers.GetValues("Set-Cookie").Single());
            using var provider = await canonicalBrowser.GetAsync(login.Headers.Location, Ct);
            Assert.Equal(HttpStatusCode.Redirect, provider.StatusCode);
            var callbackUri = provider.Headers.Location!;
            Assert.Equal(canonical + Callback, callbackUri.GetLeftPart(UriPartial.Path));

            using var wrongOrigin = new HttpRequestMessage(HttpMethod.Get, callbackUri.PathAndQuery);
            wrongOrigin.Headers.Add("Cookie", $"{tx.Name}={tx.Value}");
            using var denied = await live.Client.SendAsync(wrongOrigin, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Null(denied.Headers.Location);
            Assert.False(HasCookie(denied, "cairn_session"));
            Assert.Equal(0, idp.Redemptions);
            await AssertBindingAsync(database, null, null, 0);

            using var callback = await CallbackAsync(canonicalBrowser, callbackUri);
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.Equal("/tasks", callback.Headers.Location?.OriginalString);
            Assert.True(HasCookie(callback, "cairn_session"));
            await AssertBindingAsync(database, idp.Issuer, "cairn-owner", 1);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task MissingWorkbenchBundleRequiresAnExplicitOidcRecoveryClick()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-fallback-");
        var emptyWeb = directory.CreateSubdirectory("empty-web");
        var data = directory.CreateSubdirectory("server");
        var binary = Environment.GetEnvironmentVariable("CAIRN_S7_BROWSER_PUBLISH");
        try
        {
            await using var live = await StartAsync(database, data, idp, "cairn-owner", recover: true, publishedBinary: binary,
                configure: start =>
                {
                    start.Environment["WebDistPath"] = emptyWeb.FullName;
                    start.Environment["CAIRN_PUBLIC_BASE_URL"] = "http://localhost:" + start.Environment["CAIRN_PORT"];
                });
            using var home = await live.Client.GetAsync("/", Ct);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            Assert.False(HasCookie(home, "cairn_session"));
            AssertPrivateRedirectHeaders(home);
            Assert.Equal("nosniff", home.Headers.GetValues("X-Content-Type-Options").Single());
            var csp = home.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Matches(@"^default-src 'none'; style-src 'nonce-([A-Za-z0-9+/=]+)'; script-src 'nonce-\1'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'$", csp);
            Assert.DoesNotContain("'unsafe-inline'", csp);
            var html = await home.Content.ReadAsStringAsync(Ct);
            Assert.Contains("使用 OIDC 登录", html);
            Assert.Contains("id=\"pair\"", html);
            Assert.Contains("使用本机恢复登录", html);
            await AssertBindingAsync(database, null, null, 0);

            if (binary is not null)
                await RunChromiumAsync(live, "fallback", beforeRecovery: () => AssertBindingAsync(database, null, null, 0));
            else
            {
                using var recovery = await BootstrapAsync(live.Client);
                Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
                Assert.True(HasCookie(recovery, "cairn_session"));
            }
            await using var db = database.CreateContext();
            Assert.Equal("loopback", (await db.WebSessions.SingleAsync(Ct)).LoginMethod);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task AssertCanonicalHandoffAsync(HttpClient direct, string canonical)
    {
        using var configResponse = await direct.GetAsync("/v1/auth/config", Ct);
        var config = await LiveCairn.ReadJsonAsync(configResponse, HttpStatusCode.OK);
        Assert.Equal(canonical, config.GetProperty("canonicalOrigin").GetString());
        Assert.Equal(canonical + Login, config.GetProperty("oidcLoginUrl").GetString());
        Assert.True(config.GetProperty("loopbackBootstrap").GetBoolean());

        foreach (var (returnTo, query) in new[] { ("/tasks", "?returnTo=%2Ftasks"), ("/share/abc", "") })
        {
            using var handoff = await direct.GetAsync(QueryHelpers.AddQueryString(Login, "returnTo", returnTo), Ct);
            Assert.Equal(HttpStatusCode.Redirect, handoff.StatusCode);
            Assert.Equal(canonical + Login + query, handoff.Headers.Location?.OriginalString);
            AssertPrivateRedirectHeaders(handoff);
            Assert.False(HasCookie(handoff, "cairn_oidc_tx"));
        }
    }

    private static void AssertPrivateRedirectHeaders(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    private static async Task<HttpResponseMessage> ForwardAsync(HttpClient proxy, string path, string? cookie = null,
        string host = "cairn.example.test")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", "192.0.2.10");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await proxy.SendAsync(request, Ct);
    }

    private static string AssertSecureHostOnlyCookie(HttpResponseMessage response, string name)
    {
        var cookie = response.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value))
            .Single(value => value.Name == name);
        Assert.True(cookie.Secure);
        Assert.False(cookie.Domain.HasValue);
        Assert.True(cookie.Value.HasValue);
        return $"{cookie.Name}={cookie.Value}";
    }

    [Fact]
    public async Task ModeSwitchPreservesPairedClientsAndVisitorAccess()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s7-continuity-");
        var binary = Environment.GetEnvironmentVariable("CAIRN_S7_BROWSER_PUBLISH");
        try
        {
            int port;
            string desktop, cli, mcp, share, site, pairingCode;
            await using (var local = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                configure: start => UsePublishedBinary(start, binary)))
            {
                port = local.Client.BaseAddress!.Port;
                using var disabled = await local.Client.GetAsync(Login, Ct);
                Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
                await local.BootstrapAsync();
                desktop = await PairDeviceAsync(local, "desktop");
                cli = await PairDeviceAsync(local, "cli");
                mcp = await local.MintMcpTokenAsync();
                pairingCode = await IssuePairingCodeAsync(local, "web");
                var workspaces = await local.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
                var workspaceId = workspaces.GetProperty("defaultWorkspaceId").GetGuid();
                var createdShare = await local.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{workspaceId}/shares",
                    HttpStatusCode.Created, new { });
                share = new Uri(createdShare.GetProperty("url").GetString()!).AbsolutePath;
                var createdSite = await local.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created,
                    new { title = "S7 site" });
                var siteId = createdSite.GetProperty("id").GetGuid();
                using (var publish = local.Request(HttpMethod.Post, $"/v1/sites/{siteId}/releases"))
                {
                    publish.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    publish.Content = new StringContent("<html><body>S7 published page</body></html>", Encoding.UTF8, "text/html");
                    using var released = await local.Client.SendAsync(publish, Ct);
                    Assert.Equal(HttpStatusCode.Created, released.StatusCode);
                }
                var link = await local.JsonAsync(HttpMethod.Put, $"/v1/sites/{siteId}/sharing", HttpStatusCode.OK,
                    new { enabled = true });
                site = new Uri(link.GetProperty("url").GetString()!).AbsolutePath;
            }
            await using (var oidc = await StartAsync(database, directory, idp, "cairn-owner", port: port, publishedBinary: binary))
            {
                using (var bootstrap = await BootstrapAsync(oidc.Client))
                    Assert.Equal(HttpStatusCode.Unauthorized, bootstrap.StatusCode);
                using (var paired = await BrowserPostAsync(oidc.Client, "/v1/auth/pairing-codes/redeem-web", new { code = pairingCode }))
                    Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
                using (var logout = await BrowserPostAsync(oidc.Client, "/v1/auth/logout"))
                    Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
                await AssertContinuityAsync(oidc, desktop, cli, mcp, share, site);
                if (binary is not null) await RunChromiumAsync(oidc, "oidc", share, site);
                else
                {
                    using var callback = await SignInAsync(oidc.Client);
                    Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
                }
            }
            await using (var recovery = await StartAsync(database, directory, idp, "cairn-owner", recover: true, port: port,
                publishedBinary: binary))
            {
                using (var proxy = await BootstrapAsync(recovery.Client, proxied: true))
                    Assert.Equal(HttpStatusCode.Unauthorized, proxy.StatusCode);
                using (var direct = await BootstrapAsync(recovery.Client))
                    Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
                await AssertContinuityAsync(recovery, desktop, cli, mcp, share, site);
                if (binary is not null) await RunChromiumAsync(recovery, "recovery", share, site);
            }
            await using (var isolated = await StartAsync(database, directory, idp, "cairn-owner", recover: true, port: port,
                sites: $"http://sites.localhost:{port}", requirePairing: true, publishedBinary: binary))
            {
                using (var bootstrap = await BootstrapAsync(isolated.Client))
                    Assert.Equal(HttpStatusCode.Unauthorized, bootstrap.StatusCode);
                foreach (var host in new[] { "sites.localhost", "example.sites.localhost" })
                foreach (var path in new[] { Login, Callback })
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, path);
                    request.Headers.Host = $"{host}:{port}";
                    using var response = await isolated.Client.SendAsync(request, Ct);
                    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                }
                await using var differentIdp = await LoopbackOidcProvider.StartAsync(Ct);
                var differentDirectory = Directory.CreateTempSubdirectory("cairn-s7-issuer-");
                try
                {
                    await using var different = await StartAsync(database, differentDirectory, differentIdp,
                        "cairn-owner", publishedBinary: binary);
                    using var denied = await SignInAsync(different.Client);
                    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                    Assert.False(HasCookie(denied, "cairn_session"));
                }
                finally { differentDirectory.Delete(recursive: true); }
            }
            await using (var localAgain = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                persistedPort: port, configure: start => UsePublishedBinary(start, binary)))
            {
                await localAgain.BootstrapAsync();
                await AssertContinuityAsync(localAgain, desktop, cli, mcp, share, site);
                await using var db = database.CreateContext();
                var owner = await db.Owners.SingleAsync(Ct);
                Assert.Equal(idp.Issuer, owner.OidcIssuer);
                Assert.Equal("cairn-owner", owner.OidcSubject);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task AssertContinuityAsync(LiveCairn live, string desktop, string cli, string mcp, string share, string site)
    {
        using var anonymous = Browser(live);
        foreach (var token in new[] { desktop, cli })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/workspaces");
            request.Headers.Authorization = new("Bearer", token);
            using var read = await anonymous.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }
        await live.RpcAsync(mcp, "tools/list");
        using var shared = await anonymous.GetAsync(share, Ct);
        Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
        using var gateway = await anonymous.GetAsync(site, Ct);
        Assert.Equal(HttpStatusCode.SeeOther, gateway.StatusCode);
        var siteCookie = gateway.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
        using var publishedRequest = new HttpRequestMessage(HttpMethod.Get, gateway.Headers.Location);
        publishedRequest.Headers.Add("Cookie", siteCookie);
        using var published = await anonymous.SendAsync(publishedRequest, Ct);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Contains("S7 published page", await published.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<string> IssuePairingCodeAsync(LiveCairn server, string kind) =>
        (await server.JsonAsync(HttpMethod.Post, "/v1/auth/pairing-codes", HttpStatusCode.Created,
            new { targetKind = kind })).GetProperty("code").GetString()!;

    private static async Task<string> PairDeviceAsync(LiveCairn live, string kind)
    {
        var code = await IssuePairingCodeAsync(live, kind);
        using var browser = Browser(live);
        using var grant = await browser.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:cairn:params:oauth:grant-type:pairing_code", ["client_id"] = "cairn-" + kind,
            ["pairing_code"] = code, ["scope"] = "cairn.read cairn.write offline_access"
        }), Ct);
        return (await LiveCairn.ReadJsonAsync(grant, HttpStatusCode.OK)).GetProperty("access_token").GetString()!;
    }

    private static async Task<HttpResponseMessage> BootstrapAsync(HttpClient browser, bool proxied = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (proxied) request.Headers.Add("X-Forwarded-For", "192.0.2.10");
        return await browser.SendAsync(request, Ct);
    }

    private async Task RunChromiumAsync(LiveCairn live, string phase, string? share = null, string? site = null,
        Func<Task>? beforeRecovery = null)
    {
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = LiveCairn.RepositoryRoot,
            ArgumentList = { "scripts/verify_s7_browser.mjs", live.Client.BaseAddress!.AbsoluteUri, phase },
            RedirectStandardOutput = true, RedirectStandardInput = beforeRecovery is not null
        };
        start.Environment["CAIRN_S7_BROWSER_HARNESS"] = "1";
        start.Environment["CAIRN_S7_SHARE_PATH"] = share;
        start.Environment["CAIRN_S7_SITE_PATH"] = site;
        using var process = Process.Start(start)!;
        try
        {
            if (beforeRecovery is not null)
            {
                var marker = await process.StandardOutput.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(35), Ct);
                Assert.Equal("S7 Chromium fallback ready before recovery", marker);
                await beforeRecovery();
                process.StandardInput.Close();
            }
            var transcript = process.StandardOutput.ReadToEndAsync(Ct);
            await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);
            var result = (await transcript).Trim();
            Assert.Equal(0, process.ExitCode);
            Assert.Equal($"S7 Chromium {phase} passed", result);
            output.WriteLine(result);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static void Configure(ProcessStartInfo start, string issuer, string? subject = null, string? email = null,
        string? clientSecret = null, bool recover = false)
    {
        start.Environment["CAIRN_AUTH_MODE"] = "PersonalOidc";
        start.Environment["Auth__Mode"] = "PersonalLocal";
        start.Environment["Auth__Oidc__Authority"] = issuer;
        start.Environment["Auth__Oidc__ClientId"] = LoopbackOidcProvider.ClientId;
        start.Environment["Auth__Oidc__ClientSecret"] = clientSecret ?? "";
        start.Environment["Auth__Oidc__OwnerSubject"] = subject ?? "";
        start.Environment["Auth__Oidc__OwnerEmail"] = email ?? "";
        start.Environment["Auth__Oidc__Scopes"] = "openid profile email";
        start.Environment["Auth__Oidc__AllowLocalLoopbackWithoutLogin"] = recover.ToString();
    }

    private static Task<LiveCairn> StartAsync(SharedPostgresFixture.TestDatabase database, DirectoryInfo directory,
        LoopbackOidcProvider idp, string? subject = null, string? email = null, bool recover = false, int? port = null,
        string? sites = null, bool requirePairing = false, string? publishedBinary = null,
        Action<ProcessStartInfo>? configure = null) =>
        LiveCairn.StartAsync(database.ConnectionString, directory.FullName, sites, wildcard: sites is not null,
            persistedPort: port, configure: start =>
            {
                Configure(start, idp.Issuer, subject, email, idp.ClientSecret, recover);
                start.Environment["CAIRN_LOOPBACK_REQUIRE_PAIRING"] = requirePairing.ToString();
                UsePublishedBinary(start, publishedBinary);
                configure?.Invoke(start);
            });

    private static void UsePublishedBinary(ProcessStartInfo start, string? binary)
    {
        if (binary is null) return;
        start.FileName = binary;
        start.WorkingDirectory = Path.GetDirectoryName(binary)!;
    }

    private static HttpClient Browser(LiveCairn live) =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = live.Client.BaseAddress };

    private static async Task<Uri> AuthorizeAsync(HttpClient browser, string returnTo = "/")
    {
        using var redirect = await browser.GetAsync(QueryHelpers.AddQueryString(Login, "returnTo", returnTo), Ct);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.True(redirect.Headers.CacheControl?.NoStore);
        var transactionCookie = redirect.Headers.GetValues("Set-Cookie").Single();
        Assert.True(transactionCookie.Contains("path=/v1/auth/oidc", StringComparison.OrdinalIgnoreCase));
        Assert.True(transactionCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.True(transactionCookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase));
        Assert.False(transactionCookie.Contains("domain=", StringComparison.OrdinalIgnoreCase));
        using var provider = await browser.GetAsync(redirect.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Redirect, provider.StatusCode);
        return provider.Headers.Location!;
    }

    private static async Task<HttpResponseMessage> CallbackAsync(HttpClient browser, Uri uri)
    {
        var response = await browser.GetAsync(uri, Ct);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(HasCookie(response, "cairn_oidc_tx", deleted: true));
        return response;
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient browser, string returnTo = "/") =>
        await CallbackAsync(browser, await AuthorizeAsync(browser, returnTo));

    private static bool HasCookie(HttpResponseMessage response, string name, bool deleted = false) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(cookie => cookie.StartsWith(name + (deleted ? "=;" : "="), StringComparison.Ordinal));

    private static async Task<HttpResponseMessage> BrowserPostAsync(HttpClient browser, string path, object? body = null)
    {
        using var csrfRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/csrf");
        csrfRequest.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var csrfResponse = await browser.SendAsync(csrfRequest, Ct);
        var csrf = (await LiveCairn.ReadJsonAsync(csrfResponse, HttpStatusCode.OK)).GetProperty("csrfToken").GetString();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Origin", browser.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await browser.SendAsync(request, Ct);
    }

    private static async Task AssertBindingAsync(SharedPostgresFixture.TestDatabase database,
        string? issuer, string? subject, int sessions)
    {
        await using var db = database.CreateContext();
        var owner = await db.Owners.SingleAsync(Ct);
        Assert.Equal(issuer, owner.OidcIssuer);
        Assert.Equal(subject, owner.OidcSubject);
        Assert.Equal(sessions, await db.WebSessions.CountAsync(Ct));
        Assert.Equal(sessions, await db.WebSessions.CountAsync(session => session.LoginMethod == "oidc", Ct));
    }
}

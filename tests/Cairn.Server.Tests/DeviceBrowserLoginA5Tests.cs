using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Tests;

public sealed class DeviceBrowserLoginA5Tests(SharedPostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Origin", "https://evil.example.test")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Cookie", "cairn_session=abc")]
    [InlineData("Authorization", "Bearer abc")]
    public async Task StartEndpointRejectsBrowserHeaders(string header, string value)
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a5-guard-");
        try
        {
            await using var live = await StartWithOidcAsync(database, directory, idp);
            using var client = new HttpClient { BaseAddress = live.Client.BaseAddress };
            using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/device-login/start")
            {
                Content = JsonContent.Create(MakeStartBody("cairn-cli", "loopback", 45678, out _))
            };
            req.Headers.TryAddWithoutValidation(header, value);
            using var resp = await client.SendAsync(req, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.True(resp.Headers.CacheControl?.NoStore);
            Assert.Equal("no-referrer", resp.Headers.GetValues("Referrer-Policy").Single());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task FullLoopbackFlowEnforcesNoWebSessionCrossTabIsolationPkceScopeAndSourceProjection()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a5-loopback-");
        try
        {
            await using var live = await StartWithOidcAsync(database, directory, idp);

            // /v1/auth/config reports deviceBrowserLoginEnabled = true
            var config = await live.JsonAsync(HttpMethod.Get, "/v1/auth/config", HttpStatusCode.OK);
            Assert.True(config.GetProperty("deviceBrowserLoginEnabled").GetBoolean());

            // Start two parallel device login requests (A and B) to verify cross-tab isolation
            var startA = await StartDeviceAsync(live.Client.BaseAddress!, "cairn-cli", "loopback", 45123, "<script>alert(1)</script>");
            var verifierA = startA.Verifier;
            var startB = await StartDeviceAsync(live.Client.BaseAddress!, "cairn-desktop", "manual_code", null, "Desktop-B");
            var verifierB = startB.Verifier;

            using var browserA = NoRedirectBrowser(live.Client.BaseAddress!);
            using var browserB = NoRedirectBrowser(live.Client.BaseAddress!);

            // Open authorize pages (renders selection page with strict nonce CSP)
            var selectA = await OpenAuthorizeAndExtractStateAsync(browserA, startA.AuthorizeUrl);
            var selectB = await OpenAuthorizeAndExtractStateAsync(browserB, startB.AuthorizeUrl);

            // Cross-tab select MUST fail (cookie A with request B)
            using (var crossSelect = await PostBrowserJsonAsync(browserA, "/v1/auth/oidc/device-authorize/select", selectB.Csrf, new
            {
                requestId = selectB.RequestId, pageToken = selectB.PageToken,
                requestVersion = selectB.RequestVersion, providerSlug = ExternalAuthConstants.LegacyEnvSlug
            }))
                Assert.Equal(HttpStatusCode.Forbidden, crossSelect.StatusCode);

            // Select provider on A -> redirects to IdP -> callback -> confirm page
            string idpUrlA;
            using (var selResp = await PostBrowserJsonAsync(browserA, "/v1/auth/oidc/device-authorize/select", selectA.Csrf, new
            {
                requestId = selectA.RequestId, pageToken = selectA.PageToken,
                requestVersion = selectA.RequestVersion, providerSlug = ExternalAuthConstants.LegacyEnvSlug
            }))
                idpUrlA = (await LiveCairn.ReadJsonAsync(selResp, HttpStatusCode.OK)).GetProperty("authorizeUrl").GetString()!;

            using var idpResp = await browserA.GetAsync(idpUrlA, Ct);
            Assert.Equal(HttpStatusCode.Redirect, idpResp.StatusCode);
            using var cbResp = await browserA.GetAsync(idpResp.Headers.Location, Ct);
            Assert.Equal(HttpStatusCode.Redirect, cbResp.StatusCode);
            Assert.Equal("/v1/auth/oidc/device-authorize/confirm", cbResp.Headers.Location?.OriginalString);
            // PurposeDeviceLogin MUST NEVER create a WebSession or issue cairn_session / cairn_refresh!
            Assert.False(HasCookie(cbResp, "cairn_session"));
            Assert.False(HasCookie(cbResp, "cairn_refresh"));
            await using (var db = database.CreateContext())
                Assert.Equal(0, await db.WebSessions.CountAsync(Ct));

            // Fetch confirm page -> HTML-escaped XSS device name & strict nonce CSP
            using var confirmResp = await browserA.GetAsync("/v1/auth/oidc/device-authorize/confirm", Ct);
            Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);
            AssertStrictInteractiveCsp(confirmResp);
            var confirmHtml = await confirmResp.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("<script>alert(1)</script>", confirmHtml, StringComparison.Ordinal);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", confirmHtml, StringComparison.Ordinal);
            var confirmStateA = ExtractInlineState(confirmHtml);

            // Cross-tab approve MUST fail (browser B cannot approve A!)
            using (var crossApprove = await PostBrowserJsonAsync(browserB, "/v1/auth/oidc/device-authorize/approve", confirmStateA.Csrf, new
            {
                requestId = confirmStateA.RequestId, pageToken = confirmStateA.PageToken, requestVersion = confirmStateA.RequestVersion
            }))
                Assert.Equal(HttpStatusCode.Forbidden, crossApprove.StatusCode);

            // Approve on A -> loopback redirect with exchange code & client_state
            string exchangeCode;
            using (var approveResp = await PostBrowserJsonAsync(browserA, "/v1/auth/oidc/device-authorize/approve", confirmStateA.Csrf, new
            {
                requestId = confirmStateA.RequestId, pageToken = confirmStateA.PageToken, requestVersion = confirmStateA.RequestVersion
            }))
            {
                var json = await LiveCairn.ReadJsonAsync(approveResp, HttpStatusCode.OK);
                Assert.Equal("loopback", json.GetProperty("mode").GetString());
                var redirect = new Uri(json.GetProperty("redirectUrl").GetString()!);
                Assert.Equal("127.0.0.1", redirect.Host);
                Assert.Equal(45123, redirect.Port);
                Assert.Equal("/callback", redirect.AbsolutePath);
                var query = QueryHelpers.ParseQuery(redirect.Query);
                exchangeCode = query["code"].ToString();
                Assert.Equal(startA.ClientState, query["state"].ToString());
                Assert.True(HasDeletedCookie(approveResp, OidcTransactionCookie.DeviceAuthCookieName));
            }

            // Token endpoint negative checks (none consume the valid exchange code!)
            using var tokenClient = new HttpClient { BaseAddress = live.Client.BaseAddress };
            // 1. Wrong client_id (cairn-desktop instead of cairn-cli)
            using (var wrongClient = await ExchangeTokenAsync(tokenClient, "cairn-desktop", exchangeCode, verifierA, "cairn.read cairn.write offline_access"))
                Assert.Equal(HttpStatusCode.BadRequest, wrongClient.StatusCode);
            // 2. MCP client forbidden
            using (var mcpClient = await ExchangeTokenAsync(tokenClient, "cairn-mcp-token", exchangeCode, verifierA, "cairn.read"))
                Assert.Equal(HttpStatusCode.BadRequest, mcpClient.StatusCode);
            // 3. Illegal scope
            using (var badScope = await ExchangeTokenAsync(tokenClient, "cairn-cli", exchangeCode, verifierA, "cairn.read admin"))
                Assert.Equal(HttpStatusCode.BadRequest, badScope.StatusCode);
            // 4. Wrong code_verifier (transaction rolls back -> valid retry still succeeds!)
            using (var badPkce = await ExchangeTokenAsync(tokenClient, "cairn-cli", exchangeCode, PairingCodes.NewSecret(), "cairn.read cairn.write offline_access"))
                Assert.Equal(HttpStatusCode.BadRequest, badPkce.StatusCode);

            // Valid exchange succeeds and issues usable reference token
            string accessToken;
            using (var ok = await ExchangeTokenAsync(tokenClient, "cairn-cli", exchangeCode, verifierA, "cairn.read cairn.write offline_access"))
            {
                var tokens = await LiveCairn.ReadJsonAsync(ok, HttpStatusCode.OK);
                accessToken = tokens.GetProperty("access_token").GetString()!;
                Assert.False(string.IsNullOrEmpty(tokens.GetProperty("refresh_token").GetString()));
            }

            // Replay fails
            using (var replay = await ExchangeTokenAsync(tokenClient, "cairn-cli", exchangeCode, verifierA, "cairn.read cairn.write offline_access"))
                Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

            // Token accesses /v1/workspaces cleanly
            using (var wsReq = new HttpRequestMessage(HttpMethod.Get, "/v1/workspaces"))
            {
                wsReq.Headers.Authorization = new("Bearer", accessToken);
                using var wsResp = await tokenClient.SendAsync(wsReq, Ct);
                Assert.Equal(HttpStatusCode.OK, wsResp.StatusCode);
            }

            // Verify AuthorizationCatalog source projection via /v1/auth/devices
            using var adminBrowser = NoRedirectBrowser(live.Client.BaseAddress!);
            var adminCsrf = await BootstrapIntoAsync(adminBrowser);
            _ = adminCsrf;
            using var devicesResp = await adminBrowser.GetAsync("/v1/auth/devices", Ct);
            var devices = await LiveCairn.ReadJsonAsync(devicesResp, HttpStatusCode.OK);
            var entry = devices.EnumerateArray().Single();
            Assert.Equal("external_browser", entry.GetProperty("authSource").GetString());
            Assert.Equal(ExternalAuthConstants.LegacyEnvSlug, entry.GetProperty("providerSlug").GetString());
            Assert.Equal("OIDC", entry.GetProperty("providerDisplayName").GetString());

            // Also verify deny on B writes status='denied' and zero exchange code
            using (var denyResp = await PostBrowserJsonAsync(browserB, "/v1/auth/oidc/device-authorize/deny", selectB.Csrf, new
            {
                requestId = selectB.RequestId, pageToken = selectB.PageToken, requestVersion = selectB.RequestVersion
            }))
            {
                var json = await LiveCairn.ReadJsonAsync(denyResp, HttpStatusCode.OK);
                Assert.Equal("manual_code", json.GetProperty("mode").GetString());
                Assert.True(json.GetProperty("denied").GetBoolean());
            }
            await using (var db = database.CreateContext())
            {
                var rowB = await db.DeviceLoginRequests.SingleAsync(r => r.Id == startB.RequestId, Ct);
                Assert.Equal(ExternalAuthConstants.DeviceStatusDenied, rowB.Status);
                Assert.Null(rowB.ExchangeCodeHash);
            }
            _ = verifierB;
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ManualCodeApproveRejectsExpiredCodeAndAuthVersionMismatch()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a5-manual-");
        try
        {
            await using var live = await StartWithOidcAsync(database, directory, idp);
            var start = await StartDeviceAsync(live.Client.BaseAddress!, "cairn-cli", "manual_code", null, "SSH-Box");
            var verifier = start.Verifier;

            using var browser = NoRedirectBrowser(live.Client.BaseAddress!);
            var select = await OpenAuthorizeAndExtractStateAsync(browser, start.AuthorizeUrl);
            string idpUrl;
            using (var selResp = await PostBrowserJsonAsync(browser, "/v1/auth/oidc/device-authorize/select", select.Csrf, new
            {
                requestId = select.RequestId, pageToken = select.PageToken,
                requestVersion = select.RequestVersion, providerSlug = ExternalAuthConstants.LegacyEnvSlug
            }))
                idpUrl = (await LiveCairn.ReadJsonAsync(selResp, HttpStatusCode.OK)).GetProperty("authorizeUrl").GetString()!;

            using var idpResp = await browser.GetAsync(idpUrl, Ct);
            using var cbResp = await browser.GetAsync(idpResp.Headers.Location, Ct);
            using var confirmResp = await browser.GetAsync("/v1/auth/oidc/device-authorize/confirm", Ct);
            var confirmHtml = await confirmResp.Content.ReadAsStringAsync(Ct);
            Assert.Contains("仅在你本人发起的终端中粘贴此码，切勿转发给他人", confirmHtml);
            var confirmState = ExtractInlineState(confirmHtml);

            string manualCode;
            using (var approveResp = await PostBrowserJsonAsync(browser, "/v1/auth/oidc/device-authorize/approve", confirmState.Csrf, new
            {
                requestId = confirmState.RequestId, pageToken = confirmState.PageToken, requestVersion = confirmState.RequestVersion
            }))
            {
                var json = await LiveCairn.ReadJsonAsync(approveResp, HttpStatusCode.OK);
                Assert.Equal("manual_code", json.GetProperty("mode").GetString());
                manualCode = json.GetProperty("code").GetString()!;
            }

            // Expire CodeExpiresAt -> invalid_grant
            await using (var db = database.CreateContext())
            {
                var row = await db.DeviceLoginRequests.SingleAsync(r => r.Id == start.RequestId, Ct);
                row.CodeExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-5);
                await db.SaveChangesAsync(Ct);
            }
            using var tokenClient = new HttpClient { BaseAddress = live.Client.BaseAddress };
            using (var expired = await ExchangeTokenAsync(tokenClient, "cairn-cli", manualCode, verifier, "cairn.read offline_access"))
                Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);

            // Restore CodeExpiresAt but bump AuthVersion -> invalid_grant
            await using (var db = database.CreateContext())
            {
                var row = await db.DeviceLoginRequests.SingleAsync(r => r.Id == start.RequestId, Ct);
                row.CodeExpiresAt = DateTimeOffset.UtcNow.AddSeconds(60);
                var owner = await db.Owners.SingleAsync(Ct);
                owner.AuthVersion += 1;
                await db.SaveChangesAsync(Ct);
            }
            using (var authMismatch = await ExchangeTokenAsync(tokenClient, "cairn-cli", manualCode, verifier, "cairn.read offline_access"))
                Assert.Equal(HttpStatusCode.BadRequest, authMismatch.StatusCode);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ExpiredTicketCleanupSkipsDuringWriteFreezeAndRunsAfterThaw()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync(Ct);
        var now = DateTimeOffset.UtcNow;

        var expiredDeviceId = Guid.NewGuid();
        db.DeviceLoginRequests.Add(new DeviceLoginRequest
        {
            Id = expiredDeviceId,
            HandleHash = PairingCodes.Hash(PairingCodes.NewSecret()),
            ClientId = "cairn-cli",
            DeviceName = "frozen-device",
            CodeChallenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(PairingCodes.NewSecret()))),
            ClientState = PairingCodes.NewSecret(),
            RedirectMode = ExternalAuthConstants.RedirectModeManualCode,
            Status = ExternalAuthConstants.DeviceStatusPending,
            CreatedAt = now.AddMinutes(-20),
            ExpiresAt = now.AddMinutes(-10)
        });
        var providerId = Guid.NewGuid();
        db.ExternalAuthProviders.Add(new ExternalAuthProvider
        {
            Id = providerId,
            Slug = "idp-freeze-test",
            Kind = ExternalAuthConstants.KindOidc,
            DisplayName = "Freeze Test IdP",
            Enabled = false,
            Authority = "https://idp.example.test",
            NormalizedIssuer = "https://idp.example.test",
            ClientId = "freeze-client",
            Scopes = "openid profile email",
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now.AddMinutes(-10)
        });
        var expiredBindId = Guid.NewGuid();
        db.PendingExternalBinds.Add(new PendingExternalBind
        {
            Id = expiredBindId,
            TokenHash = PairingCodes.Hash(PairingCodes.NewSecret()),
            BindSessionId = Guid.NewGuid(),
            BindAuthVersion = 1,
            ProviderId = providerId,
            ProviderVersion = 1,
            ProviderKind = ExternalAuthConstants.KindOidc,
            Issuer = "https://idp.example.test",
            Subject = "sub-1",
            CreatedAt = now.AddMinutes(-5),
            ExpiresAt = now.AddMinutes(-2)
        });
        await db.SaveChangesAsync(Ct);

        var freeze = new WriteFreeze();
        var services = new ServiceCollection();
        services.AddSingleton(freeze);
        services.AddSingleton(db);
        services.AddSingleton(TimeProvider.System);
        using var sp = services.BuildServiceProvider();
        var controller = new DeviceBrowserLoginController
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = sp }
            }
        };

        // Hold real write freeze: cleanup must return without blocking and leave expired rows untouched
        using (await freeze.FreezeAsync(Ct))
        {
            Assert.Null(freeze.TryEnter());
            await controller.TryCleanupExpiredTicketsAsync(Ct);
            Assert.True(await db.DeviceLoginRequests.AnyAsync(r => r.Id == expiredDeviceId, Ct));
            Assert.True(await db.PendingExternalBinds.AnyAsync(b => b.Id == expiredBindId, Ct));
        }

        // After thaw: cleanup deletes both expired rows
        await controller.TryCleanupExpiredTicketsAsync(Ct);
        Assert.False(await db.DeviceLoginRequests.AnyAsync(r => r.Id == expiredDeviceId, Ct));
        Assert.False(await db.PendingExternalBinds.AnyAsync(b => b.Id == expiredBindId, Ct));
    }

    [Fact]
    public async Task SelectProviderConsumesPageTokenAndUnbindOrDisableExpiresVerifiedDeviceRequests()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a5-astra-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            using (var polReq = live.Request(HttpMethod.Put, "/v1/auth/external-settings/policy"))
            {
                polReq.Content = JsonContent.Create(new { allowLocalLoopbackWithoutLogin = true });
                using var polResp = await live.Client.SendAsync(polReq, Ct);
                Assert.Equal(HttpStatusCode.OK, polResp.StatusCode);
            }

            using var createReq = live.Request(HttpMethod.Post, "/v1/auth/external-settings/providers");
            createReq.Content = JsonContent.Create(new
            {
                kind = "oidc", slug = "dev-idp", displayName = "Dev IdP", authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId, scopes = "openid profile email",
                allowedOwnerSubject = "cairn-owner", enabled = true
            });
            var created = await LiveCairn.ReadJsonAsync(await live.Client.SendAsync(createReq, Ct), HttpStatusCode.Created);
            var providerId = created.GetProperty("id").GetGuid();

            // Start device login & select once -> 200; replay same pageToken -> 403 (A-M4)
            var started = await StartDeviceAsync(live.Client.BaseAddress!, "cairn-cli", "manual_code", null, "CLI-M4");
            using var browser = NoRedirectBrowser(live.Client.BaseAddress!);
            var pageState = await OpenAuthorizeAndExtractStateAsync(browser, started.AuthorizeUrl);
            using (var first = await PostBrowserJsonAsync(browser, "/v1/auth/oidc/device-authorize/select", pageState.Csrf, new
            {
                requestId = pageState.RequestId, pageToken = pageState.PageToken,
                requestVersion = pageState.RequestVersion, providerSlug = "dev-idp"
            }))
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using (var replay = await PostBrowserJsonAsync(browser, "/v1/auth/oidc/device-authorize/select", pageState.Csrf, new
            {
                requestId = pageState.RequestId, pageToken = pageState.PageToken,
                requestVersion = pageState.RequestVersion, providerSlug = "dev-idp"
            }))
                Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);

            // Seed a verified device request tied to providerId, then disable provider -> request becomes expired (A-M2)
            var verifiedId = Guid.NewGuid();
            var identityId = Guid.NewGuid();
            await using (var db = database.CreateContext())
            {
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = identityId,
                    OwnerId = LocalOwner.OwnerId,
                    ProviderId = providerId,
                    OriginKind = ExternalAuthConstants.OriginDatabase,
                    ProviderKind = ExternalAuthConstants.KindOidc,
                    Issuer = idp.Issuer,
                    Subject = "cairn-owner",
                    BoundAt = DateTimeOffset.UtcNow
                });
                db.DeviceLoginRequests.Add(new DeviceLoginRequest
                {
                    Id = verifiedId,
                    HandleHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                    ClientId = "cairn-cli",
                    DeviceName = "to-expire",
                    CodeChallenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(PairingCodes.NewSecret()))),
                    ClientState = PairingCodes.NewSecret(),
                    RedirectMode = ExternalAuthConstants.RedirectModeManualCode,
                    Status = ExternalAuthConstants.DeviceStatusVerified,
                    VerifiedProviderId = providerId,
                    VerifiedProviderVersion = 1,
                    VerifiedExternalIdentityId = identityId,
                    VerifiedIssuer = ExternalAuthConstants.NormalizeIssuer(idp.Issuer),
                    VerifiedProviderSlug = "dev-idp",
                    VerifiedIdentitySummary = "Dev IdP · owner",
                    VerifiedBrowserTokenHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                    CreatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
                });
                await db.SaveChangesAsync(Ct);
            }

            using var disableReq = live.Request(HttpMethod.Put, $"/v1/auth/external-settings/providers/{providerId}");
            disableReq.Content = JsonContent.Create(new
            {
                version = 1, displayName = "Dev IdP", clientId = LoopbackOidcProvider.ClientId,
                allowedOwnerSubject = "cairn-owner", enabled = false
            });
            using var disableResp = await live.Client.SendAsync(disableReq, Ct);
            Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);

            await using (var db = database.CreateContext())
            {
                var row = await db.DeviceLoginRequests.SingleAsync(r => r.Id == verifiedId, Ct);
                Assert.Equal(ExternalAuthConstants.DeviceStatusExpired, row.Status);
                Assert.Null(row.ExchangeCodeHash);
                Assert.Null(row.PageTokenHash);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ApproveAndTokenExchangeEnforceLiveProviderEligibility()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a5-r2m2-");
        try
        {
            var normalizedIssuer = ExternalAuthConstants.NormalizeIssuer(idp.Issuer);
            var dbProviderId = Guid.NewGuid();
            var dbIdentityId = Guid.NewGuid();
            var legacyIdentityId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            static (string Verifier, string Challenge) MakePkce()
            {
                var v = PairingCodes.NewSecret();
                return (v, WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(v))));
            }

            async Task<(Guid VerifiedId, string VerifiedPageToken, string ApprovedCode, string ApprovedVerifier)> SeedPairAsync(
                Guid providerId, int? providerVersion, Guid identityId, string slug, string issuer)
            {
                var verifiedId = Guid.NewGuid();
                var verifiedPageToken = PairingCodes.NewSecret();
                var approvedCode = PairingCodes.NewSecret();
                var pkceVerified = MakePkce();
                var pkceApproved = MakePkce();
                var approvedVerifier = pkceApproved.Verifier;
                var seedNow = DateTimeOffset.UtcNow;
                await using var db = database.CreateContext();
                var owner = await db.Owners.SingleAsync(Ct);
                db.DeviceLoginRequests.AddRange(
                    new DeviceLoginRequest
                    {
                        Id = verifiedId,
                        HandleHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        ClientId = "cairn-cli",
                        DeviceName = "ver-" + slug,
                        CodeChallenge = pkceVerified.Challenge,
                        ClientState = PairingCodes.NewSecret(),
                        RedirectMode = ExternalAuthConstants.RedirectModeManualCode,
                        Status = ExternalAuthConstants.DeviceStatusVerified,
                        Version = 2,
                        PageTokenHash = PairingCodes.Hash(verifiedPageToken),
                        VerifiedProviderId = providerId == Guid.Empty ? null : providerId,
                        VerifiedProviderVersion = providerVersion,
                        VerifiedExternalIdentityId = identityId,
                        VerifiedIssuer = issuer,
                        VerifiedProviderSlug = slug,
                        VerifiedIdentitySummary = "Test",
                        VerifiedBrowserTokenHash = PairingCodes.Hash("bt-" + verifiedId.ToString("N")),
                        CreatedAt = seedNow,
                        ExpiresAt = seedNow.AddMinutes(10)
                    },
                    new DeviceLoginRequest
                    {
                        Id = Guid.NewGuid(),
                        HandleHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        ClientId = "cairn-cli",
                        DeviceName = "app-" + slug,
                        CodeChallenge = pkceApproved.Challenge,
                        ClientState = PairingCodes.NewSecret(),
                        RedirectMode = ExternalAuthConstants.RedirectModeManualCode,
                        Status = ExternalAuthConstants.DeviceStatusApproved,
                        Version = 3,
                        ApprovedAuthVersion = owner.AuthVersion,
                        ExchangeCodeHash = PairingCodes.Hash(approvedCode),
                        CodeExpiresAt = seedNow.AddMinutes(5),
                        VerifiedProviderId = providerId == Guid.Empty ? null : providerId,
                        VerifiedProviderVersion = providerVersion,
                        VerifiedExternalIdentityId = identityId,
                        VerifiedIssuer = issuer,
                        VerifiedProviderSlug = slug,
                        VerifiedIdentitySummary = "Test",
                        VerifiedBrowserTokenHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        CreatedAt = seedNow,
                        ExpiresAt = seedNow.AddMinutes(10)
                    });
                await db.SaveChangesAsync(Ct);
                return (verifiedId, verifiedPageToken, approvedCode, approvedVerifier);
            }

            async Task<HttpResponseMessage> CallApproveAsync(LiveCairn live, Guid requestId, string pageToken)
            {
                var cookies = new CookieContainer();
                using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = cookies };
                using var browser = new HttpClient(handler) { BaseAddress = live.Client.BaseAddress };
                var csrf = await BootstrapIntoAsync(browser);
                var dp = DataProtectionProvider.Create(
                    new DirectoryInfo(Path.Combine(directory.FullName, "keys")),
                    o => o.SetApplicationName("Cairn.Server"));
                var protector = dp.CreateProtector("Cairn.Server.DeviceAuthTx.v1");
                var payload = JsonSerializer.Serialize(new { RequestId = requestId, BrowserToken = "bt-" + requestId.ToString("N"), CreatedAt = DateTimeOffset.UtcNow });
                cookies.Add(live.Client.BaseAddress!, new Cookie(OidcTransactionCookie.DeviceAuthCookieName, protector.Protect(payload), OidcRequest.Path));
                using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/oidc/device-authorize/approve");
                req.Headers.Add("Sec-Fetch-Site", "same-origin");
                req.Headers.Add("Origin", live.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
                req.Headers.Add("X-CSRF-TOKEN", csrf);
                req.Content = JsonContent.Create(new { requestId, pageToken, requestVersion = 2 });
                return await browser.SendAsync(req, Ct);
            }

            await using (var init = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName))
            {
                await using (var db = database.CreateContext())
                {
                    db.ExternalAuthSettings.Add(new ExternalAuthSetting
                    {
                        Id = ExternalAuthSetting.SingletonId,
                        AllowLocalLoopbackWithoutLogin = true,
                        UpdatedAt = now
                    });
                    db.ExternalAuthProviders.Add(new ExternalAuthProvider
                    {
                        Id = dbProviderId,
                        Slug = "elig-db",
                        Kind = ExternalAuthConstants.KindOidc,
                        DisplayName = "Elig DB",
                        Enabled = true,
                        Authority = idp.Issuer,
                        NormalizedIssuer = normalizedIssuer,
                        ClientId = LoopbackOidcProvider.ClientId,
                        Scopes = "openid profile email",
                        AllowedOwnerSubject = "sub-db",
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                    db.OwnerExternalIdentities.AddRange(
                        new OwnerExternalIdentity
                        {
                            Id = dbIdentityId,
                            OwnerId = LocalOwner.OwnerId,
                            ProviderId = dbProviderId,
                            OriginKind = ExternalAuthConstants.OriginDatabase,
                            ProviderKind = ExternalAuthConstants.KindOidc,
                            Issuer = normalizedIssuer,
                            Subject = "sub-db",
                            BoundAt = now
                        },
                        new OwnerExternalIdentity
                        {
                            Id = legacyIdentityId,
                            OwnerId = LocalOwner.OwnerId,
                            ProviderId = null,
                            OriginKind = ExternalAuthConstants.OriginHostManaged,
                            ProviderKind = ExternalAuthConstants.KindOidc,
                            Issuer = "https://old-legacy.example.test",
                            Subject = "cairn-owner",
                            BoundAt = now
                        });
                    var owner = await db.Owners.SingleAsync(Ct);
                    owner.OidcIssuer = "https://old-legacy.example.test";
                    owner.OidcSubject = "cairn-owner";
                    await db.SaveChangesAsync(Ct);
                }

                // 0. Positive control (R3-N1): eligible DB verified & approved requests MUST return 200 OK
                // proving subsequent rejections genuinely originate inside IsDeviceLoginEligibleAsync.
                var (okVerId, okPt, okCode, okVerifier) = await SeedPairAsync(dbProviderId, 1, dbIdentityId, "elig-db", normalizedIssuer);
                using (var okAppr = await CallApproveAsync(init, okVerId, okPt))
                    Assert.Equal(HttpStatusCode.OK, okAppr.StatusCode);
                using (var okTok = await ExchangeTokenAsync(init.Client, "cairn-cli", okCode, okVerifier, "cairn.read offline_access"))
                    Assert.Equal(HttpStatusCode.OK, okTok.StatusCode);
            }

            // 1. CAIRN_DISABLE_DB_EXTERNAL_AUTH=true rejects DB verified/approved requests
            var (dbVerId1, dbPt1, dbCode1, dbVerifier1) = await SeedPairAsync(dbProviderId, 1, dbIdentityId, "elig-db", normalizedIssuer);
            await using (var disabledLive = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                configure: s => s.Environment["CAIRN_DISABLE_DB_EXTERNAL_AUTH"] = "true"))
            {
                using (var appr = await CallApproveAsync(disabledLive, dbVerId1, dbPt1))
                    Assert.Equal(HttpStatusCode.Forbidden, appr.StatusCode);
                using (var tok = await ExchangeTokenAsync(disabledLive.Client, "cairn-cli", dbCode1, dbVerifier1, "cairn.read offline_access"))
                    Assert.Equal(HttpStatusCode.BadRequest, tok.StatusCode);
            }

            // 2. Colliding host_managed PersonalOidc rejects DB verified/approved requests
            // 3. Legacy authority changed rejects legacy-env verified/approved requests
            var (dbVerId2, dbPt2, dbCode2, dbVerifier2) = await SeedPairAsync(dbProviderId, 1, dbIdentityId, "elig-db", normalizedIssuer);
            var (legVerId, legPt, legCode, legVerifier) = await SeedPairAsync(Guid.Empty, null, legacyIdentityId, ExternalAuthConstants.LegacyEnvSlug, "https://old-legacy.example.test");
            await using (var oidcLive = await StartWithOidcAsync(database, directory, idp))
            {
                using (var appr = await CallApproveAsync(oidcLive, dbVerId2, dbPt2))
                    Assert.Equal(HttpStatusCode.Forbidden, appr.StatusCode);
                using (var tok = await ExchangeTokenAsync(oidcLive.Client, "cairn-cli", dbCode2, dbVerifier2, "cairn.read offline_access"))
                    Assert.Equal(HttpStatusCode.BadRequest, tok.StatusCode);

                using (var legAppr = await CallApproveAsync(oidcLive, legVerId, legPt))
                    Assert.Equal(HttpStatusCode.Forbidden, legAppr.StatusCode);
                using (var legTok = await ExchangeTokenAsync(oidcLive.Client, "cairn-cli", legCode, legVerifier, "cairn.read offline_access"))
                    Assert.Equal(HttpStatusCode.BadRequest, legTok.StatusCode);
            }

            // 4. R3-M2 (a): exact authority mismatch differing only by trailing slash rejects legacy-env request
            var slashIssuer = idp.Issuer.TrimEnd('/') + "/";
            var slashLegacyId = Guid.NewGuid();
            await using (var db = database.CreateContext())
            {
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = slashLegacyId,
                    OwnerId = LocalOwner.OwnerId,
                    ProviderId = null,
                    OriginKind = ExternalAuthConstants.OriginHostManaged,
                    ProviderKind = ExternalAuthConstants.KindOidc,
                    Issuer = slashIssuer,
                    Subject = "cairn-owner",
                    BoundAt = now
                });
                var owner = await db.Owners.SingleAsync(Ct);
                owner.OidcIssuer = slashIssuer;
                owner.OidcSubject = "cairn-owner";
                await db.SaveChangesAsync(Ct);
            }
            var (slashVerId, slashPt, slashCode, slashVerifier) = await SeedPairAsync(Guid.Empty, null, slashLegacyId, ExternalAuthConstants.LegacyEnvSlug, slashIssuer);
            await using (var oidcNoSlashLive = await StartWithOidcAsync(database, directory, idp))
            {
                using (var appr = await CallApproveAsync(oidcNoSlashLive, slashVerId, slashPt))
                    Assert.Equal(HttpStatusCode.Forbidden, appr.StatusCode);
                using (var tok = await ExchangeTokenAsync(oidcNoSlashLive.Client, "cairn-cli", slashCode, slashVerifier, "cairn.read offline_access"))
                    Assert.Equal(HttpStatusCode.BadRequest, tok.StatusCode);
            }

            // 5. R3-M2 (b): Google legacy-env with missing/blank ClientSecret rejects verified/approved requests
            var googleLegacyId = Guid.NewGuid();
            await using (var db = database.CreateContext())
            {
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = googleLegacyId,
                    OwnerId = LocalOwner.OwnerId,
                    ProviderId = null,
                    OriginKind = ExternalAuthConstants.OriginHostManaged,
                    ProviderKind = ExternalAuthConstants.KindGoogle,
                    Issuer = ExternalAuthConstants.GoogleAuthority,
                    Subject = "google-sub",
                    BoundAt = now
                });
                var owner = await db.Owners.SingleAsync(Ct);
                owner.OidcIssuer = ExternalAuthConstants.GoogleAuthority;
                owner.OidcSubject = "google-sub";
                await db.SaveChangesAsync(Ct);
            }
            var (gVerId, gPt, gCode, gVerifier) = await SeedPairAsync(Guid.Empty, null, googleLegacyId, ExternalAuthConstants.LegacyEnvSlug, ExternalAuthConstants.GoogleAuthority);
            await using (var googleNoSecretLive = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, configure: start =>
            {
                start.Environment["CAIRN_AUTH_MODE"] = "PersonalOidc";
                start.Environment["Auth__Oidc__Authority"] = ExternalAuthConstants.GoogleAuthority;
                start.Environment["Auth__Oidc__ClientId"] = "g-cid";
                start.Environment["Auth__Oidc__ClientSecret"] = "";
                start.Environment["Auth__Oidc__OwnerSubject"] = "google-sub";
                start.Environment["Auth__Oidc__Scopes"] = "openid profile email";
                start.Environment["Auth__Oidc__AllowLocalLoopbackWithoutLogin"] = "true";
            }))
            {
                using (var appr = await CallApproveAsync(googleNoSecretLive, gVerId, gPt))
                    Assert.Equal(HttpStatusCode.Forbidden, appr.StatusCode);
                using (var tok = await ExchangeTokenAsync(googleNoSecretLive.Client, "cairn-cli", gCode, gVerifier, "cairn.read offline_access"))
                    Assert.Equal(HttpStatusCode.BadRequest, tok.StatusCode);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed record StartedDevice(Guid RequestId, string AuthorizeUrl, string ClientState, string Verifier);
    private sealed record InlinePageState(Guid RequestId, string PageToken, int RequestVersion, string Csrf);

    private static object MakeStartBody(string clientId, string mode, int? port, out string verifier, string deviceName = "dev")
    {
        verifier = PairingCodes.NewSecret();
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = PairingCodes.NewSecret();
        return new
        {
            clientId,
            deviceName,
            codeChallenge = challenge,
            clientState = state,
            redirectMode = mode,
            loopbackPort = port
        };
    }

    private static async Task<StartedDevice> StartDeviceAsync(
        Uri baseAddress, string clientId, string mode, int? port, string deviceName)
    {
        var verifier = PairingCodes.NewSecret();
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = PairingCodes.NewSecret();
        using var client = new HttpClient { BaseAddress = baseAddress };
        using var resp = await client.PostAsJsonAsync("/v1/auth/device-login/start", new
        {
            clientId, deviceName, codeChallenge = challenge, clientState = state,
            redirectMode = mode, loopbackPort = port
        }, Ct);
        var json = await LiveCairn.ReadJsonAsync(resp, HttpStatusCode.Created);
        return new StartedDevice(json.GetProperty("requestId").GetGuid(), json.GetProperty("authorizeUrl").GetString()!, state, verifier);
    }

    private static async Task<InlinePageState> OpenAuthorizeAndExtractStateAsync(HttpClient browser, string authorizeUrl)
    {
        using var resp = await browser.GetAsync(authorizeUrl, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertStrictInteractiveCsp(resp);
        return ExtractInlineState(await resp.Content.ReadAsStringAsync(Ct));
    }

    private static InlinePageState ExtractInlineState(string html)
    {
        var reqId = Guid.Parse(Regex.Match(html, """requestId:\s*"([^"]+)" """.Trim()).Groups[1].Value);
        var pageToken = Regex.Match(html, """pageToken:\s*"([^"]+)" """.Trim()).Groups[1].Value;
        var version = int.Parse(Regex.Match(html, """requestVersion:\s*(\d+)""").Groups[1].Value);
        var csrf = Regex.Match(html, """csrf:\s*"([^"]+)" """.Trim()).Groups[1].Value;
        return new InlinePageState(reqId, pageToken, version, csrf);
    }

    private static void AssertStrictInteractiveCsp(HttpResponseMessage response)
    {
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Matches(@"^default-src 'none'; style-src 'nonce-([A-Za-z0-9+/=]+)'; script-src 'nonce-\1'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'$", csp);
        Assert.DoesNotContain("'unsafe-inline'", csp);
    }

    private static async Task<HttpResponseMessage> ExchangeTokenAsync(
        HttpClient client, string clientId, string code, string verifier, string scope) =>
        await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = ExternalAuthConstants.DeviceBrowserLoginGrantType,
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["scope"] = scope
        }), Ct);

    private static HttpClient NoRedirectBrowser(Uri baseAddress) =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = baseAddress };

    private static async Task<string> BootstrapIntoAsync(HttpClient client)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var resp = await client.SendAsync(req, Ct);
        return (await LiveCairn.ReadJsonAsync(resp, HttpStatusCode.OK)).GetProperty("csrfToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> PostBrowserJsonAsync(HttpClient browser, string path, string csrf, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Origin", browser.BaseAddress!.GetLeftPart(UriPartial.Authority));
        req.Headers.Add("X-CSRF-TOKEN", csrf);
        req.Content = JsonContent.Create(body);
        return await browser.SendAsync(req, Ct);
    }

    private static bool HasCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
        && values.Any(c => c.StartsWith(name + "=", StringComparison.Ordinal));

    private static bool HasDeletedCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
        && values.Any(c => c.StartsWith(name + "=;", StringComparison.Ordinal));

    private static Task<LiveCairn> StartWithOidcAsync(
        SharedPostgresFixture.TestDatabase database,
        DirectoryInfo directory,
        LoopbackOidcProvider idp) =>
        LiveCairn.StartAsync(database.ConnectionString, directory.FullName, configure: start =>
        {
            start.Environment["CAIRN_AUTH_MODE"] = "PersonalOidc";
            start.Environment["Auth__Oidc__Authority"] = idp.Issuer;
            start.Environment["Auth__Oidc__ClientId"] = LoopbackOidcProvider.ClientId;
            start.Environment["Auth__Oidc__OwnerSubject"] = "cairn-owner";
            start.Environment["Auth__Oidc__Scopes"] = "openid profile email";
            start.Environment["Auth__Oidc__AllowLocalLoopbackWithoutLogin"] = "true";
        });
}

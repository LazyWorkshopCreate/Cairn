using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Diagnostics;
using Cairn.Server.Identity;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Tests;

public sealed class ExternalAuthSettingsA3Tests(SharedPostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void DiagnosticSanitizerRedactsNewAuthKeysWithoutBreakingNormalWords()
    {
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("h"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("handle"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("clientState"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("client_state"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("exchangeCode"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("exchange_code"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("codeVerifier"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("code_verifier"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("codeChallenge"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("code_challenge"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("pageToken"));
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("page_token"));

        Assert.False(DiagnosticSanitizer.IsSensitiveKey("path"));
        Assert.False(DiagnosticSanitizer.IsSensitiveKey("height"));
        Assert.False(DiagnosticSanitizer.IsSensitiveKey("displayName"));

        var sanitized = DiagnosticSanitizer.SanitizePlainText(
            "url=/v1/auth/oidc/device-authorize?h=secret123&client_state=st456&exchange_code=ex789&path=/ok", 500);
        Assert.DoesNotContain("secret123", sanitized);
        Assert.DoesNotContain("st456", sanitized);
        Assert.DoesNotContain("ex789", sanitized);
        Assert.Contains("path=/ok", sanitized);

        var req1 = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        req1.Path = "/v1/auth/external-settings/providers";
        Assert.True(DiagnosticSanitizer.SuppressRequestDetails(req1));

        var req2 = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        req2.Path = "/v1/auth/device-login/start";
        Assert.True(DiagnosticSanitizer.SuppressRequestDetails(req2));
    }

    [Fact]
    public async Task ManagementApiEnforcesPermissionsImmutabilityVersionClientIdChangeAndAudit()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        idp.ClientSecret = "top-secret-oidc-value";
        var directory = Directory.CreateTempSubdirectory("cairn-a3-mgmt-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);

            // Anonymous -> 401 with no-store & no-referrer
            using (var anon = await live.Client.GetAsync("/v1/auth/external-settings", Ct))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
                AssertAuthHeaders(anon);
            }

            await live.BootstrapAsync();
            var deviceToken = await PairDeviceAsync(live, "cli");
            var mcpToken = await live.MintMcpTokenAsync();

            // device and mcp Bearer tokens -> 403
            foreach (var token in new[] { deviceToken, mcpToken })
            {
                using var client = new HttpClient { BaseAddress = live.Client.BaseAddress };
                client.DefaultRequestHeaders.Authorization = new("Bearer", token);
                using var denied = await client.GetAsync("/v1/auth/external-settings", Ct);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                AssertAuthHeaders(denied);
            }

            // Missing CSRF on mutation -> 403
            using (var noCsrf = new HttpRequestMessage(HttpMethod.Put, "/v1/auth/external-settings/policy")
            {
                Content = JsonContent.Create(new { allowLocalLoopbackWithoutLogin = true })
            })
            {
                using var resp = await live.Client.SendAsync(noCsrf, Ct);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                AssertAuthHeaders(resp);
            }

            // Cannot enable without binding or preauth
            using (var badEnable = await SendAsync(live, HttpMethod.Post, "/v1/auth/external-settings/providers", new
            {
                kind = "oidc", slug = "corp", displayName = "Corp", authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId, clientSecret = idp.ClientSecret,
                scopes = "openid profile email", enabled = true
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badEnable.StatusCode);
                AssertAuthHeaders(badEnable);
            }

            // Reserved slug rejected
            using (var reserved = await SendAsync(live, HttpMethod.Post, "/v1/auth/external-settings/providers", new
            {
                kind = "oidc", slug = "bind", displayName = "Bad", authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId, clientSecret = idp.ClientSecret,
                scopes = "openid profile email", enabled = false
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
            }

            // Create disabled custom OIDC provider (secret never echoed!)
            var created = await live.JsonAsync(HttpMethod.Post, "/v1/auth/external-settings/providers", HttpStatusCode.Created, new
            {
                kind = "oidc", slug = "corp", displayName = "Corp OIDC", authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId, clientSecret = idp.ClientSecret,
                scopes = "openid profile email", enabled = false
            });
            var providerId = created.GetProperty("id").GetGuid();
            Assert.True(created.GetProperty("hasSecret").GetBoolean());
            Assert.False(created.GetProperty("secretNeedsReentry").GetBoolean());
            Assert.Equal(1, created.GetProperty("version").GetInt32());
            Assert.DoesNotContain(idp.ClientSecret, created.GetRawText(), StringComparison.Ordinal);

            // Test works even when enabled=false
            var tested = await live.JsonAsync(HttpMethod.Post, $"/v1/auth/external-settings/providers/{providerId}/test", HttpStatusCode.OK);
            Assert.True(tested.GetProperty("ok").GetBoolean());
            Assert.DoesNotContain(idp.ClientSecret, tested.GetRawText(), StringComparison.Ordinal);

            // Immutable kind/slug/authority rejected
            using (var immut = await SendAsync(live, HttpMethod.Put, $"/v1/auth/external-settings/providers/{providerId}", new
            {
                version = 1, slug = "renamed", displayName = "Corp OIDC", clientId = LoopbackOidcProvider.ClientId, enabled = false
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, immut.StatusCode);
            }

            // ClientId change without new secret rejected
            using (var cidNoSecret = await SendAsync(live, HttpMethod.Put, $"/v1/auth/external-settings/providers/{providerId}", new
            {
                version = 1, displayName = "Corp OIDC", clientId = "new-client-id", enabled = false
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, cidNoSecret.StatusCode);
                var body = await cidNoSecret.Content.ReadAsStringAsync(Ct);
                Assert.Contains("secret_required_on_client_change", body);
            }

            // Allow loopback recovery explicitly so this loopback test session remains valid after enabling a provider.
            await live.JsonAsync(HttpMethod.Put, "/v1/auth/external-settings/policy", HttpStatusCode.OK, new
            {
                allowLocalLoopbackWithoutLogin = true
            });

            // Valid update increments version and preserves secret when omitted
            var updated = await live.JsonAsync(HttpMethod.Put, $"/v1/auth/external-settings/providers/{providerId}", HttpStatusCode.OK, new
            {
                version = 1, displayName = "Corp OIDC v2", clientId = LoopbackOidcProvider.ClientId,
                allowedOwnerSubject = "cairn-owner", enabled = true
            });
            Assert.Equal(2, updated.GetProperty("version").GetInt32());
            Assert.True(updated.GetProperty("hasSecret").GetBoolean());
            Assert.True(updated.GetProperty("enabled").GetBoolean());

            // Stale version conflict
            using (var conflict = await SendAsync(live, HttpMethod.Put, $"/v1/auth/external-settings/providers/{providerId}", new
            {
                version = 1, displayName = "Stale", clientId = LoopbackOidcProvider.ClientId, enabled = false
            }))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                var conflictJson = await LiveCairn.ReadJsonAsync(conflict, HttpStatusCode.Conflict);
                Assert.Equal(2, conflictJson.GetProperty("currentVersion").GetInt32());
            }

            // Delete without version -> 400; stale version -> 409; valid version + deleteBinding=true captured before query wipe -> 204
            using (var noVer = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/providers/{providerId}"))
                Assert.Equal(HttpStatusCode.BadRequest, noVer.StatusCode);
            using (var staleDel = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/providers/{providerId}?version=1"))
                Assert.Equal(HttpStatusCode.Conflict, staleDel.StatusCode);

            // Seed a binding attached to this provider to verify deleteBinding=true
            await using (var db = database.CreateContext())
            {
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = Guid.NewGuid(), OwnerId = LocalOwner.OwnerId, ProviderId = providerId,
                    OriginKind = ExternalAuthConstants.OriginDatabase, ProviderKind = ExternalAuthConstants.KindOidc,
                    Issuer = idp.Issuer, Subject = "cairn-owner", BoundAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(Ct);
            }
            using (var delOk = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/providers/{providerId}?version=2&deleteBinding=true"))
                Assert.Equal(HttpStatusCode.NoContent, delOk.StatusCode);

            await using (var db = database.CreateContext())
            {
                Assert.Empty(await db.ExternalAuthProviders.ToListAsync(Ct));
                Assert.Empty(await db.OwnerExternalIdentities.ToListAsync(Ct));
                var audits = await db.AuditEvents.Where(a => a.ResourceType == "external_auth_provider").ToListAsync(Ct);
                Assert.NotEmpty(audits);
                Assert.All(audits, a => Assert.DoesNotContain(idp.ClientSecret, a.ChangeDetailsJson ?? "", StringComparison.Ordinal));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task TwoStageBindCompleteRejectsWrongSessionAndUnbindClearsPreauthAndRevokesSessions()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a3-bind-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();

            var created = await live.JsonAsync(HttpMethod.Post, "/v1/auth/external-settings/providers", HttpStatusCode.Created, new
            {
                kind = "oidc", slug = "my-idp", displayName = "My IdP", authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId, scopes = "openid profile email", enabled = false
            });
            var providerId = created.GetProperty("id").GetGuid();

            // Verify bind/start from non-canonical Origin is rejected with 409 canonical_origin_required
            using (var badOrigin = new HttpRequestMessage(HttpMethod.Post, $"/v1/auth/external-settings/providers/{providerId}/bind/start"))
            {
                badOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
                badOrigin.Headers.Add("Origin", "https://wrong.example.test");
                using var badOriginResp = await live.Client.SendAsync(badOrigin, Ct);
                Assert.Equal(HttpStatusCode.Forbidden, badOriginResp.StatusCode);
            }

            var bindClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = live.Client.BaseAddress };
            var bootstrapCsrf = await BootstrapIntoAsync(bindClient);
            var startResp = await PostJsonWithCsrfAsync(bindClient, $"/v1/auth/external-settings/providers/{providerId}/bind/start", bootstrapCsrf);
            Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
            var txCookiePair = ExtractSetCookiePair(startResp, "cairn_oidc_tx_");
            var startUrl = (await LiveCairn.ReadJsonAsync(startResp, HttpStatusCode.OK)).GetProperty("authorizeUrl").GetString()!;
            Assert.Contains("/authorize?", startUrl);
            Assert.NotEmpty(txCookiePair);

            var bindSessionId = await GetSessionIdForClientAsync(bindClient);
            var otherClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = live.Client.BaseAddress };
            var otherCsrf = await BootstrapIntoAsync(otherClient);
            var rawTicket = PairingCodes.NewSecret();
            Guid pendingId;
            await using (var db = database.CreateContext())
            {
                var owner = await db.Owners.SingleAsync(Ct);
                pendingId = Guid.NewGuid();
                db.PendingExternalBinds.Add(new PendingExternalBind
                {
                    Id = pendingId,
                    TokenHash = PairingCodes.Hash(rawTicket),
                    BindSessionId = bindSessionId,
                    BindAuthVersion = owner.AuthVersion,
                    ProviderId = providerId,
                    ProviderVersion = 1,
                    ProviderKind = ExternalAuthConstants.KindOidc,
                    Issuer = idp.Issuer,
                    Subject = "sub-bound-1",
                    ExternalEmail = "owner@example.test",
                    CreatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(120)
                });
                await db.SaveChangesAsync(Ct);
            }

            // Wrong session trying bind/complete -> 403 bind_session_mismatch AND cairn_bind_tx deleted
            using (var wrong = await PostBindCompleteAsync(otherClient, otherCsrf, rawTicket))
            {
                Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
                Assert.True(HasDeletedCookie(wrong, OidcTransactionCookie.BindCookieName));
            }

            // Original session completes bind -> 200 { binding }
            Guid bindingId;
            using (var ok = await PostBindCompleteAsync(bindClient, bootstrapCsrf, rawTicket))
            {
                var json = await LiveCairn.ReadJsonAsync(ok, HttpStatusCode.OK);
                bindingId = json.GetProperty("binding").GetProperty("id").GetGuid();
                Assert.True(HasDeletedCookie(ok, OidcTransactionCookie.BindCookieName));
            }

            // Replay rejected -> 400
            using (var replay = await PostBindCompleteAsync(bindClient, bootstrapCsrf, rawTicket))
                Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

            // Seed a session tied to this binding and verify web-sessions source projection + revokeSessions=true
            Guid externalSessionId;
            await using (var db = database.CreateContext())
            {
                var owner = await db.Owners.SingleAsync(Ct);
                var extSession = new WebSession
                {
                    Id = Guid.NewGuid(), UserId = owner.Id, AuthVersion = owner.AuthVersion,
                    CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(6),
                    RefreshExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                    LoginMethod = "oidc", ExternalIdentityId = bindingId,
                    AuthIssuer = idp.Issuer, AuthProviderSlug = "my-idp", AuthProviderDisplayName = "My IdP",
                    RefreshTokenHash = PairingCodes.Hash(PairingCodes.NewSecret())
                };
                externalSessionId = extSession.Id;
                db.WebSessions.Add(extSession);
                db.Add(new Vault.ConsumerGrant { SessionId = extSession.Id, WorkspaceId = owner.DefaultWorkspaceId,
                    Generation = 1, Remaining = 3, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
                db.Add(new Vault.ConsumerGrant { SessionId = (await db.WebSessions.FirstAsync(Ct)).Id,
                    WorkspaceId = owner.DefaultWorkspaceId, Generation = 2, Remaining = 2, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });

                db.ExternalAuthSettings.Add(new ExternalAuthSetting
                {
                    Id = ExternalAuthSetting.SingletonId,
                    AllowLocalLoopbackWithoutLogin = true,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                var providerRow = await db.ExternalAuthProviders.SingleAsync(p => p.Id == providerId, Ct);
                providerRow.AllowedOwnerSubject = "sub-bound-1";
                providerRow.Enabled = true;

                // Also add a host_managed binding to verify 409 host_managed on delete
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = ExternalAuthConstants.LegacyBackfillIdentityId, OwnerId = LocalOwner.OwnerId,
                    ProviderId = null, OriginKind = ExternalAuthConstants.OriginHostManaged,
                    ProviderKind = ExternalAuthConstants.KindOidc, Issuer = "https://legacy.example.test",
                    Subject = "legacy-sub", BoundAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(Ct);
            }

            var webSessions = await live.JsonAsync(HttpMethod.Get, "/v1/auth/web-sessions", HttpStatusCode.OK);
            var extEntry = webSessions.EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == externalSessionId);
            Assert.Equal("oidc", extEntry.GetProperty("authSource").GetString());
            Assert.Equal("my-idp", extEntry.GetProperty("providerSlug").GetString());
            Assert.Equal("My IdP", extEntry.GetProperty("providerDisplayName").GetString());
            Assert.Equal(bindingId, extEntry.GetProperty("externalIdentityId").GetGuid());

            // host_managed binding cannot be deleted -> 409
            using (var hostDel = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/bindings/{ExternalAuthConstants.LegacyBackfillIdentityId}"))
                Assert.Equal(HttpStatusCode.Conflict, hostDel.StatusCode);

            // database binding deleted with revokeSessions=true clears preauth, disables provider, revokes matching session
            using (var unbind = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/bindings/{bindingId}?revokeSessions=true"))
                Assert.Equal(HttpStatusCode.NoContent, unbind.StatusCode);

            await using (var db = database.CreateContext())
            {
                var providerRow = await db.ExternalAuthProviders.SingleAsync(p => p.Id == providerId, Ct);
                Assert.False(providerRow.Enabled);
                Assert.Null(providerRow.AllowedOwnerSubject);
                Assert.Equal(2, providerRow.Version);
                var revokedSession = await db.WebSessions.SingleAsync(s => s.Id == externalSessionId, Ct);
                Assert.NotNull(revokedSession.RevokedAt);
                var grants = await db.Set<Vault.ConsumerGrant>().OrderBy(g => g.Generation).ToArrayAsync(Ct);
                Assert.True(grants[0].Revoked);
                Assert.False(grants[1].Revoked);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BackupRestoreAndRevokeAllSessionsInvalidatePendingTicketsAndDegradeSecrets()
    {
        await using var source = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var normalTarget = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var revokeTarget = await postgres.RentEmptyDatabaseAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a3-backup-");
        try
        {
            var sourceDir = Path.Combine(directory.FullName, "source");
            var normalDir = Path.Combine(directory.FullName, "normal");
            var revokeDir = Path.Combine(directory.FullName, "revoke");
            var archive = Path.Combine(directory.FullName, "backup.tgz");

            Guid providerId;
            await using (var live = await LiveCairn.StartAsync(source.ConnectionString, sourceDir))
            {
                await live.BootstrapAsync();
                var created = await live.JsonAsync(HttpMethod.Post, "/v1/auth/external-settings/providers", HttpStatusCode.Created, new
                {
                    kind = "google", displayName = "Google", clientId = "g-cid", clientSecret = "g-secret",
                    allowedOwnerEmail = "owner@gmail.com", enabled = true
                });
                providerId = created.GetProperty("id").GetGuid();

                await using (var db = source.CreateContext())
                {
                    var owner = await db.Owners.SingleAsync(Ct);
                    db.PendingExternalBinds.Add(new PendingExternalBind
                    {
                        Id = Guid.NewGuid(), TokenHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        BindSessionId = Guid.NewGuid(), BindAuthVersion = owner.AuthVersion,
                        ProviderId = providerId, ProviderVersion = 1,
                        ProviderKind = ExternalAuthConstants.KindGoogle,
                        Issuer = ExternalAuthConstants.GoogleAuthority, Subject = "g-sub",
                        CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
                    });
                    db.DeviceLoginRequests.Add(new DeviceLoginRequest
                    {
                        Id = Guid.NewGuid(), HandleHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        ClientId = "cairn-cli", DeviceName = "laptop",
                        CodeChallenge = new string('A', 43), ClientState = new string('B', 32),
                        RedirectMode = ExternalAuthConstants.RedirectModeManualCode,
                        Status = ExternalAuthConstants.DeviceStatusPending, Version = 1,
                        CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
                    });
                    await db.SaveChangesAsync(Ct);
                }

                await RunServerCommandAsync(source.ConnectionString, sourceDir, "backup", archive);
            }

            // 1. Normal restore: secrets intact, pending tickets invalidated!
            await RunServerCommandAsync(normalTarget.ConnectionString, normalDir, "restore", archive);
            await using (var db = normalTarget.CreateContext())
            {
                Assert.All(await db.PendingExternalBinds.ToListAsync(Ct), b => Assert.NotNull(b.ConsumedAt));
                Assert.All(await db.DeviceLoginRequests.ToListAsync(Ct), r => Assert.Equal(ExternalAuthConstants.DeviceStatusExpired, r.Status));
            }
            await using (var normalLive = await LiveCairn.StartAsync(normalTarget.ConnectionString, normalDir))
            {
                var config = await normalLive.JsonAsync(HttpMethod.Get, "/v1/auth/config", HttpStatusCode.OK);
                Assert.True(config.GetProperty("externalAuthEnabled").GetBoolean());
            }

            // 2. Restore with --revoke-all-sessions: server starts cleanly, secretNeedsReentry=true, no auto-loopback fallback, tickets invalidated!
            await RunServerCommandAsync(revokeTarget.ConnectionString, revokeDir, "restore", archive, "--revoke-all-sessions");
            await using (var db = revokeTarget.CreateContext())
            {
                Assert.All(await db.PendingExternalBinds.ToListAsync(Ct), b => Assert.NotNull(b.ConsumedAt));
                Assert.All(await db.DeviceLoginRequests.ToListAsync(Ct), r => Assert.Equal(ExternalAuthConstants.DeviceStatusExpired, r.Status));
            }
            await using (var revokeLive = await LiveCairn.StartAsync(revokeTarget.ConnectionString, revokeDir))
            {
                var config = await revokeLive.JsonAsync(HttpMethod.Get, "/v1/auth/config", HttpStatusCode.OK);
                Assert.True(config.GetProperty("externalAuthConfigured").GetBoolean());
                Assert.True(config.GetProperty("externalAuthEnabled").GetBoolean());
                Assert.False(config.GetProperty("autoLoopbackBootstrap").GetBoolean());
                Assert.False(config.GetProperty("loopbackBootstrap").GetBoolean());
                Assert.Equal(0, config.GetProperty("providers").GetArrayLength());

                string pairingCode, csrf;
                await using (var db = revokeTarget.CreateContext())
                {
                    var owner = await db.Owners.SingleAsync(Ct);
                    var rawCode = PairingCodes.NewSecret();
                    db.DevicePairingCodes.Add(new DevicePairingCode
                    {
                        CodeHash = PairingCodes.Hash(rawCode), TargetKind = "web", ClientId = null,
                        AuthVersion = owner.AuthVersion, CreatedAt = DateTimeOffset.UtcNow,
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
                    });
                    await db.SaveChangesAsync(Ct);
                    pairingCode = rawCode;
                }
                using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                    { BaseAddress = revokeLive.Client.BaseAddress };
                using var csrfReq = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/csrf");
                csrfReq.Headers.Add("Sec-Fetch-Site", "same-origin");
                using var csrfResp = await browser.SendAsync(csrfReq, Ct);
                csrf = (await LiveCairn.ReadJsonAsync(csrfResp, HttpStatusCode.OK)).GetProperty("csrfToken").GetString()!;
                using var redeem = await PostJsonWithCsrfAsync(browser, "/v1/auth/pairing-codes/redeem-web", csrf, new { code = pairingCode });
                Assert.Equal(HttpStatusCode.OK, redeem.StatusCode);

                using var settingsResp = await browser.GetAsync("/v1/auth/external-settings", Ct);
                var settings = await LiveCairn.ReadJsonAsync(settingsResp, HttpStatusCode.OK);
                var provider = settings.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == providerId);
                Assert.True(provider.GetProperty("secretNeedsReentry").GetBoolean());
                Assert.False(provider.GetProperty("hasSecret").GetBoolean());
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void AssertAuthHeaders(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    private static async Task<string> PairDeviceAsync(LiveCairn live, string kind)
    {
        var code = (await live.JsonAsync(HttpMethod.Post, "/v1/auth/pairing-codes", HttpStatusCode.Created,
            new { targetKind = kind })).GetProperty("code").GetString()!;
        using var anon = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = live.Client.BaseAddress };
        using var tokenResp = await anon.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:cairn:params:oauth:grant-type:pairing_code",
            ["client_id"] = "cairn-" + kind,
            ["pairing_code"] = code,
            ["scope"] = "cairn.read cairn.write offline_access"
        }), Ct);
        return (await LiveCairn.ReadJsonAsync(tokenResp, HttpStatusCode.OK)).GetProperty("access_token").GetString()!;
    }

    private static async Task<string> BootstrapIntoAsync(HttpClient client)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var resp = await client.SendAsync(req, Ct);
        return (await LiveCairn.ReadJsonAsync(resp, HttpStatusCode.OK)).GetProperty("csrfToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> PostJsonWithCsrfAsync(HttpClient client, string path, string csrf, object? body = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        req.Headers.Add("X-CSRF-TOKEN", csrf);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await client.SendAsync(req, Ct);
    }

    private static async Task<HttpResponseMessage> PostBindCompleteAsync(HttpClient client, string csrf, string rawTicket)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/external-settings/bind/complete");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        req.Headers.Add("X-CSRF-TOKEN", csrf);
        req.Headers.Add("Cookie", $"{OidcTransactionCookie.BindCookieName}={rawTicket}");
        return await client.SendAsync(req, Ct);
    }

    private static string ExtractSetCookiePair(HttpResponseMessage response, string namePrefix)
    {
        var raw = response.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith(namePrefix, StringComparison.Ordinal));
        var parsed = SetCookieHeaderValue.Parse(raw);
        return $"{parsed.Name}={parsed.Value}";
    }

    private static bool HasDeletedCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
        && values.Any(c => c.StartsWith(name + "=;", StringComparison.Ordinal));

    private static async Task<HttpResponseMessage> SendAsync(LiveCairn live, HttpMethod method, string path, object? body = null)
    {
        using var req = live.Request(method, path);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await live.Client.SendAsync(req, Ct);
    }

    private static async Task<Guid> GetSessionIdForClientAsync(HttpClient client)
    {
        using var resp = await client.GetAsync("/v1/auth/web-sessions", Ct);
        var sessions = await LiveCairn.ReadJsonAsync(resp, HttpStatusCode.OK);
        return sessions.EnumerateArray().Single(s => s.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();
    }

    private static async Task RunServerCommandAsync(string connection, string dataDir, params string[] commandArgs)
    {
        var start = LiveCairn.CreateStart(connection, dataDir, SharedPostgresFixture.FreePort(), "PersonalLocal");
        foreach (var arg in commandArgs) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.True(process.ExitCode == 0, $"Command failed ({process.ExitCode}): {await error}");
    }

    [Fact]
    public async Task OrphanedDatabaseBindingRelinksOnRecreateAndHonorsUnbindAndDeleteBinding()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a3-orphan-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            using (var policyResp = await SendAsync(live, HttpMethod.Put, "/v1/auth/external-settings/policy", new { allowLocalLoopbackWithoutLogin = true }))
                Assert.Equal(HttpStatusCode.OK, policyResp.StatusCode);

            // Create provider + seed a linked database binding
            var createBody = new
            {
                kind = "oidc",
                slug = "orphan-idp",
                displayName = "Orphan IdP",
                authority = idp.Issuer,
                clientId = LoopbackOidcProvider.ClientId,
                scopes = "openid profile email",
                allowedOwnerSubject = "cairn-owner",
                enabled = true
            };
            var created = await LiveCairn.ReadJsonAsync(await SendAsync(live, HttpMethod.Post, "/v1/auth/external-settings/providers", createBody), HttpStatusCode.Created);
            var firstProviderId = created.GetProperty("id").GetGuid();

            Guid bindingId;
            await using (var db = database.CreateContext())
            {
                bindingId = Guid.NewGuid();
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = bindingId,
                    OwnerId = LocalOwner.OwnerId,
                    ProviderId = firstProviderId,
                    OriginKind = ExternalAuthConstants.OriginDatabase,
                    ProviderKind = ExternalAuthConstants.KindOidc,
                    Issuer = idp.Issuer,
                    Subject = "cairn-owner",
                    BoundAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(Ct);
            }

            // Delete provider with deleteBinding=false -> binding becomes orphaned (ProviderId == null)
            using (var del = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/providers/{firstProviderId}?version=1&deleteBinding=false"))
                Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

            await using (var db = database.CreateContext())
            {
                var orphan = await db.OwnerExternalIdentities.SingleAsync(b => b.Id == bindingId, Ct);
                Assert.Null(orphan.ProviderId);
            }

            // Recreate provider for same normalized issuer -> re-links orphaned binding in the same transaction
            var recreated = await LiveCairn.ReadJsonAsync(await SendAsync(live, HttpMethod.Post, "/v1/auth/external-settings/providers", createBody), HttpStatusCode.Created);
            var secondProviderId = recreated.GetProperty("id").GetGuid();
            await using (var db = database.CreateContext())
            {
                var relinked = await db.OwnerExternalIdentities.SingleAsync(b => b.Id == bindingId, Ct);
                Assert.Equal(secondProviderId, relinked.ProviderId);
            }

            // Unbind clears pre-auth & disables the re-linked provider
            using (var unbind = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/bindings/{bindingId}"))
                Assert.Equal(HttpStatusCode.NoContent, unbind.StatusCode);
            await using (var db = database.CreateContext())
            {
                var p = await db.ExternalAuthProviders.SingleAsync(x => x.Id == secondProviderId, Ct);
                Assert.False(p.Enabled);
                Assert.Null(p.AllowedOwnerSubject);
                Assert.Null(p.AllowedOwnerEmail);
            }

            // Delete provider with deleteBinding=true deletes even an orphaned binding matching NormalizedIssuer
            await using (var db = database.CreateContext())
            {
                db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                {
                    Id = Guid.NewGuid(),
                    OwnerId = LocalOwner.OwnerId,
                    ProviderId = null,
                    OriginKind = ExternalAuthConstants.OriginDatabase,
                    ProviderKind = ExternalAuthConstants.KindOidc,
                    Issuer = idp.Issuer.TrimEnd('/') + "/",
                    Subject = "cairn-owner-2",
                    BoundAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(Ct);
            }
            using (var delAll = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/providers/{secondProviderId}?version=2&deleteBinding=true"))
                Assert.Equal(HttpStatusCode.NoContent, delAll.StatusCode);
            await using (var db = database.CreateContext())
                Assert.Equal(0, await db.OwnerExternalIdentities.CountAsync(Ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyEnvOverDbBoundIssuerRejectsMismatchAndLogoutInvalidatesEpoch()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a3-astra-");
        try
        {
            // First start in PersonalLocal, verify stored allowLocalLoopbackWithoutLogin == false (A-M6),
            // verify custom oidc rejects Google/GitHub issuers (A-M1), and seed a DB-origin binding for idp.Issuer (sub A).
            Guid dbBindingId;
            await using (var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName))
            {
                await live.BootstrapAsync();
                var settings = await LiveCairn.ReadJsonAsync(await SendAsync(live, HttpMethod.Get, "/v1/auth/external-settings"), HttpStatusCode.OK);
                Assert.False(settings.GetProperty("allowLocalLoopbackWithoutLogin").GetBoolean());

                using var googleOidc = await SendAsync(live, HttpMethod.Post, "/v1/auth/external-settings/providers", new
                {
                    kind = "oidc", slug = "fake-google", displayName = "Fake", authority = "https://accounts.google.com",
                    clientId = "cid", scopes = "openid email", enabled = false
                });
                Assert.Equal(HttpStatusCode.BadRequest, googleOidc.StatusCode);
                Assert.Equal("use_builtin_provider", (await LiveCairn.ReadJsonAsync(googleOidc, HttpStatusCode.BadRequest)).GetProperty("error").GetString());

                // Create & enable DB provider for idp.Issuer + verify logout invalidates in-flight per-tx cookie (A-M5)
                var created = await LiveCairn.ReadJsonAsync(await SendAsync(live, HttpMethod.Post, "/v1/auth/external-settings/providers", new
                {
                    kind = "oidc", slug = "logout-idp", displayName = "Logout IdP", authority = idp.Issuer,
                    clientId = LoopbackOidcProvider.ClientId, scopes = "openid profile email",
                    allowedOwnerSubject = "sub-a", enabled = true
                }), HttpStatusCode.Created);
                var pid = created.GetProperty("id").GetGuid();

                await using (var db = database.CreateContext())
                {
                    dbBindingId = Guid.NewGuid();
                    db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                    {
                        Id = dbBindingId,
                        OwnerId = LocalOwner.OwnerId,
                        ProviderId = pid,
                        OriginKind = ExternalAuthConstants.OriginDatabase,
                        ProviderKind = ExternalAuthConstants.KindOidc,
                        Issuer = idp.Issuer,
                        Subject = "sub-a",
                        BoundAt = DateTimeOffset.UtcNow
                    });
                    db.ExternalAuthSettings.Add(new ExternalAuthSetting
                    {
                        Id = ExternalAuthSetting.SingletonId,
                        AllowLocalLoopbackWithoutLogin = true,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                    await db.SaveChangesAsync(Ct);
                }

                // Start login flow with a browser session, then logout before callback -> callback must be denied (A-M5)
                using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                    { BaseAddress = live.Client.BaseAddress };
                var csrf = await BootstrapIntoAsync(browser);
                using var loginResp = await browser.GetAsync("/v1/auth/oidc/providers/logout-idp/login", Ct);
                Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
                using var idpResp = await browser.GetAsync(loginResp.Headers.Location, Ct);
                Assert.Equal(HttpStatusCode.Redirect, idpResp.StatusCode);
                var cbUri = idpResp.Headers.Location!;
                using var logoutResp = await PostJsonWithCsrfAsync(browser, "/v1/auth/logout", csrf);
                Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);
                using var cbResp = await browser.GetAsync(cbUri, Ct);
                Assert.Equal(HttpStatusCode.Forbidden, cbResp.StatusCode);
            }

            // Restart with legacy-env PersonalOidc over the SAME issuer with preauthorized subject B ("cairn-owner").
            // A-B2: must reject mismatch against DB-origin binding and never reuse dbBindingId or populate local_owner.
            await using var liveOidc = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, configure: start =>
            {
                start.Environment["CAIRN_AUTH_MODE"] = "PersonalOidc";
                start.Environment["Auth__Oidc__Authority"] = idp.Issuer;
                start.Environment["Auth__Oidc__ClientId"] = LoopbackOidcProvider.ClientId;
                start.Environment["Auth__Oidc__OwnerSubject"] = "cairn-owner";
                start.Environment["Auth__Oidc__Scopes"] = "openid profile email";
                start.Environment["Auth__Oidc__AllowLocalLoopbackWithoutLogin"] = "false";
            });
            using var oidcBrowser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { BaseAddress = liveOidc.Client.BaseAddress };
            using var l1 = await oidcBrowser.GetAsync("/v1/auth/oidc/login", Ct);
            Assert.Equal(HttpStatusCode.Redirect, l1.StatusCode);
            using var i1 = await oidcBrowser.GetAsync(l1.Headers.Location, Ct);
            Assert.Equal(HttpStatusCode.Redirect, i1.StatusCode);
            using var c1 = await oidcBrowser.GetAsync(i1.Headers.Location, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, c1.StatusCode);

            await using (var db = database.CreateContext())
            {
                var owner = await db.Owners.SingleAsync(Ct);
                Assert.Null(owner.OidcIssuer);
                Assert.Null(owner.OidcSubject);
                Assert.Equal(1, await db.OwnerExternalIdentities.CountAsync(Ct));
                var only = await db.OwnerExternalIdentities.SingleAsync(Ct);
                Assert.Equal(dbBindingId, only.Id);
                Assert.Equal(ExternalAuthConstants.OriginDatabase, only.OriginKind);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task OriginAwareIssuerOwnershipBlocksUpdateStartCompleteAndLegacyDeviceExpiry()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var idp = await LoopbackOidcProvider.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a3-r2b2-");
        try
        {
            var normalizedIssuer = ExternalAuthConstants.NormalizeIssuer(idp.Issuer);
            var dbProviderId = Guid.NewGuid();
            var legacyDeviceId = Guid.NewGuid();
            var legacyIdentityId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            // Phase 1: PersonalLocal with an existing OriginHostManaged binding for idp.Issuer
            // and a disabled DB provider + verified legacy-env device login request on the same issuer.
            await using (var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName))
            {
                await live.BootstrapAsync();
                await using (var db = database.CreateContext())
                {
                    db.ExternalAuthProviders.Add(new ExternalAuthProvider
                    {
                        Id = dbProviderId,
                        Slug = "dup-issuer",
                        Kind = ExternalAuthConstants.KindOidc,
                        DisplayName = "Dup Issuer",
                        Enabled = false,
                        Authority = idp.Issuer,
                        NormalizedIssuer = normalizedIssuer,
                        ClientId = LoopbackOidcProvider.ClientId,
                        Scopes = "openid profile email",
                        AllowedOwnerSubject = "sub-db",
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                    db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                    {
                        Id = legacyIdentityId,
                        OwnerId = LocalOwner.OwnerId,
                        ProviderId = null,
                        OriginKind = ExternalAuthConstants.OriginHostManaged,
                        ProviderKind = ExternalAuthConstants.KindOidc,
                        Issuer = normalizedIssuer,
                        Subject = "sub-host",
                        BoundAt = now
                    });
                    db.DeviceLoginRequests.Add(new DeviceLoginRequest
                    {
                        Id = legacyDeviceId,
                        HandleHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        ClientId = "cairn-cli",
                        DeviceName = "legacy-dev",
                        CodeChallenge = new string('A', 43),
                        ClientState = new string('B', 32),
                        RedirectMode = ExternalAuthConstants.RedirectModeManualCode,
                        Status = ExternalAuthConstants.DeviceStatusVerified,
                        VerifiedProviderId = null,
                        VerifiedExternalIdentityId = legacyIdentityId,
                        VerifiedIssuer = normalizedIssuer,
                        VerifiedProviderSlug = ExternalAuthConstants.LegacyEnvSlug,
                        VerifiedIdentitySummary = "OIDC · host",
                        VerifiedBrowserTokenHash = PairingCodes.Hash(PairingCodes.NewSecret()),
                        CreatedAt = now,
                        ExpiresAt = now.AddMinutes(5)
                    });
                    await db.SaveChangesAsync(Ct);
                }

                // UpdateProviderAsync rejects when OriginHostManaged binding owns the issuer
                using (var upd = await SendAsync(live, HttpMethod.Put, $"/v1/auth/external-settings/providers/{dbProviderId}", new
                {
                    version = 1, displayName = "Dup Issuer", clientId = LoopbackOidcProvider.ClientId,
                    allowedOwnerSubject = "sub-db", enabled = true
                }))
                {
                    var err = await LiveCairn.ReadJsonAsync(upd, HttpStatusCode.Conflict);
                    Assert.Equal("issuer_conflict", err.GetProperty("error").GetString());
                }

                // StartBindAsync rejects when OriginHostManaged binding owns the issuer
                using (var bindStart = await SendAsync(live, HttpMethod.Post, $"/v1/auth/external-settings/providers/{dbProviderId}/bind/start"))
                {
                    var err = await LiveCairn.ReadJsonAsync(bindStart, HttpStatusCode.Conflict);
                    Assert.Equal("issuer_conflict", err.GetProperty("error").GetString());
                }

                // DeleteProviderAsync (DB) must NOT expire the legacy-env device login request
                using (var del = await SendAsync(live, HttpMethod.Delete, $"/v1/auth/external-settings/providers/{dbProviderId}?version=1&deleteBinding=false"))
                    Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

                await using (var db = database.CreateContext())
                {
                    var row = await db.DeviceLoginRequests.SingleAsync(r => r.Id == legacyDeviceId, Ct);
                    Assert.Equal(ExternalAuthConstants.DeviceStatusVerified, row.Status);
                }
            }

            // Phase 2: CompleteBindAsync rejects claiming a colliding active host_managed issuer
            // even BEFORE any OriginHostManaged binding row exists.
            var collidingProviderId = Guid.NewGuid();
            var rawBindToken = PairingCodes.NewSecret();
            await using (var liveOidc = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, configure: start =>
            {
                start.Environment["CAIRN_AUTH_MODE"] = "PersonalOidc";
                start.Environment["Auth__Oidc__Authority"] = idp.Issuer;
                start.Environment["Auth__Oidc__ClientId"] = LoopbackOidcProvider.ClientId;
                start.Environment["Auth__Oidc__OwnerSubject"] = "cairn-owner";
                start.Environment["Auth__Oidc__Scopes"] = "openid profile email";
                start.Environment["Auth__Oidc__AllowLocalLoopbackWithoutLogin"] = "true";
            }))
            {
                await liveOidc.BootstrapAsync();
                var sessionsJson = await liveOidc.JsonAsync(HttpMethod.Get, "/v1/auth/web-sessions", HttpStatusCode.OK);
                var sessionId = sessionsJson.EnumerateArray().Single(s => s.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();
                await using (var db = database.CreateContext())
                {
                    // Remove host_managed binding so CompleteBindAsync hits the active HostManaged provider guard.
                    await db.OwnerExternalIdentities.Where(b => b.Id == legacyIdentityId).ExecuteDeleteAsync(Ct);
                    var owner = await db.Owners.SingleAsync(Ct);
                    db.ExternalAuthProviders.Add(new ExternalAuthProvider
                    {
                        Id = collidingProviderId,
                        Slug = "collide-complete",
                        Kind = ExternalAuthConstants.KindOidc,
                        DisplayName = "Collide",
                        Enabled = false,
                        Authority = idp.Issuer,
                        NormalizedIssuer = normalizedIssuer,
                        ClientId = LoopbackOidcProvider.ClientId,
                        Scopes = "openid profile email",
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                    db.PendingExternalBinds.Add(new PendingExternalBind
                    {
                        Id = Guid.NewGuid(),
                        TokenHash = PairingCodes.Hash(rawBindToken),
                        BindSessionId = sessionId,
                        BindAuthVersion = owner.AuthVersion,
                        ProviderId = collidingProviderId,
                        ProviderVersion = 1,
                        ProviderKind = ExternalAuthConstants.KindOidc,
                        Issuer = normalizedIssuer,
                        Subject = "sub-db",
                        CreatedAt = now,
                        ExpiresAt = now.AddMinutes(2)
                    });
                    await db.SaveChangesAsync(Ct);
                }

                using var completeReq = liveOidc.Request(HttpMethod.Post, "/v1/auth/external-settings/bind/complete");
                completeReq.Headers.Add("Cookie", $"{OidcTransactionCookie.BindCookieName}={rawBindToken}");
                using var completeResp = await liveOidc.Client.SendAsync(completeReq, Ct);
                var err = await LiveCairn.ReadJsonAsync(completeResp, HttpStatusCode.Conflict);
                Assert.Equal("issuer_conflict", err.GetProperty("error").GetString());
            }

            // Phase 3 (R3-B2): PersonalLocal with a retained OriginHostManaged binding differing ONLY by trailing slash
            // must still block CompleteBindAsync with 409 issuer_conflict and create no database binding row.
            var slashProviderId = Guid.NewGuid();
            var slashBindToken = PairingCodes.NewSecret();
            var slashBase = "https://idp-slash.example.test";
            await using (var liveLocal = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName))
            {
                await liveLocal.BootstrapAsync();
                var sessionsJson = await liveLocal.JsonAsync(HttpMethod.Get, "/v1/auth/web-sessions", HttpStatusCode.OK);
                var sessionId = sessionsJson.EnumerateArray().Single(s => s.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();
                await using (var db = database.CreateContext())
                {
                    var owner = await db.Owners.SingleAsync(Ct);
                    db.OwnerExternalIdentities.Add(new OwnerExternalIdentity
                    {
                        Id = Guid.NewGuid(),
                        OwnerId = LocalOwner.OwnerId,
                        ProviderId = null,
                        OriginKind = ExternalAuthConstants.OriginHostManaged,
                        ProviderKind = ExternalAuthConstants.KindOidc,
                        Issuer = slashBase + "/",
                        Subject = "sub-host-slash",
                        BoundAt = now
                    });
                    db.ExternalAuthProviders.Add(new ExternalAuthProvider
                    {
                        Id = slashProviderId,
                        Slug = "slash-complete",
                        Kind = ExternalAuthConstants.KindOidc,
                        DisplayName = "Slash",
                        Enabled = false,
                        Authority = slashBase,
                        NormalizedIssuer = slashBase,
                        ClientId = "slash-cid",
                        Scopes = "openid profile email",
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                    db.PendingExternalBinds.Add(new PendingExternalBind
                    {
                        Id = Guid.NewGuid(),
                        TokenHash = PairingCodes.Hash(slashBindToken),
                        BindSessionId = sessionId,
                        BindAuthVersion = owner.AuthVersion,
                        ProviderId = slashProviderId,
                        ProviderVersion = 1,
                        ProviderKind = ExternalAuthConstants.KindOidc,
                        Issuer = slashBase,
                        Subject = "sub-db-slash",
                        CreatedAt = now,
                        ExpiresAt = now.AddMinutes(2)
                    });
                    await db.SaveChangesAsync(Ct);
                }

                using var slashReq = liveLocal.Request(HttpMethod.Post, "/v1/auth/external-settings/bind/complete");
                slashReq.Headers.Add("Cookie", $"{OidcTransactionCookie.BindCookieName}={slashBindToken}");
                using var slashResp = await liveLocal.Client.SendAsync(slashReq, Ct);
                var err = await LiveCairn.ReadJsonAsync(slashResp, HttpStatusCode.Conflict);
                Assert.Equal("issuer_conflict", err.GetProperty("error").GetString());

                await using (var db = database.CreateContext())
                {
                    Assert.False(await db.OwnerExternalIdentities.AnyAsync(
                        b => b.OriginKind == ExternalAuthConstants.OriginDatabase && b.Issuer == slashBase, Ct));
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Cairn.Server.Identity;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cairn.Server.Tests;

public sealed class ExternalAuthFoundationA1Tests(SharedPostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SchemaConstraintsEnforceSlugNullPortAndStatusInvariants()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a1-schema-");
        try
        {
            await using (var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName)) { }

            await using var conn = new NpgsqlConnection(database.ConnectionString);
            await conn.OpenAsync(Ct);

            // external_auth_settings singleton
            await AssertCheckViolationAsync(conn,
                """INSERT INTO external_auth_settings ("Id", "AllowLocalLoopbackWithoutLogin", "UpdatedAt") VALUES (2, false, NOW())""");

            // external_auth_providers slug regex & constraints
            await AssertCheckViolationAsync(conn, InsertProviderSql("bad-", "oidc", null, "https://idp1.example.test", "https://idp1.example.test"));
            await AssertCheckViolationAsync(conn, InsertProviderSql("-bad", "oidc", null, "https://idp2.example.test", "https://idp2.example.test"));
            await AssertCheckViolationAsync(conn, InsertProviderSql("Bad", "oidc", null, "https://idp3.example.test", "https://idp3.example.test"));
            await AssertCheckViolationAsync(conn, InsertProviderSql("not-google", "google", null, "https://accounts.google.com", "https://accounts.google.com"));
            await AssertCheckViolationAsync(conn, InsertProviderSql("github", "github", null, "https://github.com", "https://github.com"));
            await AssertCheckViolationAsync(conn, InsertProviderSql("my-oidc", "oidc", "github_app", "https://idp4.example.test", "https://idp4.example.test"));
            await AssertCheckViolationAsync(conn, InsertProviderSql("my-oidc2", "oidc", null, "", "https://idp5.example.test"));

            // Valid single-char slug & github app
            await ExecuteAsync(conn, InsertProviderSql("a", "oidc", null, "https://idp-a.example.test", "https://idp-a.example.test"));
            await ExecuteAsync(conn, InsertProviderSql("github", "github", "github_app", "https://github.com", "https://github.com"));

            // owner_external_identities singleton & origin check
            await AssertCheckViolationAsync(conn, $"""
                INSERT INTO owner_external_identities ("Id", "OwnerId", "OriginKind", "ProviderKind", "Issuer", "Subject", "BoundAt")
                VALUES ('{Guid.NewGuid():D}', '{Guid.NewGuid():D}', 'database', 'oidc', 'https://other.example.test', 'sub-1', NOW())
                """);
            await AssertCheckViolationAsync(conn, $"""
                INSERT INTO owner_external_identities ("Id", "OwnerId", "OriginKind", "ProviderKind", "Issuer", "Subject", "BoundAt")
                VALUES ('{Guid.NewGuid():D}', '{LocalOwner.OwnerId:D}', 'invalid', 'oidc', 'https://other2.example.test', 'sub-1', NOW())
                """);

            // device_login_requests NULL loopback port penetration guard
            var challenge = new string('A', 43);
            var state = new string('B', 32);
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "loopback", null, "pending", challenge, state));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", 12345, "pending", challenge, state));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "loopback", 80, "pending", challenge, state));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "loopback", 70000, "pending", challenge, state));
            // CodeChallenge / ClientState regex
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "pending", "short", state));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "pending", challenge, "short"));
            // Status invariants (including R1-M1 VerifiedExternalIdentityId/VerifiedIssuer/DeniedAt)
            var sampleIdentityId = Guid.NewGuid();
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "verified", challenge, state));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "approved", challenge, state,
                verifiedSlug: "google", verifiedSummary: "Google · a@gmail.com", verifiedBrowserHash: new string('1', 64),
                verifiedIdentityId: sampleIdentityId, verifiedIssuer: "https://accounts.google.com"));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "consumed", challenge, state,
                verifiedSlug: "google", verifiedSummary: "Google · a@gmail.com", verifiedBrowserHash: new string('1', 64),
                verifiedIdentityId: sampleIdentityId, verifiedIssuer: "https://accounts.google.com",
                approvedAuthVersion: 1, exchangeCodeHash: new string('2', 64), consumedNow: true));
            await AssertCheckViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "denied", challenge, state));

            // Valid pending & denied rows (multiple NULL ExchangeCodeHash allowed)
            await ExecuteAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "pending", challenge, state));
            await ExecuteAsync(conn, InsertDeviceSql(Guid.NewGuid(), "loopback", 45678, "pending", challenge, state));
            await ExecuteAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "denied", challenge, state, deniedNow: true));

            // Duplicate non-NULL ExchangeCodeHash rejected by partial unique index
            var dupCode = new string('c', 64);
            await ExecuteAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "approved", challenge, state,
                verifiedSlug: "google", verifiedSummary: "Google · a@gmail.com", verifiedBrowserHash: new string('1', 64),
                verifiedIdentityId: sampleIdentityId, verifiedIssuer: "https://accounts.google.com",
                approvedAuthVersion: 1, exchangeCodeHash: dupCode, codeExpiresNow: true));
            await AssertUniqueViolationAsync(conn, InsertDeviceSql(Guid.NewGuid(), "manual_code", null, "approved", challenge, state,
                verifiedSlug: "google", verifiedSummary: "Google · a@gmail.com", verifiedBrowserHash: new string('1', 64),
                verifiedIdentityId: sampleIdentityId, verifiedIssuer: "https://accounts.google.com",
                approvedAuthVersion: 1, exchangeCodeHash: dupCode, codeExpiresNow: true));

            // Verify pending_external_binds expires index exists
            await using var idxCmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_indexes WHERE tablename = 'pending_external_binds' AND indexname = 'IX_pending_external_binds_ExpiresAt'", conn);
            Assert.Equal(1L, await idxCmd.ExecuteScalarAsync(Ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BackfillIsIdempotentAcrossRestartAndPreservesLegacyColumns()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a1-backfill-");
        try
        {
            await using (var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName)) { }

            await using (var db = database.CreateContext())
            {
                var owner = await db.Owners.SingleAsync(Ct);
                owner.OidcIssuer = ExternalAuthConstants.GoogleAuthority;
                owner.OidcSubject = "google-sub-12345";
                await db.SaveChangesAsync(Ct);
            }

            // First restart triggers idempotent backfill
            await using (var live1 = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName)) { }
            // Second restart must remain idempotent
            await using (var live2 = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName)) { }

            await using (var db = database.CreateContext())
            {
                var owner = await db.Owners.SingleAsync(Ct);
                Assert.Equal(ExternalAuthConstants.GoogleAuthority, owner.OidcIssuer);
                Assert.Equal("google-sub-12345", owner.OidcSubject);

                var identity = await db.OwnerExternalIdentities.SingleAsync(Ct);
                Assert.Equal(ExternalAuthConstants.LegacyBackfillIdentityId, identity.Id);
                Assert.Equal(ExternalAuthConstants.OriginHostManaged, identity.OriginKind);
                Assert.Equal(ExternalAuthConstants.KindGoogle, identity.ProviderKind);
                Assert.Equal(ExternalAuthConstants.GoogleAuthority, identity.Issuer);
                Assert.Equal("google-sub-12345", identity.Subject);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void SecretProtectorDegradesGracefullyWhenKeyRingChanges()
    {
        var dirA = Directory.CreateTempSubdirectory("cairn-a1-key-a-");
        var dirB = Directory.CreateTempSubdirectory("cairn-a1-key-b-");
        try
        {
            var providerA = DataProtectionProvider.Create(dirA, opts => opts.SetApplicationName("Cairn.Server"));
            var providerB = DataProtectionProvider.Create(dirB, opts => opts.SetApplicationName("Cairn.Server"));
            var protectorA = new ExternalAuthSecretProtector(providerA, NullLogger<ExternalAuthSecretProtector>.Instance);
            var protectorB = new ExternalAuthSecretProtector(providerB, NullLogger<ExternalAuthSecretProtector>.Instance);

            var id = Guid.NewGuid();
            var cipher = protectorA.Protect(id, "super-secret-value");
            Assert.DoesNotContain("super-secret-value", cipher, StringComparison.Ordinal);

            var ok = protectorA.TryUnprotect(id, cipher);
            Assert.Equal(SecretStatus.Ok, ok.Status);
            Assert.Equal("super-secret-value", ok.Value);

            var wrongKey = protectorB.TryUnprotect(id, cipher);
            Assert.Equal(SecretStatus.NeedsReentry, wrongKey.Status);
            Assert.Null(wrongKey.Value);

            var missing = protectorA.TryUnprotect(id, null);
            Assert.Equal(SecretStatus.Missing, missing.Status);

            var corrupted = protectorA.TryUnprotect(id, "not-valid-ciphertext");
            Assert.Equal(SecretStatus.NeedsReentry, corrupted.Status);
        }
        finally
        {
            dirA.Delete(recursive: true);
            dirB.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CorruptedProviderSecretDoesNotBlockStartupOrFallbackToAutoLoopback()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a1-sticky-");
        try
        {
            await using (var init = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName)) { }

            await using (var db = database.CreateContext())
            {
                db.ExternalAuthProviders.Add(new ExternalAuthProvider
                {
                    Id = Guid.NewGuid(),
                    Slug = "google",
                    Kind = ExternalAuthConstants.KindGoogle,
                    DisplayName = "Google",
                    Enabled = true,
                    Authority = ExternalAuthConstants.GoogleAuthority,
                    NormalizedIssuer = ExternalAuthConstants.GoogleAuthority,
                    ClientId = "google-client-id",
                    ClientSecretProtected = "invalid-ciphertext-from-lost-keyring",
                    Scopes = ExternalAuthConstants.DefaultGoogleScopes,
                    AllowedOwnerEmail = "owner@gmail.com",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(Ct);
            }

            // Must start cleanly WITHOUT falling back to PersonalLocal auto-loopback.
            await using (var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName))
            {
                var config = await live.JsonAsync(HttpMethod.Get, "/v1/auth/config", HttpStatusCode.OK);
                Assert.True(config.GetProperty("externalAuthConfigured").GetBoolean());
                Assert.True(config.GetProperty("externalAuthEnabled").GetBoolean());
                Assert.False(config.GetProperty("autoLoopbackBootstrap").GetBoolean());
                Assert.False(config.GetProperty("loopbackBootstrap").GetBoolean());
                Assert.False(config.GetProperty("deviceBrowserLoginEnabled").GetBoolean());
                Assert.Equal(0, config.GetProperty("providers").GetArrayLength());

                using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
                req.Headers.Add("Sec-Fetch-Site", "same-origin");
                using var resp = await live.Client.SendAsync(req, Ct);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // Emergency kill switch CAIRN_DISABLE_DB_EXTERNAL_AUTH=true restores loopback access.
            await using (var rescue = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                configure: start => start.Environment["CAIRN_DISABLE_DB_EXTERNAL_AUTH"] = "true"))
            {
                var config = await rescue.JsonAsync(HttpMethod.Get, "/v1/auth/config", HttpStatusCode.OK);
                Assert.False(config.GetProperty("externalAuthConfigured").GetBoolean());
                Assert.True(config.GetProperty("autoLoopbackBootstrap").GetBoolean());
                Assert.True(config.GetProperty("loopbackBootstrap").GetBoolean());
                await rescue.BootstrapAsync();
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task OutboundPoolsEnforceSsrfIpv4MappedAndProxyAllowlist()
    {
        var defaultOpts = new ExternalAuthOutboundOptions(null, ProxyAllowCustomOidc: false, AllowPrivateOidcHosts: false);
        var proxyOpts = new ExternalAuthOutboundOptions(new Uri("http://127.0.0.1:7890"), ProxyAllowCustomOidc: false, AllowPrivateOidcHosts: false);
        var proxyCustomOpts = new ExternalAuthOutboundOptions(new Uri("http://127.0.0.1:7890"), ProxyAllowCustomOidc: true, AllowPrivateOidcHosts: false);

        // Pool selection (allowLoopback must be explicitly true for LoopbackPool)
        Assert.Equal(ExternalAuthHttpClient.LoopbackPool, ExternalAuthHttpClient.SelectPool(new Uri("http://127.0.0.1:18080/"), proxyCustomOpts, allowLoopback: true));
        Assert.Equal(ExternalAuthHttpClient.LoopbackPool, ExternalAuthHttpClient.SelectPool(new Uri("http://localhost:18080/"), proxyCustomOpts, allowLoopback: true));
        Assert.Equal(ExternalAuthHttpClient.PrivatePool, ExternalAuthHttpClient.SelectPool(new Uri("http://127.0.0.1:18080/"), proxyCustomOpts, allowLoopback: false));
        Assert.Equal(ExternalAuthHttpClient.PrivatePool, ExternalAuthHttpClient.SelectPool(new Uri("http://localhost:18080/"), proxyCustomOpts, allowLoopback: false));
        Assert.Equal(ExternalAuthHttpClient.PublicPool, ExternalAuthHttpClient.SelectPool(new Uri("https://accounts.google.com/"), proxyOpts));
        Assert.Equal(ExternalAuthHttpClient.PublicPool, ExternalAuthHttpClient.SelectPool(new Uri("https://api.github.com/user"), proxyOpts));
        Assert.Equal(ExternalAuthHttpClient.PrivatePool, ExternalAuthHttpClient.SelectPool(new Uri("https://custom.example.com/"), proxyOpts));
        Assert.Equal(ExternalAuthHttpClient.PublicPool, ExternalAuthHttpClient.SelectPool(new Uri("https://custom.example.com/"), proxyCustomOpts));

        // PublicPoolPolicyHandler rejects custom OIDC host through proxy when flag is false, and rejects all outbound loopback hosts even when true
        using (var invoker = new HttpMessageInvoker(new ExternalAuthHttpClient.PublicPoolPolicyHandler(proxyOpts)
        {
            InnerHandler = new StubOkHandler()
        }))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://custom.example.com/.well-known/openid-configuration"), Ct));
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://accounts.google.com/"), Ct));
            using var allowed = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/meta"), Ct);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
        using (var customInvoker = new HttpMessageInvoker(new ExternalAuthHttpClient.PublicPoolPolicyHandler(proxyCustomOpts)
        {
            InnerHandler = new StubOkHandler()
        }))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                customInvoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://127.0.0.2/auth"), Ct));
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                customInvoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://[::ffff:127.0.0.2]/token"), Ct));
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                customInvoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://localhost/token"), Ct));
        }
        Assert.True(ExternalAuthHttpClient.IsOutboundLoopbackHost("127.0.0.2"));
        Assert.True(ExternalAuthHttpClient.IsOutboundLoopbackHost("[::ffff:127.0.0.2]"));
        Assert.True(ExternalAuthHttpClient.IsOutboundLoopbackHost("[::1]"));
        Assert.True(ExternalAuthHttpClient.IsOutboundLoopbackHost("LOCALHOST"));
        Assert.False(ExternalAuthHttpClient.IsOutboundLoopbackHost("93.184.216.34"));

        // PrivatePoolHttpsOnlyHandler rejects plain HTTP requests (defense-in-depth R1-M3)
        using (var privateInvoker = new HttpMessageInvoker(new ExternalAuthHttpClient.PrivatePoolHttpsOnlyHandler
        {
            InnerHandler = new StubOkHandler()
        }))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                privateInvoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://10.0.0.5/.well-known/openid-configuration"), Ct));
            using var allowedHttps = await privateInvoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://10.0.0.5/.well-known/openid-configuration"), Ct);
            Assert.Equal(HttpStatusCode.OK, allowedHttps.StatusCode);
        }

        // IPv4-mapped IPv6 and metadata/link-local/unspecified/multicast/full 127.0.0.0/8 loopback blocking
        var alwaysBlocked = new[]
        {
            "169.254.169.254", "::ffff:169.254.169.254", "fe80::1",
            "0.0.0.0", "::", "224.0.0.1", "ff02::1",
            "127.0.0.1", "127.0.0.2", "::ffff:127.0.0.1", "::ffff:127.0.0.2", "::1"
        };
        foreach (var raw in alwaysBlocked)
        {
            var ip = IPAddress.Parse(raw);
            Assert.False(ExternalAuthHttpClient.IsAddressAllowed(ip, ExternalAuthHttpClient.PoolKind.PublicDirect, allowPrivateHosts: true), raw);
            Assert.False(ExternalAuthHttpClient.IsAddressAllowed(ip, ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: true), raw);
        }

        // Private hosts respect AllowPrivateOidcHosts only in Private pool
        var privateHosts = new[] { "10.0.0.5", "::ffff:10.0.0.5", "172.16.0.5", "192.168.1.5", "100.64.0.5", "fd00::1" };
        foreach (var raw in privateHosts)
        {
            var ip = IPAddress.Parse(raw);
            Assert.False(ExternalAuthHttpClient.IsAddressAllowed(ip, ExternalAuthHttpClient.PoolKind.PublicDirect, allowPrivateHosts: true), raw);
            Assert.False(ExternalAuthHttpClient.IsAddressAllowed(ip, ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: false), raw);
            Assert.True(ExternalAuthHttpClient.IsAddressAllowed(ip, ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: true), raw);
        }

        // Loopback pool only permits loopback
        Assert.True(ExternalAuthHttpClient.IsAddressAllowed(IPAddress.Loopback, ExternalAuthHttpClient.PoolKind.Loopback, false));
        Assert.True(ExternalAuthHttpClient.IsAddressAllowed(IPAddress.Parse("::ffff:127.0.0.1"), ExternalAuthHttpClient.PoolKind.Loopback, false));
        Assert.False(ExternalAuthHttpClient.IsAddressAllowed(IPAddress.Parse("10.0.0.1"), ExternalAuthHttpClient.PoolKind.Loopback, true));
        Assert.False(ExternalAuthHttpClient.IsAddressAllowed(IPAddress.Parse("93.184.216.34"), ExternalAuthHttpClient.PoolKind.Loopback, true));

        // Public IP allowed in PublicDirect and Private
        Assert.True(ExternalAuthHttpClient.IsAddressAllowed(IPAddress.Parse("93.184.216.34"), ExternalAuthHttpClient.PoolKind.PublicDirect, false));
        Assert.True(ExternalAuthHttpClient.IsAddressAllowed(IPAddress.Parse("93.184.216.34"), ExternalAuthHttpClient.PoolKind.Private, false));

        // Mixed DNS (one public + one metadata/private/127.0.0.2 loopback) must be rejected as a whole
        Assert.Throws<HttpRequestException>(() => ExternalAuthHttpClient.ValidateAddresses(
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("127.0.0.2")],
            ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: true));
        Assert.Throws<HttpRequestException>(() => ExternalAuthHttpClient.ValidateAddresses(
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("::ffff:127.0.0.2")],
            ExternalAuthHttpClient.PoolKind.PublicDirect, allowPrivateHosts: true));
        Assert.Throws<HttpRequestException>(() => ExternalAuthHttpClient.ValidateAddresses(
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("::ffff:169.254.169.254")],
            ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: true));
        Assert.Throws<HttpRequestException>(() => ExternalAuthHttpClient.ValidateAddresses(
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.1")],
            ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: false));
        Assert.Throws<HttpRequestException>(() => ExternalAuthHttpClient.ValidateAddresses(
            [], ExternalAuthHttpClient.PoolKind.Private, allowPrivateHosts: true));
    }

    [Theory]
    [InlineData("ftp://proxy.example.test:18080")]
    [InlineData("http://proxy.example.test:18080\n")]
    [InlineData("not-a-url")]
    [InlineData("http://proxy.example.test:18080#frag")]
    public void InvalidOutboundProxyFailsFast(string rawProxy)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CAIRN_AUTH_OUTBOUND_PROXY"] = rawProxy })
            .Build();
        Assert.Throws<InvalidOperationException>(() => ExternalAuthOutboundOptions.Read(config));
    }

    [Fact]
    public async Task DisplayOrderZeroPersistsAndDiagnosticSanitizerMatchesHandleBoundary()
    {
        // A-N6: "handler" is not sensitive, exact "handle" and "device_handle" are.
        Assert.False(Cairn.Server.Diagnostics.DiagnosticSanitizer.IsSensitiveKey("handler"));
        Assert.True(Cairn.Server.Diagnostics.DiagnosticSanitizer.IsSensitiveKey("handle"));
        Assert.True(Cairn.Server.Diagnostics.DiagnosticSanitizer.IsSensitiveKey("device_handle"));

        // A-N2: DisplayOrder = 0 must persist as 0 instead of DB default 100.
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync(Ct);
        var provider = new ExternalAuthProvider
        {
            Id = Guid.NewGuid(),
            Slug = "order-zero",
            Kind = ExternalAuthConstants.KindOidc,
            DisplayName = "Order Zero",
            Authority = "https://zero.example.test",
            NormalizedIssuer = "https://zero.example.test",
            ClientId = "cid",
            Scopes = "openid",
            DisplayOrder = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ExternalAuthProviders.Add(provider);
        await db.SaveChangesAsync(Ct);

        await using var verifyDb = database.CreateContext();
        var reloaded = await verifyDb.ExternalAuthProviders.SingleAsync(p => p.Id == provider.Id, Ct);
        Assert.Equal(0, reloaded.DisplayOrder);
    }

    [Fact]
    public async Task DisableDbExternalAuthRejectsManagementMutationsWith409()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("cairn-a1-disable-db-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, configure: start =>
            {
                start.Environment["CAIRN_DISABLE_DB_EXTERNAL_AUTH"] = "true";
            });
            await live.BootstrapAsync();
            using var createReq = live.Request(HttpMethod.Post, "/v1/auth/external-settings/providers");
            createReq.Content = System.Net.Http.Json.JsonContent.Create(new
            {
                kind = "oidc", slug = "blocked-idp", displayName = "Blocked", authority = "https://blocked.example.test",
                clientId = "cid", scopes = "openid", enabled = false
            });
            using var createResp = await live.Client.SendAsync(createReq, Ct);
            Assert.Equal(HttpStatusCode.Conflict, createResp.StatusCode);
            var err = await LiveCairn.ReadJsonAsync(createResp, HttpStatusCode.Conflict);
            Assert.Equal("db_external_auth_disabled", err.GetProperty("error").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task InvalidOutboundProxyBlocksServerBeforeOpeningStorage()
    {
        var directory = Directory.CreateTempSubdirectory("cairn-a1-proxy-fail-");
        var data = Path.Combine(directory.FullName, "unused");
        try
        {
            var start = LiveCairn.CreateStart("Host=127.0.0.1;Port=1", data, SharedPostgresFixture.FreePort(), "PersonalLocal");
            start.Environment["CAIRN_AUTH_OUTBOUND_PROXY"] = "ftp://bad.proxy:18080";
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync(Ct);
            try { await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct); }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("CAIRN_AUTH_OUTBOUND_PROXY", await error);
            Assert.False(Directory.Exists(data));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class StubOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private static string InsertProviderSql(string slug, string kind, string? appType, string authority, string normalizedIssuer) =>
        $"""
        INSERT INTO external_auth_providers (
            "Id", "Slug", "Kind", "GitHubAppType", "DisplayName", "Enabled",
            "Authority", "NormalizedIssuer", "ClientId", "Scopes",
            "GoogleSelectAccount", "GitHubSelectAccount", "DisplayOrder", "Version", "CreatedAt", "UpdatedAt")
        VALUES (
            '{Guid.NewGuid():D}', '{slug}', '{kind}', {(appType is null ? "NULL" : $"'{appType}'")}, 'Test', false,
            '{authority}', '{normalizedIssuer}', 'cid', 'openid',
            true, false, 100, 1, NOW(), NOW())
        """;

    private static string InsertDeviceSql(
        Guid id, string redirectMode, int? port, string status, string challenge, string state,
        string? verifiedSlug = null, string? verifiedSummary = null, string? verifiedBrowserHash = null,
        Guid? verifiedIdentityId = null, string? verifiedIssuer = null,
        long? approvedAuthVersion = null, string? exchangeCodeHash = null,
        bool codeExpiresNow = false, bool consumedNow = false, bool deniedNow = false) =>
        $"""
        INSERT INTO device_login_requests (
            "Id", "HandleHash", "ClientId", "DeviceName", "CodeChallenge", "ClientState",
            "RedirectMode", "LoopbackPort", "Status", "Version",
            "VerifiedProviderSlug", "VerifiedIdentitySummary", "VerifiedBrowserTokenHash",
            "VerifiedExternalIdentityId", "VerifiedIssuer",
            "ApprovedAuthVersion", "ExchangeCodeHash", "CreatedAt", "ExpiresAt", "CodeExpiresAt", "ConsumedAt", "DeniedAt")
        VALUES (
            '{id:D}', '{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}', 'cairn-cli', 'test',
            '{challenge}', '{state}', '{redirectMode}', {(port is null ? "NULL" : port.Value.ToString())},
            '{status}', 1,
            {(verifiedSlug is null ? "NULL" : $"'{verifiedSlug}'")},
            {(verifiedSummary is null ? "NULL" : $"'{verifiedSummary}'")},
            {(verifiedBrowserHash is null ? "NULL" : $"'{verifiedBrowserHash}'")},
            {(verifiedIdentityId is null ? "NULL" : $"'{verifiedIdentityId:D}'")},
            {(verifiedIssuer is null ? "NULL" : $"'{verifiedIssuer}'")},
            {(approvedAuthVersion is null ? "NULL" : approvedAuthVersion.Value.ToString())},
            {(exchangeCodeHash is null ? "NULL" : $"'{exchangeCodeHash}'")},
            NOW(), NOW() + interval '10 minutes',
            {(codeExpiresNow ? "NOW() + interval '60 seconds'" : "NULL")},
            {(consumedNow ? "NOW()" : "NULL")},
            {(deniedNow ? "NOW()" : "NULL")})
        """;

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private static async Task AssertCheckViolationAsync(NpgsqlConnection conn, string sql)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(conn, sql));
        Assert.Equal("23514", ex.SqlState);
    }

    private static async Task AssertUniqueViolationAsync(NpgsqlConnection conn, string sql)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(conn, sql));
        Assert.Equal("23505", ex.SqlState);
    }
}

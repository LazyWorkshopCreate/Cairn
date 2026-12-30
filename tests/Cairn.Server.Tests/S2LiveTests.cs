using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Cairn.Server.Indexing;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Cairn.Server.Tests;

public sealed partial class S2LiveTests(SharedPostgresFixture postgres)
{
    [Fact]
    public async Task ProxyAndBrowserPairingAndIndependentRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-proxy-");
        try
        {
            const string origin = "https://cairn.example.test";
            var proxyPort = SharedPostgresFixture.FreePort();
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, allowLanHttp: false, configure: start =>
            {
                start.Environment["CAIRN_PUBLIC_BASE_URL"] = origin;
                start.Environment["CAIRN_KNOWN_PROXIES"] = "127.0.0.1";
                start.Environment["CAIRN_PROXY_PORT"] = proxyPort.ToString();
            });
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}")
            };
            var jar = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var unpaired = await Send(HttpMethod.Get, "/v1/workspaces"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
                Assert.Equal("max-age=31536000", unpaired.Headers.GetValues("Strict-Transport-Security").Single());
            }
            using (var omitted = await Send(HttpMethod.Get, "/v1/auth/bootstrap", fetchSite: "same-origin",
                forwarded: false, host: $"localhost:{proxyPort}"))
                Assert.Equal(HttpStatusCode.Unauthorized, omitted.StatusCode);

            var web = await CommandAsync(database.ConnectionString, directory.FullName, "pair", "web", "--url", origin);
            var webCode = web.GetProperty("code").GetString()!;
            Assert.Equal(origin + "/pair-web#k=" + webCode, web.GetProperty("link").GetString());
            using (var head = await Send(HttpMethod.Head, "/pair-web"))
                Assert.True(head.Headers.CacheControl?.NoStore);
            using var confirmation = await Send(HttpMethod.Get, "/pair-web");
            Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
            Assert.Equal("no-referrer", confirmation.Headers.GetValues("Referrer-Policy").Single());
            var pairHtml = await confirmation.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain(webCode, pairHtml);
            Assert.Contains("aria-label=\"Cairn\"", pairHtml);
            Assert.Contains("href=\"/favicon.svg\"", pairHtml);
            Assert.Contains("<style nonce=\"", pairHtml);
            var pairCsp = confirmation.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("style-src 'nonce-", pairCsp);
            Assert.Contains("script-src 'nonce-", pairCsp);
            Assert.Contains("img-src 'self'", pairCsp);
            Assert.Contains("frame-ancestors 'none'", pairCsp);
            Assert.DoesNotContain("'unsafe-inline'", pairCsp);
            var csrf = StoreCookies(confirmation, "cairn_csrf");
            using (var unconfirmed = await Send(HttpMethod.Post, "/v1/auth/pairing-codes/redeem-web",
                JsonContent.Create(new { code = webCode }), csrf, fetchSite: null))
                Assert.Equal(HttpStatusCode.Forbidden, unconfirmed.StatusCode);
            using var paired = await Send(HttpMethod.Post, "/v1/auth/pairing-codes/redeem-web",
                JsonContent.Create(new { code = webCode }), csrf, "same-origin");
            Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
            StoreCookies(paired, "cairn_session");
            csrf = jar["cairn_csrf"];
            var previousRefresh = jar["cairn_refresh"];
            using var refreshed = await Send(HttpMethod.Post, "/v1/auth/refresh", csrf: csrf, fetchSite: "same-origin");
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
            StoreCookies(refreshed, "cairn_session");
            Assert.NotEqual(previousRefresh, jar["cairn_refresh"]);

            using var desktopCodeResponse = await Send(HttpMethod.Post, "/v1/auth/pairing-codes",
                JsonContent.Create(new { targetKind = "desktop", deviceName = "Test desktop" }), csrf, "same-origin");
            var desktop = await LiveCairn.ReadJsonAsync(desktopCodeResponse, HttpStatusCode.Created);
            var desktopCode = desktop.GetProperty("code").GetString()!;
            var grantAttempts = await Task.WhenAll(Grant("cairn-desktop", desktopCode), Grant("cairn-desktop", desktopCode));
            using var winner = Assert.Single(grantAttempts, response => response.IsSuccessStatusCode);
            using var loser = Assert.Single(grantAttempts, response => !response.IsSuccessStatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, loser.StatusCode);
            Assert.Equal("invalid_grant", (await loser.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString());
            var desktopGrant = await winner.Content.ReadFromJsonAsync<JsonElement>(ct);
            var desktopToken = desktopGrant.GetProperty("access_token").GetString()!;
            Assert.InRange(desktopGrant.GetProperty("expires_in").GetInt32(), 21590, 21600);
            var refreshToken = desktopGrant.GetProperty("refresh_token").GetString()!;
            using var desktopRefresh = await Send(HttpMethod.Post, "/connect/token", Form(("grant_type", "refresh_token"),
                ("client_id", "cairn-desktop"), ("refresh_token", refreshToken)), includeCookies: false);
            var rotated = await LiveCairn.ReadJsonAsync(desktopRefresh, HttpStatusCode.OK);
            Assert.NotEqual(refreshToken, rotated.GetProperty("refresh_token").GetString());
            desktopToken = rotated.GetProperty("access_token").GetString()!;

            var cliCode = (await CommandAsync(database.ConnectionString, directory.FullName, "pair", "cli", "--url", origin))
                .GetProperty("code").GetString()!;
            using var cliResponse = await Grant("cairn-cli", cliCode);
            var cliToken = (await LiveCairn.ReadJsonAsync(cliResponse, HttpStatusCode.OK)).GetProperty("access_token").GetString()!;

            using var mcpResponse = await Send(HttpMethod.Post, "/v1/auth/mcp-tokens",
                JsonContent.Create(new { name = "Test MCP", scopeMode = "read" }), csrf, "same-origin");
            var mcp = await LiveCairn.ReadJsonAsync(mcpResponse, HttpStatusCode.Created);
            var mcpToken = mcp.GetProperty("token").GetString()!;
            var mcpId = mcp.GetProperty("authorizationId").GetString()!;
            var scopes = new[] { "cairn.read" };
            using (var mcpList = await Send(HttpMethod.Get, "/v1/auth/mcp-tokens"))
                AssertMcpScopes(Assert.Single((await LiveCairn.ReadJsonAsync(mcpList, HttpStatusCode.OK)).EnumerateArray()));
            await AssertStatus(HttpStatusCode.OK, Send(HttpMethod.Get, "/v1/workspaces"));
            await AssertStatus(HttpStatusCode.OK, Send(HttpMethod.Get, "/v1/workspaces", bearer: desktopToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.OK, Send(HttpMethod.Get, "/v1/workspaces", bearer: cliToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.OK, Send(HttpMethod.Get, "/v1/vault/status", fetchSite: "same-origin"));
            foreach (var bearer in new[] { desktopToken, cliToken, mcpToken })
                await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/v1/vault/status",
                    fetchSite: "same-origin", bearer: bearer, includeCookies: false));
            const string desktopPolicyPath = "/v1/sync/desktop-policy";
            var desktopPolicy = await LiveCairn.ReadJsonAsync(
                await Send(HttpMethod.Get, desktopPolicyPath, bearer: desktopToken, includeCookies: false), HttpStatusCode.OK);
            var browserPolicy = await LiveCairn.ReadJsonAsync(
                await Send(HttpMethod.Get, desktopPolicyPath), HttpStatusCode.OK);
            Assert.Equal(desktopPolicy.GetProperty("ownerId").GetGuid(), browserPolicy.GetProperty("ownerId").GetGuid());
            Assert.Equal(desktopPolicy.GetProperty("instanceId").GetGuid(), browserPolicy.GetProperty("instanceId").GetGuid());
            Assert.Equal(7 * 86400, desktopPolicy.GetProperty("offlineLeaseExpiresUnix").GetInt64()
                - desktopPolicy.GetProperty("serverUnix").GetInt64());
            Assert.True(desktopPolicy.GetProperty("serverUtc").TryGetDateTimeOffset(out _));
            await AssertStatus(HttpStatusCode.Unauthorized, Send(HttpMethod.Get, desktopPolicyPath, includeCookies: false));
            await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Get, desktopPolicyPath, bearer: cliToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Get, desktopPolicyPath, bearer: mcpToken, includeCookies: false));
            await AssertMcp(HttpStatusCode.OK);
            using (var status = await Send(HttpMethod.Get, "/v1/auth/me", bearer: cliToken, includeCookies: false))
                Assert.True((await LiveCairn.ReadJsonAsync(status, HttpStatusCode.OK)).GetProperty("paired").GetBoolean());
            await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/v1/auth/me"));
            await AssertStatus(HttpStatusCode.Forbidden,
                Send(HttpMethod.Get, "/v1/auth/me", bearer: mcpToken, includeCookies: false));
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete, HttpMethod.Put })
                await AssertStatus(HttpStatusCode.Forbidden,
                    Send(method, "/v1/auth/me", bearer: cliToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Post, "/v1/auth/pairing-codes",
                JsonContent.Create(new { targetKind = "web" }), bearer: desktopToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/v1/auth/devices", bearer: mcpToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "/v1/auth/web-sessions", bearer: cliToken, includeCookies: false));

            var catalog = await CommandAsync(database.ConnectionString, directory.FullName, "devices", "list");
            var devices = catalog.GetProperty("devices").EnumerateArray().ToDictionary(device => device.GetProperty("clientId").GetString()!);
            Assert.Equal(new[] { "cairn-cli", "cairn-desktop" }, devices.Keys.Order());
            foreach (var device in devices.Values)
                Assert.Equal(new[] { "cairn.read", "cairn.write", "offline_access" },
                    device.GetProperty("scopes").EnumerateArray().Select(scope => scope.GetString()).Order());
            Assert.Single(catalog.GetProperty("webSessions").EnumerateArray());
            AssertMcpScopes(Assert.Single(catalog.GetProperty("mcpTokens").EnumerateArray()));
            using var writeOnly = await Send(HttpMethod.Post, "/connect/token", Form(("grant_type", "refresh_token"),
                ("client_id", "cairn-desktop"), ("refresh_token", rotated.GetProperty("refresh_token").GetString()!),
                ("scope", "cairn.write")), includeCookies: false);
            desktopToken = (await LiveCairn.ReadJsonAsync(writeOnly, HttpStatusCode.OK)).GetProperty("access_token").GetString()!;
            await AssertStatus(HttpStatusCode.Forbidden,
                Send(HttpMethod.Get, "/v1/auth/me", bearer: desktopToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.NoContent,
                Send(HttpMethod.Delete, "/v1/auth/devices/current", bearer: desktopToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.Unauthorized,
                Send(HttpMethod.Get, "/v1/auth/me", bearer: desktopToken, includeCookies: false));
            await AssertStatus(HttpStatusCode.Unauthorized,
                Send(HttpMethod.Get, desktopPolicyPath, bearer: desktopToken, includeCookies: false));
            var webSession = catalog.GetProperty("webSessions")[0].GetProperty("id").GetString()!;
            await CommandAsync(database.ConnectionString, directory.FullName, "devices", "revoke", webSession);
            await AssertStatus(HttpStatusCode.Unauthorized, Send(HttpMethod.Get, "/v1/workspaces"));
            await AssertMcp(HttpStatusCode.OK);
            await CommandAsync(database.ConnectionString, directory.FullName, "devices", "revoke", mcpId);
            await AssertMcp(HttpStatusCode.Unauthorized);
            await AssertStatus(HttpStatusCode.OK, Send(HttpMethod.Get, "/v1/workspaces", bearer: cliToken, includeCookies: false));

            await using var db = database.CreateContext();
            var storedScopes = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().Where(row => row.Id == mcpId)
                .Select(row => row.Scopes).SingleAsync(ct);
            Assert.Equal(scopes, JsonSerializer.Deserialize<string[]>(Assert.IsType<string>(storedScopes)));
            Assert.False(await db.DevicePairingCodes.AnyAsync(row => row.CodeHash == webCode || row.CodeHash == desktopCode
                || row.CodeHash == cliCode, ct));
            Assert.Equal(3, await db.DevicePairingCodes.CountAsync(row => row.ConsumedAt != null, ct));
            var rateLimited = false;
            for (var attempt = 0; attempt < 21 && !rateLimited; attempt++)
            {
                using var rejected = await Grant("cairn-cli", cliCode);
                rateLimited = rejected.StatusCode == HttpStatusCode.TooManyRequests;
                if (!rateLimited) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            Assert.True(rateLimited);

            void AssertMcpScopes(JsonElement entry)
            {
                Assert.Equal(mcpId, entry.GetProperty("id").GetString());
                Assert.Equal(scopes, entry.GetProperty("scopes").EnumerateArray().Select(scope => scope.GetString()));
            }

            async Task AssertMcp(HttpStatusCode status)
            {
                await AssertStatus(status, Send(HttpMethod.Post, "/mcp", JsonContent.Create(new
                { jsonrpc = "2.0", id = 1, method = "tools/list" }), bearer: mcpToken, includeCookies: false, mcp: true));
            }

            Task<HttpResponseMessage> Grant(string clientId, string code) => Send(HttpMethod.Post, "/connect/token",
                Form(("grant_type", "urn:cairn:params:oauth:grant-type:pairing_code"), ("client_id", clientId),
                    ("pairing_code", code), ("scope", "cairn.read cairn.write offline_access")), includeCookies: false);

            async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null, string? csrf = null,
                string? fetchSite = null, bool forwarded = true, string host = "cairn.example.test", string? bearer = null,
                bool includeCookies = true, bool mcp = false)
            {
                using var request = new HttpRequestMessage(method, path) { Content = body };
                request.Headers.Host = host;
                if (forwarded)
                {
                    request.Headers.Add("X-Forwarded-For", "192.0.2.80");
                    request.Headers.Add("X-Forwarded-Proto", "https");
                }
                if (fetchSite is not null) request.Headers.Add("Sec-Fetch-Site", fetchSite);
                if (csrf is not null)
                {
                    request.Headers.Add("Origin", origin);
                    request.Headers.Add("X-CSRF-TOKEN", csrf);
                }
                if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
                if (includeCookies && jar.Count > 0) request.Headers.Add("Cookie", string.Join("; ", jar.Select(pair => $"{pair.Key}={pair.Value}")));
                if (mcp) request.Headers.Add("Accept", "application/json, text/event-stream");
                return await client.SendAsync(request, ct);
            }

            string StoreCookies(HttpResponseMessage response, string select)
            {
                foreach (var header in response.Headers.GetValues("Set-Cookie"))
                {
                    var segments = header.Split(';', StringSplitOptions.TrimEntries);
                    Assert.Contains("secure", segments);
                    Assert.DoesNotContain(segments, segment => segment.StartsWith("domain=", StringComparison.OrdinalIgnoreCase));
                    var cookie = segments[0].Split('=', 2);
                    jar[cookie[0]] = cookie[1];
                }
                return jar[select];
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LoopbackAuthorityAndBrowserRequestMetadataAreRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-loopback-");
        try
        {
            var proxyPort = SharedPostgresFixture.FreePort();
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                configure: start => start.Environment["CAIRN_PROXY_PORT"] = proxyPort.ToString());
            await live.BootstrapAsync();
            foreach (var path in new[] { "/", "/v1/workspaces" })
            {
                using var top = new HttpRequestMessage(HttpMethod.Get, path);
                top.Headers.Add("Sec-Fetch-Site", "none");
                await AssertStatus(path == "/" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, live.Client.SendAsync(top, ct));
            }
            using var wrongPort = new HttpRequestMessage(HttpMethod.Get, "/v1/workspaces");
            wrongPort.Headers.Host = "localhost:1";
            await AssertStatus(HttpStatusCode.Unauthorized, live.Client.SendAsync(wrongPort, ct));
            using var wrongOrigin = live.Request(HttpMethod.Post, "/v1/auth/pairing-codes");
            wrongOrigin.Headers.Remove("Origin");
            wrongOrigin.Headers.Add("Origin", "https://wrong.example.test");
            wrongOrigin.Content = JsonContent.Create(new { targetKind = "web" });
            await AssertStatus(HttpStatusCode.Forbidden, live.Client.SendAsync(wrongOrigin, ct));
            using var missingFetch = live.Request(HttpMethod.Post, "/v1/auth/pairing-codes");
            missingFetch.Headers.Remove("Sec-Fetch-Site");
            missingFetch.Content = JsonContent.Create(new { targetKind = "web" });
            await AssertStatus(HttpStatusCode.Forbidden, live.Client.SendAsync(missingFetch, ct));
            foreach (var header in new[] { "Forwarded", "X-Forwarded-Cairn-Test", "X-Real-IP" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
                request.Headers.Add(header, "127.0.0.1");
                await AssertStatus(HttpStatusCode.Unauthorized, live.Client.SendAsync(request, ct));
            }
            using var proxy = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{proxyPort}/v1/auth/bootstrap");
            proxy.Headers.Add("Sec-Fetch-Site", "same-origin");
            await AssertStatus(HttpStatusCode.Unauthorized, live.Client.SendAsync(proxy, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("CAIRN_PUBLIC_BASE_URL")]
    [InlineData("CAIRN_SITES_BASE_URL")]
    public async Task PlainHttpPublicOriginsFailBeforeDataInitialization(string setting)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("cairn-s2-invalid-origin-");
        try
        {
            var dataPath = Path.Combine(directory.FullName, "unused");
            var start = LiveCairn.CreateStart("Host=127.0.0.1;Port=1", dataPath, SharedPostgresFixture.FreePort(), "PersonalLocal");
            start.Environment[setting] = "http://public.example.test";
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains(setting + " requires HTTPS", await error);
            Assert.False(Directory.Exists(dataPath));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ModelHighRiskWithoutRecognizedCategoryCannotBeCleared()
    {
        Assert.Throws<InvalidDataException>(() => ContentSecurityScanner.Merge(null, "high", ["unknown"], []));
    }

    [Fact]
    public async Task IpcBackupRestoresHistoryAttachmentsSiteAssetsAndCanRevokeAllSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var source = await postgres.RentEmptyDatabaseAsync(ct);
        await using var restored = await postgres.RentEmptyDatabaseAsync(ct);
        await using var revoked = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-backup-");
        var sourcePath = Path.Combine(directory.FullName, "source");
        var restorePath = Path.Combine(directory.FullName, "restore");
        var revokedPath = Path.Combine(directory.FullName, "revoked");
        var archive = Path.Combine(directory.FullName, "snapshot.tar.gz");
        const string passphrase = "CAIRN_TEST_ARCHIVE_ENCRYPTION";
        try
        {
            Guid workspace, historical, noteId, attachment, site;
            int port;
            long authVersion;
            string mcpToken, accessToken, browserCookie;
            await using (var live = await LiveCairn.StartAsync(source.ConnectionString, sourcePath))
            {
                port = live.Client.BaseAddress!.Port;
                await live.BootstrapAsync();
                using (var visitor = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = live.Client.BaseAddress })
                using (var bootstrap = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap"))
                {
                    bootstrap.Headers.Add("Sec-Fetch-Site", "same-origin");
                    using var bootstrapped = await visitor.SendAsync(bootstrap, ct);
                    Assert.Equal(HttpStatusCode.OK, bootstrapped.StatusCode);
                    browserCookie = bootstrapped.Headers.GetValues("Set-Cookie")
                        .Single(value => value.StartsWith("cairn_session=", StringComparison.Ordinal)).Split(';')[0];
                }
                workspace = (await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK))
                    .GetProperty("defaultWorkspaceId").GetGuid();
                await using var db = source.CreateContext();
                authVersion = await db.Owners.Select(owner => owner.AuthVersion).SingleAsync(ct);
                var note = await UploadAsync(live, $"/v1/workspaces/{workspace}/files/Note.md", "", "text/markdown");
                noteId = note.GetProperty("id").GetGuid();
                historical = await db.FileRevisions.Where(row => row.FileNodeId == noteId).Select(row => row.Id).SingleAsync(ct);
                using (var edit = live.Request(HttpMethod.Put, $"/v1/workspaces/{workspace}/files/nodes/{noteId}/content",
                    $"\"{historical:N}\""))
                {
                    edit.Content = new StringContent("# Second draft", Encoding.UTF8, "text/markdown");
                    await AssertStatus(HttpStatusCode.OK, live.Client.SendAsync(edit, ct));
                }
                attachment = (await UploadAsync(live, $"/v1/workspaces/{workspace}/files/data.csv", "label,value\nquartz,42\n", "text/csv"))
                    .GetProperty("id").GetGuid();
                site = (await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Backup site" }))
                    .GetProperty("id").GetGuid();
                using (var publish = live.Request(HttpMethod.Post, $"/v1/sites/{site}/releases"))
                {
                    publish.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    publish.Content = new StringContent("<html><p>Recovered site asset</p></html>", Encoding.UTF8, "text/html");
                    await AssertStatus(HttpStatusCode.Created, live.Client.SendAsync(publish, ct));
                }
                await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{site}/visibility", HttpStatusCode.NoContent, new { isPublic = true });
                mcpToken = await live.MintMcpTokenAsync();
                var pairing = await CommandAsync(source.ConnectionString, sourcePath, "pair", "cli", "--data-dir", sourcePath);
                using var granted = await live.Client.PostAsync("/connect/token", Form(
                    ("grant_type", "urn:cairn:params:oauth:grant-type:pairing_code"), ("client_id", "cairn-cli"),
                    ("pairing_code", pairing.GetProperty("code").GetString()!), ("scope", "cairn.read")), ct);
                // The OAuth grant must come from a client without the browser session cookies.
                Assert.Equal(HttpStatusCode.Forbidden, granted.StatusCode);
                using var device = new HttpClient { BaseAddress = live.Client.BaseAddress };
                using var response = await device.PostAsync("/connect/token", Form(
                    ("grant_type", "urn:cairn:params:oauth:grant-type:pairing_code"), ("client_id", "cairn-cli"),
                    ("pairing_code", pairing.GetProperty("code").GetString()!), ("scope", "cairn.read")), ct);
                accessToken = (await LiveCairn.ReadJsonAsync(response, HttpStatusCode.OK)).GetProperty("access_token").GetString()!;
                await CommandAsync(source.ConnectionString, sourcePath, "backup", archive, "--passphrase-env", passphrase);
                if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(archive));
                var locked = await RunCommandAsync(restored.ConnectionString, sourcePath,
                    ["restore", archive, "--passphrase-env", passphrase]);
                Assert.NotEqual(0, locked.Exit);
                Assert.Contains("lock the data directory", locked.Error);
            }

            var broken = Path.Combine(directory.FullName, "corrupt.tar.gz");
            var damaged = await File.ReadAllBytesAsync(archive, ct);
            damaged[^1] ^= 1;
            await File.WriteAllBytesAsync(broken, damaged, ct);
            var invalid = await RunCommandAsync(restored.ConnectionString, restorePath,
                ["restore", broken, "--passphrase-env", passphrase]);
            Assert.NotEqual(0, invalid.Exit);
            Assert.False(Directory.Exists(Path.Combine(restorePath, "blobs")));
            Assert.False(Directory.Exists(Path.Combine(restorePath, "keys")));

            await CommandAsync(restored.ConnectionString, restorePath, "restore", archive, "--passphrase-env", passphrase);
            await using (var live = await LiveCairn.StartAsync(restored.ConnectionString, restorePath, persistedPort: port))
            {
                await VerifyRestoredAssets(live);
                await AssertDevice(live, accessToken, HttpStatusCode.OK);
                await AssertBrowser(live, browserCookie, HttpStatusCode.OK);
                await live.RpcAsync(mcpToken, "tools/list");
            }

            await CommandAsync(revoked.ConnectionString, revokedPath, "restore", archive, "--passphrase-env", passphrase,
                "--revoke-all-sessions");
            await using (var live = await LiveCairn.StartAsync(revoked.ConnectionString, revokedPath, persistedPort: port))
            {
                await VerifyRestoredAssets(live);
                await AssertDevice(live, accessToken, HttpStatusCode.Unauthorized);
                await AssertBrowser(live, browserCookie, HttpStatusCode.Unauthorized);
                using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { }) };
                request.Headers.Authorization = new("Bearer", mcpToken);
                await AssertStatus(HttpStatusCode.Unauthorized, live.Client.SendAsync(request, ct));
            }
            await using var clean = revoked.CreateContext();
            Assert.Equal(authVersion + 1, await clean.Owners.Select(owner => owner.AuthVersion).SingleAsync(ct));

            async Task VerifyRestoredAssets(LiveCairn live)
            {
                await live.BootstrapAsync();
                Assert.Empty(await live.Client.GetByteArrayAsync($"/v1/workspaces/{workspace}/revisions/{historical}/content", ct));
                Assert.Equal("# Second draft", await live.Client.GetStringAsync($"/v1/workspaces/{workspace}/files/nodes/{noteId}/content", ct));
                using var response = await live.Client.GetAsync($"/v1/workspaces/{workspace}/files/nodes/{attachment}/content", ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
                Assert.Equal("label,value\nquartz,42\n", await response.Content.ReadAsStringAsync(ct));
                Assert.Contains("Recovered site asset", await live.Client.GetStringAsync($"/s/{site}/", ct));
            }

            async Task AssertDevice(LiveCairn live, string token, HttpStatusCode status)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/workspaces");
                request.Headers.Authorization = new("Bearer", token);
                await AssertStatus(status, live.Client.SendAsync(request, ct));
            }

            async Task AssertBrowser(LiveCairn live, string cookie, HttpStatusCode status)
            {
                using var visitor = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = live.Client.BaseAddress };
                using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/workspaces");
                request.Headers.Add("Cookie", cookie);
                await AssertStatus(status, visitor.SendAsync(request, ct));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<JsonElement> UploadAsync(LiveCairn live, string path, string content, string contentType)
    {
        using var request = live.Request(HttpMethod.Put, path);
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        request.Content = new StringContent(content, Encoding.UTF8, contentType);
        using var response = await live.Client.SendAsync(request);
        return await LiveCairn.ReadJsonAsync(response, HttpStatusCode.Created);
    }

    private static FormUrlEncodedContent Form(params (string Name, string Value)[] pairs) =>
        new(pairs.Select(pair => KeyValuePair.Create(pair.Name, pair.Value)));

    private static async Task AssertStatus(HttpStatusCode expected, Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task<JsonElement> CommandAsync(string connection, string directory, params string[] args)
    {
        var (exit, output, error) = await RunCommandAsync(connection, directory, args);
        Assert.True(exit == 0, error);
        return output.StartsWith('{') ? JsonDocument.Parse(output).RootElement.Clone() : default;
    }

    private static async Task<(int Exit, string Output, string Error)> RunCommandAsync(string connection, string directory,
        string[] args, Action<ProcessStartInfo>? configure = null)
    {
        var start = LiveCairn.CreateStart(connection, directory, 18760, "PersonalLocal");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Remove("CAIRN_PORT");
        start.Environment["CAIRN_TEST_ARCHIVE_ENCRYPTION"] = "Temporary test passphrase";
        configure?.Invoke(start);
        using var process = Process.Start(start)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            return (process.ExitCode, await stdout, await stderr);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}

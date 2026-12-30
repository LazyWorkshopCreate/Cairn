using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Hosting;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Vault;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static System.Net.Http.HttpMethod;
using static System.Net.HttpStatusCode;

namespace Cairn.Server.Tests;

public sealed partial class PersonalVaultTests(SharedPostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string RandomText() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private string? handle;
    private LiveCairn live = null!;

    private async Task<JsonElement> Call(HttpMethod method, string path, object? body = null,
        HttpStatusCode expected = OK, int? revision = null, Guid? key = null)
    {
        using var request = live.Request(method, "/v1/vault/" + path, revision == null ? null : $"\"{revision}\"");
        if (method == Get) request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (handle != null) request.Headers.Add("X-Vault-Session", handle);
        if (method != Get) request.Headers.Add("Idempotency-Key", (key ?? Guid.NewGuid()).ToString());
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await live.Client.SendAsync(request, Ct);
        Assert.True(response.StatusCode == expected, $"{method} {path} expected {expected}, got {response.StatusCode}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        var data = await response.Content.ReadAsByteArrayAsync(Ct);
        return data.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(data);
    }

    [Fact]
    public async Task LiveSetupStorageAndRestart()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-vault-test-");
        var path = Path.Combine(root.FullName, "data");
        var recovery = Path.Combine(root.FullName, "recovery");
        var passphrase = RandomText();
        var title = RandomText();
        var value = RandomText();
        Guid id;
        try
        {
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path))
            {
                await Call(Get, "status", expected: Unauthorized);
                await live.BootstrapAsync();
                Assert.Equal("uninitialized", (await Call(Get, "status")).GetProperty("state").GetString());
                using (var denied = await live.Client.GetAsync("/v1/vault/status", Ct)) Assert.Equal(Forbidden, denied.StatusCode);
                using (var invalid = live.Request(Post, "/v1/vault/setup-intents"))
                {
                    invalid.Headers.Remove("X-CSRF-TOKEN");
                    using var rejected = await live.Client.SendAsync(invalid, Ct);
                    Assert.Equal(Forbidden, rejected.StatusCode);
                }
                var intentId = (await Call(Post, "setup-intents")).GetProperty("intentId").GetGuid();
                await Call(Post, "enable", new { intentId, passphrase, code = RandomText() }, BadRequest);
                var issue = await ControlPlane.SendAsync(path, new ControlRequest("vault-setup", intentId.ToString(), Name: recovery), Ct);
                Assert.True(issue.Ok, issue.Error);
                var code = issue.Result.GetProperty("code").GetString()!;
                await VerifyBackup(path, root.FullName, code);
                using (var other = new HttpClient { BaseAddress = live.Client.BaseAddress })
                {
                    other.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
                    var csrf = await other.GetFromJsonAsync<JsonElement>("/v1/auth/bootstrap", Ct);
                    other.DefaultRequestHeaders.Add("Origin", other.BaseAddress!.GetLeftPart(UriPartial.Authority));
                    other.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("csrfToken").GetString());
                    using var denied = await other.PostAsJsonAsync("/v1/vault/enable", new { intentId, code, passphrase }, Ct);
                    Assert.Equal(BadRequest, denied.StatusCode);
                }
                var enabled = await Call(Post, "enable", new { intentId, code, passphrase });
                await Call(Post, "enable", new { intentId, code, passphrase }, Conflict);
                await Call(Get, "items", expected: Locked);
                handle = enabled.GetProperty("handle").GetString();
                var key = Guid.NewGuid();
                var create = new { title, type = "password", fields = new { password = value, notes = RandomText() } };
                var result = await Call(Post, "items", create, key: key);
                id = result.GetProperty("itemId").GetGuid();
                Assert.Equal(result.GetRawText(), (await Call(Post, "items", create, key: key)).GetRawText());
                Assert.Equal(result.GetRawText(), (await Call(Get, $"receipts/{key}")).GetRawText());
                Assert.DoesNotContain(value, result.GetRawText());
                await Call(Post, "items", new { type = "token", title, fields = new { token = value } });
                await Call(Post, "items", new { type = "text", title, fields = new { text = value } });
                var list = await Call(Get, "items?pageSize=2");
                Assert.Equal(3, list.GetProperty("total").GetInt32());
                Assert.Equal(2, list.GetProperty("items").GetArrayLength());
                Assert.DoesNotContain(value, list.GetRawText());
                Assert.DoesNotContain(value, (await Call(Get, $"items/{id}")).GetRawText());
                var copy = await Call(Post, $"items/{id}/field-actions", new { version = 1, field = "password", action = "copy" });
                Assert.True(value == copy.GetProperty("value").GetString());
                var backup = await ControlPlane.SendAsync(path, new ControlRequest("backup", Path.Combine(root.FullName, "archive")), Ct);
                Assert.False(backup.Ok);
                Assert.Contains("passphrase", backup.Error);
                await using var db = database.CreateContext();
                var versions = await db.Set<ItemVersion>().ToListAsync(Ct);
                Assert.Equal(3, versions.Select(x => Convert.ToHexString(x.WrapNonce)).Distinct().Count());
                Assert.All(versions, row => Assert.DoesNotContain(value, Encoding.UTF8.GetString(row.Ciphertext)));
                Assert.Empty(await db.Set<SetupIntent>().ToListAsync(Ct));
                Assert.False(await live.StopAndCheckOutputAsync([passphrase, value, title, code, handle!]));
            }
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path))
            {
                await live.BootstrapAsync();
                await Call(Get, "items", expected: Locked);
                handle = (await Call(Post, "unlock", new { passphrase })).GetProperty("handle").GetString();
                var copy = await Call(Post, $"items/{id}/field-actions", new { version = 1, field = "password", action = "reveal" });
                Assert.True(value == copy.GetProperty("value").GetString());
                await Call(Patch, $"items/{id}", new { tags = new[] { "private" } }, revision: 1);
                await using var db = database.CreateContext();
                var rows = await db.Set<ItemVersion>().ToListAsync(Ct);
                Assert.Equal(4, rows.Select(x => Convert.ToHexString(x.WrapNonce)).Distinct().Count());
                await Call(Post, "lock", expected: NoContent);
                await Call(Get, "items", expected: Locked);
                var active = Directory.GetFiles(path + ".vault-keys").Single();
                File.Delete(active);
                await Call(Get, "status", expected: ServiceUnavailable);
                File.Copy(recovery, active);
                await Call(Get, "status", expected: ServiceUnavailable);
                using var ordinary = await live.Client.GetAsync("/v1/workspaces", Ct);
                Assert.Equal(OK, ordinary.StatusCode);
            }
        }
        finally { root.Delete(true); }
    }

    private static async Task VerifyBackup(string path, string root, string code)
    {
        var archive = Path.Combine(root, "protected");
        var passphrase = RandomText();
        var response = await ControlPlane.SendAsync(path, new ControlRequest("backup", archive, Passphrase: passphrase), Ct);
        Assert.True(response.Ok, response.Error);
        await using var file = File.OpenRead(archive);
        await using var compressed = new MemoryStream();
        await BackupEncryption.DecryptAsync(file, compressed, passphrase, Ct);
        compressed.Position = 0;
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);
        var manifest = false;
        while (await tar.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
        {
            Assert.NotEqual(".slot", Path.GetExtension(entry.Name));
            if (entry.Name == "manifest.json")
            {
                var json = await JsonSerializer.DeserializeAsync<JsonElement>(entry.DataStream!, cancellationToken: Ct);
                Assert.Equal(2, json.GetProperty("formatVersion").GetInt32());
                Assert.NotEqual(Guid.Empty, json.GetProperty("vault").GetProperty("slotId").GetGuid());
                manifest = true;
            }
            if (entry.Name == "database.dump")
            {
                using var output = new MemoryStream();
                await entry.DataStream!.CopyToAsync(output, Ct);
                Assert.DoesNotContain(code, Encoding.ASCII.GetString(output.ToArray()));
                Assert.DoesNotContain("TABLE DATA vault_setup_intents", Encoding.ASCII.GetString(output.ToArray()));
            }
        }
        Assert.True(manifest);
    }

    [Fact]
    public async Task PairingPolicyAndExpiredSetupAreEnforced()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-vault-policy-");
        var path = Path.Combine(root.FullName, "data");
        try
        {
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path))
            {
                await live.BootstrapAsync();
                var intentId = (await Call(Post, "setup-intents")).GetProperty("intentId").GetGuid();
                var command = new ControlRequest("vault-setup", intentId.ToString(), Name: Path.Combine(root.FullName, "first"));
                var first = await ControlPlane.SendAsync(path, command, Ct);
                Assert.True(first.Ok);
                var second = await ControlPlane.SendAsync(path, command with { Name = Path.Combine(root.FullName, "second") }, Ct);
                Assert.True(second.Ok);
                var passphrase = RandomText();
                await Call(Post, "enable", new { intentId, passphrase, code = first.Result.GetProperty("code") }, BadRequest);
                await using var db = database.CreateContext();
                await db.Set<SetupIntent>().ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, DateTimeOffset.UnixEpoch), Ct);
                await Call(Post, "enable", new { intentId, passphrase, code = second.Result.GetProperty("code") }, BadRequest);
                Assert.True((await ControlPlane.SendAsync(path, new ControlRequest("vault-cancel"), Ct)).Ok);
                Assert.Empty(await db.Set<SetupIntent>().ToListAsync(Ct));
                Assert.Null((await db.Set<VaultState>().SingleAsync(Ct)).Verifier);
            }
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path,
                configure: start => start.Environment["CAIRN_LOOPBACK_REQUIRE_PAIRING"] = "true"))
            {
                using var bootstrap = new HttpRequestMessage(Get, "/v1/auth/bootstrap");
                bootstrap.Headers.Add("Sec-Fetch-Site", "same-origin");
                using var denied = await live.Client.SendAsync(bootstrap, Ct);
                Assert.Equal(Unauthorized, denied.StatusCode);
                await Call(Get, "status", expected: Unauthorized);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void SlotPermissionsAndReservedNumbersSurviveReopen()
    {
        var root = Directory.CreateTempSubdirectory("cairn-slot-");
        try
        {
            var path = Path.Combine(root.FullName, "data");
            var keys = new VaultKeys(new ServerStorage(path, Path.Combine(path, "blobs"), "", false),
                new ConfigurationBuilder().Build());
            var state = new VaultState();
            var recovery = Path.Combine(root.FullName, "offline");
            keys.Prepare(state, recovery);
            var active = Directory.GetFiles(path + ".vault-keys").Single();
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(DataDirectory.DirectoryMode, File.GetUnixFileMode(path + ".vault-keys"));
                Assert.Equal(DataDirectory.FileMode, File.GetUnixFileMode(active));
                Assert.Equal(DataDirectory.FileMode, File.GetUnixFileMode(recovery));
                File.SetUnixFileMode(active, DataDirectory.FileMode | UnixFileMode.GroupRead);
                Assert.Throws<UnauthorizedAccessException>(() => keys.Open(state));
                File.SetUnixFileMode(active, DataDirectory.FileMode);
            }
            var row = new ItemVersion { Version = 1, ItemId = Guid.NewGuid() };
            var value = RandomNumberGenerator.GetBytes(128);
            using (var first = keys.Open(state)) first.Seal(row, value);
            using var next = keys.Open(state);
            var retry = new ItemVersion { Version = row.Version, ItemId = row.ItemId };
            next.Seal(retry, value);
            Assert.NotEqual(row.WrapNonce, retry.WrapNonce);
            Assert.True(value.SequenceEqual(next.Read(retry)));
            retry.Version++;
            Assert.Throws<AuthenticationTagMismatchException>(() => next.Read(retry));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void SessionExpiryBindingAndRateBudget()
    {
        var runtime = new VaultRuntime();
        var now = DateTimeOffset.UtcNow;
        var identity = new VaultIdentity(Guid.NewGuid(), 1, "https://example.test", 2);
        var token = JsonSerializer.SerializeToElement(runtime.Issue(identity, now)).GetProperty("handle").GetString()!;
        Assert.Null(runtime.Find(token, identity with { SessionId = Guid.NewGuid() }, now));
        Assert.Null(runtime.Find(token, identity with { Epoch = 3 }, now));
        var tab = runtime.Find(token, identity, now)!;
        Assert.Equal(now.AddMinutes(2), tab.ConfirmedUntil);
        Assert.True(tab.Expired(now.AddMinutes(5)));
        for (var i = 4; i < 15; i += 4) tab.Touch(now.AddMinutes(i));
        Assert.Null(runtime.Find(token, identity, now.AddMinutes(15)));
        for (var i = 0; i < 12; i++) runtime.Budget("local", now);
        Assert.Equal(429, Assert.Throws<VaultError>(() => runtime.Budget("local", now)).Status);
        for (var i = 0; i < 18; i++) runtime.Budget(i.ToString(), now);
        Assert.Equal(429, Assert.Throws<VaultError>(() => runtime.Budget("other", now)).Status);
        runtime.Budget("local", now.AddMinutes(1));
    }

    [Fact]
    public async Task RotationLinksAuditAndCleanup()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-vault-links-");
        var path = Path.Combine(root.FullName, "data");
        var passphrase = RandomText();
        var title = RandomText();
        var token = RandomText();
        try
        {
            await using var server = live = await LiveCairn.StartAsync(database.ConnectionString, path);
            await live.BootstrapAsync();
            var intentId = (await Call(Post, "setup-intents")).GetProperty("intentId").GetGuid();
            var issue = await ControlPlane.SendAsync(path, new ControlRequest("vault-setup", intentId.ToString(),
                Name: Path.Combine(root.FullName, "offline")), Ct);
            Assert.True(issue.Ok);
            var code = issue.Result.GetProperty("code").GetString();
            handle = (await Call(Post, "enable", new { intentId, code, passphrase })).GetProperty("handle").GetString();
            var create = new { type = "token", title, fields = new { token } };
            var id = (await Call(Post, "items", create)).GetProperty("itemId").GetGuid();
            var item = $"items/{id}";
            var spaces = new[]
            {
                (await server.JsonAsync(Get, "/v1/workspaces", OK)).GetProperty("defaultWorkspaceId").GetGuid(),
                (await server.JsonAsync(Post, "/v1/workspaces", Created, new { name = "Second" })).GetProperty("id").GetGuid()
            };
            await using var db = database.CreateContext();
            var mcp = await server.MintMcpTokenAsync("read");
            List<string> paths = [];
            foreach (var space in spaces)
            {
                using var upload = server.Request(Put, $"/v1/workspaces/{space}/files/Note.md");
                upload.Headers.TryAddWithoutValidation("If-None-Match", "*");
                upload.Content = new StringContent("body", Encoding.UTF8, "text/markdown");
                using var response = await server.Client.SendAsync(upload, Ct);
                var note = (await LiveCairn.ReadJsonAsync(response, Created)).GetProperty("id").GetGuid();
                var links = $"notes/{note}/links";
                paths.Add(links);
                await Call(Put, $"{links}/{id}");
                await Call(Put, $"{links}/{id}");
                Assert.Equal(title, Assert.Single((await Call(Get, links)).EnumerateArray()).GetProperty("title").GetString());
                var revision = await db.FileRevisions.SingleAsync(x => x.FileNodeId == note, Ct);
                Assert.Equal("body", await server.Client.GetStringAsync($"/v1/workspaces/{space}/revisions/{revision.Id}/content", Ct));
                Assert.Equal("body", await server.Client.GetStringAsync($"/v1/workspaces/{space}/files/nodes/{note}/content", Ct));
                var tree = await server.Client.GetStringAsync($"/v1/workspaces/{space}/files/tree", Ct);
                var share = await server.JsonAsync(Post, $"/v1/workspaces/{space}/files/nodes/{note}/shares", Created, new { });
                var published = await server.Client.GetStringAsync(share.GetProperty("url").GetString(), Ct);
                Assert.DoesNotContain(title, published);
                Assert.DoesNotContain(id.ToString(), published);
                var sync = await server.Client.GetStringAsync($"/v1/workspaces/{space}/sync/manifest", Ct);
                var tool = await server.RpcAsync(mcp, "tools/call", new { name = "file_get", arguments = new { workspaceId = space, nodeId = note } });
                Assert.Contains("body", tool.GetRawText());
                foreach (var projection in new[] { sync, tool.GetRawText() })
                {
                    Assert.DoesNotContain(title, projection);
                    Assert.DoesNotContain(id.ToString(), projection);
                    Assert.DoesNotContain(token, projection);
                }
                Assert.DoesNotContain(title, tree);
                Assert.DoesNotContain(id.ToString(), tree);
            }
            await Call(Post, item + "/versions", create, PreconditionRequired);
            var replacement = RandomText();
            async Task<HttpStatusCode> Rotate()
            {
                using var request = live.Request(Post, "/v1/vault/" + item + "/versions", "\"1\"");
                request.Headers.Add("X-Vault-Session", handle);
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                request.Content = JsonContent.Create(new { fields = new { token = replacement } });
                using var response = await live.Client.SendAsync(request, Ct);
                return response.StatusCode;
            }
            var race = await Task.WhenAll(Rotate(), Rotate());
            Assert.Equal([OK, PreconditionFailed], race.Order().ToArray());
            foreach (var links in paths)
                Assert.Equal(id, Assert.Single((await Call(Get, links)).EnumerateArray()).GetProperty("itemId").GetGuid());
            await Call(Post, item + "/field-actions", new { version = 1, field = "token", action = "copy" }, Conflict);
            var challenge = await Call(Post, "challenges", new { action = "promote", itemId = id, revision = 2, version = 1 });
            var proof = new { passphrase, challengeId = challenge.GetProperty("challengeId").GetGuid() };
            await Call(Post, item + "/versions/2/promote", proof, PreconditionRequired, 2);
            await Call(Post, item + "/versions/1/promote", proof, revision: 2);
            Assert.Equal(3, (await Call(Get, item + "/versions")).GetArrayLength());
            var field = await Call(Post, item + "/field-actions", new { version = 3, field = "token", action = "reveal" });
            Assert.True(token == field.GetProperty("value").GetString());
            await Call(Delete, item, revision: 3);
            var unavailable = Assert.Single((await Call(Get, paths[0])).EnumerateArray());
            Assert.False(unavailable.GetProperty("available").GetBoolean());
            Assert.Equal(JsonValueKind.Null, unavailable.GetProperty("title").ValueKind);
            await Call(Post, item + "/restore", revision: 4);
            Assert.True((await Call(Get, paths[0]))[0].GetProperty("available").GetBoolean());
            await Call(Delete, paths[1] + "/" + id);
            await Call(Delete, item, revision: 5);
            await Call(Post, item + "/purge", proof, PreconditionRequired, 6);
            challenge = await Call(Post, "challenges", new { action = "purge", itemId = id, revision = 6 });
            await Call(Post, item + "/purge", new { passphrase, challengeId = challenge.GetProperty("challengeId") }, revision: 6);
            await Call(Get, item, expected: NotFound);
            Assert.Empty(await db.Set<NoteLink>().ToArrayAsync(Ct));
            Assert.Empty(await db.Set<ItemVersion>().ToArrayAsync(Ct));
            var audit = (await Call(Get, "audit")).GetRawText();
            Assert.Contains("purge", audit);
            foreach (var secret in new[] { title, token, replacement, passphrase }) Assert.DoesNotContain(secret, audit);
            var other = (await Call(Post, "items", create)).GetProperty("itemId").GetGuid();
            for (var revision = 1; revision <= 11; revision++)
                await Call(Patch, $"items/{other}", new { title = RandomText() }, revision: revision);
            var history = await Call(Get, $"items/{other}/versions");
            Assert.Equal(Enumerable.Range(2, 11).Reverse(), history.EnumerateArray().Select(x => x.GetProperty("version").GetInt32()));
            await Call(Delete, $"items/{other}", revision: 12);
            await VaultCleanup.Sweep(db, DateTimeOffset.UtcNow.AddDays(31), Ct);
            Assert.Empty(await db.Set<ItemVersion>().ToArrayAsync(Ct));
            Assert.Empty(await db.Set<VaultReceipt>().ToArrayAsync(Ct));
            await Call(Post, "confirm", new { passphrase });
            challenge = await Call(Post, "challenges", new { action = "change_passphrase" });
            var newPassphrase = RandomText();
            await Call(Post, "change-passphrase", new { passphrase, newPassphrase, challengeId = challenge.GetProperty("challengeId") }, NoContent);
            await Call(Get, paths[0], expected: Locked);
            await Call(Post, "unlock", new { passphrase }, BadRequest);
            handle = (await Call(Post, "unlock", new { passphrase = newPassphrase })).GetProperty("handle").GetString();
            var session = await db.WebSessions.SingleAsync(Ct);
            Assert.True((await ControlPlane.SendAsync(path, new ControlRequest("devices-revoke", session.Id.ToString()), Ct)).Ok);
            await Call(Get, "items", expected: Unauthorized);
        }
        finally { root.Delete(true); }
    }
}

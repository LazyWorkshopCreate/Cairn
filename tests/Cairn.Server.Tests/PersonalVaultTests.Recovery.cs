using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Cairn.Server.Hosting;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Vault;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using static System.Net.Http.HttpMethod;
using static System.Net.HttpStatusCode;

namespace Cairn.Server.Tests;

public sealed partial class PersonalVaultTests
{
    private static async Task<JsonElement> Command(string connection, string directory, string? secret, int expected,
        params string[] args)
    {
        var start = LiveCairn.CreateStart(connection, directory, 18760, "PersonalLocal");
        start.RedirectStandardInput = true;
        start.Environment.Remove("CAIRN_PORT");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (secret != null) start.ArgumentList.Add("--passphrase-stdin");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        if (secret != null) await process.StandardInput.WriteLineAsync(secret);
        process.StandardInput.Close();
        try { await process.WaitForExitAsync(Ct); }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.True(expected == process.ExitCode, $"Unexpected exit for {args[0]}: {await error}");
        if (expected == 1 && args.Contains("--vault") && new NpgsqlConnectionStringBuilder(connection).Username!.StartsWith("preflight_", StringComparison.Ordinal))
            Assert.Contains("temporary PostgreSQL CREATEDB permission", await error);
        return (await output).StartsWith('{') ? JsonSerializer.Deserialize<JsonElement>(await output) : default;
    }

    private async Task Enable(string directory, string recovery, string passphrase)
    {
        var intentId = (await Call(Post, "setup-intents")).GetProperty("intentId").GetGuid();
        var issue = await ControlPlane.SendAsync(directory, new ControlRequest("vault-setup", intentId.ToString(), Name: recovery), Ct);
        Assert.True(issue.Ok, issue.Error);
        var code = issue.Result.GetProperty("code").GetString();
        handle = (await Call(Post, "enable", new { intentId, code, passphrase })).GetProperty("handle").GetString();
    }

    private async Task Pair(string connection, string directory)
    {
        var result = await Command(connection, directory, null, 0, "pair", "web");
        using var get = new HttpRequestMessage(Get, "/v1/auth/csrf");
        get.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await live.Client.SendAsync(get, Ct);
        var csrf = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("csrfToken").GetString();
        using var post = new HttpRequestMessage(Post, "/v1/auth/pairing-codes/redeem-web");
        post.Headers.Add("Origin", live.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        post.Headers.Add("Sec-Fetch-Site", "same-origin");
        post.Headers.Add("X-CSRF-TOKEN", csrf);
        post.Content = JsonContent.Create(new { code = result.GetProperty("code") });
        using var paired = await live.Client.SendAsync(post, Ct);
        Assert.Equal(OK, paired.StatusCode);
        live.Csrf = (await paired.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("csrfToken").GetString();
    }

    [Fact]
    public async Task RotateResetAndRecoverOfflineWithPublicIsolation()
    {
        await using var source = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var target = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-vault-recovery-");
        string PathOf(string name) => Path.Combine(root.FullName, name);
        var path = PathOf("source");
        var dest = PathOf("target");
        var archive = PathOf("backup");
        var original = PathOf("original");
        var rotated = PathOf("rotated");
        var fresh = PathOf("fresh");
        var password = RandomText();
        var token = RandomText();
        Guid item, site, share, link;
        string sharePath, shortPath;
        try
        {
            async Task Withdraw()
            {
                await live.JsonAsync(Put, $"/v1/shares/{share}/state", OK, new { state = "disabled" });
                await live.JsonAsync(Delete, $"/v1/sites/{site}/public-links/{link}", NoContent);
                await live.JsonAsync(Put, $"/v1/sites/{site}/visibility", NoContent, new { isPublic = false });
            }

            await using (live = await LiveCairn.StartAsync(source.ConnectionString, path))
            {
                await live.BootstrapAsync();
                await Enable(path, original, RandomText());
                item = (await Call(Post, "items", new { type = "token", title = "Entry", fields = new { token } }))
                    .GetProperty("itemId").GetGuid();
                var workspace = (await live.JsonAsync(Get, "/v1/workspaces", OK)).GetProperty("defaultWorkspaceId").GetGuid();
                var published = await live.JsonAsync(Post, $"/v1/workspaces/{workspace}/shares", Created, new { });
                share = published.GetProperty("id").GetGuid();
                sharePath = new Uri(published.GetProperty("url").GetString()!).AbsolutePath;
                site = (await live.JsonAsync(Post, "/v1/sites", Created, new { title = "Recovery" })).GetProperty("id").GetGuid();
                using var upload = live.Request(Post, $"/v1/sites/{site}/releases");
                upload.Headers.Add("If-None-Match", "*");
                upload.Content = new StringContent("<html>Sample</html>", Encoding.UTF8, "text/html");
                using var released = await live.Client.SendAsync(upload, Ct);
                Assert.Equal(Created, released.StatusCode);
                await live.JsonAsync(Put, $"/v1/sites/{site}/visibility", NoContent, new { isPublic = true });
                var shortLink = await live.JsonAsync(Put, $"/v1/sites/{site}/sharing", OK, new { enabled = true });
                shortPath = new Uri(shortLink.GetProperty("url").GetString()!).AbsolutePath;
                link = shortLink.GetProperty("id").GetGuid();
                await Command(source.ConnectionString, path, password, 0, "backup", archive);
                await Withdraw();
                await using var db = source.CreateContext();
                var old = await db.Set<ItemVersion>().AsNoTracking().SingleAsync(Ct);
                await Task.WhenAll(Command(source.ConnectionString, path, null, 0, "vault-rotate", "--recovery-file", rotated),
                    Call(Patch, $"items/{item}", new { title = "Newer" }, revision: 1));
                var versions = await db.Set<ItemVersion>().AsNoTracking().OrderBy(x => x.Version).ToListAsync(Ct);
                Assert.Equal(2, versions.Count);
                Assert.NotEqual(old.SlotId, versions[0].SlotId);
                Assert.Equal(old.Ciphertext, versions[0].Ciphertext);
                Assert.Equal(versions[0].SlotId, versions[1].SlotId);
                Assert.Single(Directory.GetFiles(path + ".vault-keys", "*.slot"));
                await Command(source.ConnectionString, path, null, 1, "vault-reset", "--recovery-file", original);
                await Command(source.ConnectionString, path, null, 0, "vault-reset", "--recovery-file", rotated);
                await Call(Get, "status", expected: Unauthorized);
                await Pair(source.ConnectionString, path);
                await Enable(path, PathOf("after-reset"), RandomText());
                Assert.Equal("Newer", (await Call(Get, $"items/{item}")).GetProperty("title").GetString());
            }
            Task Restore(string oldSlot, int expected) => Command(target.ConnectionString, dest, password, expected,
                "restore", archive, "--vault", "--revoke-all-sessions", "--recovery-file", oldSlot, "--new-recovery-file", fresh);
            if (OperatingSystem.IsLinux() && File.Exists("/usr/lib/postgresql/18/bin/initdb")
                && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CAIRN_TEST_PG_ADMIN_CONNECTION_STRING")))
            {
                // This role exists only in the disposable local trust-authenticated PG fixture.
                var role = $"preflight_{Guid.NewGuid():N}";
                await using var admin = new NpgsqlConnection(target.ConnectionString);
                await admin.OpenAsync(Ct);
                await using var create = new NpgsqlCommand($"CREATE ROLE {role} LOGIN NOCREATEDB", admin);
                await create.ExecuteNonQueryAsync(Ct);
                try
                {
                    var limited = new NpgsqlConnectionStringBuilder(target.ConnectionString) { Username = role };
                    await Command(limited.ConnectionString, dest, password, 1, "restore", archive, "--vault",
                        "--revoke-all-sessions", "--recovery-file", original, "--new-recovery-file", fresh);
                    Assert.False(File.Exists(Path.Combine(dest, "server.json")));
                    Assert.False(File.Exists(fresh));
                }
                finally
                {
                    await using var drop = new NpgsqlCommand($"DROP ROLE {role}", admin);
                    await drop.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }
            await Restore(rotated, 1);
            Assert.False(File.Exists(Path.Combine(dest, "server.json")));
            await Restore(original, 0);
            await using (live = await LiveCairn.StartAsync(target.ConnectionString, dest))
            {
                foreach (var url in new[] { sharePath, shortPath, $"/s/{site}/", "/_site-host/" })
                {
                    using var blocked = await live.Client.GetAsync(url, Ct);
                    Assert.Equal(NotFound, blocked.StatusCode);
                }
                await using var db = target.CreateContext();
                Assert.All(await db.WebSessions.ToListAsync(Ct), x => Assert.NotNull(x.RevokedAt));
                var binding = await db.Set<ConsumerBinding>().SingleAsync(Ct);
                Assert.Equal("Disabled", binding.Source);
                Assert.True(binding.RecoveryIsolated);
                Assert.Equal(2, (await db.Set<VaultState>().SingleAsync(Ct)).Generation);
                await Pair(target.ConnectionString, dest);
                await Command(target.ConnectionString, dest, null, 1, "vault-open-public", "--reviewed");
                await Enable(dest, PathOf("new-copy"), RandomText());
                var revealed = await Call(Post, $"items/{item}/field-actions", new { action = "reveal", version = 1, field = "token" });
                Assert.True(token == revealed.GetProperty("value").GetString());
                await Call(Patch, $"items/{item}", new { title = "Recovered" }, revision: 1);
                var versions = await db.Set<ItemVersion>().ToListAsync(Ct);
                Assert.Equal(2, versions.Select(x => Convert.ToHexString(x.WrapNonce)).Distinct().Count());
                Assert.Single(versions.Select(x => x.SlotId).Distinct());
                await Withdraw();
                await Command(target.ConnectionString, dest, null, 0, "vault-open-public", "--reviewed");
            }
            await using (live = await LiveCairn.StartAsync(target.ConnectionString, dest))
            {
                await live.BootstrapAsync();
                Assert.False((await Call(Get, "status")).GetProperty("recoveryIsolated").GetBoolean());
                using var visitor = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = live.Client.BaseAddress };
                foreach (var url in new[] { sharePath, shortPath, $"/s/{site}/" })
                {
                    using var disabled = await visitor.GetAsync(url, Ct);
                    Assert.NotEqual(OK, disabled.StatusCode);
                }
                await using var db = target.CreateContext();
                Assert.Equal("Disabled", (await db.Set<ConsumerBinding>().SingleAsync(Ct)).Source);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PreConsumerArchiveUpgradeAndExplicitRecoveryDiverge()
    {
        await using var source = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var target = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-vault-legacy-");
        var path = Path.Combine(root.FullName, "data");
        var dest = Path.Combine(root.FullName, "target");
        var archive = Path.Combine(root.FullName, "legacy");
        try
        {
            await using (live = await LiveCairn.StartAsync(source.ConnectionString, path)) { }
            await using (var old = source.CreateContext())
            {
                var beforeBinding = old.Database.GetMigrations().TakeWhile(x => !x.EndsWith("_VaultRecovery", StringComparison.Ordinal)).Last();
                await old.GetService<IMigrator>().MigrateAsync(beforeBinding, Ct);
                var storage = new ServerStorage(path, Path.Combine(path, "blobs"), source.ConnectionString, false);
                await new BackupStore(storage, new WriteFreeze(), new ConfigurationBuilder().Build()).BackupAsync(archive, null, Ct);
            }
            await using (live = await LiveCairn.StartAsync(source.ConnectionString, path))
            {
                await using var db = source.CreateContext();
                Assert.Equal("Legacy", (await db.Set<ConsumerBinding>().SingleAsync(Ct)).Source);
            }
            await Command(target.ConnectionString, dest, null, 0, "restore", archive, "--vault", "--revoke-all-sessions");
            for (int i = 0; i < 2; i++)
            {
                await using var db = target.CreateContext();
                Assert.Equal("Disabled", (await db.Set<ConsumerBinding>().SingleAsync(Ct)).Source);
                await using var recovered = await LiveCairn.StartAsync(target.ConnectionString, dest, configure: start =>
                {
                    start.Environment["DEEPSEEK_API_KEY"] = RandomText();
                    start.Environment["DeepSeek__ApiKey"] = RandomText();
                });
                Assert.Empty(await db.ModelCallAttempts.Where(x => x.Outcome != "skipped_before_send").ToListAsync(Ct));
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnissuedSetupRestoresWithoutVault(bool cancel)
    {
        await using var source = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var target = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-unissued-");
        var path = Path.Combine(root.FullName, "source");
        var dest = Path.Combine(root.FullName, "target");
        var archive = Path.Combine(root.FullName, "snapshot");
        try
        {
            await using (live = await LiveCairn.StartAsync(source.ConnectionString, path))
            {
                await live.BootstrapAsync();
                await Call(Post, "setup-intents");
                await using var db = source.CreateContext();
                Assert.Null((await db.Set<VaultState>().SingleAsync(Ct)).SlotId);
                if (cancel) await Command(source.ConnectionString, path, null, 0, "vault-cancel");
                else Assert.Equal(1, await db.Set<SetupIntent>().ExecuteUpdateAsync(
                    s => s.SetProperty(i => i.ExpiresAt, DateTimeOffset.UnixEpoch), Ct));
                await Command(source.ConnectionString, path, null, 0, "backup", archive);
            }
            await Command(target.ConnectionString, dest, null, 0, "restore", archive, "--vault", "--revoke-all-sessions");
            await using (live = await LiveCairn.StartAsync(target.ConnectionString, dest))
            {
                await Pair(target.ConnectionString, dest);
                Assert.True((await Call(Get, "status")).GetProperty("recoveryIsolated").GetBoolean());
                await Command(target.ConnectionString, dest, null, 0, "vault-open-public", "--reviewed");
            }
            await using (live = await LiveCairn.StartAsync(target.ConnectionString, dest))
            {
                await live.BootstrapAsync();
                var status = await Call(Get, "status");
                Assert.False(status.GetProperty("recoveryIsolated").GetBoolean());
                Assert.Equal("uninitialized", status.GetProperty("state").GetString());
                await using var db = target.CreateContext();
                Assert.False(await db.Set<SetupIntent>().AnyAsync(Ct));
                Assert.Equal("Disabled", (await db.Set<ConsumerBinding>().SingleAsync(Ct)).Source);
            }
        }
        finally { root.Delete(true); }
    }
}

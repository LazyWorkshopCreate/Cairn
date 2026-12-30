using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Extensions;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Sites;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Vault;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static System.Net.Http.HttpMethod;
using static System.Net.HttpStatusCode;

namespace Cairn.Server.Tests;

public sealed partial class PersonalVaultTests
{
    private async Task Grant(string passphrase, Guid itemId, Guid? workspaceId, Guid? siteId, int uses)
    {
        var generation = (await Call(Get, "consumers/deepseek")).GetProperty("generation").GetInt64();
        var intent = new { action = "grant", generation, itemId, version = 1, workspaceId, siteId, uses, durationMinutes = 60 };
        var challengeId = (await Call(Post, "challenges", intent)).GetProperty("challengeId").GetGuid();
        var proof = new { intent.action, generation, itemId, intent.version, workspaceId, siteId, uses, intent.durationMinutes, challengeId, passphrase };
        await Call(Post, "consumers/deepseek/grants", proof with { uses = uses + 1 }, PreconditionRequired);
        await Call(Post, "consumers/deepseek/grants", proof, NoContent);
        await Call(Post, "consumers/deepseek/grants", proof, Conflict);
        var current = await Call(Get, "consumers/deepseek");
        Assert.Equal("VaultManaged", current.GetProperty("source").GetString());
        Assert.Equal(uses, current.GetProperty("grant").GetProperty("remaining").GetInt32());
        Assert.Equal("active", current.GetProperty("grant").GetProperty("status").GetString());
    }

    [Fact]
    public async Task GrantBindingStopAndRevocation()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-binding-");
        var path = Path.Combine(root.FullName, "data");
        var passphrase = RandomText();
        try
        {
            await using var server = live = await LiveCairn.StartAsync(database.ConnectionString, path);
            await live.BootstrapAsync();
            await Enable(path, Path.Combine(root.FullName, "media"), passphrase);
            var workspace = (await live.JsonAsync(Get, "/v1/workspaces", OK)).GetProperty("defaultWorkspaceId").GetGuid();
            var item = (await Call(Post, "items", new { title = "Credential", type = "token", fields = new { token = RandomText() } }))
                .GetProperty("itemId").GetGuid();
            await Grant(passphrase, item, workspace, null, 3);
            await Call(Post, "lock", expected: NoContent);
            handle = (await Call(Post, "unlock", new { passphrase })).GetProperty("handle").GetString();
            Assert.Equal("active", (await Call(Get, "consumers/deepseek")).GetProperty("grant").GetProperty("status").GetString());
            await Call(Post, "consumers/stop", expected: NoContent);
            var stopped = await Call(Get, "consumers/deepseek");
            Assert.Equal("Disabled", stopped.GetProperty("source").GetString());
            var generation = stopped.GetProperty("generation").GetInt64();
            var challenge = await Call(Post, "challenges", new { action = "source", generation, source = "Legacy" });
            await Call(Post, "consumers/deepseek/source", new { action = "source", generation, source = "Legacy",
                passphrase, challengeId = challenge.GetProperty("challengeId") }, NoContent);
            Assert.Equal("Legacy", (await Call(Get, "consumers/deepseek")).GetProperty("source").GetString());
            await Grant(passphrase, item, workspace, null, 2);
            await Grant(passphrase, item, workspace, null, 3);
            await Call(Delete, $"items/{item}", revision: 1);
            await Call(Post, $"items/{item}/restore", revision: 2);
            Assert.Equal("revoked", (await Call(Get, "consumers/deepseek")).GetProperty("grant").GetProperty("status").GetString());
            await Grant(passphrase, item, workspace, null, 4);
            await live.JsonAsync(Post, "/v1/auth/logout", NoContent);
            await using var db = database.CreateContext();
            Assert.All(await db.Set<ConsumerGrant>().ToListAsync(Ct), g => Assert.True(g.Revoked));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DisabledItemsPauseConsumersAndVersionDiffStaysValueFree()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-disabled-");
        var path = Path.Combine(root.FullName, "data");
        var passphrase = RandomText();
        var first = RandomText();
        var second = RandomText();
        var notes = RandomText();
        try
        {
            await using var server = live = await LiveCairn.StartAsync(database.ConnectionString, path);
            await live.BootstrapAsync();
            await Enable(path, Path.Combine(root.FullName, "media"), passphrase);
            var workspace = (await live.JsonAsync(Get, "/v1/workspaces", OK)).GetProperty("defaultWorkspaceId").GetGuid();
            var item = (await Call(Post, "items", new { title = "Credential", type = "token", fields = new { token = first, notes } }))
                .GetProperty("itemId").GetGuid();
            await Grant(passphrase, item, workspace, null, 3);

            await Call(Post, $"items/{item}/enable", expected: Conflict, revision: 1);
            await Call(Post, $"items/{item}/disable", expected: PreconditionRequired);
            await Call(Post, $"items/{item}/disable", revision: 1);
            await Call(Post, $"items/{item}/disable", expected: Conflict, revision: 2);
            var disabled = await Call(Get, $"items/{item}");
            Assert.Equal("active", disabled.GetProperty("state").GetString());
            Assert.NotEqual(JsonValueKind.Null, disabled.GetProperty("disabledAt").ValueKind);
            Assert.Equal("revoked", (await Call(Get, "consumers/deepseek")).GetProperty("grant").GetProperty("status").GetString());
            var generation = (await Call(Get, "consumers/deepseek")).GetProperty("generation").GetInt64();
            var intent = new { action = "grant", generation, itemId = item, version = 1, workspaceId = workspace, uses = 1, durationMinutes = 60 };
            var challengeId = (await Call(Post, "challenges", intent)).GetProperty("challengeId").GetGuid();
            Assert.Equal("item_disabled", (await Call(Post, "consumers/deepseek/grants", new { intent.action, generation,
                intent.itemId, intent.version, intent.workspaceId, intent.uses, intent.durationMinutes, challengeId, passphrase },
                Conflict)).GetProperty("code").GetString());
            Assert.Equal(first, (await Call(Post, $"items/{item}/field-actions", new { version = 1, field = "token", action = "reveal" }))
                .GetProperty("value").GetString());

            await Call(Post, $"items/{item}/enable", revision: 2);
            Assert.Equal(JsonValueKind.Null, (await Call(Get, $"items/{item}")).GetProperty("disabledAt").ValueKind);
            await Grant(passphrase, item, workspace, null, 2);

            await Call(Post, $"items/{item}/versions", new { fields = new { token = second } }, revision: 3);
            await Call(Get, $"items/{item}/versions/2/diff", expected: BadRequest);
            await Call(Get, $"items/{item}/versions/9/diff", expected: NotFound);
            var diff = await Call(Get, $"items/{item}/versions/1/diff");
            Assert.Equal(1, diff.GetProperty("baseVersion").GetInt32());
            Assert.Equal(2, diff.GetProperty("targetVersion").GetInt32());
            var statuses = diff.GetProperty("fields").EnumerateArray()
                .ToDictionary(f => f.GetProperty("field").GetString()!, f => f.GetProperty("status").GetString());
            Assert.Equal(new Dictionary<string, string?> { ["title"] = "unchanged", ["folder"] = "unchanged",
                ["tags"] = "unchanged", ["notes"] = "unchanged", ["token"] = "changed" }, statuses);
            var raw = diff.GetRawText();
            foreach (var secret in new[] { first, second, notes }) Assert.DoesNotContain(secret, raw);
            Assert.Equal("changed", (await Call(Get, $"items/{item}/versions/2/diff?target=1")).GetProperty("fields")
                .EnumerateArray().Single(f => f.GetProperty("field").GetString() == "token").GetProperty("status").GetString());

            await using var db = database.CreateContext();
            var actions = await db.Set<VaultAudit>().Where(a => a.ItemId == item).Select(a => a.Action).ToListAsync(Ct);
            Assert.Contains("disable_item", actions);
            Assert.Contains("enable_item", actions);
            Assert.Contains("diff", actions);
        }
        finally { root.Delete(true); }
    }

    private sealed class ControlledTransport(string token) : HttpMessageHandler
    {
        internal int Calls;
        internal bool Echo;
        internal bool Hold;
        internal bool Correct = true;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            var json = JsonSerializer.Deserialize<JsonElement>(body);
            var text = json.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Correct &= request.RequestUri?.AbsoluteUri == "https://api.deepseek.com/chat/completions"
                && request.Method == Post && request.Headers.Authorization?.Parameter == token
                && request.Headers.Authorization.Scheme == "Bearer" && !body.Contains(token)
                && text.Length <= 20000 && text.Contains("orchard") && !text.Contains("<html>");
            if (Hold)
            {
                Started.TrySetResult();
                await Finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            var payload = JsonSerializer.Serialize(new { summary = Echo ? token : "An orchard overview",
                tags = new[] { "fruit" }, security = new { riskLevel = "none", categories = Array.Empty<string>(), findings = Array.Empty<string>() } });
            return new HttpResponseMessage(OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { finish_reason = "stop", message = new { content = payload } } } })
            };
        }
    }

    private static ServiceProvider Workers(string connection, string path, ControlledTransport transport, TimeProvider? clock = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Blob:RootPath"] = Path.Combine(path, "blobs"),
            ["Archive:RootPath"] = Path.Combine(path, "archives"),
            ["DeepSeek:ApiKey"] = RandomText(),
            ["Indexing:QuietPeriodSeconds"] = "0",
            ["Indexing:MaxAttempts"] = "1"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        if (clock != null) services.AddSingleton(clock);
        services.AddSingleton(new ServerStorage(path, Path.Combine(path, "blobs"), connection, false));
        services.AddSingleton(ServerInstanceSettings.Read(path));
        services.AddSingleton<VaultRuntime>();
        services.AddSingleton<VaultKeys>();
        services.AddSingleton<VaultPolicy>();
        services.AddScoped<VaultMaintenance>();
        services.AddSingleton(NpgsqlDataSource.Create(connection));
        services.AddDbContext<CairnDbContext>(options => options.UseNpgsql(connection).UseOpenIddict());
        services.AddCairnModules(config);
        services.AddHttpClient("DeepSeek").ConfigurePrimaryHttpMessageHandler(() => transport);
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> Document(ServiceProvider provider, Guid workspace, string text)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
        var parent = await db.FileNodes.SingleAsync(n => n.WorkspaceId == workspace && n.ParentId == null, Ct);
        var data = Encoding.UTF8.GetBytes(text);
        var blob = scope.ServiceProvider.GetRequiredService<IImmutableBlobStore>();
        var result = await scope.ServiceProvider.GetRequiredService<FileRevisionWriter>().CreateNewNodeAsync(workspace, null,
            parent.Id, Guid.NewGuid() + ".md", FileNodeKind.Markdown, "text/markdown", data.Length,
            Convert.ToHexStringLower(SHA256.HashData(data)), LocalOwner.OwnerId, new ClaimsPrincipal(),
            (key, ct) => blob.PutAsync(key, data, ct), Ct);
        Assert.Equal(CreateNodeStatus.Created, result.Status);
        return result.Node!.Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedWorkerBudgetEchoAndLateResponse(bool stopDuringSend)
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-model-");
        var path = Path.Combine(root.FullName, "data");
        var token = RandomText();
        var passphrase = RandomText();
        Guid workspace, other;
        var earlier = Guid.NewGuid();
        var revision = Guid.NewGuid();
        try
        {
            // No document is written while the real host runs. All jobs below run
            // after shutdown, with the production client bound to an in-memory handler.
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path))
            {
                await live.BootstrapAsync();
                await Enable(path, Path.Combine(root.FullName, "offline"), passphrase);
                workspace = (await live.JsonAsync(Get, "/v1/workspaces", OK)).GetProperty("defaultWorkspaceId").GetGuid();
                other = (await live.JsonAsync(Post, "/v1/workspaces", Created, new { name = "Other" })).GetProperty("id").GetGuid();
                var item = (await Call(Post, "items", new { type = "token", title = "API", fields = new { token } })).GetProperty("itemId").GetGuid();
                await Grant(passphrase, item, workspace, null, 2);
                await using var stamps = database.CreateContext();
                await ConsumerWork.Stamp(stamps, earlier, revision, workspace, Ct);
                Assert.True(await stamps.Set<ConsumerWork>().AnyAsync(w => w.ResourceId == earlier, Ct));
                await Grant(passphrase, item, workspace, null, 2);
            }
            var handler = new ControlledTransport(token);
            await using var provider = Workers(database.ConnectionString, path, handler);
            await using var db = database.CreateContext();
            await provider.GetRequiredService<VaultPolicy>().InitializeAsync(db, Ct);
            await using (var check = provider.CreateAsyncScope())
                Assert.False(await SummaryAdmission.EligibleAsync(check.ServiceProvider, earlier, revision, Ct));
            var fast = ActivatorUtilities.CreateInstance<FileLexicalIndexWorker>(provider);
            var slow = ActivatorUtilities.CreateInstance<FileEnrichmentWorker>(provider);
            await Document(provider, other, "outside");
            Assert.True(await fast.ProcessOnceAsync(Ct));
            Assert.False(await slow.ProcessOnceAsync(Ct));
            await Document(provider, workspace, "<script>alert(1)</script>");
            Assert.True(await fast.ProcessOnceAsync(Ct));
            Assert.False(await slow.ProcessOnceAsync(Ct));
            Assert.Equal(0, handler.Calls);
            var first = await Document(provider, workspace, "The orchard. " + new string('x', 21000));
            Assert.True(await fast.ProcessOnceAsync(Ct));
            Assert.True(await slow.ProcessOnceAsync(Ct));
            var projection = await db.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == first, Ct);
            Assert.Equal("An orchard overview", projection.Summary);
            Assert.Contains("fruit", projection.Tags);
            Assert.Equal("none", projection.SecurityRiskLevel);
            Assert.Equal(1, handler.Calls);
            Assert.True(handler.Correct);
            handler.Echo = !stopDuringSend;
            handler.Hold = stopDuringSend;
            var last = await Document(provider, workspace, "Another orchard.");
            Assert.True(await fast.ProcessOnceAsync(Ct));
            var pending = slow.ProcessOnceAsync(Ct);
            if (stopDuringSend)
            {
                await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
                await using var scope = provider.CreateAsyncScope();
                var stop = scope.ServiceProvider.GetRequiredService<VaultMaintenance>();
                Assert.True((await stop.ExecuteAsync(new ControlRequest("vault-stop"), Ct)).Ok);
                handler.Finish.TrySetResult();
            }
            Assert.True(await pending);
            Assert.Equal(2, handler.Calls);
            Assert.True(handler.Correct);
            if (!stopDuringSend)
                Assert.True(await db.ModelCallAttempts.AnyAsync(a => a.Outcome == "failed"
                    && a.ErrorCode == "model_invalid_output" && a.UpstreamStatusCode == 200, Ct));
            var grants = await db.Set<ConsumerGrant>().OrderBy(g => g.Generation).ToListAsync(Ct);
            Assert.Equal(2, grants.Count);
            Assert.True(grants[0].Revoked);
            Assert.Equal(2, grants[0].Remaining);
            Assert.Equal(0, grants[1].Remaining);
            Assert.Null((await db.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == last, Ct)).Summary);
            Assert.True(await db.FileSearchChunks.AnyAsync(x => x.FileNodeId == last, Ct));
            await Document(provider, workspace, "Unsent orchard.");
            Assert.True(await fast.ProcessOnceAsync(Ct));
            Assert.False(await slow.ProcessOnceAsync(Ct));
            Assert.Equal(2, handler.Calls);
            Assert.Equal(2, await db.Set<VaultAudit>().CountAsync(x => x.Action == "dispatch", Ct));
        }
        finally { root.Delete(true); }
    }

    private static async Task PublishSite(ServiceProvider provider, CairnDbContext db, Guid site, bool stamp)
    {
        var id = Guid.NewGuid();
        var data = Encoding.UTF8.GetBytes($"<html><body><p>New orchard publication {id:N}</p></body></html>");
        var key = $"site/{site:N}/{id:N}/{Guid.NewGuid():N}";
        await provider.GetRequiredService<IImmutableBlobStore>().PutAsync(key, data, Ct);
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        db.SiteReleases.Add(new SiteRelease { Id = id, SiteId = site, AuthorUserId = LocalOwner.OwnerId, CreatedAt = DateTimeOffset.UtcNow });
        db.SiteAssets.Add(new SiteAsset { SiteReleaseId = id, Path = "index.html", NormalizedPath = "INDEX.HTML", BlobKey = key,
            ContentType = "text/html", Length = data.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(data)) });
        await db.SaveChangesAsync(Ct);
        await db.Sites.Where(x => x.Id == site).ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentReleaseId, id), Ct);
        await SiteIndexQueue.EnqueueAsync(db, site, id, DateTimeOffset.UtcNow, TimeSpan.Zero, Ct);
        if (stamp) await ConsumerWork.Stamp(db, site, id, null, Ct);
        await tx.CommitAsync(Ct);
        Assert.True(await ActivatorUtilities.CreateInstance<SiteLexicalIndexWorker>(provider).ProcessOnceAsync(Ct));
    }

    private sealed class GrantClock : TimeProvider
    {
        internal DateTimeOffset? Fixed;
        public override DateTimeOffset GetUtcNow() => Fixed ?? DateTimeOffset.UtcNow;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GrantDeadlineDuringIndexLock(bool site, bool expire)
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-deadline-");
        var path = Path.Combine(root.FullName, "data");
        var token = RandomText();
        var passphrase = RandomText();
        Guid scope;
        try
        {
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path))
            {
                await live.BootstrapAsync();
                await Enable(path, Path.Combine(root.FullName, "recovery"), passphrase);
                scope = site
                    ? (await live.JsonAsync(Post, "/v1/sites", Created, new { title = "Private" })).GetProperty("id").GetGuid()
                    : (await live.JsonAsync(Get, "/v1/workspaces", OK)).GetProperty("defaultWorkspaceId").GetGuid();
                var item = (await Call(Post, "items", new { type = "token", title = "API", fields = new { token } })).GetProperty("itemId").GetGuid();
                await Grant(passphrase, item, site ? null : scope, site ? scope : null, 1);
            }

            var clock = new GrantClock();
            var handler = new ControlledTransport(token) { Hold = true };
            await using var provider = Workers(database.ConnectionString, path, handler, clock);
            await using var db = database.CreateContext();
            await provider.GetRequiredService<VaultPolicy>().InitializeAsync(db, Ct);
            var deadline = (await db.Set<ConsumerGrant>().AsNoTracking().SingleAsync(Ct)).ExpiresAt;
            Guid resource = scope;
            Task<bool> pending;
            if (site)
            {
                await PublishSite(provider, db, scope, true);
                pending = ActivatorUtilities.CreateInstance<SiteEnrichmentWorker>(provider).ProcessOnceAsync(Ct);
            }
            else
            {
                resource = await Document(provider, scope, "Fresh orchard.");
                Assert.True(await ActivatorUtilities.CreateInstance<FileLexicalIndexWorker>(provider).ProcessOnceAsync(Ct));
                pending = ActivatorUtilities.CreateInstance<FileEnrichmentWorker>(provider).ProcessOnceAsync(Ct);
            }
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Task<string> Snapshot() => db.Database.SqlQuery<string>($"""
                SELECT jsonb_build_array(to_jsonb(d), to_jsonb(f), to_jsonb(s),
                    (SELECT jsonb_agg(to_jsonb(c) ORDER BY c."Id") FROM file_search_chunks c WHERE c."FileNodeId" = {resource}),
                    (SELECT jsonb_agg(to_jsonb(c) ORDER BY c."Id") FROM site_search_chunks c WHERE c."SiteId" = {resource}))::text AS "Value"
                FROM search_documents d
                LEFT JOIN file_search_projections f ON f."FileNodeId" = d."ResourceId"
                LEFT JOIN site_search_projections s ON s."SiteId" = d."ResourceId"
                WHERE d."ResourceId" = {resource}
                """).SingleAsync(Ct);
            var before = await Snapshot();
            await using (var tx = await db.Database.BeginTransactionAsync(Ct))
            {
                if (site) await SiteLexicalIndexWorker.LockSiteAsync(db, scope, Ct);
                else await FileSearchChunkMaintenance.LockWorkspaceAsync(db, scope, Ct);
                handler.Finish.TrySetResult();
                // Advance only after PostgreSQL confirms this transaction is blocking the writer.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                while (!await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                        AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                    """).SingleAsync(timeout.Token))
                    await Task.Delay(10, timeout.Token);
                clock.Fixed = expire ? deadline : deadline.AddSeconds(-1);
                await tx.CommitAsync(Ct);
            }
            Assert.True(await pending);
            Assert.Equal(1, handler.Calls);
            Assert.Equal(0, (await db.Set<ConsumerGrant>().AsNoTracking().SingleAsync(Ct)).Remaining);
            Assert.Equal("succeeded", (await db.ModelCallAttempts.SingleAsync(Ct)).Outcome);
            var after = await Snapshot();
            if (expire) Assert.Equal(before, after);
            else
            {
                Assert.Contains("An orchard overview", after);
                Assert.Contains("fruit", (await db.SearchDocuments.SingleAsync(d => d.ResourceId == resource, Ct)).Tags);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SiteGrantOnlyNewReleasesWithCurrentKeyAndLiveBudget()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-site-grant-");
        var path = Path.Combine(root.FullName, "data");
        var token = RandomText();
        var passphrase = RandomText();
        Guid site;
        try
        {
            await using (live = await LiveCairn.StartAsync(database.ConnectionString, path))
            {
                await live.BootstrapAsync();
                await Enable(path, Path.Combine(root.FullName, "recovery"), passphrase);
                site = (await live.JsonAsync(Post, "/v1/sites", Created, new { title = "Private scope" })).GetProperty("id").GetGuid();
                var item = (await Call(Post, "items", new { type = "token", title = "API", fields = new { token } })).GetProperty("itemId").GetGuid();
                await Grant(passphrase, item, null, site, 5);
            }
            var handler = new ControlledTransport(token);
            await using var provider = Workers(database.ConnectionString, path, handler);
            await using var db = database.CreateContext();
            await provider.GetRequiredService<VaultPolicy>().InitializeAsync(db, Ct);
            var slow = ActivatorUtilities.CreateInstance<SiteEnrichmentWorker>(provider);
            Task Publish(bool stamp) => PublishSite(provider, db, site, stamp);
            await Publish(false);
            Assert.False(await slow.ProcessOnceAsync(Ct));
            await Publish(true);
            Assert.True(await slow.ProcessOnceAsync(Ct));
            Assert.True(handler.Correct);
            Assert.Equal(1, handler.Calls);
            var summary = await db.SiteSearchProjections.AsNoTracking().SingleAsync(Ct);
            Assert.Equal("An orchard overview", summary.Summary);
            Assert.Contains("fruit", summary.Tags);
            Assert.Empty(await db.Set<ConsumerWork>().ToListAsync(Ct));
            await Publish(true);
            var slot = Directory.GetFiles(path + ".vault-keys", "*.slot").Single();
            var attempts = await db.ModelCallAttempts.Select(a => a.Id).ToListAsync(Ct);
            File.Move(slot, slot + ".offline");
            Assert.True(await slow.ProcessOnceAsync(Ct));
            File.Move(slot + ".offline", slot);
            var skipped = await db.ModelCallAttempts.SingleAsync(a => !attempts.Contains(a.Id), Ct);
            Assert.Equal("skipped_before_send", skipped.Outcome);
            Assert.Equal("model_not_configured", skipped.ErrorCode);
            Assert.Equal("not_applicable", skipped.UsageSource);
            Assert.Null(skipped.UpstreamStatusCode);
            Assert.Null(skipped.TotalTokens);
            Assert.Equal(EnrichmentState.Skipped, (await db.SiteSearchProjections.AsNoTracking().SingleAsync(Ct)).EnrichmentState);
            Assert.Equal(1, handler.Calls);
            await Publish(true);
            await db.Set<ConsumerGrant>().ExecuteUpdateAsync(s => s.SetProperty(g => g.ExpiresAt, DateTimeOffset.UnixEpoch), Ct);
            Assert.True(await slow.ProcessOnceAsync(Ct));
            Assert.Equal(1, handler.Calls);
            Assert.Equal(4, (await db.Set<ConsumerGrant>().SingleAsync(Ct)).Remaining);
        }
        finally { root.Delete(true); }
    }
}

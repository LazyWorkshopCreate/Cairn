using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Tasks;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tests;

public sealed partial class S1LiveTests(SharedPostgresFixture postgres)
{
    private const string Tail = "quartzneedle987";

    [Fact]
    public async Task ColdStartAndRestartThenExerciseThePersonalWorkbench()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-live-");
        try
        {
            Guid defaultWorkspace;
            Guid instanceId;
            int port;
            await using (var first = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName))
            {
                using var anonymous = await first.Client.GetAsync("/v1/search?q=anything", ct);
                Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
                using var proxied = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
                proxied.Headers.Add("Sec-Fetch-Site", "same-origin");
                proxied.Headers.Add("X-Forwarded-For", "192.0.2.1");
                using var rejected = await first.Client.SendAsync(proxied, ct);
                Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
                await first.BootstrapAsync();
                defaultWorkspace = await AssertSeedAsync(first, database);
                var settings = ServerSettings(directory.FullName);
                instanceId = settings.GetProperty("instanceId").GetGuid();
                port = settings.GetProperty("port").GetInt32();
                Assert.Equal(first.Client.BaseAddress!.Port, port);
            }

            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, persistedPort: port);
            Assert.Equal(port, ServerSettings(directory.FullName).GetProperty("port").GetInt32());
            await live.BootstrapAsync();
            Assert.Equal(defaultWorkspace, await AssertSeedAsync(live, database));
            Assert.Equal(instanceId, ServerSettings(directory.FullName).GetProperty("instanceId").GetGuid());
            var second = await live.JsonAsync(HttpMethod.Post, "/v1/workspaces", HttpStatusCode.Created, new { name = "Research notebook" });
            var workspaceId = second.GetProperty("id").GetGuid();
            await live.JsonAsync(HttpMethod.Put, $"/v1/workspaces/{workspaceId}/default", HttpStatusCode.NoContent);
            var list = await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
            Assert.Equal(workspaceId, list.GetProperty("defaultWorkspaceId").GetGuid());
            Assert.Equal(2, list.GetProperty("workspaces").GetArrayLength());
            await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{workspaceId}/archive", HttpStatusCode.Conflict);
            await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{defaultWorkspace}/archive", HttpStatusCode.NoContent);

            var token = await live.MintMcpTokenAsync();
            await AssertMcpCatalogAsync(live, token);
            var parent = await CreateNoteAsync(live, workspaceId, "Parent.md", "# Parent\nReference notes.");
            var child = await CreateNoteAsync(live, workspaceId, "Parent.md/Child.md", BuildLongDocument());
            await AssertSharesAsync(live, workspaceId, parent, child);
            await AssertModelFreeSearchAsync(live, database, token, child, ct);
            var (site, currentRelease) = await AssertSitesAsync(live, token);
            await AssertTrackingAndAnalyticsAsync(live, database, workspaceId, parent, child, site, currentRelease, ct);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static JsonElement ServerSettings(string directory)
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "server.json")));
        return settings.RootElement.Clone();
    }

    [Fact]
    public async Task OidcModeExitsBeforeCreatingTheDataDirectory()
    {
        var directory = Directory.CreateTempSubdirectory("cairn-oidc-");
        try
        {
            var child = Path.Combine(directory.FullName, "unused");
            var start = LiveCairn.CreateStart("Host=127.0.0.1;Port=1", child, SharedPostgresFixture.FreePort(), "PersonalOidc");
            start.Environment["Auth__Oidc__Authority"] = "";
            start.Environment["Auth__Oidc__ClientId"] = "";
            start.Environment["Auth__Oidc__OwnerSubject"] = "";
            start.Environment["Auth__Oidc__OwnerEmail"] = "";
            using var process = Process.Start(start)!;
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("Auth:Oidc:Authority", await stderr);
            Assert.False(Directory.Exists(child));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PostgresBackupRestoresTheFrozenSchemaAndSeededRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var source = await postgres.RentEmptyDatabaseAsync(ct);
        await using var target = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-restore-");
        try
        {
            Guid id;
            await using (var live = await LiveCairn.StartAsync(source.ConnectionString, directory.FullName))
            {
                await live.BootstrapAsync();
                id = await AssertSeedAsync(live, source);
            }
            await postgres.RestoreBackupAsync(source, target, ct);
            await using var db = target.CreateContext();
            Assert.Equal(id, (await db.Owners.SingleAsync(ct)).DefaultWorkspaceId);
            Assert.Equal(21, await db.AgentRuleTemplates.CountAsync(ct));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<Guid> AssertSeedAsync(LiveCairn live, SharedPostgresFixture.TestDatabase database)
    {
        var ct = TestContext.Current.CancellationToken;
        var workspaces = await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
        var id = workspaces.GetProperty("defaultWorkspaceId").GetGuid();
        Assert.Equal(id, Assert.Single(workspaces.GetProperty("workspaces").EnumerateArray()).GetProperty("id").GetGuid());
        await using var db = database.CreateContext();
        Assert.Equal(LocalOwner.OwnerId, (await db.Owners.SingleAsync(ct)).Id);
        var root = await db.FileNodes.SingleAsync(ct);
        Assert.Equal(id, root.WorkspaceId);
        Assert.Equal("", root.Name);

        var seeded = await db.AgentRuleTemplates.ToDictionaryAsync(row => row.TemplateKey!, ct);
        Assert.Equal(BuiltInAgentRuleTemplates.All.Keys.Order(), seeded.Keys.Order());
        foreach (var (key, item) in BuiltInAgentRuleTemplates.All)
        {
            Assert.Equal(item.ResourceKind, seeded[key].ResourceKind);
            Assert.Equal(item.Content, seeded[key].Content);
            Assert.True(seeded[key].IsBuiltIn);
        }
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        Assert.Contains("20261216104139_InitialPersonalSchema", applied);
        Assert.Contains(applied, id => id.EndsWith("_AddSearchAndWorkerEfficiencyIndexes", StringComparison.Ordinal));
        Assert.Contains(applied, id => id.EndsWith("_AddDualLaneIndexingStates", StringComparison.Ordinal));
        Assert.Contains(applied, id => id.EndsWith("_AddTokenizedVectorsAndSiteSearchChunks", StringComparison.Ordinal));
        Assert.Contains(applied, id => id.EndsWith("_AddSearchDocumentsProjection", StringComparison.Ordinal));
        Assert.Equal(4, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM "OpenIddictApplications" """).SingleAsync(ct));
        return id;
    }

    private static async Task<Guid> CreateNoteAsync(LiveCairn live, Guid workspaceId, string path, string body)
    {
        using var request = live.Request(HttpMethod.Put, $"/v1/workspaces/{workspaceId}/files/{path}");
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        request.Content = new StringContent(body, Encoding.UTF8, "text/markdown");
        using var response = await live.Client.SendAsync(request);
        return (await LiveCairn.ReadJsonAsync(response, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    private static async Task AssertSharesAsync(LiveCairn live, Guid workspace, Guid parent, Guid child)
    {
        var all = await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{workspace}/shares", HttpStatusCode.Created, new { });
        Assert.True(all.GetProperty("includeSubpages").GetBoolean());
        var allUrl = all.GetProperty("url").GetString()!;
        Assert.Contains("Research notebook", await live.Client.GetStringAsync(allUrl));
        Assert.Contains("Parent.md", await live.Client.GetStringAsync(allUrl));
        Assert.Contains("Child.md", await live.Client.GetStringAsync($"{allUrl}/nodes/{parent}"));
        Assert.Contains("srcdoc=", await live.Client.GetStringAsync($"{allUrl}/nodes/{child}"));
        var path = $"/v1/workspaces/{workspace}/files/nodes/{parent}/shares";
        var subtree = await live.JsonAsync(HttpMethod.Post, path, HttpStatusCode.Created, new { includeSubpages = true });
        var subtreeUrl = subtree.GetProperty("url").GetString();
        Assert.Contains("Child.md", await live.Client.GetStringAsync($"{subtreeUrl}/nodes/{child}"));
        var single = await live.JsonAsync(HttpMethod.Post, path, HttpStatusCode.Created, new { includeSubpages = false });
        var singleUrl = single.GetProperty("url").GetString();
        using var denied = await live.Client.GetAsync($"{singleUrl}/nodes/{child}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var links = await live.JsonAsync(HttpMethod.Get, "/v1/shares", HttpStatusCode.OK);
        Assert.Equal(3, links.GetArrayLength());
        await live.JsonAsync(HttpMethod.Put, $"/v1/shares/{single.GetProperty("id").GetGuid()}/state",
            HttpStatusCode.OK, new { state = "paused" });
        using var paused = await live.Client.GetAsync(singleUrl);
        Assert.Equal(HttpStatusCode.NotFound, paused.StatusCode);
    }

    private static string BuildLongDocument()
    {
        var document = new StringBuilder();
        for (var i = 0; i <= MarkdownHtmlChunker.MaxChunks; i++)
            document.Append("## Entry ").Append(i).Append("\n\n")
                .Append(new string('x', 180)).Append("\n\n");
        document.Append("## Tail\n\n").Append(Tail);
        return document.ToString();
    }

    private static async Task AssertModelFreeSearchAsync(LiveCairn live, SharedPostgresFixture.TestDatabase database,
        string token, Guid child, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        await using var db = database.CreateContext();
        while (!await db.FileSearchChunks.AnyAsync(row => row.FileNodeId == child && row.ContentText.Contains(Tail), limit.Token))
            await Task.Delay(100, limit.Token);
        var indexed = await db.FileSearchProjections.SingleAsync(row => row.FileNodeId == child, ct);
        Assert.NotNull(indexed.SecurityScannedAt);
        var revision = await db.FileRevisions.SingleAsync(row => row.Id == indexed.TargetRevisionId, ct);
        Assert.Equal(indexed.SecurityScannedAt, revision.SecurityScannedAt);
        Assert.Equal(DeepSeekSummaryClient.PolicyVersion, revision.SecurityPolicyVersion);
        Assert.Equal(ContentSecurityScanner.RiskNone, revision.SecurityRiskLevel);
        Assert.Equal(MarkdownHtmlChunker.MaxChunks, await db.FileSearchChunks.CountAsync(row => row.FileNodeId == child, ct));
        Assert.Equal("model_not_configured", indexed.LastErrorCode);
        Assert.Equal(ContentSecurityScanner.RiskNone, indexed.SecurityRiskLevel);
        Assert.DoesNotContain(Tail, indexed.ExtractedText);
        var web = await live.JsonAsync(HttpMethod.Get, $"/v1/search?type=markdown&q={Tail}", HttpStatusCode.OK);
        Assert.Contains(web.GetProperty("results").EnumerateArray(), row => row.GetProperty("fileNodeId").GetGuid() == child);
        var mcp = await live.RpcAsync(token, "tools/call", new { name = "search", arguments = new { query = Tail, type = "markdown" } });
        Assert.Contains(child.ToString(), mcp.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(Guid Site, Guid Release)> AssertSitesAsync(LiveCairn live, string token)
    {
        var created = await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Personal site" });
        var site = created.GetProperty("id").GetGuid();
        var first = await PublishAsync("<html><title>First release</title><body>First release</body></html>", null);
        var second = await PublishAsync("<html><title>Second release</title><body>Second release</body></html>", first);
        await live.JsonAsync(HttpMethod.Post, $"/v1/sites/{site}/releases/{first}/restore", HttpStatusCode.NoContent,
            ifMatch: $"\"{second:N}\"");
        await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{site}/visibility", HttpStatusCode.NoContent, new { isPublic = true });
        using var published = await live.Client.GetAsync($"/s/{site}/");
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Contains("First release", await published.Content.ReadAsStringAsync());
        Assert.Contains("sandbox allow-scripts", published.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("allow-same-origin", published.Headers.GetValues("Content-Security-Policy").Single());
        var link = await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{site}/sharing", HttpStatusCode.OK,
            new { enabled = true, accessCode = "code-for-test" });
        var url = link.GetProperty("url").GetString()!;
        Assert.Contains("授权码", await live.Client.GetStringAsync(url));
        using var form = new FormUrlEncodedContent([new("code", "code-for-test")]);
        using var unlock = await live.Client.PostAsync(url, form);
        Assert.Equal(HttpStatusCode.SeeOther, unlock.StatusCode);
        var publicCookieHeader = unlock.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("cairn_public_", publicCookieHeader);
        Assert.Contains("samesite=none", publicCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", publicCookieHeader, StringComparison.OrdinalIgnoreCase);
        var publicCookie = publicCookieHeader.Split(';', 2)[0];
        using (var unlockedReq = new HttpRequestMessage(HttpMethod.Get, unlock.Headers.Location))
        {
            unlockedReq.Headers.Add("Cookie", publicCookie);
            using var unlockedPage = await live.Client.SendAsync(unlockedReq);
            Assert.Equal(HttpStatusCode.OK, unlockedPage.StatusCode);
            Assert.Contains("First release", await unlockedPage.Content.ReadAsStringAsync());
        }
        var siteResult = await live.RpcAsync(token, "tools/call", new { name = "site_get", arguments = new { siteId = site } });
        Assert.Contains("Personal site", siteResult.GetRawText());
        var linkId = link.GetProperty("id").GetGuid();
        var statePath = $"/v1/sites/{site}/public-links/{linkId}/state";
        await live.JsonAsync(HttpMethod.Put, statePath, HttpStatusCode.NoContent, new { state = "paused" });
        using (var paused = await live.Client.GetAsync(url))
            Assert.Equal(HttpStatusCode.NotFound, paused.StatusCode);
        using (var pausedReq = new HttpRequestMessage(HttpMethod.Get, unlock.Headers.Location))
        {
            pausedReq.Headers.Add("Cookie", publicCookie);
            using var pausedSession = await live.Client.SendAsync(pausedReq);
            Assert.Equal(HttpStatusCode.NotFound, pausedSession.StatusCode);
        }
        await live.JsonAsync(HttpMethod.Put, statePath, HttpStatusCode.NoContent, new { state = "active" });
        using (var activeReq = new HttpRequestMessage(HttpMethod.Get, unlock.Headers.Location))
        {
            activeReq.Headers.Add("Cookie", publicCookie);
            using var activePage = await live.Client.SendAsync(activeReq);
            Assert.Equal(HttpStatusCode.OK, activePage.StatusCode);
            Assert.Contains("First release", await activePage.Content.ReadAsStringAsync());
        }
        await live.JsonAsync(HttpMethod.Delete, $"/v1/sites/{site}/public-links/{linkId}", HttpStatusCode.NoContent);
        await live.JsonAsync(HttpMethod.Put, statePath, HttpStatusCode.NotFound, new { state = "active" });
        using (var revoked = await live.Client.GetAsync(url))
            Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        return (site, first);

        async Task<Guid> PublishAsync(string html, Guid? previous)
        {
            using var request = live.Request(HttpMethod.Post, $"/v1/sites/{site}/releases",
                previous is null ? null : $"\"{previous:N}\"");
            if (previous is null) request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            request.Content = new StringContent(html, Encoding.UTF8, "text/html");
            using var response = await live.Client.SendAsync(request);
            return (await LiveCairn.ReadJsonAsync(response, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        }
    }

    private static async Task AssertTrackingAndAnalyticsAsync(LiveCairn live, SharedPostgresFixture.TestDatabase database,
        Guid workspace, Guid parent, Guid child, Guid site, Guid siteRelease, CancellationToken ct)
    {
        var project = await live.JsonAsync(HttpMethod.Post, "/v1/projects", HttpStatusCode.Created,
            new { clientRequestId = Guid.NewGuid(), name = "Personal project", workspaceIds = new[] { workspace }, siteIds = new[] { site } });
        var projectId = project.GetProperty("projectId").GetGuid();
        var prefix = $"/v1/projects/{projectId}";
        var workflow = await live.JsonAsync(HttpMethod.Get, $"{prefix}/workflow", HttpStatusCode.OK);
        var workflowCommand = new { clientRequestId = Guid.NewGuid(), mode = "custom", presetKey = ProjectWorkflowPresets.StrictFourStateKey };
        await live.JsonAsync(HttpMethod.Put, $"{prefix}/workflow", HttpStatusCode.OK, workflowCommand, workflow.GetProperty("etag").GetString());
        await live.JsonAsync(HttpMethod.Put, $"{prefix}/workflow", HttpStatusCode.OK, workflowCommand, workflow.GetProperty("etag").GetString());

        var requirement = await live.JsonAsync(HttpMethod.Post, $"{prefix}/requirements", HttpStatusCode.Created,
            new { clientRequestId = Guid.NewGuid(), title = "Research milestone", documentReferences = new[] { new { workspaceId = workspace, nodeId = child } } });
        var requirementId = requirement.GetProperty("requirementId").GetGuid();
        var task = await live.JsonAsync(HttpMethod.Post, $"{prefix}/tasks", HttpStatusCode.Created,
            new { clientRequestId = Guid.NewGuid(), title = "Read the notebook", requirementId, estimatedPoints = 3,
                references = new[] { new { kind = "document", workspaceId = workspace, nodeId = child } } });
        var taskId = task.GetProperty("taskId").GetGuid();
        await live.JsonAsync(HttpMethod.Post, $"{prefix}/tasks", HttpStatusCode.Created,
            new { clientRequestId = Guid.NewGuid(), title = "Standalone backlog", assigneeId = (Guid?)null });
        var inProgress = await live.JsonAsync(HttpMethod.Patch, $"{prefix}/tasks/{taskId}/state", HttpStatusCode.OK,
            new { clientRequestId = Guid.NewGuid(), kind = "transition", to = "in_progress" }, task.GetProperty("etag").GetString());
        await live.JsonAsync(HttpMethod.Patch, $"{prefix}/tasks/{taskId}/state", HttpStatusCode.OK,
            new { clientRequestId = Guid.NewGuid(), kind = "transition", to = "done" }, inProgress.GetProperty("etag").GetString());

        await using var db = database.CreateContext();
        Assert.Equal(requirementId, (await db.ProjectTasks.SingleAsync(row => row.Id == taskId, ct)).RequirementId);
        Assert.Equal(1, await db.ProjectTasks.CountAsync(row => row.RequirementId == null && row.AssigneeId == null, ct));
        Assert.Equal(1, await db.AutomationCommandReceipts.CountAsync(ct));
        var resolver = new TaskReferenceResolver(db, new Cairn.Server.Projects.ProjectAccessService(db));
        Assert.True((await resolver.ResolveDocumentsAsync([(workspace, child)], LocalOwner.OwnerId, ct))[(workspace, child)].CanRead);
        var file = await db.FileNodes.SingleAsync(row => row.Id == child, ct);
        var root = await db.FileNodes.SingleAsync(row => row.WorkspaceId == workspace && row.ParentId == null, ct);
        file.ParentId = root.Id;
        await db.SaveChangesAsync(ct);
        Assert.True((await resolver.ResolveDocumentsAsync([(workspace, child)], LocalOwner.OwnerId, ct))[(workspace, child)].CanRead);
        file.ParentId = parent;
        file.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        Assert.False((await resolver.ResolveDocumentsAsync([(workspace, child)], LocalOwner.OwnerId, ct))[(workspace, child)].CanRead);
        file.DeletedAt = null;
        await db.SaveChangesAsync(ct);

        var releases = $"{prefix}/software-releases";
        var release = await live.JsonAsync(HttpMethod.Post, releases, HttpStatusCode.Created,
            new { clientRequestId = Guid.NewGuid(), component = "Notebook", version = "1.0", siteId = site });
        var releaseId = release.GetProperty("releaseId").GetGuid();
        Assert.Equal(site, (await db.SoftwareReleases.SingleAsync(row => row.Id == releaseId, ct)).SiteId);
        Assert.Equal(siteRelease, (await db.Sites.SingleAsync(row => row.Id == site, ct)).CurrentReleaseId);

        var before = await AttemptAsync(new DateTimeOffset(2026, 6, 1, 15, 59, 0, TimeSpan.Zero));
        var after = await AttemptAsync(new DateTimeOffset(2026, 6, 1, 16, 0, 0, TimeSpan.Zero));
        var analytics = $"{prefix}/analytics";
        var preview = await live.JsonAsync(HttpMethod.Post, $"{analytics}/reports/preview", HttpStatusCode.OK, new
        {
            spec = new { schemaVersion = 1, source = "releaseAttempts", metric = "attemptCount",
                groupBy = new[] { new { field = "occurredAt", grain = "day" } },
                timeRange = new { from = "2026-06-01", to = "2026-06-02" }, presentation = "line" }
        });
        var run = preview.GetProperty("runContext");
        var firstDay = await live.JsonAsync(HttpMethod.Post, $"{analytics}/reports/drilldown", HttpStatusCode.OK,
            new { runContext = run, groupKey = new { occurredAt = "2026-06-01" } });
        var secondDay = await live.JsonAsync(HttpMethod.Post, $"{analytics}/reports/drilldown", HttpStatusCode.OK,
            new { runContext = run, groupKey = new { occurredAt = "2026-06-02" } });
        Assert.Contains(before.ToString(), firstDay.GetRawText());
        Assert.DoesNotContain(after.ToString(), firstDay.GetRawText());
        Assert.Contains(after.ToString(), secondDay.GetRawText());

        var dashboard = await live.JsonAsync(HttpMethod.Post, $"{analytics}/dashboards/from-template", HttpStatusCode.Created,
            new { clientRequestId = Guid.NewGuid(), templateKey = "workload-and-burn-tracker", name = "Personal workload" });
        var dashboardId = dashboard.GetProperty("dashboardId").GetGuid();
        using var savedResponse = await live.Client.GetAsync($"{analytics}/dashboards/{dashboardId}", ct);
        var saved = await LiveCairn.ReadJsonAsync(savedResponse, HttpStatusCode.OK);
        var cards = saved.GetProperty("cards").EnumerateArray().Reverse()
            .Select(card => new { cardId = card.GetProperty("cardId").GetGuid(), reportId = card.GetProperty("reportId").GetGuid(),
                title = card.GetProperty("title").GetString() }).ToArray();
        await live.JsonAsync(HttpMethod.Put, $"{analytics}/dashboards/{dashboardId}", HttpStatusCode.OK,
            new { clientRequestId = Guid.NewGuid(), name = "Personal workload", cards }, savedResponse.Headers.ETag!.Tag);
        var reordered = await live.JsonAsync(HttpMethod.Get, $"{analytics}/dashboards/{dashboardId}", HttpStatusCode.OK);
        Assert.Equal(cards.Select(card => card.cardId), reordered.GetProperty("cards").EnumerateArray().Select(card => card.GetProperty("cardId").GetGuid()));

        var replacement = await live.JsonAsync(HttpMethod.Post, "/v1/workspaces", HttpStatusCode.Created,
            new { name = "New default" });
        var replacementId = replacement.GetProperty("id").GetGuid();
        await live.JsonAsync(HttpMethod.Put, $"/v1/workspaces/{replacementId}/default", HttpStatusCode.NoContent);
        await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{workspace}/archive", HttpStatusCode.NoContent);
        Assert.False((await resolver.ResolveDocumentsAsync([(workspace, child)], LocalOwner.OwnerId, ct))[(workspace, child)].CanRead);

        async Task<Guid> AttemptAsync(DateTimeOffset occurredAt)
        {
            var attempt = await live.JsonAsync(HttpMethod.Post, $"{releases}/{releaseId}/results", HttpStatusCode.Created,
                new { clientRequestId = Guid.NewGuid(), environment = "production", action = "deploy", outcome = "succeeded", occurredAt });
            return attempt.GetProperty("resultId").GetGuid();
        }
    }

    private static async Task AssertMcpCatalogAsync(LiveCairn live, string token)
    {
        var result = await live.RpcAsync(token, "tools/list");
        var names = result.GetProperty("tools").EnumerateArray().Select(item => item.GetProperty("name").GetString()).Order().ToArray();
        Assert.Equal(McpCatalogSnapshot.Names, names);

        var readToken = await live.MintMcpTokenAsync("read");
        var readArguments = new { name = "workspace_list" };
        var writeArguments = new { name = "workspace_create", arguments = new { name = "MCP test workspace" } };
        foreach (var (method, arguments) in new (string, object)[]
        {
            ("tools/list", new { }),
            ("tools/call", readArguments),
            ("tools/call", writeArguments)
        })
        {
            // Supply an otherwise valid browser request to ensure its cookie and CSRF token do not grant MCP access.
            using var request = live.Request(HttpMethod.Post, "/mcp");
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = arguments });
            using var response = await live.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        var readCatalog = await live.RpcAsync(readToken, "tools/list");
        Assert.Equal(McpCatalogSnapshot.Names, readCatalog.GetProperty("tools").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).Order());
        var read = await live.RpcAsync(readToken, "tools/call", readArguments);
        Assert.Contains("Research notebook", read.GetRawText());
        var denied = await live.RpcAsync(readToken, "tools/call", writeArguments);
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Contains("insufficient_scope", denied.GetRawText());
        var write = await live.RpcAsync(token, "tools/call", writeArguments);
        Assert.DoesNotContain("\"isError\":true", write.GetRawText());
        var listed = await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
        Assert.Contains(listed.GetProperty("workspaces").EnumerateArray(),
            item => item.GetProperty("name").GetString() == "MCP test workspace");
    }
}

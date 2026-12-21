using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Tasks;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cairn.Server.Tests;

public sealed class ReviewFixesTests(SharedPostgresFixture postgres)
{
    [Fact]
    public async Task StartupRepairsAlreadyMigratedRc1DatabasesWithoutRecreatingExistingConstraints()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE task_attachments DROP CONSTRAINT fk_task_attachments_requirement;
            ALTER TABLE task_attachments DROP CONSTRAINT fk_task_attachments_task;
            ALTER TABLE project_tasks DROP CONSTRAINT fk_project_tasks_requirement;
            """, ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));

        var directory = Directory.CreateTempSubdirectory("cairn-rc1-upgrade-");
        try
        {
            List<long>? existing = null;
            for (var i = 0; i < 2; i++)
            {
                await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
                var ids = await db.Database.SqlQueryRaw<long>("""
                    SELECT oid::bigint FROM pg_constraint WHERE contype = 'f' AND convalidated AND
                        ((conrelid = 'project_tasks'::regclass AND conname = 'fk_project_tasks_requirement') OR
                         (conrelid = 'task_attachments'::regclass AND conname IN
                            ('fk_task_attachments_requirement', 'fk_task_attachments_task')))
                    ORDER BY conname
                    """).ToListAsync(ct);
                Assert.Equal(3, ids.Count);
                if (existing is not null) Assert.Equal(existing, ids);
                existing = ids;
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CompositeForeignKeysExistAndSiteOpaqueCookiesAndQuotedCspWork()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-review-sites-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();

            await using var db = database.CreateContext();
            var constraints = await db.Database.SqlQueryRaw<string>("""
                SELECT conname FROM pg_constraint
                WHERE conname IN ('fk_project_tasks_requirement', 'fk_task_attachments_task', 'fk_task_attachments_requirement')
                ORDER BY conname
                """).ToListAsync(ct);
            Assert.Equal(["fk_project_tasks_requirement", "fk_task_attachments_requirement", "fk_task_attachments_task"], constraints);

            var site = (await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Opaque site" }))
                .GetProperty("id").GetGuid();
            using var publishReq = live.Request(HttpMethod.Post, $"/v1/sites/{site}/releases");
            publishReq.Headers.TryAddWithoutValidation("If-None-Match", "*");
            publishReq.Content = new StringContent("<html><body>Hello</body></html>", Encoding.UTF8, "text/html");
            using var published = await live.Client.SendAsync(publishReq, ct);
            Assert.Equal(HttpStatusCode.Created, published.StatusCode);

            using var visitor = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = live.Client.BaseAddress
            };
            var visit = await live.JsonAsync(HttpMethod.Post, $"/v1/sites/{site}/visit", HttpStatusCode.OK);
            using var redeemed = await visitor.GetAsync(visit.GetProperty("url").GetString(), ct);
            Assert.Equal(HttpStatusCode.SeeOther, redeemed.StatusCode);
            var visitCookie = redeemed.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("samesite=none", visitCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", visitCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", visitCookie, StringComparison.OrdinalIgnoreCase);

            var tokenCookie = visitCookie.Split(';', 2)[0];
            using var pageReq = new HttpRequestMessage(HttpMethod.Get, $"/s/{site}/");
            pageReq.Headers.Add("Cookie", tokenCookie);
            using var page = await visitor.SendAsync(pageReq, ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());

            var link = await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{site}/sharing", HttpStatusCode.OK, new { enabled = true });
            using var shortResp = await visitor.GetAsync(link.GetProperty("url").GetString(), ct);
            Assert.Equal(HttpStatusCode.SeeOther, shortResp.StatusCode);
            var publicCookie = shortResp.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("samesite=none", publicCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", publicCookie, StringComparison.OrdinalIgnoreCase);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task AnalyticsUnassignedArchivedMediaReferencesAndMcpParentPagesWork()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-review-domain-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            var token = await live.MintMcpTokenAsync();

            var project = (await live.JsonAsync(HttpMethod.Post, "/v1/projects", HttpStatusCode.Created,
                new { clientRequestId = Guid.NewGuid(), name = "Review Project" })).GetProperty("projectId").GetGuid();

            var preview = await live.JsonAsync(HttpMethod.Post, $"/v1/projects/{project}/analytics/reports/preview",
                HttpStatusCode.OK, new
                {
                    spec = new
                    {
                        schemaVersion = 1,
                        source = "tasksCurrent",
                        metric = "taskCount",
                        presentation = "line",
                        timeRange = new { lastNDays = 7 },
                        groupBy = new object[]
                        {
                            new { field = "dueDate", grain = "day" },
                            new { field = "assigneeId" }
                        },
                        filters = new object[]
                        {
                            new { field = "assigneeId", op = "in", values = new[] { "unassigned" } }
                        }
                    }
                });
            Assert.True(preview.TryGetProperty("groups", out _));

            var ws = (await live.JsonAsync(HttpMethod.Post, "/v1/workspaces", HttpStatusCode.Created,
                new { name = "Review WS" })).GetProperty("id").GetGuid();

            var parentPut = await live.RpcAsync(token, "tools/call", new
            {
                name = "file_put_text",
                arguments = new { workspaceId = ws, path = "parent.md", content = "# Parent", create = true }
            });
            Assert.False(parentPut.TryGetProperty("isError", out var pErr) && pErr.GetBoolean(), parentPut.GetRawText());

            var childPut = await live.RpcAsync(token, "tools/call", new
            {
                name = "file_put_text",
                arguments = new { workspaceId = ws, path = "parent.md/child.md", content = "# Child", create = true }
            });
            Assert.False(childPut.TryGetProperty("isError", out var cErr) && cErr.GetBoolean(), childPut.GetRawText());

            var shareCreate = await live.RpcAsync(token, "tools/call", new
            {
                name = "file_share_manage",
                arguments = new { workspaceId = ws, action = "create", includeSubpages = false }
            });
            Assert.False(shareCreate.TryGetProperty("isError", out var sErr) && sErr.GetBoolean(), shareCreate.GetRawText());
            var sharePayload = JsonDocument.Parse(shareCreate.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
            Assert.True(sharePayload.GetProperty("includeSubpages").GetBoolean());

            await using (var db = database.CreateContext())
            {
                var rootNode = await db.FileNodes.AsNoTracking()
                    .SingleAsync(n => n.WorkspaceId == ws && n.ParentId == null, ct);
                var rootShare = await live.JsonAsync(HttpMethod.Post,
                    $"/v1/workspaces/{ws}/files/nodes/{rootNode.Id}/shares", HttpStatusCode.Created,
                    new { includeSubpages = false });
                Assert.True(rootShare.GetProperty("includeSubpages").GetBoolean());
            }

            // Upload an image and ensure archiving the workspace causes preview-media to return 404.
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2ZkAAAAASUVORK5CYII=");
            using var imgReq = live.Request(HttpMethod.Put, $"/v1/workspaces/{ws}/files/pixel.png");
            imgReq.Headers.TryAddWithoutValidation("If-None-Match", "*");
            imgReq.Content = new ByteArrayContent(png);
            imgReq.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            using var imgResp = await live.Client.SendAsync(imgReq, ct);
            var imageId = (await LiveCairn.ReadJsonAsync(imgResp, HttpStatusCode.Created)).GetProperty("id").GetGuid();

            using (var mediaOk = await live.Client.GetAsync($"/v1/workspaces/{ws}/files/nodes/{imageId}/preview-media", ct))
                Assert.Equal(HttpStatusCode.OK, mediaOk.StatusCode);

            var childNodeId = JsonDocument.Parse(childPut.GetProperty("content")[0].GetProperty("text").GetString()!)
                .RootElement.GetProperty("nodeId").GetGuid();
            var taskCreated = await live.JsonAsync(HttpMethod.Post, $"/v1/projects/{project}/tasks", HttpStatusCode.Created,
                new
                {
                    clientRequestId = Guid.NewGuid(),
                    title = "Ref check",
                    references = new[] { new { kind = "document", workspaceId = ws, nodeId = childNodeId } }
                });
            var taskId = taskCreated.GetProperty("taskId").GetGuid();

            await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{ws}/archive", HttpStatusCode.NoContent);

            using (var mediaGone = await live.Client.GetAsync($"/v1/workspaces/{ws}/files/nodes/{imageId}/preview-media", ct))
                Assert.Equal(HttpStatusCode.NotFound, mediaGone.StatusCode);

            var taskDetail = await live.JsonAsync(HttpMethod.Get, $"/v1/projects/{project}/tasks/{taskId}", HttpStatusCode.OK);
            var refRow = taskDetail.GetProperty("references")[0];
            Assert.False(refRow.GetProperty("accessible").GetBoolean());
            Assert.Equal("unavailable", refRow.GetProperty("reason").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LongDataDirUnixSocketPointerAndBackupMissingParentCleanupWork()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var root = Directory.CreateTempSubdirectory("cairn-long-ipc-");
        var deep = Path.Combine(root.FullName, new string('a', 40), new string('b', 40), new string('c', 30));
        Directory.CreateDirectory(deep);
        try
        {
            await using (var live = await LiveCairn.StartAsync(database.ConnectionString, deep))
            {
                Assert.True(File.Exists(Path.Combine(deep, "cairn-server.sock.path")));
                var pointer = File.ReadAllText(Path.Combine(deep, "cairn-server.sock.path")).Trim();
                Assert.True(Path.IsPathFullyQualified(pointer));
                Assert.True(File.Exists(pointer));

                var configDir = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
                var exe = Path.Combine(LiveCairn.RepositoryRoot, "src", "Cairn.Server", "bin", configDir, "net10.0", "cairn-server");
                var start = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add("devices");
                start.ArgumentList.Add("list");
                start.ArgumentList.Add("--data-dir");
                start.ArgumentList.Add(deep);
                using var cli = Process.Start(start)!;
                var output = await cli.StandardOutput.ReadToEndAsync(ct);
                await cli.WaitForExitAsync(ct);
                Assert.Equal(0, cli.ExitCode);
                Assert.Contains("webSessions", output);
            }
            Assert.False(File.Exists(Path.Combine(deep, "cairn-server.sock.path")));

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CAIRN_DATA_DIR"] = deep,
                ["ConnectionStrings:Main"] = database.ConnectionString
            }).Build();
            var storage = ServerStorage.Open(config);
            var backup = new BackupStore(storage, new WriteFreeze(), config);
            var missingTarget = Path.Combine(root.FullName, "does-not-exist", "archive.cairn");
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => backup.BackupAsync(missingTarget, null, ct));
            Assert.Empty(Directory.GetDirectories(deep, ".maintenance-*"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task WelcomeAndLoginServeZeroDataSpaShellWithPrivateHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var root = Directory.CreateTempSubdirectory("cairn-spa-routes-");
        var webDist = root.CreateSubdirectory("web");
        var data = root.CreateSubdirectory("data");
        await File.WriteAllTextAsync(Path.Combine(webDist.FullName, "index.html"),
            "<!doctype html><html><body><div id=\"app\"></div></body></html>", Encoding.UTF8, ct);
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, data.FullName,
                configure: start => start.Environment["WebDistPath"] = webDist.FullName);
            foreach (var path in new[] { "/welcome", "/login" })
            {
                using var response = await live.Client.GetAsync(path, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
                Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
                Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.False(response.Headers.TryGetValues("Set-Cookie", out var cookies)
                    && cookies.Any(cookie => cookie.StartsWith("cairn_session=", StringComparison.Ordinal)));
                Assert.Contains("id=\"app\"", await response.Content.ReadAsStringAsync(ct));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("/login", "/")]
    [InlineData("/login?foo=1", "/")]
    [InlineData("/tasks", "/tasks")]
    public void OidcLocalReturnPathRejectsLoginLoop(string returnTo, string expected)
    {
        Assert.Equal(expected, OidcTransactionCookie.LocalReturnPath("https://cairn.example.test/v1/auth/oidc/callback", returnTo));
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Tests;

public sealed class AgentInstructionsPasswordAuthLiveTests(SharedPostgresFixture postgres)
{
    [Fact]
    public async Task LiveServerWorkspaceProjectSiteAndMcpAgentRulesSucceedWithPasswordAuthenticatedPostgres()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pg = await PasswordProtectedPostgres.StartAsync(postgres, ct);
        await pg.AssertPasswordRequiredAsync(ct);

        var dataDir = Directory.CreateTempSubdirectory("cairn-kb-rules-live-");
        try
        {
            await using var live = await LiveCairn.StartAsync(pg.ConnectionString, dataDir.FullName);
            await live.BootstrapAsync();

            var workspaces = await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
            var workspaceId = workspaces.GetProperty("defaultWorkspaceId").GetGuid();
            var wsRulePath = $"/v1/workspaces/{workspaceId}/agent-instructions";

            // Workspace REST: initial GET
            var initial = await live.JsonAsync(HttpMethod.Get, wsRulePath, HttpStatusCode.OK);
            Assert.Equal("workspace", initial.GetProperty("resourceKind").GetString());
            Assert.Equal(workspaceId, initial.GetProperty("resourceId").GetGuid());
            Assert.Equal(0, initial.GetProperty("version").GetInt64());
            Assert.False(initial.GetProperty("hasContent").GetBoolean());
            Assert.True(initial.GetProperty("canEdit").GetBoolean());
            var etag0 = initial.GetProperty("etag").GetString()!;
            Assert.Equal($"\"ai-{workspaceId:D}-0\"", etag0);

            // Workspace REST: validation guards (428 / 400 / 422)
            await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.PreconditionRequired,
                new { content = "# Missing ETag" });
            await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.BadRequest,
                new { content = "# Bad ETag" }, "\"bad\"");
            await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.UnprocessableEntity,
                new { content = "bad\u0007text" }, etag0);

            // Workspace REST: create v1 and verify ChainHash matches GET
            var v1Content = "# Workspace rules v1\n\n- Keep links relative.";
            var v1 = await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.OK,
                new { content = v1Content }, etag0);
            Assert.Equal(1, v1.GetProperty("version").GetInt64());
            Assert.True(v1.GetProperty("hasContent").GetBoolean());
            Assert.True(v1.GetProperty("changed").GetBoolean());
            Assert.Equal(v1Content, v1.GetProperty("content").GetString());
            var etag1 = v1.GetProperty("etag").GetString()!;
            var getV1 = await live.JsonAsync(HttpMethod.Get, wsRulePath, HttpStatusCode.OK);
            Assert.Equal(v1Content, getV1.GetProperty("content").GetString());
            Assert.Equal(1, getV1.GetProperty("version").GetInt64());
            Assert.Equal(etag1, getV1.GetProperty("etag").GetString());
            Assert.Equal(v1.GetProperty("chainHash").GetString(), getV1.GetProperty("chainHash").GetString());

            // Workspace REST: stale If-Match returns 412 with current metadata
            var conflict = await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.PreconditionFailed,
                new { content = "# Stale write" }, etag0);
            Assert.Equal(1, conflict.GetProperty("currentVersion").GetInt64());
            Assert.Equal(etag1, conflict.GetProperty("currentEtag").GetString());

            // Workspace REST: update v1 -> v2 and confirm returned ChainHash uses the new ContentSha256
            var v2Content = "# Workspace rules v2\n\n- Verify after editing.";
            var v2 = await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.OK,
                new { content = v2Content }, etag1);
            Assert.Equal(2, v2.GetProperty("version").GetInt64());
            var etag2 = v2.GetProperty("etag").GetString()!;
            var getV2 = await live.JsonAsync(HttpMethod.Get, wsRulePath, HttpStatusCode.OK);
            Assert.Equal(v2Content, getV2.GetProperty("content").GetString());
            Assert.Equal(v2.GetProperty("chainHash").GetString(), getV2.GetProperty("chainHash").GetString());
            Assert.NotEqual(v1.GetProperty("chainHash").GetString(), v2.GetProperty("chainHash").GetString());

            // Workspace REST: clear rule v2 -> v3
            var cleared = await live.JsonAsync(HttpMethod.Put, wsRulePath, HttpStatusCode.OK,
                new { content = "" }, etag2);
            Assert.Equal(3, cleared.GetProperty("version").GetInt64());
            Assert.False(cleared.GetProperty("hasContent").GetBoolean());
            Assert.Equal("", cleared.GetProperty("content").GetString());
            var etag3 = cleared.GetProperty("etag").GetString()!;
            var getCleared = await live.JsonAsync(HttpMethod.Get, wsRulePath, HttpStatusCode.OK);
            Assert.Equal("", getCleared.GetProperty("content").GetString());
            Assert.False(getCleared.GetProperty("hasContent").GetBoolean());
            Assert.Equal(cleared.GetProperty("chainHash").GetString(), getCleared.GetProperty("chainHash").GetString());

            // Templates catalog and detail
            var templates = await live.JsonAsync(HttpMethod.Get, "/v1/agent-rule-templates?resourceKind=workspace", HttpStatusCode.OK);
            Assert.Equal(9, templates.GetProperty("total").GetInt32());
            var templateId = templates.GetProperty("items")[0].GetProperty("id").GetGuid();
            var templateDetail = await live.JsonAsync(HttpMethod.Get, $"/v1/agent-rule-templates/{templateId}", HttpStatusCode.OK);
            Assert.False(string.IsNullOrWhiteSpace(templateDetail.GetProperty("content").GetString()));

            // Project inheritance chain
            var parentProject = await live.JsonAsync(HttpMethod.Post, "/v1/projects", HttpStatusCode.Created,
                new { clientRequestId = Guid.NewGuid(), name = "Parent rules project", workspaceIds = new[] { workspaceId } });
            var parentId = parentProject.GetProperty("projectId").GetGuid();
            var childProject = await live.JsonAsync(HttpMethod.Post, "/v1/projects", HttpStatusCode.Created,
                new { clientRequestId = Guid.NewGuid(), name = "Child rules project", parentId });
            var childId = childProject.GetProperty("projectId").GetGuid();

            var parentInitial = await live.JsonAsync(HttpMethod.Get, $"/v1/projects/{parentId}/agent-instructions", HttpStatusCode.OK);
            await live.JsonAsync(HttpMethod.Put, $"/v1/projects/{parentId}/agent-instructions", HttpStatusCode.OK,
                new { content = "# Parent project rule" }, parentInitial.GetProperty("etag").GetString());

            var childInitial = await live.JsonAsync(HttpMethod.Get, $"/v1/projects/{childId}/agent-instructions", HttpStatusCode.OK);
            Assert.Contains(childInitial.GetProperty("inherited").EnumerateArray(),
                item => item.GetProperty("projectId").GetGuid() == parentId
                    && item.GetProperty("content").GetString() == "# Parent project rule");
            var childUpdated = await live.JsonAsync(HttpMethod.Put, $"/v1/projects/{childId}/agent-instructions", HttpStatusCode.OK,
                new { content = "# Child project rule" }, childInitial.GetProperty("etag").GetString());
            var childReadBack = await live.JsonAsync(HttpMethod.Get, $"/v1/projects/{childId}/agent-instructions", HttpStatusCode.OK);
            Assert.Equal("# Child project rule", childReadBack.GetProperty("content").GetString());
            Assert.Equal(childUpdated.GetProperty("chainHash").GetString(), childReadBack.GetProperty("chainHash").GetString());

            // Site REST
            var site = await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Rules site" });
            var siteId = site.GetProperty("id").GetGuid();
            var siteInitial = await live.JsonAsync(HttpMethod.Get, $"/v1/sites/{siteId}/agent-instructions", HttpStatusCode.OK);
            var siteUpdated = await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{siteId}/agent-instructions", HttpStatusCode.OK,
                new { content = "# Site rule" }, siteInitial.GetProperty("etag").GetString());
            var siteReadBack = await live.JsonAsync(HttpMethod.Get, $"/v1/sites/{siteId}/agent-instructions", HttpStatusCode.OK);
            Assert.Equal("# Site rule", siteReadBack.GetProperty("content").GetString());
            Assert.Equal(siteUpdated.GetProperty("chainHash").GetString(), siteReadBack.GetProperty("chainHash").GetString());

            // MCP full path
            var token = await live.MintMcpTokenAsync();
            var mcpContent = "# MCP workspace rule";
            var mcpSet = await live.RpcAsync(token, "tools/call", new
            {
                name = "resource_agent_instructions_set",
                arguments = new { resourceKind = "workspace", resourceId = workspaceId, ifMatch = etag3, content = mcpContent }
            });
            Assert.False(mcpSet.TryGetProperty("isError", out var setErr) && setErr.GetBoolean(), mcpSet.GetRawText());
            using (var setDoc = ParseMcpToolJson(mcpSet))
            {
                Assert.Equal(mcpContent, setDoc.RootElement.GetProperty("content").GetString());
                Assert.Equal(4, setDoc.RootElement.GetProperty("version").GetInt64());
                Assert.False(string.IsNullOrWhiteSpace(setDoc.RootElement.GetProperty("ifMatch").GetString()));
            }

            var mcpWorkspace = await live.RpcAsync(token, "tools/call", new
            {
                name = "workspace_get",
                arguments = new { workspaceId }
            });
            Assert.False(mcpWorkspace.TryGetProperty("isError", out var wsErr) && wsErr.GetBoolean(), mcpWorkspace.GetRawText());
            using (var wsDoc = ParseMcpToolJson(mcpWorkspace))
            {
                Assert.True(wsDoc.RootElement.GetProperty("hasAgentInstructions").GetBoolean());
                Assert.Equal(mcpContent, wsDoc.RootElement.GetProperty("agentInstructions").GetProperty("content").GetString());
            }

            var mcpGet = await live.RpcAsync(token, "tools/call", new
            {
                name = "resource_agent_instructions_get",
                arguments = new { resourceKind = "workspace", resourceId = workspaceId }
            });
            Assert.False(mcpGet.TryGetProperty("isError", out var getErr) && getErr.GetBoolean(), mcpGet.GetRawText());
            using (var getDoc = ParseMcpToolJson(mcpGet))
            {
                Assert.Equal(mcpContent, getDoc.RootElement.GetProperty("content").GetString());
                Assert.False(string.IsNullOrWhiteSpace(getDoc.RootElement.GetProperty("ifMatch").GetString()));
            }

            var mcpResource = await live.RpcAsync(token, "resources/read", new
            {
                uri = $"cairn://workspaces/{workspaceId:D}/agent-instructions"
            });
            Assert.Equal(mcpContent, mcpResource.GetProperty("contents")[0].GetProperty("text").GetString());
        }
        finally
        {
            dataDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DirectServiceWithoutInjectedDataSourceSucceedsWithPasswordAuthenticatedPostgres()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pg = await PasswordProtectedPostgres.StartAsync(postgres, ct);
        await pg.AssertPasswordRequiredAsync(ct);

        Guid workspaceId;
        await using (var dataSource = NpgsqlDataSource.Create(pg.ConnectionString))
        {
            var dataSourceOptions = new DbContextOptionsBuilder<CairnDbContext>()
                .UseNpgsql(dataSource).UseOpenIddict().Options;
            await using var db = new CairnDbContext(dataSourceOptions);
            await db.Database.MigrateAsync(ct);
            var wsService = new PersonalWorkspaceService(db, new FileTreeService(db, TimeProvider.System), TimeProvider.System);
            await wsService.SeedAsync(ct);
            workspaceId = (await db.Owners.AsNoTracking().SingleAsync(ct)).DefaultWorkspaceId!.Value;

            // Intentionally omit dataSource parameter to verify NpgsqlConnection clone fallback keeps credentials.
            await ExerciseServiceRoundTripAsync(db, workspaceId, "datasource-clone", ct);
        }

        var connStringOptions = new DbContextOptionsBuilder<CairnDbContext>()
            .UseNpgsql(pg.ConnectionString).UseOpenIddict().Options;
        await using (var db = new CairnDbContext(connStringOptions))
        {
            await ExerciseServiceRoundTripAsync(db, workspaceId, "conn-string-clone", ct);
        }
    }

    private static JsonDocument ParseMcpToolJson(JsonElement result) =>
        JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);

    private static async Task ExerciseServiceRoundTripAsync(CairnDbContext db, Guid workspaceId, string label, CancellationToken ct)
    {
        var service = new ResourceAgentInstructionService(
            db,
            new WorkspaceAccessService(db),
            new ProjectAccessService(db),
            new SiteAccessService(db, new SiteWriteCheckpoint()),
            TimeProvider.System);

        var current = await service.GetAsync(AgentResourceKind.Workspace, workspaceId, LocalOwner.OwnerId, browser: true, ct);
        var v1 = await service.SetAsync(AgentResourceKind.Workspace, workspaceId, LocalOwner.OwnerId, browser: true,
            $"# {label} v1", current.Etag, ct);
        var readV1 = await service.GetAsync(AgentResourceKind.Workspace, workspaceId, LocalOwner.OwnerId, browser: true, ct);
        Assert.Equal(v1.ChainHash, readV1.ChainHash);

        var v2 = await service.SetAsync(AgentResourceKind.Workspace, workspaceId, LocalOwner.OwnerId, browser: true,
            $"# {label} v2", v1.Etag, ct);
        var readV2 = await service.GetAsync(AgentResourceKind.Workspace, workspaceId, LocalOwner.OwnerId, browser: true, ct);
        Assert.Equal($"# {label} v2", readV2.Content);
        Assert.Equal(v2.ChainHash, readV2.ChainHash);
        Assert.NotEqual(v1.ChainHash, v2.ChainHash);
    }

    private sealed class PasswordProtectedPostgres : IAsyncDisposable
    {
        private readonly string? directory;
        private readonly string? binaries;
        private readonly SharedPostgresFixture.TestDatabase? fallbackDatabase;

        public string ConnectionString { get; }

        private PasswordProtectedPostgres(string connectionString, string? directory = null, string? binaries = null,
            SharedPostgresFixture.TestDatabase? fallbackDatabase = null)
        {
            ConnectionString = connectionString;
            this.directory = directory;
            this.binaries = binaries;
            this.fallbackDatabase = fallbackDatabase;
        }

        public static async Task<PasswordProtectedPostgres> StartAsync(SharedPostgresFixture fixture, CancellationToken ct)
        {
            var binaries = Environment.GetEnvironmentVariable("CAIRN_TEST_PG_BIN") ?? "/usr/lib/postgresql/18/bin";
            var initdb = Path.Combine(binaries, "initdb");
            if (!File.Exists(initdb))
            {
                var database = await fixture.RentEmptyDatabaseAsync(ct);
                return new PasswordProtectedPostgres(database.ConnectionString, fallbackDatabase: database);
            }

            var directory = Directory.CreateTempSubdirectory("cairn-pg-auth-").FullName;
            var data = Path.Combine(directory, "data");
            var socket = Path.Combine(directory, "s");
            Directory.CreateDirectory(socket);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var cleanupSocket = false;
            if (!OperatingSystem.IsWindows() && Encoding.UTF8.GetByteCount(Path.Combine(socket, ".s.PGSQL.5432")) >= 90)
            {
                socket = Path.Combine("/tmp", "cairn-pga-" + Guid.NewGuid().ToString("N")[..12]);
                Directory.CreateDirectory(socket);
                File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                cleanupSocket = true;
            }

            var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            var pwFile = Path.Combine(directory, "pwfile");
            var port = SharedPostgresFixture.FreePort();
            try
            {
                await File.WriteAllTextAsync(pwFile, password, new UTF8Encoding(false), ct);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(pwFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                await RunAsync(initdb,
                    ["-D", data, "--encoding=UTF8", "--locale-provider=libc", "--locale=C",
                        "--username=cairn", "--auth-host=scram-sha-256", "--auth-local=scram-sha-256",
                        $"--pwfile={pwFile}"], ct);
                File.Delete(pwFile);

                await RunAsync(Path.Combine(binaries, "pg_ctl"),
                    ["-D", data, "-l", Path.Combine(directory, "postgres.log"), "-o",
                        $"-h 127.0.0.1 -p {port} -k {socket} -c timezone=Asia/Shanghai", "-w", "start"], ct);

                await RunAsync(Path.Combine(binaries, "createdb"),
                    ["-h", "127.0.0.1", "-p", port.ToString(CultureInfo.InvariantCulture), "-U", "cairn", "cairn"],
                    ct, password);

                // Deliberately omit Persist Security Info so the connection string matches production defaults.
                var connectionString = $"Host=127.0.0.1;Port={port};Database=cairn;Username=cairn;Password={password}";
                return new PasswordProtectedPostgres(connectionString, cleanupSocket ? directory + "\n" + socket : directory, binaries);
            }
            catch
            {
                if (File.Exists(pwFile)) File.Delete(pwFile);
                await StopAndDeleteAsync(directory, binaries, cleanupSocket ? socket : null);
                throw;
            }
        }

        public async Task AssertPasswordRequiredAsync(CancellationToken ct)
        {
            var withoutPassword = new NpgsqlConnectionStringBuilder(ConnectionString) { Password = null }.ConnectionString;
            await using var connection = new NpgsqlConnection(withoutPassword);
            var error = await Assert.ThrowsAsync<NpgsqlException>(() => connection.OpenAsync(ct));
            Assert.Contains("password", error.Message, StringComparison.OrdinalIgnoreCase);
        }

        public async ValueTask DisposeAsync()
        {
            if (fallbackDatabase is not null)
            {
                await fallbackDatabase.DisposeAsync();
                return;
            }
            if (directory is null || binaries is null) return;
            var parts = directory.Split('\n', 2);
            await StopAndDeleteAsync(parts[0], binaries, parts.Length > 1 ? parts[1] : null);
        }

        private static async Task StopAndDeleteAsync(string root, string binaries, string? extraSocket)
        {
            var data = Path.Combine(root, "data");
            try
            {
                if (File.Exists(Path.Combine(data, "postmaster.pid")))
                    await RunAsync(Path.Combine(binaries, "pg_ctl"), ["-D", data, "-m", "immediate", "-w", "stop"], CancellationToken.None);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                if (extraSocket is not null && Directory.Exists(extraSocket)) Directory.Delete(extraSocket, recursive: true);
            }
        }

        private static async Task RunAsync(string binary, string[] arguments, CancellationToken ct, string? password = null)
        {
            var start = new ProcessStartInfo(binary) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            if (!string.IsNullOrEmpty(password)) start.Environment["PGPASSWORD"] = password;
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not launch {binary}.");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            try { await process.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            await stdout;
            var error = await stderr;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{Path.GetFileName(binary)} exited with code {process.ExitCode}: {error}");
        }
    }
}

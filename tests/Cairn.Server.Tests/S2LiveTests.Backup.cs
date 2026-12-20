using System.Net;
using Cairn.Server.Hosting;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Tests;

public sealed partial class S2LiveTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(SkipWhen = nameof(IsWindows), Skip = "The PostgreSQL test wrapper uses POSIX shell.")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task PostCommitRestoreToolFailurePreservesFilesAndBlocksStartup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var source = await postgres.RentEmptyDatabaseAsync(ct);
        await using var target = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-restore-commit-");
        try
        {
            var sourcePath = Path.Combine(directory.FullName, "source");
            var targetPath = Path.Combine(directory.FullName, "target");
            var archive = Path.Combine(directory.FullName, "snapshot.tgz");
            const string contents = "# Restored database and blob";
            Guid id;
            await using (var live = await LiveCairn.StartAsync(source.ConnectionString, sourcePath))
            {
                await live.BootstrapAsync();
                var workspace = (await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK))
                    .GetProperty("defaultWorkspaceId").GetGuid();
                id = (await UploadAsync(live, $"/v1/workspaces/{workspace}/files/Restore.md", contents, "text/markdown"))
                    .GetProperty("id").GetGuid();
                await CommandAsync(source.ConnectionString, sourcePath, "backup", archive);
            }

            var bin = WritePgWrapper(directory, "pg_restore", """
                "$CAIRN_TEST_REAL_PG_TOOL" "$@" || exit $?
                exit 47
                """);
            var result = await RunCommandAsync(target.ConnectionString, targetPath, ["restore", archive], start =>
            {
                start.Environment["CAIRN_PG_BIN"] = bin;
                start.Environment["CAIRN_TEST_REAL_PG_TOOL"] = RealPgTool("pg_restore");
            });
            Assert.NotEqual(0, result.Exit);
            Assert.Contains("pg_restore failed with exit code 47", result.Error);
            Assert.True(BackupStore.RestoreInterrupted(targetPath));
            Assert.True(File.Exists(Path.Combine(targetPath, "server.json")));
            Assert.True(File.Exists(Path.Combine(targetPath, "keys", "device-token-certificate.pfx")));
            await using var db = target.CreateContext();
            var blobKey = await db.FileRevisions.Where(row => row.FileNodeId == id).Select(row => row.BlobKey).SingleAsync(ct);
            Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(targetPath, "blobs", blobKey), ct));

            var startup = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var rejected = await LiveCairn.StartAsync(target.ConnectionString, targetPath);
            });
            Assert.Contains("An interrupted restore requires recovery", startup.Message);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory(SkipWhen = nameof(IsWindows), Skip = "The PostgreSQL test wrapper uses POSIX shell.")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupDrainsCleanupAndDefersReadAuditUntilTheSnapshotEnds(bool failDump)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-freeze-");
        try
        {
            var data = Path.Combine(directory.FullName, "data");
            await using (var initialize = await LiveCairn.StartAsync(database.ConnectionString, data)) { }
            await using var blocker = new NpgsqlConnection(database.ConnectionString);
            await blocker.OpenAsync(ct);
            await using var transaction = await blocker.BeginTransactionAsync(ct);
            await using (var command = new NpgsqlCommand("LOCK TABLE task_attachments IN ACCESS EXCLUSIVE MODE", blocker, transaction))
                await command.ExecuteNonQueryAsync(ct);

            var dumpStarted = Path.Combine(directory.FullName, "dump-started");
            var finishDump = Path.Combine(directory.FullName, "finish-dump");
            var archive = Path.Combine(directory.FullName, "snapshot.tgz");
            var bin = WritePgWrapper(directory, "pg_dump", """
                : > "$CAIRN_TEST_DUMP_STARTED"
                while [ ! -f "$CAIRN_TEST_FINISH_DUMP" ]; do sleep 0.05; done
                if [ "$CAIRN_TEST_DUMP_FAIL" = 1 ]; then exit 48; fi
                exec "$CAIRN_TEST_REAL_PG_TOOL" "$@"
                """);
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, data, configure: start =>
            {
                start.Environment["CAIRN_PG_BIN"] = bin;
                start.Environment["CAIRN_TEST_REAL_PG_TOOL"] = RealPgTool("pg_dump");
                start.Environment["CAIRN_TEST_DUMP_STARTED"] = dumpStarted;
                start.Environment["CAIRN_TEST_FINISH_DUMP"] = finishDump;
                start.Environment["CAIRN_TEST_DUMP_FAIL"] = failDump ? "1" : "0";
            });
            await live.BootstrapAsync();
            await using var db = database.CreateContext();
            await UntilAsync(() => db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM pg_locks
                    WHERE relation = 'task_attachments'::regclass AND mode = 'AccessShareLock' AND NOT granted) AS "Value"
                """).SingleAsync(ct), ct);

            var backup = RunCommandAsync(database.ConnectionString, data, ["backup", archive]);
            try
            {
                // A rejected write proves the freeze is active while cleanup still holds its lease.
                await UntilAsync(async () => await ProbeWriteAsync() == HttpStatusCode.ServiceUnavailable, ct);
                Assert.False(File.Exists(dumpStarted));
                await transaction.CommitAsync(ct);
                await UntilAsync(() => Task.FromResult(File.Exists(dumpStarted)), ct);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, await ProbeWriteAsync());

                var before = await ReadAuditCountAsync();
                await AssertStatus(HttpStatusCode.OK, live.Client.GetAsync("/v1/workspaces", ct));
                Assert.Equal(before, await ReadAuditCountAsync());
                await File.WriteAllTextAsync(finishDump, "", ct);
                var result = await backup.WaitAsync(ct);
                Assert.Equal(!failDump, result.Exit == 0);
                if (failDump) Assert.Contains("pg_dump failed with exit code 48", result.Error);
                Assert.Equal(!failDump, File.Exists(archive));
                await UntilAsync(async () => await ReadAuditCountAsync() == before + 1, ct);
                Assert.Equal(HttpStatusCode.Forbidden, await ProbeWriteAsync());
                await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "After backup" });
            }
            finally
            {
                if (!File.Exists(finishDump)) await File.WriteAllTextAsync(finishDump, "", CancellationToken.None);
                if (transaction.Connection is not null) await transaction.DisposeAsync();
                await backup.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }

            Task<int> ReadAuditCountAsync() => db.AuditEvents.CountAsync(row => row.Method == "GET" && row.Path == "/v1/workspaces", ct);

            async Task<HttpStatusCode> ProbeWriteAsync()
            {
                // A missing CSRF token keeps this probe side-effect free when the freeze is open.
                using var probe = new HttpRequestMessage(HttpMethod.Post, "/v1/sites");
                using var response = await live.Client.SendAsync(probe, ct);
                return response.StatusCode;
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task UntilAsync(Func<Task<bool>> ready, CancellationToken ct)
    {
        while (!await ready()) await Task.Delay(25, ct);
    }

    private static string RealPgTool(string name)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("CAIRN_TEST_PG_BIN") ?? "/usr/lib/postgresql/18/bin", name);
        return File.Exists(path) ? path : name;
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string WritePgWrapper(DirectoryInfo directory, string tool, string script)
    {
        var bin = directory.CreateSubdirectory("bin").FullName;
        var wrapper = Path.Combine(bin, tool);
        File.WriteAllText(wrapper, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return bin;
    }
}
